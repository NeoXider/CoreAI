using System;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>The softmax over label logprobs, renormalisation and arg-max.</summary>
    [TestFixture]
    public sealed class DecisionProbabilityMathEditModeTests
    {
        private const double Tolerance = 1e-9;

        [Test]
        public void Softmax_OfLogprobs_EqualsRenormalisedProbabilities()
        {
            double[] probabilities = DecisionProbabilityMath.SoftmaxFromLogprobs(
                logprobs: new[] { Math.Log(d: 0.6), Math.Log(d: 0.25), Math.Log(d: 0.05) });

            Assert.AreEqual(expected: 0.6 / 0.9, actual: probabilities[0], delta: Tolerance);
            Assert.AreEqual(expected: 0.25 / 0.9, actual: probabilities[1], delta: Tolerance);
            Assert.AreEqual(expected: 0.05 / 0.9, actual: probabilities[2], delta: Tolerance);
            Assert.AreEqual(expected: 1d, actual: probabilities[0] + probabilities[1] + probabilities[2],
                delta: Tolerance);
        }

        [Test]
        public void Softmax_UnlistedLabel_GetsZero()
        {
            double[] probabilities = DecisionProbabilityMath.SoftmaxFromLogprobs(
                logprobs: new[] { Math.Log(d: 0.3), double.NegativeInfinity });

            Assert.AreEqual(expected: new[] { 1d, 0d }, actual: probabilities);
        }

        [Test]
        public void Softmax_NoFiniteLogprob_IsNull()
        {
            Assert.IsNull(
                anObject: DecisionProbabilityMath.SoftmaxFromLogprobs(logprobs: new[]
                    { double.NegativeInfinity, double.NaN }));
            Assert.IsNull(anObject: DecisionProbabilityMath.SoftmaxFromLogprobs(logprobs: Array.Empty<double>()));
        }

        [Test]
        public void Softmax_IsStableForLargeMagnitudes()
        {
            double[] probabilities = DecisionProbabilityMath.SoftmaxFromLogprobs(logprobs: new[] { -1000d, -1001d });

            Assert.AreEqual(expected: 1d / (1d + Math.Exp(d: -1d)), actual: probabilities[0], delta: Tolerance);
        }

        [Test]
        public void Renormalize_DropsNegativeAndNonFiniteEntries()
        {
            double[] probabilities =
                DecisionProbabilityMath.Renormalize(
                    values: new[] { 0.2, -1d, double.NaN, 0.2, double.PositiveInfinity });

            Assert.AreEqual(expected: new[] { 0.5, 0d, 0d, 0.5, 0d }, actual: probabilities);
        }

        [Test]
        public void Renormalize_AllZero_IsNull()
        {
            Assert.IsNull(anObject: DecisionProbabilityMath.Renormalize(values: new[] { 0d, 0d }));
        }

        [Test]
        public void LogSumExp_MergesTwoVariantsOfOneLabel()
        {
            Assert.AreEqual(expected: Math.Log(d: 0.62),
                actual: DecisionProbabilityMath.LogSumExp(a: Math.Log(d: 0.6), b: Math.Log(d: 0.02)),
                delta: Tolerance);
            Assert.AreEqual(expected: -2d,
                actual: DecisionProbabilityMath.LogSumExp(a: double.NegativeInfinity, b: -2d));
        }

        [Test]
        public void ArgMax_TieGoesToTheLowestIndex()
        {
            Assert.AreEqual(expected: 1, actual: DecisionProbabilityMath.ArgMax(values: new[] { 0.2, 0.4, 0.4 }));
            Assert.AreEqual(expected: -1, actual: DecisionProbabilityMath.ArgMax(values: Array.Empty<double>()));
        }

        [Test]
        public void ExpectedIndex_IsTheProbabilityWeightedLevel()
        {
            Assert.AreEqual(expected: 2.4,
                actual: DecisionProbabilityMath.ExpectedIndex(probabilities: new[] { 0.05, 0.15, 0.15, 0.65 }),
                delta: Tolerance);
        }
    }
}
