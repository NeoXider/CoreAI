using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using CoreAI.Benchmarking;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Engine-free tests that keep benchmark reports truthful about dead provider routes and partial runs: a run
    /// with no graded scenario renders unrated everywhere (and its twin, a graded run that scored zero, keeps its
    /// score), comparisons list unrated runs unranked and expose a like-for-like mean over the groups every
    /// compared model graded, and a target's display name names its reports while the short label stays the
    /// operator's handle.
    /// </summary>
    public sealed class BenchmarkReportingHonestyEditModeTests
    {
        private static ScenarioResult Result(string id, string group, double baseScore,
            FailureAttribution attribution = FailureAttribution.None, bool extreme = false)
        {
            List<BenchmarkCheckpoint> checkpoints = new()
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
                Score = GoalScore.Compute(checkpoints: checkpoints),
                Checkpoints = checkpoints,
                Repetition = 1,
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
                    RunId = "20261017_013724", TimestampUtc = "2026-10-17T01:37:24Z", ModelId = modelId,
                    Backend = "Test", Repetitions = 1, SuiteVersion = "2.0"
                }
            };
            foreach (ScenarioResult result in results)
            {
                result.ModelId = modelId;
                report.Add(result: result);
            }

            return report;
        }

        /// <summary>A dead provider route: every scenario failed in transport and is attributed to Environment.</summary>
        private static BenchmarkReport DeadRoute(string modelId = "LL Alpha Free")
        {
            return Report(modelId: modelId,
                Result(id: "g1_a", group: "G1", baseScore: 0, attribution: FailureAttribution.Environment),
                Result(id: "g2_a", group: "G2", baseScore: 0, attribution: FailureAttribution.Environment),
                Result(id: "g6_free_build", group: "G6", baseScore: 0, attribution: FailureAttribution.Environment));
        }

        /// <summary>The twin: the model answered and every scenario was graded, scoring zero.</summary>
        private static BenchmarkReport ScoredZero(string modelId = "zero/model")
        {
            return Report(modelId: modelId,
                Result(id: "g1_a", group: "G1", baseScore: 0, attribution: FailureAttribution.Model),
                Result(id: "g2_a", group: "G2", baseScore: 0, attribution: FailureAttribution.Model));
        }

        private static List<string> Texts(BenchmarkCardScene scene)
        {
            return scene.Shapes.Where(s => s.Kind == CardShapeKind.Text).Select(s => s.Text).ToList();
        }

        private static bool HasScoredSuiteTile(BenchmarkCardScene scene)
        {
            return scene.Shapes.Any(s => s.Kind == CardShapeKind.Text && s.Suffix == "/100");
        }

        [Test]
        public void AllEnvironmentRun_HasNoGradedScenarios()
        {
            BenchmarkReport dead = DeadRoute();

            Assert.IsFalse(condition: dead.HasGradedScenarios);
            Assert.AreEqual(expected: 0, actual: dead.ScenarioCount);
            Assert.AreEqual(expected: 3, actual: dead.UngradedResults);
            Assert.IsTrue(condition: ScoredZero().HasGradedScenarios,
                message: "a graded run that scored zero is still graded");
        }

        [Test]
        public void AllEnvironmentRun_ModelCard_SaysNoGradedScenarios_WithUnratedTiles()
        {
            BenchmarkCardScene card = BenchmarkReportFormatter.ModelCardScene(report: DeadRoute());
            List<string> texts = Texts(scene: card);

            Assert.IsFalse(condition: HasScoredSuiteTile(scene: card), message: "no tile may print a score out of 100");
            CollectionAssert.Contains(collection: texts, actual: BenchmarkReportFormatter.NoGradedScenarios);
            CollectionAssert.DoesNotContain(collection: texts, actual: "Failing · regular tier 0.0");
            Assert.IsFalse(condition: texts.Any(t =>
                t.StartsWith(value: "Failing", comparisonType: StringComparison.Ordinal)));
            CollectionAssert.DoesNotContain(collection: texts, actual: "0/0",
                message: "the verdict tile must not read 0/0 pass");
            CollectionAssert.Contains(collection: texts, actual: "0 of 3 results graded");
            Assert.AreEqual(expected: 3, actual: texts.Count(t => t == "not graded"),
                message: "G1, G2 and G6 ran but were not graded");
            Assert.AreEqual(expected: 5, actual: texts.Count(t => t == "not run"));
            Assert.IsTrue(condition: texts.Any(t =>
                t.StartsWith(value: "No model measurement: 3 result(s), none graded: 3 environment",
                    comparisonType: StringComparison.Ordinal)), message: "the footer says why the card is empty");
            StringAssert.StartsWith(expected: "No graded scenarios", actual: card.Description);
        }

        [Test]
        public void AllEnvironmentRun_ResultsCard_MarkdownAndIndex_AreUnrated()
        {
            BenchmarkReport dead = DeadRoute();

            BenchmarkCardScene results = BenchmarkReportFormatter.ResultsCardScene(report: dead);
            Assert.IsFalse(condition: HasScoredSuiteTile(scene: results));
            CollectionAssert.Contains(collection: Texts(scene: results),
                actual: BenchmarkReportFormatter.NoGradedScenarios);

            string md = BenchmarkReportFormatter.ToMarkdown(report: dead);
            StringAssert.StartsWith(expected: "# 🎮 LL Alpha Free — no graded scenarios", actual: md);
            StringAssert.Contains(expected: "> **No graded scenarios** · 3 result(s), none graded: 3 environment",
                actual: md);
            StringAssert.Contains(expected: "- **Scores:** unrated", actual: md);
            StringAssert.Contains(expected: "## 🎯 Game-fitness — n/a (no graded scenarios)", actual: md);
            StringAssert.DoesNotContain(expected: "Failing", actual: md);
            StringAssert.DoesNotContain(expected: "0/100", actual: md);

            string row = BenchmarkReportFormatter.IndexRow(report: dead, reportFileName: "BENCHMARK_x.md");
            StringAssert.Contains(expected: "| n/a (no graded scenarios) |", actual: row);
            StringAssert.DoesNotContain(expected: "**0**", actual: row);

            foreach (string svg in new[]
                     {
                         BenchmarkReportFormatter.ToSvg(report: dead),
                         BenchmarkReportFormatter.ToModelCardSvg(report: dead),
                         BenchmarkReportFormatter.ToModelCardSvg(report: dead, theme: CardTheme.Dark)
                     })
                Assert.DoesNotThrow(() => new XmlDocument().LoadXml(xml: svg));
        }

        [Test]
        public void GradedRunScoringZero_StillRendersItsScore()
        {
            BenchmarkReport zero = ScoredZero();

            BenchmarkCardScene card = BenchmarkReportFormatter.ModelCardScene(report: zero);
            List<string> texts = Texts(scene: card);
            Assert.IsTrue(
                condition: card.Shapes.Any(s => s.Kind == CardShapeKind.Text && s.Text == "0.0" && s.Suffix == "/100"),
                message: "the zero is a measured score and is printed as one");
            Assert.IsTrue(condition: texts.Any(t =>
                t.StartsWith(value: "Failing", comparisonType: StringComparison.Ordinal)));
            CollectionAssert.Contains(collection: texts, actual: "0/2");
            CollectionAssert.DoesNotContain(collection: texts, actual: BenchmarkReportFormatter.NoGradedScenarios);

            string md = BenchmarkReportFormatter.ToMarkdown(report: zero);
            StringAssert.StartsWith(expected: "# 🎮 zero/model — 0/100", actual: md);
            StringAssert.Contains(expected: "> **Failing**", actual: md);
            StringAssert.DoesNotContain(expected: "no graded scenarios", actual: md);
            StringAssert.Contains(expected: "| **0** |",
                actual: BenchmarkReportFormatter.IndexRow(report: zero, reportFileName: "r.md"));
        }

        [Test]
        public void UngradedRun_NamesEveryCauseOfExclusion()
        {
            ScenarioResult excluded = Result(id: "g5_custom", group: "G5", baseScore: 100);
            excluded.ExcludeFromScoring = true;
            BenchmarkReport report = Report(modelId: "mixed/model",
                Result(id: "g1_a", group: "G1", baseScore: 0, attribution: FailureAttribution.Environment),
                Result(id: "g2_a", group: "G2", baseScore: 0, attribution: FailureAttribution.Framework),
                Result(id: "g3_a", group: "G3", baseScore: 50, attribution: FailureAttribution.NotGraded),
                excluded);

            Assert.IsFalse(condition: report.HasGradedScenarios);
            StringAssert.Contains(expected: "4 result(s), none graded: 1 environment, 1 framework, 2 not graded",
                actual: BenchmarkReportFormatter.ToMarkdown(report: report));
        }

        [Test]
        public void PartialRun_GroupWithoutAGradedScenario_IsNotGradedRatherThanNotRun()
        {
            BenchmarkReport partial = Report(modelId: "partial/model",
                Result(id: "g1_a", group: "G1", baseScore: 100),
                Result(id: "g6_free_build", group: "G6", baseScore: 0, attribution: FailureAttribution.Environment));

            List<string> texts = Texts(scene: BenchmarkReportFormatter.ModelCardScene(report: partial));

            Assert.IsTrue(condition: partial.HasGradedScenarios);
            Assert.AreEqual(expected: 1, actual: texts.Count(t => t == "not graded"),
                message: "G6 ran and was not graded");
            Assert.AreEqual(expected: 6, actual: texts.Count(t => t == "not run"));
        }

        [Test]
        public void Comparison_ListsADeadRouteUnrankedAfterARealZero()
        {
            ModelSummary scored = ModelSummary.From(report: Report(modelId: "scored/model",
                Result(id: "g1_a", group: "G1", baseScore: 40),
                Result(id: "g2_a", group: "G2", baseScore: 60)));
            ModelSummary dead =
                ModelComparison.ParseSummaryJson(json: BenchmarkReportFormatter.ToJson(report: DeadRoute()));
            ModelSummary zero = ModelSummary.From(report: ScoredZero());
            List<ModelSummary> models = new() { dead, zero, scored };

            Assert.IsNotNull(anObject: dead);
            Assert.IsFalse(condition: dead.HasGradedScenarios, message: "the JSON round trip keeps the run unrated");
            Assert.IsTrue(condition: zero.HasGradedScenarios);

            string md = ModelComparison.Build(models: models);
            int scoredAt = md.IndexOf(value: "`scored/model`", comparisonType: StringComparison.Ordinal);
            int zeroAt = md.IndexOf(value: "`zero/model`", comparisonType: StringComparison.Ordinal);
            int deadAt = md.IndexOf(value: "`LL Alpha Free`", comparisonType: StringComparison.Ordinal);
            Assert.That(condition: scoredAt < zeroAt && zeroAt < deadAt,
                message: "a dead route never ranks among real scores");
            StringAssert.Contains(expected: "| – | `LL Alpha Free` | n/a (no graded scenarios) |", actual: md);
            StringAssert.Contains(expected: "| 2 | `zero/model` | **0** |", actual: md);
            StringAssert.Contains(expected: "1 model(s) have no graded scenarios", actual: md);
            string mermaid =
                md.Substring(startIndex: md.IndexOf(value: "```mermaid", comparisonType: StringComparison.Ordinal));
            StringAssert.DoesNotContain(expected: "LL Alpha Free",
                actual: mermaid.Substring(startIndex: 0,
                    length: mermaid.IndexOf(value: "```", startIndex: 3, comparisonType: StringComparison.Ordinal)));

            BenchmarkCardScene chart = ModelComparison.ComparisonScene(models: models);
            CollectionAssert.Contains(collection: Texts(scene: chart), actual: "unrated: no graded scenarios");
            Assert.DoesNotThrow(() => new XmlDocument().LoadXml(xml: ModelComparison.ToComparisonSvg(models: models)));
        }

        [Test]
        public void Comparison_OfOnlyDeadRoutes_HasNoRankAndNoChartBars()
        {
            List<ModelSummary> models = new()
            {
                ModelSummary.From(report: DeadRoute(modelId: "dead/a")),
                ModelSummary.From(report: DeadRoute(modelId: "dead/b"))
            };

            string md = ModelComparison.Build(models: models);

            StringAssert.Contains(expected: "| – | `dead/a` |", actual: md);
            StringAssert.Contains(expected: "| – | `dead/b` |", actual: md);
            StringAssert.Contains(expected: "_No model to chart", actual: md);
            StringAssert.DoesNotContain(expected: "Like-for-like", actual: md,
                message: "no graded model, nothing to compare like for like");
        }

        [Test]
        public void LikeForLike_UsesOnlyTheGroupsEveryComparedModelGraded()
        {
            ModelSummary full = ModelSummary.From(report: Report(modelId: "full/model",
                Result(id: "g1_a", group: "G1", baseScore: 100), Result(id: "g2_a", group: "G2", baseScore: 50),
                Result(id: "g6_free_build", group: "G6", baseScore: 90)));
            ModelSummary partial = ModelSummary.From(report: Report(modelId: "partial/model",
                Result(id: "g1_a", group: "G1", baseScore: 80), Result(id: "g2_a", group: "G2", baseScore: 60),
                Result(id: "g6_free_build", group: "G6", baseScore: 0, attribution: FailureAttribution.Environment)));
            ModelSummary dead = ModelSummary.From(report: DeadRoute());
            List<ModelSummary> models = new() { full, partial, dead };

            IReadOnlyList<string> shared = ModelComparison.SharedGroups(models: models);

            CollectionAssert.AreEqual(expected: new[] { "G1", "G2" }, actual: shared,
                message: "G6 is missing from one model; the dead route takes no part");
            Assert.AreEqual(expected: 75,
                actual: ModelComparison.LikeForLikeMean(model: full, sharedGroups: shared).Value, delta: 1e-9);
            Assert.AreEqual(expected: 70,
                actual: ModelComparison.LikeForLikeMean(model: partial, sharedGroups: shared).Value, delta: 1e-9);
            Assert.IsNull(anObject: ModelComparison.LikeForLikeMean(model: dead, sharedGroups: shared));

            string md = ModelComparison.Build(models: models);
            StringAssert.Contains(
                expected: "Like-for-like = the mean of the group scores over G1, G2, the groups every " +
                          "compared model graded.", actual: md);
            StringAssert.Contains(expected: "| # | Model | Suite | Like-for-like | Extreme |", actual: md);
            StringAssert.Contains(expected: "| 1 | `full/model` | **80** | 75 |", actual: md);
            StringAssert.Contains(expected: "| 2 | `partial/model` | **70** | 70 |", actual: md);
            CollectionAssert.Contains(collection: Texts(scene: ModelComparison.ComparisonScene(models: models)),
                actual: "Like-for-like = mean of the group scores over G1, G2, the groups every model graded.");
        }

        [Test]
        public void LikeForLike_OfModelsThatRanTheSameGroups_IsTheMeanOfTheirGroupScores()
        {
            ModelSummary a = ModelSummary.From(report: Report(modelId: "a/model",
                Result(id: "g1_a", group: "G1", baseScore: 100), Result(id: "g1_b", group: "G1", baseScore: 80),
                Result(id: "g2_a", group: "G2", baseScore: 60)));
            ModelSummary b = ModelSummary.From(report: Report(modelId: "b/model",
                Result(id: "g1_a", group: "G1", baseScore: 50), Result(id: "g2_a", group: "G2", baseScore: 70)));

            IReadOnlyList<string> shared = ModelComparison.SharedGroups(models: new List<ModelSummary> { a, b });

            CollectionAssert.AreEqual(expected: new[] { "G1", "G2" }, actual: shared);
            Assert.AreEqual(expected: (90 + 60) / 2.0,
                actual: ModelComparison.LikeForLikeMean(model: a, sharedGroups: shared).Value, delta: 1e-9,
                message: "each group weighs the same, unlike the per-scenario suite score (80)");
            Assert.AreEqual(expected: 80, actual: a.SuiteBase, delta: 1e-9);
        }

        [Test]
        public void LikeForLike_IsAbsentForOneModel_AndSaysSoWhenNoGroupIsShared()
        {
            ModelSummary g1 =
                ModelSummary.From(report: Report(modelId: "g1/model", Result(id: "g1_a", group: "G1", baseScore: 100)));
            ModelSummary g2 =
                ModelSummary.From(report: Report(modelId: "g2/model", Result(id: "g2_a", group: "G2", baseScore: 100)));

            StringAssert.DoesNotContain(expected: "Like-for-like",
                actual: ModelComparison.Build(models: new List<ModelSummary> { g1 }));

            string md = ModelComparison.Build(models: new List<ModelSummary> { g1, g2 });
            CollectionAssert.IsEmpty(
                collection: ModelComparison.SharedGroups(models: new List<ModelSummary> { g1, g2 }));
            StringAssert.Contains(expected: "No group was graded by every compared model", actual: md);
            StringAssert.Contains(expected: "| 1 | `g1/model` | **100** | – |", actual: md);
        }

        [Test]
        public void TargetDisplayName_NamesTheReport_WhileTheLabelStaysTheHandle()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "[{\"label\":\"beam\",\"displayName\":\"Beam Free\",\"model\":\"opencode/beam-free\"," +
                      "\"baseUrl\":\"http://127.0.0.1:8831/v1\"}," +
                      "{\"label\":\"glm\",\"display_name\":\"GLM-5.3-Flash Free\",\"model\":\"opencode/glm-5.3-flash-free\"," +
                      "\"baseUrl\":\"http://127.0.0.1:8832/v1\"}]");

            BenchmarkTarget beam = targets[index: 0];
            Assert.AreEqual(expected: "beam", actual: beam.Label);
            Assert.AreEqual(expected: "beam", actual: beam.Handle,
                message: "file names and the OnlyTargets filter keep the short label");
            Assert.AreEqual(expected: "Beam Free", actual: beam.ExplicitDisplayName);
            Assert.AreEqual(expected: "Beam Free", actual: beam.DisplayName,
                message: "the report's model id is the display name, not the label");
            Assert.IsTrue(condition: beam.HasDistinctDisplayName);
            Assert.AreEqual(expected: "GLM-5.3-Flash Free", actual: targets[index: 1].DisplayName,
                message: "display_name is an alias");
        }

        [Test]
        public void TargetWithoutDisplayName_KeepsTheNameItAlwaysHad()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "beam|opencode/beam-free|http://127.0.0.1:8831/v1; opencode/big-pickle|http://127.0.0.1:8832/v1");

            Assert.AreEqual(expected: "", actual: targets[index: 0].ExplicitDisplayName);
            Assert.AreEqual(expected: "beam", actual: targets[index: 0].DisplayName,
                message: "an existing label-only list names its reports as before");
            Assert.AreEqual(expected: "opencode/big-pickle", actual: targets[index: 1].DisplayName);
            Assert.IsFalse(condition: targets[index: 1].HasDistinctDisplayName);
            Assert.AreEqual(
                expected:
                "[{\"model\":\"opencode/beam-free\",\"baseUrl\":\"http://127.0.0.1:8831/v1\",\"label\":\"beam\"}]",
                actual: BenchmarkTargetList.ToJson(targets: new[] { targets[index: 0] }, includeLiteralKeys: false),
                message: "a list without display names serializes exactly as before");
        }

        [Test]
        public void TargetDisplayName_RoundTripsThroughJson()
        {
            BenchmarkTarget target = new(model: "opencode/beam-free", baseUrl: "http://127.0.0.1:8831/v1", apiKey: "",
                label: "beam",
                displayName: "Beam Free");

            string json = BenchmarkTargetList.ToJson(targets: new[] { target }, includeLiteralKeys: false);
            BenchmarkTarget back = BenchmarkTargetList.Parse(spec: json)[index: 0];

            StringAssert.Contains(expected: "\"displayName\":\"Beam Free\"", actual: json);
            Assert.AreEqual(expected: "Beam Free", actual: back.DisplayName);
            Assert.AreEqual(expected: "beam", actual: back.Handle);
        }

        [Test]
        public void TargetDisplayName_MustBeAString()
        {
            Assert.IsFalse(condition: BenchmarkTargetList.TryParse(
                spec: "[{\"displayName\":7,\"model\":\"m\",\"baseUrl\":\"http://h:1/v1\"}]", targets: out _,
                error: out string error));
            StringAssert.Contains(expected: "'displayName' must be a string", actual: error);
        }

        [Test]
        public void DuplicateDisplayNames_AreNumbered_WithoutRenamingDistinctLabels()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "[{\"label\":\"a\",\"displayName\":\"Same\",\"model\":\"m1\",\"baseUrl\":\"http://h:1/v1\"}," +
                      "{\"label\":\"b\",\"displayName\":\"Same\",\"model\":\"m2\",\"baseUrl\":\"http://h:2/v1\"}," +
                      "{\"displayName\":\"c\",\"model\":\"m3\",\"baseUrl\":\"http://h:3/v1\"}," +
                      "{\"label\":\"c\",\"model\":\"m4\",\"baseUrl\":\"http://h:4/v1\"}]");

            CollectionAssert.AreEqual(expected: new[] { "Same", "Same#2", "c", "c#2" },
                actual: targets.Select(t => t.DisplayName).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "a", "b", "m3", "c" },
                actual: targets.Select(t => t.Handle).ToArray(),
                message: "handles were already distinct, so no label changed");
        }

        [Test]
        public void StoredTarget_KeepsTheDisplayName_AndAnOldManifestStillResolves()
        {
            BenchmarkTarget target = new(model: "opencode/beam-free", baseUrl: "http://127.0.0.1:8831/v1", apiKey: "",
                label: "beam",
                displayName: "Beam Free");
            BenchmarkStoredTarget stored = BenchmarkStoredTarget.From(target: target, slug: "slug");

            Assert.AreEqual(expected: "Beam Free", actual: stored.DisplayName);
            Assert.AreEqual(expected: "Beam Free", actual: stored.ReportName);
            Assert.AreEqual(expected: "Beam Free", actual: stored.Resolve().DisplayName);
            Assert.AreEqual(expected: "Beam Free",
                actual: BenchmarkStoredTarget.Deferred(target: target, slug: "slug").DisplayName);

            BenchmarkStoredTarget legacy = JsonConvert.DeserializeObject<BenchmarkStoredTarget>(
                value: "{\"Slug\":\"slug\",\"Model\":\"opencode/beam-free\",\"BaseUrl\":\"http://127.0.0.1:8831/v1\"," +
                       "\"Label\":\"beam\"}");
            Assert.AreEqual(expected: "", actual: legacy.DisplayName);
            Assert.AreEqual(expected: "beam", actual: legacy.ReportName,
                message: "a manifest written before display names keeps its report name");
            Assert.AreEqual(expected: "beam", actual: legacy.Resolve().DisplayName);
        }

        [Test]
        public void StoredTarget_RejectsAChangedDisplayName_AndChecksLegacyReportsByIt()
        {
            BenchmarkStoredTarget original = BenchmarkStoredTarget.From(
                target: new BenchmarkTarget(model: "m", baseUrl: "http://h:1/v1", apiKey: "", label: "beam",
                    displayName: "Beam Free"), slug: "slug");
            BenchmarkStoredTarget renamed = BenchmarkStoredTarget.From(
                target: new BenchmarkTarget(model: "m", baseUrl: "http://h:1/v1", apiKey: "", label: "beam",
                    displayName: "Other"), slug: "slug");
            BenchmarkStoredTarget same = BenchmarkStoredTarget.From(
                target: new BenchmarkTarget(model: "m", baseUrl: "http://h:1/v1", apiKey: "", label: "beam",
                    displayName: "Beam Free"), slug: "slug");

            Assert.Throws<InvalidOperationException>(() => original.Validate(other: renamed));
            Assert.DoesNotThrow(() => original.Validate(other: same));
            Assert.DoesNotThrow(() => original.ValidateLegacyMetadata(
                metadata: new BenchmarkRunMetadata { ModelId = "Beam Free" }, selected: true, streaming: false,
                nativeTools: false));
            Assert.Throws<InvalidOperationException>(() => original.ValidateLegacyMetadata(
                metadata: new BenchmarkRunMetadata { ModelId = "beam" }, selected: true, streaming: false,
                nativeTools: false));
        }
    }
}
