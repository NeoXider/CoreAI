using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreAI.Benchmarking;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;
using RunEntry = CoreAI.Tests.EditMode.GameCreationBenchmarkLauncher.RunEntry;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Convenient launchers for the live game-creation benchmark (the <c>[Explicit]</c> PlayMode suite
    /// <c>GameCreationBenchmark_Suite</c>): a <b>CoreAI/Benchmarks</b> editor menu, an interactive
    /// <see cref="GameCreationBenchmarkWindowUitk"/>, and a batchmode <see cref="RunFromCli"/> entry for the
    /// terminal / CI / multi-model matrix. All three drive the same suite via <see cref="TestRunnerApi"/>
    /// and read the same config, so results are identical regardless of how it was launched.
    /// <para>
    /// Lives in the editor-only test assembly (not the shipped package) so a hard reference to
    /// <c>UnityEditor.TestRunner</c> never reaches package consumers.
    /// </para>
    /// </summary>
    public static class GameCreationBenchmarkLauncher
    {
        public const string SuiteTestName =
            "CoreAI.Tests.PlayMode.Benchmarks.GameCreationBenchmarkPlayModeTests.GameCreationBenchmark_Suite";

        // Connection config consumed by PlayModeOpenAiTestConfig (kept in sync by name).
        public const string EnvBaseUrl = "COREAI_TEST_BASE_URL";
        public const string EnvApiKey = "COREAI_TEST_API_KEY";
        public const string EnvModel = "COREAI_TEST_MODEL";
        public const string EnvStreaming = "COREAI_TEST_STREAMING";
        public const string EnvNativeTools = "COREAI_TEST_NATIVE_TOOLS";

        // Benchmark shaping consumed by the suite.
        public const string EnvGroups = "COREAI_BENCHMARK_GROUPS";
        public const string EnvRepetitions = "COREAI_BENCHMARK_REPS";
        public const string EnvTimeout = "COREAI_BENCHMARK_TIMEOUT";
        public const string EnvRetries = "COREAI_BENCHMARK_RETRIES";
        public const string EnvSuiteBudget = "COREAI_BENCHMARK_SUITE_BUDGET";

        /// <summary>Existing run id, or <c>latest</c>, to continue from its durable state or reports.</summary>
        public const string EnvResume = "COREAI_BENCHMARK_RESUME";

        /// <summary>Comma-separated target labels to reopen during resume.</summary>
        public const string EnvOnlyTargets = "COREAI_BENCHMARK_ONLY_TARGETS";

        /// <summary>Target list of a parallel multi-model run; see <see cref="BenchmarkTargetList"/> for the formats.</summary>
        public const string EnvTargets = BenchmarkTargetList.EnvTargets;

        /// <summary>How many targets run at once; empty or 0 means all.</summary>
        public const string EnvParallel = BenchmarkTargetList.EnvParallel;

        /// <summary>Suite-wide <c>reasoning_effort</c> for the single model and for targets without their own.</summary>
        public const string EnvReasoningEffort = BenchmarkTargetList.EnvReasoningEffort;

        public const string ArgModel = "-coreAiBenchmarkModel";
        public const string ArgGroups = "-coreAiBenchmarkGroups";
        public const string ArgReps = "-coreAiBenchmarkReps";
        public const string ArgTargets = "-coreAiBenchmarkTargets";
        public const string ArgParallel = "-coreAiBenchmarkParallel";
        public const string ArgReasoningEffort = "-coreAiBenchmarkReasoningEffort";
        public const string ArgResume = "-coreAiBenchmarkResume";
        public const string ArgOnlyTargets = "-coreAiBenchmarkOnlyTargets";

        // EditorPrefs keys shared by the window and the one-click menu, so the menu reuses window settings.
        public const string PrefPrefix = "CoreAI.Benchmark.";
        public const string PrefOverride = PrefPrefix + "override";
        public const string PrefModel = PrefPrefix + "model";
        public const string PrefBaseUrl = PrefPrefix + "baseUrl";
        public const string PrefStreaming = PrefPrefix + "streaming";
        public const string PrefNativeTools = PrefPrefix + "nativeTools";
        public const string PrefG2 = PrefPrefix + "g2";
        public const string PrefG1 = PrefPrefix + "g1";
        public const string PrefG3 = PrefPrefix + "g3";
        public const string PrefG4 = PrefPrefix + "g4";
        public const string PrefG5 = PrefPrefix + "g5";
        public const string PrefG6 = PrefPrefix + "g6";
        public const string PrefG7 = PrefPrefix + "g7";
        public const string PrefG8 = PrefPrefix + "g8";
        public const string PrefReps = PrefPrefix + "reps";
        public const string PrefRetries = PrefPrefix + "retries";
        public const string PrefTimeout = PrefPrefix + "timeout";

        /// <summary>Saved target rows (JSON); literal API keys are never stored, <c>env:</c> references are.</summary>
        public const string PrefTargets = PrefPrefix + "targets";

        /// <summary>Saved parallel cap; 0 runs every target at once.</summary>
        public const string PrefParallel = PrefPrefix + "parallel";

        /// <summary>Saved suite-wide reasoning effort; empty is the provider default.</summary>
        public const string PrefReasoningEffort = PrefPrefix + "reasoningEffort";

        // Must stay ABOVE the suite's own soft budget (COREAI_BENCHMARK_SUITE_BUDGET) plus
        // report/screenshot time: this launcher-side watchdog is only a last-resort guard against a
        // hung Test Runner, and when it fires the run dies WITHOUT a report.
        // Required ordering across the whole timeout chain:
        //   soft suite budget < NUnit [Timeout] (6 h) < launcher watchdog (6 h 10 min).
        // The first inequality is enforced by the clamp in
        // GameCreationBenchmarkPlayModeTests.ResolveSuiteBudgetSeconds (budget + report margin
        // <= NUnit timeout; the rep start-gate reserves maxAttempts x timeout inside the budget, so
        // scenario work always ends by the budget itself); this constant only has to stay above
        // the NUnit [Timeout]. 1900s here killed a full Opus 4.8 cloud run mid-suite (slow ~5-7 min
        // turns are normal for large CLI-bridged models, not a hang).
        internal const double TimeoutSeconds = 22_200d;
        private static double _startedAt;
        private static TestRunnerApi _api;
        private static ICallbacks _callbacks;

        /// <summary>Latest human-readable status line, surfaced by the window.</summary>
        public static string LastStatus { get; private set; } = "Idle.";

        public static bool IsRunning { get; private set; }

        [MenuItem(itemName: "CoreAI/Benchmarks/Run Game-Creation Benchmark", priority = 100)]
        public static void RunFromMenu()
        {
            // One-click run honors the last settings chosen in the Benchmark Window (groups, reps, and
            // connection override). Set them once in the window, then this menu reuses them.
            ApplySavedConfig();
            ConfigureResume(runId: null);
            RunViaTestRunner(revealOnFinish: true, exitOnFinish: false);
        }

        /// <summary>Chooses the existing run to continue; null starts a new run.</summary>
        public static void ConfigureResume(string runId, string onlyTargetsCsv = null)
        {
            SetOrClear(key: EnvResume, value: runId);
            SetOrClear(key: EnvOnlyTargets, value: onlyTargetsCsv);
        }

        /// <summary>Continues an interrupted run using its original manifest settings.</summary>
        public static void ResumeInterruptedRun(string runId)
        {
            if (IsRunning) return;
            try
            {
                PrepareResumeEnvironment(root: ResultsRoot(), runId: runId);
                RunViaTestRunner(revealOnFinish: true, exitOnFinish: false);
            }
            catch (Exception error)
            {
                RestoreResumeEnvironment();
                LastStatus = error.Message;
                Debug.LogWarning(message: "[Benchmark] Cannot resume: " + error.Message);
            }
        }

        private const string ResumeEnvironmentSnapshotKey = PrefPrefix + "resume.environment";

        [InitializeOnLoadMethod]
        private static void RegisterResumeEnvironmentCleanup()
        {
            EditorApplication.playModeStateChanged -= HandleResumePlayModeState;
            EditorApplication.playModeStateChanged += HandleResumePlayModeState;
        }

        /// <summary>Recovers the snapshot after a Play Mode domain reload even if the old callback object was lost.</summary>
        internal static void HandleResumePlayModeState(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredEditMode) RestoreResumeEnvironment();
        }

        private static bool IsRunEnvironment(string key)
        {
            return key.StartsWith(value: "COREAI_BENCHMARK_", comparisonType: StringComparison.Ordinal) ||
                   key.StartsWith(value: "COREAI_TEST_", comparisonType: StringComparison.Ordinal);
        }

        /// <summary>Restores the editor's environment after the runner, including across Play Mode domain reloads.</summary>
        internal static void RestoreResumeEnvironment()
        {
            string saved = SessionState.GetString(key: ResumeEnvironmentSnapshotKey, defaultValue: "");
            if (saved.Length == 0) return;
            Dictionary<string, string> snapshot =
                Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(value: saved);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                if (IsRunEnvironment(key: (string)entry.Key))
                    Environment.SetEnvironmentVariable(variable: (string)entry.Key, value: null);
            foreach (KeyValuePair<string, string> entry in snapshot)
                Environment.SetEnvironmentVariable(variable: entry.Key, value: entry.Value);
            SessionState.EraseString(key: ResumeEnvironmentSnapshotKey);
        }

        /// <summary>Uses manifest configuration and existing secret sources, never a stale target specification.</summary>
        internal static void PrepareResumeEnvironment(string root, string runId)
        {
            if (SessionState.GetString(key: ResumeEnvironmentSnapshotKey, defaultValue: "").Length > 0)
                throw new InvalidOperationException(message: "A benchmark resume environment is already active.");
            Dictionary<string, string> snapshot = new(comparer: StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                if (IsRunEnvironment(key: (string)entry.Key))
                    snapshot[key: (string)entry.Key] = (string)entry.Value;
            SessionState.SetString(key: ResumeEnvironmentSnapshotKey,
                value: Newtonsoft.Json.JsonConvert.SerializeObject(value: snapshot));
            try
            {
                BenchmarkRunStore store = new(resultsRoot: root, runId: runId);
                BenchmarkRunManifest manifest = store.LoadManifest();
                List<BenchmarkTarget> secretSources = new();
                string originalSpec = Environment.GetEnvironmentVariable(variable: EnvTargets);
                if (BenchmarkTargetList.TryParse(spec: originalSpec, targets: out List<BenchmarkTarget> processTargets,
                        error: out _))
                    secretSources.AddRange(collection: processTargets);
                if (manifest.TargetsFileReference.Length > 0 &&
                    BenchmarkTargetList.TryParse(spec: manifest.TargetsFileReference,
                        targets: out List<BenchmarkTarget> fileTargets,
                        error: out _))
                    secretSources.AddRange(collection: fileTargets);
                List<BenchmarkTargetRow> sessionRows = LoadSessionTargetRows();
                if (sessionRows != null)
                    foreach (BenchmarkTargetRow row in sessionRows)
                        if (BenchmarkTargetList.TryParse(
                                spec: "[" + Newtonsoft.Json.JsonConvert.SerializeObject(value: row) + "]",
                                targets: out List<BenchmarkTarget> rows, error: out _))
                            secretSources.AddRange(collection: rows);
                List<BenchmarkTarget> resolved = new();
                foreach (BenchmarkStoredTarget target in manifest.Targets)
                {
                    List<BenchmarkTarget> matching = secretSources.Where(t =>
                        t.Model == target.Model && t.Label == target.Label &&
                        (target.ConfigurationDeferred || t.BaseUrl == target.BaseUrl)).ToList();
                    BenchmarkTarget source = matching.LastOrDefault(t => !string.IsNullOrWhiteSpace(value: t.ApiKey)) ??
                                             matching.LastOrDefault();
                    bool complete = !store.NeedsWork(manifest: manifest, target: target);
                    if (target.ConfigurationDeferred)
                    {
                        if (source == null && !complete)
                            throw new InvalidOperationException(
                                message:
                                $"Target '{target.LabelOrModel}' needs its original legacy target configuration.");
                        resolved.Add(item: source ?? new BenchmarkTarget(model: target.Model, baseUrl: target.BaseUrl,
                            apiKey: target.KeyReference,
                            label: target.Label,
                            displayName: target.DisplayName));
                        continue;
                    }

                    string key = target.KeyReference;
                    if (target.RequiresExternalKey)
                    {
                        key = source?.ApiKey ?? "";
                        if (!complete && string.IsNullOrWhiteSpace(value: key) && !target.UsesDefaultSecretSource &&
                            !manifest.UseDefaultSecretSource)
                            throw new InvalidOperationException(
                                message:
                                $"Target '{target.LabelOrModel}' needs a literal API key that is unavailable. Restore its original targets file or enter its key in the benchmark window before resuming.");
                    }

                    resolved.Add(item: new BenchmarkTarget(model: target.Model, baseUrl: target.BaseUrl, apiKey: key,
                        label: target.Label,
                        reasoningEffort: target.ReasoningEffort, extraBodyJson: target.ExtraBodyJson,
                        temperature: target.Temperature, displayName: target.DisplayName));
                }

                SetOrClear(key: EnvTargets,
                    value: BenchmarkTargetList.ToJson(targets: resolved, includeLiteralKeys: true));
                foreach (KeyValuePair<string, string> option in manifest.Options)
                    if (option.Key != EnvRetries)
                        SetOrClear(key: option.Key, value: option.Value);
                ConfigureResume(runId: runId);
            }
            catch
            {
                RestoreResumeEnvironment();
                throw;
            }
        }

        /// <summary>
        /// Applies the settings persisted by <see cref="GameCreationBenchmarkWindowUitk"/> as env vars, so a
        /// one-click run matches what the window would do. The API key is intentionally not persisted —
        /// when an override needs a key, launch from the window (or set <c>COREAI_TEST_API_KEY</c>).
        /// </summary>
        public static void ApplySavedConfig()
        {
            bool over = EditorPrefs.GetBool(key: PrefOverride, defaultValue: false);
            bool g2 = EditorPrefs.GetBool(key: PrefG2, defaultValue: true);
            bool g1 = EditorPrefs.GetBool(key: PrefG1, defaultValue: true);
            bool g3 = EditorPrefs.GetBool(key: PrefG3, defaultValue: true);
            bool g4 = EditorPrefs.GetBool(key: PrefG4, defaultValue: true);
            bool g5 = EditorPrefs.GetBool(key: PrefG5, defaultValue: true);
            bool g6 = EditorPrefs.GetBool(key: PrefG6, defaultValue: false);
            bool g7 = EditorPrefs.GetBool(key: PrefG7, defaultValue: false);
            bool g8 = LoadSavedG8Preference();
            int reps = EditorPrefs.GetInt(key: PrefReps, defaultValue: 1);
            int retries = EditorPrefs.GetInt(key: PrefRetries, defaultValue: 1);
            int timeout = EditorPrefs.GetInt(key: PrefTimeout, defaultValue: 0);
            string groups = GroupsCsv(g1: g1, g2: g2, g3: g3, g4: g4, g5: g5, g6: g6, g7: g7, g8: g8);

            // Override on: empty fields fall back to the project asset (so "model only" works). Off: pass
            // null connection so Configure clears the env vars and the asset is used.
            string model = over
                ? OrConfigured(field: EditorPrefs.GetString(key: PrefModel, defaultValue: ""),
                    configured: ConfiguredModel)
                : null;
            string baseUrl = over
                ? OrConfigured(field: EditorPrefs.GetString(key: PrefBaseUrl, defaultValue: ""),
                    configured: ConfiguredBaseUrl)
                : null;
            string apiKey = over ? OrConfigured(field: "", configured: ConfiguredApiKey) : null;

            Configure(
                model: model,
                baseUrl: baseUrl,
                apiKey: apiKey,
                streaming: over
                    ? ConnectionMode(mode: EditorPrefs.GetInt(key: PrefStreaming, defaultValue: 0))
                    : (bool?)null,
                nativeTools: over
                    ? ConnectionMode(mode: EditorPrefs.GetInt(key: PrefNativeTools, defaultValue: 0))
                    : (bool?)null,
                groupsCsv: groups,
                repetitions: reps,
                retries: retries,
                timeoutSeconds: timeout > 0 ? timeout : (int?)null);

            // WHY: this editor session's rows still hold the keys typed in the window; after a restart only the
            // saved rows remain, which carry env: references but no literal keys. An invalid list is not applied.
            List<BenchmarkTargetRow> rows = LoadSessionTargetRows() ?? LoadSavedTargetRows();
            if (TryBuildTargetSpec(rows: rows, spec: out string spec, error: out string error))
            {
                ConfigureTargets(targetSpec: spec, parallel: EditorPrefs.GetInt(key: PrefParallel, defaultValue: 0));
            }
            else
            {
                Debug.LogWarning(message: $"[Benchmark] Saved target list ignored: {error}");
                ConfigureTargets(targetSpec: null, parallel: null);
            }

            string savedEffort = EditorPrefs.GetString(key: PrefReasoningEffort, defaultValue: "");
            if (BenchmarkTargetList.TryNormalizeReasoningEffort(raw: savedEffort, effort: out string effort))
            {
                ConfigureReasoningEffort(effort: effort);
            }
            else
            {
                Debug.LogWarning(
                    message: $"[Benchmark] Saved {BenchmarkTargetList.ReasoningEffortError(raw: savedEffort)}; " +
                             "using the provider default.");
                ConfigureReasoningEffort(effort: null);
            }
        }

        /// <summary>
        /// Sets the suite-wide reasoning effort for the next launch, or clears it (provider default) so a value
        /// from an earlier run never leaks into the next one.
        /// </summary>
        public static void ConfigureReasoningEffort(string effort)
        {
            SetOrClear(key: EnvReasoningEffort, value: effort);
        }

        /// <summary>One editable row of the window's target list.</summary>
        [Serializable]
        public sealed class BenchmarkTargetRow
        {
            public bool enabled = true;
            public string label = "";

            /// <summary>Optional name reports show (e.g. the provider's model name); empty uses the label, else the model id.</summary>
            public string displayName = "";

            public string model = "";
            public string baseUrl = "";

            /// <summary>Literal key (kept for the editor session only) or an <c>env:VAR</c> reference.</summary>
            public string apiKey = "";

            /// <summary>This target's reasoning effort; empty uses the suite default.</summary>
            public string reasoningEffort = "";

            /// <summary>Optional temperature from 0 to 2; empty uses the provider/model default.</summary>
            public string temperature = "";

            /// <summary>Provider body fields for this target: one JSON object, or empty.</summary>
            public string extraBody = "";
        }

        [Serializable]
        private sealed class SavedTargetRows
        {
            public List<BenchmarkTargetRow> rows = new();
        }

        /// <summary>The window's saved target rows; a literal API key is never part of them.</summary>
        public static List<BenchmarkTargetRow> LoadSavedTargetRows()
        {
            string json = EditorPrefs.GetString(key: PrefTargets, defaultValue: "");
            if (string.IsNullOrWhiteSpace(value: json)) return new List<BenchmarkTargetRow>();

            try
            {
                return JsonUtility.FromJson<SavedTargetRows>(json: json)?.rows ?? new List<BenchmarkTargetRow>();
            }
            catch (Exception ex)
            {
                Debug.LogWarning(message: $"[Benchmark] Saved target rows are unreadable: {ex.Message}");
                return new List<BenchmarkTargetRow>();
            }
        }

        /// <summary>SessionState key of the rows including literal keys: kept across domain reloads, never written to disk.</summary>
        public const string SessionTargetsKey = PrefPrefix + "targets.session";

        /// <summary>This editor session's rows (literal keys included), or null when the window stored none.</summary>
        public static List<BenchmarkTargetRow> LoadSessionTargetRows()
        {
            string json = SessionState.GetString(key: SessionTargetsKey, defaultValue: "");
            if (string.IsNullOrWhiteSpace(value: json)) return null;

            try
            {
                return JsonUtility.FromJson<SavedTargetRows>(json: json)?.rows;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Stores <paramref name="rows"/> with their keys for this editor session only.</summary>
        public static void SaveSessionTargetRows(IEnumerable<BenchmarkTargetRow> rows)
        {
            SavedTargetRows session = new();
            session.rows.AddRange(collection: rows ?? Enumerable.Empty<BenchmarkTargetRow>());
            SessionState.SetString(key: SessionTargetsKey, value: JsonUtility.ToJson(obj: session));
        }

        /// <summary>Saves <paramref name="rows"/>, dropping literal API keys (env: references are kept).</summary>
        public static void SaveTargetRows(IEnumerable<BenchmarkTargetRow> rows)
        {
            SavedTargetRows saved = new();
            foreach (BenchmarkTargetRow row in rows ?? Enumerable.Empty<BenchmarkTargetRow>())
            {
                string key = (row.apiKey ?? "").Trim();
                saved.rows.Add(item: new BenchmarkTargetRow
                {
                    enabled = row.enabled,
                    label = row.label ?? "",
                    displayName = row.displayName ?? "",
                    model = row.model ?? "",
                    baseUrl = row.baseUrl ?? "",
                    apiKey = key.StartsWith(value: BenchmarkTarget.ApiKeyEnvPrefix,
                        comparisonType: StringComparison.OrdinalIgnoreCase)
                        ? key
                        : "",
                    reasoningEffort = row.reasoningEffort ?? "",
                    temperature = row.temperature ?? "",
                    extraBody = row.extraBody ?? ""
                });
            }

            EditorPrefs.SetString(key: PrefTargets, value: JsonUtility.ToJson(obj: saved));
        }

        /// <summary>
        /// Builds the <see cref="EnvTargets"/> value for the enabled rows (literal keys included, for this process
        /// only). An empty spec means a single-model run. Fails with every row problem when a row is invalid.
        /// </summary>
        public static bool TryBuildTargetSpec(IEnumerable<BenchmarkTargetRow> rows, out string spec,
            out string error)
        {
            spec = null;
            List<BenchmarkTarget> targets = new();
            List<string> problems = new();
            int number = 0;
            foreach (BenchmarkTargetRow row in rows ?? Enumerable.Empty<BenchmarkTargetRow>())
            {
                number++;
                if (!row.enabled) continue;

                if (string.IsNullOrWhiteSpace(value: row.model))
                {
                    problems.Add(item: $"row {number} has no model id");
                    continue;
                }

                if (!BenchmarkTargetList.IsHttpUrl(value: row.baseUrl))
                {
                    problems.Add(item: $"row {number} ({row.model.Trim()}) needs an absolute http(s) base URL");
                    continue;
                }

                if (!BenchmarkTargetList.TryNormalizeReasoningEffort(raw: row.reasoningEffort,
                        effort: out string effort))
                {
                    problems.Add(item: $"row {number} ({row.model.Trim()}): " +
                                       BenchmarkTargetList.ReasoningEffortError(raw: row.reasoningEffort));
                    continue;
                }

                if (!TryValidateExtraBody(json: row.extraBody, normalized: out string body,
                        error: out string bodyError))
                {
                    problems.Add(item: $"row {number} ({row.model.Trim()}): {bodyError}");
                    continue;
                }

                if (!BenchmarkTargetList.TryParseTemperature(raw: row.temperature, temperature: out float? temperature))
                {
                    problems.Add(item: $"row {number} ({row.model.Trim()}): temperature must be a number from 0 to 2");
                    continue;
                }

                targets.Add(item: new BenchmarkTarget(model: row.model, baseUrl: row.baseUrl, apiKey: row.apiKey,
                    label: row.label, reasoningEffort: effort, extraBodyJson: body,
                    temperature: temperature,
                    displayName: row.displayName));
            }

            if (problems.Count > 0)
            {
                error = string.Join(separator: "; ", values: problems);
                return false;
            }

            if (targets.Count > 0)
                // WHY: round-trips through the parser so duplicate names get the same #n labels the suite uses.
                spec = BenchmarkTargetList.ToJson(
                    targets: BenchmarkTargetList.Parse(
                        spec: BenchmarkTargetList.ToJson(targets: targets, includeLiteralKeys: true)),
                    includeLiteralKeys: true);

            error = null;
            return true;
        }

        /// <summary>
        /// Checks a target's provider body the way the suite will: one JSON object without a CoreAI-owned
        /// field (<c>messages</c>, <c>model</c>, <c>tools</c>, …). <paramref name="normalized"/> is its compact,
        /// key-sorted text, empty for an empty body. The suite additionally rejects a personal <c>session_id</c>.
        /// </summary>
        public static bool TryValidateExtraBody(string json, out string normalized, out string error)
        {
            normalized = "";
            error = null;
            if (string.IsNullOrWhiteSpace(value: json)) return true;

            try
            {
                normalized = Infrastructure.Llm.OpenAiProviderBodyParameters.NormalizeRawJson(extraBodyJson: json);
                foreach (JProperty property in BenchmarkJson.ParseObject(json: normalized).Properties())
                    if (Infrastructure.Llm.OpenAiProviderBodyParameters.IsReserved(key: property.Name))
                    {
                        normalized = "";
                        error = $"extra body field '{property.Name}' is controlled by CoreAI";
                        return false;
                    }

                return true;
            }
            catch (ArgumentException ex)
            {
                normalized = "";
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Sets the multi-target env vars for the next launch, or clears them for a single-model run so a stale
        /// list never leaks into it. <paramref name="parallel"/> 0/null runs every target at once.
        /// </summary>
        public static void ConfigureTargets(string targetSpec, int? parallel)
        {
            SetOrClear(key: EnvTargets, value: targetSpec);
            SetOrClear(key: EnvParallel, value: string.IsNullOrWhiteSpace(value: targetSpec) || parallel is null or <= 0
                ? null
                : parallel.Value.ToString());
        }

        /// <summary>Tri-state connection toggle: 0 = use config (null), 1 = force On, 2 = force Off.</summary>
        public static bool? ConnectionMode(int mode)
        {
            return mode == 1 ? true : mode == 2 ? false : (bool?)null;
        }

        /// <summary>Loads G8 without expanding an existing saved subset created before the G8 toggle.</summary>
        internal static bool LoadSavedG8Preference()
        {
            if (EditorPrefs.HasKey(key: PrefG8)) return EditorPrefs.GetBool(key: PrefG8);

            // WHY: Effective legacy values must use the same per-group defaults as the consumers
            // (G1-G5 default on, G6/G7 default off) - only when ALL seven were effectively on did the
            // pre-toggle launcher emit an empty CSV that implicitly included G8. A fresh config
            // effectively ran G1-G5 (non-empty CSV, no G8), so it must not gain G8 on migration.
            bool allEnabled =
                EditorPrefs.GetBool(key: PrefG1, defaultValue: true) &&
                EditorPrefs.GetBool(key: PrefG2, defaultValue: true) &&
                EditorPrefs.GetBool(key: PrefG3, defaultValue: true) &&
                EditorPrefs.GetBool(key: PrefG4, defaultValue: true) &&
                EditorPrefs.GetBool(key: PrefG5, defaultValue: true) &&
                EditorPrefs.GetBool(key: PrefG6, defaultValue: false) &&
                EditorPrefs.GetBool(key: PrefG7, defaultValue: false);

            return allEnabled;
        }

        /// <summary>All benchmark group ids the suite knows, in the launcher's toggle order.</summary>
        private static readonly string[] AllGroupIds = { "G2", "G1", "G3", "G4", "G5", "G6", "G7", "G8" };

        /// <summary>CSV of the enabled benchmark groups; empty string means "all groups".</summary>
        public static string GroupsCsv(bool g1, bool g2, bool g3, bool g4, bool g5, bool g6, bool g7, bool g8)
        {
            // WHY: G8 is part of this list on purpose — before it was included here, any subset run
            // silently dropped G8 (and shrank the suite-score denominator) because only an EMPTY csv
            // ("all groups") could reach it.
            bool[] flags = { g2, g1, g3, g4, g5, g6, g7, g8 };
            List<string> on = new();
            for (int i = 0; i < AllGroupIds.Length; i++)
                if (flags[i])
                    on.Add(item: AllGroupIds[i]);

            if (on.Count == 0 || on.Count == AllGroupIds.Length) return "";

            List<string> off = new();
            foreach (string id in AllGroupIds)
                if (!on.Contains(item: id))
                    off.Add(item: id);

            Debug.Log(message: $"[Benchmark] Group subset: running {string.Join(separator: ",", values: on)}; " +
                               $"excluded {string.Join(separator: ",", values: off)} (suite score is averaged over the selected groups only).");
            return string.Join(separator: ",", values: on);
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Open Latest Results", priority = 120)]
        public static void OpenLatestResults()
        {
            string latest = FindLatestResult();
            if (string.IsNullOrEmpty(value: latest))
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark",
                    message: "No benchmark results found yet. Run the benchmark first.", ok: "OK");
                return;
            }

            EditorUtility.RevealInFinder(path: latest);
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Open Benchmark Index", priority = 121)]
        public static void OpenIndex()
        {
            string index = Path.Combine(path1: ResultsRoot(), path2: "INDEX.md");
            if (!File.Exists(path: index))
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark",
                    message: "No index yet — run the benchmark at least once.", ok: "OK");
                return;
            }

            EditorUtility.RevealInFinder(path: index);
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Stop Running Benchmark (save partial)", priority = 90)]
        public static void StopRunningBenchmark()
        {
            if (!BenchmarkProgress.IsRunning)
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark", message: "No benchmark is currently running.",
                    ok: "OK");
                return;
            }

            // Cooperative stop: the suite loop breaks between scenario reps and still writes the report for
            // everything finished so far (partial), instead of the run vanishing with no artifacts.
            BenchmarkProgress.RequestStop();
            Debug.Log(message: "[Benchmark] Stop requested — the suite will finish the current scenario, then save a "
                               + "partial report and exit.");
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Stop Running Benchmark (save partial)", validate = true)]
        public static bool StopRunningBenchmarkValidate()
        {
            return BenchmarkProgress.IsRunning && !BenchmarkProgress.StopRequested;
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Build Model Comparison Report", priority = 140)]
        public static void BuildComparisonReport()
        {
            string root = ResultsRoot();
            if (!Directory.Exists(path: root))
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark", message: "No results yet.", ok: "OK");
                return;
            }

            // Newest run per model, parsed from the machine-readable JSON reports.
            Dictionary<string, ModelSummary> latestByModel = new();
            foreach (FileInfo f in new DirectoryInfo(path: root).GetFiles(searchPattern: "BENCHMARK_*.json"))
            {
                ModelSummary s = TryParseSummary(jsonPath: f.FullName);
                if (s == null) continue;

                if (!latestByModel.TryGetValue(key: s.ModelId, value: out ModelSummary prev)
                    || string.CompareOrdinal(strA: s.RunId, strB: prev.RunId) > 0)
                    latestByModel[key: s.ModelId] = s;
            }

            if (latestByModel.Count == 0)
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark", message: "No parseable JSON reports found.",
                    ok: "OK");
                return;
            }

            WriteComparison(root: root, models: latestByModel.Values.ToList(), pinnedModelId: null);
        }

        /// <summary>
        /// Writes COMPARISON.md (with an embedded TerminalBench-style bar chart) + COMPARISON.svg from the
        /// given model summaries. <paramref name="pinnedModelId"/> puts one model first (the two-mode view);
        /// null ranks everything best-first.
        /// </summary>
        public static string WriteComparison(string root, List<ModelSummary> models, string pinnedModelId)
        {
            string md = ModelComparison.Build(models: models, title: BenchmarkInfo.TitleWithVersion,
                pinnedModelId: pinnedModelId);
            string svg = ModelComparison.ToComparisonSvg(models: models, pinnedModelId: pinnedModelId);
            string mdPath = Path.Combine(path1: root, path2: "COMPARISON.md");
            File.WriteAllText(path: mdPath, contents: md);
            File.WriteAllText(path: Path.Combine(path1: root, path2: "COMPARISON.svg"), contents: svg);
            File.WriteAllText(path: Path.Combine(path1: root, path2: "COMPARISON_groups.svg"),
                contents: ModelComparison.ToGroupHeatmapSvg(models: models, pinnedModelId: pinnedModelId));
            File.WriteAllText(path: Path.Combine(path1: root, path2: "COMPARISON_extreme.svg"),
                contents: ModelComparison.ToExtremeRankingSvg(models: models, pinnedModelId: pinnedModelId));
            Debug.Log(message: $"[Benchmark] Comparison of {models.Count} model(s): {mdPath}");
            EditorUtility.RevealInFinder(path: mdPath);
            return mdPath;
        }

        /// <summary>One past benchmark run on disk: its parsed summary plus the report file paths.</summary>
        public sealed class RunEntry
        {
            public ModelSummary Summary;
            public string MdPath;
            public string JsonPath;
        }

        /// <summary>All past runs found on disk, newest first (parsed from the JSON reports).</summary>
        public static List<RunEntry> ListRuns()
        {
            List<RunEntry> list = new();
            string root = ResultsRoot();
            if (!Directory.Exists(path: root)) return list;

            foreach (FileInfo f in new DirectoryInfo(path: root).GetFiles(searchPattern: "BENCHMARK_*.json"))
            {
                ModelSummary s = TryParseSummary(jsonPath: f.FullName);
                if (s == null) continue;

                string md = f.FullName.Substring(startIndex: 0, length: f.FullName.Length - ".json".Length) + ".md";
                list.Add(item: new RunEntry { Summary = s, JsonPath = f.FullName, MdPath = md });
            }

            return list.OrderByDescending(e => e.Summary.RunId).ToList();
        }

        /// <summary>
        /// Deletes a run's report files: .md + .json plus every companion artifact sharing the same
        /// stem (.svg chart, _modelcard.png, _g6_free_build_hero.png, per-scenario _gN_*.png screenshots).
        /// Returns true on success.
        /// </summary>
        public static bool DeleteRun(RunEntry entry)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(value: entry.JsonPath)) return false;

                string dir = Path.GetDirectoryName(path: entry.JsonPath);
                string stem = Path.GetFileNameWithoutExtension(path: entry.JsonPath);
                if (string.IsNullOrEmpty(value: dir) || string.IsNullOrEmpty(value: stem) ||
                    !Directory.Exists(path: dir)) return false;

                foreach (string file in RunCompanionFiles(dir: dir, stem: stem)) File.Delete(path: file);

                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(message: $"[Benchmark] could not delete run: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Files of the run whose report stem is <paramref name="stem"/>: <c>&lt;stem&gt;.*</c> (.json/.md/.svg/
        /// .tools.jsonl) and <c>&lt;stem&gt;_*</c> (model card, hero, per-scenario PNGs, replay script). Files of
        /// another run whose stem starts with this one are excluded: the targets of a multi-target run share
        /// the run id, so <c>BENCHMARK_&lt;id&gt;_qwen</c> and <c>BENCHMARK_&lt;id&gt;_qwen__q8</c> sit side by side.
        /// </summary>
        public static List<string> RunCompanionFiles(string dir, string stem)
        {
            List<string> files = new();
            if (string.IsNullOrEmpty(value: dir) || string.IsNullOrEmpty(value: stem) ||
                !Directory.Exists(path: dir)) return files;

            List<string> longerStems = Directory.GetFiles(path: dir, searchPattern: "BENCHMARK_*.json")
                .Select(selector: Path.GetFileNameWithoutExtension)
                .Where(other =>
                    other.Length > stem.Length &&
                    other.StartsWith(value: stem, comparisonType: StringComparison.Ordinal))
                .ToList();
            foreach (string pattern in new[] { stem + ".*", stem + "_*" })
            foreach (string file in Directory.GetFiles(path: dir, searchPattern: pattern))
            {
                string name = Path.GetFileName(path: file);
                bool otherRun = longerStems.Any(other =>
                    name.StartsWith(value: other + ".", comparisonType: StringComparison.Ordinal) ||
                    name.StartsWith(value: other + "_", comparisonType: StringComparison.Ordinal));
                if (!otherRun && !files.Contains(item: file)) files.Add(item: file);
            }

            return files;
        }

        /// <summary>Deletes all saved benchmark runs. Returns the number of runs successfully deleted.</summary>
        public static int DeleteAllRuns()
        {
            List<RunEntry> runs = ListRuns();
            if (runs.Count == 0) return 0;

            int deleted = 0;
            foreach (RunEntry entry in runs)
                if (DeleteRun(entry: entry))
                    deleted++;

            return deleted;
        }

        public static void OpenReport(string path)
        {
            if (!string.IsNullOrEmpty(value: path) && File.Exists(path: path)) EditorUtility.RevealInFinder(path: path);
        }

        /// <summary>
        /// Parses one benchmark report JSON into a <see cref="ModelSummary"/> (null when the file is not
        /// a parseable report). Public so editor scripts can build custom comparisons from hand-picked
        /// report files via <see cref="WriteComparison"/> instead of the newest-per-model default.
        /// </summary>
        public static ModelSummary ParseSummary(string jsonPath)
        {
            return TryParseSummary(jsonPath: jsonPath);
        }

        private static ModelSummary TryParseSummary(string jsonPath)
        {
            try
            {
                // WHY: one parser for the window, editor scripts and the core comparison, so the group and
                // extreme-tier fields reach the heatmap; it also reads pre-2.0 reports.
                return ModelComparison.ParseSummaryJson(json: File.ReadAllText(path: jsonPath));
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    message: $"[Benchmark] could not parse {Path.GetFileName(path: jsonPath)}: {ex.Message}");
                return null;
            }
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Run Game-Creation Benchmark", validate = true)]
        private static bool NotRunning()
        {
            return !IsRunning;
        }

        /// <summary>Project-root <c>TestResults/CoreAI/Benchmarks</c> directory (created lazily by the suite).</summary>
        public static string ResultsRoot()
        {
            string projectRoot = Directory.GetParent(path: Application.dataPath)?.FullName ?? Application.dataPath;
            return Path.Combine(path1: projectRoot, path2: "TestResults", path3: "CoreAI", path4: "Benchmarks");
        }

        /// <summary>Newest <c>BENCHMARK_&lt;date&gt;_&lt;model&gt;.md</c> report file, or null if none yet.</summary>
        public static string FindLatestResult()
        {
            string root = ResultsRoot();
            if (!Directory.Exists(path: root)) return null;

            return new DirectoryInfo(path: root)
                .GetFiles(searchPattern: "BENCHMARK_*.md")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.FullName)
                .FirstOrDefault();
        }

        /// <summary>
        /// Applies optional connection + shaping overrides as process env vars, then launches the suite.
        /// Pass null/empty to leave a value to the resolved config (env / local file / settings asset).
        /// </summary>
        public static void Configure(
            string model = null, string baseUrl = null, string apiKey = null,
            bool? streaming = null, bool? nativeTools = null,
            string groupsCsv = null, int? repetitions = null, int? retries = null, int? timeoutSeconds = null)
        {
            // Connection vars: set when provided, otherwise CLEAR them — so an empty/disabled field falls
            // back to the project CoreAISettings asset instead of leaving a stale value from a prior run.
            SetOrClear(key: EnvModel, value: model);
            SetOrClear(key: EnvBaseUrl, value: baseUrl);
            SetOrClear(key: EnvApiKey, value: apiKey);
            SetOrClear(key: EnvStreaming, value: streaming.HasValue ? streaming.Value ? "1" : "0" : null);
            SetOrClear(key: EnvNativeTools, value: nativeTools.HasValue ? nativeTools.Value ? "1" : "0" : null);

            Environment.SetEnvironmentVariable(variable: EnvGroups, value: groupsCsv ?? "");
            SetOrClear(key: EnvRepetitions, value: repetitions?.ToString());
            SetOrClear(key: EnvRetries, value: retries?.ToString());
            SetOrClear(key: EnvTimeout, value: timeoutSeconds is > 0 ? timeoutSeconds.Value.ToString() : null);
        }

        /// <summary>Clears every per-run connection env var so the project CoreAISettings asset is used.</summary>
        public static void ClearConnectionOverrides()
        {
            SetOrClear(key: EnvModel, value: null);
            SetOrClear(key: EnvBaseUrl, value: null);
            SetOrClear(key: EnvApiKey, value: null);
            SetOrClear(key: EnvStreaming, value: null);
            SetOrClear(key: EnvNativeTools, value: null);
        }

        private static void SetOrClear(string key, string value)
        {
            Environment.SetEnvironmentVariable(variable: key,
                value: string.IsNullOrWhiteSpace(value: value) ? null : value);
        }

        /// <summary>
        /// Executes the suite through the Test Runner. <paramref name="revealOnFinish"/> opens the result
        /// folder; <paramref name="exitOnFinish"/> quits the editor with a status code (batchmode/CI).
        /// </summary>
        /// <summary>
        /// Batchmode entry point: <c>-executeMethod ...RunHeadless</c>.
        /// <para>
        /// WHY: the suite test is <c>[Explicit]</c>, and Unity's <c>-runTests</c> CLI never selects an
        /// explicit test — a name or category filter returns "No tests were executed". The Test Runner
        /// API does select it, so a headless run goes through the same path the menu uses. Saved editor
        /// prefs are deliberately NOT applied here: a headless run is configured by the
        /// <c>COREAI_TEST_*</c> / <c>COREAI_BENCHMARK_*</c> environment variables alone.
        /// </para>
        /// </summary>
        public static void RunHeadless()
        {
            RunViaTestRunner(revealOnFinish: false, exitOnFinish: true);
        }

        public static void RunViaTestRunner(bool revealOnFinish, bool exitOnFinish)
        {
            if (IsRunning)
            {
                Debug.LogWarning(message: "[Benchmark] A run is already in progress.");
                return;
            }

            IsRunning = true;
            LastStatus = "Running…";
            _startedAt = EditorApplication.timeSinceStartup;

            _api = ScriptableObject.CreateInstance<TestRunnerApi>();
            _callbacks = new Callbacks(reveal: revealOnFinish, exit: exitOnFinish);
            _api.RegisterCallbacks(testCallbacks: _callbacks);
            EditorApplication.update += Watchdog;

            ExecutionSettings settings = new(new Filter
            {
                testMode = TestMode.PlayMode,
                testNames = new[] { SuiteTestName }
            });

            Debug.Log(message: $"[Benchmark] Launching {SuiteTestName} …");
            _api.Execute(executionSettings: settings);
        }

        private static void Cleanup()
        {
            RestoreResumeEnvironment();
            EditorApplication.update -= Watchdog;
            IsRunning = false;
            if (_api != null)
            {
                if (_callbacks != null) _api.UnregisterCallbacks(testCallbacks: _callbacks);

                UnityEngine.Object.DestroyImmediate(obj: _api);
                _api = null;
                _callbacks = null;
            }
        }

        /// <summary>
        /// Batchmode entry: <c>Unity.exe -batchmode -projectPath … -executeMethod
        /// CoreAI.Tests.EditMode.GameCreationBenchmarkLauncher.RunFromCli</c>. Reads
        /// <c>-coreAiBenchmarkModel</c> / <c>-coreAiBenchmarkGroups</c> / <c>-coreAiBenchmarkReps</c> /
        /// <c>-coreAiBenchmarkReasoningEffort</c> and, for a parallel multi-model run, <c>-coreAiBenchmarkTargets</c> /
        /// <c>-coreAiBenchmarkParallel</c>, <c>-coreAiBenchmarkResume</c>, and
        /// <c>-coreAiBenchmarkOnlyTargets</c> from the command line (or the COREAI_* env vars) and exits with a status
        /// code. An argument that is absent leaves its env var untouched; an invalid target list or effort exits
        /// with code 2 before Unity runs anything.
        /// </summary>
        public static void RunFromCli()
        {
            if (!TryApplyCliArguments(args: Environment.GetCommandLineArgs(), error: out string error))
            {
                Debug.LogError(message: $"[Benchmark] {error}");
                LastStatus = error;
                if (Application.isBatchMode) EditorApplication.Exit(returnValue: 2);

                return;
            }

            RunViaTestRunner(revealOnFinish: false, exitOnFinish: true);
        }

        /// <summary>
        /// Applies the batchmode arguments as env vars. Targets come from <see cref="ArgTargets"/> or, when it is
        /// absent, from an already set <see cref="EnvTargets"/>; either way the list is validated here.
        /// </summary>
        internal static bool TryApplyCliArguments(string[] args, out string error)
        {
            string model = ReadArg(args: args, name: ArgModel);
            string groups = ReadArg(args: args, name: ArgGroups);
            string repsRaw = ReadArg(args: args, name: ArgReps);
            int? reps = int.TryParse(s: repsRaw, result: out int r) ? r : (int?)null;
            string targetsArg = ReadArg(args: args, name: ArgTargets);
            string parallelArg = ReadArg(args: args, name: ArgParallel);
            string resumeArg = ReadArg(args: args, name: ArgResume);
            string onlyTargetsArg = ReadArg(args: args, name: ArgOnlyTargets);
            string resume = HasArg(args: args, name: ArgResume)
                ? resumeArg.Trim()
                : Environment.GetEnvironmentVariable(variable: EnvResume)?.Trim();
            string onlyTargets = HasArg(args: args, name: ArgOnlyTargets)
                ? onlyTargetsArg.Trim()
                : Environment.GetEnvironmentVariable(variable: EnvOnlyTargets)?.Trim();

            if ((HasArg(args: args, name: ArgResume) && string.IsNullOrWhiteSpace(value: resume)) ||
                (!string.IsNullOrEmpty(value: resume) &&
                 resume.Any(c => !(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') &&
                                 !(c >= '0' && c <= '9') && c != '_' && c != '-')))
            {
                error = $"{ArgResume}/{EnvResume} must be a run id or 'latest'.";
                return false;
            }

            if ((HasArg(args: args, name: ArgOnlyTargets) && string.IsNullOrWhiteSpace(value: onlyTargets)) ||
                (!string.IsNullOrEmpty(value: onlyTargets) &&
                 onlyTargets.Split(separator: ',').Any(predicate: string.IsNullOrWhiteSpace)))
            {
                error = $"{ArgOnlyTargets}/{EnvOnlyTargets} must contain comma-separated target labels.";
                return false;
            }

            if (HasArg(args: args, name: ArgReps) && (!reps.HasValue || reps.Value < 1))
            {
                error = $"{ArgReps} must be a positive whole number, got '{repsRaw}'.";
                return false;
            }

            string targetSpec = string.IsNullOrWhiteSpace(value: targetsArg)
                ? Environment.GetEnvironmentVariable(variable: EnvTargets)
                : targetsArg;
            if (!BenchmarkTargetList.TryParse(spec: targetSpec, targets: out List<BenchmarkTarget> targets,
                    error: out error)) return false;

            foreach (BenchmarkTarget target in targets)
            {
                if (!string.IsNullOrWhiteSpace(value: onlyTargets) &&
                    !onlyTargets.Split(separator: ',').Any(label => label.Trim() == target.Handle)) continue;
                if (!TryValidateExtraBody(json: target.ExtraBodyJson, normalized: out _, error: out string bodyError))
                {
                    error = $"Target '{target.DisplayName}': {bodyError}";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(value: parallelArg) &&
                (!int.TryParse(s: parallelArg, result: out int parallel) || parallel < 0))
            {
                error = $"{ArgParallel} must be a whole number (0 = all targets), got '{parallelArg}'.";
                return false;
            }

            string effortArg = ReadArg(args: args, name: ArgReasoningEffort);
            string effortSource = string.IsNullOrWhiteSpace(value: effortArg)
                ? Environment.GetEnvironmentVariable(variable: EnvReasoningEffort)
                : effortArg;
            if (!BenchmarkTargetList.TryNormalizeReasoningEffort(raw: effortSource, effort: out string effort))
            {
                error = $"{(string.IsNullOrWhiteSpace(value: effortArg) ? EnvReasoningEffort : ArgReasoningEffort)}: " +
                        BenchmarkTargetList.ReasoningEffortError(raw: effortSource);
                return false;
            }

            if (!string.IsNullOrWhiteSpace(value: effortArg)) ConfigureReasoningEffort(effort: effort);

            if (HasArg(args: args, name: ArgModel)) SetOrClear(key: EnvModel, value: model);

            if (HasArg(args: args, name: ArgGroups)) SetOrClear(key: EnvGroups, value: groups);

            if (HasArg(args: args, name: ArgReps)) SetOrClear(key: EnvRepetitions, value: repsRaw.Trim());

            if (HasArg(args: args, name: ArgResume))
                SetOrClear(key: EnvResume,
                    value: string.Equals(a: resume, b: "latest", comparisonType: StringComparison.OrdinalIgnoreCase)
                        ? "latest"
                        : resume);

            if (HasArg(args: args, name: ArgOnlyTargets))
                SetOrClear(key: EnvOnlyTargets,
                    value: string.Join(separator: ",",
                        values: onlyTargets.Split(separator: ',').Select(label => label.Trim())));

            if (!string.IsNullOrWhiteSpace(value: targetsArg)) SetOrClear(key: EnvTargets, value: targetsArg);

            if (!string.IsNullOrWhiteSpace(value: parallelArg)) SetOrClear(key: EnvParallel, value: parallelArg.Trim());

            if (targets.Count > 0)
                Debug.Log(
                    message:
                    $"[Benchmark] Multi-target run: {string.Join(separator: ", ", values: targets.Select(t => t.DisplayName))}" +
                    $" (parallel {BenchmarkTargetList.ResolveParallelism(raw: Environment.GetEnvironmentVariable(variable: EnvParallel), targetCount: targets.Count)}).");

            error = null;
            return true;
        }

        private static void Watchdog()
        {
            if (EditorApplication.timeSinceStartup - _startedAt < TimeoutSeconds) return;

            Cleanup();
            LastStatus = "Timed out.";
            Debug.LogError(message: $"[Benchmark] Timed out after {TimeoutSeconds:0} seconds.");
            if (Application.isBatchMode) EditorApplication.Exit(returnValue: 124);
        }

        // --- Project CoreAISettings asset (used when no override / for empty override fields) ---

        private static Infrastructure.Llm.CoreAISettingsAsset Asset =>
            Infrastructure.Llm.CoreAISettingsAsset.Instance;

        public static string ConfiguredModel => Asset != null ? Asset.ModelName : "";
        public static string ConfiguredBaseUrl => Asset != null ? Asset.ApiBaseUrl : "";
        public static string ConfiguredApiKey => Asset != null ? Asset.ApiKey : "";

        /// <summary>Fills an empty override field from the project asset so "model only" overrides work.</summary>
        public static string OrConfigured(string field, string configured)
        {
            return string.IsNullOrWhiteSpace(value: field) ? configured : field;
        }

        private static string ReadArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(a: args[i], b: name, comparisonType: StringComparison.Ordinal))
                {
                    string value = args[i + 1] ?? "";
                    return value.StartsWith(value: "-", comparisonType: StringComparison.Ordinal) ? "" : value;
                }

            return "";
        }

        private static bool HasArg(string[] args, string name)
        {
            return Array.Exists(array: args,
                arg => string.Equals(a: arg, b: name, comparisonType: StringComparison.Ordinal));
        }

        private sealed class Callbacks : ICallbacks
        {
            private readonly bool _reveal;
            private readonly bool _exit;

            public Callbacks(bool reveal, bool exit)
            {
                _reveal = reveal;
                _exit = exit;
            }

            public void RunStarted(ITestAdaptor testsToRun)
            {
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                Cleanup();

                string state = result?.ResultState ?? "";
                bool skipped = result != null && result.SkipCount > 0 && result.PassCount == 0 && result.FailCount == 0;
                LastStatus = skipped
                    ? "Skipped — no model configured (see Console)."
                    : $"Finished: {state} (passed {result?.PassCount}, failed {result?.FailCount}).";
                Debug.Log(message: $"[Benchmark] {LastStatus}");

                string latest = FindLatestResult();
                if (!string.IsNullOrEmpty(value: latest))
                {
                    Debug.Log(message: $"[Benchmark] Report: {latest}");
                    if (_reveal) EditorUtility.RevealInFinder(path: latest);
                }

                if (_exit)
                {
                    bool failed = result != null &&
                                  (result.FailCount > 0 || state.StartsWith(value: "Failed",
                                      comparisonType: StringComparison.Ordinal));
                    EditorApplication.Exit(returnValue: failed ? 1 : 0);
                }
            }

            public void TestStarted(ITestAdaptor test)
            {
            }

            public void TestFinished(ITestResultAdaptor result)
            {
            }
        }
    }
}
