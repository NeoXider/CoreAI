using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// <c>declare_tasks</c>: the lead writes its plan down before it delegates, so the HUD can show the whole
    /// plan ("builder: walls 0/5") from the start and each delegation can name the task it belongs to. Bound to
    /// one <see cref="OrchestratorSession"/> and offered on the lead request only, like
    /// <see cref="DelegateTaskTool"/>.
    /// <para>
    /// The argument is plain text, one task per line, optionally prefixed with a sub-agent id
    /// (<c>builder: Build four walls</c>): a line format small local models write reliably, where a nested JSON
    /// array is often malformed. A prefix that is not a registered sub-agent id stays part of the task title,
    /// so a title may contain a colon. The call is all or nothing: a refused call declares no task.
    /// </para>
    /// </summary>
    public sealed class DeclareTasksTool : LlmToolBase, IAIFunctionLlmTool
    {
        /// <summary>Default tool name.</summary>
        public const string DefaultName = "declare_tasks";

        /// <summary>Most tasks one call may declare; a longer plan is refused so a runaway list cannot flood the HUD.</summary>
        public const int MaxTasksPerCall = 20;

        private const string TasksParameterDescription =
            "The plan: one task per line, each written as subagent_id: task. Declare every task before the first delegation.";
        private const string TaskIdDescription = "Existing task_id to resolve instead of adding tasks.";
        private const string ResolutionDescription = "Use done_by_lead after doing the work yourself, or abandoned to close it without success.";

        private readonly OrchestratorSession _session;
        private readonly ISubAgentRegistry _registry;
        private readonly string _name;

        /// <summary>Creates the tool for <paramref name="session"/>.</summary>
        public DeclareTasksTool(OrchestratorSession session, ISubAgentRegistry registry, string name = DefaultName)
        {
            _session = session ?? throw new ArgumentNullException(paramName: nameof(session));
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _name = string.IsNullOrWhiteSpace(value: name) ? DefaultName : name.Trim();
        }

        /// <inheritdoc />
        public override string Name => _name;

        /// <inheritdoc />
        public override string Description =>
            "Write down the plan before you delegate: one task per line as subagent_id: task. " +
            "Returns a task_id for every task; pass it to the delegate tool as task_id so progress is shown per task. " +
            "Call it again to add tasks later. At most " + MaxTasksPerCall +
            " tasks per call. To close a task, pass its task_id and resolution.";

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(("tasks", "string", false, TasksParameterDescription),
            ("task_id", "string", false, TaskIdDescription), ("resolution", "string", false, ResolutionDescription));

        /// <inheritdoc />
        public override bool IsMutating => false;

        /// <inheritdoc />
        public AIFunction CreateAIFunction()
        {
            Func<string, CancellationToken, string, string, Task<string>> func = ExecuteToolAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = Name,
                Description = Description
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }

        /// <summary>Declares the tasks and returns the JSON tool result.</summary>
        public Task<string> ExecuteAsync(string tasks, CancellationToken cancellationToken = default) =>
            ExecuteAsync(tasks: tasks, cancellationToken: cancellationToken, task_id: "", resolution: "");

        /// <summary>Declares tasks or records a resolution for an existing task.</summary>
        public Task<string> ExecuteAsync(string tasks, CancellationToken cancellationToken, string task_id, string resolution)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: string.IsNullOrWhiteSpace(value: resolution) &&
                string.IsNullOrWhiteSpace(value: task_id) ? Declare(tasks: tasks) : Resolve(taskId: task_id, resolution: resolution));
        }

        private Task<string> ExecuteToolAsync(
            [Description(description: TasksParameterDescription)]
            string tasks = "",
            CancellationToken cancellationToken = default,
            [Description(description: TaskIdDescription)] string task_id = "",
            [Description(description: ResolutionDescription)] string resolution = "")
            => ExecuteAsync(tasks: tasks, cancellationToken: cancellationToken, task_id: task_id, resolution: resolution);

        private string Resolve(string taskId, string resolution)
        {
            OrchestrationPlan plan = _session.ActivePlan;
            if (plan == null)
                return Refusal(code: SubAgentErrorCode.PlanNotActive, message: "No plan is running in this conversation.");

            PlanTaskState state;
            if (resolution == "done_by_lead") state = PlanTaskState.DoneByLead;
            else if (resolution == "abandoned") state = PlanTaskState.Abandoned;
            else return Refusal(code: SubAgentErrorCode.InvalidArguments, message: ResolutionDescription);

            if (!plan.ResolveTask(taskId: taskId?.Trim(), resolution: state))
                return Refusal(code: SubAgentErrorCode.InvalidArguments, message: "Give an existing task_id that is idle.");

            JObject json = new() { [propertyName: "ok"] = true, [propertyName: "task_id"] = taskId.Trim(),
                [propertyName: "resolution"] = resolution, [propertyName: "done"] = state == PlanTaskState.DoneByLead };
            return json.ToString(formatting: Formatting.None);
        }

        /// <summary>Declares the tasks in <paramref name="tasks"/> on the running plan; returns the JSON tool result.</summary>
        public string Declare(string tasks)
        {
            List<DeclaredLine> lines = new();
            string[] rawLines = (tasks ?? "").Split(separator: '\n');
            for (int i = 0; i < rawLines.Length; i++)
            {
                string line = StripListMarker(line: rawLines[i].Trim());
                if (line.Length == 0) continue;

                string subAgentId = "";
                int colon = line.IndexOf(value: ':');
                if (colon > 0 && _registry.TryGet(id: line.Substring(startIndex: 0, length: colon).Trim(),
                        definition: out SubAgentDefinition definition))
                {
                    subAgentId = definition.Id;
                    line = line.Substring(startIndex: colon + 1).Trim();
                    if (line.Length == 0)
                        return Refusal(code: SubAgentErrorCode.InvalidArguments,
                            message: $"Line {i + 1} names the sub-agent '{subAgentId}' but no task.");
                }

                lines.Add(item: new DeclaredLine(title: line, subAgentId: subAgentId));
            }

            if (lines.Count == 0)
                return Refusal(code: SubAgentErrorCode.InvalidArguments,
                    message: "No task was given: write one task per line as subagent_id: task.");

            if (lines.Count > MaxTasksPerCall)
                return Refusal(code: SubAgentErrorCode.InvalidArguments,
                    message: $"{lines.Count} tasks in one call; declare at most {MaxTasksPerCall} and split the plan.");

            OrchestrationPlan plan = _session.ActivePlan;
            if (plan == null)
                return Refusal(code: SubAgentErrorCode.PlanNotActive,
                    message: "No plan is running in this conversation.");

            JArray declared = new();
            foreach (DeclaredLine line in lines)
            {
                string taskId = plan.DeclareTask(title: line.Title, subAgentId: line.SubAgentId);
                JObject entry = new() { [propertyName: "task_id"] = taskId, [propertyName: "title"] = line.Title };
                if (line.SubAgentId.Length > 0) entry[propertyName: "subagent"] = line.SubAgentId;

                declared.Add(item: entry);
            }

            JObject json = new()
            {
                [propertyName: "ok"] = true,
                [propertyName: "declared"] = declared,
                [propertyName: "total_tasks"] = plan.Snapshot().TotalTasks
            };
            return json.ToString(formatting: Formatting.None);
        }

        private static string StripListMarker(string line)
        {
            if (line.StartsWith(value: "- ", comparisonType: StringComparison.Ordinal) ||
                line.StartsWith(value: "* ", comparisonType: StringComparison.Ordinal))
                return line.Substring(startIndex: 2).Trim();

            int digits = 0;
            while (digits < line.Length && char.IsDigit(c: line[index: digits])) digits++;

            if (digits > 0 && digits + 1 < line.Length && (line[index: digits] == '.' || line[index: digits] == ')') &&
                line[index: digits + 1] == ' ')
                return line.Substring(startIndex: digits + 2).Trim();

            return line;
        }

        private static string Refusal(SubAgentErrorCode code, string message)
        {
            JObject json = new()
            {
                [propertyName: "ok"] = false,
                [propertyName: "error"] = SubAgentErrorCodes.ToWireName(code: code),
                [propertyName: "message"] = message
            };
            return json.ToString(formatting: Formatting.None);
        }

        private readonly struct DeclaredLine
        {
            public DeclaredLine(string title, string subAgentId)
            {
                Title = title;
                SubAgentId = subAgentId;
            }

            public string Title { get; }

            public string SubAgentId { get; }
        }
    }
}
