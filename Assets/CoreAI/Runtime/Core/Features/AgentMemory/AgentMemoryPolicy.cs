using System;
using System.Collections.Generic;
using CoreAI.AgentMemory;
using CoreAI.Ai.SubAgents;

namespace CoreAI.Ai
{
    /// <summary>
    /// Mutable role policy for memory tools, chat history, prompt overlays, and per-role
    /// LLM behaviour overrides. A fresh policy holds the shipped <see cref="BuiltInRoleDefinitions"/>; tools
    /// reach a role directly (<see cref="AddToolForRole"/>) or through the tool profiles its definition lists
    /// (<see cref="AddToolToProfile(string, ILlmTool)"/>).
    /// </summary>
    public sealed partial class AgentMemoryPolicy
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, RoleMemoryConfig> _roleConfigs;
        private readonly Dictionary<string, List<ILlmTool>> _customTools = new();

        private readonly Dictionary<string, MutableSkillCatalog> _roleSkillCatalogs =
            new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, IAgentRuntimeContextProvider> _runtimeContextProviders = new();
        private IAiPromptContextProvider _projectContextProvider;

        /// <summary>World-project context source, read fresh for each turn.</summary>
        public IAiPromptContextProvider ProjectContextProvider
        {
            get => System.Threading.Volatile.Read(location: ref _projectContextProvider);
            set => System.Threading.Volatile.Write(location: ref _projectContextProvider, value: value);
        }

        /// <summary>Releases a project context registration if it still owns the slot.</summary>
        public void ClearProjectContextProvider(IAiPromptContextProvider provider) =>
            System.Threading.Interlocked.CompareExchange(location1: ref _projectContextProvider, value: null,
                comparand: provider);

        private static readonly MemoryLlmTool _memoryToolInstance = new();

        /// <summary>World history routes shared by this policy's tools and sub-agent orchestration.</summary>
        public SubAgentWorldHistoryRoutes WorldHistoryRoutes { get; } = new();

        /// <summary>
        /// Detached, fully validated role publication unit built by <see cref="AgentConfig"/>.
        /// Applied atomically by <see cref="ApplyPreparedRole"/>; a role is never partially visible.
        /// </summary>
        internal sealed class PreparedAgentRole
        {
            public string RoleId;
            public List<ILlmTool> Tools;
            public MemoryToolAction MemoryDefaultAction;
            public bool? AllowDuplicateToolCalls;
            public bool HasMemoryTool;
            public bool WithChatHistory;
            public int ContextWindowTokens;
            public bool PersistChatHistory;
            public int MaxChatHistoryMessages;
            public bool UseLlmContextCompaction;
            public int? MaxOutputTokens;
            public int? MaxToolCallRoundtrips;
            public float? Temperature;
            public LlmReasoningOptions? Reasoning;
            public LlmSamplingOptions Sampling;
            public ToolResultMemoryPolicy ToolResultMemory;
            public float? CompactionTriggerRatio;
            public bool OverrideUniversalPrefix;
            public bool? StreamingOverride;
            public string AdditionalPrompt;
            public MutableSkillCatalog LiveCatalog;

            /// <summary>Tool profiles the role draws tools from; empty detaches it from every profile.</summary>
            public List<string> ToolProfiles;

            /// <summary>Skills that came from <see cref="ToolProfiles"/> and were merged into the live catalog.</summary>
            public List<SkillSet> ProfileSkills;

            /// <summary>The agent mode the policy enforces for the role, or null when none is enforced.</summary>
            public AgentMode? EnforcedMode;

            /// <summary>Runtime switch of the role's builder skill authoring, or null when the role has none.</summary>
            public SkillAuthoringRuntime SkillAuthoring;
        }

        /// <summary>
        /// Atomically publishes a prepared role: tool list, role config, prompt overlay, streaming
        /// override, and skill catalog registration happen under a single lock with no awaits or
        /// callbacks inside. The same live catalog instance backs role lookup and agent proxies;
        /// unrelated runtime context providers are left untouched.
        /// </summary>
        internal void ApplyPreparedRole(PreparedAgentRole prepared)
        {
            if (prepared == null) throw new ArgumentNullException(paramName: nameof(prepared));

            string roleId = (prepared.RoleId ?? "").Trim();
            if (roleId.Length == 0)
                throw new ArgumentException(message: "Role id is missing.", paramName: nameof(prepared));

            lock (_lock)
            {
                if (prepared.LiveCatalog != null)
                    _roleSkillCatalogs[key: roleId] = prepared.LiveCatalog;
                else
                    _roleSkillCatalogs.Remove(key: roleId);

                if (prepared.Tools == null || prepared.Tools.Count == 0)
                    _customTools.Remove(key: roleId);
                else
                    _customTools[key: roleId] = prepared.Tools;

                ConfigureRole(roleId: roleId, useMemoryTool: null,
                    defaultAction: prepared.MemoryDefaultAction,
                    allowDuplicateToolCalls: prepared.AllowDuplicateToolCalls);
                if (prepared.Tools == null || prepared.Tools.Count == 0 || !prepared.HasMemoryTool)
                    DisableMemoryTool(roleId: roleId);

                ConfigureChatHistory(roleId: roleId, enabled: prepared.WithChatHistory,
                    tokens: prepared.ContextWindowTokens, persist: prepared.PersistChatHistory,
                    maxChatHistoryMessages: prepared.MaxChatHistoryMessages);
                ConfigureLlmContextCompaction(roleId: roleId, enabled: prepared.UseLlmContextCompaction);
                SetMaxOutputTokens(roleId: roleId, maxOutputTokens: prepared.MaxOutputTokens);
                SetMaxToolCallRoundtrips(roleId: roleId, maxRoundtrips: prepared.MaxToolCallRoundtrips);
                SetTemperature(roleId: roleId, temperature: prepared.Temperature);
                SetReasoning(roleId: roleId, reasoning: prepared.Reasoning);
                SetSampling(roleId: roleId, sampling: prepared.Sampling);
                SetToolResultMemoryPolicy(roleId: roleId, policy: prepared.ToolResultMemory);
                SetCompactionTriggerRatio(roleId: roleId, ratio: prepared.CompactionTriggerRatio);

                if (prepared.OverrideUniversalPrefix)
                    _overrideUniversalPrefix.Add(item: roleId);
                else
                    _overrideUniversalPrefix.Remove(item: roleId);

                if (prepared.StreamingOverride.HasValue)
                    _streamingOverrides[key: roleId] = prepared.StreamingOverride.Value;
                else
                    _streamingOverrides.Remove(key: roleId);

                if (!string.IsNullOrWhiteSpace(value: prepared.AdditionalPrompt))
                    _additionalSystemPrompts[key: roleId] = prepared.AdditionalPrompt.Trim();
                else
                    _additionalSystemPrompts.Remove(key: roleId);

                // WHY profiles follow the builder: an AgentBuilder for a role has always REPLACED its tools,
                // installer tools included, so a role built without WithToolProfile keeps today's meaning and
                // is detached from the profiles its definition listed.
                SetRoleToolProfilesLocked(roleId: roleId,
                    profileIds: RoleDefinition.NormalizeProfileIds(profileIds: prepared.ToolProfiles));
                _roleInlineSkills.Remove(key: roleId);
                if (prepared.LiveCatalog != null && prepared.ProfileSkills != null && prepared.ProfileSkills.Count > 0)
                    _derivedSkills[key: roleId] = new List<SkillSet>(collection: prepared.ProfileSkills);
                else
                    _derivedSkills.Remove(key: roleId);

                if (prepared.EnforcedMode.HasValue)
                    _enforcedModes[key: roleId] = prepared.EnforcedMode.Value;
                else
                    _enforcedModes.Remove(key: roleId);

                PublishBuilderSkillAuthoringLocked(roleId: roleId, runtime: prepared.SkillAuthoring);
            }
        }

        /// <summary>Copies direct tool references without invoking user tool metadata.</summary>
        internal IReadOnlyList<ILlmTool> SnapshotCustomToolsForPreparation(string roleId)
        {
            lock (_lock)
            {
                return _customTools.TryGetValue(key: roleId.Trim(), value: out List<ILlmTool> tools)
                    ? new List<ILlmTool>(collection: tools)
                    : Array.Empty<ILlmTool>();
            }
        }

        /// <summary>
        /// Replaces the direct tool list for a role; pass an empty list to clear custom tools. The role is also
        /// detached from its tool profiles, so the list passed here is the whole tool set (plus the memory tool
        /// and skill meta-tools); use <see cref="AddToolForRole"/> to add a tool next to the profile tools.
        /// </summary>
        public void SetToolsForRole(string roleId, IReadOnlyList<ILlmTool> tools)
        {
            roleId = roleId?.Trim();
            lock (_lock)
            {
                if (roleId != null) SetRoleToolProfilesLocked(roleId: roleId, profileIds: null);

                List<ILlmTool> replacement = tools == null
                    ? new List<ILlmTool>()
                    : new List<ILlmTool>(collection: tools);

                if (_externalSkillCatalogs.TryGetValue(key: roleId, value: out ILiveSkillCatalog external))
                {
                    RemoveSkillMetaTools(tools: replacement);
                    replacement.Add(item: ReadSkillLlmTool.Create(skills: external));
                    replacement.Add(item: CallSkillToolLlmTool.Create(skills: external,
                        directToolsProvider: DirectToolsProviderFor(roleId: roleId)));
                }
                else if (_roleSkillCatalogs.TryGetValue(key: roleId, value: out MutableSkillCatalog catalog))
                {
                    RemoveSkillMetaTools(tools: replacement);
                    replacement.Add(item: ReadSkillLlmTool.Create(skills: catalog));
                    replacement.Add(item: CallSkillToolLlmTool.Create(skills: catalog,
                        directToolsProvider: DirectToolsProviderFor(roleId: roleId)));
                }
                else
                {
                    // WHY: an agent built with WithSkill() but WITHOUT skill authoring registers no
                    // live catalog — its read_skill / call_skill_tool were appended through
                    // AddToolForRole. Replacing the role's tools then dropped both, and every skill
                    // the agent was built with silently stopped being callable: call_skill_tool
                    // answers a missing tool with an ordinary RESULT, so the model reads "not found",
                    // apologises in prose and moves on, with nothing thrown and nothing logged.
                    // Carrying the existing proxies across keeps skills reachable for the whole life
                    // of the role, whatever a host does to its tool list afterwards.
                    List<ILlmTool> carried = CarriedSkillMetaTools(roleId: roleId, replacement: replacement);
                    if (carried.Count > 0)
                    {
                        RemoveSkillMetaTools(tools: replacement);
                        replacement.AddRange(collection: carried);
                    }
                }

                if (replacement.Count == 0)
                    _customTools.Remove(key: roleId);
                else
                    _customTools[key: roleId] = replacement;
            }
        }

        /// <summary>True for the two skill proxies that must never be lost from a role.</summary>
        private static bool IsSkillMetaTool(ILlmTool tool)
        {
            return tool != null &&
                   (string.Equals(a: tool.Name, b: "read_skill", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a: tool.Name, b: "call_skill_tool",
                        comparisonType: StringComparison.OrdinalIgnoreCase));
        }

        private static void RemoveSkillMetaTools(List<ILlmTool> tools)
        {
            tools.RemoveAll(match: IsSkillMetaTool);
        }

        /// <summary>
        /// The role's currently registered skill proxies, preferring any the caller already supplied.
        /// </summary>
        private List<ILlmTool> CarriedSkillMetaTools(string roleId, List<ILlmTool> replacement)
        {
            List<ILlmTool> carried = new();
            foreach (ILlmTool tool in replacement)
                if (IsSkillMetaTool(tool: tool))
                    carried.Add(item: tool);

            if (carried.Count > 0) return carried;

            if (roleId != null && _customTools.TryGetValue(key: roleId, value: out List<ILlmTool> existing))
                foreach (ILlmTool tool in existing)
                    if (IsSkillMetaTool(tool: tool))
                        carried.Add(item: tool);

            return carried;
        }

        /// <summary>What <see cref="AddOrReplaceToolForRole"/> changed in a role's tool list.</summary>
        public enum ToolRegistrationChange
        {
            /// <summary>Nothing changed: invalid arguments, or this very tool instance was already registered.</summary>
            None = 0,

            /// <summary>The tool was appended; the role had no tool with that name.</summary>
            Added = 1,

            /// <summary>A tool with the same name was replaced in place, keeping its position.</summary>
            Replaced = 2
        }

        /// <summary>
        /// Adds a single tool to a role's tool list (e.g. the <c>read_skill</c> meta-tool), replacing a tool of the
        /// same <see cref="ILlmTool.Name"/> (ordinal) instead of appending a duplicate. If no tools exist for the
        /// role yet, a new list is created. Use <see cref="AddOrReplaceToolForRole"/> to learn what changed.
        /// </summary>
        public void AddToolForRole(string roleId, ILlmTool tool)
        {
            AddOrReplaceToolForRole(roleId: roleId, tool: tool);
        }

        /// <summary>
        /// Adds <paramref name="tool"/> to <paramref name="roleId"/>, or replaces the registered tool with the same
        /// name (ordinal) in place. Repeated registrations of one tool - e.g. <c>CoreAi.RegisterGameStateTool()</c>
        /// in <c>OnEnable</c> - therefore keep exactly one function per name: strict providers reject a request that
        /// declares a name twice. A tool with an empty name is always appended.
        /// </summary>
        public ToolRegistrationChange AddOrReplaceToolForRole(string roleId, ILlmTool tool)
        {
            if (string.IsNullOrWhiteSpace(value: roleId) || tool == null) return ToolRegistrationChange.None;

            roleId = roleId.Trim();
            lock (_lock)
            {
                if (!_customTools.TryGetValue(key: roleId, value: out List<ILlmTool> list))
                {
                    list = new List<ILlmTool>();
                    _customTools[key: roleId] = list;
                }

                string name = tool.Name;
                if (string.IsNullOrEmpty(value: name))
                {
                    list.Add(item: tool);
                    return ToolRegistrationChange.Added;
                }

                int first = -1;
                bool removedDuplicates = false;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[index: i] == null || !string.Equals(a: list[index: i].Name, b: name,
                            comparisonType: StringComparison.Ordinal)) continue;

                    if (first >= 0)
                    {
                        list.RemoveAt(index: first);
                        removedDuplicates = true;
                    }

                    first = i;
                }

                if (first < 0)
                {
                    list.Add(item: tool);
                    return ToolRegistrationChange.Added;
                }

                if (ReferenceEquals(objA: list[index: first], objB: tool))
                    return removedDuplicates ? ToolRegistrationChange.Replaced : ToolRegistrationChange.None;

                list[index: first] = tool;
                return ToolRegistrationChange.Replaced;
            }
        }

        /// <summary>
        /// Adds a skill to the role's on-demand catalog. The first skill for a role creates the
        /// catalog and registers the <c>read_skill</c> / <c>call_skill_tool</c> meta-tools; every
        /// later call only appends — the meta-tools read from a live catalog, so skills added at
        /// any point (even mid-session) are immediately readable. A skill with an existing name
        /// replaces the previous one. This is the code-path counterpart of assigning
        /// SkillSetAssets in the inspector; build the <see cref="SkillSet"/> from code, a text
        /// file (<see cref="SkillSet.FromFile"/>), or loaded content
        /// (<see cref="SkillSet.FromTextContent"/>).
        /// </summary>
        public void AddSkillForRole(string roleId, SkillSet skill)
        {
            if (string.IsNullOrWhiteSpace(value: roleId) || skill == null) return;

            roleId = roleId.Trim();
            MutableSkillCatalog catalog;
            bool createdCatalog = false;
            lock (_lock)
            {
                if (!_roleSkillCatalogs.TryGetValue(key: roleId, value: out catalog))
                {
                    catalog = new MutableSkillCatalog();
                    _roleSkillCatalogs[key: roleId] = catalog;
                    createdCatalog = true;
                }
            }

            catalog.AddOrReplace(skill: skill);
            if (createdCatalog) RegisterSkillCatalogTools(roleId: roleId, host: catalog);
        }

        /// <summary>
        /// Callback that reports the role's own top-level tools to <c>call_skill_tool</c>.
        /// </summary>
        /// <remarks>
        /// A callback rather than a list because the meta-tool is registered while the role's tools are
        /// still being assembled — a snapshot taken here would miss every tool added afterwards. It is
        /// only consulted when a name misses the skill catalog, so the lock is never taken on the
        /// normal path (and never while this one is already held: the call happens during a tool
        /// invocation, long after registration).
        /// </remarks>
        private Func<IReadOnlyList<ILlmTool>> DirectToolsProviderFor(string roleId)
        {
            string capturedRoleId = roleId;
            return () => GetToolsForRole(roleId: capturedRoleId);
        }

        /// <summary>
        /// Returns a snapshot of the skills registered for <paramref name="roleId"/> (empty when the role
        /// has none). Exposed so out-of-band surfaces — e.g. the MCP server's <c>read_skill</c> tool —
        /// can serve the SAME skill reference the in-game agent gets from its <c>read_skill</c> catalog,
        /// keeping one source of truth instead of duplicating the docs.
        /// </summary>
        public IReadOnlyList<SkillSet> GetSkillsForRole(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return Array.Empty<SkillSet>();

            roleId = roleId.Trim();
            ILiveSkillCatalog external;
            lock (_lock)
            {
                _externalSkillCatalogs.TryGetValue(key: roleId, value: out external);
            }

            if (external != null) return new List<SkillSet>(collection: external);
            lock (_lock)
            {
                if (_roleSkillCatalogs.TryGetValue(key: roleId, value: out MutableSkillCatalog catalog))
                    return new List<SkillSet>(collection: catalog);
            }

            return Array.Empty<SkillSet>();
        }

        /// <summary>Registers a runtime context provider for a single role.</summary>
        public void SetRuntimeContextProvider(string roleId, IAgentRuntimeContextProvider provider)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                if (provider == null)
                {
                    _runtimeContextProviders.Remove(key: roleId);
                    return;
                }

                _runtimeContextProviders[key: roleId] = provider;
            }
        }

        /// <summary>Clears the runtime context provider for a single role.</summary>
        public void ClearRuntimeContextProvider(string roleId)
        {
            if (!string.IsNullOrWhiteSpace(value: roleId))
                lock (_lock)
                {
                    _runtimeContextProviders.Remove(key: roleId.Trim());
                }
        }

        /// <summary>Returns the runtime context provider for a role, when configured.</summary>
        public bool TryGetRuntimeContextProvider(string roleId, out IAgentRuntimeContextProvider provider)
        {
            provider = null;
            if (string.IsNullOrWhiteSpace(value: roleId)) roleId = BuiltInAgentRoleIds.Agent;

            lock (_lock)
            {
                return _runtimeContextProviders.TryGetValue(key: roleId.Trim(), value: out provider);
            }
        }

        /// <summary>Per-role memory, history, and LLM override settings.</summary>
        public struct RoleMemoryConfig
        {
            /// <summary>Whether the built-in memory tool is available for the role.</summary>
            public bool UseMemoryTool;

            /// <summary>Default memory action when the role uses the memory tool.</summary>
            public MemoryToolAction DefaultAction;

            /// <summary>Allow duplicate tool calls.</summary>
            public bool? AllowDuplicateToolCalls;

            /// <summary>
            /// With chat history. Enabled by default for continuity, but still capped because raw
            /// chat consumes prompt tokens faster than compact MemoryTool facts.
            /// </summary>
            public bool WithChatHistory;

            /// <summary>Persist chat history.</summary>
            public bool PersistChatHistory;

            /// <summary>
            /// Per-role context window in tokens; 0 = inherit the global ICoreAISettings.ContextWindowTokens (default 128K).
            /// Set explicitly only to override a single role.
            /// </summary>
            public int ContextTokens;

            /// <summary>
            /// Messages since the last summary after which the conversation is compacted even below the token threshold;
            /// 0 compacts by tokens only. Nothing is cut at this count: the history only grows between compactions.
            /// </summary>
            public int MaxChatHistoryMessages;

            /// <summary>Per-role LLM response token cap; null = use per-call/global/provider fallback.</summary>
            public int? MaxOutputTokens;

            /// <summary>
            /// Per-role tool-call roundtrip cap. <c>null</c> = inherit per-call/global
            /// <see cref="ICoreAISettings.MaxToolCallRoundtrips"/>; <c>0</c> = UNLIMITED (no safety valve);
            /// positive = that cap. Set via <see cref="AgentBuilder.WithMaxToolCallRoundtrips"/>.
            /// </summary>
            public int? MaxToolCallRoundtrips;

            /// <summary>Controls how observed tool results are persisted into chat history.</summary>
            public ToolResultMemoryPolicy ToolResultMemory;

            /// <summary>
            /// Per-role sampling temperature override; null = use global <see cref="ICoreAISettings.Temperature"/>.
            /// Set via <see cref="AgentBuilder.WithTemperature"/>.
            /// </summary>
            public float? Temperature;

            public LlmReasoningOptions? Reasoning;
            public LlmSamplingOptions Sampling;

            /// <summary>
            /// When true, the role compacts its history automatically at the threshold (with the global
            /// <see cref="ICoreAISettings.EnableConversationHistorySummarization"/>); false takes the fallback window instead.
            /// When false, only deterministic truncation/summary applies. Built-in <see cref="BuiltInAgentRoleIds.Agent"/> defaults to false.
            /// </summary>
            public bool UseLlmContextCompaction;

            /// <summary>
            /// Per-role compaction trigger ratio; null = use global <see cref="ICoreAISettings.ConversationCompactionTriggerRatio"/>.
            /// Valid values are greater than 0 and less than or equal to 1.
            /// </summary>
            public float? CompactionTriggerRatio;

            /// <summary>Preserves the original constructor signature for existing compiled hosts.</summary>
            public RoleMemoryConfig(bool useMemoryTool, MemoryToolAction defaultAction,
                bool withChatHistory, bool persistChatHistory, int contextTokens,
                bool? allowDuplicateToolCalls, int maxChatHistoryMessages, int? maxOutputTokens,
                bool useLlmContextCompaction, float? temperature,
                ToolResultMemoryPolicy toolResultMemory, float? compactionTriggerRatio)
                : this(useMemoryTool: useMemoryTool, defaultAction: defaultAction, withChatHistory: withChatHistory,
                    persistChatHistory: persistChatHistory, contextTokens: contextTokens,
                    allowDuplicateToolCalls: allowDuplicateToolCalls, maxChatHistoryMessages: maxChatHistoryMessages,
                    maxOutputTokens: maxOutputTokens, useLlmContextCompaction: useLlmContextCompaction,
                    temperature: temperature, toolResultMemory: toolResultMemory,
                    compactionTriggerRatio: compactionTriggerRatio, reasoning: null, sampling: null)
            {
            }

            public RoleMemoryConfig(bool useMemoryTool = true, MemoryToolAction defaultAction = MemoryToolAction.Append,
                bool withChatHistory = true, bool persistChatHistory = false, int contextTokens = 0,
                bool? allowDuplicateToolCalls = null, int maxChatHistoryMessages = 30, int? maxOutputTokens = null,
                bool useLlmContextCompaction = true, float? temperature = null,
                ToolResultMemoryPolicy toolResultMemory = ToolResultMemoryPolicy.Full,
                float? compactionTriggerRatio = null,
                LlmReasoningOptions? reasoning = null, LlmSamplingOptions sampling = null)
            {
                UseMemoryTool = useMemoryTool;
                DefaultAction = defaultAction;
                WithChatHistory = withChatHistory;
                PersistChatHistory = persistChatHistory;
                ContextTokens = contextTokens;
                AllowDuplicateToolCalls = allowDuplicateToolCalls;
                MaxChatHistoryMessages = maxChatHistoryMessages;
                MaxOutputTokens = maxOutputTokens;
                UseLlmContextCompaction = useLlmContextCompaction;
                Temperature = temperature;
                Reasoning = reasoning;
                Sampling = sampling;
                ToolResultMemory = toolResultMemory;
                CompactionTriggerRatio = NormalizeCompactionTriggerRatio(ratio: compactionTriggerRatio);
                MaxToolCallRoundtrips = null;
            }
        }

        public void ConfigureChatHistory(string roleId, bool enabled, int tokens, bool persist,
            int maxChatHistoryMessages = 30)
        {
            roleId = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            lock (_lock)
            {
                if (!_roleConfigs.TryGetValue(key: roleId, value: out RoleMemoryConfig c))
                    c = new RoleMemoryConfig(useMemoryTool: true, defaultAction: MemoryToolAction.Append);

                c.WithChatHistory = enabled;
                c.ContextTokens = tokens;
                c.PersistChatHistory = persist;
                c.MaxChatHistoryMessages = maxChatHistoryMessages;
                _roleConfigs[key: roleId] = c;
            }
        }

        /// <summary>
        /// Per-role switch for automatic compaction (with the global <see cref="ICoreAISettings.EnableConversationHistorySummarization"/>);
        /// <c>/compact</c> and <see cref="IAiOrchestrationService.CompactConversationAsync"/> work either way.
        /// </summary>
        public void ConfigureLlmContextCompaction(string roleId, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig c = GetRoleConfigLocked(roleId: roleId);
                c.UseLlmContextCompaction = enabled;
                _roleConfigs[key: roleId] = c;
            }
        }


        /// <summary>Creates a policy holding the shipped <see cref="BuiltInRoleDefinitions"/>.</summary>
        public AgentMemoryPolicy()
        {
            _roleConfigs = new Dictionary<string, RoleMemoryConfig>();
            foreach (RoleDefinition definition in BuiltInRoleDefinitions.CreateAll())
                ApplyRoleDefinition(definition: definition);
        }

        /// <summary>
        /// Creates a policy holding the shipped built-in definitions, then applies <paramref name="definitions"/>
        /// over them in order, so a host definition for a built-in role replaces the shipped one.
        /// </summary>
        /// <remarks>
        /// A factory rather than a constructor on purpose: VContainer builds this type with its widest
        /// constructor, and a parameterised one would change how every container resolves the policy.
        /// </remarks>
        public static AgentMemoryPolicy Create(IEnumerable<RoleDefinition> definitions)
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinitions(definitions: definitions);
            return policy;
        }

        /// <summary>
        /// Returns whether the built-in memory tool should be available for the role.
        /// </summary>
        public bool IsMemoryEnabled(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) roleId = BuiltInAgentRoleIds.Agent;

            roleId = roleId.Trim();

            lock (_lock)
            {
                if (_roleConfigs.TryGetValue(key: roleId, value: out RoleMemoryConfig config))
                    return config.UseMemoryTool;
            }

            return true;
        }

        /// <summary>
        /// Returns <c>true</c> when the role has an explicit policy entry.
        /// Use this to distinguish explicit registration from implicit defaulting.
        /// </summary>
        public bool HasRole(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            roleId = roleId.Trim();

            lock (_lock)
            {
                return _roleConfigs.ContainsKey(key: roleId);
            }
        }

        /// <summary>
        /// Returns a snapshot of role ids currently configured on this policy.
        /// Includes built-in roles and any roles registered through <see cref="AgentConfig.ApplyToPolicy"/>.
        /// </summary>
        public IReadOnlyList<string> GetKnownRoleIds()
        {
            lock (_lock)
            {
                List<string> roleIds = new(collection: _roleConfigs.Keys);
                roleIds.Sort(comparer: StringComparer.Ordinal);
                return roleIds;
            }
        }

        /// <summary>
        /// Returns the effective role configuration, falling back to Creator defaults for empty role ids.
        /// </summary>
        public RoleMemoryConfig GetRoleConfig(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) roleId = BuiltInAgentRoleIds.Agent;

            roleId = roleId.Trim();

            lock (_lock)
            {
                return GetRoleConfigLocked(roleId: roleId);
            }
        }

        /// <summary>Internal helper called under <see cref="_lock"/>.</summary>
        private RoleMemoryConfig GetRoleConfigLocked(string roleId)
        {
            if (_roleConfigs.TryGetValue(key: roleId, value: out RoleMemoryConfig config)) return config;

            return new RoleMemoryConfig(useMemoryTool: true, defaultAction: MemoryToolAction.Append);
        }

        /// <summary>
        /// Updates memory-tool and duplicate-call settings for a role while preserving other role options.
        /// </summary>
        public void ConfigureRole(
            string roleId,
            bool? useMemoryTool = null,
            MemoryToolAction? defaultAction = null,
            bool? allowDuplicateToolCalls = null)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();

            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);

                _roleConfigs[key: roleId] = new RoleMemoryConfig
                {
                    UseMemoryTool = useMemoryTool ?? existing.UseMemoryTool,
                    DefaultAction = defaultAction ?? existing.DefaultAction,
                    AllowDuplicateToolCalls = allowDuplicateToolCalls ?? existing.AllowDuplicateToolCalls,
                    WithChatHistory = existing.WithChatHistory,
                    PersistChatHistory = existing.PersistChatHistory,
                    ContextTokens = existing.ContextTokens,
                    MaxChatHistoryMessages = existing.MaxChatHistoryMessages,
                    MaxOutputTokens = existing.MaxOutputTokens,
                    MaxToolCallRoundtrips = existing.MaxToolCallRoundtrips,
                    ToolResultMemory = existing.ToolResultMemory,
                    Temperature = existing.Temperature,
                    Reasoning = existing.Reasoning,
                    Sampling = existing.Sampling,
                    UseLlmContextCompaction = existing.UseLlmContextCompaction,
                    CompactionTriggerRatio = existing.CompactionTriggerRatio
                };
            }
        }

        /// <summary>
        /// Set a per-role LLM response token cap. <c>null</c> or negative clears the override;
        /// <c>0</c> = explicitly unlimited (kept and propagated to the request as 0);
        /// a positive value caps the response.
        /// </summary>
        public void SetMaxOutputTokens(string roleId, int? maxOutputTokens)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.MaxOutputTokens = maxOutputTokens.HasValue && maxOutputTokens.Value >= 0
                    ? maxOutputTokens.Value
                    : null;
                _roleConfigs[key: roleId] = existing;
            }
        }

        /// <summary>
        /// Set a per-role tool-call roundtrip cap. <c>null</c> clears the override (inherit per-call/global);
        /// <c>0</c> means UNLIMITED; a positive value caps the loop. Negative values are treated as cleared.
        /// </summary>
        public void SetMaxToolCallRoundtrips(string roleId, int? maxRoundtrips)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.MaxToolCallRoundtrips = maxRoundtrips.HasValue && maxRoundtrips.Value >= 0
                    ? maxRoundtrips.Value
                    : null;
                _roleConfigs[key: roleId] = existing;
            }
        }

        /// <summary>Sets per-role reasoning overrides; null clears them.</summary>
        public void SetReasoning(string roleId, LlmReasoningOptions? reasoning)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.Reasoning = reasoning;
                _roleConfigs[key: roleId] = existing;
            }
        }

        /// <summary>Sets per-role sampling overrides; null clears them.</summary>
        public void SetSampling(string roleId, LlmSamplingOptions sampling)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.Sampling = sampling;
                _roleConfigs[key: roleId] = existing;
            }
        }

        /// <summary>
        /// Set a per-role sampling temperature override. Null clears the override (falls back to global).
        /// </summary>
        public void SetTemperature(string roleId, float? temperature)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.Temperature = temperature;
                _roleConfigs[key: roleId] = existing;
            }
        }

        /// <summary>
        /// Set how tool results are persisted into chat history for a role.
        /// </summary>
        public void SetToolResultMemoryPolicy(string roleId, ToolResultMemoryPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.ToolResultMemory = policy;
                _roleConfigs[key: roleId] = existing;
            }
        }

        /// <summary>
        /// Set a per-role compaction trigger ratio. Null or invalid values clear the override.
        /// </summary>
        public void SetCompactionTriggerRatio(string roleId, float? ratio)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                RoleMemoryConfig existing = GetRoleConfigLocked(roleId: roleId);
                existing.CompactionTriggerRatio = NormalizeCompactionTriggerRatio(ratio: ratio);
                _roleConfigs[key: roleId] = existing;
            }
        }

        private static float? NormalizeCompactionTriggerRatio(float? ratio)
        {
            if (!ratio.HasValue) return null;

            float value = ratio.Value;
            if (value <= 0f || value > 1f || float.IsNaN(f: value) || float.IsInfinity(f: value)) return null;

            return value;
        }

        /// <summary>
        /// Enables the built-in memory tool for a role.
        /// </summary>
        public void EnableMemoryTool(string roleId)
        {
            ConfigureRole(roleId: roleId, useMemoryTool: true);
        }

        /// <summary>
        /// Disables the built-in memory tool for a role.
        /// </summary>
        public void DisableMemoryTool(string roleId)
        {
            ConfigureRole(roleId: roleId, useMemoryTool: false);
        }

        /// <summary>
        /// Enables or disables the built-in memory tool for every built-in role.
        /// </summary>
        public void SetMemoryToolForAll(bool enabled)
        {
            foreach (string roleId in BuiltInAgentRoleIds.AllBuiltInRoles)
                ConfigureRole(roleId: roleId, useMemoryTool: enabled);
        }

        /// <summary>
        /// Returns whether memory instructions/tools should be injected for a role.
        /// </summary>
        public bool ShouldInjectMemory(string roleId)
        {
            return IsMemoryEnabled(roleId: roleId);
        }

        /// <summary>
        /// Returns the effective tools for a role: the built-in memory tool when enabled, then the tools of the
        /// role's tool profiles, then its direct tools (a direct tool wins over a profile tool of the same name),
        /// filtered by the role's <see cref="AgentToolMode"/> (<see cref="SetToolMode"/>). A role whose
        /// <see cref="AgentMode.ChatOnly"/> mode is enforced gets none.
        /// </summary>
        public IReadOnlyList<ILlmTool> GetToolsForRole(string roleId)
        {
            return GetToolsForRole(roleId: roleId, pruneUnusedSkillProxies: true);
        }

        private IReadOnlyList<ILlmTool> GetToolsForRole(string roleId, bool pruneUnusedSkillProxies)
        {
            roleId = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            List<PendingProfileTool> missing = CollectMissingProfileTools(roleId: roleId);
            if (missing != null) MaterializeProfileTools(roleId: roleId, missing: missing);

            bool warnUnknown;
            IReadOnlyList<ILlmTool> result;
            lock (_lock)
            {
                List<ILlmTool> tools = new();

                bool hasCustom = _customTools.TryGetValue(key: roleId, value: out List<ILlmTool> custom) &&
                                 custom != null && custom.Count > 0;
                warnUnknown = ShouldWarnUnknownRoleLocked(roleId: roleId);
                if (IsChatOnlyEnforcedLocked(roleId: roleId))
                {
                    result = Array.Empty<ILlmTool>();
                }
                else
                {
                    List<ILlmTool> fromProfiles =
                        ResolveProfileToolsLocked(roleId: roleId, directTools: hasCustom ? custom : null);
                    bool hasMemory = (hasCustom && ListContainsMemoryTool(list: custom)) ||
                                     ListContainsMemoryTool(list: fromProfiles);
                    if (IsMemoryEnabledLocked(roleId: roleId) && !hasMemory) tools.Add(item: _memoryToolInstance);

                    tools.AddRange(collection: fromProfiles);
                    if (hasCustom) tools.AddRange(collection: custom);
                    result = tools;
                }
            }

            if (warnUnknown) WarnUnknownRole(roleId: roleId);

            // WHY: with no skill tool to reach, call_skill_tool was only a second door into the role's own tools (a
            // model used it to repeat a manage_mods call the duplicate guard had answered), also on a role that
            // authors skills: a skill can only list tools the role already calls directly, and the first skill with
            // tools brings the proxy back from the next turn. A read_skill over an empty catalog only costs tokens,
            // except on an authoring role, which reads what it writes in the same turn. Pruned outside the lock
            // because a live catalog may read its store to answer.
            if (pruneUnusedSkillProxies && result is List<ILlmTool> list)
            {
                bool authors = list.Exists(tool => tool != null &&
                                                   string.Equals(a: tool.Name, b: "manage_skills",
                                                       comparisonType: StringComparison.Ordinal));
                list.RemoveAll(tool => CallSkillToolLlmTool.OffersNoSkillTools(tool: tool) ||
                                       (!authors && ReadSkillLlmTool.OffersNoSkills(tool: tool)));
            }

            result = ApplyToolMode(roleId: roleId, tools: result);
            return result is List<ILlmTool> { Count: 0 } ? Array.Empty<ILlmTool>() : result;
        }

        /// <summary>Check memory enabled under <see cref="_lock"/>.</summary>
        private bool IsMemoryEnabledLocked(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) roleId = BuiltInAgentRoleIds.Agent;

            roleId = roleId.Trim();
            return _roleConfigs.TryGetValue(key: roleId, value: out RoleMemoryConfig config)
                ? config.UseMemoryTool
                : true;
        }

        private static bool ListContainsMemoryTool(List<ILlmTool> list)
        {
            foreach (ILlmTool t in list)
                if (t != null && string.Equals(a: t.Name, b: "memory",
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private readonly Dictionary<string, string> _additionalSystemPrompts = new();

        private readonly HashSet<string> _overrideUniversalPrefix = new();
        private readonly HashSet<string> _persistedChatSessions = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, bool> _streamingOverrides = new();

        /// <summary>
        /// Replaces the extra system-prompt suffix for a role, or clears it when the value is blank.
        /// </summary>
        public void SetAdditionalSystemPrompt(string roleId, string prompt)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();

            lock (_lock)
            {
                if (string.IsNullOrWhiteSpace(value: prompt))
                    _additionalSystemPrompts.Remove(key: roleId);
                else
                    _additionalSystemPrompts[key: roleId] = prompt.Trim();
            }
        }

        /// <summary>
        /// Returns the extra system-prompt suffix configured for a role.
        /// </summary>
        public bool TryGetAdditionalSystemPrompt(string roleId, out string prompt)
        {
            prompt = null;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                return _additionalSystemPrompts.TryGetValue(key: roleId.Trim(), value: out prompt);
            }
        }

        /// <summary>
        /// Controls whether a role opts out of the global universal system prompt prefix.
        /// </summary>
        public void SetOverrideUniversalPrefix(string roleId, bool shouldOverride)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();

            lock (_lock)
            {
                if (shouldOverride)
                    _overrideUniversalPrefix.Add(item: roleId);
                else
                    _overrideUniversalPrefix.Remove(item: roleId);
            }
        }

        /// <summary>
        /// Returns whether a role skips the global universal system prompt prefix.
        /// </summary>
        public bool IsUniversalPrefixOverridden(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                return _overrideUniversalPrefix.Contains(item: roleId.Trim());
            }
        }

        /// <summary>
        /// Applies a per-role streaming override; <c>null</c> clears the override and uses
        /// <see cref="ICoreAISettings.EnableStreaming"/>.
        /// </summary>
        public void SetStreamingEnabled(string roleId, bool? enabled)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();

            lock (_lock)
            {
                if (enabled.HasValue)
                    _streamingOverrides[key: roleId] = enabled.Value;
                else
                    _streamingOverrides.Remove(key: roleId);
            }
        }

        /// <summary>
        /// Returns the explicit streaming override for a role when one has been configured.
        /// </summary>
        public bool TryGetStreamingOverride(string roleId, out bool enabled)
        {
            enabled = false;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                return _streamingOverrides.TryGetValue(key: roleId.Trim(), value: out enabled);
            }
        }

        /// <summary>
        /// Resolves streaming for a role using the per-role override, then the supplied global
        /// fallback, then static <see cref="CoreAISettings"/>.
        /// </summary>
        public bool IsStreamingEnabled(string roleId, ICoreAISettings globalFallback = null)
        {
            if (TryGetStreamingOverride(roleId: roleId, enabled: out bool overriden)) return overriden;

            if (globalFallback != null) return globalFallback.EnableStreaming;

            return CoreAISettings.EnableStreaming;
        }
    }
}
