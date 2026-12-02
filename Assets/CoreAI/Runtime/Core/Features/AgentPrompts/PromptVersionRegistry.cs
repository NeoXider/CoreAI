using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Defines the contract for prompt version registry implementations.
    /// </summary>
    public interface IPromptVersionRegistry
    {
        /// <summary>Registers a new value or callback with the target runtime registry.</summary>
        string Register(string roleId, string promptText, string label = null);

        /// <summary>Active prompt version for the requested role.</summary>
        string GetActive(string roleId);

        /// <summary>Rolls the requested role back to its previous prompt version when available.</summary>
        bool Rollback(string roleId);

        /// <summary>Recorded prompt version history for the requested role.</summary>
        IReadOnlyList<PromptVersion> GetHistory(string roleId);

        /// <summary>Resolves the requested prompt variant, falling back to the active prompt when needed.</summary>
        string ResolveVariant(string roleId, string variantName = null);

        /// <summary>Adds or replaces a named prompt variant for the requested role.</summary>
        void AddVariant(string roleId, string variantName, string promptText);
    }

    /// <summary>Snapshot of one prompt version stored for a role.</summary>
    public sealed class PromptVersion
    {
        /// <summary>Unique identifier for this prompt version.</summary>
        public string VersionId { get; set; }

        /// <summary>Prompt text stored in this version.</summary>
        public string Text { get; set; }

        /// <summary>An optional label that describes this prompt version.</summary>
        public string Label { get; set; }

        /// <summary>UTC timestamp when this prompt version was created.</summary>
        public DateTime CreatedUtc { get; set; }

        /// <summary>Whether this prompt version is the active version.</summary>
        public bool IsActive { get; set; }
    }

    /// <summary>
    /// In-memory registry for prompt versions and named prompt variants.
    /// </summary>
    public sealed class InMemoryPromptVersionRegistry : IPromptVersionRegistry
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, List<PromptVersion>> _history = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, int> _activeIndex = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, Dictionary<string, string>> _variants =
            new(comparer: StringComparer.Ordinal);

        /// <inheritdoc />
        public string Register(string roleId, string promptText, string label = null)
        {
            if (string.IsNullOrEmpty(value: roleId))
                throw new ArgumentException(message: "roleId required", paramName: nameof(roleId));

            if (string.IsNullOrEmpty(value: promptText))
                throw new ArgumentException(message: "promptText required", paramName: nameof(promptText));

            lock (_lock)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<PromptVersion> list))
                {
                    list = new List<PromptVersion>();
                    _history[key: roleId] = list;
                }

                foreach (PromptVersion pv in list) pv.IsActive = false;

                string versionId = ComputeHash(input: promptText);
                PromptVersion version = new()
                {
                    VersionId = versionId,
                    Text = promptText,
                    Label = label ?? $"v{list.Count + 1}",
                    CreatedUtc = DateTime.UtcNow,
                    IsActive = true
                };

                list.Add(item: version);
                _activeIndex[key: roleId] = list.Count - 1;
                return versionId;
            }
        }

        /// <inheritdoc />
        public string GetActive(string roleId)
        {
            lock (_lock)
            {
                if (_history.TryGetValue(key: roleId, value: out List<PromptVersion> list) &&
                    _activeIndex.TryGetValue(key: roleId, value: out int idx) &&
                    idx >= 0 && idx < list.Count)
                    return list[index: idx].Text;

                return null;
            }
        }

        /// <inheritdoc />
        public bool Rollback(string roleId)
        {
            lock (_lock)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<PromptVersion> list) ||
                    !_activeIndex.TryGetValue(key: roleId, value: out int idx) ||
                    idx <= 0)
                    return false;

                list[index: idx].IsActive = false;
                idx--;
                list[index: idx].IsActive = true;
                _activeIndex[key: roleId] = idx;
                return true;
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<PromptVersion> GetHistory(string roleId)
        {
            lock (_lock)
            {
                if (_history.TryGetValue(key: roleId, value: out List<PromptVersion> list))
                    return new List<PromptVersion>(collection: list);

                return Array.Empty<PromptVersion>();
            }
        }

        /// <inheritdoc />
        public string ResolveVariant(string roleId, string variantName = null)
        {
            if (string.IsNullOrEmpty(value: variantName)) return GetActive(roleId: roleId);

            lock (_lock)
            {
                if (_variants.TryGetValue(key: roleId, value: out Dictionary<string, string> vars) &&
                    vars.TryGetValue(key: variantName, value: out string promptText))
                    return promptText;

                return GetActive(roleId: roleId);
            }
        }

        /// <inheritdoc />
        public void AddVariant(string roleId, string variantName, string promptText)
        {
            if (string.IsNullOrEmpty(value: roleId))
                throw new ArgumentException(message: "roleId required", paramName: nameof(roleId));

            if (string.IsNullOrEmpty(value: variantName))
                throw new ArgumentException(message: "variantName required", paramName: nameof(variantName));

            lock (_lock)
            {
                if (!_variants.TryGetValue(key: roleId, value: out Dictionary<string, string> vars))
                {
                    vars = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
                    _variants[key: roleId] = vars;
                }

                vars[key: variantName] = promptText;
            }
        }

        private static string ComputeHash(string input)
        {
            // Simple deterministic hash for version tracking
            unchecked
            {
                int hash = 17;
                foreach (char c in input) hash = hash * 31 + c;

                return hash.ToString(format: "x8");
            }
        }
    }
}
