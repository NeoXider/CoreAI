using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// Defines the runtime capabilities enabled for an agent.
    /// </summary>
    public enum AgentMode
    {
        /// <summary>Configures an agent to use tools without conversational chat history.</summary>
        ToolsOnly = 0,

        /// <summary>Configures an agent to use both tools and conversational chat history.</summary>
        ToolsAndChat = 1,

        /// <summary>Configures an agent to use conversational chat history without tool access.</summary>
        ChatOnly = 2
    }

    /// <summary>
    /// Controls how <see cref="AgentBuilder.WithSystemPrompt"/> combines role prompt fragments.
    /// </summary>
    public enum SystemPromptWriteMode
    {
        /// <summary>Replace the current builder-level prompt fragment.</summary>
        Replace = 0,

        /// <summary>Append the new fragment after the existing builder-level prompt fragment.</summary>
        Append = 1
    }

    /// <summary>
    /// Fluent builder for configuring CoreAI agents, memory, tools, and prompt behavior.
    /// </summary>
    public sealed class AgentBuilder
    {
        private readonly string _roleId;
        private readonly List<ILlmTool> _tools = new();
        private readonly List<SkillSet> _skills = new();
        private readonly List<string> _toolProfiles = new();
        private string _systemPrompt;
        private bool _withPerRequestSystemPrompt;

        private AgentMode _mode = AgentMode.ToolsAndChat;
        private bool _enforceMode;

        // WHY: Default chat history keeps agent continuity; callers can opt out to save prompt tokens.
        private bool _withChatHistory = true;
        private bool _chatHistoryChosen;
        private int? _contextWindowTokens;
        private bool _persistChatHistory;
        private int _maxChatHistoryMessages = 30;
        private float? _temperature;
        private LlmReasoningOptions? _reasoning;
        private LlmSamplingOptions _sampling;
        private int? _maxOutputTokens;
        private int? _maxToolCallRoundtrips;
        private string _llmProfileId = "";
        private ToolResultMemoryPolicy _toolResultMemory = ToolResultMemoryPolicy.Full;
        private float? _compactionTriggerRatio;
        private bool? _allowDuplicateToolCalls;
        private bool? _enableStreaming;
        private MemoryToolAction _memoryDefaultAction = MemoryToolAction.Append;
        private bool _overrideUniversalPrefix;

        /// <summary>Null = default true (LLM-assisted compaction when global setting allows).</summary>
        private bool? _useLlmContextCompaction;

        // WHY: Skill authoring (manage_skills): when set, the agent can create/update/persist/reuse its own skills.
        private ISkillStore _skillStore;
        private ILuaScriptVersionStore _skillVersionStore;
        private bool _skillAuthoring;
        private bool _requireKnownSkillTools = true;
        private SkillAuthoringLimits _skillAuthoringLimits;
        private ILlmAsyncMarshaler _asyncMarshaler;

        private readonly ICoreAISettings _settings;

        public AgentBuilder(string roleId, ICoreAISettings settings = null)
        {
            if (string.IsNullOrWhiteSpace(value: roleId))
                throw new ArgumentException(message: "A role id is required.", paramName: nameof(roleId));
            _roleId = roleId;
            _settings = settings;
        }

        /// <summary>
        /// Sets role-specific prompt text that is appended to the composed system prompt.
        /// </summary>
        /// <remarks>
        /// <para>The final system prompt sent to the model is composed of THREE layers, in order:</para>
        /// <list type="number">
        /// <item><description><see cref="ICoreAISettings.UniversalSystemPromptPrefix"/> for global style, safety, and output rules.</description></item>
        /// <item><description>Base role prompt from Unity prompt manifests, resources, or built-in role fallback text.</description></item>
        /// <item><description>The text passed to this method as additional role guidance.</description></item>
        /// </list>
        /// <para>This means the literal string you pass here is <i>not</i> the full prompt the model sees;
        /// it is concatenated with the universal prefix and the role base prompt. To inspect the final
        /// composed prompt at runtime, enable <c>logLlmInput</c> on <c>CoreAISettingsAsset</c> or read
        /// <c>AgentTurnTrace.SystemPromptPreview</c>.</para>
        /// </remarks>
        public AgentBuilder WithSystemPrompt(string prompt, SystemPromptWriteMode mode = SystemPromptWriteMode.Replace)
        {
            if (prompt == null) throw new ArgumentNullException(paramName: nameof(prompt));

            if (mode == SystemPromptWriteMode.Append && !string.IsNullOrWhiteSpace(value: _systemPrompt))
                _systemPrompt = _systemPrompt.TrimEnd() + "\n\n" + prompt.Trim();
            else
                _systemPrompt = prompt;

            return this;
        }

        /// <summary>
        /// Appends role-specific prompt text without replacing an earlier builder-level prompt fragment.
        /// </summary>
        public AgentBuilder AppendSystemPrompt(string prompt)
        {
            return WithSystemPrompt(prompt: prompt, mode: SystemPromptWriteMode.Append);
        }

        /// <summary>
        /// Declares explicitly that a non-empty system prompt is supplied on every
        /// <see cref="AiTaskRequest.SystemPrompt"/>. This method does not set prompt text;
        /// passing it stays the caller's responsibility.
        /// </summary>
        public AgentBuilder WithPerRequestSystemPrompt()
        {
            _withPerRequestSystemPrompt = true;
            return this;
        }

        /// <summary>
        /// Adds one tool directly visible to the agent on every request.
        /// </summary>
        public AgentBuilder WithTool(ILlmTool tool)
        {
            if (tool == null) throw new ArgumentNullException(paramName: nameof(tool));

            _tools.Add(item: tool);
            return this;
        }

        /// <summary>
        /// Adds a collection of directly visible tools to the agent.
        /// </summary>
        public AgentBuilder WithTools(IEnumerable<ILlmTool> tools)
        {
            if (tools != null)
                foreach (ILlmTool tool in tools)
                    _tools.Add(item: tool);

            return this;
        }

        /// <summary>
        /// Register a <see cref="SkillSet"/> with this agent (self-service pattern).
        /// <para>
        /// The skill's tools are registered for the agent. A lightweight catalog
        /// (name + description) is injected into the system prompt, and a
        /// <c>read_skill</c> meta-tool is auto-registered so the model can load
        /// the full instructions only when they are relevant.
        /// </para>
        /// </summary>
        /// <example>
        /// <code>
        /// var craftingSkill = new SkillSet("Crafting",
        ///     "Forge weapons and armor",
        ///     "1. Call get_recipes...\n2. Call craft_item...",
        ///     new DelegateLlmTool("get_recipes", "...", ...));
        /// var agent = new AgentBuilder("GameMaster")
        ///     .WithSkill(craftingSkill)
        ///     .WithSkill(combatSkill)
        ///     .Build();
        /// var request = new AiTaskRequest { RoleId = "GameMaster", Hint = "craft sword" };
        /// // Example run:
        /// await orch.RunTaskAsync(request);
        /// </code>
        /// </example>
        public AgentBuilder WithSkill(SkillSet skill)
        {
            if (skill == null) throw new ArgumentNullException(paramName: nameof(skill));

            // WHY: Skill tools are routed through call_skill_tool to keep the prompt surface small.
            _skills.Add(item: skill);

            return this;
        }

        /// <summary>
        /// Register tools from multiple <see cref="SkillSet"/> instances.
        /// </summary>
        public AgentBuilder WithSkills(params SkillSet[] skills)
        {
            if (skills != null)
                foreach (SkillSet skill in skills)
                    if (skill != null)
                        WithSkill(skill: skill);

            return this;
        }

        /// <summary>
        /// Lets this agent <b>author</b> its own skills (not just read pre-registered ones). Registers the
        /// <c>manage_skills</c> tool with actions <c>create</c>/<c>update</c>/<c>list</c>/<c>get</c>/<c>delete</c>.
        /// Created/updated skills are persisted via <paramref name="store"/>, versioned via
        /// <paramref name="versionStore"/> (keyed by skill id), and added to the same agent's
        /// <c>read_skill</c> catalog so the model can reuse what it just authored within the session.
        /// <para>
        /// A skill references EXISTING registered tools by name; the model cannot invent C# tools. With
        /// <paramref name="requireKnownTools"/> = true (default), a create/update that lists an unknown tool
        /// name is rejected. <c>manage_skills</c> is one extra visible tool on top of the two skill meta-tools,
        /// preserving progressive-disclosure (skills load on demand via <c>read_skill</c>).
        /// </para>
        /// </summary>
        /// <param name="store">
        /// Persistent skill store. Null uses an in-memory <see cref="NullSkillStore"/> (skills do not survive
        /// a restart). Host file-backed implementations live in the Unity layer.
        /// </param>
        /// <param name="versionStore">
        /// Optional version store for skill revisions. Null means no auditable history (create/update still work).
        /// </param>
        /// <param name="requireKnownTools">Reject skills referencing tool names the role does not have (default true).</param>
        /// <param name="limits">Resource bounds; null uses 64 skills, 32768 instruction characters, and 65536 JSON characters. Share one store instance across roles to enforce the world count together.</param>
        public AgentBuilder WithSkillAuthoring(
            ISkillStore store = null,
            ILuaScriptVersionStore versionStore = null,
            bool requireKnownTools = true,
            SkillAuthoringLimits limits = null)
        {
            _skillAuthoring = true;
            _skillStore = store;
            _skillVersionStore = versionStore;
            _requireKnownSkillTools = requireKnownTools;
            _skillAuthoringLimits = limits ?? SkillAuthoringLimits.Default;
            return this;
        }

        /// <summary>
        /// Sets the host callback marshaler used for asynchronous skill hydration
        /// (<see cref="AgentConfig.ApplyToPolicyAsync"/> and <see cref="BuildAsync"/>).
        /// Null (default) resolves at build time from the builder settings
        /// (<see cref="ICoreAISettings.ToolInvocationMarshaler"/>), else portable passthrough.
        /// </summary>
        public AgentBuilder WithAsyncMarshaler(ILlmAsyncMarshaler asyncMarshaler)
        {
            _asyncMarshaler = asyncMarshaler;
            return this;
        }

        /// <summary>
        /// Selects how the agent may respond: chat only, tools only, or both.
        /// </summary>
        /// <remarks>
        /// In this release the mode is enforced only after <see cref="WithModeEnforcement"/>; without it a
        /// <see cref="AgentMode.ChatOnly"/> agent still receives its tools and a <see cref="AgentMode.ToolsOnly"/>
        /// agent keeps chat history, and <see cref="Build"/> warns about both. Enforcement becomes the default
        /// in the next release.
        /// </remarks>
        public AgentBuilder WithMode(AgentMode mode)
        {
            _mode = mode;
            return this;
        }

        /// <summary>
        /// Makes the policy enforce <see cref="WithMode"/>: a <see cref="AgentMode.ChatOnly"/> agent's requests carry
        /// no tools (memory, skills and later <see cref="AgentMemoryPolicy.AddToolForRole"/> additions included), and
        /// a <see cref="AgentMode.ToolsOnly"/> agent sends no chat history unless <see cref="WithChatHistory"/> was
        /// called explicitly. <see cref="AgentMode.ToolsAndChat"/> is unaffected.
        /// </summary>
        public AgentBuilder WithModeEnforcement(bool enforce = true)
        {
            _enforceMode = enforce;
            return this;
        }

        /// <summary>
        /// Lets the agent draw tools and skills from the named tool profiles (see <see cref="BuiltInToolProfileIds"/>),
        /// in addition to the tools added with <see cref="WithTool"/>. Without this call a built agent uses only its
        /// own tools, as before tool profiles existed, even for a built-in role whose definition lists profiles.
        /// </summary>
        public AgentBuilder WithToolProfile(params string[] profileIds)
        {
            if (profileIds != null)
                foreach (string profileId in profileIds)
                {
                    string trimmed = profileId?.Trim();
                    if (!string.IsNullOrEmpty(value: trimmed) && !_toolProfiles.Contains(item: trimmed))
                        _toolProfiles.Add(item: trimmed);
                }

            return this;
        }

        /// <summary>
        /// Selects the runtime LLM routing profile used by this agent. A per-request profile still wins.
        /// Pass an empty value to clear the selection and return to role/default routing.
        /// </summary>
        public AgentBuilder WithLlmProfile(string profileId)
        {
            _llmProfileId = profileId?.Trim() ?? "";
            return this;
        }

        /// <summary>
        /// Enables role-scoped chat history for this agent, optionally persisting it between sessions.
        /// </summary>
        /// <remarks>
        /// The history the agent sends only grows at its end. When the next request would reach the compaction
        /// threshold, or more than <paramref name="maxChatHistoryMessages"/> messages were stored since the last
        /// summary (0 = tokens only), one summarizing request turns it into a frozen summary.
        /// </remarks>
        public AgentBuilder WithChatHistory(int? contextWindowTokens = null, bool persistBetweenSessions = false,
            int maxChatHistoryMessages = 30)
        {
            _withChatHistory = true;
            _chatHistoryChosen = true;
            _contextWindowTokens = contextWindowTokens;
            _persistChatHistory = persistBetweenSessions;
            _maxChatHistoryMessages = maxChatHistoryMessages;
            return this;
        }

        /// <summary>
        /// Disables role-scoped chat history for this agent. Use for tool-only roles where raw
        /// transcript context would waste tokens or bias deterministic work.
        /// </summary>
        public AgentBuilder WithoutChatHistory()
        {
            _withChatHistory = false;
            _chatHistoryChosen = true;
            _persistChatHistory = false;
            return this;
        }

        /// <summary>
        /// Adds the built-in memory tool so this agent can read or write durable facts.
        /// </summary>
        public AgentBuilder WithMemory(MemoryToolAction defaultAction = MemoryToolAction.Append)
        {
            _tools.Add(item: new MemoryLlmTool());
            _memoryDefaultAction = defaultAction;
            return this;
        }

        /// <summary>
        /// Adds the built-in <c>wait</c> tool so the model can pause briefly before continuing
        /// the same tool-calling turn. Pass the host async marshaler on Unity WebGL, where
        /// <see cref="Task.Delay(int, CancellationToken)"/> never fires; portable hosts use the default.
        /// </summary>
        public AgentBuilder WithWaitTool(double maxSeconds = WaitLlmTool.DefaultMaxSeconds,
            ILlmAsyncMarshaler asyncMarshaler = null)
        {
            _tools.Add(item: new WaitLlmTool(maxSeconds: maxSeconds, asyncMarshaler: asyncMarshaler));
            return this;
        }

        /// <summary>
        /// Adds a delegate-backed tool that invokes the supplied C# action or function.
        /// </summary>
        public AgentBuilder WithAction(string name, string description, Delegate action)
        {
            _tools.Add(item: new DelegateLlmTool(name: name, description: description, action: action));
            return this;
        }

        /// <summary>
        /// Adds a tool that publishes a named CoreAI event, optionally with a string payload.
        /// </summary>
        public AgentBuilder WithEventTool(string name, string description, bool hasStringPayload = false)
        {
            if (hasStringPayload)
                _tools.Add(item: new DelegateLlmTool(name: name, description: description,
                    action: new Action<string>((payload) => CoreAiEvents.Publish(eventName: name, payload: payload))));
            else
                _tools.Add(item: new DelegateLlmTool(name: name, description: description,
                    action: new Action(() => CoreAiEvents.Publish(eventName: name))));

            return this;
        }

        /// <summary>
        /// Assigns the preferred sampling temperature for requests issued by this agent.
        /// </summary>
        /// <remarks>
        /// Per-call temperature takes precedence; this value overrides endpoint and global defaults.
        /// </remarks>
        public AgentBuilder WithTemperature(float temperature)
        {
            _temperature = temperature;
            return this;
        }

        /// <summary>Sets reasoning overrides for this agent. Default effort inherits endpoint settings.</summary>
        public AgentBuilder WithReasoning(LlmReasoningEffort effort, int? budgetTokens = null)
        {
            _reasoning = new LlmReasoningOptions(effort: effort, budgetTokens: budgetTokens);
            return this;
        }

        /// <summary>Sets sampling overrides for this agent; null clears the overrides.</summary>
        public AgentBuilder WithSampling(LlmSamplingOptions sampling)
        {
            _sampling = sampling;
            return this;
        }

        /// <summary>
        /// Set a response token cap for this agent. <c>null</c> or negative clears the per-agent
        /// override (inherit the global <see cref="ICoreAISettings.MaxTokens"/> default);
        /// <c>0</c> = explicitly UNLIMITED (no <c>max_tokens</c> sent — a reasoning model's thinking
        /// is never squeezed out of the answer budget); a positive value caps the response.
        /// Per-call <see cref="AiTaskRequest.MaxOutputTokens"/> still has higher priority.
        /// </summary>
        /// <example>
        /// .WithMaxOutputTokens(256)   // Short NPC replies
        /// .WithMaxOutputTokens(0)     // Unlimited (long free-form builds, heavy reasoning models)
        /// .WithMaxOutputTokens(2048)  // Longer planning agent
        /// </example>
        public AgentBuilder WithMaxOutputTokens(int? tokens)
        {
            _maxOutputTokens = tokens.HasValue && tokens.Value >= 0 ? tokens.Value : null;
            return this;
        }

        /// <summary>
        /// Set the tool-call roundtrip cap for this agent (one roundtrip = one LLM call + tool batch).
        /// <c>null</c> = inherit the global <see cref="ICoreAISettings.MaxToolCallRoundtrips"/>;
        /// <c>0</c> = UNLIMITED (no safety valve — e.g. a free-build scene that emits dozens of spawns);
        /// a positive value caps the loop. Per-call <see cref="AiTaskRequest.MaxToolCallRoundtrips"/> wins.
        /// </summary>
        /// <example>
        /// .WithMaxToolCallRoundtrips(0)    // visual free-build: never stop early
        /// .WithMaxToolCallRoundtrips(5)    // tight NPC: at most 5 tool rounds
        /// </example>
        public AgentBuilder WithMaxToolCallRoundtrips(int? roundtrips)
        {
            _maxToolCallRoundtrips = roundtrips.HasValue && roundtrips.Value >= 0 ? roundtrips.Value : null;
            return this;
        }

        /// <summary>
        /// Sets how this agent persists observed tool results into chat history.
        /// </summary>
        public AgentBuilder WithToolResultMemoryPolicy(ToolResultMemoryPolicy policy)
        {
            _toolResultMemory = policy;
            return this;
        }

        /// <summary>
        /// Sets a per-agent compaction trigger ratio for chat history summarization.
        /// Null or invalid values clear the override and fall back to global settings.
        /// </summary>
        public AgentBuilder WithCompactionTriggerRatio(float? ratio)
        {
            _compactionTriggerRatio = NormalizeCompactionTriggerRatio(ratio: ratio);
            return this;
        }

        /// <summary>
        /// Per-agent override for duplicate tool-call detection. Default behaviour is to <b>reject</b>
        /// a tool call whose <c>(name, args)</c> signature exactly matches a previous one within the
        /// same model turn.
        /// <para>
        /// Pass <c>true</c> to <b>opt out</b> (large/strong models occasionally re-call a tool on
        /// purpose, e.g. polling for state). Pass <c>false</c> to force-enable the guard for this
        /// role even if the global <see cref="ICoreAISettings.AllowDuplicateToolCalls"/> is <c>true</c>.
        /// </para>
        /// <para>
        /// Granularity:
        /// <list type="number">
        ///   <item><description>Per-role override: this method.</description></item>
        ///   <item><description>Per-tool opt-out:
        ///     even when role/global reject duplicates, a tool that returns <c>true</c> here is
        ///     never blocked (useful for read-only "ping" tools).</description></item>
        /// </list>
        /// </para>
        /// </summary>
        /// <example>
        /// // Allow this agent to call its tool repeatedly (e.g. status-poll loop).
        /// new AgentBuilder("Watchdog").WithAllowDuplicateToolCalls(true).Build();
        /// </example>
        public AgentBuilder WithAllowDuplicateToolCalls(bool allow)
        {
            _allowDuplicateToolCalls = allow;
            return this;
        }

        /// <summary>
        /// Assigns the agent-level streaming preference used by chat and orchestrator streaming paths.
        /// </summary>
        /// <example>
        /// new AgentBuilder("FastChat").WithStreaming(true).Build();
        /// new AgentBuilder("StrictJsonRole").WithStreaming(false).Build();
        /// </example>
        public AgentBuilder WithStreaming(bool enabled)
        {
            _enableStreaming = enabled;
            return this;
        }

        /// <summary>
        /// Enables or disables automatic compaction for this agent: at the threshold one summarizing request turns the
        /// history into a frozen summary. Disabled: the fallback (<see cref="ICoreAISettings.ConversationCompactionFallback"/>)
        /// applies at the threshold; <c>/compact</c> still works. Default when not called: enabled (also gated by the
        /// global <see cref="ICoreAISettings.EnableConversationHistorySummarization"/>). Changeable at runtime with
        /// <see cref="AgentMemoryPolicy.ConfigureLlmContextCompaction"/>.
        /// </summary>
        public AgentBuilder WithLlmContextCompaction(bool enabled)
        {
            _useLlmContextCompaction = enabled;
            return this;
        }

        /// <summary>
        /// Controls whether this agent ignores the global universal system prompt prefix.
        /// </summary>
        /// <example>
        /// new AgentBuilder("JsonParser")
        ///     .WithSystemPrompt("You are a strict JSON parser.")
        ///     .WithOverrideUniversalPrefix()
        ///     .Build();
        /// </example>
        public AgentBuilder WithOverrideUniversalPrefix(bool shouldOverride = true)
        {
            _overrideUniversalPrefix = shouldOverride;
            return this;
        }

        /// <summary>
        /// Builds the <see cref="AgentConfig"/> and applies it to the current global
        /// <see cref="CoreAIAgent.Policy"/> when available.
        /// Set <see cref="SuppressBuildWarnings"/> to <c>true</c> to silence validation
        /// (e.g. for tests that intentionally build minimal agents). Use <see cref="ValidateOnBuild"/>
        /// for the full set of issue codes if you want to assert on them in your own checks.
        /// </summary>
        /// <remarks>
        /// Use <see cref="BuildDetached()"/> for policy-free, test-only construction. When CoreAI has not
        /// started yet (no <see cref="CoreAIAgent.Policy"/>), the config is queued and applied by
        /// <see cref="ApplyPendingBuilds"/> when CoreAI initialises; a later build for the same role replaces
        /// the queued one.
        /// </remarks>
        public AgentConfig Build()
        {
            AgentConfig config = BuildDetached();

            AgentMemoryPolicy policy = CoreAIAgent.Policy;
            if (policy != null)
                config.ApplyToPolicy(policy: policy);
            else
                AgentRoleRegistration.QueuePending(config: config);

            return config;
        }

        /// <summary>
        /// Builds the <see cref="AgentConfig"/> and applies it to the current global
        /// <see cref="CoreAIAgent.Policy"/> when available, hydrating persisted skills
        /// asynchronously before the role becomes ready. A hydration failure or cancellation
        /// leaves the previously ready role untouched. Before CoreAI starts the config is queued
        /// like <see cref="Build"/>.
        /// </summary>
        public Task<AgentConfig> BuildAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AgentConfig config = BuildDetached();

            AgentMemoryPolicy policy = CoreAIAgent.Policy;
            if (policy == null)
            {
                AgentRoleRegistration.QueuePending(config: config);
                return Task.FromResult(result: config);
            }

            return BuildAndApplyAsync(config: config, policy: policy, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Applies every config that <see cref="Build"/> or <see cref="BuildAsync"/> queued because CoreAI had
        /// not started, in build order, and clears the queue. CoreAI's initialisation calls this with the new
        /// policy; a host with its own composition root calls it once its policy exists. Returns how many
        /// configs were applied.
        /// </summary>
        public static int ApplyPendingBuilds(AgentMemoryPolicy policy)
        {
            if (policy == null) throw new ArgumentNullException(paramName: nameof(policy));

            return AgentRoleRegistration.ApplyPending(policy: policy);
        }

        /// <summary>Number of configs queued until CoreAI initialises.</summary>
        public static int PendingBuildCount => AgentRoleRegistration.PendingCount;

        /// <summary>Drops every queued config (CoreAI's reset hook calls this with the facade reset).</summary>
        public static void ClearPendingBuilds()
        {
            AgentRoleRegistration.ClearPending();
        }

        private static async Task<AgentConfig> BuildAndApplyAsync(AgentConfig config,
            AgentMemoryPolicy policy, CancellationToken cancellationToken)
        {
            await config.ApplyToPolicyAsync(policy: policy, cancellationToken: cancellationToken);
            return config;
        }

        /// <summary>
        /// Builds <see cref="AgentConfig"/> without mutating global runtime policy.
        /// </summary>
        public AgentConfig BuildDetached()
        {
            int ctxTokens = _contextWindowTokens ??
                            _settings?.ContextWindowTokens ?? CoreAISettings.ContextWindowTokens;

            if (!SuppressBuildWarnings) EmitBuildWarnings();

            bool toolsOnlyDefaultsHistoryOff = _enforceMode && _mode == AgentMode.ToolsOnly && !_chatHistoryChosen;
            bool withChatHistory = !toolsOnlyDefaultsHistoryOff && _withChatHistory;
            bool persistChatHistory = !toolsOnlyDefaultsHistoryOff && _persistChatHistory;

            return new AgentConfig
            {
                RoleId = _roleId,
                SystemPrompt = _systemPrompt,
                Tools = new List<ILlmTool>(collection: _tools),
                Skills = _skills.Count > 0 ? new List<SkillSet>(collection: _skills) : null,
                SkillAuthoringEnabled = _skillAuthoring,
                SkillStore = _skillStore,
                SkillVersionStore = _skillVersionStore,
                RequireKnownSkillTools = _requireKnownSkillTools,
                SkillAuthoringLimits = _skillAuthoringLimits,
                Mode = _mode,
                EnforceMode = _enforceMode,
                ToolProfiles = new List<string>(collection: _toolProfiles).AsReadOnly(),
                WithChatHistory = withChatHistory,
                ContextWindowTokens = ctxTokens,
                PersistChatHistoryBetweenSessions = persistChatHistory,
                MaxChatHistoryMessages = _maxChatHistoryMessages,
                Temperature = _temperature,
                Reasoning = _reasoning,
                Sampling = _sampling,
                MaxOutputTokens = _maxOutputTokens,
                MaxToolCallRoundtrips = _maxToolCallRoundtrips,
                LlmProfileId = _llmProfileId,
                ToolResultMemory = _toolResultMemory,
                CompactionTriggerRatio = _compactionTriggerRatio,
                AllowDuplicateToolCalls = _allowDuplicateToolCalls,
                EnableStreaming = _enableStreaming,
                MemoryDefaultAction = _memoryDefaultAction,
                OverrideUniversalPrefix = _overrideUniversalPrefix,
                UseLlmContextCompaction = _useLlmContextCompaction ?? true,
                AsyncMarshaler = _asyncMarshaler ?? _settings?.ToolInvocationMarshaler
                    ?? PassThroughLlmAsyncMarshaler.Instance
            };
        }

        /// <summary>
        /// When <c>true</c>, <see cref="Build"/> does not emit validation warnings.
        /// Default <c>false</c>. Useful for unit tests that intentionally construct partial agents.
        /// </summary>
        public bool SuppressBuildWarnings { get; set; }

        /// <summary>
        /// Returns the validation issues that <see cref="Build"/> would emit, without actually building.
        /// Useful for editor tooling and tests. Returns an empty list when there is nothing to flag.
        /// </summary>
        public IReadOnlyList<AgentBuilderIssue> ValidateOnBuild()
        {
            List<AgentBuilderIssue> issues = new();
            CollectIssues(issues: issues);
            return issues;
        }

        private void EmitBuildWarnings()
        {
            List<AgentBuilderIssue> issues = new();
            CollectIssues(issues: issues);
            if (issues.Count == 0) return;

            ILog log = Log.Instance ?? NullLog.Instance;
            foreach (AgentBuilderIssue issue in issues)
                log.Warn(message: $"[AgentBuilder:{_roleId}] {issue.Code}: {issue.Message}", tag: LogTag.Core);
        }

        private static float? NormalizeCompactionTriggerRatio(float? ratio)
        {
            if (!ratio.HasValue) return null;

            float value = ratio.Value;
            if (value <= 0f || value > 1f || float.IsNaN(f: value) || float.IsInfinity(f: value)) return null;

            return value;
        }

        private void CollectIssues(List<AgentBuilderIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(value: _systemPrompt) && !_withPerRequestSystemPrompt)
            {
                bool hasManifestFallback = !string.IsNullOrEmpty(value: _roleId)
                                           && (BuiltInAgentRoleIds.IsBuiltIn(roleId: _roleId) ||
                                               ExampleAgentRoleIds.IsExample(roleId: _roleId));
                if (!hasManifestFallback)
                    issues.Add(item: new AgentBuilderIssue(
                        code: AgentBuilderIssueCode.MissingSystemPrompt,
                        message: "Neither WithSystemPrompt(...) nor WithPerRequestSystemPrompt() was declared, " +
                                 "and the role has no built-in fallback. " +
                                 "The agent will rely solely on the universal prefix (Layer 1) and any manifest entry (Layer 2). " +
                                 "If neither exists, the model gets an empty role prompt."));
            }

            if ((_mode == AgentMode.ToolsAndChat || _mode == AgentMode.ToolsOnly) &&
                _tools.Count == 0 &&
                _skills.Count == 0 &&
                _toolProfiles.Count == 0 &&
                !_skillAuthoring)
                issues.Add(item: new AgentBuilderIssue(
                    code: AgentBuilderIssueCode.NoToolsForToolMode,
                    message: $"Mode is {_mode} but no tools or skills were registered. " +
                             "Add tools with WithTool(...), WithAction(...), WithEventTool(...), WithMemory(), or WithSkill(), " +
                             "or switch to AgentMode.ChatOnly."));

            if (!_enforceMode && _mode == AgentMode.ChatOnly &&
                (_tools.Count > 0 || _skills.Count > 0 || _skillAuthoring || _toolProfiles.Count > 0))
                issues.Add(item: new AgentBuilderIssue(
                    code: AgentBuilderIssueCode.ChatOnlyModeOffersTools,
                    message:
                    "Mode is ChatOnly but tools, skills or tool profiles were added; in this release they are " +
                    "still offered to the model. From the next release ChatOnly removes every tool. Call " +
                    "WithModeEnforcement() to get that behaviour now, or use AgentMode.ToolsAndChat."));

            if (!_enforceMode && _mode == AgentMode.ToolsOnly && _withChatHistory && !_chatHistoryChosen)
                issues.Add(item: new AgentBuilderIssue(
                    code: AgentBuilderIssueCode.ToolsOnlyModeKeepsChatHistory,
                    message:
                    "Mode is ToolsOnly but chat history is on by default; in this release the agent still sends " +
                    "it. From the next release ToolsOnly turns history off unless WithChatHistory() is called. " +
                    "Call WithModeEnforcement() or WithoutChatHistory() to get that behaviour now."));

            if (_useLlmContextCompaction == true)
            {
                bool? globalGate = _settings?.EnableConversationHistorySummarization;
                bool effective = globalGate ?? CoreAISettings.EnableConversationHistorySummarization;
                if (!effective)
                    issues.Add(item: new AgentBuilderIssue(
                        code: AgentBuilderIssueCode.CompactionGateDisabled,
                        message: "WithLlmContextCompaction(true) was requested but automatic compaction is off " +
                                 "globally (ICoreAISettings.EnableConversationHistorySummarization). At the threshold " +
                                 "the fallback applies instead; /compact still works."));
            }

            if (_maxChatHistoryMessages < 0 && _withChatHistory)
                issues.Add(item: new AgentBuilderIssue(
                    code: AgentBuilderIssueCode.InvalidChatHistorySize,
                    message: $"WithChatHistory was enabled with maxChatHistoryMessages={_maxChatHistoryMessages}. " +
                             "Use a positive value (default 30: compact after that many messages) or 0 (compact " +
                             "by tokens only)."));

            if (_temperature is < 0f or > 2f)
                issues.Add(item: new AgentBuilderIssue(
                    code: AgentBuilderIssueCode.TemperatureOutOfRange,
                    message: $"WithTemperature({_temperature}) is outside the typical 0.0-2.0 range. " +
                             "Most providers clamp or reject values outside this range."));
        }
    }

    /// <summary>
    /// Immutable configuration produced by AgentBuilder.
    /// </summary>
    public sealed class AgentConfig
    {
        /// <summary>One-line prompt guidance included only when skill authoring is enabled.</summary>
        public const string SkillAuthoringPromptHint =
            "Use manage_skills to remember reusable procedures as skills (edit changes part of one); host " +
            "skills are read-only.";

        public string RoleId { get; internal set; }
        public string SystemPrompt { get; internal set; }
        public IReadOnlyList<ILlmTool> Tools { get; internal set; }
        public AgentMode Mode { get; internal set; }

        /// <summary>
        /// Whether the policy enforces <see cref="Mode"/> for this role (<see cref="AgentBuilder.WithModeEnforcement"/>).
        /// </summary>
        public bool EnforceMode { get; internal set; }

        /// <summary>Tool profiles the agent draws tools and skills from (<see cref="AgentBuilder.WithToolProfile"/>).</summary>
        public IReadOnlyList<string> ToolProfiles { get; internal set; } = Array.Empty<string>();

        public bool WithChatHistory { get; internal set; }
        public int ContextWindowTokens { get; internal set; }
        public bool PersistChatHistoryBetweenSessions { get; internal set; }
        public int MaxChatHistoryMessages { get; internal set; }
        public float? Temperature { get; internal set; }
        public LlmReasoningOptions? Reasoning { get; internal set; }
        public LlmSamplingOptions Sampling { get; internal set; }
        public int? MaxOutputTokens { get; internal set; }

        /// <summary>Preferred runtime LLM routing profile for this agent.</summary>
        public string LlmProfileId { get; internal set; } = "";

        /// <summary>
        /// Per-agent tool-call roundtrip cap. <c>null</c> = inherit per-call/global; <c>0</c> = UNLIMITED;
        /// positive = that cap. Set via <see cref="AgentBuilder.WithMaxToolCallRoundtrips"/>.
        /// </summary>
        public int? MaxToolCallRoundtrips { get; internal set; }

        public ToolResultMemoryPolicy ToolResultMemory { get; internal set; } = ToolResultMemoryPolicy.Full;
        public float? CompactionTriggerRatio { get; internal set; }
        public bool? AllowDuplicateToolCalls { get; internal set; }

        /// <summary>Whether this agent prefers streaming responses when supported.</summary>
        public bool? EnableStreaming { get; internal set; }

        public MemoryToolAction MemoryDefaultAction { get; internal set; }
        public bool OverrideUniversalPrefix { get; internal set; }

        /// <summary>LLM-assisted transcript compaction for this agent (global gate still applies).</summary>
        public bool UseLlmContextCompaction { get; internal set; }

        /// <summary>
        /// Skills registered via <see cref="AgentBuilder.WithSkill"/>. Null when no skills.
        /// Each skill carries its own <see cref="SkillSet.Instructions"/> and <see cref="SkillSet.ToolNames"/>.
        /// </summary>
        public IReadOnlyList<SkillSet> Skills { get; internal set; }

        /// <summary>When true, the agent gets the <c>manage_skills</c> tool to author its own skills.</summary>
        public bool SkillAuthoringEnabled { get; internal set; }

        /// <summary>Persistent store for agent-authored skills (null = in-memory only).</summary>
        public ISkillStore SkillStore { get; internal set; }

        /// <summary>Version store recording skill revisions (null = no history).</summary>
        public ILuaScriptVersionStore SkillVersionStore { get; internal set; }

        /// <summary>When true, authored skills may only reference tool names registered for the role.</summary>
        public bool RequireKnownSkillTools { get; internal set; } = true;

        /// <summary>Limits applied to authored records; null uses the framework defaults.</summary>
        public SkillAuthoringLimits SkillAuthoringLimits { get; internal set; }

        /// <summary>
        /// Host callback marshaler used for asynchronous skill hydration. Resolved at build time
        /// from <see cref="AgentBuilder.WithAsyncMarshaler"/>, else builder settings, else passthrough.
        /// </summary>
        public ILlmAsyncMarshaler AsyncMarshaler { get; internal set; }

        /// <summary>
        /// Applies this built agent configuration to a mutable <see cref="AgentMemoryPolicy"/>.
        /// <para>
        /// For the common case you do NOT need to call this: <c>AskAsync</c>/<c>AskWithCallback</c>
        /// auto-register the config with the global <see cref="CoreAIAgent.Policy"/> on first use.
        /// Call this explicitly only when targeting a custom policy, or to register the role up front
        /// (e.g. so the orchestrator can route to it before the first ask).
        /// </para>
        /// <para>
        /// Synchronous compatibility path: persisted skills hydrate inline before the role is
        /// published. Prefer <see cref="ApplyToPolicyAsync"/> on hosts that must not block.
        /// </para>
        /// </summary>
        public void ApplyToPolicy(AgentMemoryPolicy policy)
        {
            if (policy == null) throw new ArgumentNullException(paramName: nameof(policy));

            MutableSkillCatalog liveCatalog = null;
            SkillAuthoringCoordinator coordinator = null;
            AgentMemoryPolicy.SkillAuthoringRuntime authoring = null;
            if (SkillAuthoringEnabled)
            {
                liveCatalog = CreateHostSkillCatalog(policy: policy);
                authoring = new AgentMemoryPolicy.SkillAuthoringRuntime(limits: SkillAuthoringLimits);
                coordinator = CreateCoordinator(liveCatalog: liveCatalog, policy: policy, authoring: authoring);
                coordinator.RehydrateFromStore();
            }

            policy.ApplyPreparedRole(prepared: BuildPreparedRole(policy: policy, liveCatalog: liveCatalog,
                coordinator: coordinator, authoring: authoring));
        }

        /// <summary>
        /// Applies this built agent configuration to a mutable <see cref="AgentMemoryPolicy"/>,
        /// hydrating persisted skills asynchronously before the role becomes ready. The tool list,
        /// catalog, coordinator, and config are built detached; a hydration failure or cancellation
        /// leaves the previously ready role untouched. Concurrent calls for one role serialize
        /// through a shared registration: an explicit apply replaces the previous role.
        /// </summary>
        public Task ApplyToPolicyAsync(AgentMemoryPolicy policy,
            CancellationToken cancellationToken = default)
        {
            if (policy == null) throw new ArgumentNullException(paramName: nameof(policy));

            return AgentRoleRegistration.ApplyReplacementAsync(policy: policy, config: this,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Builds the detached prepared role and publishes it. Called by the registration gate;
        /// explicit callers must go through <see cref="ApplyToPolicyAsync"/> for serialization.
        /// </summary>
        internal Task PublishPreparedAsync(AgentMemoryPolicy policy,
            CancellationToken cancellationToken)
        {
            ILlmAsyncMarshaler marshaler = AsyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            return marshaler.InvokeAsync(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                MutableSkillCatalog liveCatalog = null;
                SkillAuthoringCoordinator coordinator = null;
                AgentMemoryPolicy.SkillAuthoringRuntime authoring = null;
                if (SkillAuthoringEnabled)
                {
                    liveCatalog = CreateHostSkillCatalog(policy: policy);
                    authoring = new AgentMemoryPolicy.SkillAuthoringRuntime(limits: SkillAuthoringLimits);
                    coordinator = CreateCoordinator(liveCatalog: liveCatalog, policy: policy, authoring: authoring);
                    await coordinator.RehydrateFromStoreAsync(cancellationToken: cancellationToken);
                }

                return await marshaler.InvokeAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AgentMemoryPolicy.PreparedAgentRole prepared =
                        BuildPreparedRole(policy: policy, liveCatalog: liveCatalog, coordinator: coordinator,
                            authoring: authoring);
                    cancellationToken.ThrowIfCancellationRequested();
                    policy.ApplyPreparedRole(prepared: prepared);
                    return Task.FromResult(result: true);
                }, cancellationToken: cancellationToken);
            }, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Builds the detached publication unit: tool list, private mutable catalog, coordinator
        /// products, system prompt, and role config. Nothing is published here.
        /// </summary>
        private AgentMemoryPolicy.PreparedAgentRole BuildPreparedRole(AgentMemoryPolicy policy,
            MutableSkillCatalog liveCatalog, SkillAuthoringCoordinator coordinator,
            AgentMemoryPolicy.SkillAuthoringRuntime authoring = null)
        {
            string additionalPrompt = SystemPrompt;

            bool? streamingOverride = EnableStreaming;
            if (!streamingOverride.HasValue &&
                (Mode == AgentMode.ToolsAndChat || Mode == AgentMode.ToolsOnly))
                streamingOverride = true;

            if (EnforceMode && Mode == AgentMode.ChatOnly)
                return BuildChatOnlyPreparedRole(streamingOverride: streamingOverride);

            // WHY: Self-service skills: register catalog context provider + meta-tools.
            // The catalog (name + description per skill) goes into the system prompt.
            // The model calls read_skill(name) to load instructions + tool schemas,
            // WHY: the model then calls call_skill_tool(tool_name, arguments_json) to execute them.
            // This keeps the model's visible tool count at exactly 2 (+1 for manage_skills when
            // authoring is enabled) regardless of skill count.
            ILlmTool readSkillTool = null;
            ILlmTool callSkillTool = null;
            ILlmTool manageSkillsTool = null;
            List<SkillSet> profileSkills = policy.SnapshotProfileSkills(profileIds: ToolProfiles);
            bool hasSkills = (Skills != null && Skills.Count > 0) || profileSkills.Count > 0;
            if (hasSkills || SkillAuthoringEnabled)
            {
                // WHY: Policy lookup, dynamic additions and both proxies share one catalog,
                // including host-provided skills on roles without authoring.
                liveCatalog ??= new MutableSkillCatalog(initial: Skills);
                IReadOnlyList<SkillSet> catalogSkills = liveCatalog;

                List<SkillSet> advertised =
                    Skills != null ? new List<SkillSet>(collection: Skills) : new List<SkillSet>();
                HashSet<string> advertisedNames = new(comparer: StringComparer.OrdinalIgnoreCase);
                foreach (SkillSet skill in advertised) advertisedNames.Add(item: skill.Name);
                List<SkillSet> mergedProfileSkills = new();
                foreach (SkillSet skill in profileSkills)
                {
                    if (!advertisedNames.Add(item: skill.Name)) continue;

                    liveCatalog.AddOrReplace(skill: skill);
                    mergedProfileSkills.Add(item: skill);
                    advertised.Add(item: skill);
                }

                profileSkills = mergedProfileSkills;

                // WHY: Inject the lightweight catalog into the stable system prefix. Skill catalog data is static
                // per agent build (host skills), unlike live world-state context, so it stays cacheable.
                string catalog = SkillSet.BuildCatalog(skills: advertised);
                if (!string.IsNullOrWhiteSpace(value: catalog))
                    additionalPrompt = string.IsNullOrWhiteSpace(value: additionalPrompt)
                        ? catalog
                        : additionalPrompt.TrimEnd() + "\n\n" + catalog.Trim();

                // WHY: the provider reads the SAME role's tools, so a top-level tool the model wrapped
                // in call_skill_tool by analogy with the skill's own tools still runs instead of coming
                // back as a "not found" the learner never sees.
                readSkillTool = ReadSkillLlmTool.Create(skills: catalogSkills);
                callSkillTool = CallSkillToolLlmTool.Create(
                    skills: catalogSkills,
                    () => policy.GetToolsForRole(roleId: RoleId));
                if (SkillAuthoringEnabled && coordinator != null && authoring != null)
                {
                    manageSkillsTool = new ManageSkillsLlmTool(coordinator: coordinator,
                        isEnabled: () => authoring.Enabled);
                    authoring.ManageTool = manageSkillsTool;
                }
            }

            List<ILlmTool> tools = Tools != null ? new List<ILlmTool>(collection: Tools) : new List<ILlmTool>();
            if (readSkillTool != null)
            {
                tools.RemoveAll(match: IsSkillProxy);
                tools.Add(item: readSkillTool);
                tools.Add(item: callSkillTool);
            }

            if (manageSkillsTool != null)
            {
                tools.Add(item: manageSkillsTool);
                additionalPrompt = string.IsNullOrWhiteSpace(value: additionalPrompt)
                    ? SkillAuthoringPromptHint
                    : additionalPrompt.TrimEnd() + "\n" + SkillAuthoringPromptHint;
            }

            return new AgentMemoryPolicy.PreparedAgentRole
            {
                RoleId = RoleId,
                Tools = tools,
                MemoryDefaultAction = MemoryDefaultAction,
                AllowDuplicateToolCalls = AllowDuplicateToolCalls,
                HasMemoryTool = HasMemoryTool(),
                WithChatHistory = WithChatHistory,
                ContextWindowTokens = ContextWindowTokens,
                PersistChatHistory = PersistChatHistoryBetweenSessions,
                MaxChatHistoryMessages = MaxChatHistoryMessages,
                UseLlmContextCompaction = UseLlmContextCompaction,
                MaxOutputTokens = MaxOutputTokens,
                MaxToolCallRoundtrips = MaxToolCallRoundtrips,
                Temperature = Temperature,
                Reasoning = Reasoning,
                Sampling = Sampling,
                ToolResultMemory = ToolResultMemory,
                CompactionTriggerRatio = CompactionTriggerRatio,
                OverrideUniversalPrefix = OverrideUniversalPrefix,
                StreamingOverride = streamingOverride,
                AdditionalPrompt = additionalPrompt,
                LiveCatalog = liveCatalog,
                ToolProfiles = new List<string>(collection: ToolProfiles ?? Array.Empty<string>()),
                ProfileSkills = profileSkills,
                EnforcedMode = EnforceMode ? Mode : (AgentMode?)null,
                SkillAuthoring = manageSkillsTool != null ? authoring : null
            };
        }

        /// <summary>
        /// The prepared role of an enforced <see cref="AgentMode.ChatOnly"/> agent: no tools, no memory tool, no
        /// skills and no tool profiles, so its requests carry no tool at all.
        /// </summary>
        private AgentMemoryPolicy.PreparedAgentRole BuildChatOnlyPreparedRole(bool? streamingOverride)
        {
            return new AgentMemoryPolicy.PreparedAgentRole
            {
                RoleId = RoleId,
                Tools = new List<ILlmTool>(),
                MemoryDefaultAction = MemoryDefaultAction,
                AllowDuplicateToolCalls = AllowDuplicateToolCalls,
                HasMemoryTool = false,
                WithChatHistory = WithChatHistory,
                ContextWindowTokens = ContextWindowTokens,
                PersistChatHistory = PersistChatHistoryBetweenSessions,
                MaxChatHistoryMessages = MaxChatHistoryMessages,
                UseLlmContextCompaction = UseLlmContextCompaction,
                MaxOutputTokens = MaxOutputTokens,
                MaxToolCallRoundtrips = MaxToolCallRoundtrips,
                Temperature = Temperature,
                Reasoning = Reasoning,
                Sampling = Sampling,
                ToolResultMemory = ToolResultMemory,
                CompactionTriggerRatio = CompactionTriggerRatio,
                OverrideUniversalPrefix = OverrideUniversalPrefix,
                StreamingOverride = streamingOverride,
                AdditionalPrompt = SystemPrompt,
                LiveCatalog = null,
                ToolProfiles = new List<string>(),
                ProfileSkills = null,
                EnforcedMode = AgentMode.ChatOnly
            };
        }

        private MutableSkillCatalog CreateHostSkillCatalog(AgentMemoryPolicy policy)
        {
            MutableSkillCatalog catalog = new(initial: Skills);
            foreach (SkillSet skill in policy.SnapshotProfileSkills(profileIds: ToolProfiles))
                if (catalog.Get(name: skill.Name) == null)
                    catalog.AddOrReplace(skill: skill);
            return catalog;
        }

        /// <summary>
        /// Builds the <see cref="SkillAuthoringCoordinator"/> for this role over a detached catalog.
        /// The tool resolver maps an authored skill's allowlisted name to a real registered tool. While the stored
        /// skills hydrate (before the role is published) it reads the configured <see cref="Tools"/> and the tools of
        /// host-registered <see cref="Skills"/>; once the role is live it reads the role's CURRENT tools and host
        /// skills, so a tool the host revoked can no longer be written into a skill. Limits are read per operation.
        /// This is what enforces "a skill may only reference existing tools".
        /// </summary>
        private SkillAuthoringCoordinator CreateCoordinator(MutableSkillCatalog liveCatalog, AgentMemoryPolicy policy,
            AgentMemoryPolicy.SkillAuthoringRuntime authoring)
        {
            Dictionary<string, ILlmTool> toolsByName = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (ILlmTool tool in Tools) AddAuthorableTool(toolsByName: toolsByName, tool: tool);

            if (Skills != null)
                foreach (SkillSet skill in Skills)
                {
                    if (skill?.Tools == null) continue;

                    foreach (ILlmTool tool in skill.Tools) AddAuthorableTool(toolsByName: toolsByName, tool: tool);
                }

            string roleId = RoleId;
            SkillToolResolver resolver = name =>
            {
                if (string.IsNullOrWhiteSpace(value: name)) return null;
                if (authoring.Published)
                    return ScopedSkillAuthoring.ResolveAuthorableTool(
                        roleTools: policy.GetToolsForSkillResolution(roleId: roleId), skills: liveCatalog, name: name);
                return toolsByName.TryGetValue(key: name.Trim(), value: out ILlmTool t) ? t : null;
            };

            return new SkillAuthoringCoordinator(
                catalog: liveCatalog,
                store: SkillStore,
                versionStore: SkillVersionStore,
                toolResolver: resolver,
                requireKnownTools: RequireKnownSkillTools,
                callbackContext: AsyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance,
                limits: () => authoring.Limits);
        }

        private static void AddAuthorableTool(Dictionary<string, ILlmTool> toolsByName, ILlmTool tool)
        {
            if (tool == null) return;
            foreach (string name in SkillSetToolResolver.GetCallableToolNames(tool: tool))
            {
                if (string.IsNullOrWhiteSpace(value: name)) continue;
                ILlmTool binding = tool is IAIFunctionsLlmTool functions
                    ? SkillSetToolResolver.RestrictToAllowedFunctions(tool: functions,
                        allowed: new HashSet<string>(comparer: StringComparer.Ordinal) { name })
                    : tool;
                if (binding != null) toolsByName[key: name] = binding;
            }
        }

        private static bool IsSkillProxy(ILlmTool tool)
        {
            return tool != null &&
                   (string.Equals(a: tool.Name, b: "read_skill", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a: tool.Name, b: "call_skill_tool",
                        comparisonType: StringComparison.OrdinalIgnoreCase));
        }

        private bool HasMemoryTool()
        {
            if (Tools == null) return false;

            foreach (ILlmTool tool in Tools)
                if (tool is MemoryLlmTool)
                    return true;

            return false;
        }
    }
}
