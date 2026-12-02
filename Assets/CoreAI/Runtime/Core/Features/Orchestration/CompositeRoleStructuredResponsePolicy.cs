using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Delegates structured-response validation to role-specific policies.
    /// </summary>
    public sealed class CompositeRoleStructuredResponsePolicy : IRoleStructuredResponsePolicy
    {
        private readonly Dictionary<string, IRoleStructuredResponsePolicy> _policies;
        private readonly IRoleStructuredResponsePolicy _fallback;

        /// <summary>
        /// Initializes a new instance of CompositeRoleStructuredResponsePolicy.
        /// </summary>
        public CompositeRoleStructuredResponsePolicy()
        {
            _policies = new Dictionary<string, IRoleStructuredResponsePolicy>
            {
                { BuiltInAgentRoleIds.Agent, new AgentResponsePolicy() },
                { ExampleAgentRoleIds.Creator, new CreatorResponsePolicy() },
                { BuiltInAgentRoleIds.Analyzer, new AnalyzerResponsePolicy() },
                { BuiltInAgentRoleIds.AiNpc, new AINpcResponsePolicy() },
                { BuiltInAgentRoleIds.PlainChat, new PlayerChatResponsePolicy() },
                { BuiltInAgentRoleIds.SmartChat, new PlayerChatResponsePolicy() }
            };
            _fallback = new NoOpRoleStructuredResponsePolicy();
        }

        /// <inheritdoc />
        public bool ShouldValidate(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return _fallback.ShouldValidate(roleId: roleId);

            return _policies.TryGetValue(key: roleId, value: out IRoleStructuredResponsePolicy policy)
                ? policy.ShouldValidate(roleId: roleId)
                : _fallback.ShouldValidate(roleId: roleId);
        }

        /// <inheritdoc />
        public bool TryValidate(string roleId, string rawContent, out string failureReason)
        {
            if (string.IsNullOrWhiteSpace(value: roleId))
                return _fallback.TryValidate(roleId: roleId, rawContent: rawContent, failureReason: out failureReason);

            if (_policies.TryGetValue(key: roleId, value: out IRoleStructuredResponsePolicy policy))
                return policy.TryValidate(roleId: roleId, rawContent: rawContent, failureReason: out failureReason);

            return _fallback.TryValidate(roleId: roleId, rawContent: rawContent, failureReason: out failureReason);
        }

        /// <summary>
        /// Returns the structured-response policy registered for a role, or the fallback policy.
        /// </summary>
        public IRoleStructuredResponsePolicy GetPolicy(string roleId)
        {
            return _policies.TryGetValue(key: roleId, value: out IRoleStructuredResponsePolicy policy)
                ? policy
                : _fallback;
        }

        /// <summary>
        /// Registers or replaces the structured-response policy for a role.
        /// </summary>
        public void RegisterPolicy(string roleId, IRoleStructuredResponsePolicy policy)
        {
            _policies[key: roleId] = policy;
        }
    }
}
