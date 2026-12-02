using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>Default names of the Team-style sub-agent tools.</summary>
    public static class SubAgentTeamToolNames
    {
        /// <summary>Starts a background sub-agent.</summary>
        public const string Start = "agent_start";

        /// <summary>Messages or continues a sub-agent.</summary>
        public const string Send = "agent_send";

        /// <summary>Lists the sub-agents or reads one.</summary>
        public const string Read = "agent_read";

        /// <summary>Stops a sub-agent.</summary>
        public const string Stop = "agent_stop";

        /// <summary>True when <paramref name="toolName"/> is one of the default names (case-insensitive).</summary>
        public static bool IsDefaultName(string toolName)
        {
            string name = toolName?.Trim() ?? "";
            return string.Equals(a: name, b: Start, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: name, b: Send, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: name, b: Read, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: name, b: Stop, comparisonType: StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The shared part of the four Team-style tools: bound to one <see cref="SubAgentTeam"/>, offered on the lead's
    /// request only (never registered on a role), and every result carries the completion notices that were waiting
    /// (<c>news</c>), which the call consumes. With nesting on (<see cref="OrchestratorModeOptions.MaxSubAgentDepth"/>)
    /// a sub-agent's step gets its own set, bound to that sub-agent: it controls only the sub-agents it started and its
    /// results carry their reports.
    /// <para>
    /// Contract choices: the bodies return at once (no tool waits for a sub-agent), so the default per-call deadline
    /// is fine; they are declared read-only so a batch of starts runs together, the team being thread-safe; repeated
    /// identical calls are allowed, so the team can route a repeated start based on the member's current state.
    /// </para>
    /// </summary>
    public abstract class SubAgentTeamTool : LlmToolBase, IAIFunctionLlmTool
    {
        private readonly string _name;

        /// <summary>Creates the tool over <paramref name="team"/> under <paramref name="name"/>.</summary>
        protected SubAgentTeamTool(SubAgentTeam team, string name, string defaultName)
            : this(team: team, name: name, defaultName: defaultName, caller: null)
        {
        }

        private protected SubAgentTeamTool(SubAgentTeam team, string name, string defaultName, SubAgentMember caller)
        {
            Team = team ?? throw new ArgumentNullException(paramName: nameof(team));
            _name = string.IsNullOrWhiteSpace(value: name) ? defaultName : name.Trim();
            Caller = caller;
        }

        /// <summary>The team the tool controls.</summary>
        protected SubAgentTeam Team { get; }

        /// <summary>The sub-agent this set is bound to; null for the chat agent's own tools.</summary>
        private protected SubAgentMember Caller { get; }

        /// <inheritdoc />
        public override string Name => _name;

        /// <inheritdoc />
        public override bool AllowDuplicates => true;

        /// <inheritdoc />
        public override bool IsMutating => false;

        /// <inheritdoc />
        public abstract AIFunction CreateAIFunction();

        /// <summary>The JSON result of <paramref name="result"/> with the waiting notices appended.</summary>
        protected string Finish(SubAgentControlResult result)
        {
            return result.ToToolResultJson(news: Team.TakeNewsFor(caller: Caller));
        }

        /// <summary>The configured tool names, for descriptions that refer to each other.</summary>
        protected OrchestratorModeOptions Options => Team.Options;
    }

    /// <summary><c>agent_start</c>: starts a background sub-agent and returns its task id and name at once.</summary>
    public sealed class AgentStartTool : SubAgentTeamTool
    {
        private const string SubAgentParameterDescription = "Sub-agent type, one of those listed above.";

        private const string TaskParameterDescription =
            "The whole job with every fact it needs (names, places, sizes).";

        private const string LabelParameterDescription = "Optional short title the player sees.";

        private readonly ISubAgentRegistry _registry;
        private readonly object _descriptionGate = new();
        private IReadOnlyList<SubAgentDefinition> _describedDefinitions;
        private string _description = "";

        /// <summary>Creates the tool.</summary>
        public AgentStartTool(SubAgentTeam team, ISubAgentRegistry registry, string name = SubAgentTeamToolNames.Start)
            : this(team: team, registry: registry, name: name, caller: null)
        {
        }

        internal AgentStartTool(SubAgentTeam team, ISubAgentRegistry registry, string name, SubAgentMember caller)
            : base(team: team, name: name, defaultName: SubAgentTeamToolNames.Start, caller: caller)
        {
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
        }

        /// <summary>
        /// The contract text plus the registered sub-agent types. Rebuilt only when the registry changes, so the
        /// chat agent's stable tool prefix (and its prompt cache) stays byte-identical between turns.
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
            ("label", "string", false, LabelParameterDescription));

        /// <inheritdoc />
        public override AIFunction CreateAIFunction()
        {
            Func<string, string, string, CancellationToken, Task<string>> func = ExecuteAsync;
            return AIFunctionFactory.Create(method: func,
                options: new AIFunctionFactoryOptions { Name = Name, Description = Description });
        }

        /// <summary>Starts the sub-agent and returns the JSON tool result.</summary>
        public Task<string> ExecuteAsync(
            [Description(description: SubAgentParameterDescription)]
            string subagent,
            [Description(description: TaskParameterDescription)]
            string task,
            [Description(description: LabelParameterDescription)]
            string label = "",
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.Start(subAgentId: subagent, task: task, label: label)
                : Team.StartAs(caller: Caller, subAgentId: subagent, task: task, label: label)));
        }

        private string BuildDescription(IReadOnlyList<SubAgentDefinition> definitions)
        {
            StringBuilder text = new();
            text.Append(value: "Start a background task. Returns task_id and agent. Matching paused work returns its " +
                               "id for an explicit continuation. The worker gets only the brief. Completion arrives " +
                               "as news. Types:");
            if (definitions == null || definitions.Count == 0)
            {
                text.Append(value: " none.");
                return text.ToString();
            }

            foreach (SubAgentDefinition definition in definitions)
                text.Append(value: "\n- ").Append(value: definition.Id).Append(value: ": ")
                    .Append(value: definition.Description);

            return text.ToString();
        }
    }

    /// <summary><c>agent_send</c>: messages or continues an open task by its id.</summary>
    public sealed class AgentSendTool : SubAgentTeamTool
    {
        private const string TaskIdDescription = "Task id from agent_start or hand-off news, e.g. t3.";

        private const string MessageParameterDescription = "What to tell it, complete in itself.";

        /// <summary>Creates the tool.</summary>
        public AgentSendTool(SubAgentTeam team, string name = SubAgentTeamToolNames.Send)
            : this(team: team, name: name, caller: null)
        {
        }

        internal AgentSendTool(SubAgentTeam team, string name, SubAgentMember caller)
            : base(team: team, name: name, defaultName: SubAgentTeamToolNames.Send, caller: caller)
        {
        }

        /// <inheritdoc />
        public override string Description =>
            "Message or continue an open task by task_id. A working sub-agent gets the message at its next turn. " +
            "A paused sub-agent continues with its task history.";

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(
            ("task_id", "string", true, TaskIdDescription),
            ("message", "string", true, MessageParameterDescription));

        /// <inheritdoc />
        public override AIFunction CreateAIFunction()
        {
            Func<string, string, CancellationToken, Task<string>> func = ExecuteTaskAsync;
            return AIFunctionFactory.Create(method: func,
                options: new AIFunctionFactoryOptions { Name = Name, Description = Description });
        }

        /// <summary>Sends a host message by worker name.</summary>
        public Task<string> ExecuteAsync(
            string agent,
            string message,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.Send(agent: agent, message: message)
                : Team.SendAs(caller: Caller, agent: agent, message: message)));
        }

        /// <summary>Messages or continues a task by its id.</summary>
        public Task<string> ExecuteTaskAsync(
            [Description(description: TaskIdDescription)] string task_id,
            [Description(description: MessageParameterDescription)] string message,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.SendTask(taskId: task_id, message: message)
                : Team.SendTaskAs(caller: Caller, taskId: task_id, message: message)));
        }
    }

    /// <summary><c>agent_read</c>: lists the sub-agents, or reads one's state and its new output.</summary>
    public sealed class AgentReadTool : SubAgentTeamTool
    {
        private const string AgentParameterDescription = "Optional sub-agent name.";

        private const string TaskIdDescription = "Optional task id, e.g. t3.";

        private const string CursorParameterDescription = "Cursor from your last read; only newer output comes.";

        /// <summary>Creates the tool.</summary>
        public AgentReadTool(SubAgentTeam team, string name = SubAgentTeamToolNames.Read)
            : this(team: team, name: name, caller: null)
        {
        }

        internal AgentReadTool(SubAgentTeam team, string name, SubAgentMember caller)
            : base(team: team, name: name, defaultName: SubAgentTeamToolNames.Read, caller: caller)
        {
        }

        /// <inheritdoc />
        public override string Description =>
            "List your sub-agents and task ids, or read one by task_id or agent. Cursor selects newer output. " +
            "Do not poll. You are told when one finishes.";

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(
            ("agent", "string", false, AgentParameterDescription),
            ("cursor", "integer", false, CursorParameterDescription),
            ("task_id", "string", false, TaskIdDescription));

        /// <inheritdoc />
        public override AIFunction CreateAIFunction()
        {
            Func<string, int, string, CancellationToken, Task<string>> func = ExecuteToolAsync;
            return AIFunctionFactory.Create(method: func,
                options: new AIFunctionFactoryOptions { Name = Name, Description = Description });
        }

        /// <summary>Reads and returns the JSON tool result.</summary>
        public Task<string> ExecuteAsync(
            string agent = "",
            int cursor = 0,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.Read(agent: agent, cursor: cursor)
                : Team.ReadAs(caller: Caller, agent: agent, cursor: cursor)));
        }

        private Task<string> ExecuteToolAsync(
            [Description(description: AgentParameterDescription)] string agent = "",
            [Description(description: CursorParameterDescription)] int cursor = 0,
            [Description(description: TaskIdDescription)] string task_id = "",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(value: task_id))
                return ExecuteAsync(agent: agent, cursor: cursor, cancellationToken: cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.ReadTask(taskId: task_id, cursor: cursor)
                : Team.ReadTaskAs(caller: Caller, taskId: task_id, cursor: cursor)));
        }
    }

    /// <summary><c>agent_stop</c>: stops a sub-agent and returns its last answer; it stays continuable.</summary>
    public sealed class AgentStopTool : SubAgentTeamTool
    {
        private const string TaskIdDescription = "Task id from agent_start or hand-off news, e.g. t3.";
        private const string ReasonDescription = "Use done_by_lead after doing the work yourself, or abandoned to close without success.";

        /// <summary>Creates the tool.</summary>
        public AgentStopTool(SubAgentTeam team, string name = SubAgentTeamToolNames.Stop)
            : this(team: team, name: name, caller: null)
        {
        }

        internal AgentStopTool(SubAgentTeam team, string name, SubAgentMember caller)
            : base(team: team, name: name, defaultName: SubAgentTeamToolNames.Stop, caller: caller)
        {
        }

        /// <inheritdoc />
        public override string Description =>
            "Stop a task by task_id and return the last answer. Optional reason closes the task. With no reason, " +
            Options.SendToolName + " continues it.";

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(("task_id", "string", true, TaskIdDescription),
            ("reason", "string", false, ReasonDescription));

        /// <inheritdoc />
        public override AIFunction CreateAIFunction()
        {
            Func<string, string, CancellationToken, Task<string>> func = ExecuteTaskAsync;
            return AIFunctionFactory.Create(method: func,
                options: new AIFunctionFactoryOptions { Name = Name, Description = Description });
        }

        /// <summary>Stops the sub-agent and returns the JSON tool result.</summary>
        public Task<string> ExecuteAsync(string agent, CancellationToken cancellationToken = default) =>
            ExecuteAsync(agent: agent, reason: "", cancellationToken: cancellationToken);

        /// <summary>Stops the sub-agent and records an optional resolution.</summary>
        public Task<string> ExecuteAsync(string agent, string reason, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.Stop(agent: agent, reason: reason)
                : Team.StopAs(caller: Caller, agent: agent, reason: reason)));
        }

        /// <summary>Stops or closes a task by its id.</summary>
        public Task<string> ExecuteTaskAsync(
            [Description(description: TaskIdDescription)] string task_id,
            [Description(description: ReasonDescription)] string reason = "",
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: Finish(result: Caller == null
                ? Team.StopTask(taskId: task_id, reason: reason)
                : Team.StopTaskAs(caller: Caller, taskId: task_id, reason: reason)));
        }
    }
}
