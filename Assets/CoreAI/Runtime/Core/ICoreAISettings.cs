using CoreAI.Ai;

namespace CoreAI
{
    /// <summary>
    /// Snapshot of rate-limiter state for diagnostics and UI.
    /// </summary>
    public readonly struct RateLimiterMetrics
    {
        /// <summary>Max requests allowed within the window.</summary>
        public int MaxRequestsPerWindow { get; }

        /// <summary>Window size in seconds.</summary>
        public int WindowSeconds { get; }

        /// <summary>Requests accepted (not rejected) within the current window.</summary>
        public int AcceptedInWindow { get; }

        /// <summary>Total requests rejected since the service was created.</summary>
        public long TotalRejected { get; }

        public RateLimiterMetrics(int maxRequestsPerWindow, int windowSeconds, int acceptedInWindow, long totalRejected)
        {
            MaxRequestsPerWindow = maxRequestsPerWindow;
            WindowSeconds = windowSeconds;
            AcceptedInWindow = acceptedInWindow;
            TotalRejected = totalRejected;
        }
    }

    /// <summary>
    /// Host-wide CoreAI settings: infrastructure switches, logging, and agent limits.
    /// </summary>
    public interface ICoreAISettings
    {
        const int DefaultConversationRolledSummaryMaxTokens = 2048;

        /// <summary>Max consecutive Agent Lua repair attempts before stopping the retry loop.</summary>
        int MaxLuaRepairRetries { get; }

        /// <summary>Verbose MEAI pipeline logging (requests, responses, JSON).</summary>
        bool EnableMeaiDebugLogging { get; }

        /// <summary>Total LLM request timeout in seconds; zero disables the ceiling.</summary>
        float LlmRequestTimeoutSeconds => 0f;

        /// <summary>Maximum response wait or gap between model deltas in seconds; zero disables it.</summary>
        float LlmResponseWaitTimeoutSeconds => 180f;

        /// <summary>
        /// Max **additional** HTTP completion attempts after a retryable failure (<c>429</c> / <c>5xx</c> surfaced as
        /// <see cref="LlmClientException"/> or <see cref="LlmCompletionResult"/> with <see cref="LlmErrorCode.RateLimited"/> /
        /// <see cref="LlmErrorCode.BackendUnavailable"/>). Implemented in <see cref="LoggingLlmClientDecorator"/>.
        /// </summary>
        int MaxLlmRequestRetries { get; }

        /// <summary>
        /// Max bounded retries after a provider context-length-exceeded error; each retry drops ~25% more of the oldest history (roadmap §5). 0 disables overflow recovery.
        /// </summary>
        int MaxContextOverflowRetries => 3;

        /// <summary>Low-level HTTP request/response logging.</summary>
        bool EnableHttpDebugLogging { get; }

        /// <summary>Log token usage (prompt, completion, total).</summary>
        bool LogTokenUsage { get; }

        /// <summary>Log end-to-end LLM latency.</summary>
        bool LogLlmLatency { get; }

        /// <summary>Log LLM connection errors.</summary>
        bool LogLlmConnectionErrors { get; }

        /// <summary>Model context window size in tokens.</summary>
        int ContextWindowTokens { get; }

        /// <summary>Universal system prompt prefix applied ahead of every agent system string.</summary>
        string UniversalSystemPromptPrefix { get; }

        /// <summary>
        /// Optional extra text appended after the standard <c>## Tool Contract</c> block (before conditional lines and the tool list).
        /// Empty string keeps only built-in orchestrator guidance.
        /// </summary>
        string ToolContractAdditionalInstructions => "";

        /// <summary>Sampling temperature requested from the LLM backend.</summary>
        float Temperature { get; }

        /// <summary>
        /// When <c>true</c>, <see cref="Temperature"/> is sent on LLM requests (HTTP body and LLMUnity via MEAI).
        /// When <c>false</c>, sampling temperature is omitted so each backend uses its own default.
        /// </summary>
        bool OverrideTemperature => false;

        /// <summary>Primary typed reasoning effort; Default preserves provider or legacy defaults.</summary>
        LlmReasoningEffort ReasoningEffort => LlmReasoningEffort.Medium;

        /// <summary>Primary provider reasoning wire format.</summary>
        LlmReasoningDialect ReasoningDialect => LlmReasoningDialect.Auto;

        /// <summary>Fallback provider reasoning effort.</summary>
        LlmReasoningEffort SecondaryReasoningEffort => LlmReasoningEffort.Default;

        /// <summary>Fallback provider reasoning wire format.</summary>
        LlmReasoningDialect SecondaryReasoningDialect => LlmReasoningDialect.Auto;

        /// <summary>Max consecutive tool-call failures before aborting the agent turn.</summary>
        int MaxToolCallRetries { get; }

        /// <summary>Emit a line when any tool is invoked.</summary>
        bool LogToolCalls { get; }

        /// <summary>Log serialized tool arguments (can be noisy).</summary>
        bool LogToolCallArguments { get; }

        /// <summary>Log tool results returned to the model.</summary>
        bool LogToolCallResults { get; }

        /// <summary>Log MEAI function-calling iterations and internal retries.</summary>
        bool LogMeaiToolCallingSteps { get; }

        /// <summary>
        /// How much of a turn's reasoning the diagnostics keep (the turn trace, the request journal, so
        /// <c>agent_session</c> and the session inspector show it), in characters, the end kept. <c>0</c> keeps only
        /// its length. Reasoning never goes back to the model whatever this says. Default
        /// <see cref="DefaultTraceReasoningMaxChars"/> (4,000). Read on every turn.
        /// </summary>
        int TraceReasoningMaxChars => DefaultTraceReasoningMaxChars;

        /// <summary>Default of <see cref="TraceReasoningMaxChars"/>.</summary>
        const int DefaultTraceReasoningMaxChars = 4000;

        /// <summary>
        /// Allow identical back-to-back tool calls. When <c>false</c>, guards against accidental loops but blocks intentional repeats.
        /// </summary>
        bool AllowDuplicateToolCalls { get; }

        /// <summary>
        /// When <c>true</c>, the native <c>world_command</c> <c>spawn</c> action may create built-in Unity
        /// primitives (cube, sphere, cylinder, capsule, plane, empty) directly when the requested
        /// <c>prefabKey</c> is not a registered prefab — so the world tool is usable out of the box without a
        /// prefab registry. When <c>false</c>, spawn is restricted to registered prefab keys (legacy). Default <c>true</c>.
        /// </summary>
        bool AllowWorldPrimitives => true;

        /// <summary>
        /// Global streaming toggle for LLM completions (SSE on HTTP APIs, callbacks on LLMUnity).
        /// Per-role override: <c>AgentBuilder.WithStreaming()</c> / <c>AgentMemoryPolicy.SetStreamingEnabled()</c>.
        /// UI layer may further override via <c>CoreAiChatConfig.EnableStreaming</c>. Default host implementations typically return <c>true</c>.
        /// </summary>
        bool EnableStreaming { get; }

        /// <summary>
        /// Obsolete and read by nothing; always <c>true</c> by default. It gated the old WebGL/IL2CPP VM path, but the
        /// Lua-CSharp VM runs on the WebGL player like on every other one. The Full reflection tier (<c>unity_*</c>)
        /// is granted only by the mods composition (<c>CoreAiModsLifetimeScope</c>, "Enable Full Lua Access").
        /// </summary>
        [System.Obsolete(
            message:
            "Read by nothing: Lua-CSharp runs on the WebGL player like on every other one, so there is no WebGL Lua switch. To ship a build without Lua, leave CoreAiModsLifetimeScope out of the scene (or build without the COREAI_LUA define); to keep mods but not AI-written Lua, leave the lua-builder tool profile off the roles.")]
        bool EnableLuaOnWebGl => true;

        /// <summary>
        /// The mod folder (a <c>/</c>-separated path such as <c>AI</c> or <c>AI/Made</c>) that <c>manage_mods</c>
        /// puts a new mod in when the call names no folder and the mod's header declares no category; the tool
        /// writes it into the mod's header as its <c>category:</c> entry. Empty (the default) keeps such mods at
        /// the top level and their source exactly as the model wrote it.
        /// </summary>
        // WHY empty by default: a default folder has to be written into the header, which adds a line to a
        // source the model wrote without one, so the text get_source returns and the line numbers of its
        // errors would no longer match what the model sent. A host opts in by naming a folder.
        string AiModsDefaultFolder => "";

        /// <summary>
        /// Maximum tokens.
        /// </summary>
        int MaxTokens => 0;

        /// <summary>
        /// When true, the pre-flight token estimate is nudged toward observed real prompt tokens (bounded).
        /// The script-aware base estimate always applies.
        /// </summary>
        bool EnableTokenCalibration => true;

        /// <summary>
        /// Stable key used to persist token-estimator calibration, usually the active model id.
        /// </summary>
        string TokenCalibrationModelKey => "default";

        /// <summary>
        /// Automatic compaction (the default, on). The conversation sent to the model only grows at its end; when the
        /// next request would reach <see cref="ConversationCompactionTriggerRatio"/> of the context window (or the role's
        /// <see cref="AgentMemoryPolicy.RoleMemoryConfig.MaxChatHistoryMessages"/>), one summarizing request turns it
        /// into a frozen summary, and the conversation continues from it. Off: no summarizing request; at the threshold
        /// <see cref="ConversationCompactionFallback"/> applies. <c>/compact</c> and
        /// <see cref="IAiOrchestrationService.CompactConversationAsync"/> work either way. Read on every request.
        /// </summary>
        bool EnableConversationHistorySummarization => true;

        /// <summary>
        /// The summary budget in estimated tokens: the output cap of the summarizing request. The summary is cut to it
        /// once, when it is written, and sent unchanged afterwards. <c>0</c> derives it from the window (an eighth of
        /// it, 256 to 8,192 tokens; 2,048 when the window is unknown). Default
        /// <see cref="DefaultConversationRolledSummaryMaxTokens"/> (2048).
        /// </summary>
        int ConversationRolledSummaryMaxTokens => DefaultConversationRolledSummaryMaxTokens;

        /// <summary>
        /// Share of the context window (system prompt, tools, conversation, per-turn tail, user payload and the output
        /// reserve) the next request may reach before the history is compacted; also the in-turn tool loop's threshold.
        /// A role may set its own (<see cref="AgentMemoryPolicy.SetCompactionTriggerRatio"/>). Invalid values fall back
        /// to <see cref="CoreAISettings.DefaultConversationCompactionTriggerRatio"/> (0.8).
        /// </summary>
        float ConversationCompactionTriggerRatio => 0.8f;

        /// <summary>
        /// The routing profile the summarizing request uses; empty (the default) uses the session's own route, which
        /// also lets the provider serve the conversation from its prompt cache. A different profile is a different
        /// prefix, so it pays for the whole conversation once per compaction.
        /// </summary>
        string ConversationCompactionRoutingProfileId => "";

        /// <summary>
        /// What happens at the threshold when no summary can be written (the request failed, timed out, returned
        /// nothing, or automatic compaction is off). Default <see cref="Ai.ConversationCompactionFallback.DropOldest"/>.
        /// </summary>
        ConversationCompactionFallback ConversationCompactionFallback => ConversationCompactionFallback.DropOldest;

        /// <summary>
        /// When true (the default), an exact consecutive duplicate (same role, same trimmed text) is left out of the
        /// prompt copy of the history. The decision for a message depends only on the message before it, so it never
        /// changes and the history still only grows at its end. The durable history is never changed.
        /// </summary>
        bool EnableContextPruning => true;

        /// <summary>
        /// Tool invocation marshaler.
        /// </summary>
        ILlmAsyncMarshaler ToolInvocationMarshaler => PassThroughLlmAsyncMarshaler.Instance;

        /// <summary>
        /// Optional hard cap in characters before a tool result is sent to the model. Zero disables it (default).
        /// Skill reads are exempt.
        /// </summary>
        int MaxToolResultChars => 0;

        /// <summary>Size above which a complete tool result gets a cost advisory. Zero disables it.</summary>
        int ToolResultWarnChars => CoreAISettings.DefaultToolResultWarnChars;

        /// <summary>Context window for tool result delivery when the route has none. Zero disables the assumption.</summary>
        int AssumedContextWindowTokens => CoreAISettings.DefaultAssumedContextWindowTokens;

        /// <summary>
        /// Default per-tool execution timeout in milliseconds. If a tool body does not complete
        /// within this window, the invocation is cancelled and an error result is returned to the model.
        /// Default 30000 ms (30 seconds). 0 = no per-tool timeout (relies on outer orchestrator timeout only).
        /// </summary>
        int DefaultToolTimeoutMs => 30000;

        /// <summary>
        /// When greater than zero, the total accumulated response text is soft-truncated at this character count.
        /// Prevents runaway generation. Default 0 = disabled. Users opt in via Inspector.
        /// </summary>
        int MaxResponseChars => 0;

        /// <summary>
        /// Maximum tool-call roundtrips (iterations) within a single request. One roundtrip = one LLM call +
        /// one tool-execution batch. Prevents infinite tool-calling loops. Default 20.
        /// <para>
        /// <b>Value meaning (identical at every level):</b> a positive number caps the loop;
        /// <c>0</c> = UNLIMITED (cap disabled). At the global level a negative value is clamped back to the
        /// default; at the per-agent / per-call level <c>null</c> means "inherit the next level down".
        /// </para>
        /// <para>
        /// <b>Resolution priority (highest first):</b>
        /// per-call <c>AiTaskRequest.MaxToolCallRoundtrips</c> →
        /// per-agent <see cref="AgentBuilder.WithMaxToolCallRoundtrips"/> →
        /// this global setting. The built-in <c>Agent</c>, <c>Creator</c> and <c>Builder</c> roles default to <c>0</c>
        /// (unlimited). When the cap is hit, the agent stops and logs a warning explaining how to raise it.
        /// </para>
        /// </summary>
        int MaxToolCallRoundtrips => 0;

        /// <summary>
        /// USD price per 1K prompt/input tokens for the token-budget overlay cost estimate.
        /// Default 0 = pricing unset; the overlay shows token counts only.
        /// </summary>
        float InputTokenPricePer1KUsd => 0f;

        /// <summary>
        /// USD price per 1K completion/output tokens for the token-budget overlay cost estimate.
        /// Default 0 = pricing unset; the overlay shows token counts only.
        /// </summary>
        float OutputTokenPricePer1KUsd => 0f;

        /// <summary>
        /// Maximum number of tool calls within a single batch (one LLM turn) that may execute concurrently.
        /// Default 4. A value of <c>1</c> (or lower) forces the original strictly-sequential execution path.
        /// State-mutating built-in tools (e.g. <c>memory</c>, <c>manage_mods</c>, <c>manage_skills</c>) are always
        /// serialized relative to each other regardless of this value; only independent/read tools run in parallel.
        /// Result order is always preserved (original call order), independent of completion order.
        /// </summary>
        int MaxParallelToolCalls => 4;
    }
}
