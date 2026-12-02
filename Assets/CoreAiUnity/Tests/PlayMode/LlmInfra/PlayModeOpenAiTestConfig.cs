using System;
using System.Collections.Generic;
using System.IO;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Single configuration surface for the LIVE PlayMode suite against ANY OpenAI-compatible provider
    /// (OpenAI, OpenRouter, LM Studio, Ollama, vLLM, a local gateway, ...).
    ///
    /// <para>Resolution precedence (highest wins), evaluated field-by-field:</para>
    /// <list type="number">
    ///   <item>Environment variables (CI / shell): <c>COREAI_TEST_*</c> (canonical) and legacy aliases.</item>
    ///   <item>The project's <c>CoreAISettingsAsset</c> (<c>Resources/CoreAISettings</c>) when it drives an
    ///         HTTP backend with a model: its base URL and model are what the editor runs the game with,
    ///         so a live test launched from the Test Runner talks to the same model without any extra
    ///         setup. The asset never carries the API key (a build guard forbids it).</item>
    ///   <item>Optional gitignored local config file (JSON) — see <see cref="LocalConfigFileName"/>:
    ///         the key, the streaming / native-tools toggles and provider body fields, plus base URL and
    ///         model when the asset does not provide them.</item>
    ///   <item>Hard-coded LM Studio fallbacks, only when explicitly opted in.</item>
    /// </list>
    ///
    /// <para>So: <b>env overrides the asset, the asset overrides the local file for base URL and model.</b>
    /// Each field resolves independently, so you can set only <c>COREAI_TEST_MODEL</c> in the shell
    /// while keeping the key in the local file and the base URL in the asset.</para>
    ///
    /// <para>Canonical env vars:</para>
    /// <list type="bullet">
    ///   <item><c>COREAI_TEST_BASE_URL</c> — OpenAI-compatible base, e.g. <c>https://openrouter.ai/api/v1</c>.</item>
    ///   <item><c>COREAI_TEST_API_KEY</c> — bearer token (may be empty for keyless local servers).</item>
    ///   <item><c>COREAI_TEST_MODEL</c> — model id, e.g. <c>openai/gpt-4o-mini</c>.</item>
    ///   <item><c>COREAI_TEST_STREAMING</c> — <c>true</c>/<c>false</c> (default <c>true</c>).</item>
    ///   <item><c>COREAI_TEST_NATIVE_TOOLS</c> — <c>true</c>/<c>false</c> (default <c>true</c>).</item>
    /// </list>
    ///
    /// <para>Local config file (gitignored): place <c>coreai-live-tests.local.json</c> at the Unity project
    /// root (the folder that contains <c>Assets/</c>). See <c>Assets/CoreAiUnity/Docs/RUNNING_LIVE_TESTS.md</c>.</para>
    /// </summary>
    public static class PlayModeOpenAiTestConfig
    {
        // ----- Canonical env vars -----
        public const string EnvBaseUrl = "COREAI_TEST_BASE_URL";
        public const string EnvApiKey = "COREAI_TEST_API_KEY";
        public const string EnvModel = "COREAI_TEST_MODEL";
        public const string EnvStreaming = "COREAI_TEST_STREAMING";
        public const string EnvNativeTools = "COREAI_TEST_NATIVE_TOOLS";
        public const string EnvExtraBodyJson = "COREAI_TEST_EXTRA_BODY_JSON";
        public const string EnvPromptCacheProbe = "COREAI_TEST_PROMPT_CACHE";

        /// <summary>
        /// Benchmark-wide <c>reasoning_effort</c> default (same name as <c>BenchmarkTargetList.EnvReasoningEffort</c>).
        /// When set, the env/file HTTP client sends it as the <see cref="ReasoningEffortBodyKey"/> body parameter.
        /// </summary>
        public const string EnvBenchmarkReasoningEffort = "COREAI_BENCHMARK_REASONING_EFFORT";

        /// <summary>The provider body parameter a reasoning effort becomes.</summary>
        public const string ReasoningEffortBodyKey = "reasoning_effort";

        /// <summary>Accepted efforts (kept equal to <c>BenchmarkTargetList.ReasoningEfforts</c>).</summary>
        public static readonly IReadOnlyList<string> ReasoningEfforts = new[]
            { "none", "low", "medium", "high", "xhigh" };

        // ----- Legacy env aliases (kept so existing setups keep working) -----
        private const string LegacyEnvBase = "COREAI_OPENAI_TEST_BASE";
        private const string LegacyEnvModel = "COREAI_OPENAI_TEST_MODEL";
        private const string LegacyEnvApiKey = "COREAI_OPENAI_TEST_API_KEY";
        private const string EnvUseProjectDefaults = "COREAI_OPENAI_TEST_USE_PROJECT_DEFAULTS";

        /// <summary>Gitignored local config file name, resolved relative to the project root (next to <c>Assets/</c>).</summary>
        public const string LocalConfigFileName = "coreai-live-tests.local.json";

        /// <summary>Optional env var that points at an explicit local config file path (overrides the default location).</summary>
        public const string EnvLocalConfigPath = "COREAI_TEST_CONFIG";

        /// <summary>Fallback base URL used only when <see cref="EnvUseProjectDefaults"/> opts in. Override via env/file.</summary>
        public const string FallbackLmStudioBaseUrl = "http://192.168.56.1:1234/v1";

        /// <summary>Fallback model used only when <see cref="EnvUseProjectDefaults"/> opts in. Override via env/file.</summary>
        public const string FallbackLmStudioModelId = "qwen3.5-35b-a3b-uncensored-hauhaucs-aggressive@iq4_xs";

        /// <summary>Default when neither the legacy opt-in env nor a file/env value is present.</summary>
        private const bool UseProjectDefaults = false;

        /// <summary>
        /// Test seam: where the project's settings asset comes from. Production resolution loads
        /// <c>Resources/CoreAISettings</c>; precedence tests substitute an in-memory asset.
        /// </summary>
        internal static Func<CoreAISettingsAsset> ProjectSettingsProvider { get; set; } = LoadProjectSettings;

        /// <summary>Base URL and model the project asset contributes, or <c>null</c> when it drives no HTTP model.</summary>
        private sealed class ProjectAssetConfig
        {
            public string BaseUrl;
            public string Model;
        }

        /// <summary>Immutable snapshot of the resolved live-test configuration.</summary>
        public sealed class ResolvedConfig
        {
            public string BaseUrl { get; }
            public string ApiKey { get; }
            public string Model { get; }
            public bool Streaming { get; }
            public bool NativeTools { get; }

            /// <summary>Explicit client temperature; null leaves sampling to the provider/model.</summary>
            public float? Temperature { get; }

            /// <summary>Validated, compact provider-specific body JSON. Empty means no provider overrides.</summary>
            public string ExtraBodyJson { get; }

            /// <summary>
            /// The <c>reasoning_effort</c> string the body sends, or empty when it sends none (provider default).
            /// </summary>
            public string ReasoningEffort { get; }

            /// <summary>True when both base URL and model resolved to non-empty values.</summary>
            public bool IsComplete =>
                !string.IsNullOrWhiteSpace(value: BaseUrl) && !string.IsNullOrWhiteSpace(value: Model);

            internal ResolvedConfig(
                string baseUrl,
                string apiKey,
                string model,
                bool streaming,
                bool nativeTools,
                string extraBodyJson,
                float? temperature = null)
            {
                BaseUrl = baseUrl;
                ApiKey = apiKey ?? "";
                Model = model;
                Streaming = streaming;
                NativeTools = nativeTools;
                Temperature = temperature;
                ExtraBodyJson = extraBodyJson ?? "";
                ReasoningEffort = ReadReasoningEffort(extraBodyJson: ExtraBodyJson);
            }

            internal ResolvedConfig WithExtraBody(string extraBodyJson)
            {
                return new ResolvedConfig(baseUrl: BaseUrl, apiKey: ApiKey, model: Model, streaming: Streaming,
                    nativeTools: NativeTools, extraBodyJson: extraBodyJson, temperature: Temperature);
            }

            private static string ReadReasoningEffort(string extraBodyJson)
            {
                if (string.IsNullOrWhiteSpace(value: extraBodyJson)) return "";

                try
                {
                    JToken effort = JObject.Parse(json: extraBodyJson)[propertyName: ReasoningEffortBodyKey];
                    return effort != null && effort.Type == JTokenType.String ? effort.Value<string>() ?? "" : "";
                }
                catch (JsonException)
                {
                    return "";
                }
            }
        }

        /// <summary>
        /// Resolves the full live-test configuration applying the documented env &gt; file &gt; auto precedence.
        /// </summary>
        /// <param name="modelOverride">
        /// Optional per-test model id (e.g. a vision-capable model). When non-empty it wins over every other source.
        /// </param>
        public static ResolvedConfig Resolve(string modelOverride = null)
        {
            LocalFileConfig file = LoadLocalFile();
            ProjectAssetConfig asset = LoadProjectAssetConfig();

            string baseUrl = FirstNonEmpty(
                GetEnv(name: EnvBaseUrl),
                GetEnv(name: LegacyEnvBase),
                asset?.BaseUrl,
                file?.BaseUrl,
                ProjectDefaultsEnabled() ? FallbackLmStudioBaseUrl : null);
            baseUrl = NormalizeBaseUrl(baseUrl: baseUrl);

            string apiKey = FirstNonEmpty(
                GetEnv(name: EnvApiKey),
                GetEnv(name: LegacyEnvApiKey),
                file?.ApiKey) ?? "";

            string model = FirstNonEmpty(
                modelOverride,
                GetEnv(name: EnvModel),
                GetEnv(name: LegacyEnvModel),
                asset?.Model,
                file?.Model,
                ProjectDefaultsEnabled() ? FallbackLmStudioModelId : null);
            model = model?.Trim();

            bool streaming = ResolveBool(envValue: GetEnv(name: EnvStreaming), fileValue: file?.Streaming,
                fallback: true);
            bool nativeTools = ResolveBool(envValue: GetEnv(name: EnvNativeTools), fileValue: file?.NativeTools,
                fallback: true);
            string extraBodyJson = FirstNonEmpty(GetEnv(name: EnvExtraBodyJson), file?.ExtraBodyJson);
            extraBodyJson = NormalizeSafeExtraBodyJson(json: extraBodyJson);

            return new ResolvedConfig(baseUrl: baseUrl, apiKey: apiKey, model: model, streaming: streaming,
                nativeTools: nativeTools, extraBodyJson: extraBodyJson);
        }

        /// <summary>
        /// The configuration for one explicit endpoint, such as a target of a multi-target benchmark run.
        /// <paramref name="baseUrl"/>, <paramref name="model"/> and <paramref name="apiKey"/> replace the resolved
        /// values; streaming and native tools still follow env/file. The resolved API key and provider body are
        /// kept only when the endpoint is the resolved base URL, so a key configured for one provider is never
        /// sent to another. The provider body is then composed by <see cref="ComposeProviderBody"/> from that shared
        /// body, <paramref name="defaultReasoningEffort"/>, <paramref name="extraBodyJson"/> and
        /// <paramref name="reasoningEffort"/>.
        /// A null temperature leaves the client's sampling override unset.
        /// </summary>
        /// <exception cref="ArgumentException">The target body or an effort is invalid.</exception>
        public static ResolvedConfig ResolveForEndpoint(string baseUrl, string model, string apiKey,
            string extraBodyJson = null, string reasoningEffort = null, string defaultReasoningEffort = null,
            float? temperature = null)
        {
            if (temperature.HasValue && (float.IsNaN(f: temperature.Value) || float.IsInfinity(f: temperature.Value) ||
                                         temperature.Value < 0f || temperature.Value > 2f))
                throw new ArgumentOutOfRangeException(paramName: nameof(temperature),
                    message: "Temperature must be a finite number from 0 to 2.");

            ResolvedConfig shared = Resolve(modelOverride: model);
            string normalized = NormalizeBaseUrl(baseUrl: baseUrl);
            bool sameEndpoint = normalized != null &&
                                string.Equals(a: normalized, b: shared.BaseUrl,
                                    comparisonType: StringComparison.OrdinalIgnoreCase);
            string key = !string.IsNullOrWhiteSpace(value: apiKey)
                ? apiKey.Trim()
                : sameEndpoint
                    ? shared.ApiKey
                    : "";
            return new ResolvedConfig(baseUrl: normalized, apiKey: key, model: model?.Trim(),
                streaming: shared.Streaming, nativeTools: shared.NativeTools,
                extraBodyJson: ComposeProviderBody(sharedBody: sameEndpoint ? shared.ExtraBodyJson : "",
                    targetBody: extraBodyJson, targetEffort: reasoningEffort,
                    defaultEffort: defaultReasoningEffort), temperature: temperature);
        }

        /// <summary>
        /// Builds a provider body, later steps overriding earlier ones: <paramref name="sharedBody"/>, then
        /// <paramref name="defaultEffort"/> as <c>reasoning_effort</c>, then the top-level fields of
        /// <paramref name="targetBody"/>, then <paramref name="targetEffort"/>. So a target's own effort wins over its
        /// body, its body over the suite default, and the default over the shared env/file body. Both bodies pass
        /// the live-test safety rules (one JSON object, no CoreAI-owned field, opaque <c>session_id</c>). Returns
        /// compact, key-sorted JSON, or empty when nothing is set.
        /// </summary>
        /// <exception cref="ArgumentException">A body is invalid or an effort is not one of <see cref="ReasoningEfforts"/>.</exception>
        public static string ComposeProviderBody(string sharedBody, string targetBody, string targetEffort,
            string defaultEffort)
        {
            string body = NormalizeSafeExtraBodyJson(json: sharedBody);
            string fallback = NormalizeReasoningEffort(effort: defaultEffort);
            if (fallback.Length > 0)
                body = OpenAiProviderBodyParameters.Set(extraBodyJson: body, key: ReasoningEffortBodyKey,
                    value: fallback);

            string own = NormalizeSafeExtraBodyJson(json: targetBody);
            if (own.Length > 0)
                foreach (JProperty property in JObject.Parse(json: own).Properties())
                    body = OpenAiProviderBodyParameters.Set(extraBodyJson: body, key: property.Name,
                        value: property.Value);

            string effort = NormalizeReasoningEffort(effort: targetEffort);
            if (effort.Length > 0)
                body = OpenAiProviderBodyParameters.Set(extraBodyJson: body, key: ReasoningEffortBodyKey,
                    value: effort);

            return body;
        }

        /// <summary>
        /// Lower-cases and validates an effort; empty means "not set".
        /// </summary>
        /// <exception cref="ArgumentException">Not one of <see cref="ReasoningEfforts"/>.</exception>
        public static string NormalizeReasoningEffort(string effort)
        {
            string trimmed = (effort ?? "").Trim().ToLowerInvariant();
            if (trimmed.Length == 0) return "";

            foreach (string allowed in ReasoningEfforts)
                if (trimmed == allowed)
                    return trimmed;

            throw new ArgumentException(
                message:
                $"Reasoning effort '{effort.Trim()}' must be one of {string.Join(separator: ", ", values: ReasoningEfforts)}.");
        }

        /// <summary>The validated <see cref="EnvBenchmarkReasoningEffort"/> value, or empty when unset.</summary>
        /// <exception cref="ArgumentException">The env value is not one of <see cref="ReasoningEfforts"/>.</exception>
        public static string ResolveBenchmarkReasoningEffortDefault()
        {
            try
            {
                return NormalizeReasoningEffort(effort: GetEnv(name: EnvBenchmarkReasoningEffort));
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException(message: $"{EnvBenchmarkReasoningEffort}: {ex.Message}");
            }
        }

        /// <summary>
        /// <paramref name="config"/> with <paramref name="defaultEffort"/> applied as <c>reasoning_effort</c> (it
        /// overrides an effort in the env/file body, like it does for a benchmark target). Unchanged when empty.
        /// </summary>
        public static ResolvedConfig WithReasoningEffortDefault(ResolvedConfig config, string defaultEffort)
        {
            if (config == null || string.IsNullOrWhiteSpace(value: defaultEffort)) return config;

            return config.WithExtraBody(extraBodyJson: ComposeProviderBody(sharedBody: config.ExtraBodyJson,
                targetBody: null, targetEffort: null, defaultEffort: defaultEffort));
        }

        /// <summary>
        /// Prompt-cache verification incurs real provider requests and therefore runs only after an explicit
        /// <c>COREAI_TEST_PROMPT_CACHE=true</c> opt-in.
        /// </summary>
        public static bool IsPromptCacheProbeEnabled()
        {
            return ParseBool(value: GetEnv(name: EnvPromptCacheProbe), fallback: false);
        }

        /// <summary>
        /// Builds the developer-facing reason a live test was ignored, naming the exact env vars / file to set.
        /// </summary>
        public static string BuildIgnoreReason(ResolvedConfig config = null)
        {
            config ??= Resolve();
            string missing = string.IsNullOrWhiteSpace(value: config.BaseUrl)
                ? string.IsNullOrWhiteSpace(value: config.Model) ? "base URL and model" : "base URL"
                : "model";

            return
                $"LIVE PlayMode suite is not configured (missing {missing}). " +
                $"Point it at an OpenAI-compatible provider by setting env vars " +
                $"{EnvBaseUrl} + {EnvModel} (and {EnvApiKey} if the provider needs a key), " +
                $"or create a gitignored '{LocalConfigFileName}' at the project root " +
                $"(see Assets/CoreAiUnity/Docs/RUNNING_LIVE_TESTS.md). " +
                $"Optional fields: {EnvStreaming}, {EnvNativeTools}, {EnvExtraBodyJson}. " +
                "Or select an HTTP backend with a model in the project's CoreAISettings asset " +
                "(Resources/CoreAISettings): the live suite follows that asset's base URL and model.";
        }

        // ---------------------------------------------------------------------
        // Backwards-compatible helpers (existing callers keep working unchanged)
        // ---------------------------------------------------------------------

        /// <summary>Legacy entry point: resolved base URL or <c>null</c> when unconfigured.</summary>
        public static string ResolveBaseUrl()
        {
            return Resolve().BaseUrl;
        }

        /// <summary>Legacy entry point: resolved model id or <c>null</c> when unconfigured.</summary>
        public static string ResolveModelId()
        {
            return Resolve().Model;
        }

        // ---------------------------------------------------------------------
        // Internals
        // ---------------------------------------------------------------------

        private static CoreAISettingsAsset LoadProjectSettings()
        {
            return Resources.Load<CoreAISettingsAsset>(path: "CoreAISettings");
        }

        /// <summary>
        /// The project asset contributes base URL + model only when it drives an HTTP backend with a
        /// model of its own; a local-model or offline asset contributes nothing, so env/file keep working.
        /// </summary>
        private static ProjectAssetConfig LoadProjectAssetConfig()
        {
            CoreAISettingsAsset settings;
            try
            {
                settings = ProjectSettingsProvider?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    message: $"[PlayModeOpenAiTestConfig] project CoreAISettings asset unavailable: {ex.Message}");
                return null;
            }

            if (settings == null || !settings.UseHttpApi) return null;

            string model = settings.ModelName;
            if (string.IsNullOrWhiteSpace(value: model)) return null;

            return new ProjectAssetConfig
            {
                BaseUrl = settings.ApiBaseUrl,
                Model = model.Trim()
            };
        }

        private static bool ProjectDefaultsEnabled()
        {
            string e = GetEnv(name: EnvUseProjectDefaults);
            if (!string.IsNullOrWhiteSpace(value: e)) return ParseBool(value: e, fallback: UseProjectDefaults);

            return UseProjectDefaults;
        }

        private static string GetEnv(string name)
        {
            string v = Environment.GetEnvironmentVariable(variable: name);
            return string.IsNullOrWhiteSpace(value: v) ? null : v.Trim();
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null) return null;

            foreach (string v in values)
                if (!string.IsNullOrWhiteSpace(value: v))
                    return v.Trim();

            return null;
        }

        private static string NormalizeBaseUrl(string baseUrl)
        {
            return string.IsNullOrWhiteSpace(value: baseUrl) ? null : baseUrl.Trim().TrimEnd(trimChar: '/');
        }

        private static bool ResolveBool(string envValue, bool? fileValue, bool fallback)
        {
            if (!string.IsNullOrWhiteSpace(value: envValue)) return ParseBool(value: envValue, fallback: fallback);

            return fileValue ?? fallback;
        }

        private static bool ParseBool(string value, bool fallback)
        {
            if (string.IsNullOrWhiteSpace(value: value)) return fallback;

            switch (value.Trim().ToLowerInvariant())
            {
                case "1":
                case "true":
                case "yes":
                case "on":
                case "enabled":
                    return true;
                case "0":
                case "false":
                case "no":
                case "off":
                case "disabled":
                    return false;
                default:
                    return fallback;
            }
        }

        /// <summary>Resolves the local config file path: explicit env override, else project root.</summary>
        public static string ResolveLocalConfigPath()
        {
            string explicitPath = GetEnv(name: EnvLocalConfigPath);
            if (!string.IsNullOrWhiteSpace(value: explicitPath)) return explicitPath;

            // Application.dataPath ends with "/Assets"; the project root is its parent.
            string dataPath = Application.dataPath;
            string projectRoot = string.IsNullOrEmpty(value: dataPath)
                ? Directory.GetCurrentDirectory()
                : Directory.GetParent(path: dataPath)?.FullName ?? Directory.GetCurrentDirectory();

            return Path.Combine(path1: projectRoot, path2: LocalConfigFileName);
        }

        private static LocalFileConfig LoadLocalFile()
        {
            try
            {
                string path = ResolveLocalConfigPath();
                if (string.IsNullOrWhiteSpace(value: path) || !File.Exists(path: path)) return null;

                string json = File.ReadAllText(path: path);
                if (string.IsNullOrWhiteSpace(value: json)) return null;

                return ParseLocalFileJson(json: json);
            }
            catch (Exception)
            {
                Debug.LogWarning(
                    message: $"[PlayModeOpenAiTestConfig] '{LocalConfigFileName}' is unreadable or invalid. " +
                             "No API key or provider-body value was logged; see RUNNING_LIVE_TESTS.md for the schema.");
                return null;
            }
        }

        private static LocalFileConfig ParseLocalFileJson(string json)
        {
            JsonLoadSettings loadSettings = new()
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                CommentHandling = CommentHandling.Ignore,
                LineInfoHandling = LineInfoHandling.Ignore
            };
            JObject root = JObject.Parse(json: json, settings: loadSettings);
            return new LocalFileConfig
            {
                BaseUrl = ReadString(root: root, "baseUrl", "base_url", "BaseUrl"),
                ApiKey = ReadString(root: root, "apiKey", "api_key", "ApiKey"),
                Model = ReadString(root: root, "model", "Model"),
                Streaming = ReadBool(root: root, "streaming", "Streaming"),
                NativeTools = ReadBool(root: root, "nativeTools", "native_tools", "NativeTools"),
                ExtraBodyJson = ReadExtraBodyJson(root: root)
            };
        }

        internal static ResolvedConfig ResolveLocalJsonForTests(string json)
        {
            LocalFileConfig file = ParseLocalFileJson(json: json);
            return new ResolvedConfig(
                baseUrl: NormalizeBaseUrl(baseUrl: file.BaseUrl),
                apiKey: file.ApiKey ?? "",
                model: file.Model?.Trim(),
                streaming: file.Streaming ?? true,
                nativeTools: file.NativeTools ?? true,
                extraBodyJson: NormalizeSafeExtraBodyJson(json: file.ExtraBodyJson));
        }

        private static string ReadExtraBodyJson(JObject root)
        {
            JToken structured = root[propertyName: "extraBody"] ??
                                root[propertyName: "extra_body"] ?? root[propertyName: "ExtraBody"];
            if (structured != null && structured.Type != JTokenType.Null)
            {
                if (structured.Type != JTokenType.Object)
                    throw new ArgumentException(message: "Live-test extraBody must be a JSON object.");

                return structured.ToString(formatting: Formatting.None);
            }

            return ReadString(root: root, "extraBodyJson", "extra_body_json", "ExtraBodyJson");
        }

        private static string NormalizeSafeExtraBodyJson(string json)
        {
            if (string.IsNullOrWhiteSpace(value: json)) return "";

            string normalized = OpenAiProviderBodyParameters.NormalizeRawJson(extraBodyJson: json);
            JObject root = JObject.Parse(json: normalized);
            foreach (JProperty property in root.Properties())
                if (OpenAiProviderBodyParameters.IsReserved(key: property.Name))
                    throw new ArgumentException(
                        message: $"Live-test provider body key '{property.Name}' is controlled by CoreAI.");

            ValidateOpaqueRoutingId(sessionId: root[propertyName: "session_id"]);
            return normalized;
        }

        private static void ValidateOpaqueRoutingId(JToken sessionId)
        {
            if (sessionId == null || sessionId.Type == JTokenType.Null) return;

            if (sessionId.Type != JTokenType.String)
                throw new ArgumentException(
                    message: "Live-test session_id must be an opaque application/cohort string.");

            string value = sessionId.Value<string>() ?? "";
            string lower = value.ToLowerInvariant();
            bool looksPersonal = value.IndexOf(value: '@') >= 0 ||
                                 Guid.TryParse(input: value, result: out _) ||
                                 lower.Contains(value: "student") ||
                                 lower.Contains(value: "learner") ||
                                 lower.Contains(value: "userid") ||
                                 lower.Contains(value: "user_id") ||
                                 lower.Contains(value: "email");
            if (string.IsNullOrWhiteSpace(value: value) || value.Length > 128 || looksPersonal)
                throw new ArgumentException(
                    message:
                    "Live-test session_id must identify an opaque application/agent cohort, never a student, user, " +
                    "email, GUID, or other PII-derived value.");
        }

        private static string ReadString(JObject root, params string[] keys)
        {
            foreach (string key in keys)
            {
                JToken token = root[propertyName: key];
                if (token != null && token.Type != JTokenType.Null)
                {
                    string v = token.ToString();
                    if (!string.IsNullOrWhiteSpace(value: v)) return v.Trim();
                }
            }

            return null;
        }

        private static bool? ReadBool(JObject root, params string[] keys)
        {
            foreach (string key in keys)
            {
                JToken token = root[propertyName: key];
                if (token == null || token.Type == JTokenType.Null) continue;

                if (token.Type == JTokenType.Boolean) return token.Value<bool>();

                bool parsed = ParseBool(value: token.ToString(), fallback: false);
                return parsed;
            }

            return null;
        }

        private sealed class LocalFileConfig
        {
            public string BaseUrl;
            public string ApiKey;
            public string Model;
            public bool? Streaming;
            public bool? NativeTools;
            public string ExtraBodyJson;
        }
    }

    public sealed class PlayModeOpenAiTestConfigOfflineTests
    {
        [Test]
        public void LocalConfig_MapsNestedProviderBodyAndOpaqueCohort()
        {
            const string json = @"{
                'baseUrl':'https://openrouter.ai/api/v1/',
                'apiKey':'not-logged',
                'model':'vendor/model',
                'streaming':false,
                'nativeTools':true,
                'extraBody':{
                    'session_id':'coreai-teacher-v3',
                    'provider':{'order':['cloudflare/fp8'],'allow_fallbacks':false}
                }
            }";

            PlayModeOpenAiTestConfig.ResolvedConfig config =
                PlayModeOpenAiTestConfig.ResolveLocalJsonForTests(json: json);

            Assert.AreEqual(expected: "https://openrouter.ai/api/v1", actual: config.BaseUrl);
            Assert.AreEqual(expected: "vendor/model", actual: config.Model);
            Assert.IsFalse(condition: config.Streaming);
            JObject body = JObject.Parse(json: config.ExtraBodyJson);
            Assert.AreEqual(expected: "coreai-teacher-v3", actual: body[propertyName: "session_id"]?.Value<string>());
            Assert.AreEqual(expected: "cloudflare/fp8",
                actual: body[propertyName: "provider"]?["order"]?[0]?.Value<string>());
            Assert.AreEqual(expected: false,
                actual: body[propertyName: "provider"]?["allow_fallbacks"]?.Value<bool>());
        }

        [TestCase(arg: "student-123")]
        [TestCase(arg: "learner@example.org")]
        [TestCase(arg: "01234567-89ab-cdef-0123-456789abcdef")]
        public void LocalConfig_PersonalSessionId_IsRejectedWithoutEchoingIt(string personalId)
        {
            string json = "{'baseUrl':'https://example.test/v1','model':'m','extraBody':{'session_id':" +
                          JsonConvert.SerializeObject(value: personalId) + "}}";

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                PlayModeOpenAiTestConfig.ResolveLocalJsonForTests(json: json));

            StringAssert.Contains(expected: "never a student", actual: ex.Message);
            StringAssert.DoesNotContain(expected: personalId, actual: ex.ToString());
        }

        [Test]
        public void LocalConfig_ReservedProviderBodyKey_IsRejected()
        {
            const string json = "{'baseUrl':'https://example.test/v1','model':'m','extraBody':{'messages':[]}}";
            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                PlayModeOpenAiTestConfig.ResolveLocalJsonForTests(json: json));
            StringAssert.Contains(expected: "messages", actual: ex.Message);
        }
    }
}
