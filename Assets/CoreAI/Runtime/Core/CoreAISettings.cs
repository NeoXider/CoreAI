using CoreAI.Ai;

namespace CoreAI
{
    /// <summary>
    /// Static proxy for process-wide CoreAI runtime settings and test-time in-memory overrides.
    /// </summary>
    public static class CoreAISettings
    {
        // WHY: One monitor guards every override field, so a read of any override waits for a concurrent
        // WHY: ResetOverrides or setter to finish and never tears a nullable value or the prompt-prefix pair.
        // WHY: Several separate reads are still several moments: a caller that needs a set of settings from one
        // WHY: moment must not reset concurrently. Getters read _instance directly inside the lock instead of
        // WHY: calling Instance, which would be a nested acquisition of the same monitor. The lock allocates
        // WHY: nothing.
        private static readonly object _lock = new();

        /// <summary>
        /// Global settings instance for CoreAI. /// /// ///.</summary>
        public static ICoreAISettings Instance
        {
            get
            {
                lock (_lock)
                {
                    return _instance;
                }
            }
            set
            {
                lock (_lock)
                {
                    _instance = value;
                }
            }
        }

        private static ICoreAISettings _instance;

        #region Override storage (nullable; null means "use Instance")

        private static int? _maxLuaRepairRetries;
        private static bool? _enableMeaiDebugLogging;
        private static int? _llmRequestTimeoutSeconds;
        private static float? _llmResponseWaitTimeoutSeconds;
        private static int? _maxLlmRequestRetries;
        private static int? _maxContextOverflowRetries;
        private static bool? _enableHttpDebugLogging;
        private static bool? _logTokenUsage;
        private static bool? _logLlmLatency;
        private static bool? _logLlmConnectionErrors;
        private static int? _contextWindowTokens;
        private static string _universalSystemPromptPrefix;
        private static bool _universalSystemPromptPrefixSet;
        private static float? _temperature;
        private static bool? _overrideTemperature;
        private static int? _maxToolCallRetries;
        private static bool? _logToolCalls;
        private static bool? _logToolCallArguments;
        private static bool? _logToolCallResults;
        private static bool? _logMeaiToolCallingSteps;
        private static bool? _allowDuplicateToolCalls;
        private static bool? _enableStreaming;
        private static bool? _enableLuaOnWebGl;
        private static bool? _enableTokenCalibration;
        private static float? _conversationCompactionTriggerRatio;
        private static bool? _enableContextPruning;
        private static bool? _enableConversationHistorySummarization;
        private static int? _conversationRolledSummaryMaxTokens;
        private static int? _traceReasoningMaxChars;
        private static string _conversationCompactionRoutingProfileId;
        private static ConversationCompactionFallback? _conversationCompactionFallback;
        private static int? _defaultToolTimeoutMs;
        private static int? _maxResponseChars;
        private static int? _maxToolCallRoundtrips;
        private static int? _maxParallelToolCalls;

        #endregion

        #region Defaults

        private const int DefaultMaxLuaRepairRetries = 3;
        private const bool DefaultEnableMeaiDebugLogging = false;
        private const int DefaultLlmRequestTimeoutSeconds = 0;
        private const int DefaultMaxLlmRequestRetries = 1;
        private const int DefaultMaxContextOverflowRetries = 3;
        private const bool DefaultEnableHttpDebugLogging = false;
        private const bool DefaultLogTokenUsage = true;
        private const bool DefaultLogLlmLatency = true;
        private const bool DefaultLogLlmConnectionErrors = true;

        /// <summary>Default model context window in tokens (128K = 131072).</summary>
        public const int DefaultContextWindowTokens = 131072;

        /// <summary>
        /// Effectively-unlimited context window sentinel (16M tokens) used when no explicit window
        /// override is configured: client-side history budgeting/compaction never binds and the
        /// provider enforces its own real limit. Large enough for any model, small enough that
        /// downstream token/char arithmetic (e.g. tokens*4 chars) stays far from int overflow.
        /// </summary>
        public const int UnlimitedContextWindowTokens = 16_777_216;

        private const float DefaultTemperature = 0.1f;
        private const bool DefaultOverrideTemperature = false;
        private const int DefaultMaxToolCallRetries = 3;
        private const bool DefaultLogToolCalls = true;
        private const bool DefaultLogToolCallArguments = true;
        private const bool DefaultLogToolCallResults = true;
        private const bool DefaultLogMeaiToolCallingSteps = true;
        private const bool DefaultAllowDuplicateToolCalls = false;
        private const bool DefaultEnableStreaming = true;
        private const bool DefaultEnableLuaOnWebGl = true;
        public const bool DefaultEnableTokenCalibration = true;
        public const float DefaultConversationCompactionTriggerRatio = 0.8f;
        public const bool DefaultEnableContextPruning = true;
        public const bool DefaultEnableConversationHistorySummarization = true;
        /// <summary>Default size above which a tool result gets a cost advisory.</summary>
        public const int DefaultToolResultWarnChars = 32_000;
        /// <summary>Default context window for tool result delivery when the route has no known window.</summary>
        public const int DefaultAssumedContextWindowTokens = 32_768;
        private const int DefaultDefaultToolTimeoutMs = 30000;
        private const int DefaultMaxResponseChars = 0;

        private const int DefaultMaxToolCallRoundtrips = 0;
        private const int DefaultMaxParallelToolCalls = 4;

        internal const string DefaultUniversalSystemPromptPrefix =
            "CRITICAL RULES FOR ALL AGENTS:\n" +
            "1. TOOL CALLING: When tools/functions are available, you MUST use them (function calling format). NEVER output JSON in your text response if tools are available to do the job.\n" +
            "2. STRICT ADHERENCE: You must follow the user's task or hint EXACTLY. Do not hallucinate, invent, or add creative flair to tool arguments unless strictly requested.\n" +
            "3. NO CHIT-CHAT: Respond concisely. Do not explain what you are doing unless asked.\n" +
            "4. TOOL LIFECYCLE: If a tool returns a success message, continue with the NEXT step of the task. Do not call the same tool again with the same arguments.";

        #endregion

        #region Properties - delegate to Instance, allow override

        /// <summary>
        /// How many Lua repair attempts are allowed after execution failures. ///.</summary>
        public static int MaxLuaRepairRetries
        {
            get
            {
                lock (_lock)
                {
                    return _maxLuaRepairRetries ?? _instance?.MaxLuaRepairRetries ?? DefaultMaxLuaRepairRetries;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxLuaRepairRetries = value;
                }
            }
        }

        /// <summary>
        /// Whether MEAI integration diagnostics are written to the log. ///.</summary>
        public static bool EnableMeaiDebugLogging
        {
            get
            {
                lock (_lock)
                {
                    return _enableMeaiDebugLogging ?? _instance?.EnableMeaiDebugLogging ?? DefaultEnableMeaiDebugLogging;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableMeaiDebugLogging = value;
                }
            }
        }

        /// <summary>
        /// Timeout, in seconds, applied to LLM requests. ///.</summary>
        public static int LlmRequestTimeoutSeconds
        {
            get
            {
                lock (_lock)
                {
                    return _llmRequestTimeoutSeconds ?? (int?)_instance?.LlmRequestTimeoutSeconds ?? DefaultLlmRequestTimeoutSeconds;
                }
            }
            set
            {
                lock (_lock)
                {
                    _llmRequestTimeoutSeconds = value;
                }
            }
        }

        /// <summary>Maximum response wait or gap between model deltas; zero disables it.</summary>
        public static float LlmResponseWaitTimeoutSeconds
        {
            get
            {
                lock (_lock)
                {
                    return _llmResponseWaitTimeoutSeconds ?? _instance?.LlmResponseWaitTimeoutSeconds ?? 180f;
                }
            }
            set
            {
                lock (_lock)
                {
                    _llmResponseWaitTimeoutSeconds = value;
                }
            }
        }

        /// <summary>
        /// How many times failed LLM requests may be retried. ///.</summary>
        public static int MaxLlmRequestRetries
        {
            get
            {
                lock (_lock)
                {
                    return _maxLlmRequestRetries ?? _instance?.MaxLlmRequestRetries ?? DefaultMaxLlmRequestRetries;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxLlmRequestRetries = value;
                }
            }
        }

        /// <summary>
        /// Max bounded retries after a provider context-length-exceeded error; each retry drops ~25% more of the oldest history (roadmap §5). 0 disables overflow recovery.
        /// </summary>
        public static int MaxContextOverflowRetries
        {
            get
            {
                lock (_lock)
                {
                    return _maxContextOverflowRetries ?? _instance?.MaxContextOverflowRetries ?? DefaultMaxContextOverflowRetries;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxContextOverflowRetries = value;
                }
            }
        }

        /// <summary>
        /// Whether HTTP request and response diagnostics are logged. ///.</summary>
        public static bool EnableHttpDebugLogging
        {
            get
            {
                lock (_lock)
                {
                    return _enableHttpDebugLogging ?? _instance?.EnableHttpDebugLogging ?? DefaultEnableHttpDebugLogging;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableHttpDebugLogging = value;
                }
            }
        }

        /// <summary>
        /// Whether LLM token usage metrics are logged when available. ///.</summary>
        public static bool LogTokenUsage
        {
            get
            {
                lock (_lock)
                {
                    return _logTokenUsage ?? _instance?.LogTokenUsage ?? DefaultLogTokenUsage;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logTokenUsage = value;
                }
            }
        }

        /// <summary>
        /// Whether LLM request latency is logged. ///.</summary>
        public static bool LogLlmLatency
        {
            get
            {
                lock (_lock)
                {
                    return _logLlmLatency ?? _instance?.LogLlmLatency ?? DefaultLogLlmLatency;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logLlmLatency = value;
                }
            }
        }

        /// <summary>
        /// Whether LLM connection failures are logged. ///.</summary>
        public static bool LogLlmConnectionErrors
        {
            get
            {
                lock (_lock)
                {
                    return _logLlmConnectionErrors ?? _instance?.LogLlmConnectionErrors ?? DefaultLogLlmConnectionErrors;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logLlmConnectionErrors = value;
                }
            }
        }

        /// <summary>
        /// Approximate context window size used for prompt budgeting. ///.</summary>
        public static int ContextWindowTokens
        {
            get
            {
                lock (_lock)
                {
                    return _contextWindowTokens ?? _instance?.ContextWindowTokens ?? DefaultContextWindowTokens;
                }
            }
            set
            {
                lock (_lock)
                {
                    _contextWindowTokens = value;
                }
            }
        }

        /// <summary>
        /// Universal system prompt prefix prepended to all agent prompts. ///.</summary>
        /// <example>
        /// CoreAISettings.UniversalSystemPromptPrefix =
        ///     "You are an AI agent in a Unity game. Always respond in the expected format. " +
        ///     "Never break character. Use tools when appropriate.";
        /// </example>
        public static string UniversalSystemPromptPrefix
        {
            get
            {
                lock (_lock)
                {
                    return _universalSystemPromptPrefixSet
                        ? _universalSystemPromptPrefix
                        : _instance?.UniversalSystemPromptPrefix ?? DefaultUniversalSystemPromptPrefix;
                }
            }
            set
            {
                lock (_lock)
                {
                    _universalSystemPromptPrefix = value;
                    _universalSystemPromptPrefixSet = true;
                }
            }
        }

        /// <summary>
        /// Sampling temperature value supplied to LLM backends when enabled. ///.</summary>
        public static float Temperature
        {
            get
            {
                lock (_lock)
                {
                    return _temperature ?? _instance?.Temperature ?? DefaultTemperature;
                }
            }
            set
            {
                lock (_lock)
                {
                    _temperature = value;
                }
            }
        }

        /// <summary>
        /// When <c>true</c>, <see cref="Temperature"/> is sent to LLM backends; when <c>false</c>, backends use their default sampling temperature.
        /// </summary>
        public static bool OverrideTemperature
        {
            get
            {
                lock (_lock)
                {
                    return _overrideTemperature ?? _instance?.OverrideTemperature ?? DefaultOverrideTemperature;
                }
            }
            set
            {
                lock (_lock)
                {
                    _overrideTemperature = value;
                }
            }
        }

        /// <summary>
        /// How many tool-call failures may be retried during one model request. ///.</summary>
        public static int MaxToolCallRetries
        {
            get
            {
                lock (_lock)
                {
                    return _maxToolCallRetries ?? _instance?.MaxToolCallRetries ?? DefaultMaxToolCallRetries;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxToolCallRetries = value;
                }
            }
        }

        /// <summary>
        /// Whether tool-call lifecycle events are logged. ///.</summary>
        public static bool LogToolCalls
        {
            get
            {
                lock (_lock)
                {
                    return _logToolCalls ?? _instance?.LogToolCalls ?? DefaultLogToolCalls;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logToolCalls = value;
                }
            }
        }

        /// <summary>
        /// Whether tool-call arguments are included in logs. ///.</summary>
        public static bool LogToolCallArguments
        {
            get
            {
                lock (_lock)
                {
                    return _logToolCallArguments ?? _instance?.LogToolCallArguments ?? DefaultLogToolCallArguments;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logToolCallArguments = value;
                }
            }
        }

        /// <summary>
        /// Whether tool-call results are included in logs. ///.</summary>
        public static bool LogToolCallResults
        {
            get
            {
                lock (_lock)
                {
                    return _logToolCallResults ?? _instance?.LogToolCallResults ?? DefaultLogToolCallResults;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logToolCallResults = value;
                }
            }
        }

        /// <summary>
        /// Whether detailed MEAI tool-calling steps are logged. ///.</summary>
        public static bool LogMeaiToolCallingSteps
        {
            get
            {
                lock (_lock)
                {
                    return _logMeaiToolCallingSteps ?? _instance?.LogMeaiToolCallingSteps ?? DefaultLogMeaiToolCallingSteps;
                }
            }
            set
            {
                lock (_lock)
                {
                    _logMeaiToolCallingSteps = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.TraceReasoningMaxChars"/>
        public static int TraceReasoningMaxChars
        {
            get
            {
                lock (_lock)
                {
                    return MathMaxZero(value: _traceReasoningMaxChars ?? _instance?.TraceReasoningMaxChars ??
                        ICoreAISettings.DefaultTraceReasoningMaxChars);
                }
            }
            set
            {
                lock (_lock)
                {
                    _traceReasoningMaxChars = value;
                }
            }
        }

        /// <summary>
        /// Whether identical tool calls may run more than once in a request. ///.</summary>
        public static bool AllowDuplicateToolCalls
        {
            get
            {
                lock (_lock)
                {
                    return _allowDuplicateToolCalls ?? _instance?.AllowDuplicateToolCalls ?? DefaultAllowDuplicateToolCalls;
                }
            }
            set
            {
                lock (_lock)
                {
                    _allowDuplicateToolCalls = value;
                }
            }
        }

        /// <summary>
        /// Whether streaming LLM responses are enabled when supported. ///.</summary>
        public static bool EnableStreaming
        {
            get
            {
                lock (_lock)
                {
                    return _enableStreaming ?? _instance?.EnableStreaming ?? DefaultEnableStreaming;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableStreaming = value;
                }
            }
        }

        /// <summary>Obsolete and read by nothing; see <see cref="ICoreAISettings.EnableLuaOnWebGl"/>.</summary>
        [System.Obsolete(
            message:
            "Read by nothing: Lua-CSharp runs on the WebGL player like on every other one, so there is no WebGL Lua switch. To ship a build without Lua, leave CoreAiModsLifetimeScope out of the scene (or build without the COREAI_LUA define); to keep mods but not AI-written Lua, leave the lua-builder tool profile off the roles.")]
        public static bool EnableLuaOnWebGl
        {
            get
            {
                lock (_lock)
                {
                    return _enableLuaOnWebGl ?? _instance?.EnableLuaOnWebGl ?? DefaultEnableLuaOnWebGl;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableLuaOnWebGl = value;
                }
            }
        }

        /// <summary>
        /// When true, the pre-flight token estimate is nudged toward observed real prompt tokens (bounded).
        /// The script-aware base estimate always applies.
        /// </summary>
        public static bool EnableTokenCalibration
        {
            get
            {
                lock (_lock)
                {
                    return _enableTokenCalibration ?? _instance?.EnableTokenCalibration ?? DefaultEnableTokenCalibration;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableTokenCalibration = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.EnableConversationHistorySummarization"/>
        public static bool EnableConversationHistorySummarization
        {
            get
            {
                lock (_lock)
                {
                    return _enableConversationHistorySummarization ?? _instance?.EnableConversationHistorySummarization ??
                        DefaultEnableConversationHistorySummarization;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableConversationHistorySummarization = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.ConversationRolledSummaryMaxTokens"/>
        public static int ConversationRolledSummaryMaxTokens
        {
            get
            {
                lock (_lock)
                {
                    return MathMaxZero(value: _conversationRolledSummaryMaxTokens ??
                        _instance?.ConversationRolledSummaryMaxTokens ??
                        ICoreAISettings.DefaultConversationRolledSummaryMaxTokens);
                }
            }
            set
            {
                lock (_lock)
                {
                    _conversationRolledSummaryMaxTokens = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionRoutingProfileId"/>
        public static string ConversationCompactionRoutingProfileId
        {
            get
            {
                lock (_lock)
                {
                    return _conversationCompactionRoutingProfileId ?? _instance?.ConversationCompactionRoutingProfileId ?? "";
                }
            }
            set
            {
                lock (_lock)
                {
                    _conversationCompactionRoutingProfileId = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionFallback"/>
        public static ConversationCompactionFallback ConversationCompactionFallback
        {
            get
            {
                lock (_lock)
                {
                    return _conversationCompactionFallback ?? _instance?.ConversationCompactionFallback ??
                        ConversationCompactionFallback.DropOldest;
                }
            }
            set
            {
                lock (_lock)
                {
                    _conversationCompactionFallback = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionTriggerRatio"/>
        public static float ConversationCompactionTriggerRatio
        {
            get
            {
                lock (_lock)
                {
                    return _conversationCompactionTriggerRatio ?? _instance?.ConversationCompactionTriggerRatio ??
                        DefaultConversationCompactionTriggerRatio;
                }
            }
            set
            {
                lock (_lock)
                {
                    _conversationCompactionTriggerRatio = value;
                }
            }
        }

        /// <inheritdoc cref="ICoreAISettings.EnableContextPruning"/>
        public static bool EnableContextPruning
        {
            get
            {
                lock (_lock)
                {
                    return _enableContextPruning ?? _instance?.EnableContextPruning ?? DefaultEnableContextPruning;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enableContextPruning = value;
                }
            }
        }

        /// <summary>
        /// Optional hard cap on tool result characters. Zero disables it (default).
        /// </summary>
        public static int MaxToolResultChars => Instance?.MaxToolResultChars ?? 0;

        /// <summary>Size above which a complete tool result gets a cost advisory. Zero disables it.</summary>
        public static int ToolResultWarnChars => Instance?.ToolResultWarnChars ?? DefaultToolResultWarnChars;

        /// <summary>The live host's assumed tool result context window in tokens.</summary>
        public static int AssumedContextWindowTokens =>
            Instance?.AssumedContextWindowTokens ?? DefaultAssumedContextWindowTokens;

        /// <summary>
        /// Per-tool execution timeout (ms). 0 = no per-tool timeout.
        /// Default: 30000 (30 seconds).
        /// </summary>
        public static int DefaultToolTimeoutMs
        {
            get
            {
                lock (_lock)
                {
                    return _defaultToolTimeoutMs ?? _instance?.DefaultToolTimeoutMs ?? DefaultDefaultToolTimeoutMs;
                }
            }
            set
            {
                lock (_lock)
                {
                    _defaultToolTimeoutMs = value;
                }
            }
        }

        /// <summary>
        /// Max response chars from the model before soft-truncation. 0 = disabled.
        /// </summary>
        public static int MaxResponseChars
        {
            get
            {
                lock (_lock)
                {
                    return _maxResponseChars ?? _instance?.MaxResponseChars ?? DefaultMaxResponseChars;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxResponseChars = value;
                }
            }
        }

        /// <summary>
        /// Max tool-call roundtrips per request. Prevents infinite loops. Default: 20.
        /// <c>0</c> = unlimited (cap disabled). Per-agent and per-call overrides take priority.
        /// </summary>
        public static int MaxToolCallRoundtrips
        {
            get
            {
                lock (_lock)
                {
                    return _maxToolCallRoundtrips ?? _instance?.MaxToolCallRoundtrips ?? DefaultMaxToolCallRoundtrips;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxToolCallRoundtrips = value;
                }
            }
        }

        /// <summary>
        /// Max tool calls within one batch that may run concurrently. 1 (or less) = sequential.
        /// Default: 4.
        /// </summary>
        public static int MaxParallelToolCalls
        {
            get
            {
                lock (_lock)
                {
                    return _maxParallelToolCalls ?? _instance?.MaxParallelToolCalls ?? DefaultMaxParallelToolCalls;
                }
            }
            set
            {
                lock (_lock)
                {
                    _maxParallelToolCalls = value;
                }
            }
        }

        #endregion

        /// <summary>
        /// Clears all process-level setting overrides atomically with respect to concurrent
        /// property reads: subsequent reads fall back to the active <see cref="Instance"/> or
        /// the built-in defaults, never to a mix of cleared and uncleared overrides.
        /// </summary>
        public static void ResetOverrides()
        {
            lock (_lock)
            {
                _maxLuaRepairRetries = null;
                _enableMeaiDebugLogging = null;
                _llmRequestTimeoutSeconds = null;
                _llmResponseWaitTimeoutSeconds = null;
                _maxLlmRequestRetries = null;
                _maxContextOverflowRetries = null;
                _enableHttpDebugLogging = null;
                _logTokenUsage = null;
                _logLlmLatency = null;
                _logLlmConnectionErrors = null;
                _contextWindowTokens = null;
                _universalSystemPromptPrefix = null;
                _universalSystemPromptPrefixSet = false;
                _temperature = null;
                _overrideTemperature = null;
                _maxToolCallRetries = null;
                _logToolCalls = null;
                _logToolCallArguments = null;
                _logToolCallResults = null;
                _logMeaiToolCallingSteps = null;
                _allowDuplicateToolCalls = null;
                _enableStreaming = null;
                _enableLuaOnWebGl = null;
                _enableTokenCalibration = null;
                _conversationCompactionTriggerRatio = null;
                _enableContextPruning = null;
                _enableConversationHistorySummarization = null;
                _conversationRolledSummaryMaxTokens = null;
                _traceReasoningMaxChars = null;
                _conversationCompactionRoutingProfileId = null;
                _conversationCompactionFallback = null;
                _defaultToolTimeoutMs = null;
                _maxResponseChars = null;
                _maxToolCallRoundtrips = null;
                _maxParallelToolCalls = null;
            }
        }

        private static int MathMaxZero(int value)
        {
            return value < 0 ? 0 : value;
        }
    }
}
