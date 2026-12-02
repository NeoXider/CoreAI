using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class DefaultContextBudgetPolicyEditModeTests
    {
        [Test]
        public void Compute_ContextRetryLevelOne_UsesSeventyFivePercentHistoryBudget()
        {
            DefaultContextBudgetPolicy policy = new();
            HeuristicTokenEstimator estimator = new();
            ContextBudgetRequest levelZeroRequest = new()
            {
                MaxContextTokens = 4096,
                MaxOutputTokens = 512,
                ContextRetryLevel = 0
            };
            ContextBudgetRequest levelOneRequest = new()
            {
                MaxContextTokens = 4096,
                MaxOutputTokens = 512,
                ContextRetryLevel = 1
            };

            ContextBudget levelZero = policy.Compute(request: levelZeroRequest, estimator: estimator);
            ContextBudget levelOne = policy.Compute(request: levelOneRequest, estimator: estimator);

            Assert.That(
                actual: (double)levelOne.HistoryTokenBudget / levelZero.HistoryTokenBudget,
                expression: Is.EqualTo(expected: 0.75d).Within(amount: 0.01d));
        }

        [Test]
        public void ResolveSummaryTokenBudget_SplitsTheConversationAllowance_AndNeverExceedsIt()
        {
            // WHY: the summary used to travel outside every budget; an explicit cap of 0 ("no cap") made
            // it unbounded. The reserve is a third of the allowance, an explicit cap only lowers it.
            Assert.AreEqual(expected: 3000,
                actual: DefaultContextBudgetPolicy.ResolveSummaryTokenBudget(conversationTokenBudget: 9000,
                    explicitSummaryCap: 0),
                message: "Zero cap: the summary reserve is bounded by the allowance share, not unlimited.");
            Assert.AreEqual(expected: 2048,
                actual: DefaultContextBudgetPolicy.ResolveSummaryTokenBudget(conversationTokenBudget: 9000,
                    explicitSummaryCap: 2048),
                message: "A smaller explicit cap wins.");
            Assert.AreEqual(expected: 3000,
                actual: DefaultContextBudgetPolicy.ResolveSummaryTokenBudget(conversationTokenBudget: 9000,
                    explicitSummaryCap: 100_000),
                message: "A larger explicit cap cannot push the summary past its share of the allowance.");
            Assert.AreEqual(expected: 0,
                actual: DefaultContextBudgetPolicy.ResolveSummaryTokenBudget(conversationTokenBudget: 0,
                    explicitSummaryCap: 0));

            DefaultContextBudgetPolicy policy = new();
            ContextBudget budget = policy.Compute(
                request: new ContextBudgetRequest { MaxContextTokens = 40192, MaxOutputTokens = 512 },
                estimator: new HeuristicTokenEstimator());
            int summary =
                DefaultContextBudgetPolicy.ResolveSummaryTokenBudget(conversationTokenBudget: budget.HistoryTokenBudget,
                    explicitSummaryCap: 0);
            Assert.Greater(arg1: summary, arg2: 0);
            Assert.LessOrEqual(
                arg1: summary + (budget.HistoryTokenBudget - summary) + budget.EstimatedFixedPromptTokens +
                      budget.ReservedForCompletion + budget.ReservedSlackTokens,
                arg2: budget.MaxContextTokens,
                message: "Summary reserve + recent tail + fixed prompt + completion reserve must fit the window.");
        }
    }
}
