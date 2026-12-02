using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using VContainer;
using VContainer.Unity;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// Registers the in-world chat overlay: the command registry, the controller (also exposed as
    /// <see cref="IChatOverlayInputState"/>, <see cref="IChatOverlayMessages"/> and <see cref="IChatTurnControl"/>),
    /// the default view, sender, selectors, keyboard, clock and the entry point, plus the two services a chat drawn
    /// elsewhere (a Lua mod) uses: <see cref="IChatOverlaySurfaceSwitch"/> and <see cref="ChatAgentTurns"/>. A
    /// registration of any of those interfaces made before this call wins, so a game replaces one block without
    /// touching the rest.
    /// </summary>
    public static class CoreAiChatOverlayInstaller
    {
        /// <summary>Registers the overlay services and its entry point; nothing when <see cref="CoreAiChatOverlaySettings.Enabled"/> is false.</summary>
        public static void RegisterCoreAiChatOverlay(this IContainerBuilder builder,
            CoreAiChatOverlaySettings settings = null)
        {
            CoreAiChatOverlaySettings resolved = settings ?? new CoreAiChatOverlaySettings();
            if (!resolved.Enabled || builder.Exists(type: typeof(CoreAiChatOverlayEntryPoint))) return;

            builder.RegisterCoreAiChatOverlayServices(settings: resolved);
            builder.RegisterEntryPoint(c => new CoreAiChatOverlayEntryPoint(
                    controller: c.Resolve<ChatOverlayController>(),
                    view: c.Resolve<IChatOverlayView>(),
                    keyboard: c.Resolve<IChatOverlayKeyboard>(),
                    settings: resolved,
                    agents: c.Resolve<IChatAgentSelector>(),
                    models: c.ResolveOrDefault<IChatModelSelector>(),
                    gate: c.ResolveOrDefault<IChatOverlayOpenGate>(),
                    logger: c.ResolveOrDefault<IGameLogger>(),
                    surfaceSwitch: c.ResolveOrDefault<IChatOverlaySurfaceSwitch>(),
                    compactor: c.ResolveOrDefault<IChatConversationCompactor>() ??
                               c.ResolveOrDefault<IChatOverlayTurnSender>() as IChatConversationCompactor),
                lifetime: Lifetime.Singleton);

            // WHY here: a finished background job of the chat's idle lead wakes it through this chat, which then
            // shows the agent's answer; without an overlay nobody would start that turn. The chat's Stop reaches the
            // jobs through the same bridge (dev-docs/BACKGROUND_TOOL_JOBS.md).
            builder.RegisterBuildCallback(c =>
            {
                ToolJobRegistry jobs = c.ResolveOrDefault<ToolJobRegistry>();
                if (jobs == null) return;

                ChatOverlayController controller = c.Resolve<ChatOverlayController>();
                IActorIdentityProvider identity = c.ResolveOrDefault<IActorIdentityProvider>() ??
                                                  CoreServicesInstaller.DefaultLocalHostIdentityProvider;
                string session = OrchestratorSessionRegistry.ActorConversationNamespace(
                    actor: identity.GetActorContext(roleId: ""));
                ToolJobChatWakeBridge bridge = new(registry: jobs,
                    roleOf: owner => ToolJobChatWakeBridge.RoleOfSession(owner: owner, sessionId: session),
                    startHostTurn: controller.TryStartHostTurn,
                    ownerOfRole: role => ToolJobChatWakeBridge.OwnerOfRole(sessionId: session, roleId: role));
                controller.BackgroundWorkStopper = bridge.StopForPlayer;
            });
        }

        /// <summary>
        /// Registers everything except the entry point, for a host that drives <see cref="ChatOverlayController"/>
        /// and the view itself.
        /// </summary>
        public static void RegisterCoreAiChatOverlayServices(this IContainerBuilder builder,
            CoreAiChatOverlaySettings settings = null)
        {
            CoreAiChatOverlaySettings resolved = settings ?? new CoreAiChatOverlaySettings();
            ChatOverlayOptions options = resolved.ResolveOptions();
            if (!builder.Exists(type: typeof(CoreAiChatOverlaySettings))) builder.RegisterInstance(instance: resolved);

            if (!builder.Exists(type: typeof(IChatCommandRegistry), includeInterfaceTypes: true))
                builder.Register<IChatCommandRegistry>(_ => new ChatCommandRegistry(), lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IChatOverlayClock), includeInterfaceTypes: true))
                builder.Register<IChatOverlayClock>(_ => new UnityChatOverlayClock(), lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IAgentToolEventSource), includeInterfaceTypes: true))
                builder.Register<IAgentToolEventSource>(_ => new CoreAiToolEventSource(), lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IChatOverlayKeyboard), includeInterfaceTypes: true))
                builder.Register<IChatOverlayKeyboard>(_ => new UnityChatOverlayKeyboard(),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IChatAgentSelector), includeInterfaceTypes: true))
            {
                string initialRole = options.RoleId;
                builder.Register<IChatAgentSelector>(c =>
                {
                    AgentMemoryPolicy policy = c.ResolveOrDefault<AgentMemoryPolicy>();
                    return new ChatAgentSelector(initialRoleId: string.IsNullOrWhiteSpace(value: initialRole)
                        ? BuiltInAgentRoleIds.Agent
                        : initialRole, availableRoles: () => KnownRoles(policy: policy))
                    {
                        RoleStore = c.ResolveOrDefault<IPlayerChatRoleStore>() ??
                                    c.ResolveOrDefault<ILlmEndpointRegistry>() as IPlayerChatRoleStore
                    };
                }, lifetime: Lifetime.Singleton);
            }

            if (!builder.Exists(type: typeof(IChatModelSelector), includeInterfaceTypes: true))
                builder.Register<IChatModelSelector>(c =>
                {
                    ICoreAiRoutingUiController scoped = c.ResolveOrDefault<ICoreAiRoutingUiController>();
                    return scoped != null
                        ? new CoreAiRoutingChatModelSelector(() => scoped)
                        : new CoreAiRoutingChatModelSelector();
                }, lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IChatOverlayTurnSender), includeInterfaceTypes: true))
                builder.Register<IChatOverlayTurnSender>(c => CreateTurnSender(c: c, settings: resolved),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IChatOverlayView), includeInterfaceTypes: true))
                builder.Register<IChatOverlayView>(_ => new CoreAiChatOverlayView(settings: resolved, options: options),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IChatOverlaySurfaceSwitch), includeInterfaceTypes: true))
                builder.Register<IChatOverlaySurfaceSwitch>(_ => new ChatOverlaySurfaceSwitch(),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(ChatAgentTurns)))
                builder.Register(c =>
                    {
                        IChatOverlayClock clock = c.Resolve<IChatOverlayClock>();
                        return new ChatAgentTurns(
                            sender: c.Resolve<IChatOverlayTurnSender>(),
                            agents: c.Resolve<IChatAgentSelector>(),
                            models: c.ResolveOrDefault<IChatModelSelector>(),
                            toolEvents: c.ResolveOrDefault<IAgentToolEventSource>(),
                            options: options,
                            log: c.ResolveOrDefault<ILog>(),
                            () => clock.NowSeconds,
                            slot: c.ResolveOrDefault<ChatOverlayController>(),
                            questions: c.ResolveOrDefault<IAskUserSession>() ?? new AskUserSession());
                    },
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(ChatOverlayController)))
                builder.Register(c => new ChatOverlayController(
                            options: options,
                            view: c.Resolve<IChatOverlayView>(),
                            sender: c.Resolve<IChatOverlayTurnSender>(),
                            commands: c.Resolve<IChatCommandRegistry>(),
                            agents: c.Resolve<IChatAgentSelector>(),
                            clock: c.Resolve<IChatOverlayClock>(),
                            toolEvents: c.ResolveOrDefault<IAgentToolEventSource>(),
                            log: c.ResolveOrDefault<ILog>()),
                        lifetime: Lifetime.Singleton)
                    .AsSelf()
                    .As<IChatOverlayInputState>()
                    .As<IChatOverlayMessages>()
                    .As<IChatTurnControl>();
        }

        /// <summary>Roles the host offers in both player chats.</summary>
        internal static IReadOnlyList<string> KnownRoles(AgentMemoryPolicy policy)
        {
            return policy?.GetPlayerChatRoles() ?? AgentMemoryPolicy.DefaultPlayerChatRoles;
        }

        private static IChatOverlayTurnSender CreateTurnSender(IObjectResolver c, CoreAiChatOverlaySettings settings)
        {
            IGameLogger logger = c.ResolveOrDefault<IGameLogger>();
            IActorIdentityProvider identity = c.ResolveOrDefault<IActorIdentityProvider>() ??
                                              CoreServicesInstaller.DefaultLocalHostIdentityProvider;
            try
            {
                CoreAiChatService service = c.ResolveOrDefault<CoreAiChatService>();
                if (service == null)
                {
                    IAiOrchestrationService orchestrator = c.ResolveOrDefault<IAiOrchestrationService>();
                    if (orchestrator != null)
                        service = new CoreAiChatService(
                            orchestrator: orchestrator,
                            memoryPolicy: c.ResolveOrDefault<AgentMemoryPolicy>(),
                            settings: c.ResolveOrDefault<ICoreAISettings>(),
                            memoryStore: c.ResolveOrDefault<IAgentMemoryStore>(),
                            logger: logger,
                            llmClient: c.ResolveOrDefault<ILlmClient>(),
                            cameraService: c.ResolveOrDefault<Vision.IAgentCameraService>(),
                            actorIdentityProvider: identity,
                            scopeProvider: c.ResolveOrDefault<IAgentMemoryScopeProvider>());
                }

                if (service != null)
                {
                    service.OrchestratorMode ??= c.ResolveOrDefault<Ai.SubAgents.OrchestratorChatDriver>();
                    service.RoutingController ??= c.ResolveOrDefault<ICoreAiRoutingUiController>();
                    if (service.RoutingController == null && c.TryResolve(resolved: out ILlmEndpointRegistry registry))
                        service.RoutingController = new LlmEndpointRegistryUiController(registry: registry);
                }

                return new CoreAiChatServiceTurnSender(service: service, identity: identity, logger: logger,
                    enableCameraTool: settings.EnableCameraTool);
            }
            catch (Exception ex)
            {
                // WHY: a scope without an LLM pipeline still gets a working overlay (commands, NPC lines) whose
                // sender says the AI is not connected, instead of failing the whole scope build.
                (logger ?? GameLoggerUnscopedFallback.Instance).LogWarning(feature: GameLogFeature.Composition,
                    message: $"[CoreAiChatOverlay] No chat service for the overlay: {ex.Message}");
                return new CoreAiChatServiceTurnSender(service: null, identity: identity, logger: logger,
                    enableCameraTool: settings.EnableCameraTool);
            }
        }
    }
}
