using CoreAI.Ai;
using CoreAI.Diagnostics;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="TokenBudgetTextFormatter"/>: the shared text layer behind
    /// the IMGUI overlay and <see cref="CoreAiTokenBudgetUiView"/> UGUI bindings.
    /// </summary>
    [TestFixture]
    public sealed class TokenBudgetTextFormatterEditModeTests
    {
        [Test]
        public void FormatTokens_RendersLastSessionAndRequestLines()
        {
            TokenBudgetCalculator calc = new();
            calc.RecordUsage(promptTokens: 100, completionTokens: 50, totalTokens: 150, timestampSeconds: 0d);

            string text = TokenBudgetTextFormatter.FormatTokens(calc: calc);

            StringAssert.Contains(expected: "Last request: 100 in / 50 out / 150 total", actual: text);
            StringAssert.Contains(expected: "Session: 100 in / 50 out / 150 total", actual: text);
            StringAssert.Contains(expected: "Requests: 1 (with usage: 1)", actual: text);
        }

        [Test]
        public void FormatTokens_UnknownCounts_RenderAsDash()
        {
            TokenBudgetCalculator calc = new();
            calc.RecordUsage(promptTokens: null, completionTokens: null, totalTokens: null, timestampSeconds: 0d);

            string text = TokenBudgetTextFormatter.FormatTokens(calc: calc);

            StringAssert.Contains(expected: "Last request: - in / - out / - total", actual: text);
        }

        [Test]
        public void FormatTokens_NullCalculator_ReturnsEmpty()
        {
            Assert.AreEqual(expected: string.Empty, actual: TokenBudgetTextFormatter.FormatTokens(calc: null));
        }

        [Test]
        public void FormatCost_NoPricing_ReturnsHint()
        {
            TokenBudgetCalculator calc = new();

            string text = TokenBudgetTextFormatter.FormatCost(calc: calc, inputPricePer1K: 0d, outputPricePer1K: 0d);

            StringAssert.Contains(expected: "Prices not set", actual: text);
        }

        [Test]
        public void FormatCost_WithPricing_RendersSessionAndLastCost()
        {
            TokenBudgetCalculator calc = new();
            calc.RecordUsage(promptTokens: 2000, completionTokens: 1000, totalTokens: 3000, timestampSeconds: 0d);

            string text =
                TokenBudgetTextFormatter.FormatCost(calc: calc, inputPricePer1K: 0.5d, outputPricePer1K: 1.5d);

            // 2000 in @ $0.5/1K + 1000 out @ $1.5/1K = $2.5 for both session and last request.
            StringAssert.Contains(expected: "Session: $2.5000 | last request: $2.5000", actual: text);
            StringAssert.Contains(expected: "(in $0.5000/1K, out $1.5000/1K)", actual: text);
        }

        [Test]
        public void FormatLoad_NoLimiter_ReportsNotAvailable()
        {
            TokenBudgetCalculator calc = new();

            string text = TokenBudgetTextFormatter.FormatLoad(calc: calc, rate: default, nowSeconds: 0d,
                nearLimit: out bool nearLimit);

            Assert.IsFalse(condition: nearLimit);
            StringAssert.Contains(expected: "Chat limiter: n/a", actual: text);
            StringAssert.Contains(expected: "All LLM usage: 0 req / 0 tok", actual: text);
        }

        [Test]
        public void FormatLoad_SaturatedLimiter_SetsNearLimit()
        {
            TokenBudgetCalculator calc = new();
            RateLimiterMetrics rate = new(
                acceptedInWindow: 5,
                maxRequestsPerWindow: 5,
                windowSeconds: 60,
                totalRejected: 2);

            string text = TokenBudgetTextFormatter.FormatLoad(calc: calc, rate: rate, nowSeconds: 0d,
                nearLimit: out bool nearLimit);

            Assert.IsTrue(condition: nearLimit);
            StringAssert.Contains(expected: "Chat limiter: 5/5 per 60s [##########]", actual: text);
            StringAssert.Contains(expected: "Rejected total: 2", actual: text);
        }

        [Test]
        public void FormatLoadBar_ClampsAndScales()
        {
            Assert.AreEqual(expected: "[..........]",
                actual: TokenBudgetTextFormatter.FormatLoadBar(value: 0, max: 10));
            Assert.AreEqual(expected: "[#####.....]",
                actual: TokenBudgetTextFormatter.FormatLoadBar(value: 5, max: 10));
            Assert.AreEqual(expected: "[##########]",
                actual: TokenBudgetTextFormatter.FormatLoadBar(value: 15, max: 10));
            Assert.AreEqual(expected: "", actual: TokenBudgetTextFormatter.FormatLoadBar(value: 1, max: 0));
        }
    }
}
