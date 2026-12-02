using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreAI.Benchmarking;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Legacy JSON, Markdown and trace companions preserve the evidence of every retained result.</summary>
    public sealed class BenchmarkLegacyReportEvidenceEditModeTests
    {
        [Test]
        public void RealOldLayout_RepairPreservesKeptEvidenceAndReplacesEnvironmentRows()
        {
            string fixture = FixtureRoot();
            string originalJson = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json"));
            string originalMd = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md"));
            string trace = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.tools.jsonl"));
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(json: originalJson, markdown: originalMd, toolTraceJsonl: trace);
            ScenarioResult kept = state.Results[index: 0];
            ScenarioResult estimated = state.Results[index: 1];
            Assert.AreEqual(expected: 1, actual: kept.FailedToolCalls);
            Assert.AreEqual(expected: 0, actual: kept.InvalidCommands);
            Assert.IsTrue(condition: kept.TokensFromProvider);
            Assert.IsFalse(condition: estimated.TokensFromProvider);
            Assert.AreEqual(expected: 1.5, actual: kept.Score.EfficiencyBonus);
            Assert.AreEqual(expected: 2.5, actual: kept.Score.CorrectnessBonus);
            Assert.AreEqual(expected: 95, actual: kept.Score.Base);
            Assert.AreEqual(expected: 4, actual: kept.Score.Bonus);
            Assert.AreEqual(expected: 99, actual: kept.Score.Total);
            Assert.AreEqual(expected: "Checks the installed damage rule and hidden calls.", actual: kept.WhatItChecks);
            Assert.AreEqual(expected: "1 failed tool call(s)", actual: kept.Penalties.Single().Reason);
            Assert.AreEqual(expected: 2, actual: kept.Penalties.Single().Points);
            Assert.Greater(arg1: state.Segments.Single().WallSeconds, arg2: 300);
            string failure = kept.ImportedFailureMarkdown;
            string session = kept.ImportedSessionMarkdown;
            string scene = kept.ImportedSceneMarkdown;
            Assert.IsNotEmpty(aString: failure);
            Assert.IsNotEmpty(aString: session);
            Assert.IsNotEmpty(aString: scene);
            StringAssert.Contains(expected: failure, actual: originalMd);
            StringAssert.Contains(expected: session, actual: originalMd);
            StringAssert.Contains(expected: scene, actual: originalMd);
            string saved = JsonConvert.SerializeObject(value: state);
            state = JsonConvert.DeserializeObject<BenchmarkTargetState>(value: saved);
            List<string> raw = state.Results.Take(count: 2).Select(row => row.ImportedJson).ToList();
            BenchmarkReport keptBefore = new();
            keptBefore.Results.AddRange(collection: state.Results.Take(count: 2));
            double[] dimensions = keptBefore.DimensionBreakdown().Select(score => score.Score).ToArray();
            int executions = FakeRepair(state: state);
            Assert.AreEqual(expected: 1, actual: executions);
            string repairedMd = BenchmarkReportFormatter.ToMarkdown(report: state.ToReport());
            string repairedJson = BenchmarkReportFormatter.ToJson(report: state.ToReport());
            JObject originalMetadata =
                BenchmarkJson.ParseObject(json: originalJson)[propertyName: "metadata"] as JObject;
            JObject repairedMetadata =
                BenchmarkJson.ParseObject(json: repairedJson)[propertyName: "metadata"] as JObject;
            foreach (JProperty property in originalMetadata.Properties())
                Assert.IsTrue(
                    condition: JToken.DeepEquals(t1: property.Value, t2: repairedMetadata[propertyName: property.Name]),
                    message: property.Name);
            Assert.AreEqual(expected: (string)originalMetadata[propertyName: "timestampUtc"],
                actual: state.Segments[index: 0].StartedUtc);
            BenchmarkTargetState reimported = BenchmarkRunStore.ImportReport(json: repairedJson, markdown: repairedMd);
            Assert.AreEqual(expected: (string)originalMetadata[propertyName: "timestampUtc"],
                actual: reimported.Metadata.TimestampUtc);
            Assert.AreEqual(expected: state.Segments[index: 0].StartedUtc,
                actual: reimported.Segments[index: 0].StartedUtc);
            StringAssert.Contains(expected: failure, actual: repairedMd);
            StringAssert.Contains(expected: session, actual: repairedMd);
            StringAssert.DoesNotContain(expected: "_No session captured._", actual: repairedMd);
            foreach (string row in raw) StringAssert.Contains(expected: row, actual: repairedJson);
            BenchmarkReport keptAfter = new();
            keptAfter.Results.AddRange(collection: state.Results.Take(count: 2));
            CollectionAssert.AreEqual(expected: dimensions,
                actual: keptAfter.DimensionBreakdown().Select(score => score.Score).ToArray());
            Assert.AreEqual(expected: 2, actual: state.ToReport().TotalFailedToolCalls);
            Assert.AreEqual(expected: 2, actual: state.ToReport().TotalInvalidCommands);
            Assert.IsTrue(condition: state.Results[index: 0].TokensFromProvider);
            Assert.IsFalse(condition: state.Results[index: 1].TokensFromProvider);
            Assert.AreEqual(expected: 1.5, actual: state.Results[index: 0].Score.EfficiencyBonus);
            Assert.AreEqual(expected: 0.5, actual: state.Results[index: 1].Score.EfficiencyBonus);
            Assert.IsEmpty(aString: state.Results[index: 2].ImportedJson);
            Assert.AreEqual(expected: FailureAttribution.None, actual: state.Results[index: 2].Attribution);
            Assert.IsEmpty(aString: state.PreservedToolTraceJsonl);
            string[] repairedTrace = ToolTrace(state: state)
                .Split(separator: new[] { '\n' }, options: StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(
                expected: trace.Split(separator: new[] { '\n' }, options: StringSplitOptions.RemoveEmptyEntries)
                    .Length + executions,
                actual: repairedTrace.Length);
            Assert.AreEqual(expected: executions,
                actual: repairedTrace.Count(line =>
                    (string)BenchmarkJson.ParseObject(json: line)[propertyName: "name"] == "fake_repair"));
        }

        [Test]
        public void TraceOnly_RestoresFailedAndInvalidCommandCounts()
        {
            JObject report =
                BenchmarkJson.ParseObject(
                    json: File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json")));
            report[propertyName: "results"] =
                new JArray(content: ((JObject)report[propertyName: "results"][key: 0]).DeepClone());
            string id = (string)report[propertyName: "results"][key: 0][key: "scenarioId"];
            string trace = new JObject
            {
                [propertyName: "scenarioId"] = id, [propertyName: "name"] = "world_command",
                [propertyName: "status"] = "failed", [propertyName: "arguments"] = "{broken"
            }.ToString(formatting: Formatting.None);
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(json: report.ToString(), markdown: null, toolTraceJsonl: trace);
            Assert.AreEqual(expected: 1, actual: state.Results.Single().FailedToolCalls);
            Assert.AreEqual(expected: 1, actual: state.Results.Single().InvalidCommands);
        }

        [Test]
        public void TraceSplit_RepeatedAndUnknownScenarioCallsAreRetainedExactlyOnce()
        {
            string fixture = FixtureRoot();
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(
                    json: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json")));
            ScenarioResult repeated =
                JsonConvert.DeserializeObject<ScenarioResult>(
                    value: JsonConvert.SerializeObject(value: state.Results[index: 0]));
            repeated.Repetition = 2;
            state.Results.Add(item: repeated);
            string unknown = "{\"scenarioId\":\"unknown\",\"name\":\"unused\",\"status\":\"completed\"}\n";
            string trace = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.tools.jsonl")) + unknown;
            BenchmarkLegacyReportEvidence.Restore(state: state, markdown: null, toolTraceJsonl: trace);
            Assert.IsEmpty(aString: repeated.ToolTraceJsonl);
            Assert.IsEmpty(aString: state.Results[index: 0].ToolTraceJsonl);
            Assert.IsNotEmpty(aString: state.PreservedToolTraceJsonl);
            Assert.AreEqual(
                expected: trace.Split(separator: new[] { '\n' }, options: StringSplitOptions.RemoveEmptyEntries).Length,
                actual: ToolTrace(state: state)
                    .Split(separator: new[] { '\n' }, options: StringSplitOptions.RemoveEmptyEntries).Length);
        }

        [Test]
        public void CanonicalJson_UsesCamelCaseForSegmentsAndPenaltyDetails()
        {
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(
                    json: File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json")));
            state.Results[index: 0].ImportedJson = "";
            state.Results[index: 0].Penalties = new[] { new BenchmarkPenalty(reason: "Saved evidence", points: 2) };
            JObject output = BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()));
            Assert.IsNotNull(anObject: output[propertyName: "metadata"][key: "segments"][key: 0][key: "startedUtc"]);
            Assert.IsNull(anObject: output[propertyName: "metadata"][key: "segments"][key: 0][key: "StartedUtc"]);
            Assert.AreEqual(expected: "Saved evidence",
                actual: (string)output[propertyName: "results"][key: 0][key: "penaltyDetails"][key: 0][key: "reason"]);
            Assert.IsNull(
                anObject: output[propertyName: "results"][key: 0][key: "penaltyDetails"][key: 0][key: "Reason"]);
        }

        [TestCase(arg: "```lua\nunterminated")]
        [TestCase(arg: "```text\n```lua\nprint(1)\n```\n```")]
        [TestCase(arg: "```text\n" + "truncated block with no closing marker")]
        public void Sessions_ExpectedHeadersSurviveUnclosedNestedAndTruncatedFences(string transcript)
        {
            string fixture = FixtureRoot();
            string markdown = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md"));
            markdown = markdown.Replace(oldValue: "GOAL: The game has a runtime logic slot",
                newValue: transcript + "\nGOAL: The game has a runtime logic slot");
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(
                    json: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json")),
                    markdown: markdown);
            Assert.AreEqual(expected: 3,
                actual: state.Results.Count(result => result.ImportedSessionMarkdown.Length > 0));
            StringAssert.Contains(expected: transcript, actual: state.Results[index: 0].ImportedSessionMarkdown);
            StringAssert.Contains(expected: "Level-scaled damage",
                actual: state.Results[index: 1].ImportedSessionMarkdown);
            StringAssert.DoesNotContain(expected: "Level-scaled damage",
                actual: state.Results[index: 0].ImportedSessionMarkdown);
        }

        [Test]
        public void Sessions_MissingKeptRowRefusesRepairWithRowIdentity()
        {
            string fixture = FixtureRoot();
            string markdown = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md"));
            markdown = markdown.Replace(oldValue: "### G2 \u00b7 Level-scaled damage",
                newValue: "### removed kept section");
            InvalidDataException exception = Assert.Throws<InvalidDataException>(() => BenchmarkRunStore.ImportReport(
                json: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json")), markdown: markdown));
            StringAssert.Contains(expected: "g2_level_damage", actual: exception.Message);
            StringAssert.Contains(expected: "run 1", actual: exception.Message);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "# Missing report body")]
        [TestCase(arg: "## Session heading was corrupted")]
        public void Sessions_ProvidedMarkdownWithoutSessionHeadingRefusesRepair(string markdown)
        {
            InvalidDataException exception = Assert.Throws<InvalidDataException>(() => BenchmarkRunStore.ImportReport(
                json: File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json")),
                markdown: markdown));
            StringAssert.Contains(expected: "g2_flat_damage", actual: exception.Message);
            StringAssert.Contains(expected: "session", actual: exception.Message);
        }

        [Test]
        public void FailureSection_DeletedKeptEvidenceRefusesRepair()
        {
            string fixture = FixtureRoot();
            string json = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json"));
            string markdown = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md"));
            BenchmarkTargetState before = BenchmarkRunStore.ImportReport(json: json, markdown: markdown);
            markdown = markdown.Replace(oldValue: before.Results[index: 0].ImportedFailureMarkdown, newValue: "");
            InvalidDataException exception =
                Assert.Throws<InvalidDataException>(() =>
                    BenchmarkRunStore.ImportReport(json: json, markdown: markdown));
            StringAssert.Contains(expected: "g2_flat_damage", actual: exception.Message);
            StringAssert.Contains(expected: "failure section", actual: exception.Message);
        }

        [Test]
        public void SceneSection_ExplicitScreenshotWithoutEvidenceRefusesRepair()
        {
            string fixture = FixtureRoot();
            string json = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json"));
            string markdown = File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md"));
            BenchmarkTargetState state = BenchmarkRunStore.ImportReport(json: json, markdown: markdown);
            markdown = markdown.Replace(oldValue: state.Results[index: 0].ImportedSceneMarkdown, newValue: "");
            state.Results[index: 0].SceneScreenshotPng = new byte[] { 1 };
            InvalidDataException exception =
                Assert.Throws<InvalidDataException>(() =>
                    BenchmarkLegacyReportEvidence.Restore(state: state, markdown: markdown, toolTraceJsonl: null));
            StringAssert.Contains(expected: "g2_flat_damage", actual: exception.Message);
            StringAssert.Contains(expected: "scene section", actual: exception.Message);
        }

        [Test]
        public void SceneSection_HeroScreenshotDoesNotRequirePerScenarioSection()
        {
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(
                    json: File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json")));
            ScenarioResult hero = state.Results[index: 1];
            state.Results.Clear();
            state.Results.Add(item: hero);
            hero.Group = "G6";
            hero.ScenarioId = "g6_free_build";
            hero.SceneScreenshotPng = new byte[] { 1 };
            hero.SessionTranscript = "Completed hero session.";
            string markdown = BenchmarkReportFormatter.ToMarkdown(report: state.ToReport());
            Assert.DoesNotThrow(() =>
                BenchmarkLegacyReportEvidence.Restore(state: state, markdown: markdown, toolTraceJsonl: null));
            Assert.IsEmpty(aString: hero.ImportedSceneMarkdown);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void RepeatedRows_FailureAndSceneEvidenceBelongOnlyToEligibleRepetition(bool legacyHeadings)
        {
            string json = File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json"));
            BenchmarkTargetState state = BenchmarkRunStore.ImportReport(json: json);
            ScenarioResult first = state.Results[index: 1];
            ScenarioResult second =
                JsonConvert.DeserializeObject<ScenarioResult>(value: JsonConvert.SerializeObject(value: first));
            second.Repetition = 2;
            second.Failure = "Second run failed.";
            second.SceneScreenshotPng = new byte[] { 1 };
            state.Results.Clear();
            state.Results.Add(item: first);
            state.Results.Add(item: second);
            string secondFailure =
                "\n" + (legacyHeadings
                    ? "### " + second.ScenarioName
                    : BenchmarkReportFormatter.FailureHeading(result: second)) +
                "\n- \u22123 penalty: second run only\n";
            string secondScene = "\n" +
                                 (legacyHeadings
                                     ? BenchmarkReportFormatter.SceneHeading(result: second)
                                         .Replace(oldValue: " (run 2)", newValue: "")
                                     : BenchmarkReportFormatter.SceneHeading(result: second)) +
                                 "\n_Second run scene._\n\n![scene](fixture_g2_level_damage.png)\n";
            string markdown = "## Failed checkpoints\n" + secondFailure + "\n---\n## Full model session\n\n" +
                              BenchmarkReportFormatter.SessionHeading(result: first) + "\n\nfirst session\n\n" +
                              BenchmarkReportFormatter.SessionHeading(result: second) +
                              "\n\nsecond session\n\n---\n## Scene screenshots\n" + secondScene;
            BenchmarkLegacyReportEvidence.Restore(state: state, markdown: markdown, toolTraceJsonl: null);
            Assert.IsEmpty(aString: first.ImportedFailureMarkdown);
            Assert.IsEmpty(aString: first.ImportedSceneMarkdown);
            Assert.IsEmpty(collection: first.Penalties);
            Assert.AreEqual(expected: secondFailure, actual: second.ImportedFailureMarkdown);
            Assert.AreEqual(expected: secondScene, actual: second.ImportedSceneMarkdown);
            Assert.AreEqual(expected: 3, actual: second.Penalties.Single().Points);
        }

        [Test]
        public void RepeatedLegacyScene_WithoutRepetitionEvidenceRefusesAmbiguousRepair()
        {
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(
                    json: File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json")));
            ScenarioResult first = state.Results[index: 1];
            ScenarioResult second =
                JsonConvert.DeserializeObject<ScenarioResult>(value: JsonConvert.SerializeObject(value: first));
            second.Repetition = 2;
            state.Results.Clear();
            state.Results.Add(item: first);
            state.Results.Add(item: second);
            string markdown = "## Scene screenshots\n\n" + BenchmarkReportFormatter.SceneHeading(result: first) +
                              "\n\n![scene](fixture_g2_level_damage.png)\n";
            InvalidDataException exception =
                Assert.Throws<InvalidDataException>(() =>
                    BenchmarkLegacyReportEvidence.Restore(state: state, markdown: markdown, toolTraceJsonl: null));
            StringAssert.Contains(expected: "g2_level_damage", actual: exception.Message);
            StringAssert.Contains(expected: "ambiguous", actual: exception.Message);
        }

        [Test]
        public void Markdown_ReimportIsIdempotentAndSectionsKeepTheirOriginalBytes()
        {
            string fixture = FixtureRoot();
            BenchmarkTargetState state = BenchmarkRunStore.ImportReport(
                json: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json")),
                markdown: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md")));
            string[] sessions = state.Results.Select(result => result.ImportedSessionMarkdown).ToArray();
            string[] failures = state.Results.Select(result => result.ImportedFailureMarkdown).ToArray();
            string first = BenchmarkReportFormatter.ToMarkdown(report: state.ToReport());
            BenchmarkTargetState next =
                BenchmarkRunStore.ImportReport(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()),
                    markdown: first);
            string second = BenchmarkReportFormatter.ToMarkdown(report: next.ToReport());
            Assert.AreEqual(expected: first, actual: second);
            CollectionAssert.AreEqual(expected: sessions,
                actual: next.Results.Select(result => result.ImportedSessionMarkdown));
            CollectionAssert.AreEqual(expected: failures,
                actual: next.Results.Select(result => result.ImportedFailureMarkdown));
        }

        [Test]
        public void LegacyTableFailedCountWinsAndTraceLinesRemainVerbatim()
        {
            string fixture = FixtureRoot();
            string trace =
                "{\"scenarioId\":\"g2_flat_damage\",\"name\":\"execute_lua\",\"status\":\"completed\",\"latencyMs\":7.1137000000000006}\n";
            BenchmarkTargetState state = BenchmarkRunStore.ImportReport(
                json: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.json")),
                markdown: File.ReadAllText(path: Path.Combine(path1: fixture, path2: "legacy.md")),
                toolTraceJsonl: trace);
            Assert.AreEqual(expected: 1, actual: state.Results[index: 0].FailedToolCalls);
            Assert.AreEqual(expected: trace, actual: state.Results[index: 0].ToolTraceJsonl);
            Assert.AreEqual(expected: trace, actual: ToolTrace(state: state));
        }

        [Test]
        [Explicit(
            reason:
            "Read-only verification of all six owner reports; writes only to a new system temporary directory.")]
        public void RealReports_TemporaryFakeRepairPreservesEveryKeptMarkdownSectionAndCounter()
        {
            string root = Path.Combine(path1: RepositoryRoot(), path2: "TestResults", path3: "CoreAI",
                path4: "Benchmarks");
            if (!Directory.Exists(path: root))
                Assert.Ignore(
                    message: "The six owner reports are benchmark artifacts, not checkout content; skip when absent.");
            string destination =
                Path.Combine(path1: Path.GetTempPath(),
                    path2: "CoreAI-legacy-repair-" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: destination);
            string[] reports = Directory.GetFiles(path: root, searchPattern: "BENCHMARK_20261015_224850_*.json");
            Assert.AreEqual(expected: 6, actual: reports.Length);
            foreach (string source in reports.OrderBy(path => path, comparer: StringComparer.Ordinal))
            {
                string stem = Path.GetFileNameWithoutExtension(path: source);
                foreach (string extension in new[] { ".json", ".md", ".tools.jsonl" })
                    File.Copy(sourceFileName: Path.Combine(path1: root, path2: stem + extension),
                        destFileName: Path.Combine(path1: destination, path2: stem + extension));
                string json = File.ReadAllText(path: Path.Combine(path1: destination, path2: stem + ".json"));
                string md = File.ReadAllText(path: Path.Combine(path1: destination, path2: stem + ".md"));
                string trace = File.ReadAllText(path: Path.Combine(path1: destination, path2: stem + ".tools.jsonl"));
                BenchmarkTargetState state =
                    BenchmarkRunStore.ImportReport(json: json, markdown: md, toolTraceJsonl: trace);
                JObject original = BenchmarkJson.ParseObject(json: json);
                JObject before =
                    BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()));
                AssertRecordedMetadataEqual(original: (JObject)original[propertyName: "metadata"],
                    repaired: (JObject)before[propertyName: "metadata"]);
                foreach (JProperty property in ((JObject)original[propertyName: "summary"]).Properties())
                    Assert.IsTrue(
                        condition: JToken.DeepEquals(t1: property.Value,
                            t2: before[propertyName: "summary"][key: property.Name]),
                        message: stem + " summary " + property.Name);
                Assert.AreEqual(expected: (string)original[propertyName: "metadata"][key: "timestampUtc"],
                    actual: state.Segments[index: 0].StartedUtc);
                List<ScenarioResult> kept =
                    state.Results.Where(row => row.Attribution != FailureAttribution.Environment).ToList();
                string[] originalOrder = state.Results.Select(selector: RowKey).ToArray();
                HashSet<string> changedGroups = new(collection: state.Results
                    .Where(row => row.Attribution == FailureAttribution.Environment).Select(row => row.Group));
                int failedKept = kept.Sum(row => row.FailedToolCalls);
                int invalidKept = kept.Sum(row => row.InvalidCommands);
                string[] traceKept = kept.SelectMany(row =>
                        row.ToolTraceJsonl.Split(separator: new[] { '\n' },
                            options: StringSplitOptions.RemoveEmptyEntries))
                    .ToArray();
                Assert.IsTrue(condition: kept.All(row => row.ImportedSessionMarkdown.Length > 0));
                int reruns = FakeRepair(state: state);
                string outputMd = RenderWithScenes(state: state);
                string outputJson = BenchmarkReportFormatter.ToJson(report: state.ToReport());
                string outputTrace = ToolTrace(state: state);
                JObject repaired = BenchmarkJson.ParseObject(json: outputJson);
                AssertRecordedMetadataEqual(original: (JObject)original[propertyName: "metadata"],
                    repaired: (JObject)repaired[propertyName: "metadata"]);
                CollectionAssert.AreEqual(expected: originalOrder, actual: state.Results.Select(selector: RowKey));
                IReadOnlyList<string> rawRows = BenchmarkJson.RawArrayObjects(json: json, propertyName: "results");
                foreach (ScenarioResult row in kept)
                {
                    Assert.AreEqual(
                        expected: rawRows[index: Array.IndexOf(array: originalOrder, value: RowKey(row: row))],
                        actual: row.ImportedJson);
                    StringAssert.Contains(expected: row.ImportedJson, actual: outputJson);
                    StringAssert.Contains(expected: row.ImportedSessionMarkdown, actual: outputMd);
                    if (row.ImportedFailureMarkdown.Length > 0)
                        StringAssert.Contains(expected: row.ImportedFailureMarkdown, actual: outputMd);
                    if (row.ImportedSceneMarkdown.Length > 0)
                        StringAssert.Contains(expected: row.ImportedSceneMarkdown, actual: outputMd);
                }

                foreach (JProperty group in ((JObject)original[propertyName: "summary"][key: "groups"]).Properties())
                    if (!changedGroups.Contains(item: group.Name))
                        Assert.IsTrue(
                            condition: JToken.DeepEquals(t1: group.Value,
                                t2: repaired[propertyName: "summary"][key: "groups"][key: group.Name]),
                            message: stem + " unchanged group " + group.Name);
                foreach (string line in traceKept) StringAssert.Contains(expected: line + "\n", actual: outputTrace);
                Assert.AreEqual(expected: failedKept + reruns, actual: state.ToReport().TotalFailedToolCalls);
                Assert.AreEqual(expected: invalidKept + 2 * reruns, actual: state.ToReport().TotalInvalidCommands);
                BenchmarkTargetState reimported = BenchmarkRunStore.ImportReport(json: outputJson, markdown: outputMd,
                    toolTraceJsonl: outputTrace);
                Assert.AreEqual(expected: outputMd, actual: RenderWithScenes(state: reimported),
                    message: stem + " Markdown idempotence");
                Assert.AreEqual(expected: outputJson,
                    actual: BenchmarkReportFormatter.ToJson(report: reimported.ToReport()),
                    message: stem + " JSON idempotence");
                foreach (ScenarioResult row in kept)
                {
                    ScenarioResult restored =
                        reimported.Results.Single(candidate => RowKey(row: candidate) == RowKey(row: row));
                    Assert.AreEqual(expected: row.TokensFromProvider, actual: restored.TokensFromProvider);
                    Assert.AreEqual(expected: row.Score.EfficiencyBonus, actual: restored.Score.EfficiencyBonus);
                    Assert.AreEqual(expected: row.ImportedSessionMarkdown, actual: restored.ImportedSessionMarkdown);
                    Assert.AreEqual(expected: row.ImportedFailureMarkdown, actual: restored.ImportedFailureMarkdown);
                    Assert.AreEqual(expected: row.ImportedSceneMarkdown, actual: restored.ImportedSceneMarkdown);
                }

                File.WriteAllText(path: Path.Combine(path1: destination, path2: stem + ".md"), contents: outputMd);
                File.WriteAllText(path: Path.Combine(path1: destination, path2: stem + ".json"), contents: outputJson);
                File.WriteAllText(path: Path.Combine(path1: destination, path2: stem + ".tools.jsonl"),
                    contents: outputTrace);
                TestContext.Progress.WriteLine(
                    value:
                    $"{stem}: lines {md.Split(separator: '\n').Length - 1} -> {outputMd.Split(separator: '\n').Length - 1}; " +
                    $"failed {(int)original[propertyName: "summary"][key: "failedToolCalls"]} -> {state.ToReport().TotalFailedToolCalls}; " +
                    $"invalid {(int)original[propertyName: "summary"][key: "invalidCommands"]} -> {state.ToReport().TotalInvalidCommands}; " +
                    $"tokens {(int)original[propertyName: "summary"][key: "totalTokens"]} -> {state.ToReport().TotalTokens}; " +
                    $"tool calls {(int)original[propertyName: "summary"][key: "totalToolCalls"]} -> {state.ToReport().TotalToolCalls}; " +
                    $"reruns {reruns}; kept {kept.Count}; raw rows/sections/traces/order/metadata/groups/idempotence verified; output {destination}");
            }
        }

        private static string RowKey(ScenarioResult row)
        {
            return row.ScenarioId + "/" + row.Repetition;
        }

        private static void AssertRecordedMetadataEqual(JObject original, JObject repaired)
        {
            foreach (JProperty property in original.Properties())
                Assert.IsTrue(
                    condition: JToken.DeepEquals(t1: property.Value, t2: repaired[propertyName: property.Name]),
                    message: "Metadata changed: " + property.Name);
        }

        private static string RenderWithScenes(BenchmarkTargetState state)
        {
            string markdown = BenchmarkReportFormatter.ToMarkdown(report: state.ToReport());
            List<ScenarioResult> scenes = state.Results
                .Where(row => !string.IsNullOrEmpty(value: row.ImportedSceneMarkdown))
                .ToList();
            if (scenes.Count > 0)
                markdown += "\n\n---\n## Scene screenshots\n\n_Original per-scenario scene evidence._\n" +
                            string.Concat(values: scenes.Select(row => row.ImportedSceneMarkdown));
            return markdown;
        }

        [Test]
        public void UnchangedSummary_PreservesOriginalRoundingForGroupMeansAndEverySavedCounter()
        {
            JObject document =
                BenchmarkJson.ParseObject(
                    json: File.ReadAllText(path: Path.Combine(path1: FixtureRoot(), path2: "legacy.json")));
            JArray rows = (JArray)document[propertyName: "results"];
            rows.RemoveAt(index: 2);
            rows[index: 0][key: "group"] = "G7";
            rows[index: 0][key: "base"] = 0;
            rows[index: 0][key: "extreme"] = true;
            rows[index: 1][key: "group"] = "G7";
            rows[index: 1][key: "base"] = 47.826087;
            rows[index: 1][key: "extreme"] = false;
            document[propertyName: "summary"] = BenchmarkJson.ParseObject(
                json:
                "{\"groups\":{\"G7\":{\"meanBase\":23.913043,\"scenarios\":2,\"pass\":0,\"regularBase\":47.826087,\"regularScenarios\":1,\"extremeBase\":0,\"extremeScenarios\":1,\"extremePass\":0}},\"totalLatencyMs\":331732.50840000005}");
            BenchmarkTargetState state =
                BenchmarkRunStore.ImportReport(json: document.ToString(formatting: Formatting.None));
            JObject output = BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()));
            Assert.AreEqual(expected: 23.913043, actual: state.ToReport().GroupBreakdown().Single().MeanBase);
            foreach (JProperty property in ((JObject)document[propertyName: "summary"]).Properties())
                Assert.IsTrue(
                    condition: JToken.DeepEquals(t1: property.Value,
                        t2: output[propertyName: "summary"][key: property.Name]), message: property.Name);
            string saved = BenchmarkReportFormatter.ToJson(report: state.ToReport());
            Assert.AreEqual(expected: saved,
                actual: BenchmarkReportFormatter.ToJson(report: BenchmarkRunStore.ImportReport(json: saved)
                    .ToReport()));
        }

        private static int FakeRepair(BenchmarkTargetState state)
        {
            int executed = 0;
            List<BenchmarkPlannedScenario> plan = state.Results.Select(row => new BenchmarkPlannedScenario
            {
                Id = row.ScenarioId, Group = row.Group, Extreme = row.Extreme, Repetition = row.Repetition
            }).ToList();
            foreach (ScenarioResult old in state.Results.Where(row => row.Attribution == FailureAttribution.Environment)
                         .ToArray())
            {
                ScenarioResult replacement =
                    JsonConvert.DeserializeObject<ScenarioResult>(value: JsonConvert.SerializeObject(value: old));
                replacement.Attribution = FailureAttribution.None;
                replacement.Failure = "";
                replacement.ImportedJson = "";
                replacement.ImportedFailureMarkdown = "";
                replacement.ImportedSessionMarkdown = "";
                replacement.ImportedSceneMarkdown = "";
                replacement.SessionTranscript = "Fake completed scenario transcript.";
                replacement.PromptTokens = 100;
                replacement.CompletionTokens = 50;
                replacement.ToolCalls = 1;
                replacement.TokensFromProvider = true;
                replacement.FailedToolCalls = 1;
                replacement.InvalidCommands = 2;
                replacement.ToolTraceJsonl = new JObject
                {
                    [propertyName: "scenarioId"] = replacement.ScenarioId, [propertyName: "name"] = "fake_repair",
                    [propertyName: "status"] = "failed"
                }.ToString(formatting: Formatting.None) + "\n";
                state.Merge(result: replacement, plan: plan);
                executed++;
            }

            return executed;
        }

        private static string ToolTrace(BenchmarkTargetState state)
        {
            return state.PreservedToolTraceJsonl +
                   string.Concat(values: state.Results.Select(row => row.ToolTraceJsonl));
        }

        private static string FixtureRoot()
        {
            return Path.Combine(RepositoryRoot(), "Assets", "CoreAiUnity", "Tests", "EditMode", "Fixtures",
                "BenchmarkLegacyReport");
        }

        private static string RepositoryRoot()
        {
            DirectoryInfo directory = new(path: Environment.CurrentDirectory);
            while (directory != null &&
                   !Directory.Exists(path: Path.Combine(path1: directory.FullName, path2: "Assets")))
                directory = directory.Parent;
            if (directory == null)
                throw new DirectoryNotFoundException(message: "Cannot locate the repository Assets directory.");
            return directory.FullName;
        }
    }
}
