using CoreAI.Diagnostics;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="TokenBudgetCalculator"/>: session token accounting,
    /// rolling-window aggregation, and cost estimation behind the token-budget overlay.
    /// </summary>
    [TestFixture]
    public sealed class TokenBudgetCalculatorEditModeTests
    {
        [Test]
        public void RecordUsage_AccumulatesSessionTotalsAndLastRequest()
        {
            TokenBudgetCalculator calc = new();

            calc.RecordUsage(promptTokens: 100, completionTokens: 50, totalTokens: 150, timestampSeconds: 0d);
            calc.RecordUsage(promptTokens: 200, completionTokens: 100, totalTokens: 300, timestampSeconds: 1d);

            Assert.AreEqual(expected: 2, actual: calc.TotalRequests);
            Assert.AreEqual(expected: 2, actual: calc.RequestsWithUsage);
            Assert.AreEqual(expected: 300, actual: calc.TotalPromptTokens);
            Assert.AreEqual(expected: 150, actual: calc.TotalCompletionTokens);
            Assert.AreEqual(expected: 450, actual: calc.TotalTokens);
            Assert.AreEqual(expected: 200, actual: calc.LastPromptTokens);
            Assert.AreEqual(expected: 100, actual: calc.LastCompletionTokens);
            Assert.AreEqual(expected: 300, actual: calc.LastTotalTokens);
            Assert.AreEqual(expected: 225d, actual: calc.AverageTokensPerRequest, delta: 0.001d);
        }

        [Test]
        public void RecordUsage_MissingTotal_DerivedFromPromptAndCompletion()
        {
            TokenBudgetCalculator calc = new();

            calc.RecordUsage(promptTokens: 80, completionTokens: 20, totalTokens: null, timestampSeconds: 0d);

            Assert.AreEqual(expected: 100, actual: calc.TotalTokens);
            Assert.AreEqual(expected: 100, actual: calc.LastTotalTokens);
        }

        [Test]
        public void RecordUsage_OnlyTotalReported_AttributedToPromptForCost()
        {
            TokenBudgetCalculator calc = new();

            calc.RecordUsage(promptTokens: null, completionTokens: null, totalTokens: 120, timestampSeconds: 0d);

            Assert.AreEqual(expected: 1, actual: calc.RequestsWithUsage);
            Assert.AreEqual(expected: 120, actual: calc.TotalPromptTokens);
            Assert.AreEqual(expected: 0, actual: calc.TotalCompletionTokens);
            Assert.AreEqual(expected: 120, actual: calc.TotalTokens);
            Assert.AreEqual(expected: -1, actual: calc.LastPromptTokens,
                message: "unsplit prompt should stay unknown for display");
        }

        [Test]
        public void RecordUsage_NoUsageReported_CountsRequestOnly()
        {
            TokenBudgetCalculator calc = new();

            calc.RecordUsage(promptTokens: null, completionTokens: null, totalTokens: null, timestampSeconds: 0d);

            Assert.AreEqual(expected: 1, actual: calc.TotalRequests);
            Assert.AreEqual(expected: 0, actual: calc.RequestsWithUsage);
            Assert.AreEqual(expected: 0, actual: calc.TotalTokens);
            Assert.AreEqual(expected: -1, actual: calc.LastTotalTokens);
            Assert.AreEqual(expected: 0d, actual: calc.AverageTokensPerRequest, delta: 0.001d);
            Assert.AreEqual(expected: 1, actual: calc.GetRequestsInWindow(nowSeconds: 0d),
                message: "request still counts toward the load window");
        }

        [Test]
        public void RollingWindow_ExpiresOldEntries()
        {
            TokenBudgetCalculator calc = new(windowSeconds: 60d);

            calc.RecordUsage(promptTokens: 10, completionTokens: 10, totalTokens: 20, timestampSeconds: 0d);
            calc.RecordUsage(promptTokens: 10, completionTokens: 10, totalTokens: 20, timestampSeconds: 30d);
            calc.RecordUsage(promptTokens: 10, completionTokens: 10, totalTokens: 20, timestampSeconds: 70d);

            Assert.AreEqual(expected: 2, actual: calc.GetRequestsInWindow(nowSeconds: 80d),
                message: "entry at t=0 is outside [20..80]");
            Assert.AreEqual(expected: 40, actual: calc.GetTokensInWindow(nowSeconds: 80d));
            Assert.AreEqual(expected: 0, actual: calc.GetRequestsInWindow(nowSeconds: 200d),
                message: "all entries are outside [140..200]");
            Assert.AreEqual(expected: 3, actual: calc.TotalRequests, message: "session totals never expire");
        }

        [Test]
        public void ComputeCostUsd_UsesPerThousandTokenPrices()
        {
            // 2000 prompt @ $0.5/1K + 1000 completion @ $1.5/1K = $1 + $1.5
            double cost = TokenBudgetCalculator.ComputeCostUsd(promptTokens: 2000, completionTokens: 1000,
                inputPricePer1K: 0.5d, outputPricePer1K: 1.5d);

            Assert.AreEqual(expected: 2.5d, actual: cost, delta: 0.0001d);
        }

        [Test]
        public void ComputeCostUsd_NegativeInputsClampToZero()
        {
            Assert.AreEqual(expected: 0d,
                actual: TokenBudgetCalculator.ComputeCostUsd(promptTokens: -5, completionTokens: -5,
                    inputPricePer1K: 1d, outputPricePer1K: 1d), delta: 0.0001d);
            Assert.AreEqual(expected: 0d,
                actual: TokenBudgetCalculator.ComputeCostUsd(promptTokens: 1000, completionTokens: 1000,
                    inputPricePer1K: -1d, outputPricePer1K: -1d), delta: 0.0001d);
        }

        [Test]
        public void EstimateSessionCostUsd_MatchesAccumulatedTokens()
        {
            TokenBudgetCalculator calc = new();
            calc.RecordUsage(promptTokens: 1000, completionTokens: 500, totalTokens: 1500, timestampSeconds: 0d);
            calc.RecordUsage(promptTokens: 1000, completionTokens: 500, totalTokens: 1500, timestampSeconds: 1d);

            double cost = calc.EstimateSessionCostUsd(inputPricePer1K: 0.25d, outputPricePer1K: 0.75d);

            // 2000 in @ 0.25 + 1000 out @ 0.75 = 0.5 + 0.75
            Assert.AreEqual(expected: 1.25d, actual: cost, delta: 0.0001d);
        }

        [Test]
        public void HasPricing_FalseWhenBothPricesUnset()
        {
            Assert.IsFalse(condition: TokenBudgetCalculator.HasPricing(inputPricePer1K: 0d, outputPricePer1K: 0d));
            Assert.IsFalse(condition: TokenBudgetCalculator.HasPricing(inputPricePer1K: -1d, outputPricePer1K: 0d));
            Assert.IsTrue(condition: TokenBudgetCalculator.HasPricing(inputPricePer1K: 0.1d, outputPricePer1K: 0d));
            Assert.IsTrue(condition: TokenBudgetCalculator.HasPricing(inputPricePer1K: 0d, outputPricePer1K: 0.1d));
        }

        [Test]
        public void Reset_ClearsCountersAndWindow()
        {
            TokenBudgetCalculator calc = new();
            calc.RecordUsage(promptTokens: 100, completionTokens: 100, totalTokens: 200, timestampSeconds: 0d);

            calc.Reset();

            Assert.AreEqual(expected: 0, actual: calc.TotalRequests);
            Assert.AreEqual(expected: 0, actual: calc.TotalTokens);
            Assert.AreEqual(expected: -1, actual: calc.LastTotalTokens);
            Assert.AreEqual(expected: 0, actual: calc.GetRequestsInWindow(nowSeconds: 0d));
        }
    }
}
