using System;
using System.Collections.Generic;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// How a sub-agent's tools are offered. Whatever is chosen, what a sub-agent may call is its definition's
    /// allowlist (<see cref="SubAgentDefinition.AllowedToolNames"/>) and the team's limits.
    /// </summary>
    public enum SubAgentToolSet
    {
        /// <summary>
        /// The default: a sub-agent of the lead's role is offered exactly the role's tools and the Team controls the
        /// lead has, so its request starts with the same bytes as the lead's and reuses the provider's prompt cache;
        /// a call outside its allowlist, or a Team control past its depth or quota, gets a typed refusal
        /// (<see cref="SubAgentToolCallGate"/>).
        /// </summary>
        SameAsLead = 0,

        /// <summary>
        /// The former behaviour: a sub-agent is offered only its allowlist, and the Team controls only while it may
        /// start sub-agents of its own. A smaller first request that shares no cached start with the lead.
        /// </summary>
        Reduced = 1
    }

    /// <summary>
    /// The call-time gate of one sub-agent run: a call to a tool outside its allowlist is refused with a sentence that
    /// says what to do instead. The Team controls are allowed here and refuse themselves when the depth or a quota
    /// says no.
    /// </summary>
    public sealed class SubAgentToolCallGate : ILlmToolCallGate
    {
        /// <summary>The refusal code of a tool this sub-agent may not call.</summary>
        public const string NotThisAgentsToolCode = "not_this_agents_tool";

        private readonly HashSet<string> _callable;
        private readonly string _subAgentId;
        private readonly ILlmToolCallGate _upstream;

        /// <summary>Creates the gate over <paramref name="callable"/> (ordinal) for sub-agent <paramref name="subAgentId"/>.</summary>
        public SubAgentToolCallGate(string subAgentId, IEnumerable<string> callable, ILlmToolCallGate upstream = null)
        {
            _upstream = upstream;
            _subAgentId = subAgentId?.Trim() ?? "";
            _callable = new HashSet<string>(comparer: StringComparer.Ordinal);
            if (callable != null)
                foreach (string name in callable)
                    if (!string.IsNullOrWhiteSpace(value: name))
                        _callable.Add(item: name.Trim());
        }

        /// <summary>The tools this gate lets run.</summary>
        public IReadOnlyCollection<string> CallableToolNames => _callable;

        /// <summary>A copy of this gate that also lets <paramref name="names"/> run.</summary>
        public SubAgentToolCallGate Allowing(IEnumerable<string> names)
        {
            List<string> all = new(collection: _callable);
            if (names != null) all.AddRange(collection: names);
            return new SubAgentToolCallGate(subAgentId: _subAgentId, callable: all, upstream: _upstream);
        }

        /// <inheritdoc />
        public LlmToolCallRefusal Check(string toolName) => Check(toolName: toolName, resolvedTool: null);

        internal static LlmToolCallRefusal CheckResolved(ILlmToolCallGate gate, string toolName, ILlmTool resolvedTool)
        {
            return gate switch
            {
                SubAgentToolCallGate subAgent => subAgent.Check(toolName: toolName, resolvedTool: resolvedTool),
                FinishTaskTool.CallGate finish => finish.Check(toolName: toolName, resolvedTool: resolvedTool),
                _ => gate?.Check(toolName: toolName)
            };
        }

        private LlmToolCallRefusal Check(string toolName, ILlmTool resolvedTool)
        {
            string name = toolName?.Trim() ?? "";
            // WHY: the model calls a wrapper's native function name, while the host can grant the registered wrapper.
            if (_callable.Contains(item: name) ||
                (resolvedTool is IAIFunctionsLlmTool && _callable.Contains(item: resolvedTool.Name)))
                return CheckResolved(gate: _upstream, toolName: name, resolvedTool: resolvedTool);

            return new LlmToolCallRefusal(code: NotThisAgentsToolCode,
                message: $"'{name}' is kept for the chat agent, not for this sub-agent ({_subAgentId}): do your part " +
                         $"with your other tools and say in your answer what the chat agent should do with '{name}'.");
        }
    }
}
