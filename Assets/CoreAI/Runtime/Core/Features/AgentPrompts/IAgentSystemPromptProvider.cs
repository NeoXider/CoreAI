using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Defines the contract for agent system prompt provider implementations.
    /// </summary>
    public interface IAgentSystemPromptProvider
    {
        /// <summary>Attempts to resolve the base system prompt for an agent role.</summary>
        bool TryGetSystemPrompt(string roleId, out string systemPrompt);
    }

    /// <summary>
    /// Optional companion contract for prompt providers that can enumerate configured role ids.
    /// </summary>
    public interface IAgentRoleIdProvider
    {
        /// <summary>Returns role ids configured by this provider.</summary>
        IReadOnlyList<string> GetKnownRoleIds();
    }

    /// <summary>
    /// Combines multiple system prompt providers in priority order.
    /// </summary>
    public sealed class ChainedAgentSystemPromptProvider : IAgentSystemPromptProvider, IAgentRoleIdProvider
    {
        private readonly IReadOnlyList<IAgentSystemPromptProvider> _chain;

        /// <param name="chain">The chain value.</param>
        public ChainedAgentSystemPromptProvider(IReadOnlyList<IAgentSystemPromptProvider> chain)
        {
            _chain = chain;
        }

        /// <inheritdoc />
        public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
        {
            foreach (IAgentSystemPromptProvider p in _chain)
                if (p.TryGetSystemPrompt(roleId: roleId, systemPrompt: out string s) &&
                    !string.IsNullOrWhiteSpace(value: s))
                {
                    systemPrompt = s.Trim();
                    return true;
                }

            systemPrompt = null;
            return false;
        }

        /// <inheritdoc />
        public IReadOnlyList<string> GetKnownRoleIds()
        {
            List<string> roleIds = new();
            foreach (IAgentSystemPromptProvider provider in _chain)
            {
                if (provider is not IAgentRoleIdProvider roleIdProvider) continue;

                IReadOnlyList<string> known = roleIdProvider.GetKnownRoleIds();
                if (known == null) continue;

                for (int i = 0; i < known.Count; i++) AddUnique(values: roleIds, value: known[index: i]);
            }

            return roleIds;
        }

        private static void AddUnique(List<string> values, string value)
        {
            if (string.IsNullOrWhiteSpace(value: value)) return;

            string trimmed = value.Trim();
            for (int i = 0; i < values.Count; i++)
                if (values[index: i] == trimmed)
                    return;

            values.Add(item: trimmed);
        }
    }

    /// <summary>
    /// Built-in fallback system prompt provider for known CoreAI roles and the example roles
    /// (<see cref="ExampleAgentRolePrompts"/>), so a manifest or Resources override of either keeps winning.
    /// </summary>
    public sealed class BuiltInDefaultAgentSystemPromptProvider : IAgentSystemPromptProvider, IAgentRoleIdProvider
    {
        /// <inheritdoc />
        public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
        {
            string basePrompt = roleId switch
            {
                ExampleAgentRoleIds.Creator => ExampleAgentRolePrompts.Creator,
                BuiltInAgentRoleIds.Analyzer => BuiltInAgentSystemPromptTexts.Analyzer,
                BuiltInAgentRoleIds.Agent => BuiltInAgentSystemPromptTexts.Agent,
                BuiltInAgentRoleIds.AiNpc => BuiltInAgentSystemPromptTexts.AiNpc,
                BuiltInAgentRoleIds.PlainChat => BuiltInAgentSystemPromptTexts.PlainChat,
                BuiltInAgentRoleIds.SmartChat => BuiltInAgentSystemPromptTexts.SmartChat,
                _ => FallbackPrompt(roleId: roleId)
            };
            // or every orchestrator request duplicates it (built-in strings are raw role prompts).
            systemPrompt = basePrompt;
            return true;
        }

        /// <inheritdoc />
        public IReadOnlyList<string> GetKnownRoleIds()
        {
            return BuiltInAgentRoleIds.AllBuiltInRoles;
        }

        /// <summary>True when <paramref name="prompt"/> is the generic text this provider writes for an undefined role.</summary>
        public static bool IsFallbackPrompt(string roleId, string prompt)
        {
            return string.Equals(a: prompt?.Trim(), b: FallbackPrompt(roleId: roleId?.Trim()),
                comparisonType: System.StringComparison.Ordinal);
        }

        private static string FallbackPrompt(string roleId)
        {
            return $"You are agent \"{roleId}\" in CoreAI. Follow the user message and any session hints; prefer structured output when the game requests it.";
        }
    }
}
