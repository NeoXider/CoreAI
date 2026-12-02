using System;
using CoreAI.Ai;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Resolves provider dialects without network access or host dependencies.</summary>
    public static class LlmReasoningDialectResolver
    {
        /// <summary>Resolves the internal inheritance sentinel without overriding explicit Off or legacy switches.</summary>
        public static LlmReasoningEffort ResolveEffort(LlmReasoningEffort effort,
            LlmReasoningMode legacyMode = LlmReasoningMode.ProviderDefault,
            LlmReasoningEffort inherited = LlmReasoningEffort.Medium)
        {
            if (effort != LlmReasoningEffort.Default) return effort;
            if (legacyMode == LlmReasoningMode.Disabled) return LlmReasoningEffort.None;
            if (legacyMode == LlmReasoningMode.Enabled) return LlmReasoningEffort.Medium;
            return inherited == LlmReasoningEffort.Default ? LlmReasoningEffort.Medium : inherited;
        }

        /// <summary>Known Claude model families using adaptive thinking and output_config.effort.</summary>
        public static bool UsesAnthropicAdaptiveThinking(string model)
        {
            string id = (model ?? "").ToLowerInvariant().Replace(oldChar: '.', newChar: '-');
            return id.StartsWith(value: "claude-opus-4-6", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-opus-4-7", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-opus-4-8", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-opus-5", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-sonnet-4-6", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-sonnet-5", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-haiku-5-5", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-fable-", comparisonType: StringComparison.Ordinal) ||
                   id.StartsWith(value: "claude-mythos-", comparisonType: StringComparison.Ordinal);
        }

        /// <summary>Normalizes public provider roots without changing compatible servers' custom paths.</summary>
        public static string NormalizeBaseUrl(string apiBaseUrl)
        {
            string normalized = (apiBaseUrl ?? "").Trim().TrimEnd(trimChar: '/');
            if (Uri.TryCreate(uriString: normalized, uriKind: UriKind.Absolute, result: out Uri endpoint) &&
                (endpoint.Host.Equals(value: "api.openai.com", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                 endpoint.Host.Equals(value: "api.anthropic.com",
                     comparisonType: StringComparison.OrdinalIgnoreCase)) &&
                endpoint.AbsolutePath == "/")
                return normalized + "/v1";

            return normalized;
        }

        /// <summary>Whether the selected model uses the OpenAI reasoning schema, including through a proxy.</summary>
        public static bool IsOpenAiReasoningModel(string apiBaseUrl, string model)
        {
            ReadOnlySpan<char> id = model.AsSpan().Trim();
            bool reasoning = id.Length >= 2 && (id[0] == 'o' || id[0] == 'O') && char.IsDigit(c: id[1]) &&
                             (id.Length == 2 || id[2] == '-');
            if (id.StartsWith("gpt-".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                ReadOnlySpan<char> major = id.Slice(start: 4);
                int separator = major.IndexOfAny('-', '.');
                if (separator >= 0) major = major.Slice(start: 0, length: separator);
                reasoning = int.TryParse(s: major, result: out int generation) && generation >= 5;
            }
            return reasoning && Uri.TryCreate(uriString: apiBaseUrl, uriKind: UriKind.Absolute, result: out Uri endpoint) &&
                   !endpoint.Host.Equals(value: "openrouter.ai", comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether a public OpenAI GPT family predates reasoning controls.</summary>
        public static bool IsOpenAiNonReasoningModel(string apiBaseUrl, string model)
        {
            ReadOnlySpan<char> id = model.AsSpan().Trim();
            if (!id.StartsWith("gpt-".AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
            int end = 4;
            while (end < id.Length && char.IsDigit(c: id[end])) end++;
            return int.TryParse(s: id.Slice(start: 4, length: end - 4), result: out int generation) &&
                   generation < 5 && IsPublicOpenAi(apiBaseUrl: apiBaseUrl);
        }

        /// <summary>GPT-6 Sol and Luna require explicit Off for Chat Completions function tools.</summary>
        public static bool RequiresToolReasoningOff(string apiBaseUrl, string model)
        {
            string id = (model ?? "").Trim();
            return IsPublicOpenAi(apiBaseUrl: apiBaseUrl) &&
                   (IsModelFamily(id: id, family: "gpt-6-sol") || IsModelFamily(id: id, family: "gpt-6-luna"));
        }

        /// <summary>OpenAI GPT-6 models that require Responses for tools and a positive reasoning effort.</summary>
        public static bool RequiresResponsesForTools(string apiBaseUrl, string model)
        {
            string id = (model ?? "").Trim();
            return IsGpt62ReasoningModel(model: id) ||
                   (IsPublicOpenAi(apiBaseUrl: apiBaseUrl) &&
                   (IsModelFamily(id: id, family: "gpt-6-astra") ||
                    IsModelFamily(id: id, family: "gpt-6.1-sol") ||
                    IsModelFamily(id: id, family: "gpt-6.1-terra")));
        }

        /// <summary>Whether the unqualified OpenAI model ID uses GPT-6.2's request schema.</summary>
        internal static bool IsGpt62ReasoningModel(string model)
        {
            string id = (model ?? "").Trim();
            return IsModelFamily(id: id, family: "gpt-6.2-sol") || IsModelFamily(id: id, family: "gpt-6.2-astra");
        }

        private static bool IsModelFamily(string id, string family)
        {
            return id.StartsWith(value: family, comparisonType: StringComparison.OrdinalIgnoreCase) &&
                   (id.Length == family.Length || id[family.Length] == '-');
        }

        private static bool IsPublicOpenAi(string apiBaseUrl) =>
            Uri.TryCreate(uriString: apiBaseUrl, uriKind: UriKind.Absolute, result: out Uri endpoint) &&
            endpoint.Host.Equals(value: "api.openai.com", comparisonType: StringComparison.OrdinalIgnoreCase);

        /// <summary>Resolves Auto using an endpoint host, then the configured reasoning controls.</summary>
        public static LlmReasoningDialect Resolve(string apiBaseUrl, LlmReasoningDialect dialect,
            LlmReasoningEffort effort, LlmReasoningMode legacyMode = LlmReasoningMode.ProviderDefault)
        {
            if (dialect == LlmReasoningDialect.Off) return dialect;

            string host = Uri.TryCreate(uriString: apiBaseUrl, uriKind: UriKind.Absolute, result: out Uri endpoint)
                ? endpoint.Host.ToLowerInvariant()
                : "";
            if (host == "api.openai.com" ||
                host.EndsWith(value: ".openai.azure.com", comparisonType: StringComparison.Ordinal))
                return LlmReasoningDialect.OpenAi;

            if (host == "openrouter.ai") return LlmReasoningDialect.OpenRouter;

            if (host == "generativelanguage.googleapis.com") return LlmReasoningDialect.GeminiCompat;

            if (host == "api.anthropic.com") return LlmReasoningDialect.AnthropicCompat;

            if (host == "api.deepseek.com" || host == "api.groq.com") return LlmReasoningDialect.PassthroughEffort;

            if (dialect != LlmReasoningDialect.Auto) return dialect;

            if (host.StartsWith(value: "dashscope", comparisonType: StringComparison.Ordinal) ||
                host == "llmunity" || host.EndsWith(value: ".llmunity", comparisonType: StringComparison.Ordinal) ||
                (apiBaseUrl?.IndexOf(value: "llmunity", comparisonType: StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                return LlmReasoningDialect.QwenTemplate;

            return LlmReasoningDialect.PassthroughEffort;
        }
    }
}
