using CoreAI;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Infrastructure.Ai;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Messaging;
using CoreAI.Infrastructure.Prompts;
using CoreAI.Infrastructure.World;
using CoreAI.Infrastructure.Lua;
using CoreAI.Authority;
using CoreAI.ChatOverlay;
using CoreAI.Decisions;
using CoreAI.Infrastructure;
using CoreAI.Logging;
using CoreAI.Look;
using CoreAI.RuntimeUi;
using CoreAI.Unity;
using System.IO;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Serialization;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Composition
{
    /// <summary>Backing-store lifetime for agent memory and conversation state owned by a Unity host.</summary>
    public enum AgentMemoryPersistenceMode
    {
        /// <summary>Persist memory, chat, transcripts, and summaries across launches, including on WebGL.</summary>
        Persistent = 0,

        /// <summary>Keep memory, flat chat, structured transcripts, and summaries in process memory only.</summary>
        SessionOnly = 1
    }

    /// <summary>
    /// Inspector-assignable bridge for a host-owned <see cref="IAgentMemoryScopeProvider"/>.
    /// Derive a project component from this type and return the current tenant/user/session/topic scope.
    /// </summary>
    public abstract class AgentMemoryScopeProviderBehaviour : MonoBehaviour, IAgentMemoryScopeProvider
    {
        /// <inheritdoc />
        public abstract AgentMemoryScope GetScope(string roleId);
    }

    /// <summary>
    /// Unity lifetime scope that wires CoreAI runtime services and scene assets.
    /// </summary>
    public sealed class CoreAILifetimeScope : LifetimeScope
    {
        [Tooltip(tooltip: "Shared CoreAI settings asset. If null, Resources/CoreAISettings is used.")]
        [SerializeField]
        private CoreAISettingsAsset coreAiSettings;

        [Tooltip(tooltip: "Optional log settings asset; authoring source for the runtime filter. " +
                          "If null, every category is logged from level Info and a warning is issued.")]
        [SerializeField]
        private GameLogSettingsAsset gameLogSettings;

        [Tooltip(tooltip: "Optional prompt overrides and custom agents loaded from TextAssets.")]
        [SerializeField]
        private AgentPromptsManifest agentPromptsManifest;

        [Tooltip(tooltip: "Optional ILlmClient routing by role. When null, legacy routing is used.")]
        [SerializeField]
        private LlmRoutingManifest llmRoutingManifest;

        [Tooltip(
            tooltip: "Optional role definitions: an asset whose role id names a built-in role replaces it, a new id " +
                     "adds a role. Applied after the prompts manifest, so a definition's universal-prefix setting " +
                     "wins over the manifest's; a later asset for the same role wins over an earlier one.")]
        [SerializeField]
        private AgentRoleDefinitionAsset[] roleDefinitions = System.Array.Empty<AgentRoleDefinitionAsset>();

        [Header(header: "Optional Modules")]
        [Tooltip(
            tooltip:
            "Optional child module that owns world-command configuration (prefab and scene whitelists). A child " +
            "component is auto-discovered when this reference is empty. The Lua tier is set on CoreAiModsLifetimeScope.")]
        [SerializeField]
        private CoreAiLuaWorldModule luaWorldModule;

        [HideInInspector]
        [FormerlySerializedAs(oldName: "legacyWorldPrefabRegistry")]
        [SerializeField]
        private CoreAiPrefabRegistryAsset worldPrefabRegistry;

        [HideInInspector]
        [FormerlySerializedAs(oldName: "luaAllowedScenes")]
        [SerializeField]
        private string[] legacyLuaAllowedScenes = System.Array.Empty<string>();

        [HideInInspector]
        [FormerlySerializedAs(oldName: "enableFullLuaAccess")]
        [SerializeField]
        private bool legacyEnableFullLuaAccess;

        /// <summary>
        /// Deprecated. Returns the legacy Full flag of <see cref="LuaWorldModule"/> (or of this scope's
        /// pre-module fields), which never granted the Full Lua tier: <c>execute_lua</c> and
        /// <c>manage_mods</c> honour only <c>CoreAiModsLifetimeScope.FullLuaAccessEnabled</c>
        /// (package <c>com.neoxider.coreaimods</c>), so this value can disagree with what the host grants.
        /// </summary>
        [System.Obsolete(message: "Never decided the Full Lua tier. Use CoreAiModsLifetimeScope.FullLuaAccessEnabled " +
                                  "(com.neoxider.coreaimods), the only flag execute_lua and manage_mods honour.")]
        public bool FullLuaAccessEnabled
        {
            get
            {
                CoreAiLuaWorldModule module = ResolveLuaWorldModule();
                // WHY: the module member is obsolete for the same reason as this one; reading it keeps the
                // deprecated value unchanged for callers that have not migrated yet.
#pragma warning disable CS0618
                return module != null ? module.FullAccessEnabled : legacyEnableFullLuaAccess;
#pragma warning restore CS0618
            }
        }

        [HideInInspector]
        [FormerlySerializedAs(oldName: "enableFullLuaPrivateAccess")]
        [SerializeField]
        private bool legacyEnableFullLuaPrivateAccess;

        /// <summary>The explicit or auto-discovered Lua/world-command child module.</summary>
        public CoreAiLuaWorldModule LuaWorldModule => ResolveLuaWorldModule();

        [Header(header: "Skills")]
        [Tooltip(tooltip: "On-demand skills per agent role: the role gets a read_skill catalog with these " +
                          "SkillSetAssets (instructions from a TextAsset or inline text). No code needed.")]
        [SerializeField]
        private RoleSkillsBinding[] roleSkills = System.Array.Empty<RoleSkillsBinding>();

        /// <summary>Inspector row binding one agent role to its on-demand skill assets.</summary>
        [System.Serializable]
        public sealed class RoleSkillsBinding
        {
            [Tooltip(tooltip: "Agent role id, e.g. Agent, SmartChat, or a custom role.")]
            public string roleId = BuiltInAgentRoleIds.Agent;

            [Tooltip(tooltip: "Skills this role can load on demand via read_skill.")]
            public SkillSetAsset[] skills = System.Array.Empty<SkillSetAsset>();
        }

        [Header(header: "Network / AI authority")]
        [Tooltip(tooltip: "Controls where LLM and orchestration execution is allowed.")]
        [SerializeField]
        private AiNetworkExecutionPolicy aiNetworkExecutionPolicy = AiNetworkExecutionPolicy.AllPeers;

        [Tooltip(tooltip: "Optional network peer role provider, for example Netcode. Empty means a standalone host.")]
        [SerializeField]
        private CoreAiNetworkPeerBehaviour networkPeerBehaviour;

        [Header(header: "Memory isolation")]
        [Tooltip(
            tooltip: "Persistent writes memory/conversation state across launches. SessionOnly keeps all student " +
                     "memory, chat, transcript, and summary state in process memory and creates no memory files.")]
        [SerializeField]
        private AgentMemoryPersistenceMode agentMemoryPersistenceMode = AgentMemoryPersistenceMode.Persistent;

        [Tooltip(tooltip: "Optional host component that returns the current tenant/user/session/topic memory scope. " +
                          "Leave empty only for a single-user process that intentionally keeps legacy role-only keys.")]
        [SerializeField]
        private AgentMemoryScopeProviderBehaviour agentMemoryScopeProvider;

        [Tooltip(
            tooltip: "How many chat messages one role keeps per memory key. Beyond it the OLDEST turns are dropped " +
                     "on every new message; the store logs the first drop and raises FileAgentMemoryStore.HistoryTrimmed.")]
        [Min(min: 1)]
        [SerializeField]
        private int chatHistoryMessageCap = FileAgentMemoryStore.DefaultMaxChatHistoryMessages;

        [Tooltip(
            tooltip: "How many structured transcript rows one role keeps per memory key (chat lines plus tool rows).")]
        [Min(min: 1)]
        [SerializeField]
        private int transcriptEntryCap = FileAgentMemoryStore.DefaultMaxTranscriptEntries;

        [Header(header: "Look")]
        [Tooltip(tooltip: "Default look (tonemapping, Neon bloom, anti-aliasing, sky, fog) and the player's graphics " +
                          "options. Set Mode to Off when the game owns its rendering.")]
        [SerializeField]
        private CoreAiLookSettings look = new();

        [Header(header: "Chat overlay")]
        [Tooltip(
            tooltip: "The in-world chat (T, Enter or / opens it). On by default; its keys do nothing while another " +
                     "CoreAI text field has focus. Turn Enabled off when the game has its own chat.")]
        [SerializeField]
        private CoreAiChatOverlaySettings chatOverlay = new();

        [Header(header: "NPCs")]
        [Tooltip(
            tooltip:
            "NPC agents: their lines in the in-world chat, speech bubbles, and NPCs hearing the player's chat.")]
        [SerializeField]
        private CoreAiNpcSettings npcs = new();

        [System.NonSerialized]
        private IAgentMemoryScopeProvider runtimeAgentMemoryScopeProvider;

        [System.NonSerialized]
        private RuntimeUiHostOptions runtimeUiOptions;

        [System.NonSerialized]
        private CoreAiDecisionSettings decisionSettings;

        [System.NonSerialized]
        private System.Collections.Generic.IReadOnlyList<Ai.SubAgents.SubAgentDefinition> subAgents;

        [System.NonSerialized]
        private CoreAiDefaultSubAgents defaultSubAgents;

        [System.NonSerialized]
        private Ai.SubAgents.OrchestratorModeOptions orchestratorModeOptions;

        /// <summary>
        /// Orchestrator mode options of this scope. Null, the default, reads
        /// <c>CoreAISettingsAsset.EnableOrchestratorMode</c> (on unless the asset turns it off; on without an asset)
        /// and keeps every other option at its default; options set
        /// here replace that, so one scene (a demo module, a game's bootstrap) can switch the mode on or off, or choose
        /// its style and budgets, without the shared settings asset. Set it while the scope GameObject is inactive,
        /// then activate it.
        /// </summary>
        public Ai.SubAgents.OrchestratorModeOptions OrchestratorMode
        {
            get => orchestratorModeOptions;
            set
            {
                DemandNotBuilt(member: nameof(OrchestratorMode));
                orchestratorModeOptions = value;
            }
        }

        /// <summary>
        /// The sub-agents orchestrator mode offers (with <c>CoreAISettingsAsset.EnableOrchestratorMode</c> on). Null,
        /// the default, uses <see cref="DefaultSubAgents"/>; a list (even an empty one) replaces them. Set it while
        /// the scope GameObject is inactive, then activate it.
        /// </summary>
        public System.Collections.Generic.IReadOnlyList<Ai.SubAgents.SubAgentDefinition> SubAgents
        {
            get => subAgents;
            set
            {
                DemandNotBuilt(member: nameof(SubAgents));
                subAgents = value;
            }
        }

        /// <summary>
        /// The default sub-agent set used while <see cref="SubAgents"/> is null: one universal worker over the
        /// lua-builder profile, or over the native world tools in a scope without Lua
        /// (<see cref="CoreAiDefaultSubAgents.CreateBuiltIn()"/>; the legacy builder is opt-in).
        /// </summary>
        public CoreAiDefaultSubAgents DefaultSubAgents
        {
            get => defaultSubAgents ??= CoreAiDefaultSubAgents.CreateBuiltIn();
            set
            {
                DemandNotBuilt(member: nameof(DefaultSubAgents));
                defaultSubAgents = value ?? CoreAiDefaultSubAgents.CreateBuiltIn();
            }
        }

        private void DemandNotBuilt(string member)
        {
            if (Container != null)
                throw new System.InvalidOperationException(
                    message: member + " must be set before CoreAILifetimeScope builds its container. " +
                             "Configure it on an inactive GameObject, then activate the scope.");
        }

        /// <summary>
        /// Decision-model routes and endpoints applied when this scope builds. The default has no routes, so every
        /// consumer is refused with <c>no_route</c> and its deterministic fallback decides; a scene that runs a local
        /// decision server sets <see cref="CoreAiDecisionSettings.LocalLlamaServer"/> here while the scope GameObject
        /// is inactive, then activates it.
        /// </summary>
        public CoreAiDecisionSettings Decisions
        {
            get => decisionSettings ??= new CoreAiDecisionSettings();
            set
            {
                if (Container != null)
                    throw new System.InvalidOperationException(
                        message: "Decisions must be set before CoreAILifetimeScope builds its container. " +
                                 "Configure it on an inactive GameObject, then activate the scope.");

                decisionSettings = value ?? new CoreAiDecisionSettings();
            }
        }

        /// <summary>
        /// Look settings applied when this scope builds. Change them in code while the scope GameObject is
        /// inactive, then activate it.
        /// </summary>
        public CoreAiLookSettings Look => look ??= new CoreAiLookSettings();

        /// <summary>
        /// Chat overlay settings applied when this scope builds. Change them in code while the scope GameObject
        /// is inactive, then activate it.
        /// </summary>
        public CoreAiChatOverlaySettings ChatOverlay => chatOverlay ??= new CoreAiChatOverlaySettings();

        /// <summary>
        /// NPC agent settings applied when this scope builds. Change them in code while the scope GameObject is
        /// inactive, then activate it.
        /// </summary>
        public CoreAiNpcSettings Npcs => npcs ??= new CoreAiNpcSettings();

        /// <summary>
        /// Runtime UI host options applied when this scope builds (UXML/USS screens while the game runs). Set
        /// <see cref="RuntimeUiHostOptions.Enabled"/> to false, or replace them, while the scope GameObject is
        /// inactive, then activate it.
        /// </summary>
        public RuntimeUiHostOptions RuntimeUiOptions
        {
            get => runtimeUiOptions ??= new RuntimeUiHostOptions();
            set
            {
                if (Container != null)
                    throw new System.InvalidOperationException(
                        message: "RuntimeUiOptions must be set before CoreAILifetimeScope builds its container. " +
                                 "Configure it on an inactive GameObject, then activate the scope.");

                runtimeUiOptions = value ?? new RuntimeUiHostOptions();
            }
        }

        /// <summary>The role definition assets this scope applies when it builds.</summary>
        public System.Collections.Generic.IReadOnlyList<AgentRoleDefinitionAsset> RoleDefinitions =>
            roleDefinitions ?? System.Array.Empty<AgentRoleDefinitionAsset>();

        /// <summary>
        /// Replaces the role definition assets before the container is built. Call this while the scope GameObject
        /// is inactive, then activate it.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">The container is already built.</exception>
        public void SetRoleDefinitions(System.Collections.Generic.IReadOnlyList<AgentRoleDefinitionAsset> definitions)
        {
            if (Container != null)
                throw new System.InvalidOperationException(
                    message: "SetRoleDefinitions must be called before CoreAILifetimeScope builds its container. " +
                             "Configure it on an inactive GameObject, then activate the scope.");

            AgentRoleDefinitionAsset[] copy = new AgentRoleDefinitionAsset[definitions?.Count ?? 0];
            for (int i = 0; i < copy.Length; i++) copy[i] = definitions[index: i];

            roleDefinitions = copy;
        }

        /// <summary>
        /// Effective settings asset for this scope, falling back to the Resources singleton when
        /// no scene-specific asset is assigned.
        /// </summary>
        public CoreAISettingsAsset Settings
        {
            get
            {
                if (coreAiSettings != null) return coreAiSettings;

                coreAiSettings = CoreAISettingsAsset.Instance;
                return coreAiSettings;
            }
        }

        /// <summary>
        /// The code-supplied provider, then the inspector component, or <c>null</c> when the portable
        /// <see cref="DefaultAgentMemoryScopeProvider"/> should preserve legacy role-only keys.
        /// </summary>
        public IAgentMemoryScopeProvider ConfiguredAgentMemoryScopeProvider =>
            runtimeAgentMemoryScopeProvider ?? agentMemoryScopeProvider;

        /// <summary>The backing-store mode that will be applied when this scope builds.</summary>
        public AgentMemoryPersistenceMode ConfiguredAgentMemoryPersistenceMode => agentMemoryPersistenceMode;

        /// <summary>
        /// Selects persistent or process-only agent/conversation storage before the container is built.
        /// Call this while the scope GameObject is inactive, then activate it.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">The container is already built.</exception>
        /// <exception cref="System.ArgumentOutOfRangeException">The enum value is invalid.</exception>
        public void SetAgentMemoryPersistenceMode(AgentMemoryPersistenceMode mode)
        {
            if (Container != null)
                throw new System.InvalidOperationException(
                    message:
                    "SetAgentMemoryPersistenceMode must be called before CoreAILifetimeScope builds its container. " +
                    "Configure it on an inactive GameObject, then activate the scope.");

            if (!System.Enum.IsDefined(enumType: typeof(AgentMemoryPersistenceMode), value: mode))
                throw new System.ArgumentOutOfRangeException(paramName: nameof(mode), actualValue: mode,
                    message: "Unknown agent memory persistence mode.");

            agentMemoryPersistenceMode = mode;
        }

        /// <summary>The per-role chat message cap the backing store will get when this scope builds.</summary>
        public int ConfiguredChatHistoryMessageCap => chatHistoryMessageCap;

        /// <summary>The per-role transcript row cap the backing store will get when this scope builds.</summary>
        public int ConfiguredTranscriptEntryCap => transcriptEntryCap;

        /// <summary>
        /// Sets the conversation caps before the container is built. 500/2000 used to be hardcoded into
        /// the registration: a student's course is hundreds of turns long, and past the cap the start of
        /// the conversation disappeared on every new message with no way to change that. Lowering the caps
        /// is applied to already-persisted history the next time the role is loaded.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">The container is already built.</exception>
        /// <exception cref="System.ArgumentOutOfRangeException">A cap is below one.</exception>
        public void SetConversationHistoryCaps(int maxChatHistoryMessages, int maxTranscriptEntries)
        {
            if (Container != null)
                throw new System.InvalidOperationException(
                    message:
                    "SetConversationHistoryCaps must be called before CoreAILifetimeScope builds its container. " +
                    "Configure it on an inactive GameObject, then activate the scope.");

            if (maxChatHistoryMessages < 1)
                throw new System.ArgumentOutOfRangeException(paramName: nameof(maxChatHistoryMessages),
                    actualValue: maxChatHistoryMessages,
                    message: "At least one chat message must be kept.");

            if (maxTranscriptEntries < 1)
                throw new System.ArgumentOutOfRangeException(paramName: nameof(maxTranscriptEntries),
                    actualValue: maxTranscriptEntries,
                    message: "At least one transcript row must be kept.");

            chatHistoryMessageCap = maxChatHistoryMessages;
            transcriptEntryCap = maxTranscriptEntries;
        }

        /// <summary>
        /// Supplies a host-owned memory scope provider before this lifetime scope builds its container.
        /// Call this while the scope GameObject is inactive, then activate it. Passing <c>null</c> clears the
        /// code override and falls back to the inspector component or the legacy empty scope.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">
        /// Thrown when the container is already built; changing a provider afterwards would split one process
        /// across two incompatible key spaces.
        /// </exception>
        public void SetAgentMemoryScopeProvider(IAgentMemoryScopeProvider provider)
        {
            if (Container != null)
                throw new System.InvalidOperationException(
                    message:
                    "SetAgentMemoryScopeProvider must be called before CoreAILifetimeScope builds its container. " +
                    "Configure it on an inactive GameObject, then activate the scope.");

            runtimeAgentMemoryScopeProvider = provider;
        }

        /// <summary>
        /// Fails fast when no <see cref="CoreAISettingsAsset"/> resolves. The LLM DI graph
        /// ctor-injects the concrete <see cref="CoreAISettingsAsset"/> (ConfigurableLlmAgentProvider),
        /// so a missing asset must surface here with an actionable message instead of a generic
        /// VContainer resolve error later. A synthesized default is deliberately avoided: it would
        /// only mask the misconfiguration behind blank endpoints/keys. Internal for EditMode tests.
        /// </summary>
        internal static void EnsureSettingsPresent(CoreAISettingsAsset settings)
        {
            if (settings == null)
                throw new System.InvalidOperationException(
                    message:
                    "CoreAISettings asset missing — add Resources/CoreAISettings or assign one on the CoreAILifetimeScope.");
        }

        /// <summary>Registers CoreAI services into the VContainer lifetime scope.</summary>
        protected override void Configure(IContainerBuilder builder)
        {
            CoreAISettingsAsset settings = Settings;
            EnsureSettingsPresent(settings: settings);

            if (settings != null)
            {
                CoreAISettingsAsset.SetInstance(settings: settings);
                builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);

                CoreAISettings.Instance = settings;
            }

            if (gameLogSettings != null)
            {
                GameLogFilter.UseAuthoredSettings(authored: gameLogSettings.ToOptions());
            }
            else
            {
                GameLogFilter.UseAuthoredSettings(authored: null);
                GameLoggerUnscopedFallback.Instance.LogWarning(
                    feature: GameLogFeature.Composition,
                    message: "No Game Log Settings asset is assigned on CoreAILifetimeScope — logging falls back to " +
                             "every category at minimum level Info. Assign an asset (CoreAI/Logging/Game Log Settings) " +
                             "or call GameLogFilter to change the filter at runtime.",
                    context: this);
            }

            // WHY: The container and the unscoped fallback logger must share one live settings instance,
            // otherwise runtime GameLogFilter changes would only reach half of the call sites. The asset
            // itself is never registered: it stays the authoring source and must not be mutated at runtime.
            builder.RegisterInstance<IGameLogSettings>(instance: GameLogFilter.Settings);

            builder.RegisterAgentPrompts(manifest: agentPromptsManifest);
            // WHY right after the prompts: both apply in build callbacks, in registration order, so a role
            // definition's universal-prefix setting overrides the manifest's opt-out instead of the reverse.
            builder.RegisterAgentRoleDefinitions(definitions: RoleDefinitions);
            builder.RegisterCore();
            bool orchestratorMode = builder.RegisterOrchestratorMode(
                options: OrchestratorMode ?? new Ai.SubAgents.OrchestratorModeOptions
                {
                    Enabled = settings == null || settings.EnableOrchestratorMode
                },
                definitions: SubAgents ?? System.Array.Empty<Ai.SubAgents.SubAgentDefinition>());
            builder.RegisterRuntimeUi(options: RuntimeUiOptions);
            builder.RegisterCoreAiUiFocus();

            CoreAiLuaWorldModule module = ResolveLuaWorldModule();
            if (module != null)
                module.Register(builder: builder);
            else
                // WHY: no optional Lua world module resolved — register the legacy world-command
                // defaults directly so existing and new scenes without the module keep working. The legacy
                // Full flags are not passed: RegisterWorldCommands ignores them.
                builder.RegisterWorldCommands(worldPrefabRegistry: worldPrefabRegistry,
                    allowedLuaScenes: legacyLuaAllowedScenes);

            builder.RegisterLlmPipeline(settings: settings, routingManifest: llmRoutingManifest);
            builder.RegisterCoreAiDecisions(settings: Decisions);

            if (roleSkills is { Length: > 0 })
            {
                RoleSkillsBinding[] bindings = roleSkills;
                builder.RegisterBuildCallback(container =>
                {
                    AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();
                    foreach (RoleSkillsBinding binding in bindings)
                    {
                        if (binding?.skills == null || string.IsNullOrWhiteSpace(value: binding.roleId)) continue;

                        foreach (SkillSetAsset asset in binding.skills)
                            if (asset != null)
                                policy.AddSkillForRole(roleId: binding.roleId, skill: asset.BuildSkillSet());
                    }
                });
            }

            if (networkPeerBehaviour != null)
                builder.RegisterInstance<IAiNetworkPeer>(instance: networkPeerBehaviour);
            else
                builder.Register<DefaultSoloNetworkPeer>(lifetime: Lifetime.Singleton).As<IAiNetworkPeer>();

            builder.Register<IAuthorityHost>(c =>
                    new NetworkedAuthorityHost(peer: c.Resolve<IAiNetworkPeer>(), policy: aiNetworkExecutionPolicy),
                lifetime: Lifetime.Singleton);

            RegisterAgentMemoryScopeProvider(builder: builder, provider: ConfiguredAgentMemoryScopeProvider);
            RegisterConversationSummaryForCoreAiLifetimeScope(builder: builder, mode: agentMemoryPersistenceMode);

            builder.Register(c => new FileLuaScriptVersionStore(logger: c.Resolve<IGameLogger>()),
                    lifetime: Lifetime.Singleton)
                .As<ILuaScriptVersionStore>();
            builder.Register(c => new FileDataOverlayVersionStore(logger: c.Resolve<IGameLogger>()),
                    lifetime: Lifetime.Singleton)
                .As<IDataOverlayVersionStore>();
            // WHY: Persistent uses the file-backed store on all players (WebGL flushes through IDBFS).
            // SessionOnly swaps the private backing to process memory while keeping the same scoped facades.
            RegisterAgentMemoryStore(builder: builder, mode: agentMemoryPersistenceMode,
                maxChatHistoryMessages: chatHistoryMessageCap, maxTranscriptEntries: transcriptEntryCap);
            builder.RegisterCoreAiLook(settings: Look);
            builder.RegisterCoreAiChatOverlay(settings: ChatOverlay);
            builder.RegisterCoreAiNpcs(settings: Npcs);
            if (orchestratorMode && SubAgents == null)
                // WHY after the world commands: the default set reads its tools from the profiles those
                // installers fill in their build callbacks, which run in registration order.
                builder.RegisterCoreAiDefaultSubAgents(defaults: DefaultSubAgents);

            builder.RegisterEntryPoint<AiGameCommandRouter>();
            builder.RegisterEntryPoint<CoreAIGameEntryPoint>();
            builder.RegisterEntryPoint<WorldStateEntryPoint>();
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
            if (settings != null && ShouldRegisterLlmUnityAutostart(Application.platform))
            {
                builder.RegisterEntryPoint<LlmUnityAutostartEntryPoint>();
            }
#endif
        }

        internal static bool ShouldRegisterLlmUnityAutostart(RuntimePlatform platform)
        {
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
            return LocalModelPlatformSupport.IsSupported(platform);
#else
            return false;
#endif
        }

        private CoreAiLuaWorldModule ResolveLuaWorldModule()
        {
            if (luaWorldModule == null)
                luaWorldModule = GetComponentInChildren<CoreAiLuaWorldModule>(includeInactive: true);

            return luaWorldModule;
        }

        internal void SetLuaWorldModuleForMigration(CoreAiLuaWorldModule module)
        {
            luaWorldModule = module;
            if (module != null)
            {
                worldPrefabRegistry = null;
                legacyLuaAllowedScenes = System.Array.Empty<string>();
                legacyEnableFullLuaAccess = false;
                legacyEnableFullLuaPrivateAccess = false;
            }
        }

        internal void CopyLegacyLuaWorldConfigurationTo(CoreAiLuaWorldModule module)
        {
            if (module == null) throw new System.ArgumentNullException(paramName: nameof(module));

            module.ConfigureForMigration(
                prefabRegistry: worldPrefabRegistry,
                scenes: legacyLuaAllowedScenes,
                fullAccess: legacyEnableFullLuaAccess,
                fullPrivateAccess: legacyEnableFullLuaPrivateAccess);
        }

        /// <summary>
        /// Registers <see cref="IConversationSummaryStore"/> for this lifetime scope.
        /// <see cref="AgentMemoryPersistenceMode.Persistent"/> uses
        /// <c>CoreAI/ConversationSummaries</c> under <see cref="CoreAiStorageRoot.PersistentDataRoot"/> on EVERY
        /// player, WebGL included;
        /// <see cref="AgentMemoryPersistenceMode.SessionOnly"/> uses an in-memory backing.
        /// <para>
        /// WHY file-backed on WebGL too: the summary retells everything older than the history window.
        /// A session-only store meant an empty summary after a tab reload — the start of the lesson gone,
        /// and the next compaction paying an LLM call to summarize the same prefix again. The old
        /// objection ("synchronous file IO on WebGL goes to IndexedDB and stalls the loop") does not match
        /// the platform: <c>persistentDataPath</c> there is the tab's in-memory filesystem, the engine
        /// carries it to IndexedDB on its own, and <see cref="FileAgentMemoryStore"/> makes the same
        /// synchronous calls on WebGL every turn. The only thing the portable store lacked is the
        /// post-write durability check, supplied through the <c>afterWrite</c> hook.
        /// </para>
        /// </summary>
        internal static void RegisterConversationSummaryForCoreAiLifetimeScope(
            IContainerBuilder builder,
            AgentMemoryPersistenceMode mode = AgentMemoryPersistenceMode.Persistent)
        {
#if !UNITY_WEBGL
            builder.Register<ITokenCalibrationStore>(_ =>
                    new FileTokenCalibrationStore(
                        CoreAiStorageRoot.Combine("TokenCalibration", "scales.json"),
                        null),
                Lifetime.Singleton);
            const bool suppressDefaultTokenCalibrationStore = true;
#else
            const bool suppressDefaultTokenCalibrationStore = false;
#endif
            if (mode == AgentMemoryPersistenceMode.Persistent)
            {
                builder.Register(c =>
                            new FileConversationSummaryStore(
                                rootDirectory: CoreAiStorageRoot.Combine(CoreAiPersistentPaths.ConversationSummaries),
                                log: ResolveLogOrNull(c: c),
                                afterWrite: CoreAiWebGlPersistence.Sync,
                                token => CoreAiWebGlPersistence.SyncAsync(cancellationToken: token).AsTask()),
                        lifetime: Lifetime.Singleton)
                    .AsSelf();
                builder.Register<IConversationSummaryStore>(c =>
                        new ScopedConversationSummaryStoreDecorator(
                            inner: c.Resolve<FileConversationSummaryStore>(),
                            scopeProvider: c.Resolve<IAgentMemoryScopeProvider>()),
                    lifetime: Lifetime.Singleton);
            }
            else if (mode == AgentMemoryPersistenceMode.SessionOnly)
            {
                RegisterInMemoryConversationSummaryStore(builder: builder);
            }
            else
            {
                throw new System.ArgumentOutOfRangeException(paramName: nameof(mode), actualValue: mode,
                    message: "Unknown agent memory persistence mode.");
            }

            builder.RegisterCorePortable(
                suppressDefaultConversationSummaryStore: true,
                suppressDefaultAgentMemoryStore: true,
                suppressDefaultTokenCalibrationStore: suppressDefaultTokenCalibrationStore);
        }

        /// <summary>
        /// The host logger when the container has one. The file stores used to be handed <c>null</c>, so
        /// EVERY memory or conversation write failure in production vanished without a trace: there was no
        /// line in the log even where the code "wrote" one.
        /// </summary>
        private static ILog ResolveLogOrNull(IObjectResolver c)
        {
            return c.TryResolve(resolved: out ILog log) ? log : null;
        }

        private static void RegisterInMemoryConversationSummaryStore(IContainerBuilder builder)
        {
            builder.Register<InMemoryConversationSummaryStore>(lifetime: Lifetime.Singleton).AsSelf();
            builder.Register<IConversationSummaryStore>(c =>
                    new ScopedConversationSummaryStoreDecorator(
                        inner: c.Resolve<InMemoryConversationSummaryStore>(),
                        scopeProvider: c.Resolve<IAgentMemoryScopeProvider>()),
                lifetime: Lifetime.Singleton);
        }

        /// <summary>
        /// Registers a host provider before <see cref="CorePortableInstaller.RegisterCorePortable"/> adds its
        /// backward-compatible empty default. A non-null host instance therefore wins deterministically.
        /// </summary>
        internal static void RegisterAgentMemoryScopeProvider(
            IContainerBuilder builder,
            IAgentMemoryScopeProvider provider)
        {
            if (provider != null) builder.RegisterInstance<IAgentMemoryScopeProvider>(instance: provider);
        }

        /// <summary>
        /// Registers one file or in-memory backing according to <paramref name="mode"/>. The public
        /// <see cref="IAgentMemoryStore"/> and <see cref="IConversationTranscriptStore"/> resolve to dedicated
        /// scoped decorators; the selected store remains their shared private backing.
        /// Called from <see cref="Configure"/>; internal for EditMode DI tests.
        /// </summary>
        /// <param name="builder">Container builder.</param>
        /// <param name="mode">Backing selection.</param>
        /// <param name="maxChatHistoryMessages">Per-role chat message cap (see <see cref="SetConversationHistoryCaps"/>).</param>
        /// <param name="maxTranscriptEntries">Per-role transcript row cap.</param>
        internal static void RegisterAgentMemoryStore(
            IContainerBuilder builder,
            AgentMemoryPersistenceMode mode = AgentMemoryPersistenceMode.Persistent,
            int maxChatHistoryMessages = FileAgentMemoryStore.DefaultMaxChatHistoryMessages,
            int maxTranscriptEntries = FileAgentMemoryStore.DefaultMaxTranscriptEntries)
        {
            if (mode == AgentMemoryPersistenceMode.Persistent)
            {
                // WHY: Lambda registration: the ctor's optional string rootDirectory must not be injected.
                builder.Register(c => new FileAgentMemoryStore(
                            log: ResolveLogOrNull(c: c),
                            maxChatHistoryMessages: maxChatHistoryMessages,
                            maxTranscriptEntries: maxTranscriptEntries),
                        lifetime: Lifetime.Singleton)
                    .AsSelf();
                builder.Register<ScopedAgentMemoryStoreDecorator>(c =>
                            new ScopedAgentMemoryStoreDecorator(
                                inner: c.Resolve<FileAgentMemoryStore>(),
                                scopeProvider: c.Resolve<IAgentMemoryScopeProvider>(),
                                conversationSummaries: ResolveConversationSummaryStoreOrNull(c: c)),
                        lifetime: Lifetime.Singleton)
                    .As<IAgentMemoryStore>();
                builder.Register<IConversationTranscriptStore>(c =>
                        new ScopedConversationTranscriptStoreDecorator(
                            inner: c.Resolve<FileAgentMemoryStore>(),
                            scopeProvider: c.Resolve<IAgentMemoryScopeProvider>()),
                    lifetime: Lifetime.Singleton);
                return;
            }

            if (mode == AgentMemoryPersistenceMode.SessionOnly)
            {
                // WHY: Lambda registration: VContainer otherwise tries to inject the optional integer caps.
                builder.Register(_ => new InMemoryAgentMemoryStore(
                        maxChatHistoryMessages: maxChatHistoryMessages,
                        maxTranscriptEntries: maxTranscriptEntries), lifetime: Lifetime.Singleton)
                    .AsSelf();
                builder.Register<ScopedAgentMemoryStoreDecorator>(c =>
                            new ScopedAgentMemoryStoreDecorator(
                                inner: c.Resolve<InMemoryAgentMemoryStore>(),
                                scopeProvider: c.Resolve<IAgentMemoryScopeProvider>(),
                                conversationSummaries: ResolveConversationSummaryStoreOrNull(c: c)),
                        lifetime: Lifetime.Singleton)
                    .As<IAgentMemoryStore>();
                builder.Register<IConversationTranscriptStore>(c =>
                        new ScopedConversationTranscriptStoreDecorator(
                            inner: c.Resolve<InMemoryAgentMemoryStore>(),
                            scopeProvider: c.Resolve<IAgentMemoryScopeProvider>()),
                    lifetime: Lifetime.Singleton);
                return;
            }

            throw new System.ArgumentOutOfRangeException(paramName: nameof(mode), actualValue: mode,
                message: "Unknown agent memory persistence mode.");
        }

        /// <summary>
        /// The scoped <see cref="IConversationSummaryStore"/> of this scope, so that
        /// <see cref="IAgentMemoryStore.ClearChatHistory"/> also drops the summary derived from the erased
        /// turns. <c>null</c> when the container has no summary store (EditMode containers that register the
        /// memory store alone): a missing summary is nothing to clear, not a reason to fail every resolve.
        /// </summary>
        private static IConversationSummaryStore ResolveConversationSummaryStoreOrNull(IObjectResolver c)
        {
            return c.TryResolve(resolved: out IConversationSummaryStore summaries) ? summaries : null;
        }
    }
}
