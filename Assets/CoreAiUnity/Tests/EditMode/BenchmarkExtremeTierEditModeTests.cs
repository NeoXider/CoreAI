using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using CoreAI.Benchmarking;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Engine-free tests for the extreme tier and the redesigned benchmark charts: the extreme/regular
    /// sub-scores and per-group splits (repetition averaging and Environment/Framework/NotGraded exclusions
    /// exactly like the suite score), the JSON fields and the core parser for new and old reports, the
    /// comparison ranking, and well-formed SVG for every card and chart.
    /// </summary>
    public sealed class BenchmarkExtremeTierEditModeTests
    {
        [Test]
        public void GoalScore_KeepsOnePublicConstructionPathAndInternalReportRestoration()
        {
            Assert.AreEqual(expected: 1, actual: typeof(GoalScore).GetConstructors().Length);
            Assert.IsNull(anObject: typeof(GoalScore).GetMethod(name: "Restore",
                bindingAttr: System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static));
            Assert.IsNotNull(anObject: typeof(GoalScore).GetMethod(name: "Restore",
                bindingAttr: System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
        }

        [TestCase(true, true, false, FailureAttribution.Model)]
        [TestCase(true, false, false, FailureAttribution.Environment)]
        [TestCase(true, true, true, FailureAttribution.Environment)]
        [TestCase(false, true, false, FailureAttribution.Environment)]
        public void ProviderDeadline_RequiresAcceptedResponseAndNoTransportFailure(bool deadline, bool opened,
            bool transportFailed, FailureAttribution expected)
        {
            Assert.AreEqual(expected: expected,
                actual: BenchmarkProviderFailurePolicy.ClassifyDeadline(scenarioDeadline: deadline,
                    providerResponseObserved: opened, transportFailed: transportFailed));
        }

        [TestCase(LlmTimeoutKind.TotalDeadline, true, false, FailureAttribution.Model)]
        [TestCase(LlmTimeoutKind.TotalDeadline, false, false, FailureAttribution.Environment)]
        [TestCase(LlmTimeoutKind.TotalDeadline, true, true, FailureAttribution.Environment)]
        [TestCase(LlmTimeoutKind.ResponseWait, true, false, FailureAttribution.Environment)]
        [TestCase(LlmTimeoutKind.Transport, true, false, FailureAttribution.Environment)]
        public void ProviderTypedTimeout_ClassifiesAndRetriesWithoutParsingMessages(LlmTimeoutKind kind,
            bool opened, bool transportFailed, FailureAttribution expected)
        {
            FailureAttribution attribution = BenchmarkProviderFailurePolicy.ClassifyDeadline(scenarioDeadline: false,
                totalRequestDeadline: kind == LlmTimeoutKind.TotalDeadline,
                responseWaitExpired: kind == LlmTimeoutKind.ResponseWait, providerResponseObserved: opened,
                transportFailed: transportFailed || kind == LlmTimeoutKind.Transport);
            Assert.AreEqual(expected: expected, actual: attribution);
            Assert.AreEqual(expected: expected == FailureAttribution.Environment,
                actual: BenchmarkProviderFailurePolicy.ShouldRetry(attribution: attribution,
                    failure: "opaque failure"));
            if (attribution == FailureAttribution.Model)
            {
                Assert.IsTrue(
                    condition: BenchmarkProviderFailurePolicy.ZeroUnperformedWork(attribution: attribution,
                        producedWork: false));
                BenchmarkReport report = Report(modelId: "model",
                    Result(id: "deadline", group: "G2", baseScore: 0, attribution: attribution),
                    Result(id: "success", group: "G2", baseScore: 100));
                Assert.AreEqual(expected: 50, actual: report.SuiteBaseScore);
            }
        }

        [TestCase(arg1: 0, arg2: 120, arg3: FailureAttribution.Model)]
        [TestCase(arg1: 119.9, arg2: 120, arg3: FailureAttribution.Model)]
        [TestCase(arg1: 120, arg2: 120, arg3: FailureAttribution.Environment)]
        [TestCase(arg1: 480, arg2: 120, arg3: FailureAttribution.Environment)]
        [TestCase(arg1: 480, arg2: 0, arg3: FailureAttribution.Model)]
        public void ProviderStall_ReclassifiesLiveDeadlineAsEnvironmentAndRetries(double stallSeconds,
            double thresholdSeconds, FailureAttribution expected)
        {
            Assert.AreEqual(expected: expected == FailureAttribution.Environment,
                actual: BenchmarkProviderFailurePolicy.IsProviderStall(providerStallSeconds: stallSeconds,
                    providerStallThresholdSeconds: thresholdSeconds));
            FailureAttribution attribution = BenchmarkProviderFailurePolicy.ClassifyDeadline(scenarioDeadline: true,
                totalRequestDeadline: false, responseWaitExpired: false,
                providerResponseObserved: true, transportFailed: false, providerStallSeconds: stallSeconds,
                providerStallThresholdSeconds: thresholdSeconds);
            Assert.AreEqual(expected: expected, actual: attribution);
            Assert.AreEqual(expected: expected == FailureAttribution.Environment,
                actual: BenchmarkProviderFailurePolicy.ShouldRetry(attribution: attribution,
                    failure: "provider stalled"));
        }

        [Test]
        public void ProviderTimeoutMetadata_SurvivesMappingAndResetsBetweenAttempts()
        {
            LlmProviderResponseState state = new();
            state.RecordResponse();
            state.RecordTimeout(kind: LlmTimeoutKind.TotalDeadline);
            state.SuppressRetries();
            Assert.AreEqual(expected: LlmTimeoutKind.TotalDeadline, actual: state.TimeoutKind);
            Assert.IsTrue(condition: state.RetrySuppressed);
            Assert.IsFalse(condition: LlmCancellation.IsTransportFailure(exception: new LlmClientException(
                message: "opaque",
                errorCode: LlmErrorCode.Timeout, timeoutKind: state.TimeoutKind)));
            Assert.IsTrue(condition: LlmCancellation.IsTransportFailure(exception: new LlmClientException(
                message: "opaque",
                errorCode: LlmErrorCode.Timeout, timeoutKind: LlmTimeoutKind.Transport)));
            state.ResetAttempt();
            Assert.AreEqual(expected: LlmTimeoutKind.None, actual: state.TimeoutKind);
            Assert.IsFalse(condition: state.RetrySuppressed);
            Assert.IsFalse(condition: state.ResponseObserved);
        }

        [Test]
        public void ProviderFailure_CancellationWrappingPreservesExplicitHttpError()
        {
            LlmClientException refused = new(message: "HTTP 503", errorCode: LlmErrorCode.BackendUnavailable,
                httpStatus: 503);
            System.OperationCanceledException wrapped = new(message: "cancelled", innerException: refused);
            Assert.IsTrue(condition: LlmCancellation.IsTransportFailure(exception: wrapped));
            Assert.IsTrue(condition: LlmCancellation.IsTransportFailure(
                exception: new System.OperationCanceledException(message: "cancelled",
                    innerException: new System.IO.IOException(message: "connection reset"))));
            Assert.IsTrue(condition: LlmCancellation.IsTransportFailure(exception: new System.AggregateException(
                new System.OperationCanceledException(),
                new System.Net.Http.HttpRequestException(message: "send failed"))));
            Assert.IsFalse(
                condition: LlmCancellation.IsTransportFailure(exception: new System.OperationCanceledException()));
            Assert.IsFalse(condition: LlmCancellation.IsTransportFailure(
                exception: new LlmClientException(message: "empty response", errorCode: LlmErrorCode.EmptyResponse)));
        }

        [Test]
        public void ProviderResponseState_RetryResetsEvidenceAndRequestsRemainIndependent()
        {
            LlmProviderResponseState first = new();
            LlmProviderResponseState parallel = new();
            first.RecordResponse();
            Assert.IsTrue(condition: first.ResponseObserved);
            Assert.IsFalse(condition: parallel.ResponseObserved);
            first.ResetAttempt();
            Assert.IsFalse(condition: first.ResponseObserved,
                message: "A previous response cannot qualify a retry waiting for headers.");
            parallel.RecordResponse();
            Assert.IsFalse(condition: first.ResponseObserved);
        }

        [TestCase(arg1: FailureAttribution.Environment, arg2: true)]
        [TestCase(arg1: FailureAttribution.Model, arg2: false)]
        [TestCase(arg1: FailureAttribution.Framework, arg2: false)]
        [TestCase(arg1: FailureAttribution.None, arg2: false)]
        public void ProviderRetry_OnlyEnvironmentFailuresAreReplayed(FailureAttribution attribution, bool expected)
        {
            Assert.AreEqual(expected: expected,
                actual: BenchmarkProviderFailurePolicy.ShouldRetry(attribution: attribution,
                    failure: "deadline or failure"));
            Assert.IsFalse(
                condition: BenchmarkProviderFailurePolicy.ShouldRetry(attribution: attribution, failure: ""));
        }

        [Test]
        public void ProviderDeadline_NoWorkReceivesZeroAndRemainsInModelScore()
        {
            Assert.IsTrue(
                condition: BenchmarkProviderFailurePolicy.ZeroUnperformedWork(attribution: FailureAttribution.Model,
                    producedWork: false));
            Assert.IsFalse(
                condition: BenchmarkProviderFailurePolicy.ZeroUnperformedWork(attribution: FailureAttribution.Model,
                    producedWork: true));
            Assert.IsFalse(
                condition: BenchmarkProviderFailurePolicy.ZeroUnperformedWork(
                    attribution: FailureAttribution.Environment, producedWork: false));
            ScenarioResult timeout = Result(id: "deadline", group: "G2", baseScore: 0,
                attribution: FailureAttribution.Model);
            BenchmarkReport report = Report(modelId: "test/model", timeout,
                Result(id: "success", group: "G2", baseScore: 100));
            Assert.AreEqual(expected: 50, actual: report.SuiteBaseScore);
        }

        private static ScenarioResult Result(string id, string group, double baseScore, bool extreme = false,
            int repetition = 1, FailureAttribution attribution = FailureAttribution.None,
            string modelId = "test/model")
        {
            List<BenchmarkCheckpoint> cps = new()
            {
                new BenchmarkCheckpoint(id: "hit", description: "hit", weight: baseScore, passed: true,
                    mandatory: false, detail: null, dimension: BenchmarkDimension.TaskCompletion),
                new BenchmarkCheckpoint(id: "miss", description: "miss", weight: 100 - baseScore, passed: false,
                    mandatory: false, detail: null,
                    dimension: BenchmarkDimension.Reasoning)
            };
            return new ScenarioResult
            {
                ScenarioId = id,
                ScenarioName = id + " name",
                Group = group,
                Extreme = extreme,
                ModelId = modelId,
                Score = GoalScore.Compute(checkpoints: cps),
                Checkpoints = cps,
                Repetition = repetition,
                Attribution = attribution,
                PromptTokens = 100,
                CompletionTokens = 10,
                GenerationMs = 1000,
                LatencyMs = 2000,
                ToolCalls = 2
            };
        }

        private static BenchmarkReport Report(string modelId, params ScenarioResult[] results)
        {
            BenchmarkReport report = new()
            {
                Metadata = new BenchmarkRunMetadata
                {
                    RunId = "20261015_120000", TimestampUtc = "2026-10-15T12:00:00Z", ModelId = modelId,
                    Backend = "Test", Repetitions = 2, SuiteVersion = "2.0"
                }
            };
            foreach (ScenarioResult r in results)
            {
                r.ModelId = modelId;
                report.Add(result: r);
            }

            return report;
        }

        /// <summary>Regular G1 at 100, extreme G1 run twice (80, 60), extreme G2 at 40, regular G6 at 90.</summary>
        private static BenchmarkReport Mixed(string modelId = "test/model")
        {
            return Report(modelId: modelId,
                Result(id: "g1_regular", group: "G1", baseScore: 100),
                Result(id: "g1_extreme", group: "G1", baseScore: 80, extreme: true, repetition: 1),
                Result(id: "g1_extreme", group: "G1", baseScore: 60, extreme: true, repetition: 2),
                Result(id: "g2_extreme", group: "G2", baseScore: 40, extreme: true),
                Result(id: "g6_build", group: "G6", baseScore: 90));
        }

        [Test]
        public void ExtremeScore_AveragesRepetitionsPerScenario_ThenScenarios()
        {
            BenchmarkReport report = Mixed();

            Assert.IsTrue(condition: report.HasExtreme);
            Assert.AreEqual(expected: 2, actual: report.ExtremeScenarioCount);
            Assert.AreEqual(expected: (70 + 40) / 2.0, actual: report.ExtremeBaseScore, delta: 1e-9);
            Assert.AreEqual(expected: 0, actual: report.ExtremePassCount);
            Assert.AreEqual(expected: 2, actual: report.RegularScenarioCount);
            Assert.AreEqual(expected: 95, actual: report.RegularBaseScore, delta: 1e-9);
            Assert.AreEqual(expected: 4, actual: report.ScenarioCount);
            Assert.AreEqual(expected: (100 + 70 + 40 + 90) / 4.0, actual: report.SuiteBaseScore, delta: 1e-9,
                message: "the suite score keeps covering both tiers");
        }

        [Test]
        public void ExtremePass_UsesTheScenarioMean()
        {
            BenchmarkReport report = Report(modelId: "m",
                Result(id: "g3_extreme", group: "G3", baseScore: 95, extreme: true, repetition: 1),
                Result(id: "g3_extreme", group: "G3", baseScore: 85, extreme: true, repetition: 2));

            Assert.AreEqual(expected: 90, actual: report.ExtremeBaseScore, delta: 1e-9);
            Assert.AreEqual(expected: 1, actual: report.ExtremePassCount, message: "mean 90 reaches the PASS bar");
        }

        [TestCase(arg: FailureAttribution.Environment)]
        [TestCase(arg: FailureAttribution.Framework)]
        [TestCase(arg: FailureAttribution.NotGraded)]
        public void ExcludedAttributions_NeverCountTowardTheExtremeTier(FailureAttribution attribution)
        {
            BenchmarkReport report = Report(modelId: "m",
                Result(id: "g1_regular", group: "G1", baseScore: 100),
                Result(id: "g1_extreme", group: "G1", baseScore: 0, extreme: true, repetition: 1,
                    attribution: attribution),
                Result(id: "g2_extreme", group: "G2", baseScore: 50, extreme: true));

            Assert.AreEqual(expected: 1, actual: report.ExtremeScenarioCount);
            Assert.AreEqual(expected: 50, actual: report.ExtremeBaseScore, delta: 1e-9);

            BenchmarkReport onlyExcluded = Report(modelId: "m",
                Result(id: "g1_regular", group: "G1", baseScore: 100),
                Result(id: "g1_extreme", group: "G1", baseScore: 0, extreme: true, repetition: 1,
                    attribution: attribution));
            Assert.IsFalse(condition: onlyExcluded.HasExtreme);
            Assert.AreEqual(expected: 0, actual: onlyExcluded.ExtremeBaseScore, delta: 1e-9);
            Assert.AreEqual(expected: 100, actual: onlyExcluded.SuiteBaseScore, delta: 1e-9);
        }

        [Test]
        public void GroupBreakdown_SplitsEachGroupIntoTiers()
        {
            Dictionary<string, GroupScore> groups = Mixed().GroupBreakdown().ToDictionary(g => g.Group);

            GroupScore g1 = groups[key: "G1"];
            Assert.AreEqual(expected: 85, actual: g1.MeanBase, delta: 1e-9, message: "group mean covers both tiers");
            Assert.AreEqual(expected: 2, actual: g1.Count);
            Assert.AreEqual(expected: 1, actual: g1.RegularCount);
            Assert.AreEqual(expected: 100, actual: g1.RegularMeanBase, delta: 1e-9);
            Assert.IsTrue(condition: g1.HasExtreme);
            Assert.AreEqual(expected: 70, actual: g1.ExtremeMeanBase, delta: 1e-9);
            Assert.AreEqual(expected: 0, actual: g1.ExtremePassCount);

            Assert.IsFalse(condition: groups[key: "G6"].HasExtreme);
            Assert.AreEqual(expected: 90, actual: groups[key: "G6"].MeanBase, delta: 1e-9);
            Assert.AreEqual(expected: 0, actual: groups[key: "G2"].RegularCount);
            Assert.AreEqual(expected: 40, actual: groups[key: "G2"].ExtremeMeanBase, delta: 1e-9);
        }

        [Test]
        public void Json_CarriesTierFields_AndRoundTripsThroughTheCoreParser()
        {
            BenchmarkReport report = Mixed();
            string json = BenchmarkReportFormatter.ToJson(report: report);

            StringAssert.Contains(expected: "\"extreme\":true", actual: json);
            StringAssert.Contains(expected: "\"extremeBaseScore\":55", actual: json);
            StringAssert.Contains(expected: "\"groups\":{\"G1\":{\"meanBase\":85", actual: json);
            StringAssert.Contains(expected: "\"suiteBaseScore\":", actual: json, message: "existing fields stay");

            ModelSummary s = ModelComparison.ParseSummaryJson(json: json);
            Assert.IsNotNull(anObject: s);
            Assert.AreEqual(expected: "test/model", actual: s.ModelId);
            Assert.AreEqual(expected: "2.0", actual: s.SuiteVersion);
            Assert.AreEqual(expected: report.SuiteBaseScore, actual: s.SuiteBase, delta: 1e-6);
            Assert.AreEqual(expected: report.RegularBaseScore, actual: s.RegularBase, delta: 1e-6);
            Assert.AreEqual(expected: report.ExtremeBaseScore, actual: s.ExtremeBase, delta: 1e-6);
            Assert.AreEqual(expected: 2, actual: s.ExtremeScenarios);
            Assert.AreEqual(expected: 0, actual: s.ExtremePass);
            Assert.AreEqual(expected: 4, actual: s.Scenarios);
            Assert.AreEqual(expected: 85, actual: s.Groups[key: "G1"], delta: 1e-6);
            Assert.AreEqual(expected: 70, actual: s.ExtremeGroups[key: "G1"], delta: 1e-6);
            Assert.IsFalse(condition: s.ExtremeGroups.ContainsKey(key: "G6"));
            Assert.AreEqual(expected: report.TotalTokens, actual: s.TotalTokens);

            ModelSummary direct = ModelSummary.From(report: report);
            Assert.AreEqual(expected: direct.ExtremeBase, actual: s.ExtremeBase, delta: 1e-6);
            CollectionAssert.AreEquivalent(expected: direct.Groups.Keys, actual: s.Groups.Keys);
        }

        [Test]
        public void Parser_WithoutSummaryTierFields_RecomputesThemFromResults()
        {
            string json = BenchmarkReportFormatter.ToJson(report: Mixed());
            string stripped = Regex.Replace(input: json, pattern: "\"groups\":\\{(\"[^\"]*\":\\{[^}]*\\},?)*\\},",
                replacement: "");
            foreach (string key in new[]
                     {
                         "scenarios", "regularBaseScore", "regularScenarios", "extremeBaseScore", "extremeScenarios",
                         "extremePass"
                     })
                stripped = Regex.Replace(input: stripped, pattern: $"\"{key}\":[0-9.eE+-]+,", replacement: "");

            StringAssert.DoesNotContain(expected: "extremeBaseScore", actual: stripped);
            StringAssert.DoesNotContain(expected: "\"groups\"", actual: stripped);

            ModelSummary fromSummary = ModelComparison.ParseSummaryJson(json: json);
            ModelSummary fromResults = ModelComparison.ParseSummaryJson(json: stripped);
            Assert.IsNotNull(anObject: fromResults);
            Assert.AreEqual(expected: fromSummary.ExtremeBase, actual: fromResults.ExtremeBase, delta: 1e-6);
            Assert.AreEqual(expected: fromSummary.RegularBase, actual: fromResults.RegularBase, delta: 1e-6);
            Assert.AreEqual(expected: fromSummary.ExtremeScenarios, actual: fromResults.ExtremeScenarios);
            Assert.AreEqual(expected: fromSummary.ExtremePass, actual: fromResults.ExtremePass);
            Assert.AreEqual(expected: fromSummary.Scenarios, actual: fromResults.Scenarios);
            CollectionAssert.AreEquivalent(expected: fromSummary.Groups, actual: fromResults.Groups);
            CollectionAssert.AreEquivalent(expected: fromSummary.ExtremeGroups, actual: fromResults.ExtremeGroups);
        }

        [Test]
        public void Parser_ReadsAPreTierReport_WithoutAnExtremeTier()
        {
            const string oldJson =
                "{\"metadata\":{\"runId\":\"20260929_170723\",\"timestampUtc\":\"2026-09-29T12:07:23Z\"," +
                "\"modelId\":\"codex/GPT-6 Sol\",\"repetitions\":1,\"suiteVersion\":\"1.15\"}," +
                "\"summary\":{\"suiteBaseScore\":95,\"passRate\":0.5,\"pass\":1,\"partial\":1," +
                "\"fail\":0,\"totalTokens\":15041,\"totalCompletionTokens\":2162," +
                "\"totalGenerationMs\":1824633.2,\"totalLatencyMs\":1824752.3," +
                "\"totalToolCalls\":55,\"failedToolCalls\":11," +
                "\"dimensions\":{\"ToolCorrectness\":100,\"Reasoning\":90}," +
                "\"gameFitOverall\":9.8,\"bestRole\":\"Scene / Tool Operator\"," +
                "\"roles\":{\"Scene / Tool Operator\":10}}," +
                "\"results\":[" +
                "{\"scenarioId\":\"g1_a\",\"group\":\"G1\",\"repetition\":1,\"attribution\":\"None\",\"base\":100}," +
                "{\"scenarioId\":\"g2_a\",\"group\":\"G2\",\"repetition\":1,\"attribution\":\"None\",\"base\":80}," +
                "{\"scenarioId\":\"g2_a\",\"group\":\"G2\",\"repetition\":2,\"attribution\":\"None\",\"base\":100}," +
                "{\"scenarioId\":\"g6_b\",\"group\":\"G6\",\"repetition\":1,\"attribution\":\"Environment\",\"base\":0}]}";

            ModelSummary s = ModelComparison.ParseSummaryJson(json: oldJson);

            Assert.IsNotNull(anObject: s);
            Assert.AreEqual(expected: "codex/GPT-6 Sol", actual: s.ModelId);
            Assert.AreEqual(expected: "1.15", actual: s.SuiteVersion);
            Assert.AreEqual(expected: 95, actual: s.SuiteBase, delta: 1e-9);
            Assert.IsFalse(condition: s.HasExtreme);
            Assert.AreEqual(expected: 0, actual: s.ExtremeGroups.Count);
            Assert.AreEqual(expected: 2, actual: s.Scenarios,
                message: "environment failures are excluded like the suite score");
            Assert.AreEqual(expected: 2, actual: s.RegularScenarios);
            Assert.AreEqual(expected: 95, actual: s.RegularBase, delta: 1e-9);
            Assert.AreEqual(expected: 100, actual: s.Groups[key: "G1"], delta: 1e-9);
            Assert.AreEqual(expected: 90, actual: s.Groups[key: "G2"], delta: 1e-9,
                message: "repetitions average per scenario");
            Assert.IsFalse(condition: s.Groups.ContainsKey(key: "G6"));
            Assert.AreEqual(expected: 0.2, actual: s.ToolErrorRate, delta: 1e-9);
            Assert.AreEqual(expected: 10, actual: s.Roles[key: "Scene / Tool Operator"], delta: 1e-9);
            Assert.AreEqual(expected: 90, actual: s.Dimensions[key: "Reasoning"], delta: 1e-9);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "not json")]
        [TestCase(arg: "[1,2,3]")]
        [TestCase(arg: "{}")]
        [TestCase(arg: "{\"metadata\":{\"modelId\":\"m\"}}")]
        [TestCase(arg: "{\"metadata\":{\"modelId\":\"m\"},\"summary\":{\"suiteBaseScore\":1")]
        public void Parser_ReturnsNull_ForAnythingButAReport(string json)
        {
            Assert.IsNull(anObject: ModelComparison.ParseSummaryJson(json: json));
        }

        [Test]
        public void Parser_DecodesEscapes()
        {
            ModelSummary s = ModelComparison.ParseSummaryJson(
                json:
                "{\"metadata\":{\"modelId\":\"caf\\u00e9 \\\"x\\\"\\n\"},\"summary\":{\"suiteBaseScore\":-1.5e1}}");

            Assert.AreEqual(expected: "café \"x\"\n", actual: s.ModelId);
            Assert.AreEqual(expected: -15, actual: s.SuiteBase, delta: 1e-9);
        }

        [Test]
        public void Markdown_ShowsTierScores_GroupTable_AndExtremeSection()
        {
            string md = BenchmarkReportFormatter.ToMarkdown(report: Mixed());

            StringAssert.Contains(expected: "regular tier 95/100 (2 scenarios)", actual: md);
            StringAssert.Contains(expected: "extreme tier **55**/100 (0/2 pass)", actual: md);
            StringAssert.Contains(expected: "## 🧩 Scores by group", actual: md);
            StringAssert.Contains(expected: "| G1 | Build | 2 | 85 | 1/2 | 70 (0/1 pass) |", actual: md);
            StringAssert.Contains(expected: "| G1 | g1_extreme name | 70 | 🟡 PARTIAL | 2 | 20 |", actual: md);
            StringAssert.Contains(expected: "| G6 | Free build | 1 | 90 | 1/1 | — |", actual: md);
            StringAssert.Contains(expected: "## 🔥 Extreme tier — 55/100 (0/2 pass)", actual: md);
            StringAssert.Contains(expected: "| G2 | g2_extreme name | 40 | ❌ FAIL | 1 | 0 |", actual: md);

            string plain =
                BenchmarkReportFormatter.ToMarkdown(report: Report(modelId: "m",
                    Result(id: "g1", group: "G1", baseScore: 100)));
            StringAssert.Contains(expected: "extreme tier n/a", actual: plain);
            StringAssert.Contains(expected: "_No extreme-tier scenario was graded in this run._", actual: plain);
        }

        [Test]
        public void Comparison_RanksBySuite_BreaksTiesByExtreme_AndKeepsPinnedFirst()
        {
            ModelSummary a = ModelSummary.From(report: Report(modelId: "a/low-extreme",
                Result(id: "g1", group: "G1", baseScore: 100),
                Result(id: "g1x", group: "G1", baseScore: 60, extreme: true)));
            ModelSummary b = ModelSummary.From(report: Report(modelId: "b/high-extreme",
                Result(id: "g1", group: "G1", baseScore: 100),
                Result(id: "g1x", group: "G1", baseScore: 60, extreme: true)));
            b.ExtremeBase = 80;
            ModelSummary c =
                ModelSummary.From(report: Report(modelId: "c/top", Result(id: "g1", group: "G1", baseScore: 100),
                    Result(id: "g1x", group: "G1", baseScore: 100, extreme: true)));
            List<ModelSummary> models = new() { a, b, c };

            string md = ModelComparison.Build(models: models);
            int ic = md.IndexOf(value: "`c/top`", comparisonType: System.StringComparison.Ordinal);
            int ib = md.IndexOf(value: "`b/high-extreme`", comparisonType: System.StringComparison.Ordinal);
            int ia = md.IndexOf(value: "`a/low-extreme`", comparisonType: System.StringComparison.Ordinal);
            Assert.That(condition: ic < ib && ib < ia, message: "suite first, then the extreme score breaks the tie");
            StringAssert.Contains(expected: "## Scores by group", actual: md);
            StringAssert.Contains(expected: "## Extreme tier ranking", actual: md);

            string pinned = ModelComparison.Build(models: models, title: "t", pinnedModelId: "a/low-extreme");
            Assert.That(condition: pinned.IndexOf(value: "`a/low-extreme`",
                                       comparisonType: System.StringComparison.Ordinal)
                                   < pinned.IndexOf(value: "`c/top`", comparisonType: System.StringComparison.Ordinal));
        }

        [TestCase(arg1: 100, arg2: 5)]
        [TestCase(arg1: 99.94, arg2: 4)]
        [TestCase(arg1: 90, arg2: 4)]
        [TestCase(arg1: 89.99, arg2: 3)]
        [TestCase(arg1: 75, arg2: 3)]
        [TestCase(arg1: 74.9, arg2: 2)]
        [TestCase(arg1: 50, arg2: 2)]
        [TestCase(arg1: 49.9, arg2: 1)]
        [TestCase(arg1: double.NaN, arg2: 1)]
        public void HeatBins_FollowTheVerdictThresholds(double score, int bin)
        {
            Assert.AreEqual(expected: bin, actual: BenchmarkCardScene.HeatBin(score: score));
        }

        [Test]
        public void EveryCardAndChart_IsWellFormedSvg_EvenWithHostileModelIds()
        {
            BenchmarkReport hostile = Mixed(modelId: "evil <model> & \"quotes\" \u0001");
            BenchmarkReport empty = Report(modelId: "empty/model");
            List<ModelSummary> summaries = new()
            {
                ModelSummary.From(report: hostile), ModelSummary.From(report: Mixed(modelId: "second")),
                ModelSummary.From(report: empty)
            };

            List<string> svgs = new()
            {
                BenchmarkReportFormatter.ToSvg(report: hostile),
                BenchmarkReportFormatter.ToSvg(report: empty),
                BenchmarkReportFormatter.ToModelCardSvg(report: hostile),
                BenchmarkReportFormatter.ToModelCardSvg(report: hostile, theme: CardTheme.Light),
                BenchmarkReportFormatter.ToModelCardSvg(report: empty, theme: CardTheme.Dark),
                ModelComparison.ToComparisonSvg(models: summaries),
                ModelComparison.ToComparisonSvg(models: summaries, pinnedModelId: "second"),
                ModelComparison.ToComparisonSvg(models: new List<ModelSummary>()),
                ModelComparison.ToGroupHeatmapSvg(models: summaries),
                ModelComparison.ToGroupHeatmapSvg(models: new List<ModelSummary>()),
                ModelComparison.ToExtremeRankingSvg(models: summaries, pinnedModelId: "second"),
                ModelComparison.ToExtremeRankingSvg(models: new List<ModelSummary> { ModelSummary.From(report: empty) })
            };

            foreach (string svg in svgs)
            {
                XmlDocument doc = new();
                Assert.DoesNotThrow(() => doc.LoadXml(xml: svg),
                    message: svg.Substring(startIndex: 0, length: System.Math.Min(val1: svg.Length, val2: 200)));
                Assert.AreEqual(expected: "svg", actual: doc.DocumentElement.Name);
                Assert.That(actual: double.Parse(s: doc.DocumentElement.GetAttribute(name: "height"),
                        provider: System.Globalization.CultureInfo.InvariantCulture),
                    expression: Is.GreaterThan(expected: 0));
            }

            string inlineMd = BenchmarkReportFormatter.ToMarkdown(report: hostile);
            int start = inlineMd.IndexOf(value: "<svg", comparisonType: System.StringComparison.Ordinal);
            int end = inlineMd.IndexOf(value: "</svg>", startIndex: start,
                comparisonType: System.StringComparison.Ordinal) + "</svg>".Length;
            Assert.DoesNotThrow(() =>
                new XmlDocument().LoadXml(xml: inlineMd.Substring(startIndex: start, length: end - start)));
        }

        [Test]
        public void ModelCard_KeepsEveryPrimitiveInsideTheCanvas()
        {
            BenchmarkCardScene scene = BenchmarkReportFormatter.ModelCardScene(
                report: Mixed(
                    modelId:
                    "a-very-long-provider/model-name-that-keeps-going-heretic-imatrix-max-q4_k_m-experimental-build"));

            Assert.AreEqual(expected: 1600, actual: scene.Width);
            Assert.AreEqual(expected: 900, actual: scene.Height);
            foreach (CardShape s in scene.Shapes)
                if (s.Kind == CardShapeKind.Text)
                {
                    double w = BenchmarkCardScene.TextWidth(text: s.Text, size: s.Size, bold: s.Bold) +
                               (string.IsNullOrEmpty(value: s.Suffix)
                                   ? 0
                                   : s.SuffixGap + BenchmarkCardScene.TextWidth(text: s.Suffix, size: s.SuffixSize,
                                       bold: s.SuffixBold));
                    double left = s.Anchor == CardAnchor.Start ? s.X :
                        s.Anchor == CardAnchor.Middle ? s.X - w / 2 : s.X - w;
                    Assert.That(actual: left, expression: Is.GreaterThanOrEqualTo(expected: -0.5), message: s.Text);
                    Assert.That(actual: left + w, expression: Is.LessThanOrEqualTo(expected: scene.Width + 0.5),
                        message: s.Text);
                    Assert.That(actual: s.Y, expression: Is.InRange(from: s.Size * 0.7, to: scene.Height),
                        message: s.Text);
                }
                else if (s.Kind == CardShapeKind.Rect)
                {
                    Assert.That(actual: s.X, expression: Is.GreaterThanOrEqualTo(expected: 0));
                    Assert.That(actual: s.X + s.W, expression: Is.LessThanOrEqualTo(expected: scene.Width));
                    Assert.That(actual: s.Y + s.H, expression: Is.LessThanOrEqualTo(expected: scene.Height));
                }
        }
    }
}
