using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// <c>delegate_task</c>: the lead agent's only way to hand work to a sub-agent. Bound to one
    /// <see cref="OrchestratorSession"/> and offered on that session's lead request only, so it is never part of
    /// a role's tool list and never reaches a sub-agent request.
    /// <para>
    /// Tool contract choices: the per-call deadline is off (<see cref="ToolTimeoutMsOverride"/> = 0) because a
    /// sub-agent run lasts minutes and the default 30 s tool budget would cut every delegation; the run is
    /// bounded by its definition's deadline instead. It is declared read-only so the tool policy may start the
    /// delegations of one batch together and the plan's own parallelism decides how many run. Repeated identical
    /// calls are allowed: retrying a failed task with the same words is legitimate, and the plan's call budget
    /// bounds a loop.
    /// </para>
    /// </summary>
    public sealed class DelegateTaskTool : LlmToolBase, IAIFunctionLlmTool, ILlmToolResultCutAdvice
    {
        /// <summary>Default tool name.</summary>
        public const string DefaultName = "delegate_task";

        private const string SubAgentParameterDescription =
            "Id of the sub-agent that should do the task (one of the ids listed in the tool description).";

        private const string TaskParameterDescription =
            "The one task for the sub-agent, complete and self-contained: it sees nothing of this conversation.";

        private const string ContextParameterDescription =
            "Optional facts the sub-agent needs (names, positions, earlier results).";

        private const string TaskIdParameterDescription =
            "Optional id of a task on the plan. Use the same id when retrying an unfinished task.";

        private readonly SubAgentDelegator _delegator;
        private readonly ISubAgentRegistry _registry;
        private readonly string _name;
        private readonly object _descriptionGate = new();
        private IReadOnlyList<SubAgentDefinition> _describedDefinitions;
        private string _description = "";

        /// <summary>Creates the tool over <paramref name="delegator"/>.</summary>
        public DelegateTaskTool(SubAgentDelegator delegator, ISubAgentRegistry registry, string name = DefaultName)
        {
            _delegator = delegator ?? throw new ArgumentNullException(paramName: nameof(delegator));
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _name = string.IsNullOrWhiteSpace(value: name) ? DefaultName : name.Trim();
        }

        /// <inheritdoc />
        public override string Name => _name;

        /// <summary>
        /// The contract text plus the registered sub-agents. Rebuilt only when the registry changes, so the
        /// lead's stable tool prefix (and its prompt cache) stays byte-identical between turns.
        /// </summary>
        public override string Description
        {
            get
            {
                IReadOnlyList<SubAgentDefinition> definitions = _registry.Definitions;
                lock (_descriptionGate)
                {
                    if (!ReferenceEquals(objA: definitions, objB: _describedDefinitions))
                    {
                        _description = BuildDescription(definitions: definitions);
                        _describedDefinitions = definitions;
                    }

                    return _description;
                }
            }
        }

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(
            ("subagent", "string", true, SubAgentParameterDescription),
            ("task", "string", true, TaskParameterDescription),
            ("context", "string", false, ContextParameterDescription),
            ("task_id", "string", false, TaskIdParameterDescription));

        /// <inheritdoc />
        public override bool AllowDuplicates => true;

        /// <inheritdoc />
        public override int? ToolTimeoutMsOverride => 0;

        /// <inheritdoc />
        public override bool IsMutating => false;

        /// <inheritdoc />
        public AIFunction CreateAIFunction()
        {
            Func<string, string, string, string, CancellationToken, Task<string>> func = ExecuteAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = Name,
                Description = Description
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }

        /// <summary>Explains how to recover retained edits when a receipt exceeds the tool result budget.</summary>
        public string AdviseOnCut(string functionName, IDictionary<string, object> arguments) =>
            _delegator.HistoryCutAdvice();

        /// <summary>Runs one delegation and returns the JSON tool result.</summary>
        // WHY: MEAI awaits this task with ConfigureAwait(false) inside its binary. In the WebGL player the result
        // must be published with the host SynchronizationContext cleared, or the lead's turn never resumes after
        // a sub-agent run that completed asynchronously (see MeaiToolTaskBridge).
        public Task<string> ExecuteAsync(
            [Description(description: SubAgentParameterDescription)]
            string subagent,
            [Description(description: TaskParameterDescription)]
            string task,
            [Description(description: ContextParameterDescription)]
            string context = "",
            [Description(description: TaskIdParameterDescription)]
            string task_id = "",
            CancellationToken cancellationToken = default)
        {
            return MeaiToolTaskBridge.Publish(body: ExecuteBodyAsync(subagent: subagent, task: task, context: context,
                taskId: task_id, cancellationToken: cancellationToken));
        }

        private async Task<string> ExecuteBodyAsync(
            string subagent,
            string task,
            string context,
            string taskId,
            CancellationToken cancellationToken)
        {
            SubAgentDelegationResult result = await _delegator.DelegateAsync(request: new SubAgentDelegationRequest
            {
                SubAgentId = subagent ?? "",
                Task = task ?? "",
                Context = context ?? "",
                TaskId = taskId ?? ""
            }, cancellationToken: cancellationToken);
            return result.ToToolResultJson();
        }

        private static string BuildDescription(IReadOnlyList<SubAgentDefinition> definitions)
        {
            StringBuilder text = new();
            text.Append(value: "Hand one focused task to a sub-agent and get its answer back as this tool's result. ");
            text.Append(value: "The sub-agent sees the task, any context you pass and work retained under its task_id. ");
            text.Append(value: "Include every other fact it needs. ");
            text.Append(
                value: "Sub-agents cannot delegate further. A missing outcome gets one clarification when continuation is enabled. " +
                       "Unfinished work returns ok=false, done=false, error=task_incomplete and remaining. " +
                       "Use the same task_id to retry, or complete it yourself and record done_by_lead with the plan tool.");
            if (definitions == null || definitions.Count == 0)
            {
                text.Append(value: " No sub-agents are registered.");
                return text.ToString();
            }

            text.Append(value: " Sub-agents:");
            foreach (SubAgentDefinition definition in definitions)
                text.Append(value: "\n- ").Append(value: definition.Id).Append(value: ": ")
                    .Append(value: definition.Description);

            return text.ToString();
        }
    }
}
