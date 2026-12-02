using System;
using System.Globalization;
using CoreAI.Infrastructure.Llm;

namespace CoreAI.Chat
{
    /// <summary>Live display settings, read on every format operation. Symbol changes do not convert prices.</summary>
    public sealed class CoreAiChatUsageOptions
    {
        public bool ShowUsage { get; set; } = true;
        public bool ShowCost { get; set; } = true;
        public string CurrencySymbol { get; set; } = "$";
        public bool ShowContextUsage { get; set; } = true;
        public int ContextWindowTokens { get; set; } = CoreAISettings.DefaultContextWindowTokens;
    }

    /// <summary>Pure, invariant-culture presentation of measured counters and cost estimates.</summary>
    public static class CoreAiChatUsageFormatter
    {
        public static string Format(CoreAiUsageSnapshot snapshot, CoreAiChatUsageOptions options)
        {
            return Format(snapshot: snapshot, options: options, separator: " | ", showUnreportedContext: false);
        }

        /// <summary>Prefix of the token row of <see cref="FormatMultiline"/>.</summary>
        public const string TokensRowPrefix = "Tokens:";

        /// <summary>Prefix of the cost row of <see cref="FormatMultiline"/>; a surface may hide rows by prefix.</summary>
        public const string CostRowPrefix = "Cost:";

        /// <summary>Prefix of the context row of <see cref="FormatMultiline"/>.</summary>
        public const string ContextRowPrefix = "Context:";

        private const string NoPrice = "no price set (enter prices in AI Settings > Statistics)";

        /// <summary>
        /// The chat overlay rows, one measure per line, each starting with its prefix so a surface can hide one:
        /// <c>Tokens:</c> measured counts, or "not reported yet" while the provider has sent none;
        /// <c>Cost:</c> a dated table estimate, player prices, or local usage;
        /// <c>Context:</c> the latest request's input against the model's capacity, or that the provider sets the
        /// capacity, or that it did not report input usage.
        /// </summary>
        public static string FormatMultiline(CoreAiUsageSnapshot snapshot, CoreAiChatUsageOptions options)
        {
            if (options == null) throw new ArgumentNullException(paramName: nameof(options));
            if (!options.ShowUsage || snapshot == null) return "";

            bool lastReported = Reported(amount: snapshot.LastTurn);
            bool reported = lastReported || Reported(amount: snapshot.Session);
            string text = TokensRowPrefix + " " + (reported
                ? (lastReported ? "last " + Counts(amount: snapshot.LastTurn) + " | " : "") +
                  "session " + Counts(amount: snapshot.Session)
                : "not reported yet");
            if (options.ShowCost)
            {
                string cost = snapshot.LastRequestIsLocal ? "free (local)" : "waiting for reported tokens";
                if (reported)
                    cost = !snapshot.LastTurn.EstimatedCost.HasValue && !snapshot.Session.EstimatedCost.HasValue
                        ? NoPrice
                        : (lastReported
                            ? "last " + FormatCost(amount: snapshot.LastTurn, currencySymbol: options.CurrencySymbol) + " | "
                            : "") + "session " + FormatCost(amount: snapshot.Session, currencySymbol: options.CurrencySymbol);
                text += "\n" + CostRowPrefix + " " + cost;
            }

            if (!options.ShowContextUsage) return text;

            string context = ContextRowPrefix + " not reported by the provider";
            if (snapshot.LastRequestPromptTokens != null)
            {
                long used = snapshot.LastRequestPromptTokens.Value;
                int window = snapshot.ContextWindowTokens ?? options.ContextWindowTokens;
                string usedText = used.ToString(format: "N0", provider: CultureInfo.InvariantCulture);
                context = window <= 0 || window >= CoreAISettings.UnlimitedContextWindowTokens
                    ? ContextRowPrefix + " " + usedText + " tokens; capacity set by the provider"
                    : ContextRowPrefix + " " + usedText + " of " +
                      window.ToString(format: "N0", provider: CultureInfo.InvariantCulture) + " tokens (" +
                      (used * 100d / window).ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + "%)";
            }

            return text + "\n" + context;
        }

        private static bool Reported(CoreAiUsageAmount amount)
        {
            LlmUsageCounters tokens = amount?.Tokens;
            return tokens != null && (tokens.Input > 0 || tokens.Output > 0);
        }

        private static string Counts(CoreAiUsageAmount amount)
        {
            LlmUsageCounters tokens = amount.Tokens;
            return Compact(tokens: tokens.Input) + " in / " + Compact(tokens: tokens.Output) + " out";
        }

        /// <summary>Prices are USD estimates. The currency symbol is presentation only.</summary>
        public static string FormatCost(CoreAiUsageAmount amount, string currencySymbol = "$")
        {
            if (amount.IsLocal) return "free (local)";
            if (!amount.EstimatedCost.HasValue) return NoPrice;
            string estimate = amount.PriceTableDate.HasValue
                ? " (estimate, table of " + amount.PriceTableDate.Value.ToString(format: "yyyy-MM-dd",
                    formatProvider: CultureInfo.InvariantCulture) + ")"
                : " (estimate)";
            return (currencySymbol ?? "") + FormatCost(value: amount.EstimatedCost.Value) + estimate;
        }

        private static string Format(CoreAiUsageSnapshot snapshot, CoreAiChatUsageOptions options,
            string separator, bool showUnreportedContext)
        {
            if (options == null) throw new ArgumentNullException(paramName: nameof(options));
            if (!options.ShowUsage || snapshot == null) return "";
            string text = "Session: " + FormatAmount(amount: snapshot.Session, options: options);
            if (Reported(amount: snapshot.LastTurn))
                text = "Last: " + FormatAmount(amount: snapshot.LastTurn, options: options) + separator + text;
            string context = FormatContext(snapshot: snapshot, options: options);
            if (context.Length == 0 && showUnreportedContext && options.ShowContextUsage)
                context = "Context: not reported";

            return context.Length == 0 ? text : text + separator + context;
        }

        /// <summary>Latest measured prompt occupancy; provider-managed windows never produce a percentage.</summary>
        public static string FormatContext(CoreAiUsageSnapshot snapshot, CoreAiChatUsageOptions options)
        {
            if (snapshot?.LastRequestPromptTokens == null || options?.ShowUsage != true ||
                !options.ShowContextUsage) return "";
            long used = snapshot.LastRequestPromptTokens.Value;
            int window = snapshot.ContextWindowTokens ?? options.ContextWindowTokens;
            string text = "Context: " + used.ToString(format: "N0", provider: CultureInfo.InvariantCulture);
            if (window <= 0 || window >= CoreAISettings.UnlimitedContextWindowTokens) return text + " tokens";
            return text + " / " + window.ToString(format: "N0", provider: CultureInfo.InvariantCulture) + " (" +
                   (used * 100d / window).ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + "%)";
        }

        private static string FormatAmount(CoreAiUsageAmount amount, CoreAiChatUsageOptions options)
        {
            LlmUsageCounters tokens = amount.Tokens;
            string text = Compact(tokens: tokens.Input) + " in / " + Compact(tokens: tokens.Output) + " out";
            if (options.ShowCost)
                text += " - " + FormatCost(amount: amount, currencySymbol: options.CurrencySymbol);
            return text;
        }

        private static string FormatCost(double value)
        {
            string format = value > 0d && value < 0.01d ? "0.00######" : "0.00";
            return value.ToString(format: format, provider: CultureInfo.InvariantCulture);
        }

        private static string Compact(long tokens)
        {
            // WHY: this domain format uses lowercase k and invariant decimals without a gameplay toolkit dependency.
            if (tokens >= 1000000000)
                return (tokens / 1000000000d).ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + "b";
            if (tokens >= 1000000)
                return (tokens / 1000000d).ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + "m";
            if (tokens >= 1000)
                return (tokens / 1000d).ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + "k";
            return tokens.ToString(provider: CultureInfo.InvariantCulture);
        }
    }
}
