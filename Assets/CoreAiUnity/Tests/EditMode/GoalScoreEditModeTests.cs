using System;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Benchmarking;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Unit tests for the portable benchmark scoring math (<see cref="GoalScore"/>): weight
    /// normalization, penalty floor, hard caps, the bonus eligibility gate, judge blending, and
    /// PASS/PARTIAL/FAIL classification including mandatory-checkpoint gates. Pure logic — no model,
    /// no Unity — so it runs under dotnet and guards against the "framework bug looks like a weak
    /// model" failure mode.
    /// </summary>
    public sealed class GoalScoreEditModeTests
    {
        private static BenchmarkCheckpoint Cp(string id, double weight, bool passed, bool mandatory = false)
        {
            return new BenchmarkCheckpoint(id: id, description: id, weight: weight, passed: passed,
                mandatory: mandatory);
        }

        [Test]
        public void AllCheckpointsPassed_YieldsHundred_AndPass()
        {
            List<BenchmarkCheckpoint> cps = new()
            {
                Cp(id: "a", weight: 50, passed: true),
                Cp(id: "b", weight: 50, passed: true)
            };

            GoalScore score = GoalScore.Compute(checkpoints: cps);

            Assert.AreEqual(expected: 100, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: BenchmarkClassification.Pass, actual: score.Classification);
        }

        [Test]
        public void Weights_AreNormalizedToHundred_RegardlessOfScale()
        {
            // Arbitrary weight scale (sums to 8, not 100) must still yield a 0..100 score.
            List<BenchmarkCheckpoint> cps = new()
            {
                Cp(id: "a", weight: 6, passed: true),
                Cp(id: "b", weight: 2, passed: false)
            };

            GoalScore score = GoalScore.Compute(checkpoints: cps);

            Assert.AreEqual(expected: 75, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: BenchmarkClassification.Partial, actual: score.Classification);
        }

        [Test]
        public void Penalties_SubtractButNeverGoNegative()
        {
            List<BenchmarkCheckpoint> cps = new() { Cp(id: "a", weight: 100, passed: true) };
            List<BenchmarkPenalty> penalties = new() { new BenchmarkPenalty(reason: "excess tools", points: 250) };

            GoalScore score = GoalScore.Compute(checkpoints: cps, penalties: penalties);

            Assert.AreEqual(expected: 0, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: BenchmarkClassification.Fail, actual: score.Classification);
        }

        [Test]
        public void HardCap_LimitsBase_WhenFinalAssertionFails()
        {
            List<BenchmarkCheckpoint> cps = new() { Cp(id: "a", weight: 100, passed: true) };

            GoalScore score = GoalScore.Compute(checkpoints: cps, hardCap: 60);

            Assert.AreEqual(expected: 60, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: BenchmarkClassification.Partial, actual: score.Classification);
        }

        [Test]
        public void Bonus_IsGated_OnNearPerfectBase()
        {
            // Base 80 (< 90 eligibility) must not receive any bonus.
            List<BenchmarkCheckpoint> below = new()
                { Cp(id: "a", weight: 80, passed: true), Cp(id: "b", weight: 20, passed: false) };
            GoalScore noBonus = GoalScore.Compute(checkpoints: below, rawBonus: 10);
            Assert.AreEqual(expected: 80, actual: noBonus.Base, delta: 1e-6);
            Assert.AreEqual(expected: 0, actual: noBonus.Bonus, delta: 1e-6);
            Assert.AreEqual(expected: 80, actual: noBonus.Total, delta: 1e-6);

            // Base 100 is eligible; bonus is clamped to MaxBonus.
            List<BenchmarkCheckpoint> perfect = new() { Cp(id: "a", weight: 100, passed: true) };
            GoalScore withBonus = GoalScore.Compute(checkpoints: perfect, rawBonus: 999);
            Assert.AreEqual(expected: 100, actual: withBonus.Base, delta: 1e-6);
            Assert.AreEqual(expected: GoalScore.MaxBonus, actual: withBonus.Bonus, delta: 1e-6);
            Assert.AreEqual(expected: 100 + GoalScore.MaxBonus, actual: withBonus.Total, delta: 1e-6);
        }

        [Test]
        public void MandatoryCheckpointFailure_CapsVerdictAtPartial_EvenAtHighBase()
        {
            // 95/100 by weight, but the failed checkpoint is mandatory -> cannot be PASS.
            List<BenchmarkCheckpoint> cps = new()
            {
                Cp(id: "main", weight: 95, passed: true),
                Cp(id: "gate", weight: 5, passed: false, mandatory: true)
            };

            GoalScore score = GoalScore.Compute(checkpoints: cps);

            Assert.AreEqual(expected: 95, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: BenchmarkClassification.Partial, actual: score.Classification);
        }

        [TestCase(arg1: false, arg2: 1)]
        [TestCase(arg1: true, arg2: 1)]
        [TestCase(arg1: true, arg2: 2)]
        public void BenchmarkMandatoryGates_SurviveMeanAggregationAndReportImport(bool extreme, int repetitions)
        {
            BenchmarkReport report = new();
            for (int repetition = 1; repetition <= repetitions; repetition++)
            {
                BenchmarkCheckpoint[] checkpoints =
                {
                    Cp(id: "main", weight: 95, passed: true),
                    Cp(id: "gate", weight: 5, passed: repetition > 1, mandatory: true)
                };
                report.Add(result: new ScenarioResult
                {
                    ScenarioId = "gated", ScenarioName = "Gated scenario", Group = "G2", Extreme = extreme,
                    Repetition = repetition, Checkpoints = checkpoints,
                    Score = GoalScore.Compute(checkpoints: checkpoints)
                });
            }

            string json = BenchmarkReportFormatter.ToJson(report: report);
            BenchmarkReport restored = BenchmarkRunStore.ImportReport(json: json).ToReport();
            foreach (BenchmarkReport candidate in new[] { report, restored })
            {
                Assert.AreEqual(expected: repetitions == 1 ? 95 : 97.5, actual: candidate.SuiteBaseScore, delta: 1e-6);
                Assert.AreEqual(expected: BenchmarkClassification.Partial,
                    actual: candidate.Scenarios()[index: 0].Classification);
                Assert.AreEqual(expected: 0, actual: candidate.PassCount);
                Assert.AreEqual(expected: 0, actual: candidate.PassRate);
                Assert.AreEqual(expected: 1, actual: candidate.PartialCount);
                Assert.AreEqual(expected: 0, actual: candidate.GroupBreakdown()[index: 0].PassCount);
                Assert.AreEqual(expected: 0, actual: candidate.ExtremePassCount);
                Assert.AreEqual(expected: 0, actual: candidate.GroupBreakdown()[index: 0].ExtremePassCount);
                StringAssert.Contains(expected: "PASS 0 / PARTIAL 1 / FAIL 0",
                    actual: BenchmarkReportFormatter.ToMarkdown(report: candidate));
                if (extreme)
                    StringAssert.Contains(expected: "(0/1 pass)",
                        actual: BenchmarkReportFormatter.ToMarkdown(report: candidate));
                JObject summary = JObject.Parse(json: BenchmarkReportFormatter.ToJson(report: candidate));
                Assert.AreEqual(expected: 0, actual: (int)summary[propertyName: "summary"][key: "pass"]);
                Assert.AreEqual(expected: 0,
                    actual: (int)summary[propertyName: "summary"][key: "groups"][key: "G2"][key: "pass"]);
            }

            JObject fallback = JObject.Parse(json: json);
            ((JObject)fallback[propertyName: "summary"]).Remove(propertyName: "extremeScenarios");
            ((JObject)fallback[propertyName: "summary"]).Remove(propertyName: "groups");
            ModelSummary model = ModelComparison.ParseSummaryJson(json: fallback.ToString());
            Assert.AreEqual(expected: 0, actual: model.ExtremePass,
                message: "Raw-row reconstruction must retain mandatory gates.");
            Assert.AreEqual(expected: 1, actual: model.Scenarios);
        }

        [Test]
        public void BenchmarkRepetitionMean_DoesNotRequireEveryIndividualNumericScoreToPass()
        {
            BenchmarkReport report = new();
            foreach (int points in new[] { 80, 100 })
            {
                BenchmarkCheckpoint[] checkpoints =
                {
                    Cp(id: "earned", weight: points, passed: true),
                    Cp(id: "missed", weight: 100 - points, passed: false)
                };
                report.Add(result: new ScenarioResult
                {
                    ScenarioId = "mean", Score = GoalScore.Compute(checkpoints: checkpoints), Checkpoints = checkpoints
                });
            }

            Assert.AreEqual(expected: 90, actual: report.SuiteBaseScore);
            Assert.AreEqual(expected: 1, actual: report.PassCount,
                message: "Mandatory obligations survive; numeric classification still uses the mean.");
        }

        [TestCase(arg: FailureAttribution.Model)]
        [TestCase(arg: FailureAttribution.Environment)]
        [TestCase(arg: FailureAttribution.Framework)]
        public void BenchmarkExcludedDeadline_PreservesAttributionWithoutAffectingScoresOrRoleSpeed(
            FailureAttribution attribution)
        {
            BenchmarkCheckpoint[] measured = Enum.GetValues(enumType: typeof(BenchmarkDimension))
                .Cast<BenchmarkDimension>()
                .Select(d => new BenchmarkCheckpoint(id: d.ToString(), description: d.ToString(), weight: 10,
                    passed: true, dimension: d)).ToArray();
            BenchmarkReport report = new();
            report.Add(result: new ScenarioResult
            {
                ScenarioId = "measured", Group = "G2", Score = GoalScore.Compute(checkpoints: measured),
                Checkpoints = measured,
                CompletionTokens = 10, GenerationMs = 1000
            });
            double[] ratings = RoleFitness.Evaluate(report: report).Roles.Select(r => r.Rating).ToArray();
            report.Add(result: new ScenarioResult
            {
                ScenarioId = "custom", Group = "G6", Extreme = true, ExcludeFromScoring = true,
                Attribution = attribution, TimedOut = true, Failure = "scripted deadline", ToolCalls = 3,
                CompletionTokens = 1000000, GenerationMs = 1,
                Checkpoints = new[] { Cp(id: "unrelated", weight: 100, passed: false, mandatory: true) }
            });

            BenchmarkReport restored =
                BenchmarkRunStore.ImportReport(json: BenchmarkReportFormatter.ToJson(report: report)).ToReport();
            foreach (BenchmarkReport candidate in new[] { report, restored })
            {
                Assert.AreEqual(expected: attribution, actual: candidate.Results[index: 1].Attribution);
                Assert.IsTrue(condition: candidate.Results[index: 1].ExcludeFromScoring);
                Assert.AreEqual(expected: 2, actual: candidate.Results.Count);
                Assert.AreEqual(expected: 1, actual: candidate.ScenarioCount);
                Assert.AreEqual(expected: 100, actual: candidate.SuiteBaseScore);
                Assert.AreEqual(expected: 0, actual: candidate.ExtremeScenarioCount);
                Assert.AreEqual(expected: 1, actual: candidate.GroupBreakdown().Count);
                Assert.AreEqual(expected: 6, actual: candidate.DimensionBreakdown().Count);
                Assert.IsTrue(condition: candidate.DimensionBreakdown().All(d => d.Score == 100));
                CollectionAssert.AreEqual(expected: ratings,
                    actual: RoleFitness.Evaluate(report: candidate).Roles.Select(r => r.Rating));
                Assert.AreEqual(expected: 3, actual: candidate.TotalToolCalls,
                    message: "Unscored evidence must stay visible.");
            }

            JObject fallback = JObject.Parse(json: BenchmarkReportFormatter.ToJson(report: report));
            ((JObject)fallback[propertyName: "summary"]).Remove(propertyName: "extremeScenarios");
            ((JObject)fallback[propertyName: "summary"]).Remove(propertyName: "groups");
            ModelSummary summary = ModelComparison.ParseSummaryJson(json: fallback.ToString());
            Assert.AreEqual(expected: 1, actual: summary.Scenarios);
            Assert.AreEqual(expected: 0, actual: summary.ExtremeScenarios);
            Assert.AreEqual(expected: 1, actual: summary.Groups.Count);
        }

        [Test]
        public void BenchmarkInterruptedAttempt_IsEvidenceWithoutFinalizationAndIsReplacedOnce()
        {
            BenchmarkPlannedScenario[] plan = { new() { Id = "partial", Group = "G2", Repetition = 1 } };
            BenchmarkTargetState state = new();
            state.Merge(result: new ScenarioResult
            {
                ScenarioId = "partial", Group = "G2", Interrupted = true,
                SessionTranscript = "partial answer", ToolTraceJsonl = "partial tool evidence", ToolCalls = 1
            }, plan: plan);
            Assert.IsFalse(condition: state.IsFinalized(id: "partial", repetition: 1));
            Assert.AreEqual(expected: 0, actual: state.ToReport().ScenarioCount);
            BenchmarkTargetState restored =
                BenchmarkRunStore.ImportReport(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()));
            Assert.IsFalse(condition: restored.IsFinalized(id: "partial", repetition: 1));
            Assert.AreEqual(expected: "partial answer", actual: restored.Results[index: 0].SessionTranscript);
            Assert.IsTrue(condition: restored.Results[index: 0].Interrupted);
            StringAssert.Contains(expected: "INTERRUPTED",
                actual: BenchmarkReportFormatter.ToMarkdown(report: state.ToReport()));
            BenchmarkCheckpoint[] checkpoints = { Cp(id: "done", weight: 1, passed: true) };
            restored.Merge(result: new ScenarioResult
            {
                ScenarioId = "partial", Group = "G2", Score = GoalScore.Compute(checkpoints: checkpoints),
                Checkpoints = checkpoints
            }, plan: plan);
            Assert.AreEqual(expected: 1, actual: restored.Results.Count);
            Assert.IsTrue(condition: restored.IsFinalized(id: "partial", repetition: 1));
            Assert.AreEqual(expected: 1, actual: restored.ToReport().PassCount);
        }

        [TestCase(arg1: null, arg2: 120)]
        [TestCase(arg1: "NaN", arg2: 120)]
        [TestCase(arg1: "Infinity", arg2: 120)]
        [TestCase(arg1: "-10", arg2: 0)]
        [TestCase(arg1: "0", arg2: 0)]
        [TestCase(arg1: "23.5", arg2: 23.5)]
        [TestCase(arg1: "5000", arg2: 3600)]
        public void BenchmarkStallThreshold_UsesFiniteNormalizedResumeIdentity(string raw, double expected)
        {
            Assert.AreEqual(expected: expected,
                actual: BenchmarkProviderFailurePolicy.NormalizeStallSeconds(value: raw));
            const string key = "COREAI_BENCHMARK_PROVIDER_STALL_SECONDS";
            Assert.IsTrue(condition: BenchmarkRunManifest.OptionMatches(key: key, current: raw,
                saved: expected.ToString(provider: System.Globalization.CultureInfo.InvariantCulture)));
            double differentNormalizedThreshold = expected == 0 ? 1 : 0;
            Assert.IsFalse(condition: BenchmarkRunManifest.OptionMatches(key: key, current: raw,
                saved: differentNormalizedThreshold.ToString(
                    provider: System.Globalization.CultureInfo.InvariantCulture)));
            Assert.IsTrue(condition: BenchmarkRunManifest.OptionMatches(key: "COREAI_BENCHMARK_RETRIES", current: "0",
                saved: "3"));
        }

        [Test]
        public void JudgeBlend_KeepsDeterministicAtLeastHalf()
        {
            List<BenchmarkCheckpoint> cps = new() { Cp(id: "a", weight: 100, passed: false) }; // deterministic = 0
            // Request 100% judge weight; it must be clamped to 0.5, so base = 0.5*0 + 0.5*80 = 40.
            GoalScore score = GoalScore.Compute(checkpoints: cps, judgeScore: 80, judgeWeight: 1.0);

            Assert.AreEqual(expected: 0.5, actual: score.JudgeWeight, delta: 1e-6);
            Assert.AreEqual(expected: 40, actual: score.Base, delta: 1e-6);
        }

        [Test]
        public void EmptyCheckpoints_YieldZero_NotCrash()
        {
            GoalScore score = GoalScore.Compute(checkpoints: new List<BenchmarkCheckpoint>());
            Assert.AreEqual(expected: 0, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: BenchmarkClassification.Fail, actual: score.Classification);
        }

        [Test]
        public void Speed_DoesNotAddToScore()
        {
            List<BenchmarkCheckpoint> perfect = new() { Cp(id: "a", weight: 100, passed: true) };
            // A fast, cheap run (10% of both budgets) earns NO extra points for speed: efficiency is a
            // reported tok/s metric, not a score, so a merely-faster model cannot look "smarter".
            GoalScore score = GoalScore.Compute(checkpoints: perfect, rawBonus: 0,
                actualTokens: 100, tokenBudget: 1000, actualMs: 1000, timeBudgetMs: 10000);

            Assert.AreEqual(expected: 100, actual: score.Base, delta: 1e-6);
            Assert.AreEqual(expected: 0, actual: score.EfficiencyBonus, delta: 1e-6,
                message: "speed must not add to the score");
            Assert.AreEqual(expected: 0, actual: score.Bonus, delta: 1e-6,
                message: "with no correctness bonus, a fast run scores no bonus");
        }

        [Test]
        public void CorrectnessBonus_IsGatedOnBase_AndCappedAtMaxBonus()
        {
            // Below the bonus gate: a fast cheap run that did not solve earns nothing.
            List<BenchmarkCheckpoint> below = new()
                { Cp(id: "a", weight: 80, passed: true), Cp(id: "b", weight: 20, passed: false) };
            GoalScore gated = GoalScore.Compute(checkpoints: below, actualTokens: 1, tokenBudget: 1000,
                actualMs: 1, timeBudgetMs: 10000);
            Assert.AreEqual(expected: 0, actual: gated.Bonus, delta: 1e-6);

            // The correctness bonus never exceeds MaxBonus (and speed adds nothing to it).
            List<BenchmarkCheckpoint> perfect = new() { Cp(id: "a", weight: 100, passed: true) };
            GoalScore capped = GoalScore.Compute(checkpoints: perfect, rawBonus: 20,
                actualTokens: 1, tokenBudget: 1000, actualMs: 1, timeBudgetMs: 10000);
            Assert.AreEqual(expected: GoalScore.MaxBonus, actual: capped.Bonus, delta: 1e-6);
        }

        [Test]
        public void NonFiniteInputs_DoNotPoisonScore()
        {
            List<BenchmarkCheckpoint> perfect = new() { Cp(id: "a", weight: 100, passed: true) };
            List<BenchmarkPenalty> nanPenalty = new() { new BenchmarkPenalty(reason: "x", points: double.NaN) };

            GoalScore score = GoalScore.Compute(checkpoints: perfect, penalties: nanPenalty, rawBonus: double.NaN,
                judgeScore: double.NaN, judgeWeight: 0.3,
                actualTokens: double.NaN, tokenBudget: 1000, actualMs: double.PositiveInfinity, timeBudgetMs: 10000);

            Assert.AreEqual(expected: 100, actual: score.Base, delta: 1e-6,
                message: "NaN judge/penalty must not move the base");
            Assert.IsFalse(condition: double.IsNaN(d: score.Total));
        }
    }
}
