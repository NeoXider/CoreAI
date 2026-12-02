using System;
using System.Collections.Generic;
using CoreAI.Ai;
using UnityEngine;

namespace CoreAI.Infrastructure.Prompts
{
    /// <summary>
    /// Loads agent system prompts from Unity Resources.
    /// </summary>
    public sealed class ResourcesAgentSystemPromptProvider : IAgentSystemPromptProvider
    {
        private readonly Dictionary<string, string> _prompts;

        /// <param name="resourcePathPrefix">The resource path prefix value.</param>
        public ResourcesAgentSystemPromptProvider(string resourcePathPrefix)
        {
            string resourcePathPrefixValue =
                resourcePathPrefix?.Trim().TrimEnd(trimChar: '/') ?? "AgentPrompts/System";
            _prompts = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
            TextAsset[] assets = Resources.LoadAll<TextAsset>(path: resourcePathPrefixValue);
            foreach (TextAsset asset in assets)
                if (asset != null && !string.IsNullOrWhiteSpace(value: asset.text))
                    _prompts[key: asset.name] = asset.text;
        }

        /// <inheritdoc />
        public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
        {
            systemPrompt = null;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            return _prompts.TryGetValue(key: roleId.Trim(), value: out systemPrompt);
        }
    }
}
