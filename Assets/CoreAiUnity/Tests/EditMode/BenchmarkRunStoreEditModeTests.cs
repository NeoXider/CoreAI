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
    /// <summary>Portable checkpoint, compatibility, interruption and legacy-report repair regression tests.</summary>
    public sealed class BenchmarkRunStoreEditModeTests
    {
        private string _root;

        [Test]
        public void ProductionStyleCompanionRestore_RefreshesBaselineAfterRecoveredEvidence()
        {
            const string json =
                "{\"metadata\":{\"runId\":\"run\",\"modelId\":\"model\"},\"summary\":{\"meanEfficiencyBonus\":1.234568},\"results\":[{\"scenarioId\":\"scenario\",\"scenarioName\":\"Scenario\",\"group\":\"G1\",\"base\":95,\"bonus\":4,\"total\":99,\"classification\":\"Pass\"}]}";
            const string markdown =
                "| Scenario | G1 | 95 | 4 (1.2) | 99 | PASS | 1 |\n\n## Full model session\n\n### G1 \u00b7 Scenario\n\nOriginal transcript.\n";
            BenchmarkTargetState state = BenchmarkRunStore.ImportReport(json: json);
            BenchmarkLegacyReportEvidence.Restore(state: state, markdown: markdown, toolTraceJsonl: null);
            state.RefreshSummaryBaseline();
            JObject baseline = BenchmarkJson.ParseObject(json: state.BaselineSummaryJson);
            Assert.AreEqual(expected: 1.2, actual: (double)baseline[propertyName: "meanEfficiencyBonus"]);
            JObject repaired =
                BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()));
            Assert.AreEqual(expected: 1.234568,
                actual: (double)repaired[propertyName: "summary"][key: "meanEfficiencyBonus"]);
        }

        [Test]
        public void ArtifactRecovery_AmbiguousSuccessfulHeroOwnershipRefusesInsteadOfSwappingImages()
        {
            BenchmarkTargetState state = new()
            {
                Results = new List<ScenarioResult>
                {
                    new() { ScenarioId = "g6_free_build", Group = "G6" },
                    new() { ScenarioId = "g6_free_build_vision", Group = "G6" }
                }
            };
            File.WriteAllBytes(path: Path.Combine(path1: _root, path2: "report_g6_free_build_hero.png"),
                bytes: new byte[] { 1 });
            InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
                BenchmarkArtifactRecovery.RestoreVisualArtifacts(state: state, directory: _root, stem: "report"));
            StringAssert.Contains(expected: "owns the hero image", actual: error.Message);
            Assert.IsNull(anObject: state.Results[index: 0].SceneScreenshotPng);
            Assert.IsNull(anObject: state.Results[index: 1].SceneScreenshotPng);
        }

        [Test]
        public void NeedsWork_CompletedStateRepairsMissingMarkerAndMissingReportReopensTarget()
        {
            BenchmarkRunManifest manifest = new() { RunId = "run" };
            BenchmarkStoredTarget target =
                BenchmarkStoredTarget.Deferred(
                    target: new BenchmarkTarget(model: "model", baseUrl: "http://localhost/v1"), slug: "target");
            manifest.Targets.Add(item: target);
            BenchmarkRunStore store = new(resultsRoot: _root, runId: "run");
            store.Save(slug: "target", state: new BenchmarkTargetState
            {
                ReportsWritten = true, Metadata = new BenchmarkRunMetadata { RunId = "run", ModelId = "model" }
            });
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "target.json"), contents: "{}");
            File.Delete(path: store.CompletionPath(slug: "target"));
            Assert.IsFalse(condition: store.NeedsWork(manifest: manifest, target: target));
            Assert.IsTrue(condition: File.Exists(path: store.CompletionPath(slug: "target")));
            File.Delete(path: Path.Combine(path1: _root, path2: "target.json"));
            Assert.IsTrue(condition: store.NeedsWork(manifest: manifest, target: target));
        }

        [Test]
        public void BenchmarkJson_PreservesIsoStringsAndExactRawResultObjectText()
        {
            const string timestamp = "2026-10-15T17:48:50.1764570Z";
            const string row =
                "{ \"value\":7.1137000000000006, \"date\":\"2026-10-15T17:48:50.1764570Z\", \"text\":\"} escaped \\\"\" }";
            foreach (string newline in new[] { "\n", "\r\n" })
            {
                string source = "{" + newline + "\"metadata\":{\"timestampUtc\":\"" + timestamp + "\"}," + newline +
                                "\"results\": [" + newline + row + newline + "]}";
                JObject document = BenchmarkJson.ParseObject(json: source);
                Assert.AreEqual(expected: JTokenType.String,
                    actual: document[propertyName: "metadata"][key: "timestampUtc"].Type);
                Assert.AreEqual(expected: timestamp,
                    actual: document[propertyName: "metadata"].ToObject<BenchmarkRunMetadata>().TimestampUtc);
                CollectionAssert.AreEqual(expected: new[] { row },
                    actual: BenchmarkJson.RawArrayObjects(json: source, propertyName: "results"));
            }
        }

        [Test]
        public void Store_RoundTripsMetadataAndSegmentTimestampStringsWithoutDateCoercion()
        {
            const string timestamp = "2026-10-15T17:48:50.1764570Z";
            BenchmarkTargetState state = new()
            {
                Metadata = new BenchmarkRunMetadata { RunId = "run", TimestampUtc = timestamp },
                Segments = new List<BenchmarkRunSegment> { new() { StartedUtc = timestamp, WallSeconds = 2.25 } }
            };
            BenchmarkRunStore store = new(resultsRoot: _root, runId: "run");
            store.Save(slug: "target", state: state);
            BenchmarkTargetState loaded = store.Load(slug: "target");
            Assert.AreEqual(expected: timestamp, actual: loaded.Metadata.TimestampUtc);
            Assert.AreEqual(expected: timestamp, actual: loaded.Segments[index: 0].StartedUtc);
        }

        [TestCase(arg: FailureAttribution.Model)]
        [TestCase(arg: FailureAttribution.Environment)]
        public void ArtifactRecovery_FailedVisionKeepsTextHeroReplayAndItsOwnScene(FailureAttribution attribution)
        {
            ScenarioResult text = new() { ScenarioId = "g6_free_build", Group = "G6" };
            ScenarioResult vision = new()
            {
                ScenarioId = "g6_free_build_vision", Group = "G6", Failure = "Interrupted vision build",
                Attribution = attribution
            };
            BenchmarkTargetState state = new()
                { PreserveResultOrder = true, Results = new List<ScenarioResult> { text, vision } };
            byte[] hero = { 1, 2, 3 };
            byte[] separate = { 4, 5, 6 };
            File.WriteAllBytes(path: Path.Combine(path1: _root, path2: "report_g6_free_build_hero.png"), bytes: hero);
            File.WriteAllBytes(path: Path.Combine(path1: _root, path2: "report_g6_free_build.png"),
                bytes: new byte[] { 99 });
            File.WriteAllBytes(path: Path.Combine(path1: _root, path2: "report_g6_free_build_vision.png"),
                bytes: separate);
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "report_g6_replay.lua"),
                contents: "return 'text replay'");
            Assert.AreSame(expected: text,
                actual: BenchmarkArtifactRecovery.RestoreVisualArtifacts(state: state, directory: _root,
                    stem: "report"));
            Assert.AreSame(expected: text,
                actual: BenchmarkArtifactRecovery.FindFreeBuildHeroResult(results: state.Results));
            CollectionAssert.AreEqual(expected: hero, actual: text.SceneScreenshotPng);
            CollectionAssert.AreEqual(expected: separate, actual: vision.SceneScreenshotPng);
            Assert.AreEqual(expected: "return 'text replay'", actual: text.LuaReplayScript);
            Assert.IsEmpty(aString: vision.LuaReplayScript);
            if (attribution == FailureAttribution.Environment)
            {
                state.Merge(result: new ScenarioResult { ScenarioId = vision.ScenarioId, Group = "G6" }, plan: new[]
                {
                    new BenchmarkPlannedScenario { Id = text.ScenarioId, Group = "G6", Repetition = 1 },
                    new BenchmarkPlannedScenario { Id = vision.ScenarioId, Group = "G6", Repetition = 1 }
                });
                Assert.AreSame(expected: text,
                    actual: BenchmarkArtifactRecovery.FindFreeBuildHeroResult(results: state.Results));
                CollectionAssert.AreEqual(expected: hero, actual: text.SceneScreenshotPng);
                Assert.IsNotEmpty(aString: text.LuaReplayScript);
            }
        }

        [Test]
        public void LegacyMerge_ReplacementsKeepOriginalPositionsDespiteDifferentPlanOrder()
        {
            BenchmarkTargetState state = new() { PreserveResultOrder = true };
            ScenarioResult visual = new() { ScenarioId = "visual", Group = "G6" };
            state.Results.Add(item: visual);
            state.Results.Add(item: new ScenarioResult
                { ScenarioId = "regular", Group = "G1", Attribution = FailureAttribution.Environment });
            BenchmarkPlannedScenario[] plan =
            {
                new() { Id = "regular", Group = "G1", Repetition = 1 },
                new() { Id = "visual", Group = "G6", Repetition = 1 },
                new() { Id = "missing", Group = "G2", Repetition = 1 }
            };
            ScenarioResult replacement = new() { ScenarioId = "regular", Group = "G1" };
            state.Merge(result: replacement, plan: plan);
            state.Merge(result: new ScenarioResult { ScenarioId = "missing", Group = "G2" }, plan: plan);
            CollectionAssert.AreEqual(expected: new[] { "visual", "regular", "missing" },
                actual: state.Results.Select(result => result.ScenarioId));
            Assert.AreSame(expected: visual, actual: state.Results[index: 0]);
            Assert.AreSame(expected: replacement, actual: state.Results[index: 1]);
        }

        [Test]
        public void BackupReportFiles_SameClockTickAcrossTargetsCannotCollideOnIndex()
        {
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "BENCHMARK_run_a.json"), contents: "a");
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "BENCHMARK_run_b.json"), contents: "b");
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "INDEX.md"), contents: "original index");
            BenchmarkRunStore.BackupReportFiles(root: _root, stem: "BENCHMARK_run_a", stamp: "same_tick");
            BenchmarkRunStore.BackupReportFiles(root: _root, stem: "BENCHMARK_run_b", stamp: "same_tick");
            BenchmarkRunStore.BackupReportFiles(root: _root, stem: "BENCHMARK_run_a", stamp: "same_tick");
            string[] backups = Directory.GetFiles(path: _root, searchPattern: "INDEX.md.bak-*");
            Assert.AreEqual(expected: 3, actual: backups.Length);
            foreach (string path in backups)
                Assert.AreEqual(expected: "original index", actual: File.ReadAllText(path: path));
        }

        [Test]
        public void RetryPolicyAndParallelExecution_AreIndependentOfSavedSecretSource()
        {
            Assert.IsTrue(condition: BenchmarkRunManifest.OptionMatches(key: "COREAI_BENCHMARK_RETRIES", current: "4",
                saved: "1"));
            BenchmarkRunManifest manifest = new() { UseDefaultSecretSource = true, ParallelExecution = false };
            manifest.UseDefaultSecretSource = false;
            Assert.IsFalse(condition: manifest.ParallelExecution);
            manifest.ParallelExecution = true;
            manifest.UseDefaultSecretSource = true;
            Assert.IsTrue(condition: manifest.ParallelExecution);
        }

        [Test]
        public void BenchmarkingAssembly_UsesPrecompiledNewtonsoftWithoutAnAsmdefReference()
        {
            DirectoryInfo root = new(path: Directory.GetCurrentDirectory());
            while (root != null &&
                   !File.Exists(path: Path.Combine(path1: root.FullName,
                       path2: "Assets/CoreAI/Runtime/Core/CoreAI.Core.asmdef")))
                root = root.Parent;
            Assert.IsNotNull(anObject: root,
                message: "The repository root must be available to validate shipped assembly references.");
            JObject definition = BenchmarkJson.ParseObject(json: File.ReadAllText(path: Path.Combine(
                path1: root.FullName,
                path2: "Assets/CoreAI/Runtime/Core/Features/Benchmarking/CoreAI.Benchmarking.asmdef")));
            Assert.IsTrue(condition: (bool)definition[propertyName: "overrideReferences"]);
            CollectionAssert.Contains(collection: definition[propertyName: "precompiledReferences"].Values<string>(),
                actual: "Newtonsoft.Json.dll");
            CollectionAssert.DoesNotContain(collection: definition[propertyName: "references"].Values<string>(),
                actual: "Unity.Newtonsoft.Json");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void AtomicWrite_RetriesTransientCommitFailuresWithoutLosingPreviousData(bool accessDenied)
        {
            string path = Path.Combine(path1: _root, path2: "checkpoint.json");
            File.WriteAllText(path: path, contents: "original");
            int attempts = 0;
            List<int> backoffs = new();
            BenchmarkRunStore.AtomicWrite(path: path, content: "replacement", (temporary, destination) =>
            {
                attempts++;
                if (attempts < 4)
                {
                    Assert.AreEqual(expected: "original", actual: File.ReadAllText(path: destination));
                    if (accessDenied) throw new UnauthorizedAccessException(message: "Transient file scanner lock");
                    throw new IOException(message: "Transient file scanner lock");
                }

                File.Replace(sourceFileName: temporary, destinationFileName: destination,
                    destinationBackupFileName: null);
            }, milliseconds => backoffs.Add(item: milliseconds));
            Assert.AreEqual(expected: 4, actual: attempts);
            CollectionAssert.AreEqual(expected: new[] { 15, 30, 60 }, actual: backoffs);
            Assert.AreEqual(expected: "replacement", actual: File.ReadAllText(path: path));
            Assert.IsEmpty(collection: Directory.GetFiles(path: _root, searchPattern: "*.tmp-*"));
        }

        [Test]
        public void AtomicWrite_PermanentCommitFailurePreservesOriginalAndCleansTemporary()
        {
            string path = Path.Combine(path1: _root, path2: "checkpoint.json");
            File.WriteAllText(path: path, contents: "original");
            int attempts = 0;
            Assert.Throws<IOException>(() => BenchmarkRunStore.AtomicWrite(path: path, content: "replacement",
                (temporary, destination) =>
                {
                    attempts++;
                    throw new IOException(message: "Permanent commit failure");
                }, milliseconds => { }));
            Assert.AreEqual(expected: 4, actual: attempts);
            Assert.AreEqual(expected: "original", actual: File.ReadAllText(path: path));
            Assert.IsEmpty(collection: Directory.GetFiles(path: _root, searchPattern: "*.tmp-*"));
        }

        [Test]
        public void IncompleteRuns_SkipsInvalidAndCorruptFoldersAndNeverReadsLargeStates()
        {
            BenchmarkRunStore completed = new(resultsRoot: _root, runId: "20261016_114850");
            completed.SaveManifest(manifest: Manifest(runId: "20261016_114850"));
            completed.Save(slug: "target", state: new BenchmarkTargetState { ReportsWritten = true });
            File.WriteAllText(path: Path.Combine(path1: completed.DirectoryPath, path2: "target.state.json"),
                contents: "unreadable state with a valid completion marker");
            Assert.IsEmpty(collection: BenchmarkRunStore.ListIncompleteRuns(root: _root));
            File.Delete(path: completed.CompletionPath(slug: "target"));
            CollectionAssert.AreEqual(expected: new[] { "20261016_114850" },
                actual: BenchmarkRunStore.ListIncompleteRuns(root: _root));
            completed.MarkCompleted(slug: "target");
            string invalid = Path.Combine(path1: _root, path2: ".runs", path3: "bad.id");
            Directory.CreateDirectory(path: invalid);
            File.WriteAllText(path: Path.Combine(path1: invalid, path2: "manifest.json"), contents: "{}");
            string corrupt = Path.Combine(path1: _root, path2: ".runs", path3: "corrupt");
            Directory.CreateDirectory(path: corrupt);
            File.WriteAllText(path: Path.Combine(path1: corrupt, path2: "manifest.json"), contents: "{torn");
            Dictionary<string, string> invalidManifests = new()
            {
                [key: "empty_object"] = "{}", [key: "null_manifest"] = "null",
                [key: "wrong_id"] = "{\"RunId\":\"other\",\"Targets\":[{\"Slug\":\"target\"}]}",
                [key: "wrong_version"] =
                    "{\"RunId\":\"wrong_version\",\"FormatVersion\":2,\"Targets\":[{\"Slug\":\"target\"}]}",
                [key: "no_targets"] = "{\"RunId\":\"no_targets\",\"Targets\":[]}"
            };
            foreach (KeyValuePair<string, string> entry in invalidManifests)
            {
                string folder = Path.Combine(path1: _root, path2: ".runs", path3: entry.Key);
                Directory.CreateDirectory(path: folder);
                File.WriteAllText(path: Path.Combine(path1: folder, path2: "manifest.json"), contents: entry.Value);
            }

            List<string> warnings = new();
            Assert.IsEmpty(collection: BenchmarkRunStore.ListIncompleteRuns(root: _root, reportIssue: warnings.Add));
            Assert.AreEqual(expected: 2 + invalidManifests.Count, actual: warnings.Count);
            StringAssert.Contains(expected: "Skipped benchmark run folder", actual: warnings[index: 0]);
        }

        [Test]
        public void BackupReportFiles_IncludesAllOverwrittenArtifactsAndExcludesOtherTargets()
        {
            const string stem = "BENCHMARK_run_model";
            string[] suffixes =
            {
                ".json", ".md", ".svg", ".tools.jsonl", "_modelcard.svg", "_modelcard.png",
                "_g6_free_build_hero.png", "_g6_free_build_vision.png", "_g6_replay.lua", "_g1_scenario.png"
            };
            foreach (string suffix in suffixes)
                File.WriteAllText(path: Path.Combine(path1: _root, path2: stem + suffix), contents: suffix);
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "INDEX.md"), contents: "index");
            File.WriteAllText(path: Path.Combine(path1: _root, path2: stem + "__other.json"), contents: "other");
            File.WriteAllText(path: Path.Combine(path1: _root, path2: stem + "__other_g6.png"),
                contents: "other image");
            File.WriteAllText(path: Path.Combine(path1: _root, path2: stem + ".json.bak-old"), contents: "old backup");
            IReadOnlyList<string> backups =
                BenchmarkRunStore.BackupReportFiles(root: _root, stem: stem, stamp: "stamp");
            Assert.AreEqual(expected: suffixes.Length + 1, actual: backups.Count);
            foreach (string suffix in suffixes)
                Assert.AreEqual(expected: suffix,
                    actual: File.ReadAllText(path: Path.Combine(path1: _root, path2: stem + suffix + ".bak-stamp")));
            Assert.IsFalse(
                condition: File.Exists(path: Path.Combine(path1: _root, path2: stem + "__other.json.bak-stamp")));
            Assert.IsFalse(
                condition: File.Exists(path: Path.Combine(path1: _root, path2: stem + ".json.bak-old.bak-stamp")));
        }

        [Test]
        public void LegacySegment_UsesMeasuredTimeAndPreservesExistingSegments()
        {
            BenchmarkTargetState state = new() { LegacyWallSeconds = 120 };
            state.Results.Add(item: new ScenarioResult { LatencyMs = 34000 });
            state.SeedLegacySegment();
            Assert.AreEqual(expected: 120, actual: state.Segments[index: 0].WallSeconds);
            state.SeedLegacySegment();
            Assert.AreEqual(expected: 1, actual: state.Segments.Count);
            state.Segments.Clear();
            state.LegacyWallSeconds = 0;
            state.SeedLegacySegment();
            Assert.AreEqual(expected: 34, actual: state.Segments[index: 0].WallSeconds);
        }

        [Test]
        public void LegacyTargetValidation_IgnoresUnselectedConfigurationAndRefusesSelectedMismatch()
        {
            BenchmarkTarget unselected = new(model: "other", baseUrl: "http://localhost/v1?key=secret",
                apiKey: "literal", label: "other", reasoningEffort: "high",
                extraBodyJson: "{\"refresh_token\":\"sensitive\"}", temperature: 1);
            BenchmarkStoredTarget deferred = BenchmarkStoredTarget.Deferred(target: unselected, slug: "other");
            Assert.IsTrue(condition: deferred.ConfigurationDeferred);
            StringAssert.DoesNotContain(expected: "secret", actual: deferred.BaseUrl);
            Assert.IsEmpty(aString: deferred.ExtraBodyJson);
            BenchmarkRunMetadata metadata = new() { ModelId = "other", ReasoningEffort = "low", Streaming = true };
            deferred.ValidateLegacyMetadata(metadata: metadata, selected: false, streaming: false, nativeTools: false);
            Assert.Throws<InvalidOperationException>(() =>
                deferred.ValidateLegacyMetadata(metadata: metadata, selected: true, streaming: false,
                    nativeTools: false));
        }

        [TestCase(arg1: "other", arg2: "suite", arg3: "model")]
        [TestCase(arg1: "run", arg2: "other", arg3: "model")]
        [TestCase(arg1: "run", arg2: "suite", arg3: "other")]
        public void CheckpointIdentity_RefusesStateFromAnotherRunSuiteOrTarget(string run, string suite, string model)
        {
            BenchmarkTargetState state = new()
            {
                Metadata = new BenchmarkRunMetadata { RunId = "run", SuiteVersion = "suite", ModelId = "model" }
            };
            state.ValidateIdentity(runId: "run", suiteVersion: "suite", modelId: "model");
            Assert.Throws<InvalidOperationException>(() =>
                state.ValidateIdentity(runId: run, suiteVersion: suite, modelId: model));
        }

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiRunStore_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _root);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(path: _root, recursive: true);
        }

        [Test]
        public void RoundTrip_PreservesScoresMetricsTraceReplayAndScreenshot()
        {
            BenchmarkRunStore store = new(resultsRoot: _root, runId: "20261015_224850");
            BenchmarkTargetState state = new();
            ScenarioResult result = Result(scenario: Plan()[index: 1]);
            result.Score = new GoalScore(checkpointScore: 98, penalties: 2, hardCap: 95, judgeScore: 94,
                judgeWeight: 0.25, mergedBase: 97, correctnessBonus: 3, tokenBonus: 2, timeBonus: 1, efficiencyBonus: 3,
                bonus: 6, @base: 95, total: 101,
                classification: BenchmarkClassification.Pass);
            result.Attribution = FailureAttribution.Model;
            result.Failure = "Measured deadline";
            result.TimedOut = true;
            result.SceneScreenshotPng = new byte[] { 137, 80, 78, 71, 1, 2, 3 };
            result.ToolTraceJsonl = "{\"tool\":\"spawn\",\"arguments\":{\"name\":\"castle\"}}\n";
            result.LuaReplayScript = "return workspace.Castle\n";
            result.SessionTranscript = "prompt\nanswer";
            result.CastlePrefabPath = "Assets/Benchmark/model/castle.prefab";
            result.Checkpoints = new[]
            {
                new BenchmarkCheckpoint(id: "cp", description: "Gate", weight: 3, passed: true, mandatory: true,
                    detail: "detail", dimension: BenchmarkDimension.Reasoning)
            };
            result.Penalties = new[] { new BenchmarkPenalty(reason: "Extra call", points: 2) };
            state.Results.Add(item: result);
            state.Metadata.ModelId = "model";
            state.Segments.Add(
                item: new BenchmarkRunSegment { StartedUtc = "2026-10-15T22:48:50Z", WallSeconds = 12.5 });
            store.Save(slug: "model", state: state);

            BenchmarkTargetState loaded = store.Load(slug: "model");
            Assert.AreEqual(expected: JsonConvert.SerializeObject(value: state),
                actual: JsonConvert.SerializeObject(value: loaded));
            Assert.AreEqual(expected: 95, actual: loaded.Results[index: 0].Score.Base);
            CollectionAssert.AreEqual(expected: result.SceneScreenshotPng,
                actual: loaded.Results[index: 0].SceneScreenshotPng);
            Assert.AreEqual(expected: BenchmarkDimension.Reasoning,
                actual: loaded.Results[index: 0].Checkpoints[index: 0].Dimension);
        }

        [Test]
        public void AtomicWrite_TornTemporaryFileAndFailedReplacementPreserveCheckpoint()
        {
            BenchmarkRunStore store = new(resultsRoot: _root, runId: "run");
            BenchmarkTargetState state = new();
            state.Results.Add(item: Result(scenario: Plan()[index: 0]));
            store.Save(slug: "target", state: state);
            string path = Path.Combine(path1: store.DirectoryPath, path2: "target.state.json");
            string original = File.ReadAllText(path: path);
            File.WriteAllText(path: path + ".tmp-interrupted", contents: "{\"Results\":[");
            Assert.AreEqual(expected: state.Results[index: 0].ScenarioId,
                actual: store.Load(slug: "target").Results[index: 0].ScenarioId);

            Assert.Throws<ArgumentNullException>(() => BenchmarkRunStore.AtomicWrite(path: path, content: null));
            Assert.AreEqual(expected: original, actual: File.ReadAllText(path: path));
            CollectionAssert.AreEqual(expected: new[] { path + ".tmp-interrupted" },
                actual: Directory.GetFiles(path: store.DirectoryPath, searchPattern: "*.tmp-*"));

            state.Results.Add(item: Result(scenario: Plan()[index: 1]));
            store.Save(slug: "target", state: state);
            Assert.AreEqual(expected: 2, actual: store.Load(slug: "target").Results.Count);
        }

        [TestCase(arg: "env:")]
        [TestCase(arg: "env: ")]
        public void Manifest_RoundTripStoresReferencesWithoutLiteralOrResolvedSecrets(string prefix)
        {
            const string variable = "COREAI_CHECKPOINT_SECRET_TEST";
            string previous = Environment.GetEnvironmentVariable(variable: variable);
            try
            {
                Environment.SetEnvironmentVariable(variable: variable, value: "resolved-sensitive-value");
                BenchmarkRunManifest manifest = Manifest(runId: "run");
                manifest.Targets.Add(item: BenchmarkStoredTarget.From(target: new BenchmarkTarget(model: "referenced",
                    baseUrl: "http://localhost/v1",
                    apiKey: prefix + variable, label: "referenced"), slug: "referenced"));
                manifest.Targets.Add(item: BenchmarkStoredTarget.From(target: new BenchmarkTarget(model: "literal",
                    baseUrl: "http://localhost/v1",
                    apiKey: "literal-sensitive-value", label: "literal"), slug: "literal"));
                BenchmarkRunStore store = new(resultsRoot: _root, runId: "run");
                store.SaveManifest(manifest: manifest);
                string json = File.ReadAllText(path: Path.Combine(path1: store.DirectoryPath, path2: "manifest.json"));
                StringAssert.Contains(expected: prefix + variable, actual: json);
                StringAssert.DoesNotContain(expected: "resolved-sensitive-value", actual: json);
                StringAssert.DoesNotContain(expected: "literal-sensitive-value", actual: json);
                BenchmarkRunManifest loaded = store.LoadManifest();
                loaded.Validate(suiteVersion: "suite-v1", plan: Plan());
                Assert.AreEqual(expected: "resolved-sensitive-value",
                    actual: loaded.Targets[index: 1].Resolve().ResolveApiKey());
                Assert.Throws<InvalidOperationException>(() => loaded.Targets[index: 2].Resolve());
                Assert.AreEqual(expected: "replacement-secret", actual: loaded.Targets[index: 2].Resolve(
                    supplied: new BenchmarkTarget(model: "literal",
                        baseUrl: "http://localhost/v1", apiKey: "replacement-secret",
                        label: "literal")).ResolveApiKey());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable: variable, value: previous);
            }
        }

        [TestCase(arg1: "on", arg2: "1")]
        [TestCase(arg1: " true ", arg2: "1")]
        [TestCase(arg1: "enabled", arg2: "1")]
        [TestCase(arg1: "no", arg2: "0")]
        [TestCase(arg1: " FALSE ", arg2: "0")]
        [TestCase(arg1: "disabled", arg2: "0")]
        public void Manifest_ProviderFlagAliasesMatchResolvedSavedValues(string original, string saved)
        {
            Assert.IsTrue(condition: BenchmarkRunManifest.OptionMatches(key: "COREAI_TEST_STREAMING", current: original,
                saved: saved));
            Assert.IsTrue(condition: BenchmarkRunManifest.OptionMatches(key: "COREAI_TEST_NATIVE_TOOLS",
                current: original, saved: saved));
            Assert.IsFalse(condition: BenchmarkRunManifest.OptionMatches(key: "COREAI_TEST_STREAMING",
                current: original,
                saved: saved == "1" ? "0" : "1"));
        }

        [TestCase(arg: "{\"api_key\":\"secret\"}")]
        [TestCase(arg: "{\"nested\":{\"authorization\":\"secret\"}}")]
        [TestCase(arg: "{\"access-token\":\"secret\"}")]
        [TestCase(arg: "{\"refresh_token\":\"secret\"}")]
        [TestCase(arg: "{\"bearer_token\":\"secret\"}")]
        [TestCase(arg: "{\"id_token\":\"secret\"}")]
        [TestCase(arg: "{\"client_secret\":\"secret\"}")]
        [TestCase(arg: "{\"password\":\"secret\"}")]
        [TestCase(arg: "{\"nested\":{\"AUTH_TOKEN\":\"secret\"}}")]
        [TestCase(arg: "{\"nested\":{\"api_token\":\"secret\"}}")]
        [TestCase(arg: "{\"session_token\":\"secret\"}")]
        [TestCase(arg: "{\"private_key\":\"secret\"}")]
        [TestCase(arg: "{\"Credentials\":{\"user\":\"secret\"}}")]
        [TestCase(arg: "{\"cookie\":\"secret\"}")]
        [TestCase(arg: "{\"headers\":{\"X-Custom\":\"bEaReR sensitive\"}}")]
        [TestCase(arg: "{\"headers\":{\"X-Custom\":[\"Basic sensitive\"]}}")]
        [TestCase(arg: "{\"nested\":{\"Authorization\":\"sensitive\"}}")]
        public void Manifest_RejectsSecretsInProviderBody(string body)
        {
            Assert.Throws<ArgumentException>(() => BenchmarkStoredTarget.From(
                target: new BenchmarkTarget(model: "model", baseUrl: "http://localhost/v1", apiKey: "", label: "target",
                    reasoningEffort: "", extraBodyJson: body), slug: "target"));
        }

        [TestCase(arg: "http://user:password@localhost/v1")]
        [TestCase(arg: "http://localhost/v1?api_key=secret")]
        public void Manifest_RejectsCredentialsInEndpoint(string endpoint)
        {
            Assert.Throws<ArgumentException>(() => BenchmarkStoredTarget.From(
                target: new BenchmarkTarget(model: "model", baseUrl: endpoint, apiKey: "", label: "target"),
                slug: "target"));
        }

        [Test]
        public void Compatibility_RejectsChangedSuiteScenarioGroupTierOrRepetition()
        {
            BenchmarkRunManifest manifest = Manifest(runId: "run");
            Assert.Throws<InvalidOperationException>(() => manifest.Validate(suiteVersion: "suite-v2", plan: Plan()));
            foreach (Action<BenchmarkPlannedScenario> mutate in new Action<BenchmarkPlannedScenario>[]
                     {
                         scenario => scenario.Id = "different", scenario => scenario.Group = "G8",
                         scenario => scenario.Extreme = true, scenario => scenario.Repetition = 7
                     })
            {
                List<BenchmarkPlannedScenario> changed = Plan();
                mutate(obj: changed[index: 0]);
                Assert.Throws<InvalidOperationException>(() =>
                    manifest.Validate(suiteVersion: "suite-v1", plan: changed));
            }
        }

        [Test]
        public void Compatibility_RejectsEveryChangedTargetInput()
        {
            BenchmarkStoredTarget original = Manifest(runId: "run").Targets[index: 0];
            foreach (Action<BenchmarkStoredTarget> mutate in new Action<BenchmarkStoredTarget>[]
                     {
                         target => target.Slug = "other", target => target.Model = "other",
                         target => target.BaseUrl = "http://other/v1",
                         target => target.Label = "other", target => target.ReasoningEffort = "high",
                         target => target.Temperature = 0.5f,
                         target => target.ExtraBodyJson = "{\"seed\":2}", target => target.KeyReference = "env:OTHER",
                         target => target.RequiresExternalKey = true
                     })
            {
                BenchmarkStoredTarget changed =
                    JsonConvert.DeserializeObject<BenchmarkStoredTarget>(
                        value: JsonConvert.SerializeObject(value: original));
                mutate(obj: changed);
                Assert.Throws<InvalidOperationException>(() => original.Validate(other: changed));
            }
        }

        [TestCase(arg: 0)]
        [TestCase(arg: 1)]
        [TestCase(arg: 3)]
        [TestCase(arg: 5)]
        public void InterruptedRunner_ResumeMatchesUninterruptedResultsAndBothTierScores(int finished)
        {
            List<BenchmarkPlannedScenario> plan = Plan();
            BenchmarkTargetState uninterrupted = new();
            ExecutePending(state: uninterrupted, plan: plan, maximum: int.MaxValue, save: null);
            BenchmarkRunStore store = new(resultsRoot: _root, runId: "run");
            BenchmarkTargetState interrupted = new();
            store.Save(slug: "target", state: interrupted);
            ExecutePending(state: interrupted, plan: plan, maximum: finished,
                state => store.Save(slug: "target", state: state));
            BenchmarkTargetState resumed = store.Load(slug: "target");
            int executed = ExecutePending(state: resumed, plan: plan, maximum: int.MaxValue,
                state => store.Save(slug: "target", state: state));

            Assert.AreEqual(expected: plan.Count - finished, actual: executed);
            Assert.AreEqual(expected: JsonConvert.SerializeObject(value: uninterrupted.Results),
                actual: JsonConvert.SerializeObject(value: resumed.Results));
            Assert.AreEqual(expected: uninterrupted.ToReport().SuiteBaseScore,
                actual: resumed.ToReport().SuiteBaseScore);
            Assert.AreEqual(expected: uninterrupted.ToReport().RegularBaseScore,
                actual: resumed.ToReport().RegularBaseScore);
            Assert.AreEqual(expected: uninterrupted.ToReport().ExtremeBaseScore,
                actual: resumed.ToReport().ExtremeBaseScore);
            CollectionAssert.AreEqual(expected: plan.Select(s => s.Id + "/" + s.Repetition),
                actual: resumed.Results.Select(s => s.ScenarioId + "/" + s.Repetition));
        }

        [Test]
        public void Resume_ReexecutesEnvironmentAndInFlightScenariosOnly()
        {
            List<BenchmarkPlannedScenario> plan = Plan();
            BenchmarkTargetState state = new();
            ExecutePending(state: state, plan: plan, maximum: 2, save: null);
            state.Results[index: 1].Attribution = FailureAttribution.Environment;
            state.Results[index: 1].Failure = "Provider unavailable";
            BenchmarkRunStore store = new(resultsRoot: _root, runId: "run");
            store.Save(slug: "target", state: state);
            ScenarioResult computedButNotSaved = Result(scenario: plan[index: 2]);
            Assert.IsNotNull(anObject: computedButNotSaved);
            BenchmarkTargetState resumed = store.Load(slug: "target");
            Assert.IsTrue(condition: resumed.IsFinalized(id: plan[index: 0].Id, repetition: plan[index: 0].Repetition));
            Assert.IsFalse(condition: resumed.IsFinalized(id: plan[index: 1].Id,
                repetition: plan[index: 1].Repetition));
            Assert.IsFalse(condition: resumed.IsFinalized(id: plan[index: 2].Id,
                repetition: plan[index: 2].Repetition));
            Assert.AreEqual(expected: plan.Count - 1,
                actual: ExecutePending(state: resumed, plan: plan, maximum: int.MaxValue, save: null));
            Assert.IsTrue(condition: resumed.Results.All(r => r.Attribution != FailureAttribution.Environment));
            Assert.AreEqual(expected: plan.Count, actual: resumed.Results.Count);
        }

        [Test]
        public void LegacyReport_RepairsEnvironmentPreservingAllOtherResultJson()
        {
            List<BenchmarkPlannedScenario> plan = Plan();
            BenchmarkTargetState original = new();
            ExecutePending(state: original, plan: plan, maximum: plan.Count - 1, save: null);
            original.Results[index: 1].Attribution = FailureAttribution.Environment;
            original.Results[index: 1].Failure = "Provider unavailable";
            original.Results[index: 0].SessionTranscript = "Saved transcript";
            JObject fixture =
                BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: original.ToReport()));
            ((JObject)fixture[propertyName: "results"][key: 0])[propertyName: "futureDiagnostic"] =
                new JObject { [propertyName: "unknown"] = "must survive" };
            BenchmarkTargetState imported =
                BenchmarkRunStore.ImportReport(json: fixture.ToString(formatting: Formatting.None));
            string[] unchanged = imported.Results.Where(r => r.Attribution != FailureAttribution.Environment)
                .Select(r => r.ImportedJson).ToArray();
            Assert.AreEqual(expected: 2,
                actual: ExecutePending(state: imported, plan: plan, maximum: int.MaxValue, save: null));
            string json = BenchmarkReportFormatter.ToJson(report: imported.ToReport());
            foreach (string row in unchanged) StringAssert.Contains(expected: row, actual: json);
            ScenarioResult kept = imported.Results[index: 0];
            Assert.AreEqual(expected: original.Results[index: 0].PromptTokens, actual: kept.PromptTokens);
            Assert.AreEqual(expected: original.Results[index: 0].CompletionTokens, actual: kept.CompletionTokens);
            Assert.AreEqual(expected: original.Results[index: 0].LatencyMs, actual: kept.LatencyMs);
            Assert.AreEqual(expected: original.Results[index: 0].Score.Base, actual: kept.Score.Base);
            Assert.AreEqual(expected: original.Results[index: 0].Checkpoints[index: 0].Dimension,
                actual: kept.Checkpoints[index: 0].Dimension);
            Assert.AreEqual(expected: plan.Count, actual: imported.Results.Count);
            Assert.IsEmpty(aString: imported.Results[index: 1].ImportedJson);
        }

        [Test]
        public void IncompleteRuns_NewestFirstSkipsCompletedAndIgnoresUninitializedFolder()
        {
            foreach (string id in new[] { "20261015_224850", "20261016_104850", "20261016_114850" })
            {
                BenchmarkRunStore store = new(resultsRoot: _root, runId: id);
                store.SaveManifest(manifest: Manifest(runId: id));
                if (id == "20261016_114850")
                    store.Save(slug: "target", state: new BenchmarkTargetState { ReportsWritten = true });
            }

            Directory.CreateDirectory(path: Path.Combine(path1: _root, path2: ".runs", path3: "20261016_124850"));
            CollectionAssert.AreEqual(expected: new[] { "20261016_104850", "20261015_224850" },
                actual: BenchmarkRunStore.ListIncompleteRuns(root: _root));
        }

        [Test]
        public void Segments_ReportRetainsResumeCountAndWallTime()
        {
            BenchmarkTargetState state = new();
            state.Segments.Add(item: new BenchmarkRunSegment { WallSeconds = 12.5, Finished = false });
            state.Segments.Add(item: new BenchmarkRunSegment { WallSeconds = 7.5, Finished = true });
            BenchmarkReport report = state.ToReport();
            Assert.IsTrue(condition: report.Metadata.Resumed);
            Assert.AreEqual(expected: 2, actual: report.Metadata.Segments.Count);
            Assert.AreEqual(expected: 20, actual: report.Metadata.TotalWallSeconds);
        }

        private static int ExecutePending(BenchmarkTargetState state, IReadOnlyList<BenchmarkPlannedScenario> plan,
            int maximum, Action<BenchmarkTargetState> save)
        {
            int executed = 0;
            foreach (BenchmarkPlannedScenario scenario in plan)
            {
                if (executed == maximum) break;
                if (state.IsFinalized(id: scenario.Id, repetition: scenario.Repetition)) continue;
                state.Merge(result: Result(scenario: scenario), plan: plan);
                save?.Invoke(obj: state);
                executed++;
            }

            return executed;
        }

        private static List<BenchmarkPlannedScenario> Plan()
        {
            List<BenchmarkPlannedScenario> plan = new();
            for (int repetition = 1; repetition <= 2; repetition++)
            {
                plan.Add(item: new BenchmarkPlannedScenario { Id = "regular", Group = "G1", Repetition = repetition });
                plan.Add(item: new BenchmarkPlannedScenario
                    { Id = "extreme", Group = "G1", Repetition = repetition, Extreme = true });
                plan.Add(item: new BenchmarkPlannedScenario { Id = "visual", Group = "G6", Repetition = repetition });
            }

            return plan;
        }

        private static ScenarioResult Result(BenchmarkPlannedScenario scenario)
        {
            double score = scenario.Extreme ? 60 + scenario.Repetition : 90 + scenario.Repetition;
            return new ScenarioResult
            {
                ScenarioId = scenario.Id, ScenarioName = scenario.Id + " name", Group = scenario.Group,
                Repetition = scenario.Repetition, Extreme = scenario.Extreme, ModelId = "model",
                Score = new GoalScore(checkpointScore: score, penalties: 0, hardCap: null, judgeScore: double.NaN,
                    judgeWeight: 0, mergedBase: score, correctnessBonus: 0, tokenBonus: 0, timeBonus: 0,
                    efficiencyBonus: 0, bonus: 0, @base: score, total: score,
                    classification: scenario.Extreme ? BenchmarkClassification.Partial : BenchmarkClassification.Pass),
                Turns = 2, ToolCalls = 3, FailedToolCalls = 1, InvalidCommands = 1,
                PromptTokens = 123, CompletionTokens = 456, ProviderPromptTokens = 125, ProviderCompletionTokens = 458,
                TokensFromProvider = true, LatencyMs = 1250, GenerationMs = 1000, CostUsd = 0.012, CostKnown = true,
                WhatItChecks = "Saved grading evidence", Checkpoints = new[]
                {
                    new BenchmarkCheckpoint(id: "gate", description: "Saved checkpoint", weight: 2, passed: true,
                        mandatory: false, detail: "detail",
                        dimension: BenchmarkDimension.Reasoning)
                }
            };
        }

        private static BenchmarkRunManifest Manifest(string runId)
        {
            return new BenchmarkRunManifest
            {
                RunId = runId, SuiteVersion = "suite-v1", StartedUtc = "2026-10-15T22:48:50Z",
                Groups = "G1,G6", Repetitions = 2, VisionMode = "off", Scenarios = Plan(),
                Targets = new List<BenchmarkStoredTarget>
                {
                    BenchmarkStoredTarget.From(
                        target: new BenchmarkTarget(model: "model", baseUrl: "http://localhost/v1", apiKey: "",
                            label: "target", reasoningEffort: "", extraBodyJson: "{\"seed\":1}"), slug: "target")
                }
            };
        }
    }
}
