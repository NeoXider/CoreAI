using CoreAI.Ai;
using System.Collections.Generic;

namespace CoreAI.Infrastructure.Prompts
{
    /// <summary>Resolves agent system prompts from an AgentPrompts manifest.</summary>
    public sealed class ManifestAgentSystemPromptProvider : IAgentSystemPromptProvider, IAgentRoleIdProvider
    {
        private readonly AgentPromptsDefinition _definition;

        /// <param name="manifest">The manifest value.</param>
        public ManifestAgentSystemPromptProvider(AgentPromptsManifest manifest)
            : this(definition: manifest != null ? manifest.ToDefinition() : null)
        {
        }

        /// <param name="definition">Unity-free prompt snapshot.</param>
        public ManifestAgentSystemPromptProvider(AgentPromptsDefinition definition)
        {
            _definition = definition;
        }

        /// <inheritdoc />
        public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
        {
            systemPrompt = null;
            if (_definition == null || string.IsNullOrWhiteSpace(value: roleId)) return false;

            foreach (AgentPromptEntryDefinition e in _definition.EnumerateEntries())
            {
                if (e == null || string.IsNullOrWhiteSpace(value: e.RoleId) ||
                    string.IsNullOrWhiteSpace(value: e.SystemPrompt)) continue;

                if (e.RoleId.Trim() != roleId.Trim()) continue;

                systemPrompt = e.SystemPrompt;
                return true;
            }

            return false;
        }

        /// <inheritdoc />
        public IReadOnlyList<string> GetKnownRoleIds()
        {
            List<string> roleIds = new();
            if (_definition == null) return roleIds;

            foreach (AgentPromptEntryDefinition entry in _definition.EnumerateEntries())
            {
                if (entry == null || string.IsNullOrWhiteSpace(value: entry.RoleId)) continue;

                AddUnique(values: roleIds, value: entry.RoleId);
            }

            return roleIds;
        }

        private static void AddUnique(List<string> values, string value)
        {
            string trimmed = value?.Trim();
            if (string.IsNullOrWhiteSpace(value: trimmed)) return;

            for (int i = 0; i < values.Count; i++)
                if (values[index: i] == trimmed)
                    return;

            values.Add(item: trimmed);
        }
    }
}
