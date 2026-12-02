using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreAI.Benchmarking;
using NUnit.Framework;
using UnityEditor;
using TargetRow = CoreAI.Tests.EditMode.GameCreationBenchmarkLauncher.BenchmarkTargetRow;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers the multi-target benchmark surface outside Play Mode: target list parsing (every accepted form and
    /// the rejected ones), the multi-run <see cref="BenchmarkProgress"/>, and the launcher's target, CLI and
    /// artifact helpers.
    /// </summary>
    public sealed class BenchmarkTargetsEditModeTests
    {
        private static readonly string[] LauncherEnvVars =
        {
            GameCreationBenchmarkLauncher.EnvModel, GameCreationBenchmarkLauncher.EnvBaseUrl,
            GameCreationBenchmarkLauncher.EnvApiKey, GameCreationBenchmarkLauncher.EnvStreaming,
            GameCreationBenchmarkLauncher.EnvNativeTools, GameCreationBenchmarkLauncher.EnvGroups,
            GameCreationBenchmarkLauncher.EnvRepetitions, GameCreationBenchmarkLauncher.EnvRetries,
            GameCreationBenchmarkLauncher.EnvTimeout, GameCreationBenchmarkLauncher.EnvTargets,
            GameCreationBenchmarkLauncher.EnvParallel, GameCreationBenchmarkLauncher.EnvReasoningEffort,
            GameCreationBenchmarkLauncher.EnvResume, GameCreationBenchmarkLauncher.EnvOnlyTargets
        };

        private readonly Dictionary<string, string> _savedEnv = new();
        private string _tempDir;
        private string _savedTargetsPref;
        private bool _hadTargetsPref;

        [Test]
        public void WindowResume_CompletedDeferredTargetNeedsNoOriginalConfiguration()
        {
            string model = "deferred-" + Guid.NewGuid().ToString(format: "N");
            BenchmarkStoredTarget deferred = BenchmarkStoredTarget.Deferred(
                target: new BenchmarkTarget(model: model, baseUrl: "http://localhost:8899/v1", apiKey: "",
                    label: "deferred"), slug: "deferred");
            BenchmarkRunStore store = new(resultsRoot: _tempDir, runId: "deferred_test");
            store.SaveManifest(manifest: new BenchmarkRunManifest
            {
                RunId = "deferred_test", Targets = new List<BenchmarkStoredTarget>
                {
                    deferred,
                    BenchmarkStoredTarget.From(
                        target: new BenchmarkTarget(model: "pending", baseUrl: "http://localhost:8898/v1", apiKey: "",
                            label: "pending"), slug: "pending")
                }
            });
            store.Save(slug: "deferred", state: new BenchmarkTargetState
            {
                ReportsWritten = true,
                Metadata = new BenchmarkRunMetadata { RunId = "deferred_test", ModelId = "deferred" }
            });
            File.WriteAllText(path: Path.Combine(path1: _tempDir, path2: "deferred.json"), contents: "{}");
            File.Delete(path: store.CompletionPath(slug: "deferred"));
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets, value: null);
            try
            {
                GameCreationBenchmarkLauncher.PrepareResumeEnvironment(root: _tempDir, runId: "deferred_test");
                Assert.AreEqual(expected: 2,
                    actual: BenchmarkTargetList
                        .Parse(spec: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher
                            .EnvTargets)).Count);
            }
            finally
            {
                GameCreationBenchmarkLauncher.RestoreResumeEnvironment();
            }

            File.Delete(path: Path.Combine(path1: _tempDir, path2: "deferred.json"));
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                GameCreationBenchmarkLauncher.PrepareResumeEnvironment(root: _tempDir, runId: "deferred_test"));
            StringAssert.Contains(expected: "original legacy target configuration", actual: error.Message);
        }

        [Test]
        public void WindowResume_ReplacesStaleTargetsAndRestoresAllProcessOverrides()
        {
            BenchmarkRunStore store = new(resultsRoot: _tempDir, runId: "resume_test");
            store.SaveManifest(manifest: new BenchmarkRunManifest
            {
                RunId = "resume_test",
                Options = new Dictionary<string, string>
                {
                    [key: GameCreationBenchmarkLauncher.EnvGroups] = "G1",
                    [key: GameCreationBenchmarkLauncher.EnvStreaming] = "1",
                    [key: GameCreationBenchmarkLauncher.EnvRetries] = "1"
                },
                Targets = new List<BenchmarkStoredTarget>
                {
                    BenchmarkStoredTarget.From(
                        target: new BenchmarkTarget(model: "original-model", baseUrl: "http://localhost:8899/v1",
                            apiKey: "", label: "original"), slug: "original")
                }
            });
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets,
                value: "stale|other-model|http://localhost:8898/v1");
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvGroups, value: "G8");
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvRetries, value: "9");
            const string addedOption = "COREAI_BENCHMARK_WINDOW_RESUME_TEST";
            string previousAddedOption = Environment.GetEnvironmentVariable(variable: addedOption);
            try
            {
                GameCreationBenchmarkLauncher.PrepareResumeEnvironment(root: _tempDir, runId: "resume_test");
                Assert.AreEqual(expected: "original-model",
                    actual: BenchmarkTargetList.Parse(
                        spec: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets))[
                        index: 0].Model);
                Assert.AreEqual(expected: "G1",
                    actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvGroups));
                Assert.AreEqual(expected: "9",
                    actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvRetries));
                Environment.SetEnvironmentVariable(variable: addedOption, value: "created while running");
                GameCreationBenchmarkLauncher.HandleResumePlayModeState(state: PlayModeStateChange.EnteredPlayMode);
                Assert.AreEqual(expected: "G1",
                    actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvGroups));
                GameCreationBenchmarkLauncher.HandleResumePlayModeState(state: PlayModeStateChange.EnteredEditMode);
                StringAssert.Contains(expected: "stale",
                    actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets));
                Assert.AreEqual(expected: "G8",
                    actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvGroups));
                Assert.AreEqual(expected: previousAddedOption,
                    actual: Environment.GetEnvironmentVariable(variable: addedOption));
            }
            finally
            {
                GameCreationBenchmarkLauncher.RestoreResumeEnvironment();
                Environment.SetEnvironmentVariable(variable: addedOption, value: previousAddedOption);
            }
        }

        [Test]
        public void WindowResume_MissingLiteralKeyExplainsRecoveryAndRestoresEnvironment()
        {
            string model = "missing-secret-" + Guid.NewGuid().ToString(format: "N");
            BenchmarkRunStore store = new(resultsRoot: _tempDir, runId: "literal_test");
            store.SaveManifest(manifest: new BenchmarkRunManifest
            {
                RunId = "literal_test",
                Targets = new List<BenchmarkStoredTarget>
                {
                    BenchmarkStoredTarget.From(
                        target: new BenchmarkTarget(model: model, baseUrl: "http://localhost:8899/v1", apiKey: "secret",
                            label: "target"), slug: "target")
                }
            });
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets,
                value: "stale|other-model|http://localhost:8898/v1");
            string previousResume =
                Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume);
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                GameCreationBenchmarkLauncher.PrepareResumeEnvironment(root: _tempDir, runId: "literal_test"));
            StringAssert.Contains(expected: "literal API key", actual: error.Message);
            StringAssert.Contains(expected: "targets file", actual: error.Message);
            Assert.AreEqual(expected: previousResume,
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume));
            StringAssert.Contains(expected: "stale",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets));
        }

        [Test]
        public void WindowResume_EmptySessionRowDoesNotShadowAvailableOriginalLiteralKey()
        {
            string model = "available-secret-" + Guid.NewGuid().ToString(format: "N");
            BenchmarkTarget original = new(model: model, baseUrl: "http://localhost:8899/v1", apiKey: "available-key",
                label: "target");
            BenchmarkRunStore store = new(resultsRoot: _tempDir, runId: "available_test");
            store.SaveManifest(manifest: new BenchmarkRunManifest
            {
                RunId = "available_test",
                Targets = new List<BenchmarkStoredTarget>
                    { BenchmarkStoredTarget.From(target: original, slug: "target") }
            });
            string previousRows =
                SessionState.GetString(key: GameCreationBenchmarkLauncher.SessionTargetsKey, defaultValue: "");
            try
            {
                GameCreationBenchmarkLauncher.SaveSessionTargetRows(rows: new[]
                {
                    new TargetRow { model = model, baseUrl = original.BaseUrl, label = original.Label, apiKey = "" }
                });
                Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets,
                    value: BenchmarkTargetList.ToJson(targets: new[] { original }, includeLiteralKeys: true));
                GameCreationBenchmarkLauncher.PrepareResumeEnvironment(root: _tempDir, runId: "available_test");
                BenchmarkTarget resumed =
                    BenchmarkTargetList.Parse(
                        spec: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets))[
                        index: 0];
                Assert.AreEqual(expected: "available-key", actual: resumed.ResolveApiKey());
            }
            finally
            {
                GameCreationBenchmarkLauncher.RestoreResumeEnvironment();
                SessionState.SetString(key: GameCreationBenchmarkLauncher.SessionTargetsKey, value: previousRows);
            }
        }

        [SetUp]
        public void SetUp()
        {
            foreach (string name in LauncherEnvVars)
                _savedEnv[key: name] = Environment.GetEnvironmentVariable(variable: name);

            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvReasoningEffort, value: null);
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume, value: null);
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvOnlyTargets, value: null);

            _hadTargetsPref = EditorPrefs.HasKey(key: GameCreationBenchmarkLauncher.PrefTargets);
            _savedTargetsPref = EditorPrefs.GetString(key: GameCreationBenchmarkLauncher.PrefTargets, defaultValue: "");
            _tempDir = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiBenchmarkTargets_" + Path.GetRandomFileName());
            Directory.CreateDirectory(path: _tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (KeyValuePair<string, string> saved in _savedEnv)
                Environment.SetEnvironmentVariable(variable: saved.Key, value: saved.Value);

            if (_hadTargetsPref)
                EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefTargets, value: _savedTargetsPref);
            else
                EditorPrefs.DeleteKey(key: GameCreationBenchmarkLauncher.PrefTargets);

            BenchmarkProgress.EndSession();
            if (Directory.Exists(path: _tempDir)) Directory.Delete(path: _tempDir, recursive: true);
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        [TestCase(arg: "# only a comment\n\n;")]
        public void Parse_EmptySpec_MeansTheSingleModelRun(string spec)
        {
            Assert.IsTrue(
                condition: BenchmarkTargetList.TryParse(spec: spec, targets: out List<BenchmarkTarget> targets,
                    error: out string error),
                message: error);
            Assert.AreEqual(expected: 0, actual: targets.Count);
        }

        [Test]
        public void Parse_Compact_LocatesFieldsAroundTheUrl()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "qwen3.5-4b|http://127.0.0.1:8831/v1/ ; " +
                      "sonnet|claude-sonnet-5|http://127.0.0.1:8832/v1|sk-test-1\n" +
                      "# a bridge that is down today\n" +
                      "glm-5.2|https://api.example.com/v1|env:GLM_KEY\n" +
                      "q8 | local-model | http://127.0.0.1:8833/v1");

            Assert.AreEqual(expected: 4, actual: targets.Count);
            AssertTarget(target: targets[index: 0], label: "", model: "qwen3.5-4b", baseUrl: "http://127.0.0.1:8831/v1",
                key: "");
            AssertTarget(target: targets[index: 1], label: "sonnet", model: "claude-sonnet-5",
                baseUrl: "http://127.0.0.1:8832/v1", key: "sk-test-1");
            AssertTarget(target: targets[index: 2], label: "", model: "glm-5.2", baseUrl: "https://api.example.com/v1",
                key: "env:GLM_KEY");
            AssertTarget(target: targets[index: 3], label: "q8", model: "local-model",
                baseUrl: "http://127.0.0.1:8833/v1", key: "");
            Assert.AreEqual(expected: "qwen3.5-4b", actual: targets[index: 0].DisplayName);
            Assert.AreEqual(expected: "sonnet", actual: targets[index: 1].DisplayName);
            Assert.IsTrue(condition: targets[index: 2].HasKeyReference);
        }

        [Test]
        public void Parse_Json_AcceptsAliasesEscapesAndDisabledEntries()
        {
            const string json = "[" +
                                "{\"Label\":\"a\\u0042\",\"model\":\"m1\",\"baseUrl\":\"http://h:1/v1\",\"apiKey\":\"k\\\"1\"}," +
                                "{\"model_id\":\"m2\",\"base_url\":\"http://h:2/v1\",\"key\":null}," +
                                "{\"model\":\"m3\",\"url\":\"http://h:3/v1\",\"enabled\":false}," +
                                "{\"name\":\"n4\",\"modelId\":\"m4\",\"endpoint\":\"https://h4/v1/\"}" +
                                "]";

            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(spec: json);

            Assert.AreEqual(expected: 3, actual: targets.Count, message: "The disabled entry is skipped.");
            AssertTarget(target: targets[index: 0], label: "aB", model: "m1", baseUrl: "http://h:1/v1", key: "k\"1");
            AssertTarget(target: targets[index: 1], label: "", model: "m2", baseUrl: "http://h:2/v1", key: "");
            AssertTarget(target: targets[index: 2], label: "n4", model: "m4", baseUrl: "https://h4/v1", key: "");
        }

        [Test]
        public void Parse_FileReference_ReadsEitherForm()
        {
            string path = Path.Combine(path1: _tempDir, path2: "targets.txt");
            File.WriteAllText(path: path, contents: "m1|http://127.0.0.1:8831/v1\nm2|http://127.0.0.1:8832/v1\n");

            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(spec: "@" + path);

            CollectionAssert.AreEqual(expected: new[] { "m1", "m2" }, actual: targets.Select(t => t.Model).ToArray());
        }

        [TestCase(arg1: "model-only", arg2: "no http(s) base URL")]
        [TestCase(arg1: "m|http://a/v1|http://b/v1", arg2: "more than one base URL")]
        [TestCase(arg1: "http://a/v1|m", arg2: "label|model|baseUrl|apiKey")]
        [TestCase(arg1: "a|b|c|http://a/v1", arg2: "label|model|baseUrl|apiKey")]
        [TestCase(arg1: "m|http://a/v1|key|high|extra", arg2: "label|model|baseUrl|apiKey|effort")]
        [TestCase(arg1: "m|http://a/v1|key|extreme", arg2: "reasoning effort 'extreme' must be one of")]
        [TestCase(arg1: "m|http://a/v1|high", arg2: "is ambiguous")]
        [TestCase(arg1: "[{\"model\":\"m\",\"baseUrl\":\"http://a/v1\",\"reasoningEffort\":\"max\"}]",
            arg2: "reasoning effort 'max' must be one of")]
        [TestCase(arg1: "[{\"model\":\"m\",\"baseUrl\":\"http://a/v1\",\"effort\":3}]", arg2: "must be a string")]
        [TestCase(arg1: "[{\"model\":\"m\",\"baseUrl\":\"http://a/v1\",\"extraBody\":[1]}]",
            arg2: "must be a JSON object")]
        [TestCase(arg1: "[{\"model\":\"m\",\"baseUrl\":\"http://a/v1\",\"extraBody\":\"top_k=20\"}]",
            arg2: "must be a JSON object")]
        [TestCase(arg1: "m|ftp://a/v1", arg2: "no http(s) base URL")]
        [TestCase(arg1: "[{\"model\":\"m\"}]", arg2: "needs an absolute http(s) base URL")]
        [TestCase(arg1: "[{\"baseUrl\":\"http://a/v1\"}]", arg2: "has no model id")]
        [TestCase(arg1: "[{\"model\":\"m\",\"baseUrl\":\"http://a/v1\",\"unknown\":1}]", arg2: "unknown property")]
        [TestCase(arg1: "[{\"model\":5,\"baseUrl\":\"http://a/v1\"}]", arg2: "must be a string")]
        [TestCase(arg1: "[{\"model\":\"m\",\"baseUrl\":\"http://a/v1\"", arg2: "malformed JSON")]
        [TestCase(arg1: "[\"m|http://a/v1\"]", arg2: "is not a JSON object")]
        [TestCase(arg1: "[{\"model\":\"m\",\"model\":\"n\",\"baseUrl\":\"http://a/v1\"}]", arg2: "duplicate property")]
        [TestCase(arg1: "@Z:\\does\\not\\exist\\targets.json", arg2: "cannot read the target file")]
        public void Parse_BadInput_FailsWithAReason(string spec, string expected)
        {
            Assert.IsFalse(condition: BenchmarkTargetList.TryParse(spec: spec,
                targets: out List<BenchmarkTarget> targets, error: out string error));
            Assert.AreEqual(expected: 0, actual: targets.Count);
            StringAssert.Contains(expected: expected, actual: error);
            Assert.Throws<FormatException>(() => BenchmarkTargetList.Parse(spec: spec));
        }

        [Test]
        public void Parse_ErrorNeverEchoesTheApiKey()
        {
            Assert.IsFalse(condition: BenchmarkTargetList.TryParse(spec: "m|http://a/v1|sk-very-secret|high|extra",
                targets: out _,
                error: out string error));
            StringAssert.DoesNotContain(expected: "sk-very-secret", actual: error);
        }

        [Test]
        public void Parse_DuplicateDisplayNames_GetNumberedLabels()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "m|http://127.0.0.1:8831/v1;m|http://127.0.0.1:8832/v1;M|http://127.0.0.1:8833/v1;" +
                      "fast|x|http://127.0.0.1:8834/v1;fast|y|http://127.0.0.1:8835/v1");

            CollectionAssert.AreEqual(expected: new[] { "m", "m#2", "M#3", "fast", "fast#2" },
                actual: targets.Select(t => t.DisplayName).ToArray());
            Assert.AreEqual(expected: "m", actual: targets[index: 1].Model,
                message: "Disambiguation never changes the requested model.");
        }

        [Test]
        public void ToJson_RoundTripsAndKeepsLiteralKeysOnlyWhenAsked()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "lab \"q\"|m1|http://127.0.0.1:8831/v1|sk-literal;m2|http://127.0.0.1:8832/v1|env:KEY_VAR");

            List<BenchmarkTarget> withKeys =
                BenchmarkTargetList.Parse(spec: BenchmarkTargetList.ToJson(targets: targets, includeLiteralKeys: true));
            AssertTarget(target: withKeys[index: 0], label: "lab \"q\"", model: "m1",
                baseUrl: "http://127.0.0.1:8831/v1", key: "sk-literal");
            AssertTarget(target: withKeys[index: 1], label: "", model: "m2", baseUrl: "http://127.0.0.1:8832/v1",
                key: "env:KEY_VAR");

            string safe = BenchmarkTargetList.ToJson(targets: targets, includeLiteralKeys: false);
            StringAssert.DoesNotContain(expected: "sk-literal", actual: safe);
            StringAssert.Contains(expected: "env:KEY_VAR", actual: safe);
        }

        [TestCase(arg1: null, arg2: 9, arg3: 9)]
        [TestCase(arg1: "", arg2: 9, arg3: 9)]
        [TestCase(arg1: "0", arg2: 9, arg3: 9)]
        [TestCase(arg1: "3", arg2: 9, arg3: 3)]
        [TestCase(arg1: "12", arg2: 9, arg3: 9)]
        [TestCase(arg1: "-2", arg2: 9, arg3: 9)]
        [TestCase(arg1: "lots", arg2: 9, arg3: 9)]
        [TestCase(arg1: "4", arg2: 0, arg3: 0)]
        public void ResolveParallelism_ClampsToTheTargetCount(string raw, int targets, int expected)
        {
            Assert.AreEqual(expected: expected,
                actual: BenchmarkTargetList.ResolveParallelism(raw: raw, targetCount: targets));
        }

        [Test]
        public void ResolveApiKey_ReadsAnEnvReferenceAndKeepsALiteral()
        {
            string variable = "COREAI_TEST_TARGET_KEY_" + Guid.NewGuid().ToString(format: "N");
            try
            {
                Environment.SetEnvironmentVariable(variable: variable, value: "from-env");
                Assert.AreEqual(expected: "from-env",
                    actual: new BenchmarkTarget(model: "m", baseUrl: "http://a/v1", apiKey: "env:" + variable)
                        .ResolveApiKey());
                Assert.AreEqual(expected: "literal",
                    actual: new BenchmarkTarget(model: "m", baseUrl: "http://a/v1", apiKey: "literal").ResolveApiKey());
                Assert.AreEqual(expected: "",
                    actual: new BenchmarkTarget(model: "m", baseUrl: "http://a/v1", apiKey: "env:UNSET_" + variable)
                        .ResolveApiKey());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable: variable, value: null);
            }
        }

        [Test]
        public void Progress_SingleRunShortcut_ReadsAsBefore()
        {
            BenchmarkProgress.Begin(total: 3, modelId: "qwen");
            BenchmarkProgress.StartScenario(label: "G2 · Flat damage", timeoutSeconds: 120f);

            Assert.IsTrue(condition: BenchmarkProgress.IsRunning);
            Assert.AreEqual(expected: "qwen", actual: BenchmarkProgress.ModelId);
            Assert.AreEqual(expected: "G2 · Flat damage", actual: BenchmarkProgress.CurrentLabel);
            Assert.AreEqual(expected: 3, actual: BenchmarkProgress.Total);
            Assert.IsTrue(condition: BenchmarkProgress.HasScenarioClock);

            BenchmarkProgress.CompleteScenario(left: "✅ Flat damage — 100", right: "●○○○○ 2/10");
            Assert.AreEqual(expected: 1, actual: BenchmarkProgress.Completed);
            Assert.AreEqual(expected: "✅ Flat damage — 100", actual: BenchmarkProgress.RecentLines()[index: 0].Left,
                message: "A single run's lines carry no target prefix.");

            BenchmarkProgress.RequestStop();
            Assert.IsTrue(condition: BenchmarkProgress.StopRequested);
            BenchmarkProgress.End();
            Assert.IsFalse(condition: BenchmarkProgress.IsRunning);
            Assert.AreEqual(expected: "", actual: BenchmarkProgress.CurrentLabel);

            BenchmarkProgress.Begin(total: 1, modelId: "next");
            Assert.IsFalse(condition: BenchmarkProgress.StopRequested,
                message: "A new run starts without the previous stop.");
        }

        [Test]
        public void Progress_SeveralRuns_AggregateAndStopIndependently()
        {
            BenchmarkProgress.BeginSession();
            BenchmarkRunProgress alpha = BenchmarkProgress.BeginRun(displayName: "alpha", total: 4, prefixLines: true);
            BenchmarkRunProgress beta = BenchmarkProgress.BeginRun(displayName: "beta", total: 6, prefixLines: true);
            alpha.StartScenario(label: "G1 · Spawn", timeoutSeconds: 100f);
            beta.StartScenario(label: "G6 · Free build", timeoutSeconds: 570f);
            alpha.CompleteScenario(left: "✅ Spawn — 100");
            beta.CompleteScenario(left: "❌ Castle — 12");
            beta.CompleteScenario(left: "✅ Win — 95");

            Assert.AreEqual(expected: 10, actual: BenchmarkProgress.Total);
            Assert.AreEqual(expected: 3, actual: BenchmarkProgress.Completed);
            Assert.AreEqual(expected: "2 targets", actual: BenchmarkProgress.ModelId);
            Assert.IsFalse(condition: BenchmarkProgress.HasScenarioClock,
                message: "No single scenario clock with several runs.");
            CollectionAssert.AreEqual(
                expected: new[] { "alpha · ✅ Spawn — 100", "beta · ❌ Castle — 12", "beta · ✅ Win — 95" },
                actual: BenchmarkProgress.RecentLines().Select(l => l.Left).ToArray());

            IReadOnlyList<BenchmarkRunSnapshot> runs = BenchmarkProgress.Runs();
            Assert.AreEqual(expected: 2, actual: runs.Count);
            Assert.AreEqual(expected: "alpha", actual: runs[index: 0].DisplayName);
            Assert.AreEqual(expected: 1, actual: runs[index: 0].Completed);
            Assert.AreEqual(expected: "G6 · Free build", actual: runs[index: 1].CurrentLabel);
            Assert.IsTrue(condition: runs[index: 1].HasScenarioClock);
            Assert.AreEqual(expected: 2f / 6f, actual: runs[index: 1].Fraction, delta: 1e-5);

            Assert.IsTrue(condition: BenchmarkProgress.RequestStop(displayName: "alpha"));
            Assert.IsTrue(condition: alpha.StopRequested);
            Assert.IsFalse(condition: beta.StopRequested, message: "Stopping one target leaves the others running.");
            Assert.IsFalse(condition: BenchmarkProgress.RequestStop(displayName: "missing"));

            alpha.End();
            Assert.AreEqual(expected: "1 of 2 targets running", actual: BenchmarkProgress.CurrentLabel);
            Assert.IsTrue(condition: BenchmarkProgress.IsRunning);
            Assert.IsFalse(condition: BenchmarkProgress.RequestStop(displayName: "alpha"),
                message: "A finished run cannot be stopped.");

            BenchmarkProgress.RequestStop();
            Assert.IsTrue(condition: beta.StopRequested, message: "The session stop reaches every run.");
            BenchmarkProgress.EndSession();
            Assert.IsFalse(condition: BenchmarkProgress.IsRunning);
            Assert.IsFalse(condition: BenchmarkProgress.Runs()[index: 1].IsActive);
        }

        [Test]
        public void TryBuildTargetSpec_SkipsDisabledRowsAndReportsBadOnes()
        {
            List<TargetRow> rows = new()
            {
                new TargetRow { model = "m1", baseUrl = "http://127.0.0.1:8831/v1", apiKey = "sk-live" },
                new TargetRow { enabled = false, model = "", baseUrl = "" },
                new TargetRow { model = "m2", baseUrl = "http://127.0.0.1:8832/v1", label = "two" }
            };

            Assert.IsTrue(
                condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: rows, spec: out string spec,
                    error: out string error),
                message: error);
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(spec: spec);
            Assert.AreEqual(expected: 2, actual: targets.Count);
            Assert.AreEqual(expected: "sk-live", actual: targets[index: 0].ApiKey,
                message: "The launched spec carries this session's key.");
            Assert.AreEqual(expected: "two", actual: targets[index: 1].DisplayName);

            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: new List<TargetRow>(),
                spec: out spec, error: out _));
            Assert.IsNull(anObject: spec, message: "No rows means the single-model run.");

            rows.Add(item: new TargetRow { model = "m3", baseUrl = "localhost:8833" });
            Assert.IsFalse(
                condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: rows, spec: out _, error: out error));
            StringAssert.Contains(expected: "row 4", actual: error);
        }

        [Test]
        public void SaveTargetRows_NeverStoresALiteralKey()
        {
            GameCreationBenchmarkLauncher.SaveTargetRows(rows: new[]
            {
                new TargetRow { model = "m1", baseUrl = "http://a/v1", apiKey = "sk-live-secret" },
                new TargetRow { model = "m2", baseUrl = "http://b/v1", apiKey = "env:PROVIDER_KEY", enabled = false }
            });

            StringAssert.DoesNotContain(expected: "sk-live-secret",
                actual: EditorPrefs.GetString(key: GameCreationBenchmarkLauncher.PrefTargets, defaultValue: ""));
            List<TargetRow> loaded = GameCreationBenchmarkLauncher.LoadSavedTargetRows();
            Assert.AreEqual(expected: 2, actual: loaded.Count);
            Assert.AreEqual(expected: "", actual: loaded[index: 0].apiKey);
            Assert.AreEqual(expected: "env:PROVIDER_KEY", actual: loaded[index: 1].apiKey);
            Assert.IsFalse(condition: loaded[index: 1].enabled);
        }

        [Test]
        public void CliArguments_SetTargetsAndParallel()
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets, value: null);
            string[] args =
            {
                "Unity.exe", "-batchmode", GameCreationBenchmarkLauncher.ArgTargets,
                "a|m1|http://127.0.0.1:8831/v1;m2|http://127.0.0.1:8832/v1",
                GameCreationBenchmarkLauncher.ArgParallel, "2", GameCreationBenchmarkLauncher.ArgGroups, "G1,G6"
            };

            Assert.IsTrue(
                condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: args, error: out string error),
                message: error);
            Assert.AreEqual(expected: 2, actual: BenchmarkTargetList.Parse(
                spec: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets)).Count);
            Assert.AreEqual(expected: "2",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvParallel));
            Assert.AreEqual(expected: "G1,G6",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvGroups));
        }

        [Test]
        public void CliArguments_KeepAnEnvTargetListAndRejectBadInput()
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets,
                value: "m|http://127.0.0.1:8831/v1");
            Assert.IsTrue(
                condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[] { "Unity.exe" },
                    error: out string error),
                message: error);
            Assert.AreEqual(expected: "m|http://127.0.0.1:8831/v1",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets),
                message: "An absent argument leaves the env var alone.");

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(
                args: new[] { "Unity.exe", GameCreationBenchmarkLauncher.ArgTargets, "no-url-here" },
                error: out error));
            StringAssert.Contains(expected: "no http(s) base URL", actual: error);

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(
                args: new[] { "Unity.exe", GameCreationBenchmarkLauncher.ArgParallel, "many" }, error: out error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.ArgParallel, actual: error);
        }

        [Test]
        public void ConfigureTargets_ClearsAStaleListForASingleModelRun()
        {
            GameCreationBenchmarkLauncher.ConfigureTargets(targetSpec: "m|http://127.0.0.1:8831/v1", parallel: 3);
            Assert.AreEqual(expected: "3",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvParallel));

            GameCreationBenchmarkLauncher.ConfigureTargets(targetSpec: null, parallel: 3);
            Assert.IsNull(
                anObject: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets));
            Assert.IsNull(
                anObject: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvParallel));
        }

        [TestCase(arg: "20261015_224850")]
        [TestCase(arg: "latest")]
        [TestCase(arg: "LATEST")]
        public void CliArguments_ResumeAndTargetFilterOverrideEnvironment(string runId)
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets, value: null);
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume,
                value: "previous_run");
            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[]
            {
                "Unity.exe", GameCreationBenchmarkLauncher.ArgResume, runId,
                GameCreationBenchmarkLauncher.ArgOnlyTargets, " affected, second "
            }, error: out string error), message: error);

            Assert.AreEqual(
                expected: string.Equals(a: runId, b: "latest", comparisonType: StringComparison.OrdinalIgnoreCase)
                    ? "latest"
                    : runId,
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume));
            Assert.AreEqual(expected: "affected,second",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvOnlyTargets));
        }

        [Test]
        public void CliArguments_AbsentOverridesPreserveResumeShapingAndConnectionEnvironment()
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets, value: null);
            Dictionary<string, string> expected = new()
            {
                [key: GameCreationBenchmarkLauncher.EnvResume] = "latest",
                [key: GameCreationBenchmarkLauncher.EnvOnlyTargets] = "affected",
                [key: GameCreationBenchmarkLauncher.EnvModel] = "model-from-env",
                [key: GameCreationBenchmarkLauncher.EnvBaseUrl] = "http://localhost:8831/v1",
                [key: GameCreationBenchmarkLauncher.EnvApiKey] = "session-secret",
                [key: GameCreationBenchmarkLauncher.EnvStreaming] = "1",
                [key: GameCreationBenchmarkLauncher.EnvNativeTools] = "0",
                [key: GameCreationBenchmarkLauncher.EnvGroups] = "G2,G6",
                [key: GameCreationBenchmarkLauncher.EnvRepetitions] = "3",
                [key: GameCreationBenchmarkLauncher.EnvRetries] = "2",
                [key: GameCreationBenchmarkLauncher.EnvTimeout] = "480"
            };
            foreach (KeyValuePair<string, string> pair in expected)
                Environment.SetEnvironmentVariable(variable: pair.Key, value: pair.Value);

            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[] { "Unity.exe" },
                error: out string error), message: error);
            foreach (KeyValuePair<string, string> pair in expected)
                Assert.AreEqual(expected: pair.Value, actual: Environment.GetEnvironmentVariable(variable: pair.Key),
                    message: pair.Key);
        }

        [TestCase(arg: "../outside")]
        [TestCase(arg: "folder/run")]
        [TestCase(arg: "")]
        public void CliArguments_RejectInvalidResumeWithoutChangingEnvironment(string runId)
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume,
                value: "previous_run");
            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[]
            {
                "Unity.exe", GameCreationBenchmarkLauncher.ArgResume, runId,
                GameCreationBenchmarkLauncher.ArgModel, "replacement"
            }, error: out string error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.ArgResume, actual: error);
            Assert.AreEqual(expected: "previous_run",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume));
        }

        [Test]
        public void CliArguments_RejectInvalidResumeEnvironment()
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume, value: "../outside");
            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[] { "Unity.exe" },
                error: out string error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.EnvResume, actual: error);
        }

        [Test]
        public void CliArguments_RejectMissingResumeValueBeforeAnotherFlag()
        {
            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[]
            {
                "Unity.exe", GameCreationBenchmarkLauncher.ArgResume,
                GameCreationBenchmarkLauncher.ArgOnlyTargets, "affected"
            }, error: out string error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.ArgResume, actual: error);
        }

        [TestCase(arg: "a,,b")]
        [TestCase(arg: " ")]
        public void CliArguments_RejectEmptyTargetFilterLabels(string labels)
        {
            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[]
            {
                "Unity.exe", GameCreationBenchmarkLauncher.ArgResume, "latest",
                GameCreationBenchmarkLauncher.ArgOnlyTargets, labels
            }, error: out string error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.ArgOnlyTargets, actual: error);
        }

        [Test]
        public void ConfigureResume_FreshRunClearsResumeAndTargetFilter()
        {
            GameCreationBenchmarkLauncher.ConfigureResume(runId: "latest", onlyTargetsCsv: "affected");
            GameCreationBenchmarkLauncher.ConfigureResume(runId: null);
            Assert.IsNull(
                anObject: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvResume));
            Assert.IsNull(
                anObject: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvOnlyTargets));
        }

        [Test]
        public void RunCompanionFiles_SeparatesTargetsThatShareARunId()
        {
            const string plain = "BENCHMARK_20261015_101500_qwen";
            const string labelled = plain + "__q8";
            foreach (string name in new[]
                     {
                         plain + ".json", plain + ".md", plain + ".tools.jsonl", plain + "_modelcard.png",
                         plain + "_g6_free_build_hero.png", labelled + ".json", labelled + ".md",
                         labelled + "_modelcard.png", labelled + "_g6_free_build_hero.png"
                     })
                File.WriteAllText(path: Path.Combine(path1: _tempDir, path2: name), contents: "x");

            List<string> files = GameCreationBenchmarkLauncher.RunCompanionFiles(dir: _tempDir, stem: plain)
                .Select(selector: Path.GetFileName).OrderBy(n => n, comparer: StringComparer.Ordinal).ToList();
            CollectionAssert.AreEqual(expected: new[]
            {
                plain + ".json", plain + ".md", plain + ".tools.jsonl", plain + "_g6_free_build_hero.png",
                plain + "_modelcard.png"
            }, actual: files);

            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.DeleteRun(
                entry: new GameCreationBenchmarkLauncher.RunEntry
                {
                    JsonPath = Path.Combine(path1: _tempDir, path2: plain + ".json"),
                    MdPath = Path.Combine(path1: _tempDir, path2: plain + ".md")
                }));
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: _tempDir, path2: labelled + ".json")));
            Assert.IsTrue(
                condition: File.Exists(path: Path.Combine(path1: _tempDir,
                    path2: labelled + "_g6_free_build_hero.png")),
                message: "Deleting one target's run must keep its sibling's images.");
        }

        [Test]
        public void LauncherWatchdog_StaysAboveTheSixHourBackstop()
        {
            Assert.Greater(arg1: GameCreationBenchmarkLauncher.TimeoutSeconds, arg2: 6 * 3600d);
        }

        [TestCase(arg1: null, arg2: true, arg3: "")]
        [TestCase(arg1: "", arg2: true, arg3: "")]
        [TestCase(arg1: " HIGH ", arg2: true, arg3: "high")]
        [TestCase(arg1: "none", arg2: true, arg3: "none")]
        [TestCase(arg1: "xhigh", arg2: true, arg3: "xhigh")]
        [TestCase(arg1: "max", arg2: false, arg3: "")]
        [TestCase(arg1: "hi", arg2: false, arg3: "")]
        public void TryNormalizeReasoningEffort_AcceptsOnlyTheKnownLevels(string raw, bool valid, string expected)
        {
            Assert.AreEqual(expected: valid,
                actual: BenchmarkTargetList.TryNormalizeReasoningEffort(raw: raw, effort: out string effort));
            Assert.AreEqual(expected: expected, actual: effort);
        }

        [Test]
        public void Parse_Json_ReadsEffortAndExtraBodyPerTarget()
        {
            const string json = "[" +
                                "{\"model\":\"m1\",\"baseUrl\":\"http://h:1/v1\",\"reasoningEffort\":\"HIGH\"," +
                                "\"extraBody\":{\"top_k\":20,\"provider\":{\"order\":[\"x\"]}}}," +
                                "{\"model\":\"m2\",\"baseUrl\":\"http://h:2/v1\",\"effort\":\"low\"," +
                                "\"extra_body\":\"{\\\"min_p\\\":0.1}\"}," +
                                "{\"model\":\"m3\",\"baseUrl\":\"http://h:3/v1\",\"reasoning_effort\":\"\",\"extraBody\":null}" +
                                "]";

            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(spec: json);

            Assert.AreEqual(expected: "high", actual: targets[index: 0].ReasoningEffort);
            Assert.AreEqual(expected: "{\"top_k\":20,\"provider\":{\"order\":[\"x\"]}}",
                actual: targets[index: 0].ExtraBodyJson);
            Assert.AreEqual(expected: "low", actual: targets[index: 1].ReasoningEffort);
            Assert.AreEqual(expected: "{\"min_p\":0.1}", actual: targets[index: 1].ExtraBodyJson,
                message: "A string holding an object is accepted.");
            Assert.AreEqual(expected: "", actual: targets[index: 2].ReasoningEffort);
            Assert.AreEqual(expected: "", actual: targets[index: 2].ExtraBodyJson);
            Assert.AreEqual(expected: "medium",
                actual: targets[index: 2].EffectiveReasoningEffort(defaultEffort: "Medium"),
                message: "The suite default fills in.");
            Assert.AreEqual(expected: "high", actual: targets[index: 0].EffectiveReasoningEffort(defaultEffort: "low"),
                message: "A target's own effort wins.");
        }

        [Test]
        public void Parse_Compact_FifthFieldIsTheEffort()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "lab|m1|http://127.0.0.1:8831/v1|sk-1|XHIGH;m2|http://127.0.0.1:8832/v1||medium;" +
                      "m3|http://127.0.0.1:8833/v1|sk-3");

            AssertTarget(target: targets[index: 0], label: "lab", model: "m1", baseUrl: "http://127.0.0.1:8831/v1",
                key: "sk-1");
            Assert.AreEqual(expected: "xhigh", actual: targets[index: 0].ReasoningEffort);
            AssertTarget(target: targets[index: 1], label: "", model: "m2", baseUrl: "http://127.0.0.1:8832/v1",
                key: "");
            Assert.AreEqual(expected: "medium", actual: targets[index: 1].ReasoningEffort);
            Assert.AreEqual(expected: "", actual: targets[index: 2].ReasoningEffort);
            Assert.AreEqual(expected: "sk-3", actual: targets[index: 2].ApiKey);
        }

        [Test]
        public void ToJson_RoundTripsEffortAndExtraBody()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "[{\"label\":\"a\",\"model\":\"m\",\"baseUrl\":\"http://h:1/v1\",\"reasoningEffort\":\"high\"," +
                      "\"extraBody\":{\"top_k\":20}}]");

            List<BenchmarkTarget> back =
                BenchmarkTargetList.Parse(
                    spec: BenchmarkTargetList.ToJson(targets: targets, includeLiteralKeys: false));

            Assert.AreEqual(expected: "high", actual: back[index: 0].ReasoningEffort);
            Assert.AreEqual(expected: "{\"top_k\":20}", actual: back[index: 0].ExtraBodyJson);
            Assert.AreEqual(expected: "a", actual: back[index: 0].Label);
        }

        [Test]
        public void TryBuildTargetSpec_CarriesAndValidatesEffortAndExtraBody()
        {
            List<TargetRow> rows = new()
            {
                new TargetRow
                {
                    model = "m1", baseUrl = "http://127.0.0.1:8831/v1", reasoningEffort = "High",
                    extraBody = "{ \"top_k\": 20 }"
                }
            };

            Assert.IsTrue(
                condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: rows, spec: out string spec,
                    error: out string error),
                message: error);
            BenchmarkTarget target = BenchmarkTargetList.Parse(spec: spec)[index: 0];
            Assert.AreEqual(expected: "high", actual: target.ReasoningEffort);
            Assert.AreEqual(expected: "{\"top_k\":20}", actual: target.ExtraBodyJson);

            rows[index: 0].reasoningEffort = "ultra";
            Assert.IsFalse(
                condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: rows, spec: out _, error: out error));
            StringAssert.Contains(expected: "reasoning effort 'ultra'", actual: error);

            rows[index: 0].reasoningEffort = "";
            rows[index: 0].extraBody = "{\"model\":\"other\"}";
            Assert.IsFalse(
                condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: rows, spec: out _, error: out error));
            StringAssert.Contains(expected: "controlled by CoreAI", actual: error);

            rows[index: 0].extraBody = "{\"top_k\":";
            Assert.IsFalse(
                condition: GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: rows, spec: out _, error: out error));
            StringAssert.Contains(expected: "one valid JSON object", actual: error);
        }

        [Test]
        public void SaveTargetRows_KeepsEffortAndExtraBody()
        {
            GameCreationBenchmarkLauncher.SaveTargetRows(rows: new[]
            {
                new TargetRow
                {
                    model = "m1", baseUrl = "http://a/v1", reasoningEffort = "low", extraBody = "{\"top_k\":20}"
                }
            });

            TargetRow loaded = GameCreationBenchmarkLauncher.LoadSavedTargetRows()[index: 0];
            Assert.AreEqual(expected: "low", actual: loaded.reasoningEffort);
            Assert.AreEqual(expected: "{\"top_k\":20}", actual: loaded.extraBody);
        }

        [Test]
        public void CliArguments_SetAndValidateTheReasoningEffort()
        {
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvTargets, value: null);
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvReasoningEffort, value: null);
            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(
                    args: new[] { "Unity.exe", GameCreationBenchmarkLauncher.ArgReasoningEffort, "High" },
                    error: out string error),
                message: error);
            Assert.AreEqual(expected: "high",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvReasoningEffort));

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(
                args: new[] { "Unity.exe", GameCreationBenchmarkLauncher.ArgReasoningEffort, "ultra" },
                error: out error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.ArgReasoningEffort, actual: error);

            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvReasoningEffort,
                value: "turbo");
            Assert.IsFalse(
                condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[] { "Unity.exe" },
                    error: out error));
            StringAssert.Contains(expected: GameCreationBenchmarkLauncher.EnvReasoningEffort, actual: error);
            Environment.SetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvReasoningEffort, value: null);

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.TryApplyCliArguments(args: new[]
            {
                "Unity.exe", GameCreationBenchmarkLauncher.ArgTargets,
                "[{\"model\":\"m\",\"baseUrl\":\"http://127.0.0.1:8831/v1\",\"extraBody\":{\"tools\":[]}}]"
            }, error: out error));
            StringAssert.Contains(expected: "controlled by CoreAI", actual: error);
        }

        [Test]
        public void ConfigureReasoningEffort_SetsAndClears()
        {
            GameCreationBenchmarkLauncher.ConfigureReasoningEffort(effort: "xhigh");
            Assert.AreEqual(expected: "xhigh",
                actual: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher.EnvReasoningEffort));
            GameCreationBenchmarkLauncher.ConfigureReasoningEffort(effort: "");
            Assert.IsNull(
                anObject: Environment.GetEnvironmentVariable(variable: GameCreationBenchmarkLauncher
                    .EnvReasoningEffort));
        }

        [TestCase(arg1: "high", arg2: "reasoning high")]
        [TestCase(arg1: "", arg2: "reasoning provider default")]
        public void ReasoningEffort_RoundTripsThroughTheReportJsonAndMarkdown(string effort, string markdown)
        {
            BenchmarkReport report = new()
            {
                Metadata = new BenchmarkRunMetadata
                {
                    RunId = "20261015_101500", ModelId = "m", ReasoningEffort = effort, SuiteVersion = "1.16"
                }
            };
            report.Add(result: new ScenarioResult
            {
                ScenarioId = "s", ScenarioName = "S", Group = "G2", ModelId = "m",
                Score = GoalScore.Compute(checkpoints: new[]
                    { new BenchmarkCheckpoint(id: "c", description: "check", weight: 10, passed: true) })
            });

            string json = BenchmarkReportFormatter.ToJson(report: report);
            StringAssert.Contains(expected: $"\"reasoningEffort\":\"{effort}\"", actual: json);
            Assert.AreEqual(expected: effort, actual: ModelComparison.ParseSummaryJson(json: json).ReasoningEffort);
            Assert.AreEqual(expected: effort, actual: ModelSummary.From(report: report).ReasoningEffort);
            StringAssert.Contains(expected: markdown, actual: BenchmarkReportFormatter.ToMarkdown(report: report));
        }

        [TestCase(arg1: "temperature", arg2: "0", arg3: 0f)]
        [TestCase(arg1: "temperature", arg2: "0.7", arg3: 0.7f)]
        [TestCase(arg1: "temp", arg2: "2", arg3: 2f)]
        [TestCase(arg1: "TEMP", arg2: "7e-1", arg3: 0.7f)]
        public void Temperature_ParsesAndRoundTripsWithDuplicateLabels(string key, string jsonValue, float expected)
        {
            string entry = "{\"model\":\"m\",\"baseUrl\":\"http://h/v1\",\"" + key + "\":" + jsonValue + "}";
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(spec: "[" + entry + "," + entry + "]");
            List<BenchmarkTarget> back =
                BenchmarkTargetList.Parse(
                    spec: BenchmarkTargetList.ToJson(targets: targets, includeLiteralKeys: false));
            Assert.AreEqual(expected: expected, actual: back[index: 0].Temperature);
            Assert.AreEqual(expected: expected, actual: back[index: 1].Temperature,
                message: "Disambiguating labels must preserve temperature.");
            Assert.AreEqual(expected: "m#2", actual: back[index: 1].Label);
        }

        [TestCase(arg: "-0.01")]
        [TestCase(arg: "2.00000001")]
        [TestCase(arg: "\"0.7\"")]
        [TestCase(arg: "true")]
        [TestCase(arg: "{}")]
        public void Temperature_RejectsInvalidJsonValues(string value)
        {
            Assert.IsFalse(condition: BenchmarkTargetList.TryParse(
                spec: "[{\"model\":\"m\",\"baseUrl\":\"http://h/v1\",\"temperature\":" + value + "}]",
                targets: out _, error: out string error));
            StringAssert.Contains(expected: "temperature", actual: error);
        }

        [Test]
        public void Temperature_RejectsOverflowingNumber()
        {
            // WHY: Mono's number reader rejects 1e999 as malformed JSON while .NET reads it as infinity and
            // the range check rejects it; both runtimes must refuse the target, whatever the message.
            Assert.IsFalse(condition: BenchmarkTargetList.TryParse(
                spec: "[{\"model\":\"m\",\"baseUrl\":\"http://h/v1\",\"temperature\":1e999}]",
                targets: out _, error: out string error));
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: error));
        }

        [Test]
        public void Temperature_UnsetAndNullUseProviderDefaultAndCompactHasNoSixthField()
        {
            List<BenchmarkTarget> targets = BenchmarkTargetList.Parse(
                spec: "[{\"model\":\"m\",\"baseUrl\":\"http://h/v1\"}," +
                      "{\"model\":\"n\",\"baseUrl\":\"http://h/v1\",\"temperature\":null}]");
            Assert.IsNull(anObject: targets[index: 0].Temperature);
            Assert.IsNull(anObject: targets[index: 1].Temperature);
            StringAssert.DoesNotContain(expected: "temperature",
                actual: BenchmarkTargetList.ToJson(targets: targets, includeLiteralKeys: false));
            Assert.IsNull(anObject: BenchmarkTargetList.Parse(spec: "label|m|http://h/v1||high")[index: 0].Temperature);
            Assert.IsFalse(condition: BenchmarkTargetList.TryParse(spec: "label|m|http://h/v1||high|0.7",
                targets: out _, error: out _));
        }

        [TestCase(arg: -0.1f)]
        [TestCase(arg: 2.1f)]
        [TestCase(arg: float.NaN)]
        [TestCase(arg: float.PositiveInfinity)]
        public void Temperature_ConstructorRejectsInvalidValues(float temperature)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new BenchmarkTarget(model: "m", baseUrl: "http://h/v1",
                temperature: temperature));
        }

        [TestCase(arg1: "", arg2: true)]
        [TestCase(arg1: "0", arg2: true)]
        [TestCase(arg1: "0.7", arg2: true)]
        [TestCase(arg1: "2", arg2: true)]
        [TestCase(arg1: "2.1", arg2: false)]
        [TestCase(arg1: "NaN", arg2: false)]
        [TestCase(arg1: "Infinity", arg2: false)]
        [TestCase(arg1: "0,7", arg2: false)]
        public void Temperature_TargetRowsValidateAndPersist(string temperature, bool valid)
        {
            TargetRow row = new() { model = "m", baseUrl = "http://h/v1", temperature = temperature };
            Assert.AreEqual(expected: valid, actual: GameCreationBenchmarkLauncher.TryBuildTargetSpec(
                rows: new[] { row },
                spec: out string spec, error: out string error), message: error);
            GameCreationBenchmarkLauncher.SaveTargetRows(rows: new[] { row });
            Assert.AreEqual(expected: temperature,
                actual: GameCreationBenchmarkLauncher.LoadSavedTargetRows()[index: 0].temperature);
            if (valid)
            {
                Assert.IsTrue(condition: BenchmarkTargetList.TryParseTemperature(raw: temperature,
                    temperature: out float? expected));
                Assert.AreEqual(expected: expected,
                    actual: BenchmarkTargetList.Parse(spec: spec)[index: 0].Temperature);
            }
            else
            {
                StringAssert.Contains(expected: "temperature", actual: error);
            }
        }

        [TestCase(arg1: null, arg2: "null", arg3: "provider default")]
        [TestCase(arg1: 0f, arg2: "0", arg3: "0")]
        [TestCase(arg1: 0.7f, arg2: "0.7", arg3: "0.7")]
        public void Temperature_ReportAndSummaryPreserveProviderDefaultOrExplicitValue(
            float? temperature, string jsonValue, string markdownValue)
        {
            BenchmarkReport report = new() { Metadata = new BenchmarkRunMetadata { Temperature = temperature } };
            string json = BenchmarkReportFormatter.ToJson(report: report);
            StringAssert.Contains(expected: "\"temperature\":" + jsonValue, actual: json);
            StringAssert.Contains(expected: "temperature " + markdownValue,
                actual: BenchmarkReportFormatter.ToMarkdown(report: report));
            Assert.AreEqual(expected: temperature, actual: ModelSummary.From(report: report).Temperature);
            Assert.AreEqual(expected: temperature, actual: ModelComparison.ParseSummaryJson(json: json).Temperature);
            Assert.IsNull(
                anObject: ModelComparison
                    .ParseSummaryJson(json: json.Replace(oldValue: "\"temperature\":" + jsonValue + ",", newValue: ""))
                    .Temperature,
                message: "Older reports without temperature must remain readable.");
        }

        private static void AssertTarget(BenchmarkTarget target, string label, string model, string baseUrl,
            string key)
        {
            Assert.AreEqual(expected: label, actual: target.Label, message: "label");
            Assert.AreEqual(expected: model, actual: target.Model, message: "model");
            Assert.AreEqual(expected: baseUrl, actual: target.BaseUrl, message: "baseUrl");
            Assert.AreEqual(expected: key, actual: target.ApiKey, message: "apiKey");
        }
    }
}
