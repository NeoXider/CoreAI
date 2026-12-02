using System;
using System.Collections.Generic;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Published text-token rates in USD per million tokens.</summary>
    public sealed class LlmModelPrice
    {
        public LlmModelPrice(string host, string model, double input, double? cachedInput, double output)
        {
            Host = host;
            Model = model;
            Rates = new LlmTokenPrices { Input = input, CacheRead = cachedInput, Output = output };
        }

        public string Host { get; }
        public string Model { get; }
        internal LlmTokenPrices Rates { get; }
    }

    /// <summary>A host-replaceable snapshot of published text-token rates.</summary>
    public sealed class LlmPriceTable
    {
        private readonly Dictionary<(string Host, string Model), LlmTokenPrices> _rates = new();

        public LlmPriceTable(DateTimeOffset asOf, IEnumerable<LlmModelPrice> prices)
        {
            AsOf = asOf;
            foreach (LlmModelPrice price in prices)
                _rates[key: (Normalize(value: price.Host), Normalize(value: price.Model))] = price.Rates;
        }

        public DateTimeOffset AsOf { get; }

        internal LlmTokenPrices Find(string host, string model)
        {
            _rates.TryGetValue(key: (Normalize(value: host), Normalize(value: model)), value: out LlmTokenPrices rates);
            return rates;
        }

        private static string Normalize(string value) => (value ?? "").Trim().ToLowerInvariant();
    }

    internal static class BuiltInLlmPrices
    {
        private const string OpenAi = "api.openai.com";
        private const string Anthropic = "api.anthropic.com";
        private const string Google = "generativelanguage.googleapis.com";

        // WHY: standard paid text rates for the short context tier as of the 2026-11-20 sprint snapshot.
        // WHY: OpenAI source is https://developers.openai.com/api/docs/pricing and the linked model pages.
        // WHY: Anthropic source is https://platform.claude.com/docs/en/about-claude/pricing.
        // WHY: Google source is https://ai.google.dev/gemini-api/docs/pricing.
        // WHY: OpenRouter publishes live per-token rates at https://openrouter.ai/api/v1/models.
        internal static readonly LlmPriceTable Table = new(
            asOf: new DateTimeOffset(year: 2026, month: 11, day: 20, hour: 0, minute: 0, second: 0, offset: TimeSpan.Zero),
            prices: new LlmModelPrice[]
            {
                new(host: OpenAi, model: "gpt-6.2-astra", input: 8, cachedInput: 0.4, output: 40),
                new(host: OpenAi, model: "gpt-6.2-sol", input: 2, cachedInput: 0.1, output: 10),
                new(host: OpenAi, model: "gpt-6.1-sol", input: 2, cachedInput: 0.1, output: 10),
                new(host: OpenAi, model: "gpt-6.1-terra", input: 1, cachedInput: 0.05, output: 5),
                new(host: OpenAi, model: "gpt-6-astra", input: 10, cachedInput: 1, output: 50),
                new(host: OpenAi, model: "gpt-6-sol", input: 2, cachedInput: 0.2, output: 10),
                new(host: OpenAi, model: "gpt-6-luna", input: 0.1, cachedInput: 0.01, output: 0.5),
                new(host: OpenAi, model: "gpt-5.6-sol", input: 4, cachedInput: 0.4, output: 20),
                new(host: OpenAi, model: "gpt-5.3-codex", input: 1.75, cachedInput: 0.175, output: 14),
                new(host: OpenAi, model: "gpt-5.2", input: 1.75, cachedInput: 0.175, output: 14),
                new(host: OpenAi, model: "gpt-5.2-2025-12-11", input: 1.75, cachedInput: 0.175, output: 14),
                new(host: OpenAi, model: "gpt-5-mini", input: 0.25, cachedInput: 0.025, output: 2),
                new(host: OpenAi, model: "gpt-4.1-mini", input: 0.40, cachedInput: 0.10, output: 1.60),
                new(host: OpenAi, model: "gpt-4.1-mini-2025-04-14", input: 0.40, cachedInput: 0.10, output: 1.60),
                new(host: OpenAi, model: "gpt-4o-mini", input: 0.15, cachedInput: 0.075, output: 0.60),
                new(host: OpenAi, model: "gpt-4o-mini-2024-07-18", input: 0.15, cachedInput: 0.075, output: 0.60),
                new(host: Anthropic, model: "claude-opus-4-8", input: 5, cachedInput: 0.5, output: 25),
                new(host: Anthropic, model: "claude-opus-4-7", input: 5, cachedInput: 0.5, output: 25),
                new(host: Anthropic, model: "claude-opus-4-6", input: 5, cachedInput: 0.5, output: 25),
                new(host: Anthropic, model: "claude-opus-4-5", input: 5, cachedInput: 0.5, output: 25),
                new(host: Anthropic, model: "claude-opus-4-5-20251101", input: 5, cachedInput: 0.5, output: 25),
                new(host: Anthropic, model: "claude-sonnet-5", input: 2, cachedInput: 0.2, output: 10),
                new(host: Anthropic, model: "claude-sonnet-5-5", input: 2, cachedInput: 0.10, output: 10),
                new(host: Anthropic, model: "claude-sonnet-4-6", input: 3, cachedInput: 0.3, output: 15),
                new(host: Anthropic, model: "claude-sonnet-4-5", input: 3, cachedInput: 0.3, output: 15),
                new(host: Anthropic, model: "claude-sonnet-4-5-20250929", input: 3, cachedInput: 0.3, output: 15),
                new(host: Anthropic, model: "claude-haiku-5-5", input: 0.1, cachedInput: 0.01, output: 0.5),
                new(host: Anthropic, model: "claude-haiku-4-5", input: 1, cachedInput: 0.1, output: 5),
                new(host: Anthropic, model: "claude-haiku-4-5-20251001", input: 1, cachedInput: 0.1, output: 5),
                new(host: Google, model: "gemini-4-hydrogen", input: 1.50, cachedInput: 0.075, output: 7.50),
                new(host: Google, model: "gemini-3.1-pro-preview", input: 2, cachedInput: 0.2, output: 12),
                new(host: Google, model: "gemini-3-flash-preview", input: 0.5, cachedInput: 0.05, output: 3),
                new(host: Google, model: "gemini-2.5-flash", input: 0.3, cachedInput: 0.03, output: 2.5)
            });
    }
}
