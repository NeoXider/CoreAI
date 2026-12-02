using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using AgentChatMessage = CoreAI.Ai.ChatMessage;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json.Linq;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
using LLMUnity;
#endif
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Attaches an <see cref="IAgentMemoryStore"/> to a factory-built live client so the built-in
    /// <c>memory</c> tool binds instead of being advertised in the system prompt and then stripped.
    /// </summary>
    public static class LlmClientTestHelpers
    {
        /// <summary>
        /// Rebuilds the handle's client with <paramref name="memoryStore"/> through the same construction the
        /// factory used (same HTTP/behavior settings, same native-tools decorator). The Offline stub binds no
        /// tools and is returned unchanged. A live backend without a rebuild path throws instead of silently
        /// handing back the store-less client.
        /// </summary>
        public static ILlmClient WrapWithMemoryStore(this PlayModeProductionLikeLlmHandle handle,
            IAgentMemoryStore memoryStore)
        {
            if (handle == null) throw new ArgumentNullException(paramName: nameof(handle));

            if (memoryStore == null) throw new ArgumentNullException(paramName: nameof(memoryStore));

            // WHY: the previous body re-created the client under `#if COREAI_LLM && !UNITY_WEBGL` with
            // CoreAISettingsAsset.Instance. On an Editor whose active build target is WebGL it collapsed to
            // `return handle.Client`, so every live suite ran with an unbound `memory` tool ("'memory' tool
            // requested ... but IAgentMemoryStore is null") while the prompt still listed it; on other
            // targets it dropped the resolved streaming/roundtrip settings and the non-native-tools decorator.
            if (handle.RebuildWithMemoryStore != null) return handle.RebuildWithMemoryStore(arg: memoryStore);

            if (handle.ResolvedBackend == PlayModeProductionLikeLlmBackend.Offline) return handle.Client;

            throw new InvalidOperationException(
                message:
                $"PlayModeProductionLikeLlmHandle for backend '{handle.ResolvedBackend}' has no memory-store " +
                "rebuild path; the factory must supply one, otherwise the role's 'memory' tool is advertised " +
                "but never bound.");
        }
    }

    /// <summary>
    /// In-memory store for tests.
    /// </summary>
    public sealed class InMemoryStore : IAgentMemoryStore
    {
        public readonly Dictionary<string, AgentMemoryState> States = new();
        public readonly Dictionary<string, List<AgentChatMessage>> ChatHistories = new();

        public bool TryLoad(string roleId, out AgentMemoryState state)
        {
            return States.TryGetValue(key: roleId, value: out state);
        }

        public void Save(string roleId, AgentMemoryState state)
        {
            States[key: roleId] = state;
        }

        public void Clear(string roleId)
        {
            States.Remove(key: roleId);
            ChatHistories.Remove(key: roleId);
        }

        public void ClearChatHistory(string roleId)
        {
        }

        public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
        {
            if (!ChatHistories.TryGetValue(key: roleId, value: out List<AgentChatMessage> list))
            {
                list = new List<AgentChatMessage>();
                ChatHistories[key: roleId] = list;
            }

            list.Add(item: new AgentChatMessage(role: role, content: content ?? ""));
        }

        public AgentChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
        {
            if (!ChatHistories.TryGetValue(key: roleId, value: out List<AgentChatMessage> list))
                return Array.Empty<AgentChatMessage>();

            if (maxMessages <= 0) return list.ToArray();

            int count = Math.Min(val1: maxMessages, val2: list.Count);
            return list.Skip(count: list.Count - count).ToArray();
        }
    }

    /// <summary>
    ///     Play Mode     (. <see cref="PlayModeProductionLikeLlmFactory.TryCreate"/>).
    ///  : <c>COREAI_PLAYMODE_LLM_BACKEND</c> = <c>auto</c> | <c>http</c> | <c>llmunity</c> | <c>offline</c> (  = auto  CoreAISettingsAsset).
    /// : 1) CoreAISettingsAsset  2) Env var  3) Auto fallback.
    /// </summary>
    public enum PlayModeProductionLikeLlmBackend
    {
        /// <summary> CoreAISettingsAsset.BackendType.  Auto: LLMUnity  HTTP API  Offline.</summary>
        FromSettings = -1,

        /// <summary> <see cref="CoreAI.Composition.CoreAILifetimeScope"/>: LLMUnity  HTTP API  Offline.</summary>
        Auto = 0,

        /// <summary> HTTP (LM Studio  ..).</summary>
        OpenAiCompatibleHttp = 1,

        /// <summary>  LLMUnity ( LLM+LLMAgent).</summary>
        LlmUnity = 2,

        /// <summary>      LLM.</summary>
        Offline = 3
    }

    /// <summary>
    /// <see cref="ILlmClient"/>    (HTTP  LLMUnity).        Unity.
    /// </summary>
    public sealed class PlayModeProductionLikeLlmHandle : IDisposable
    {
        public ILlmClient Client { get; }
        public PlayModeProductionLikeLlmBackend ResolvedBackend { get; }

        /// <summary>
        /// The resolved live-test configuration for the HTTP path (base URL / model / streaming / native-tools),
        /// or <c>null</c> when the backend was not driven by the unified config surface.
        /// </summary>
        public PlayModeOpenAiTestConfig.ResolvedConfig ResolvedConfig { get; }

        /// <summary>The explicit HTTP temperature; null leaves sampling to the provider/model.</summary>
        public float? Temperature
        {
            get
            {
                if (_openAiSettings == null)
                    return ResolvedBackend == PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp &&
                           _coreAiSettings != null && _coreAiSettings.OverrideTemperature
                        ? _coreAiSettings.Temperature
                        : null;

                if (_openAiSettings.TemperatureOverride.HasValue) return _openAiSettings.TemperatureOverride;

                JToken raw = string.IsNullOrWhiteSpace(value: _openAiSettings.ExtraBodyJson)
                    ? null
                    : JObject.Parse(json: _openAiSettings.ExtraBodyJson)[propertyName: "temperature"];
                return raw != null && (raw.Type == JTokenType.Float || raw.Type == JTokenType.Integer)
                    ? raw.Value<float>()
                    : null;
            }
        }

        /// <summary>
        /// Re-creates <see cref="Client"/> with a memory store using the exact settings and decorators the
        /// factory applied; <c>null</c> only for the Offline stub, which binds no tools.
        /// </summary>
        internal Func<IAgentMemoryStore, ILlmClient> RebuildWithMemoryStore { get; }

        internal readonly OpenAiHttpLlmSettings _openAiSettings;
        internal readonly CoreAISettingsAsset _coreAiSettings;
        private readonly GameObject _llmUnityHarnessRoot;

        // True when _coreAiSettings was created by the factory (env/file path) rather than being
        // the shared CoreAISettingsAsset.Instance; only owned assets are destroyed on Dispose.
        private readonly bool _ownsCoreAiSettings;

        internal PlayModeProductionLikeLlmHandle(
            ILlmClient client,
            PlayModeProductionLikeLlmBackend resolvedBackend,
            OpenAiHttpLlmSettings openAiSettings = null,
            CoreAISettingsAsset coreAiSettings = null,
            GameObject llmUnityHarnessRoot = null,
            bool ownsCoreAiSettings = false,
            PlayModeOpenAiTestConfig.ResolvedConfig resolvedConfig = null,
            Func<IAgentMemoryStore, ILlmClient> rebuildWithMemoryStore = null)
        {
            Client = client;
            ResolvedBackend = resolvedBackend;
            _openAiSettings = openAiSettings;
            _coreAiSettings = coreAiSettings;
            _llmUnityHarnessRoot = llmUnityHarnessRoot;
            _ownsCoreAiSettings = ownsCoreAiSettings;
            ResolvedConfig = resolvedConfig;
            RebuildWithMemoryStore = rebuildWithMemoryStore;
        }

        public void Dispose()
        {
            if (_llmUnityHarnessRoot != null)
            {
                // Manually stop LLM and clean up LLMAgent to prevent C++ thread locks/memory leaks during rapid test teardowns
                // 1. First cancel any active background generations to prevent C++ thread deadlocks
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
                LLMAgent agent = _llmUnityHarnessRoot.GetComponent<LLMAgent>();
                if (agent != null)
                {
                    agent.CancelRequests();
                }

                // 2. Shut down the server immediately
                LLM llm = _llmUnityHarnessRoot.GetComponent<LLM>();
                if (llm != null)
                {
                    llm.Destroy();
                }
#endif

#if UNITY_EDITOR
                if (!EditorApplication.isPlaying)
                    UnityEngine.Object.DestroyImmediate(obj: _llmUnityHarnessRoot);
                else
#endif
                    UnityEngine.Object.DestroyImmediate(obj: _llmUnityHarnessRoot);
            }

            if (_openAiSettings != null)
            {
#if UNITY_EDITOR
                if (!EditorApplication.isPlaying)
                    UnityEngine.Object.DestroyImmediate(obj: _openAiSettings);
                else
#endif
                    UnityEngine.Object.DestroyImmediate(obj: _openAiSettings);
            }

            // Destroy only factory-created settings; never the shared CoreAISettingsAsset.Instance.
            if (_ownsCoreAiSettings && _coreAiSettings != null)
                UnityEngine.Object.DestroyImmediate(obj: _coreAiSettings);
        }
    }

    /// <summary>
    ///    - <see cref="ILlmClient"/>  Play Mode:
    ///  <see cref="CoreAISettingsAsset"/>        .
    /// : 1) CoreAISettingsAsset  2) Env var  3) Auto fallback.
    /// </summary>
    public static partial class PlayModeProductionLikeLlmFactory
    {
        private const string EnvBackend = "COREAI_PLAYMODE_LLM_BACKEND";

        /// <summary>
        ///  : CoreAISettingsAsset  Env var  Auto.
        ///  <paramref name="explicitPreference"/>     .
        /// </summary>
        public static PlayModeProductionLikeLlmBackend ResolvePreference(
            PlayModeProductionLikeLlmBackend? explicitPreference)
        {
            if (explicitPreference.HasValue &&
                explicitPreference.Value != PlayModeProductionLikeLlmBackend.FromSettings)
                return explicitPreference.Value;

            // 1.  CoreAISettingsAsset
            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            if (settings != null)
                switch (settings.BackendType)
                {
                    case LlmBackendType.LlmUnity:
                        return PlayModeProductionLikeLlmBackend.LlmUnity;
                    case LlmBackendType.OpenAiHttp:
                        return PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp;
                    case LlmBackendType.Offline:
                        return PlayModeProductionLikeLlmBackend.Offline;
                    case LlmBackendType.Auto:
                        return PlayModeProductionLikeLlmBackend.Auto;
                }

            // 2. Env var
            return ParseEnvBackend();
        }

        public static PlayModeProductionLikeLlmBackend ParseEnvBackend()
        {
            string v = Environment.GetEnvironmentVariable(variable: EnvBackend);
            if (string.IsNullOrWhiteSpace(value: v)) return PlayModeProductionLikeLlmBackend.Auto;

            switch (v.Trim().ToLowerInvariant())
            {
                case "http":
                case "openai":
                case "openai_http":
                case "openai-http":
                    return PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp;
                case "llmunity":
                case "llm_unity":
                case "local":
                case "gguf":
                    return PlayModeProductionLikeLlmBackend.LlmUnity;
                case "offline":
                case "no_llm":
                case "stub":
                    return PlayModeProductionLikeLlmBackend.Offline;
                case "auto":
                default:
                    return PlayModeProductionLikeLlmBackend.Auto;
            }
        }

        /// <summary>
        ///   .  <see cref="PlayModeProductionLikeLlmBackend.LlmUnity"/>   <see cref="EnsureLlmUnityModelReady"/>  .
        /// </summary>
        public static bool TryCreate(
            PlayModeProductionLikeLlmBackend? explicitPreference,
            float? openAiTemperature,
            int openAiTimeoutSeconds,
            out PlayModeProductionLikeLlmHandle handle,
            out string ignoreReason,
            bool allowOfflineFallback = false)
        {
            return TryCreate(explicitPreference: explicitPreference, openAiTemperature: openAiTemperature,
                openAiTimeoutSeconds: openAiTimeoutSeconds, modelOverride: null, handle: out handle,
                ignoreReason: out ignoreReason, allowOfflineFallback: allowOfflineFallback);
        }

        /// <summary>
        ///   ,    per-test model override ( vision-).
        ///  <paramref name="modelOverride"/>      OpenAI-compatible HTTP.
        /// WHY: <paramref name="allowOfflineFallback"/> gates the Auto/FromSettings Offline fallback. LLM-verification
        /// tests leave it false so an unconfigured backend returns false + ignoreReason (caller Assert.Ignore),
        /// instead of silently passing against the Offline stub.
        /// </summary>
        public static bool TryCreate(
            PlayModeProductionLikeLlmBackend? explicitPreference,
            float? openAiTemperature,
            int openAiTimeoutSeconds,
            string modelOverride,
            out PlayModeProductionLikeLlmHandle handle,
            out string ignoreReason,
            bool allowOfflineFallback = false)
        {
            handle = null;
            ignoreReason = null;
            PlayModeProductionLikeLlmBackend pref = ResolvePreference(explicitPreference: explicitPreference);

            //    CoreAISettingsAsset
            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;

            switch (pref)
            {
                case PlayModeProductionLikeLlmBackend.FromSettings:
                case PlayModeProductionLikeLlmBackend.Auto:
                    // Auto:   CoreAISettingsAsset.AutoPriority
                    bool httpFirst = settings != null && settings.AutoPriority == LlmAutoPriority.HttpFirst;

                    if (httpFirst)
                    {
                        // HTTP API  LLMUnity  Offline
                        if (TryCreateOpenAi(settings: settings, temperature: openAiTemperature,
                                timeoutSeconds: openAiTimeoutSeconds, modelOverride: modelOverride,
                                handle: out handle, ignoreReason: out _))
                            return true;

                        if (TryCreateLlmUnity(settings: settings, temperature: openAiTemperature,
                                timeoutSeconds: openAiTimeoutSeconds, handle: out handle, ignoreReason: out _))
                            return true;
                    }
                    else
                    {
                        // LLMUnity  HTTP API  Offline ( )
                        if (TryCreateLlmUnity(settings: settings, temperature: openAiTemperature,
                                timeoutSeconds: openAiTimeoutSeconds, handle: out handle, ignoreReason: out _))
                            return true;

                        if (TryCreateOpenAi(settings: settings, temperature: openAiTemperature,
                                timeoutSeconds: openAiTimeoutSeconds, modelOverride: modelOverride,
                                handle: out handle, ignoreReason: out _))
                            return true;
                    }

                    // No live backend resolved. Only fall back to the Offline stub when the caller opted in;
                    // otherwise fail with a clear reason so LLM-verification tests Assert.Ignore instead of
                    // passing against the stub (green-by-fake-pass).
                    if (allowOfflineFallback)
                    {
                        handle = new PlayModeProductionLikeLlmHandle(
                            client: new OfflineLlmClient(settings: settings),
                            resolvedBackend: PlayModeProductionLikeLlmBackend.Offline,
                            coreAiSettings: settings);
                        ignoreReason = null;
                        return true;
                    }

                    ignoreReason =
                        "No live LLM backend resolved for Auto/FromSettings (HTTP and LLMUnity both unavailable). " +
                        "Configure a backend via CoreAISettingsAsset, COREAI_PLAYMODE_LLM_BACKEND, or " +
                        "COREAI_TEST_BASE_URL/COREAI_TEST_MODEL, or pass allowOfflineFallback: true to opt into the Offline stub.";
                    return false;

                case PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp:
                    return TryCreateOpenAi(settings: settings, temperature: openAiTemperature,
                        timeoutSeconds: openAiTimeoutSeconds, modelOverride: modelOverride,
                        handle: out handle, ignoreReason: out ignoreReason);

                case PlayModeProductionLikeLlmBackend.LlmUnity:
                    return TryCreateLlmUnity(settings: settings, temperature: openAiTemperature,
                        timeoutSeconds: openAiTimeoutSeconds, handle: out handle,
                        ignoreReason: out ignoreReason);

                case PlayModeProductionLikeLlmBackend.Offline:
                    handle = new PlayModeProductionLikeLlmHandle(
                        client: new OfflineLlmClient(settings: settings),
                        resolvedBackend: PlayModeProductionLikeLlmBackend.Offline,
                        coreAiSettings: settings);
                    ignoreReason = null;
                    return true;

                default:
                    ignoreReason = " PlayModeProductionLikeLlmBackend.";
                    return false;
            }
        }

        /// <summary>
        /// Builds an HTTP client for one explicit OpenAI-compatible endpoint (a target of a multi-target
        /// benchmark run) through the same construction as the env/file path. Streaming and native tools follow
        /// the usual configuration; see <see cref="PlayModeOpenAiTestConfig.ResolveForEndpoint"/> for the key and
        /// <see cref="PlayModeOpenAiTestConfig.ComposeProviderBody"/> for how <paramref name="extraBodyJson"/>,
        /// <paramref name="reasoningEffort"/> and <paramref name="defaultReasoningEffort"/> form the request body.
        /// A null temperature sends no explicit client sampling override.
        /// </summary>
        /// <exception cref="ArgumentException">The target body or an effort is invalid.</exception>
        public static bool TryCreateForEndpoint(
            string baseUrl,
            string model,
            string apiKey,
            float? temperature,
            int timeoutSeconds,
            out PlayModeProductionLikeLlmHandle handle,
            out string ignoreReason,
            string extraBodyJson = null,
            string reasoningEffort = null,
            string defaultReasoningEffort = null)
        {
            handle = null;
#if !COREAI_LLM
            ignoreReason = "COREAI_LLM is not set: HTTP LLM clients are excluded from the build.";
            return false;
#else
            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.ResolveForEndpoint(
                baseUrl: baseUrl,
                model: model, apiKey: apiKey, extraBodyJson: extraBodyJson, reasoningEffort: reasoningEffort,
                defaultReasoningEffort: defaultReasoningEffort, temperature: temperature);
            if (!config.IsComplete)
            {
                ignoreReason = $"Endpoint target '{model}' needs both a base URL and a model id.";
                return false;
            }

            handle = CreateOpenAiHandle(config: config, temperature: config.Temperature,
                timeoutSeconds: timeoutSeconds);
            ignoreReason = null;
            return true;
#endif
        }

        private static bool TryCreateOpenAi(
            CoreAISettingsAsset settings,
            float? temperature,
            int timeoutSeconds,
            string modelOverride,
            out PlayModeProductionLikeLlmHandle handle,
            out string ignoreReason)
        {
            handle = null;
#if !COREAI_LLM
            ignoreReason = "COREAI_LLM is not set: HTTP LLM clients are excluded from the build.";
            return false;
#else
            // Unified resolution surface: env vars > project CoreAISettings asset (base URL + model) >
            // gitignored local file > project defaults (opt-in). The asset branch below only remains for
            // an asset that drives HTTP without a model of its own (server-managed choice).
            PlayModeOpenAiTestConfig.ResolvedConfig config =
                PlayModeOpenAiTestConfig.Resolve(modelOverride: modelOverride);
            string benchmarkEffort = PlayModeOpenAiTestConfig.ResolveBenchmarkReasoningEffortDefault();

            // 1) Explicit env/file configuration wins (and is the only place streaming/native-tools toggles live).
            if (config.IsComplete)
            {
                // WHY: the single-model benchmark builds its client here; the benchmark-wide effort applies to it
                // exactly as to a multi-target run's targets.
                config = PlayModeOpenAiTestConfig.WithReasoningEffortDefault(config: config,
                    defaultEffort: benchmarkEffort);
                handle = CreateOpenAiHandle(config: config, temperature: temperature, timeoutSeconds: timeoutSeconds);
                ignoreReason = null;
                return true;
            }

            // 2) Auto-detect: a fully configured CoreAISettingsAsset (HTTP backend) from the project.
            if (settings != null && settings.UseHttpApi && !string.IsNullOrWhiteSpace(value: settings.ApiBaseUrl) &&
                !string.IsNullOrWhiteSpace(value: settings.ModelName))
            {
                if (benchmarkEffort.Length > 0)
                    Debug.LogWarning(
                        message:
                        $"[PlayModeProductionLikeLlmFactory] {PlayModeOpenAiTestConfig.EnvBenchmarkReasoningEffort} " +
                        "is not sent through the project CoreAISettingsAsset backend (that would mutate the shared " +
                        "asset). Set COREAI_TEST_BASE_URL/MODEL or the local config file to apply it.");

                if (modelOverride != null && !string.IsNullOrWhiteSpace(value: modelOverride))
                    // The asset path cannot retarget the model without mutating the shared asset; surface a clear hint.
                    Debug.LogWarning(
                        message: "[PlayModeProductionLikeLlmFactory] modelOverride is ignored when the project " +
                                 "CoreAISettingsAsset drives the HTTP backend. Set COREAI_TEST_BASE_URL/MODEL " +
                                 "(or the local config file) to use per-test model overrides.");

                handle = CreateAssetHttpHandle(settings: settings, temperature: temperature,
                    timeoutSeconds: timeoutSeconds);
                ignoreReason = null;
                return true;
            }

            // 3) Unconfigured: tell the developer exactly what to set.
            ignoreReason = PlayModeOpenAiTestConfig.BuildIgnoreReason(config: config);
            return false;
#endif
        }

#if COREAI_LLM
        /// <summary>
        /// Builds the HTTP handle for a complete env/file configuration. The client comes from a local
        /// factory the handle keeps, so <see cref="LlmClientTestHelpers.WrapWithMemoryStore"/> can rebuild it
        /// with a memory store and the identical settings and decorators.
        /// </summary>
        internal static PlayModeProductionLikeLlmHandle CreateOpenAiHandle(
            PlayModeOpenAiTestConfig.ResolvedConfig config,
            float? temperature,
            int timeoutSeconds)
        {
            if (config == null) throw new ArgumentNullException(paramName: nameof(config));

            if (!config.IsComplete)
                throw new ArgumentException(message: "Base URL and model are required.", paramName: nameof(config));

            OpenAiHttpLlmSettings httpSettings = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            httpSettings.SetRuntimeConfiguration(
                useOpenAiCompatibleHttp: true,
                apiBaseUrl: config.BaseUrl,
                apiKey: config.ApiKey,
                model: config.Model,
                temperature: temperature ?? 0f,
                requestTimeoutSeconds: timeoutSeconds,
                overrideTemperature: temperature.HasValue);
            if (!string.IsNullOrWhiteSpace(value: config.ExtraBodyJson))
            {
                JObject extraBody = JObject.Parse(json: config.ExtraBodyJson);
                foreach (JProperty property in extraBody.Properties())
                    httpSettings.SetProviderBodyParameter(key: property.Name, value: property.Value);
            }

            OpenAiHttpOptions httpOptions = httpSettings.ToOptions();
            httpOptions.ResponseWaitTimeoutSeconds = 180;
            httpSettings.ApplyOptions(options: httpOptions);
            CoreAISettingsAsset behavior =
                BuildBehaviorSettings(enableStreaming: config.Streaming, timeoutSeconds: timeoutSeconds);

            ILlmClient BuildClient(IAgentMemoryStore memoryStore)
            {
                ILlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: httpSettings,
                    settings: behavior,
                    logger: GameLoggerUnscopedFallback.Instance,
                    supportsNativeToolCalling: config.NativeTools,
                    memoryStore: memoryStore);
                // WHY: the executing client carries the channel across memory-store rebuilds.
                return client;
            }

            return new PlayModeProductionLikeLlmHandle(
                client: BuildClient(memoryStore: null),
                resolvedBackend: PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp,
                openAiSettings: httpSettings,
                coreAiSettings: behavior,
                ownsCoreAiSettings: true,
                resolvedConfig: config,
                rebuildWithMemoryStore: BuildClient);
        }

        /// <summary>Builds an isolated asset-backed client with the requested budgets for either HTTP backend.</summary>
        internal static PlayModeProductionLikeLlmHandle CreateAssetHttpHandle(CoreAISettingsAsset settings,
            float? temperature, int timeoutSeconds,
            PlayModeProductionLikeLlmBackend backend = PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp,
            int port = 13333, string model = null, GameObject harnessRoot = null)
        {
            if (settings == null) throw new ArgumentNullException(paramName: nameof(settings));
            CoreAISettingsAsset behavior = UnityEngine.Object.Instantiate(original: settings);
            CoreAISettingsOptions options = behavior.ToOptions();
            options.LlmRequestTimeoutSeconds = Math.Max(val1: 0, val2: timeoutSeconds);
            options.LlmResponseWaitTimeoutSeconds = 180;
            behavior.ApplyOptions(options: options);
            behavior.ConfigureHttpApi(baseUrl: settings.ApiBaseUrl, key: settings.ApiKey, model: settings.ModelName,
                temperature: temperature, timeoutSeconds: Math.Max(val1: 0, val2: timeoutSeconds),
                overrideTemperature: temperature.HasValue);
            bool nativeTools = backend != PlayModeProductionLikeLlmBackend.LlmUnity ||
                               LlmToolChannelResolution.ResolveWithoutProbe(setting: settings.LlmUnityToolChannel,
                                   autoReason: LlmToolChannelResolution.BundledLlamaLibReason).Native;
            IOpenAiHttpSettings httpSettings = backend == PlayModeProductionLikeLlmBackend.LlmUnity
                ? new LlmUnityServerHttpSettings(settings: behavior, port: port, modelName: model ?? settings.ModelName,
                    apiKey: "")
                : null;

            ILlmClient BuildClient(IAgentMemoryStore store)
            {
                return httpSettings == null
                    ? new OpenAiChatLlmClient(settings: behavior, supportsNativeToolCalling: nativeTools,
                        memoryStore: store)
                    : new OpenAiChatLlmClient(settings: httpSettings, coreSettings: behavior,
                        logger: GameLoggerUnscopedFallback.Instance,
                        supportsNativeToolCalling: nativeTools, memoryStore: store);
            }

            return new PlayModeProductionLikeLlmHandle(client: BuildClient(store: null), resolvedBackend: backend,
                coreAiSettings: behavior, llmUnityHarnessRoot: harnessRoot, ownsCoreAiSettings: true,
                rebuildWithMemoryStore: BuildClient);
        }

        /// <summary>
        /// Builds a throwaway <see cref="CoreAISettingsAsset"/> carrying the resolved behavioral flags
        /// (streaming, orchestration timeout). The asset has no public streaming setter, so the serialized
        /// field is set via reflection — a deliberate test-only escape hatch that avoids touching runtime code.
        /// </summary>
        private static CoreAISettingsAsset BuildBehaviorSettings(bool enableStreaming, int timeoutSeconds)
        {
            CoreAISettingsAsset behavior = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            // WHY: Zero disables the total budget; a scenario owns its grading deadline independently.
            behavior.SetOrchestratorTimeoutSeconds(seconds: Math.Max(val1: 0, val2: timeoutSeconds));

            // The tool-call roundtrip cap lives on the SETTINGS the HTTP client reads (SmartToolCallingChatClient
            // resolves _settings.MaxToolCallRoundtrips), NOT on the per-run benchmark settings passed to the
            // orchestrator. Benchmark scenes such as the G6 free-build emit 24+ spawns, well past the default 10,
            // so honor COREAI_BENCHMARK_ROUNDTRIPS here too — otherwise the run is silently capped at 10.
            // Note: this is the GLOBAL fallback. A scenario can additionally set a PER-AGENT override via
            // AgentBuilder.WithMaxToolCallRoundtrips (G6 uses 0 = unlimited), which takes priority over this.
            string roundtripsRaw = Environment.GetEnvironmentVariable(variable: "COREAI_BENCHMARK_ROUNDTRIPS");
            if (!string.IsNullOrWhiteSpace(value: roundtripsRaw)
                && int.TryParse(s: roundtripsRaw, result: out int roundtrips) && roundtrips >= 1)
                behavior.SetMaxToolCallRoundtrips(value: roundtrips);
            else
                // Benchmark default: match GameCreationBenchmarkPlayModeTests.ResolveBenchmarkRoundtrips (40),
                // so a free-build scene is never throttled to the production default of 10 by accident.
                behavior.SetMaxToolCallRoundtrips(value: 40);

            if (!enableStreaming)
            {
                System.Reflection.FieldInfo field = typeof(CoreAISettingsAsset).GetField(
                    name: "enableStreaming",
                    bindingAttr: System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                field?.SetValue(obj: behavior, value: false);
            }

            return behavior;
        }
#endif

        private static bool TryCreateLlmUnity(
            CoreAISettingsAsset settings,
            float? temperature,
            int timeoutSeconds,
            out PlayModeProductionLikeLlmHandle handle,
            out string ignoreReason)
        {
            handle = null;
#if !COREAI_LLM || UNITY_WEBGL || !COREAI_HAS_LLMUNITY
            ignoreReason = "COREAI_LLM is not set, or LLMUnity is unavailable on this platform.";
            return false;
#else
            string agentName = settings?.LlmUnityAgentName;
            string ggufPath = settings?.GgufModelPath;
            int numGpuLayers = settings != null ? settings.NumGPULayers : 99;

            GameObject go =
                PlayModeLlmUnityTestHarness.CreateRuntimeLlmAndAgent(agentName, ggufPath, numGpuLayers, out _,
                    out LLMAgent agent);
            if (go == null || agent == null)
            {
                ignoreReason =
                    "LLMUnity:    LLM+LLMAgent   GGUF.";
                return false;
            }

            //    CoreAISettingsAsset
            LLM llm = go.GetComponent<LLM>();
            if (llm != null && settings != null && settings.LlmUnityDontDestroyOnLoad)
            {
                llm.dontDestroyOnLoad = true;
            }

            int port = settings != null ? settings.LlmUnityServerPort : 13333;
            string model = settings != null && !string.IsNullOrWhiteSpace(settings.ModelName)
                ? settings.ModelName
                : "local";
            handle = CreateAssetHttpHandle(settings, temperature, timeoutSeconds,
                PlayModeProductionLikeLlmBackend.LlmUnity, port, model, go);
            ignoreReason = null;
            return true;
#endif
        }
    }
}
