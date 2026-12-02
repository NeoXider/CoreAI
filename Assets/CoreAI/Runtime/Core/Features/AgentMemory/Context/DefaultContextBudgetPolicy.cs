using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Reserves completion headroom plus fixed prompt, assigns remaining tokens to the conversation
    /// (rolling summary plus recent chat history; <see cref="ResolveSummaryTokenBudget"/> splits the two).
    /// On each <see cref="ContextBudgetRequest.ContextRetryLevel"/>, drops roughly 25% more of that allowance.
    /// </summary>
    public sealed class DefaultContextBudgetPolicy : IContextBudgetPolicy
    {
        private const int MinHistoryBudget = 32;
        private const int MinCompletionReserve = 64;
        private const int SlackDefault = 64;
        private const double ContextRetryHistoryFactor = 0.75d;
        private const int SummaryShareDivisor = 3;

        /// <summary>
        /// Splits the conversation allowance (<see cref="ContextBudget.HistoryTokenBudget"/>) into the part
        /// reserved for the rolling summary; the remainder is the recent-tail budget, so summary and tail
        /// together never exceed the allowance. The summary gets a third, or the explicit cap when smaller.
        /// </summary>
        public static int ResolveSummaryTokenBudget(int conversationTokenBudget, int explicitSummaryCap)
        {
            int share = Math.Max(val1: 0, val2: conversationTokenBudget) / SummaryShareDivisor;
            return explicitSummaryCap > 0 ? Math.Min(val1: explicitSummaryCap, val2: share) : share;
        }

        /// <inheritdoc />
        public ContextBudget Compute(ContextBudgetRequest request, ITokenEstimator estimator)
        {
            estimator ??= new HeuristicTokenEstimator();
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            int maxCtx = Math.Max(val1: 256,
                val2: request.MaxContextTokens <= 0
                    ? CoreAISettings.DefaultContextWindowTokens
                    : request.MaxContextTokens);
            int reservedCompletion =
                ResolveCompletionReserve(maxContext: maxCtx, maxOutputTokens: request.MaxOutputTokens);

            int systemEst = estimator.EstimateText(text: request.SystemPrompt ?? "");
            int userEst = estimator.EstimateText(text: request.UserPayload ?? "") +
                          Math.Max(val1: 0, val2: request.InlinedAttachmentTokens);
            int toolsEst = EstimateToolsTokens(tools: request.Tools, estimator: estimator);
            int slack = SlackDefault;
            int fixedTotal = systemEst + userEst + toolsEst + slack;

            int usable = maxCtx - reservedCompletion - fixedTotal;
            if (usable < MinHistoryBudget)
            {
                slack = Math.Max(val1: 0, val2: slack + usable - MinHistoryBudget);
                fixedTotal = systemEst + userEst + toolsEst + slack;
                usable = maxCtx - reservedCompletion - fixedTotal;
            }

            int historyBudget = Math.Max(val1: MinHistoryBudget, val2: usable);
            if (request.ContextRetryLevel >= 1)
            {
                double retryFactor = Math.Pow(x: ContextRetryHistoryFactor, y: request.ContextRetryLevel);
                historyBudget = Math.Max(val1: MinHistoryBudget, val2: (int)Math.Round(a: historyBudget * retryFactor));
            }

            return new ContextBudget(
                maxContextTokens: maxCtx,
                reservedForCompletion: reservedCompletion,
                estimatedFixedPromptTokens: systemEst + userEst + toolsEst,
                historyTokenBudget: historyBudget,
                reservedSlackTokens: slack);
        }

        private static int ResolveCompletionReserve(int maxContext, int? maxOutputTokens)
        {
            if (maxOutputTokens.HasValue && maxOutputTokens.Value > 0)
                return Math.Clamp(value: maxOutputTokens.Value, min: MinCompletionReserve, max: maxContext / 2);

            int quarter = Math.Max(val1: MinCompletionReserve, val2: maxContext / 4);
            return Math.Min(val1: quarter, val2: maxContext / 2);
        }

        /// <summary>Estimates the expanded callable schemas of an already request-filtered tool list.</summary>
        public static int EstimateToolsTokens(IReadOnlyList<ILlmTool> tools, ITokenEstimator estimator)
        {
            if (tools == null || tools.Count == 0) return 0;

            int sum = 0;
            estimator ??= new HeuristicTokenEstimator();
            foreach (SkillToolDescriptor descriptor in SkillSetToolResolver.BuildToolDescriptors(tools: tools))
            {
                sum += estimator.EstimateText(text: descriptor.Name ?? "");
                sum += estimator.EstimateText(text: descriptor.Description ?? "");
                sum += estimator.EstimateText(text: descriptor.ParametersSchema ?? "");
                sum += 8;
            }

            return sum;
        }
    }
}
