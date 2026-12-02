using CoreAI.Ai;

namespace CoreAI
{
    /// <summary>
    /// Mutable Unity-free implementation of <see cref="ICoreAISettings"/> for tests and runtime bootstrap.
    /// Unity projects should author these values through CoreAISettingsAsset and pass around this interface.
    /// </summary>
    public sealed class CoreAISettingsOptions : ICoreAISettings
    {
        public int MaxLuaRepairRetries { get; set; } = 3;
        public bool EnableMeaiDebugLogging { get; set; }
        public float LlmRequestTimeoutSeconds { get; set; }
        public float LlmResponseWaitTimeoutSeconds { get; set; } = 180f;
        public int MaxLlmRequestRetries { get; set; } = 1;
        public int MaxContextOverflowRetries { get; set; } = 3;
        public bool EnableHttpDebugLogging { get; set; }
        public bool LogTokenUsage { get; set; } = true;
        public bool LogLlmLatency { get; set; } = true;
        public bool LogLlmConnectionErrors { get; set; } = true;
        public int ContextWindowTokens { get; set; } = CoreAISettings.DefaultContextWindowTokens;

        // WHY: The canonical prefix, not a paraphrase. This class used to declare its own short
        // "Respond concisely..." string, so every host bootstrapped through it silently lost the
        // CRITICAL RULES block - including "NEVER output JSON in your text response if tools are
        // available", the rule that keeps models on the function-calling channel.
        public string UniversalSystemPromptPrefix { get; set; } =
            CoreAISettings.DefaultUniversalSystemPromptPrefix;

        public string ToolContractAdditionalInstructions { get; set; } = "";
        public float Temperature { get; set; } = 0.1f;
        public bool OverrideTemperature { get; set; }
        public LlmReasoningEffort ReasoningEffort { get; set; } = LlmReasoningEffort.Medium;
        public LlmReasoningDialect ReasoningDialect { get; set; } = LlmReasoningDialect.Auto;
        public LlmReasoningEffort SecondaryReasoningEffort { get; set; } = LlmReasoningEffort.Default;
        public LlmReasoningDialect SecondaryReasoningDialect { get; set; } = LlmReasoningDialect.Auto;
        public int MaxToolCallRetries { get; set; } = 3;
        public bool LogToolCalls { get; set; } = true;
        public bool LogToolCallArguments { get; set; } = true;
        public bool LogToolCallResults { get; set; } = true;
        public bool LogMeaiToolCallingSteps { get; set; } = true;

        /// <inheritdoc cref="ICoreAISettings.TraceReasoningMaxChars"/>
        public int TraceReasoningMaxChars { get; set; } = ICoreAISettings.DefaultTraceReasoningMaxChars;
        public bool AllowDuplicateToolCalls { get; set; }
        public bool EnableStreaming { get; set; } = true;
        public int MaxTokens { get; set; } = 262144;
        public bool EnableTokenCalibration { get; set; } = CoreAISettings.DefaultEnableTokenCalibration;
        public string TokenCalibrationModelKey { get; set; } = "default";
        /// <inheritdoc cref="ICoreAISettings.EnableConversationHistorySummarization"/>
        public bool EnableConversationHistorySummarization { get; set; } =
            CoreAISettings.DefaultEnableConversationHistorySummarization;

        // WHY: 0 derives the budget from the window, so the implicit default must be the interface's documented
        // 2,048-token budget; otherwise options-based hosts would get a different budget than the asset.
        /// <inheritdoc cref="ICoreAISettings.ConversationRolledSummaryMaxTokens"/>
        public int ConversationRolledSummaryMaxTokens { get; set; } =
            ICoreAISettings.DefaultConversationRolledSummaryMaxTokens;

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionRoutingProfileId"/>
        public string ConversationCompactionRoutingProfileId { get; set; } = "";

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionFallback"/>
        public ConversationCompactionFallback ConversationCompactionFallback { get; set; } =
            ConversationCompactionFallback.DropOldest;

        public float ConversationCompactionTriggerRatio { get; set; } =
            CoreAISettings.DefaultConversationCompactionTriggerRatio;

        public bool EnableContextPruning { get; set; } = CoreAISettings.DefaultEnableContextPruning;

        public ILlmAsyncMarshaler ToolInvocationMarshaler { get; set; } = PassThroughLlmAsyncMarshaler.Instance;
        public int MaxToolResultChars { get; set; }
        public int ToolResultWarnChars { get; set; } = CoreAISettings.DefaultToolResultWarnChars;
        public int AssumedContextWindowTokens { get; set; } = CoreAISettings.DefaultAssumedContextWindowTokens;
        public int DefaultToolTimeoutMs { get; set; } = 30000;
        public int MaxResponseChars { get; set; }
        public int MaxToolCallRoundtrips { get; set; }
        public int MaxParallelToolCalls { get; set; } = 4;

        // WHY: These four were never declared here, so the compiler silently bound them to the default
        // interface members and From() could not copy them. AllowWorldPrimitives in particular meant a
        // host that had DISABLED primitive spawning got it re-enabled the moment its settings round-tripped
        // through this class, and the per-token prices reset to 0 (cost overlay shows tokens only).
        public bool AllowWorldPrimitives { get; set; } = true;

        [System.Obsolete(
            message:
            "Read by nothing: Lua-CSharp runs on the WebGL player like on every other one, so there is no WebGL Lua switch. To ship a build without Lua, leave CoreAiModsLifetimeScope out of the scene (or build without the COREAI_LUA define); to keep mods but not AI-written Lua, leave the lua-builder tool profile off the roles.")]
        public bool EnableLuaOnWebGl { get; set; } = true;

        public float InputTokenPricePer1KUsd { get; set; }
        public float OutputTokenPricePer1KUsd { get; set; }

        /// <inheritdoc cref="ICoreAISettings.AiModsDefaultFolder"/>
        public string AiModsDefaultFolder { get; set; } = "";

        public static CoreAISettingsOptions From(ICoreAISettings source)
        {
            if (source == null) return new CoreAISettingsOptions();

            return new CoreAISettingsOptions
            {
                MaxLuaRepairRetries = source.MaxLuaRepairRetries,
                EnableMeaiDebugLogging = source.EnableMeaiDebugLogging,
                LlmRequestTimeoutSeconds = source.LlmRequestTimeoutSeconds,
                LlmResponseWaitTimeoutSeconds = source.LlmResponseWaitTimeoutSeconds,
                MaxLlmRequestRetries = source.MaxLlmRequestRetries,
                MaxContextOverflowRetries = source.MaxContextOverflowRetries,
                EnableHttpDebugLogging = source.EnableHttpDebugLogging,
                LogTokenUsage = source.LogTokenUsage,
                LogLlmLatency = source.LogLlmLatency,
                LogLlmConnectionErrors = source.LogLlmConnectionErrors,
                ContextWindowTokens = source.ContextWindowTokens,
                UniversalSystemPromptPrefix = source.UniversalSystemPromptPrefix,
                ToolContractAdditionalInstructions = source.ToolContractAdditionalInstructions,
                Temperature = source.Temperature,
                OverrideTemperature = source.OverrideTemperature,
                ReasoningEffort = source.ReasoningEffort,
                ReasoningDialect = source.ReasoningDialect,
                SecondaryReasoningEffort = source.SecondaryReasoningEffort,
                SecondaryReasoningDialect = source.SecondaryReasoningDialect,
                MaxToolCallRetries = source.MaxToolCallRetries,
                LogToolCalls = source.LogToolCalls,
                LogToolCallArguments = source.LogToolCallArguments,
                LogToolCallResults = source.LogToolCallResults,
                LogMeaiToolCallingSteps = source.LogMeaiToolCallingSteps,
                TraceReasoningMaxChars = source.TraceReasoningMaxChars,
                AllowDuplicateToolCalls = source.AllowDuplicateToolCalls,
                EnableStreaming = source.EnableStreaming,
                MaxTokens = source.MaxTokens,
                EnableTokenCalibration = source.EnableTokenCalibration,
                TokenCalibrationModelKey = source.TokenCalibrationModelKey,
                EnableConversationHistorySummarization = source.EnableConversationHistorySummarization,
                ConversationRolledSummaryMaxTokens = source.ConversationRolledSummaryMaxTokens,
                ConversationCompactionRoutingProfileId = source.ConversationCompactionRoutingProfileId,
                ConversationCompactionFallback = source.ConversationCompactionFallback,
                ConversationCompactionTriggerRatio = source.ConversationCompactionTriggerRatio,
                EnableContextPruning = source.EnableContextPruning,
                ToolInvocationMarshaler = source.ToolInvocationMarshaler,
                MaxToolResultChars = source.MaxToolResultChars,
                ToolResultWarnChars = source.ToolResultWarnChars,
                AssumedContextWindowTokens = source.AssumedContextWindowTokens,
                DefaultToolTimeoutMs = source.DefaultToolTimeoutMs,
                MaxResponseChars = source.MaxResponseChars,
                MaxToolCallRoundtrips = source.MaxToolCallRoundtrips,
                MaxParallelToolCalls = source.MaxParallelToolCalls,
                AllowWorldPrimitives = source.AllowWorldPrimitives,
#pragma warning disable CS0618
                // WHY copied although obsolete: a host that still reads it gets back the value it wrote.
                EnableLuaOnWebGl = source.EnableLuaOnWebGl,
#pragma warning restore CS0618
                InputTokenPricePer1KUsd = source.InputTokenPricePer1KUsd,
                OutputTokenPricePer1KUsd = source.OutputTokenPricePer1KUsd,
                AiModsDefaultFolder = source.AiModsDefaultFolder ?? ""
            };
        }
    }
}
