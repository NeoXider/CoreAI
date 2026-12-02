using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Data that ranks discovered model ids: which chat families come first, which tiers come first within one version,
    /// and which prefixes mark special-purpose models (images, audio, embeddings). A host replaces or edits it; nothing
    /// here is a price or a quality claim, and no provider is named outside this data.
    /// </summary>
    public sealed class LlmModelRanking
    {
        /// <summary>Creates a ranking; null lists use the default data.</summary>
        public LlmModelRanking(IEnumerable<string> familyOrder = null, IEnumerable<string> specializedPrefixes = null,
            IEnumerable<string> tierOrder = null)
        {
            FamilyOrder = Normalize(values: familyOrder ?? DefaultFamilyOrder);
            SpecializedPrefixes = Normalize(values: specializedPrefixes ?? DefaultSpecializedPrefixes);
            TierOrder = Normalize(values: tierOrder ?? DefaultTierOrder);
        }

        /// <summary>Family prefixes in display order; a model of an earlier family sorts first.</summary>
        public IReadOnlyList<string> FamilyOrder { get; }

        /// <summary>Prefixes of models that are not chat models; they sort last and are never hidden.</summary>
        public IReadOnlyList<string> SpecializedPrefixes { get; }

        /// <summary>Tier words in display order within one version (<c>sol</c> before <c>terra</c>); unlisted tiers come last.</summary>
        public IReadOnlyList<string> TierOrder { get; }

        /// <summary>A copy of this ranking with <paramref name="tierOrder"/> as its tier table.</summary>
        public LlmModelRanking WithTierOrder(IEnumerable<string> tierOrder)
        {
            return new LlmModelRanking(familyOrder: FamilyOrder, specializedPrefixes: SpecializedPrefixes,
                tierOrder: tierOrder);
        }

        private static readonly string[] DefaultFamilyOrder =
        {
            "gpt", "o", "claude", "gemini", "grok", "deepseek", "kimi", "qwen", "glm", "mistral", "llama", "gemma", "phi"
        };

        private static readonly string[] DefaultSpecializedPrefixes =
        {
            "chatgpt-image", "dall-e", "gpt-image", "gpt-audio", "gpt-live", "gpt-realtime", "gpt-transcribe",
            "gpt-translate", "gpt-4o-audio", "gpt-4o-mini-audio", "gpt-4o-realtime", "gpt-4o-mini-realtime",
            "gpt-4o-transcribe", "gpt-4o-mini-transcribe", "gpt-4o-mini-tts", "omni-moderation", "text-embedding",
            "embedding", "tts", "whisper", "moderation", "rerank"
        };

        private static readonly string[] DefaultTierOrder =
        {
            "astra", "fable", "opus", "sol", "sonnet", "terra", "luna", "haiku", "ultra", "max", "pro", "plus",
            "large", "medium", "flash", "small", "mini", "nano", "lite"
        };

        // WHY after the arrays: static initializers run in text order, and the default reads them.
        /// <summary>The default data, shared and immutable.</summary>
        public static LlmModelRanking Default { get; } = new();

        private static IReadOnlyList<string> Normalize(IEnumerable<string> values)
        {
            List<string> list = new();
            foreach (string value in values)
                if (!string.IsNullOrWhiteSpace(value: value))
                    list.Add(item: value.Trim().ToLowerInvariant());
            return list.AsReadOnly();
        }
    }

    /// <summary>
    /// Orders and filters the model ids a server reports. <see cref="Order"/> is every id in the
    /// <see cref="LlmModelListArranger"/> order with nothing hidden; a picker that hides superseded models uses
    /// <see cref="LlmModelLists.Arranger"/> instead.
    /// </summary>
    public static class LlmDiscoveredModelOrder
    {
        /// <summary>Distinct, non-empty ids in display order, superseded ones included.</summary>
        public static IReadOnlyList<string> Order(IEnumerable<string> models, string currentModel = "",
            LlmModelRanking ranking = null)
        {
            return new LlmModelListArranger(ranking: ranking, hideSuperseded: false)
                .Arrange(models: models, selectedModel: currentModel).All;
        }

        /// <summary>
        /// The ids that contain every whitespace-separated word of <paramref name="query"/> (ignoring case), in the
        /// given order, at most <paramref name="limit"/> of them; zero or less means no limit.
        /// </summary>
        public static IReadOnlyList<string> Filter(IReadOnlyList<string> ordered, string query, int limit = 0)
        {
            List<string> result = new();
            if (ordered == null) return result.AsReadOnly();

            string[] words = (query ?? "").Split(separator: (char[])null, options: StringSplitOptions.RemoveEmptyEntries);
            foreach (string model in ordered)
            {
                bool match = true;
                foreach (string word in words)
                    if (model.IndexOf(value: word, comparisonType: StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        match = false;
                        break;
                    }

                if (!match) continue;

                result.Add(item: model);
                if (limit > 0 && result.Count >= limit) break;
            }

            return result.AsReadOnly();
        }
    }
}
