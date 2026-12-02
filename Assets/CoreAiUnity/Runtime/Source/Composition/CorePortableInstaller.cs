using System;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI;
using CoreAI.Authority;
using CoreAI.Config;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using CoreAI.Session;
using VContainer;

namespace CoreAI.Composition
{
    /// <summary>
    /// Registers portable orchestration services (CoreAI.Core).
    /// Registers <see cref="InMemoryConversationSummaryStore"/> as <see cref="IConversationSummaryStore"/> by default so
    /// deterministic context compaction persists across turns for each role until the host overrides it or clears summaries.
    /// Pass <paramref name="suppressDefaultConversationSummaryStore"/> when the host registers its own implementation first
    /// (Unity <see cref="CoreAILifetimeScope"/> uses <see cref="FileConversationSummaryStore"/> this way).
    /// Pass <paramref name="suppressDefaultAgentMemoryStore"/> when the host registers <see cref="IAgentMemoryStore"/>
    /// (e.g. <see cref="CoreAI.Infrastructure.AiMemory.FileAgentMemoryStore"/> on all Unity players, including WebGL)
    /// </summary>
    public static class CorePortableInstaller
    {
        /// <summary>
        /// The privacy switch session diagnostics follow: the settings asset's input logging (<c>LogLlmInput</c>), read at
        /// every query, so turning it off hides message text from the next answer.
        /// </summary>
        internal static Func<bool> ContentAllowedBy(ICoreAISettings settings)
        {
            return () => settings is CoreAISettingsAsset asset && asset.LogLlmInput;
        }

        /// <summary>
        /// A diagnostics dependency or null: a service that is not registered, or that cannot be built in this scope,
        /// leaves its part of the snapshot empty instead of failing the inspector.
        /// </summary>
        private static T Optional<T>(IObjectResolver resolver) where T : class
        {
            try
            {
                return resolver.ResolveOrDefault<T>();
            }
            catch (VContainerException)
            {
                return null;
            }
        }

        /// <summary>
        /// Registers portable CoreAI services into the host container.
        /// </summary>
        public static void RegisterCorePortable(this IContainerBuilder builder,
            bool suppressDefaultConversationSummaryStore = false,
            bool suppressDefaultAgentMemoryStore = false,
            bool suppressDefaultTokenCalibrationStore = false)
        {
            if (!suppressDefaultConversationSummaryStore)
                builder.Register<InMemoryConversationSummaryStore>(lifetime: Lifetime.Singleton)
                    .As<IConversationSummaryStore>();

            builder.Register<Func<IAiOrchestrationService>>(c =>
            {
                IObjectResolver r = c;
                return () => r.Resolve<IAiOrchestrationService>();
            }, lifetime: Lifetime.Singleton);

            builder.Register<SessionTelemetryCollector>(lifetime: Lifetime.Singleton).As<ISessionTelemetryProvider>();
            // WHY: portable Null defaults must not shadow a host-registered real version store (the host
            // registers File*VersionStore before RegisterCorePortable). Guard like IGameConfigStore below —
            // unconditional registration made the Null store win the single resolve (and hard-conflict when
            // the host registered the same Null concrete type in a test).
            if (!builder.Exists(type: typeof(ILuaScriptVersionStore), includeInterfaceTypes: true))
                builder.Register<NullLuaScriptVersionStore>(lifetime: Lifetime.Singleton).As<ILuaScriptVersionStore>();

            if (!builder.Exists(type: typeof(IDataOverlayVersionStore), includeInterfaceTypes: true))
                builder.Register<NullDataOverlayVersionStore>(lifetime: Lifetime.Singleton)
                    .As<IDataOverlayVersionStore>();

            builder.Register<AiPromptComposer>(lifetime: Lifetime.Singleton);
            builder.Register<AgentMemoryPolicy>(lifetime: Lifetime.Singleton);
            // WHY one journal per container: it is this app's record of what its agents sent; the orchestrator fills
            // it, the inspector, AgentSessionDiagnostics and the MCP agent_session tool read it.
            if (!builder.Exists(type: typeof(AgentRequestJournal)))
                builder.Register(c =>
                    {
                        ICoreAISettings settings = c.ResolveOrDefault<ICoreAISettings>();
                        return CoreAiApiUsageJournalLink.Connect(journal: new AgentRequestJournal
                        {
                            ReasoningMaxChars = () =>
                                settings?.TraceReasoningMaxChars ?? ICoreAISettings.DefaultTraceReasoningMaxChars
                        });
                    },
                    lifetime: Lifetime.Singleton);
            // WHY next to the journal: the orchestrator measures each turn's request into it and the inspector reads
            // it as the snapshot's context report (agent_session, AgentSessionSnapshot.ToJson).
            if (!builder.Exists(type: typeof(AgentContextReportRecorder)))
                builder.Register(_ => new AgentContextReportRecorder(), lifetime: Lifetime.Singleton)
                    .AsSelf().As<IAgentContextReportSource>();
            builder.Register<AgentSessionInspector>(c => new AgentSessionInspector(
                    promptComposer: c.Resolve<AiPromptComposer>(),
                    systemPrompts: c.ResolveOrDefault<IAgentSystemPromptProvider>(),
                    memoryStore: c.ResolveOrDefault<IAgentMemoryStore>(),
                    summaryStore: c.ResolveOrDefault<IConversationSummaryStore>(),
                    memoryPolicy: c.Resolve<AgentMemoryPolicy>(),
                    settings: c.Resolve<ICoreAISettings>(),
                    contextBudgetPolicy: c.ResolveOrDefault<IContextBudgetPolicy>(),
                    tokenEstimator: c.ResolveOrDefault<ITokenEstimator>())
                {
                    RequestJournal = Optional<AgentRequestJournal>(resolver: c),
                    ToolJobs = Optional<ToolJobRegistry>(resolver: c),
                    OrchestratorSessions = Optional<OrchestratorSessionRegistry>(resolver: c),
                    ContextReports = Optional<IAgentContextReportSource>(resolver: c)
                },
                lifetime: Lifetime.Singleton);
            builder.Register(c => new AgentSessionDiagnostics(inspector: c.Resolve<AgentSessionInspector>())
                {
                    ContentAllowed = ContentAllowedBy(settings: c.ResolveOrDefault<ICoreAISettings>())
                },
                lifetime: Lifetime.Singleton);
            // WHY: Unity and other multi-tenant hosts may register a live scope provider before the portable
            // graph is added. An unconditional default silently replaced that host boundary with role-only
            // memory, so sequential users could read the same local chat history.
            if (!builder.Exists(type: typeof(IAgentMemoryScopeProvider), includeInterfaceTypes: true))
                builder.Register<DefaultAgentMemoryScopeProvider>(lifetime: Lifetime.Singleton)
                    .As<IAgentMemoryScopeProvider>();

            builder.Register<DefaultContextBudgetPolicy>(lifetime: Lifetime.Singleton).As<IContextBudgetPolicy>();
            if (!suppressDefaultTokenCalibrationStore)
                builder.RegisterInstance<ITokenCalibrationStore>(instance: NullTokenCalibrationStore.Instance);

            builder.Register<CalibratingTokenEstimator>(lifetime: Lifetime.Singleton)
                .As<ITokenEstimator>()
                .As<ICalibratingTokenEstimator>();
            builder.Register<DefaultConversationCompactionCoordinator>(lifetime: Lifetime.Singleton)
                .As<IConversationCompactionCoordinator>();

            // WHY no settings read here: compaction is decided per request from the settings and the role (the
            // orchestrator supplies the summarizer, the session's own route), so a runtime change applies to the
            // next turn; a factory that read a switch at composition time made it a startup-only setting.
            builder.Register<IConversationContextManager>(c =>
                    new CheckpointConversationContextManager(
                        summaryStore: c.Resolve<IConversationSummaryStore>(),
                        tokenEstimator: c.Resolve<ITokenEstimator>()),
                lifetime: Lifetime.Singleton);
            builder.Register<NullLlmUsageSink>(lifetime: Lifetime.Singleton).As<ILlmUsageSink>();
            builder.Register<AllowAllLlmEntitlementPolicy>(lifetime: Lifetime.Singleton).As<ILlmEntitlementPolicy>();
            builder.Register<InMemoryLlmToolCallHistory>(lifetime: Lifetime.Singleton).As<ILlmToolCallHistory>();
            builder.Register<NullAgentTurnTraceSink>(lifetime: Lifetime.Singleton).As<IAgentTurnTraceSink>();
            if (!suppressDefaultAgentMemoryStore)
                builder.Register<NullAgentMemoryStore>(lifetime: Lifetime.Singleton).As<IAgentMemoryStore>();

            builder.Register<CompositeRoleStructuredResponsePolicy>(lifetime: Lifetime.Singleton);
            builder.Register<IRoleStructuredResponsePolicy>(c => c.Resolve<CompositeRoleStructuredResponsePolicy>(),
                lifetime: Lifetime.Singleton);
            // WHY: includeInterfaceTypes — the host registers the real store via .As<IGameConfigStore>(),
            // so a registration's ImplementationType is UnityGameConfigStore, not the interface. Without
            // this flag Exists always returned false and the Null default was registered unconditionally,
            // shadowing the host store on resolve (the guard was a silent no-op).
            if (!builder.Exists(type: typeof(IGameConfigStore), includeInterfaceTypes: true))
                builder.Register<NullGameConfigStore>(lifetime: Lifetime.Singleton).As<IGameConfigStore>();

            builder.Register<GameConfigPolicy>(lifetime: Lifetime.Singleton);
            // WHY one registry per container: it is the harness's job list of this app's agents; the frame-driven
            // marshaler pumps it on the main thread, so a job runs on WebGL as everywhere else.
            if (!builder.Exists(type: typeof(ToolJobRegistry)))
                builder.Register(c => new ToolJobRegistry
                    {
                        PumpMarshaler = c.ResolveOrDefault<ICoreAISettings>()?.ToolInvocationMarshaler
                    },
                    lifetime: Lifetime.Singleton);
            builder.Register<AiOrchestrator>(c => new AiOrchestrator(
                    authority: c.Resolve<IAuthorityHost>(),
                    llm: c.Resolve<ILlmClient>(),
                    commandSink: c.Resolve<IAiGameCommandSink>(),
                    telemetry: c.Resolve<ISessionTelemetryProvider>(),
                    promptComposer: c.Resolve<AiPromptComposer>(),
                    memoryStore: c.Resolve<IAgentMemoryStore>(),
                    memoryPolicy: c.Resolve<AgentMemoryPolicy>(),
                    structuredPolicy: c.Resolve<IRoleStructuredResponsePolicy>(),
                    metrics: c.Resolve<IAiOrchestrationMetrics>(),
                    settings: c.Resolve<ICoreAISettings>(),
                    actorIdentityProvider: c.Resolve<IActorIdentityProvider>(),
                    contextManager: c.Resolve<IConversationContextManager>(),
                    traceSink: c.Resolve<IAgentTurnTraceSink>(),
                    contextBudgetPolicy: c.Resolve<IContextBudgetPolicy>(),
                    tokenEstimator: c.Resolve<ITokenEstimator>(),
                    compactionCoordinator: c.Resolve<IConversationCompactionCoordinator>(),
                    scopeProvider: c.Resolve<IAgentMemoryScopeProvider>())
                {
                    ToolJobs = c.Resolve<ToolJobRegistry>(),
                    RequestJournal = c.ResolveOrDefault<AgentRequestJournal>(),
                    ContextReports = c.ResolveOrDefault<AgentContextReportRecorder>(),
                    TraceContentAllowed = ContentAllowedBy(settings: c.ResolveOrDefault<ICoreAISettings>()),
                    TraceContentRedactor = text =>
                    {
                        CoreAISettingsAsset asset = c.ResolveOrDefault<ICoreAISettings>() as CoreAISettingsAsset;
                        return AgentSessionRedaction.Scrub(
                            text: AgentSessionRedaction.Scrub(text: text, credential: asset?.ApiKey),
                            credential: asset?.SecondaryApiKey);
                    }
                },
                lifetime: Lifetime.Singleton);
            builder.Register<IAiOrchestrationService>(c =>
                    new QueuedAiOrchestrator(
                        inner: c.Resolve<AiOrchestrator>(),
                        options: c.Resolve<AiOrchestrationQueueOptions>(),
                        scopeProvider: c.Resolve<IAgentMemoryScopeProvider>()),
                lifetime: Lifetime.Singleton);
            if (!builder.Exists(type: typeof(IActorIdentityProvider), includeInterfaceTypes: true))
                builder.RegisterInstance<IActorIdentityProvider>(
                    instance: CoreServicesInstaller.DefaultLocalHostIdentityProvider);

            if (!builder.Exists(type: typeof(IInGameLlmChatServiceFactory), includeInterfaceTypes: true))
                builder.Register<IInGameLlmChatServiceFactory>(c =>
                        new ActorKeyedInGameLlmChatServiceFactory(() => new InGameLlmChatService(
                            llm: c.Resolve<ILlmClient>(),
                            systemPrompts: c.Resolve<IAgentSystemPromptProvider>())),
                    lifetime: Lifetime.Singleton);
            builder.Register<IInGameLlmChatService>(c =>
            {
                ActorContext defaultActor = c.Resolve<IActorIdentityProvider>()
                    .GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);
                return c.Resolve<IInGameLlmChatServiceFactory>().Resolve(actorContext: defaultActor);
            }, lifetime: Lifetime.Singleton);
        }
    }
}
