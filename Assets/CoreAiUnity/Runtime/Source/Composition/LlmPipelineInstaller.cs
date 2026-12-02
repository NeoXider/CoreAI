using System;
using System.IO;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Llm.Gateway;
using CoreAI.Logging;
using CoreAI.Messaging;
using MessagePipe;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
using LLMUnity;
#endif
using UnityEngine;
using VContainer;

namespace CoreAI.Composition
{
    /// <summary>
    /// Registers LLM clients, routing, tool calling, and orchestration services.
    /// </summary>
    public static class LlmPipelineInstaller
    {
        /// <summary>
        /// Registers llm pipeline.
        /// </summary>
        public static void RegisterLlmPipeline(
            this IContainerBuilder builder,
            CoreAISettingsAsset settings,
            LlmRoutingManifest routingManifest)
        {
            RegisterLlmPipelineForPlatform(builder: builder, settings: settings, routingManifest: routingManifest,
                platform: Application.platform);
        }

        internal static void RegisterLlmPipelineForPlatform(
            IContainerBuilder builder,
            CoreAISettingsAsset settings,
            LlmRoutingManifest routingManifest,
            RuntimePlatform platform,
            ILlmEndpointRegistryStore endpointRegistryStore = null)
        {
            float llmTimeout = settings != null ? settings.LlmRequestTimeoutSeconds : 15f;
            ILlmAsyncMarshaler asyncMarshaler = UnityMainThreadLlmAsyncMarshaler.Instance;
            LlmModuleGate.WarnWhenLlmModuleMissing(settings: settings,
                moduleCompiled: LlmModuleGate.IsLlmModuleCompiled,
                logger: GameLoggerUnscopedFallback.Instance);
#if COREAI_LLM
            // WHY: every OpenAI-compatible client built by the static factories (and hot-swapped ones)
            // must back off and time out through the player loop; a Task.Delay is dead on WebGL.
            MeaiOpenAiChatClient.DefaultAsyncMarshaler = asyncMarshaler;
#endif

#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
            if (ShouldRegisterLocalModelProvider(platform))
            {
                builder.Register<ConfigurableLlmAgentProvider>(Lifetime.Singleton).As<ILlmAgentProvider>();
            }
#endif

#if COREAI_LLM
            // WHY: the container picks the constructor with the most parameters, non-public ones included, and the
            // probe's test constructor takes an HTTP seam nothing registers; build it through the public one.
            builder.Register<ILlmEndpointReadinessProbe>(implementationConfiguration: _ =>
                new UnityWebRequestOpenAiReadinessProbe(), lifetime: Lifetime.Singleton);
#endif

            builder.Register(c =>
                {
#if !COREAI_LLM
                // WHY: the probe implementations are stripped with the LLM module; the endpoint
                // factory rejects HTTP/LLMUnity activation before any probe would be consulted.
                ILlmEndpointReadinessProbe readinessProbe = null;
#else
                    ILlmEndpointReadinessProbe readinessProbe = c.Resolve<ILlmEndpointReadinessProbe>();
#endif
                    c.TryResolve(resolved: out IUnityGatewayClientBinding gatewayBinding);
                    LlmClientRegistry reg = new(
                        logger: c.Resolve<IGameLogger>(),
                        settings: settings,
                        memoryStore: c.Resolve<IAgentMemoryStore>(),
                        persistenceStore: endpointRegistryStore ??
                                          (c.TryResolve(resolved: out ILlmEndpointRegistryStore configuredRegistryStore)
                                              ? configuredRegistryStore
                                              : new FileLlmEndpointRegistryStore()),
                        endpointClientFactory: new LlmEndpointClientFactory(
                            settings: settings,
                            logger: c.Resolve<IGameLogger>(),
                            memoryStore: c.Resolve<IAgentMemoryStore>(),
                            readinessProbe: readinessProbe),
                        secretProvider: null,
                        gatewayBinding: gatewayBinding);
                    try
                    {
                        ILlmAgentProvider agentProvider = null;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
                        if (ShouldRegisterLocalModelProvider(platform))
                        {
                            agentProvider = c.Resolve<ILlmAgentProvider>();
                        }
#endif
                        ILlmClient primaryClient = BuildRoutedPrimaryClientForPlatform(
                            settings: settings,
                            logger: c.Resolve<IGameLogger>(),
                            memoryStore: c.Resolve<IAgentMemoryStore>(),
                            agentProvider: agentProvider,
                            log: c.Resolve<ILog>(),
                            platform: platform,
                            gatewayBinding: gatewayBinding);

                        reg.SetLegacyFallback(legacy: primaryClient);
                        reg.ApplyManifest(manifest: routingManifest);
                        return reg;
                    }
                    catch
                    {
                        try
                        {
                            reg.Dispose();
                        }
                        catch
                        {
                        }

                        throw;
                    }
                }, lifetime: Lifetime.Singleton)
                .As<ILlmClientRegistry>()
                .As<ILlmRoutingController>()
                .As<ILlmEndpointRegistry>()
                .AsSelf();

            builder.Register<CoreAiRoutingUiAttachment>(lifetime: Lifetime.Singleton).AsSelf();
            builder.RegisterBuildCallback(container => container.Resolve<CoreAiRoutingUiAttachment>());

            int maxRetries = settings != null ? settings.MaxLlmRequestRetries : 0;
#if !COREAI_LLM
            // WHY: the timeout/streaming-retry decorators are stripped with the LLM module; routing
            // still resolves (to stubs/offline clients), so keep logging + routing only.
            builder.Register<ILlmClient>(c =>
                new LoggingLlmClientDecorator(
                    new RoutingLlmClient(
                        c.Resolve<ILlmClientRegistry>(),
                        c.Resolve<IPublisher<LlmBackendSelected>>(),
                        c.Resolve<IPublisher<LlmRequestStarted>>(),
                        c.Resolve<IPublisher<LlmRequestCompleted>>(),
                        c.Resolve<IPublisher<LlmUsageReported>>()),
                    c.Resolve<ILog>(),
                    llmTimeout,
                    maxRetries,
                    settings == null || settings.LogLlmInput,
                    settings == null || settings.LogLlmOutput,
                    asyncMarshaler), Lifetime.Singleton);
#else
            LlmTransientRetrySettings transientRetrySettings = new();
            builder.RegisterInstance(instance: transientRetrySettings);
            builder.Register<ILlmClient>(c =>
                // WHY: Unity injects its PlayerLoop delay into every retry/timeout decorator so the
                // portable pipeline remains live on WebGL without System.Threading timers.
                new TimeoutLlmClientDecorator(
                    inner: new LoggingLlmClientDecorator(
                        // WHY: One live policy owns both completion paths and suppresses lower-level transient retries.
                        inner: new RetryingStreamingLlmClientDecorator(
                            inner: new RoutingLlmClient(
                                registry: c.Resolve<ILlmClientRegistry>(),
                                backendSelectedPublisher: c.Resolve<IPublisher<LlmBackendSelected>>(),
                                requestStartedPublisher: c.Resolve<IPublisher<LlmRequestStarted>>(),
                                requestCompletedPublisher: c.Resolve<IPublisher<LlmRequestCompleted>>(),
                                usageReportedPublisher: c.Resolve<IPublisher<LlmUsageReported>>()),
                            settings: transientRetrySettings,
                            msg => c.Resolve<ILog>().Warn(message: msg, tag: LogTag.Llm),
                            asyncMarshaler: asyncMarshaler),
                        logger: c.Resolve<ILog>(),
                        requestTimeoutSeconds: llmTimeout,
                        maxHttpRetryAttempts: 0,
                        logPromptContent: settings == null || settings.LogLlmInput,
                        logResponseContent: settings == null || settings.LogLlmOutput,
                        asyncMarshaler: asyncMarshaler),
                    () => settings != null ? settings.LlmRequestTimeoutSeconds : 0f,
                    asyncMarshaler: asyncMarshaler), lifetime: Lifetime.Singleton);
#endif

            int maxConcurrent = settings != null ? settings.MaxConcurrentOrchestrations : 0;
            builder.RegisterInstance(instance: new AiOrchestrationQueueOptions
            {
                MaxConcurrent = maxConcurrent
            });

            bool logMetrics = settings != null && settings.LogOrchestrationMetrics;
            if (logMetrics)
                builder.Register<IAiOrchestrationMetrics>(c =>
                        new LoggingAiOrchestrationMetrics(logger: c.Resolve<IGameLogger>(),
                            settings: c.Resolve<IGameLogSettings>()),
                    lifetime: Lifetime.Singleton);
            else
                // WHY: Record metrics in-memory even without the logging sink, so the Hub's Statistics page can
                // surface live completion/latency/per-role stats. Exposed AsSelf for that concrete resolve.
                // WHY the factory: the type also has a bounded-limits constructor, and VContainer picks the
                // longest one — it then fails resolving its int parameters. CoreAI.Core references nothing,
                // so [Inject] is unavailable there (gate G9); naming the constructor here is the fix.
                builder.Register(_ => new InMemoryAiOrchestrationMetrics(), lifetime: Lifetime.Singleton)
                    .AsImplementedInterfaces()
                    .AsSelf();
        }

        /// <summary>
        /// Builds the primary (legacy-fallback) client exactly as bootstrap does: execution-mode
        /// resolution plus the optional secondary-backend <see cref="FallbackLlmClientDecorator"/>.
        /// Shared by the container registration above and by <see cref="CoreAiBackend"/>'s runtime
        /// backend switching, so a hot-swapped client has identical semantics to a bootstrapped one.
        /// </summary>
        internal static ILlmClient BuildRoutedPrimaryClient(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider,
            ILog log,
            IUnityGatewayClientBinding gatewayBinding = null)
        {
            return BuildRoutedPrimaryClientForPlatform(
                settings: settings,
                logger: logger,
                memoryStore: memoryStore,
                agentProvider: agentProvider,
                log: log,
                platform: Application.platform,
                gatewayBinding: gatewayBinding);
        }

        internal static ILlmClient BuildRoutedPrimaryClientForPlatform(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider,
            ILog log,
            RuntimePlatform platform,
            IUnityGatewayClientBinding gatewayBinding = null)
        {
            ILlmClient primaryClient = ResolveLlmClientForPlatform(
                settings: settings,
                logger: logger,
                memoryStore: memoryStore,
                agentProvider: agentProvider,
                platform: platform,
                gatewayBinding: gatewayBinding);

            IOwnedGatewayClient ownedGateway = primaryClient as IOwnedGatewayClient;

            if (settings != null && settings.HasValidFallbackBackend)
                try
                {
                    ILlmClient secondaryClient = BuildSecondaryHttpClient(settings: settings, memoryStore: memoryStore);
                    primaryClient = new FallbackLlmClientDecorator(primary: primaryClient, secondary: secondaryClient,
                        logger: log);
                }
                catch
                {
                    if (ownedGateway?.OwnsGatewayResources == true) ownedGateway.Dispose();
                    throw;
                }

#if COREAI_LLM
            return ownedGateway?.OwnsGatewayResources == true
                ? new OwnedGatewayClientChain(inner: primaryClient, owned: ownedGateway)
                : primaryClient;
#else
            return primaryClient;
#endif
        }

        /// <summary>
        /// Resolves the global fallback LLM client from the configured execution mode.
        /// </summary>
        internal static ILlmClient ResolveLlmClient(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider)
        {
            return ResolveLlmClientForPlatform(
                settings: settings,
                logger: logger,
                memoryStore: memoryStore,
                agentProvider: agentProvider,
                platform: Application.platform);
        }

        internal static ILlmClient ResolveLlmClientForPlatform(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider,
            RuntimePlatform platform,
            IUnityGatewayClientBinding gatewayBinding = null)
        {
            if (!LocalModelPlatformSupport.IsSupported(platform: platform))
            {
                LlmExecutionMode unsupportedMode =
                    settings != null ? settings.ExecutionMode : LlmExecutionMode.Auto;
                if (IsHttpMode(mode: unsupportedMode))
                    return BuildHttpClient(settings: settings, mode: unsupportedMode, memoryStore: memoryStore,
                        gatewayBinding: gatewayBinding);

                if (unsupportedMode == LlmExecutionMode.Offline) return BuildOfflineClient(settings: settings);

                if (unsupportedMode == LlmExecutionMode.LocalModel)
                    return new UnsupportedLocalModelLlmClient(platform: platform);

                return TryResolveHttpApiClient(settings: settings, mode: LlmExecutionMode.Auto,
                           memoryStore: memoryStore) ??
                       BuildOfflineClient(settings: settings);
            }

#if !COREAI_LLM
            return ResolveClientWithoutLlmModule(settings);
#else
            if (settings != null)
                switch (settings.ExecutionMode)
                {
                    case LlmExecutionMode.ClientOwnedApi:
                    case LlmExecutionMode.ClientLimited:
                    case LlmExecutionMode.ServerManagedApi:
                        return BuildHttpClient(settings: settings, mode: settings.ExecutionMode,
                            memoryStore: memoryStore, gatewayBinding: gatewayBinding);
                    case LlmExecutionMode.Offline:
                        return BuildOfflineClient(settings: settings);
                    case LlmExecutionMode.Auto:
                        return TryResolveAutoClient(settings: settings, logger: logger, memoryStore: memoryStore,
                            agentProvider: agentProvider);
                    case LlmExecutionMode.LocalModel:
                        return ResolveLlmUnityClient(settings: settings, logger: logger, memoryStore: memoryStore,
                            agentProvider: agentProvider);
                }

#if COREAI_HAS_LLMUNITY
            return ResolveLlmUnityClient(settings: settings, logger: logger, memoryStore: memoryStore,
                agentProvider: agentProvider);
#else
            return new StubLlmClient();
#endif
#endif
        }

        /// <summary>
        /// The primary client of a build without <c>COREAI_LLM</c>: the offline client for Offline, and for Auto with
        /// no model (the module would serve the same offline client there); a <see cref="NotConfiguredLlmClient"/>
        /// that names the fix for every mode that needs the module. Compiled in both configurations, so the define-off
        /// branch is testable in a define-on build. A missing asset keeps the legacy stub.
        /// </summary>
        internal static ILlmClient ResolveClientWithoutLlmModule(CoreAISettingsAsset settings)
        {
            if (settings == null) return new StubLlmClient();

            return LlmModuleGate.RequiresLlmModule(settings: settings)
                ? new NotConfiguredLlmClient(mode: settings.ExecutionMode)
                : BuildOfflineClient(settings: settings);
        }

        internal static bool ShouldRegisterLocalModelProvider(RuntimePlatform platform)
        {
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
            return LocalModelPlatformSupport.IsSupported(platform);
#else
            return false;
#endif
        }

        private static ILlmClient TryResolveAutoClient(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider)
        {
#if UNITY_WEBGL
            ILlmClient http = TryResolveHttpApiClient(settings: settings, mode: LlmExecutionMode.Auto,
                memoryStore: memoryStore);
            return http ?? BuildOfflineClient(settings: settings);
#else
            bool httpFirst = settings != null && settings.AutoPriority == LlmAutoPriority.HttpFirst;

            if (httpFirst)
            {
                ILlmClient httpClient = TryResolveHttpApiClient(settings, LlmExecutionMode.Auto, memoryStore);
                if (httpClient != null)
                {
                    return httpClient;
                }

                ILlmClient llmUnityClient = TryResolveLlmUnityClient(settings, logger, memoryStore, agentProvider);
                if (llmUnityClient != null)
                {
                    return llmUnityClient;
                }

                return BuildOfflineClient(settings);
            }
            else
            {
                ILlmClient llmUnityClient = TryResolveLlmUnityClient(settings, logger, memoryStore, agentProvider);
                if (llmUnityClient != null)
                {
                    return llmUnityClient;
                }

                ILlmClient httpClient2 = TryResolveHttpApiClient(settings, LlmExecutionMode.Auto, memoryStore);
                if (httpClient2 != null)
                {
                    return httpClient2;
                }

                return BuildOfflineClient(settings);
            }
#endif
        }

        private static ILlmClient TryResolveHttpApiClient(CoreAISettingsAsset settings, LlmExecutionMode mode,
            IAgentMemoryStore memoryStore = null)
        {
#if !COREAI_LLM
            return settings != null && !string.IsNullOrEmpty(settings.ApiBaseUrl) &&
                   !string.IsNullOrEmpty(settings.ModelName)
                ? new NotConfiguredLlmClient(mode == LlmExecutionMode.Auto ? settings.ExecutionMode : mode)
                : null;
#else
            if (settings != null && !string.IsNullOrEmpty(value: settings.ApiBaseUrl) &&
                !string.IsNullOrEmpty(value: settings.ModelName))
                return BuildHttpClient(settings: settings,
                    mode: mode == LlmExecutionMode.Auto ? settings.ExecutionMode : mode,
                    memoryStore: memoryStore);

            return null;
#endif
        }

        internal static ILlmClient BuildHttpClient(CoreAISettingsAsset settings, LlmExecutionMode mode,
            IAgentMemoryStore memoryStore = null, IUnityGatewayClientBinding gatewayBinding = null)
        {
#if !COREAI_LLM
            return new NotConfiguredLlmClient(mode);
#else
            if (mode == LlmExecutionMode.ServerManagedApi)
            {
                if (gatewayBinding != null)
                    return new ServerManagedLlmClient(
                        settings: new ServerManagedCoreSettingsAdapter(settings: settings),
                        coreSettings: settings, logger: GameLoggerUnscopedFallback.Instance, memoryStore: memoryStore,
                        gatewayBinding: gatewayBinding);
                ILlmClient serverClient = new ServerManagedLlmClient(
                    settings: new ServerManagedCoreSettingsAdapter(settings: settings),
                    coreSettings: settings,
                    logger: GameLoggerUnscopedFallback.Instance,
                    memoryStore: memoryStore);
                return new RefreshOnUnauthorizedDecorator(inner: serverClient);
            }

            ILlmClient client = new OpenAiChatLlmClient(settings: settings, supportsNativeToolCalling: true,
                memoryStore: memoryStore);
            return mode == LlmExecutionMode.ClientLimited
                ? new ClientLimitedLlmClientDecorator(
                    inner: client,
                    maxRequestsPerSession: settings != null ? settings.MaxClientLimitedRequestsPerSession : 0,
                    maxPromptChars: settings != null ? settings.MaxClientLimitedPromptChars : 0)
                : client;
#endif
        }

        /// <summary>
        /// Builds an <see cref="ILlmClient"/> for the secondary (fallback) backend from <see cref="CoreAISettingsAsset"/>.
        /// </summary>
        internal static ILlmClient BuildSecondaryHttpClient(CoreAISettingsAsset settings, IAgentMemoryStore memoryStore)
        {
#if !COREAI_LLM
            // WHY: without the module there is no fallback backend either; a stub here would answer any failover
            // with canned Ok = true text.
            return new NotConfiguredLlmClient(LlmExecutionMode.ClientOwnedApi);
#else
            // WHY: the role's system prompt keeps listing `memory` after a failover; a store-less secondary
            // client would advertise the tool and then strip every call to it without execution.
            return new OpenAiChatLlmClient(settings: new SecondarySettingsAdapter(s: settings),
                coreSettings: settings,
                logger: GameLoggerUnscopedFallback.Instance,
                supportsNativeToolCalling: true,
                memoryStore: memoryStore);
#endif
        }

#if COREAI_LLM
        /// <summary>Adapts the fallback endpoint with its own provider reasoning and body controls.</summary>
        internal sealed class SecondarySettingsAdapter : IOpenAiHttpSettings
        {
            private readonly CoreAISettingsAsset _s;

            public SecondarySettingsAdapter(CoreAISettingsAsset s)
            {
                _s = s;
            }

            public string ApiBaseUrl => _s.SecondaryApiBaseUrl;
            public string ApiKey => _s.SecondaryApiKey;
            public string AuthorizationHeader => "";
            public string Model => _s.SecondaryModelName;
            public float Temperature => _s.Temperature;
            public float? TemperatureOverride => _s.OverrideTemperature ? _s.Temperature : null;
            public int RequestTimeoutSeconds => _s.EffectiveHttpRequestTimeoutSeconds;
            public int MaxTokens => _s.MaxTokens;
            public int? MaxTokensOverride => _s.OverrideMaxTokens ? _s.MaxTokens : null;

            public string ExtraBodyJson => _s.SecondaryExtraBodyJson;
            public LlmReasoningMode ReasoningMode => _s.SecondaryReasoningMode;
            public LlmReasoningEffort ReasoningEffort => _s.SecondaryReasoningEffort;
            public LlmReasoningDialect ReasoningDialect => _s.SecondaryReasoningDialect;
            public int ThinkingBudgetTokens => _s.SecondaryThinkingBudgetTokens;
            public bool LogLlmInput => _s.LogLlmInput;
            public bool LogLlmOutput => _s.LogLlmOutput;
            public bool EnableHttpDebugLogging => _s.EnableHttpDebugLogging;
            public IRequestHeaderProvider? HeaderProvider => null;
        }
#endif

        internal static bool IsHttpMode(LlmExecutionMode mode)
        {
            return mode == LlmExecutionMode.ClientOwnedApi ||
                   mode == LlmExecutionMode.ClientLimited ||
                   mode == LlmExecutionMode.ServerManagedApi;
        }

        private static ILlmClient BuildOfflineClient(CoreAISettingsAsset settings)
        {
            return settings != null ? new OfflineLlmClient(settings: settings) : new StubLlmClient();
        }

        private static ILlmClient TryResolveLlmUnityClient(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider)
        {
#if !COREAI_HAS_LLMUNITY || UNITY_WEBGL || !COREAI_LLM
            return null;
#else
            LLMAgent agent = agentProvider?.Resolve(settings?.LlmUnityAgentName);
            if (agent == null)
            {
                return null;
            }

            LLM llm = agent.llm != null ? agent.llm : agent.GetComponent<LLM>();
            if (llm != null && settings != null)
            {
                LlmUnityHostConfigurator.ApplyFromSettings(llm, agent, settings, logger);
            }

            if (llm != null && string.IsNullOrWhiteSpace(llm.model))
            {
                return null;
            }

            if (settings == null)
            {
                return null;
            }

            string modelName = llm != null && !string.IsNullOrWhiteSpace(llm.model)
                ? llm.model
                : Path.GetFileName(settings.GgufModelPath);
            if (string.IsNullOrWhiteSpace(modelName))
            {
                modelName = "local";
            }

            LlmUnityServerHttpSettings adapter = new(settings, settings.LlmUnityServerPort, modelName, "");
            // WHY: llama.cpp DOES have the channel (native tool_calls with a jinja template), and the
            // LlamaLib v2.0.5 server bundled with LLMUnity turns jinja on by default - verified by a live
            // run on 2026-09-06. There is no probe here: the client is built before the server comes up,
            // so the channel comes from the asset setting instead (Auto = native, on that established
            // fact; Text = for a build without jinja). The old hardcoded `false` with its "the server has
            // no channel" note was a lie, and it silently downgraded the local model to prose parsing.
            LlmToolChannelDecision toolChannel = LlmToolChannelResolution.ResolveWithoutProbe(
                settings.LlmUnityToolChannel,
                LlmToolChannelResolution.BundledLlamaLibReason);
            logger?.LogInfo(
                GameLogFeature.Llm,
                LlmToolChannelLog.Format("legacy-llmunity", agent.gameObject.name, toolChannel));
            return new OpenAiChatLlmClient(adapter, settings, logger, supportsNativeToolCalling: toolChannel.Native, memoryStore: memoryStore);
#endif
        }

        private static ILlmClient ResolveLlmUnityClient(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmAgentProvider agentProvider)
        {
            ILlmClient client = TryResolveLlmUnityClient(settings: settings, logger: logger, memoryStore: memoryStore,
                agentProvider: agentProvider);
            return client ?? new StubLlmClient();
        }

#if COREAI_LLM
        internal sealed class ServerManagedCoreSettingsAdapter : IOpenAiHttpSettings, IDefaultVisionRoute
        {
            private readonly CoreAISettingsAsset _settings;

            public ServerManagedCoreSettingsAdapter(CoreAISettingsAsset settings)
            {
                _settings = settings;
            }

            public string ApiBaseUrl => ResolveSameOriginBaseUrl(configured: _settings.ApiBaseUrl);
            public string ApiKey => _settings.ApiKey;
            public string AuthorizationHeader => "";
            public string Model => _settings.ModelName;
            public bool SupportsVision => _settings.IsVisionEnabled;
            public VisionSupportMode VisionMode => _settings.VisionSupport;

            /// <summary>
            /// Always ServerManagedApi: this adapter exists only for that path, and the HTTP client reads
            /// the mode to decide whether an empty <see cref="Model"/> means "the backend picks" or is a
            /// configuration error.
            /// </summary>
            public LlmExecutionMode ExecutionMode => LlmExecutionMode.ServerManagedApi;

            public float Temperature => _settings.Temperature;
            public float? TemperatureOverride => _settings.OverrideTemperature ? _settings.Temperature : null;
            public int RequestTimeoutSeconds => _settings.EffectiveHttpRequestTimeoutSeconds;
            public int MaxTokens => _settings.MaxTokens;
            public int? MaxTokensOverride => _settings.OverrideMaxTokens ? _settings.MaxTokens : null;

            /// <summary>
            /// Deliberately empty, and NOT the same omission as on the secondary adapter. Under
            /// <see cref="LlmExecutionMode.ServerManagedApi"/> the request body is owned by the backend
            /// proxy: it decides the provider, overrides model/temperature/reasoning and caps the token
            /// ceiling, so the knobs forwarded above cannot reach the provider unchecked. Raw
            /// <c>extraBodyJson</c> has no such owner — its keys are unknown to the proxy and travel
            /// straight through to whichever provider the operator selected today. A build shipped
            /// months ago would then keep injecting fields for a provider it never saw, and a strict
            /// OpenAI-compatible implementation answers 400 to an unknown parameter — the whole class
            /// would break for every student at once, from a field nobody can change without a release.
            /// In this mode provider-specific parameters belong to the server's own configuration.
            /// </summary>
            public string ExtraBodyJson => "";

            public LlmReasoningMode ReasoningMode => _settings.ReasoningMode;
            public LlmReasoningEffort ReasoningEffort => _settings.ReasoningEffort;
            public LlmReasoningDialect ReasoningDialect => _settings.ReasoningDialect;
            public int ThinkingBudgetTokens => _settings.ThinkingBudgetTokens;
            public bool LogLlmInput => _settings.LogLlmInput;
            public bool LogLlmOutput => _settings.LogLlmOutput;
            public bool EnableHttpDebugLogging => _settings.EnableHttpDebugLogging;

            public IRequestHeaderProvider? HeaderProvider => null;

            /// <summary>
            /// Expands a relative <c>/api/llm/v1</c>-style base URL against <see cref="UnityEngine.Application.absoluteURL"/>
            /// when running in the WebGL player. Same-origin deployment (game + LLM proxy on one host) becomes
            /// transparent: editor/standalone keep absolute URLs unchanged.
            /// </summary>
            private static string ResolveSameOriginBaseUrl(string configured)
            {
                if (string.IsNullOrWhiteSpace(value: configured)) return configured ?? "";

                string trimmed = configured.Trim();
                bool isRelative = trimmed.StartsWith(value: "/", comparisonType: StringComparison.Ordinal)
                                  && !trimmed.StartsWith(value: "//", comparisonType: StringComparison.Ordinal);
                if (!isRelative) return trimmed;

                string host = Application.absoluteURL;
                if (string.IsNullOrEmpty(value: host)) return trimmed;

                try
                {
                    Uri baseUri = new(uriString: host);
                    Uri resolved = new(baseUri: baseUri, relativeUri: trimmed);
                    return resolved.ToString().TrimEnd(trimChar: '/');
                }
                catch
                {
                    return trimmed;
                }
            }
        }
#endif
    }
}
