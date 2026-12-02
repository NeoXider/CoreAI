using CoreAI;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Serialization;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Legacy coarse backend selector surfaced in older scenes.</summary>
    public enum LlmBackendType
    {
        /// <summary>Try LLMUnity, then HTTP, then Offline.</summary>
        Auto = 0,

        /// <summary>On-device GGUF via LLMUnity.</summary>
        LlmUnity = 1,

        /// <summary>Uses the built-in OpenAI-compatible HTTP transport as the primary LLM backend.</summary>
        OpenAiHttp = 2,

        /// <summary>Uses the offline fallback backend instead of a remote LLM provider.</summary>
        Offline = 3
    }

    /// <summary>
    /// Vision / multimodal capability gate for the configured model. Controls whether CoreAI attaches
    /// images to user messages and registers the <c>camera</c> tool.
    /// </summary>
    public enum VisionSupportMode
    {
        /// <summary>Require capability information from the selected route.</summary>
        Auto = 0,

        /// <summary>Force vision on (model is known to be multimodal).</summary>
        On = 1,

        /// <summary>Force vision off (text-only model): never attach images, never register vision tools.</summary>
        Off = 2
    }

    /// <summary>Preference order inside <see cref="LlmBackendType.Auto"/>.</summary>
    public enum LlmAutoPriority
    {
        /// <summary>Prefers LLMUnity and falls back to HTTP when configured.</summary>
        LlmUnityFirst = 0,

        /// <summary>Prefers HTTP and falls back to LLMUnity when configured.</summary>
        HttpFirst = 1
    }

    /// <summary>
    /// ScriptableObject implementation of CoreAI runtime and LLM settings.
    /// </summary>
    [CreateAssetMenu(menuName = "CoreAI/CoreAI Settings", fileName = "CoreAISettings")]
    public sealed class CoreAISettingsAsset : ScriptableObject, ICoreAISettings, ISerializationCallbackReceiver
    {
        #region Singleton

        private static CoreAISettingsAsset _instance;

        /// <summary>Resources-backed singleton (<c>CoreAISettings</c>) overridden by LifetimeScope injection.</summary>
        public static CoreAISettingsAsset Instance
        {
            get
            {
                if (_instance == null) _instance = Resources.Load<CoreAISettingsAsset>(path: "CoreAISettings");

                return _instance;
            }
        }

        /// <summary>Assign runtime instance from composition root.</summary>
        public static void SetInstance(CoreAISettingsAsset settings)
        {
            _instance = settings;
        }

        /// <summary>Clears static cache (tests).</summary>
        public static void ResetInstance()
        {
            _instance = null;
        }

        #endregion

        #region LLM settings

        [Header(header: "LLM Backend")]
        [Tooltip(tooltip: "Runtime backend preset: Auto, LLMUnity, HTTP API, or Offline.")]
        [SerializeField]
        private LlmBackendType backendType = LlmBackendType.Auto;

        [Tooltip(tooltip: "Product-facing LLM mode. Auto preserves legacy backend selection.")]
        [SerializeField]
        private LlmExecutionMode executionMode = LlmExecutionMode.Auto;

        [Tooltip(tooltip: "When backend is Auto, prefer LLMUnity or HTTP API first.")]
        [SerializeField]
        private LlmAutoPriority autoPriority = LlmAutoPriority.LlmUnityFirst;

        [Header(header: "HTTP API (OpenAI-compatible)")]
        [Tooltip(
            tooltip:
            "Base URL without trailing slash (e.g., https://api.openai.com/v1 or http://localhost:1234/v1 for LM Studio).")]
        [SerializeField]
        private string apiBaseUrl = "http://localhost:1234/v1";

        [Tooltip(tooltip: "Bearer/API key - required for hosted providers; empty for many local gateways.")]
        [SerializeField]
        private string apiKey = "";

        [Tooltip(
            tooltip: "Model identifier passed to OpenAI-compatible servers (gpt-4o-mini, qwen3.5-4b, etc.). " +
                     "Required for every client-owned mode - there is no built-in default. " +
                     "Leave empty under ServerManagedApi: the backend picks the model.")]
        [SerializeField]
        private string modelName = "";

        [Tooltip(
            tooltip: "Vision / multimodal capability of the configured model.\n" +
                     "Auto: use route capability when available. Unknown routes stay text-only.\n" +
                     "On: force-enable image attachments + the camera tool.\n" +
                     "Off: never attach images and never register vision tools (text-only model).")]
        [SerializeField]
        private VisionSupportMode visionSupport = VisionSupportMode.Auto;

        [Tooltip(
            tooltip:
            "When enabled, the Temperature value below is sent to OpenAI-compatible HTTP APIs and LLMUnity (MEAI). " +
            "When disabled, sampling temperature is omitted so each backend uses its own default.")]
        [SerializeField]
        [FormerlySerializedAs(oldName: "overrideTemperature")]
        private bool enableTemperatureOverriding;

        [Tooltip(
            tooltip:
            "Sampling temperature (0.0 = deterministic, 2.0 = creative). Used only when temperature override is on.")]
        [SerializeField]
        [Range(min: 0f, max: 2f)]
        private float temperature = 0.1f;

        [Tooltip(
            tooltip:
            "When enabled, the Max Tokens value below caps completions (max_completion_tokens for the OpenAi dialect; max_tokens otherwise). " +
            "When disabled, no output cap is sent and the provider decides.")]
        [SerializeField]
        private bool enableMaxTokensOverriding;

        [Tooltip(
            tooltip: "Max tokens per completion across HTTP + LLMUnity when no per-call override. " +
                     "Used only when max tokens overriding is enabled.")]
        [SerializeField]
        [Min(min: 0)]
        private int maxTokens = 262144;

        [Header(header: "Client limits")]
        [SerializeField]
        [Min(min: 0)]
        private int maxClientLimitedRequestsPerSession;

        [SerializeField]
        [Min(min: 0)]
        private int maxClientLimitedPromptChars;

        [Tooltip(tooltip: "Total HTTP timeout seconds. Zero disables the ceiling.")]
        [SerializeField]
        [Min(min: 0)]
        private int requestTimeoutSeconds = 0;

        [Header(header: "Fallback Backend (secondary)")]
        [Tooltip(
            tooltip: "When enabled and secondary URL/model are set, requests that fail on the primary backend " +
                     "are automatically retried on the secondary. Useful for local model + cloud fallback.")]
        [SerializeField]
        private bool enableFallbackBackend;

        [Tooltip(tooltip: "Secondary backend base URL (e.g., https://api.openai.com/v1).")]
        [SerializeField]
        private string secondaryApiBaseUrl = "";

        [Tooltip(tooltip: "Secondary backend API key.")]
        [SerializeField]
        private string secondaryApiKey = "";

        [Tooltip(tooltip: "Secondary backend model name (e.g., gpt-4o-mini).")]
        [SerializeField]
        private string secondaryModelName = "";

        [Tooltip(tooltip: "Secondary provider reasoning effort. Default uses its own legacy mode or provider default.")]
        [SerializeField]
        private LlmReasoningEffort secondaryReasoningEffort = LlmReasoningEffort.Default;

        [Tooltip(tooltip: "Secondary provider reasoning wire format. Auto resolves from the secondary endpoint.")]
        [SerializeField]
        private LlmReasoningDialect secondaryReasoningDialect = LlmReasoningDialect.Auto;

        [Tooltip(tooltip: "Legacy reasoning controls for the secondary provider only.")]
        [SerializeField]
        private LlmReasoningMode secondaryReasoningMode = LlmReasoningMode.ProviderDefault;

        [Tooltip(tooltip: "Optional secondary provider thinking budget. 0 = omit.")]
        [SerializeField]
        [Min(min: 0)]
        private int secondaryThinkingBudgetTokens;

        [Tooltip(tooltip: "Optional JSON object merged into the secondary provider request body only.")]
        [TextArea(minLines: 2, maxLines: 6)]
        [SerializeField]
        private string secondaryExtraBodyJson = "";

        [Header(header: "LLMUnity (local model)")]
        [Tooltip(tooltip: "GameObject hosting LLMAgent; empty auto-detects.")]
        [SerializeField]
        private string llmUnityAgentName = "";

        [Tooltip(
            tooltip:
            "When no LLMAgent exists in loaded scenes, spawn a hidden LLM+LLMAgent host (see Runtime host name). " +
            "Disable if you always place LLMAgent in the scene manually.")]
        [SerializeField]
        private bool llmUnityAutoCreateRuntimeHost = true;

        [Tooltip(tooltip: "GameObject name for the auto-created LLMUnity host. Empty = CoreAI_LLMUnity_Runtime.")]
        [SerializeField]
        private string llmUnityRuntimeHostObjectName = "";

        [Tooltip(
            tooltip: "After play starts, warm up the local llama.cpp server so the first chat request is faster. " +
                     "Uses Startup Timeout from this asset. Disable to defer load until the first LLM call.")]
        [SerializeField]
        private bool llmUnityAutostartLocalServer = true;

        [Tooltip(tooltip: "Relative GGUF path; falls back to LLMUnity model manager hints when empty.")]
        [SerializeField]
        private string ggufModelPath = "Qwen3.5-2B-Q4_K_M.gguf";

        [Tooltip(tooltip: "Keep LLMAgent alive across loads (persist service).")]
        [SerializeField]
        private bool llmUnityDontDestroyOnLoad = true;

        [Tooltip(tooltip: "Seconds to wait for LLMUnity service startup.")]
        [SerializeField]
        [Min(min: 5f)]
        private float llmUnityStartupTimeoutSeconds = 120f;

        [Tooltip(tooltip: "Delay after local model server reports ready.")]
        [SerializeField]
        [Min(min: 0f)]
        private float llmUnityStartupDelaySeconds = 1f;

        [Tooltip(tooltip: "Keep LLMUnity server warm between turns (faster tests).")]
        [SerializeField]
        private bool llmUnityKeepAlive = false;

        [Tooltip(
            tooltip:
            "Legacy controls used when typed reasoning effort is Default. Provider Default omits legacy controls; Disabled/Enabled maps to the selected provider dialect.")]
        [SerializeField]
        private LlmReasoningMode reasoningMode = LlmReasoningMode.ProviderDefault;

        [Tooltip(tooltip: "Typed reasoning effort. Default preserves legacy controls and provider defaults.")]
        [SerializeField]
        private LlmReasoningEffort reasoningEffort = LlmReasoningEffort.Default;

        [Tooltip(tooltip: "Reasoning wire format. Auto resolves from the endpoint; LLMUnity uses Qwen Template.")]
        [SerializeField]
        private LlmReasoningDialect reasoningDialect = LlmReasoningDialect.Auto;

        [Tooltip(
            tooltip: "Optional thinking budget for compatible OpenAI-style providers. 0 = omit. " +
                     "When reasoning is enabled, the selected dialect maps this budget to its provider-specific field.")]
        [SerializeField]
        [Min(min: 0)]
        private int thinkingBudgetTokens;

        [Tooltip(
            tooltip:
            "Optional JSON object merged into OpenAI-compatible HTTP request bodies. Leave empty for provider default.")]
        [TextArea(minLines: 2, maxLines: 6)]
        [SerializeField]
        private string extraBodyJson = "";

        [Tooltip(tooltip: "Concurrent LLMUnity chat sessions (1 = strictly serial).")]
        [SerializeField]
        [Min(min: 1)]
        private int llmUnityMaxConcurrentChats = 1;

        [Tooltip(tooltip: "GPU offload depth (0 = CPU only, 99 = all layers, LM Studio style).")]
        [SerializeField]
        [Min(min: 0)]
        private int llmUnityNumGPULayers = 99;

        [Tooltip(
            tooltip:
            "TCP port for the LLMUnity built-in OpenAI-compatible server. CoreAI runs the local model as this " +
            "server and drives it through the native HTTP tool-calling pipeline (same as LM Studio). Default 13333.")]
        [SerializeField]
        [Range(min: 1024, max: 65535)]
        private int llmUnityServerPort = 13333;

        [Tooltip(
            tooltip: "Tool-call channel of the LLMUnity built-in server. Auto = native: the bundled LlamaLib v2.0.5 " +
                     "server accepts `tools` and returns `tool_calls` (its llama.cpp runs jinja templates by default). " +
                     "Text = the server rejects `tools` (llama.cpp without --jinja), so CoreAI reads tool calls from " +
                     "the model's prose. The legacy backend builds the client before the server exists, so it cannot " +
                     "probe; runtime endpoints (LlmEndpointDescriptor.ToolChannel) probe the server on activation.")]
        [SerializeField]
        private LlmToolChannel llmUnityToolChannel = LlmToolChannel.Auto;

        [Header(header: "Shared agent defaults")]
        [Tooltip(
            tooltip:
            "Universal system prefix prepended before every agent-specific system prompt. New assets start with " +
            "the package default (the CRITICAL RULES block); clear it to send no prefix.")]
        [TextArea(minLines: 3, maxLines: 6)]
        [SerializeField]
        private string universalSystemPromptPrefix = CoreAISettings.DefaultUniversalSystemPromptPrefix;

        [Tooltip(
            tooltip:
            "Optional lines appended after the built-in ## Tool Contract block when a role has tools (before the tool list). Leave empty to use only default guidance.")]
        [TextArea(minLines: 2, maxLines: 8)]
        [SerializeField]
        private string toolContractAdditionalInstructions = "";

        [Tooltip(
            tooltip: "Max Agent Lua auto-repair attempts before aborting the repair loop (resets after success).")]
        [SerializeField]
        [Min(min: 1)]
        private int maxLuaRepairRetries = 3;

        [Tooltip(tooltip: "Max consecutive tool-call failures before stopping the agent turn (resets after success).")]
        [SerializeField]
        [Min(min: 1)]
        private int maxToolCallRetries = 3;

        [Tooltip(tooltip: "Allow identical tool+args invocations back-to-back (needed for intentional repeats).")]
        [SerializeField]
        private bool allowDuplicateToolCalls = false;

        [Tooltip(
            tooltip:
            "Transport-level retries after HTTP 429 / 5xx (and equivalent failed completions). Each retry waits Retry-After or 2s, 4s, etc. (capped).")]
        [SerializeField]
        [Min(min: 1)]
        private int maxLlmRequestRetries = 1;

        [Tooltip(
            tooltip:
            "Max bounded retries after a provider context-length-exceeded error; each retry drops ~25% more of the oldest history (roadmap §5). 0 disables overflow recovery.")]
        [SerializeField]
        [Min(min: 0)]
        private int maxContextOverflowRetries = 3;

        [Tooltip(
            tooltip: "When enabled, the Context Window value below bounds client-side history budgeting/compaction. " +
                     "When disabled, no client-side window is assumed and the provider enforces its own real limit " +
                     "(context-overflow retries still recover from provider errors).")]
        [SerializeField]
        private bool enableContextWindowOverriding;

        [Tooltip(tooltip: "Context-window hint in tokens. Used only when context window overriding is enabled.")]
        [SerializeField]
        [Min(min: 256)]
        private int contextWindowTokens = CoreAISettings.DefaultContextWindowTokens;

        [Header(header: "Resilience & Safety")]
        [Tooltip(
            tooltip: "Complete results above this size get a cost advisory. Skill reads only log a diagnostic. " +
                     "0 = disable the advisory. Default 32000.")]
        [SerializeField]
        [Min(min: 0)]
        private int toolResultWarnChars = CoreAISettings.DefaultToolResultWarnChars;

        [Tooltip(tooltip: "Optional hard cap on tool result characters. 0 = off. Skill reads are exempt.")]
        [SerializeField]
        [Min(min: 0)]
        private int toolResultHardCapChars;

        [Tooltip(tooltip: "Used when tool delivery receives zero or the unlimited sentinel. Unreported routes usually arrive with the 131,072-token default. Set to 0 to skip the assumption.")]
        [SerializeField]
        [Min(min: 0)]
        private int assumedContextWindowTokens = CoreAISettings.DefaultAssumedContextWindowTokens;

        [SerializeField, HideInInspector]
        private int maxToolResultChars;

        [Tooltip(
            tooltip: "Per-tool execution timeout in milliseconds. If a tool body hangs (e.g. HTTP to a dead server), " +
                     "it is cancelled after this duration. 0 = no per-tool timeout (relies on outer orchestrator timeout). Default 30000 (30s).")]
        [SerializeField]
        [Min(min: 0)]
        private int defaultToolTimeoutMs = 30000;

        [Tooltip(
            tooltip:
            "Max total response characters from the model before soft-truncation. Prevents runaway generation. " +
            "0 = disabled (no limit). Default 0.")]
        [SerializeField]
        [Min(min: 0)]
        private int maxResponseChars;

        [Tooltip(
            tooltip: "Max tool-call roundtrips per single request. Each roundtrip = one LLM call + tool execution. " +
                     "Prevents infinite tool-calling loops. Default 20. Set to 0 to DISABLE the cap (unlimited). " +
                     "Per-agent (AgentBuilder.WithMaxToolCallRoundtrips) and per-call (AiTaskRequest) overrides win.")]
        [SerializeField]
        [Min(min: 0)]
        private int maxToolCallRoundtrips;

        [Tooltip(
            tooltip: "Max tool calls within a single LLM turn (batch) that may execute concurrently. " +
                     "1 = strictly sequential (original behavior). State-mutating built-ins (memory, manage_mods, manage_skills, world_command, " +
                     "component_command, execute_lua, call_skill_tool) " +
                     "are always serialized relative to each other; independent/read tools run in parallel. Result order is " +
                     "always preserved. Default 4.")]
        [SerializeField]
        [Range(min: 1, max: 16)]
        private int maxParallelToolCalls = 4;

        [Header(header: "World Commands")]
        [Tooltip(
            tooltip: "When on, the world_command 'spawn' action can create built-in Unity primitives " +
                     "(cube, sphere, cylinder, capsule, plane, empty) directly when the prefabKey is not a " +
                     "registered prefab — so the world tool works out of the box with no prefab registry. " +
                     "When off, spawn is restricted to registered prefab keys. Default: on.")]
        [SerializeField]
        private bool allowWorldPrimitives = true;

        [Header(header: "Streaming")]
        [Tooltip(
            tooltip:
            "Global streaming preference (SSE/LLMUnity). Override per-role via AgentBuilder/policy or CoreAiChatConfig in UI. " +
            "Shown at the top of the CoreAI Settings custom inspector (Essentials). Default: on.")]
        [SerializeField]
        private bool enableStreaming = true;

        [Header(header: "WebGL (player)")]
        [Tooltip(
            tooltip:
            "WebGL only: route streaming HTTP through the native fetch + ReadableStream bridge (CoreAiSseFetch.jslib) " +
            "instead of UnityWebRequest. Requires the .jslib plugin and a CORS-permitted backend that does not buffer SSE.")]
        [SerializeField]
        private bool webGlNativeStreaming = true;

        // WHY kept serialized but hidden: existing settings assets carry the value; the setting itself is obsolete
        // (see EnableLuaOnWebGl) and showing a switch that does nothing in the inspector misled every reader.
        [HideInInspector]
        [SerializeField]
        private bool enableLuaOnWebGl = true;

        [Tooltip(
            tooltip:
            "Folder for new mods the AI creates without one (for example AI or AI/Made); the tool writes it into the " +
            "mod's header as its category line. Empty keeps them at the top level with their source untouched.")]
        [SerializeField]
        private string aiModsDefaultFolder = "";

        [Tooltip(
            tooltip:
            "WebGL only: fetch credentials mode. When true -> credentials: 'same-origin' (cookies on same host). " +
            "When false -> 'omit' (default): Bearer keys still work; required for many APIs that return CORS " +
            "Access-Control-Allow-Origin: * (e.g. OpenRouter). Turn on only if you need same-origin cookie behavior.")]
        [SerializeField]
        private bool sameOriginCredentials = false;

        [Header(header: "Conversation history and compaction")]
        [Tooltip(
            tooltip:
            "Automatic compaction. The history sent to the model only grows at its end; when the next request would " +
            "reach the trigger share of the context window (or the role's message limit), one summarizing request " +
            "turns it into a frozen summary and the conversation continues from it. Off: no summarizing request; the " +
            "fallback below applies at the threshold. /compact works either way.")]
        [SerializeField]
        private bool enableConversationHistorySummarization = true;

        [Tooltip(
            tooltip:
            "Summary budget in estimated tokens: the output cap of the summarizing request. The summary is cut to it " +
            "once, when written, and sent unchanged afterwards. 0 derives it from the context window (an eighth, " +
            "256 to 8192 tokens; 2048 when the window is unknown).")]
        [SerializeField]
        [Min(min: 0)]
        private int conversationRolledSummaryMaxTokens;

        [Tooltip(
            tooltip:
            "Share of the context window the next request may reach before the history is compacted (also the " +
            "in-turn tool loop's threshold). Invalid values fall back to the CoreAI default (0.8).")]
        [SerializeField]
        [Range(min: 0f, max: 1f)]
        private float conversationCompactionTriggerRatio = CoreAISettings.DefaultConversationCompactionTriggerRatio;

        [Tooltip(
            tooltip:
            "Routing profile for the summarizing request. Empty (default) uses the session's own route, which also " +
            "lets the provider serve the conversation from its prompt cache.")]
        [SerializeField]
        private string conversationCompactionRoutingProfileId = "";

        [Tooltip(
            tooltip:
            "When no summary can be written at the threshold: DropOldest drops the oldest messages since the last " +
            "summary in one large step (a warning; the next compaction still summarizes them), None sends the whole " +
            "history and leaves an oversized request to the context-overflow retry.")]
        [SerializeField]
        private ConversationCompactionFallback conversationCompactionFallback = ConversationCompactionFallback.DropOldest;

        [Tooltip(
            tooltip:
            "Leave exact consecutive duplicate messages out of the prompt copy of the history. The durable history " +
            "is untouched, and the decision never changes once made, so the prompt still only grows at its end.")]
        [SerializeField]
        private bool enableContextPruning = CoreAISettings.DefaultEnableContextPruning;

        [Tooltip(
            tooltip:
            "When true, the pre-flight token estimate is nudged toward observed real prompt tokens (bounded). The script-aware base estimate always applies.")]
        [SerializeField]
        private bool enableTokenCalibration = CoreAISettings.DefaultEnableTokenCalibration;

        [Header(header: "Offline mode")]
        [Tooltip(tooltip: "Serve a fixed string instead of per-role stubs when Offline mode is active.")]
        [SerializeField]
        private bool offlineUseCustomResponse = false;

        [Tooltip(tooltip: "Replacement assistant text returned for matched offline roles.")]
        [SerializeField]
        [TextArea(minLines: 3, maxLines: 8)]
        private string offlineCustomResponse = "Offline mode: LLM unavailable";

        [Tooltip(tooltip: "Comma-separated role ids (or * for everyone) that receive OfflineCustomResponse.")]
        [SerializeField]
        private string offlineCustomResponseRoles = "*";

        [Header(header: "Debug")]
        [Tooltip(tooltip: "Verbose MEAI diagnostics (requests/responses).")]
        [SerializeField]
        private bool enableMeaiDebugLogging = false;

        [Tooltip(tooltip: "Dump raw HTTP bodies (noisy; dev only).")]
        [SerializeField]
        private bool enableHttpDebugLogging = false;

        [Tooltip(tooltip: "Log composed prompts / tool definitions before dispatch.")]
        [SerializeField]
        private bool logLlmInput = true;

        [Tooltip(tooltip: "Log assistant completions and aggregated tool summaries.")]
        [SerializeField]
        private bool logLlmOutput = true;

        [Tooltip(tooltip: "Emit usage.prompt / usage.completion totals when backends provide them.")]
        [SerializeField]
        private bool logTokenUsage = true;

        [Tooltip(tooltip: "Log measured LLM latency in milliseconds.")]
        [SerializeField]
        private bool logLlmLatency = true;

        [Tooltip(tooltip: "Log transport failures (timeouts, unreachable hosts).")]
        [SerializeField]
        private bool logLlmConnectionErrors = true;

        [Header(header: "Tool Call Logging")]
        [Tooltip(tooltip: "Emit a line whenever a native tool executes.")]
        [SerializeField]
        private bool logToolCalls = true;

        [Tooltip(tooltip: "Serialize tool arguments into logs.")]
        [SerializeField]
        private bool logToolCallArguments = true;

        [Tooltip(tooltip: "Serialize tool outputs into logs.")]
        [SerializeField]
        private bool logToolCallResults = true;

        [Tooltip(tooltip: "Trace MEAI function-calling iterations / inner retries.")]
        [SerializeField]
        private bool logMeaiToolCallingSteps = true;

        [Tooltip(
            tooltip:
            "How much of a turn's reasoning the diagnostics keep (turn trace, request journal, agent_session), in " +
            "characters, the end kept. 0 keeps only its length. Reasoning never goes back to the model either way.")]
        [SerializeField]
        [Min(min: 0)]
        private int traceReasoningMaxChars = ICoreAISettings.DefaultTraceReasoningMaxChars;

        [Tooltip(
            tooltip:
            "Total LLM cancel-after seconds. Zero disables the ceiling; orchestration idle limits remain separate.")]
        [SerializeField]
        [Min(min: 0f)]
        private float llmRequestTimeoutSeconds = 0f;

        [Tooltip(
            tooltip:
            "Maximum wait for the first model delta or between model deltas. Reasoning and tool deltas count; SSE comments do not. Zero disables it.")]
        [SerializeField]
        [Min(min: 0f)]
        private float llmResponseWaitTimeoutSeconds = 180f;

        [Tooltip(tooltip: "Optional cap on orchestrator runs at the same time; 0 (the default) is no cap. Set 1 for an " +
                          "endpoint that answers one request at a time, such as a one-slot local server.")]
        [SerializeField]
        [Min(min: 0)]
        private int maxConcurrentOrchestrations;

        [Tooltip(
            tooltip: "Orchestrator mode (on by default): the chat agent may hand big jobs to background sub-agents " +
                     "and keeps talking meanwhile. Off registers nothing; while the game runs the player's switch " +
                     "turns it off and on.")]
        [SerializeField]
        private bool enableOrchestratorMode = true;

        [Tooltip(tooltip: "Emit orchestrator timing / counters to the Unity log.")]
        [SerializeField]
        private bool logOrchestrationMetrics = false;

        [Header(header: "Token Budget Diagnostics")]
        [Tooltip(
            tooltip: "USD price per 1K prompt/input tokens for the token-budget overlay. 0 = unset (tokens only).")]
        [SerializeField]
        [Min(min: 0f)]
        private float inputTokenPricePer1KUsd = 0f;

        [Tooltip(
            tooltip:
            "USD price per 1K completion/output tokens for the token-budget overlay. 0 = unset (tokens only).")]
        [SerializeField]
        [Min(min: 0f)]
        private float outputTokenPricePer1KUsd = 0f;

        #endregion

        #region Properties

        /// <summary>Legacy backend enum (the session override when <see cref="HasSessionOverrides"/>).</summary>
        public LlmBackendType BackendType => ActiveSession?.BackendType ?? backendType;

        /// <summary>Product-facing LLM execution mode.</summary>
        public LlmExecutionMode ExecutionMode
        {
            get
            {
                BackendState session = ActiveSession;
                return session != null
                    ? ResolveExecutionMode(mode: session.ExecutionMode, legacyBackend: session.BackendType)
                    : ResolveExecutionMode(mode: executionMode, legacyBackend: backendType);
            }
        }

        /// <summary>True when current mode routes through OpenAI-compatible HTTP.</summary>
        public bool UseHttpApi =>
            ExecutionMode == LlmExecutionMode.ClientOwnedApi ||
            ExecutionMode == LlmExecutionMode.ClientLimited ||
            ExecutionMode == LlmExecutionMode.ServerManagedApi ||
            BackendType == LlmBackendType.OpenAiHttp;

        /// <summary>True when Auto/LocalModel may bind LLMUnity.</summary>
        public bool UseLlmUnity =>
            ExecutionMode == LlmExecutionMode.LocalModel || ExecutionMode == LlmExecutionMode.Auto;

        /// <summary>True when execution mode is Offline.</summary>
        public bool UseOffline => ExecutionMode == LlmExecutionMode.Offline;

        /// <summary>Whether the current mode uses a user-owned provider key.</summary>
        public bool UseClientOwnedApi => ExecutionMode == LlmExecutionMode.ClientOwnedApi;

        /// <summary>Whether the current mode applies local client-side limits.</summary>
        public bool UseClientLimited => ExecutionMode == LlmExecutionMode.ClientLimited;

        /// <summary>Whether the current mode delegates provider access to a backend service.</summary>
        public bool UseServerManagedApi => ExecutionMode == LlmExecutionMode.ServerManagedApi;

        /// <summary>Auto-mode backend ordering preference.</summary>
        public LlmAutoPriority AutoPriority => autoPriority;

        /// <summary>Whether offline replies use <see cref="OfflineCustomResponse"/>.</summary>
        public bool OfflineUseCustomResponse => ActiveSession?.OfflineUseCustomResponse ?? offlineUseCustomResponse;

        /// <summary>Fallback/custom assistant line for offline flows.</summary>
        public string OfflineCustomResponse
        {
            get
            {
                string raw = ActiveSession != null ? ActiveSession.OfflineCustomResponse : offlineCustomResponse;
                return string.IsNullOrWhiteSpace(value: raw) ? "Offline mode: LLM unavailable" : raw;
            }
        }

        /// <summary>Role filter list or <c>*</c> wildcard.</summary>
        public string OfflineCustomResponseRoles
        {
            get
            {
                string raw = ActiveSession != null
                    ? ActiveSession.OfflineCustomResponseRoles
                    : offlineCustomResponseRoles;
                return string.IsNullOrWhiteSpace(value: raw) ? "*" : raw;
            }
        }

        /// <summary>Returns true when <paramref name="roleId"/> should receive custom offline copy.</summary>
        public bool ShouldUseOfflineCustomResponse(string roleId)
        {
            BackendState session = ActiveSession;
            string configuredRoles = session != null ? session.OfflineCustomResponseRoles : offlineCustomResponseRoles;
            if (!(session?.OfflineUseCustomResponse ?? offlineUseCustomResponse)) return false;

            if (configuredRoles == "*") return true;

            if (string.IsNullOrEmpty(value: roleId) || configuredRoles == null) return false;

            string[] roles = configuredRoles.Split(separator: ',');
            foreach (string r in roles)
                if (r.Trim().Equals(value: roleId, comparisonType: System.StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        /// <summary>OpenAI-compatible base URL without trailing slash.</summary>
        public string ApiBaseUrl
        {
            get
            {
                string raw = ActiveSession != null ? ActiveSession.ApiBaseUrl : apiBaseUrl;
                return string.IsNullOrWhiteSpace(value: raw) ? "http://localhost:1234/v1" : raw.TrimEnd(trimChar: '/');
            }
        }

        /// <summary>Bearer-style API credential (the session override when <see cref="HasSessionOverrides"/>).</summary>
        public string ApiKey => (ActiveSession != null ? ActiveSession.ApiKey : apiKey) ?? "";


        /// <summary>Whether fallback to secondary backend is enabled.</summary>
        public bool EnableFallbackBackend => enableFallbackBackend;

        /// <summary>Secondary backend base URL.</summary>
        public string SecondaryApiBaseUrl =>
            string.IsNullOrWhiteSpace(value: secondaryApiBaseUrl) ? "" : secondaryApiBaseUrl.TrimEnd(trimChar: '/');

        /// <summary>Secondary backend API key.</summary>
        public string SecondaryApiKey => secondaryApiKey ?? "";

        /// <summary>Secondary backend model name.</summary>
        public string SecondaryModelName => secondaryModelName ?? "";

        /// <summary>True when fallback is enabled and secondary URL + model are both configured.</summary>
        public bool HasValidFallbackBackend =>
            enableFallbackBackend &&
            !string.IsNullOrWhiteSpace(value: secondaryApiBaseUrl) &&
            !string.IsNullOrWhiteSpace(value: secondaryModelName);

        /// <summary>
        /// Provider model identifier (HTTP) or GGUF hint (LLMUnity fallback).
        /// <para>
        /// Empty means "no model configured" and stays empty on purpose: under
        /// <see cref="LlmExecutionMode.ServerManagedApi"/> the backend owns the choice, and in every other
        /// mode the HTTP client raises an explicit configuration error. The old silent
        /// <c>gpt-4o-mini</c> fallback sent traffic to a model nobody selected, then reported that
        /// invented name in logs, usage history and the client-side token estimator's encoding pick.
        /// </para>
        /// </summary>
        public string ModelName
        {
            get
            {
                BackendState session = ActiveSession;
                string model = session != null ? session.ModelName : modelName;
                if (!string.IsNullOrWhiteSpace(value: model)) return model.Trim();

                if (ExecutionMode == LlmExecutionMode.LocalModel || ExecutionMode == LlmExecutionMode.Auto)
                {
                    string gguf = session != null ? session.GgufModelPath : ggufModelPath;
                    if (!string.IsNullOrWhiteSpace(value: gguf)) return gguf;
                }

                return "";
            }
        }

        /// <summary>Serialized vision capability mode (Auto / On / Off).</summary>
        public VisionSupportMode VisionSupport => ActiveSession?.VisionSupport ?? visionSupport;

        /// <summary>Whether the default route explicitly allows image input.</summary>
        public bool IsVisionEnabled => VisionSupport switch
        {
            VisionSupportMode.On => true,
            VisionSupportMode.Off => false,
            _ => LlmConnectionCheck.KnownModelVision(baseUrl: ApiBaseUrl, model: ModelName) ??
                 (Vision.VisionSelfProbe.TryReadDefault(origin: ApiBaseUrl, model: ModelName, visionOk: out bool cached) && cached)
        };

        /// <summary>Sampling temperature (used when <see cref="OverrideTemperature"/> is true).</summary>
        public float Temperature => ActiveSession?.Temperature ?? temperature;

        /// <summary>When true, <see cref="Temperature"/> is sent on LLM requests; when false, backends use default sampling temperature.</summary>
        public bool OverrideTemperature => ActiveSession?.EnableTemperatureOverriding ?? enableTemperatureOverriding;

        /// <summary>When true, <see cref="MaxTokens"/> caps completions; when false, no output cap is sent.</summary>
        public bool OverrideMaxTokens => ActiveSession?.EnableMaxTokensOverriding ?? enableMaxTokensOverriding;

        /// <summary>
        /// Global max-output cap (tokens). <c>0</c> = no cap sent (provider decides); returned whenever
        /// max-tokens overriding is disabled.
        /// </summary>
        public int MaxTokens
        {
            get
            {
                BackendState session = ActiveSession;
                bool enabled = session?.EnableMaxTokensOverriding ?? enableMaxTokensOverriding;
                int cap = session?.MaxTokens ?? maxTokens;
                return enabled && cap > 0 ? cap : 0;
            }
        }

        /// <summary>Maximum client-limited requests allowed in the current session; zero disables this limit.</summary>
        public int MaxClientLimitedRequestsPerSession =>
            maxClientLimitedRequestsPerSession < 0 ? 0 : maxClientLimitedRequestsPerSession;

        /// <summary>Maximum client-limited prompt characters per request; zero disables this limit.</summary>
        public int MaxClientLimitedPromptChars =>
            maxClientLimitedPromptChars < 0 ? 0 : maxClientLimitedPromptChars;

        /// <summary>HTTP adapter timeout backing field.</summary>
        public int RequestTimeoutSeconds =>
            System.Math.Max(val1: 0, val2: ActiveSession?.RequestTimeoutSeconds ?? requestTimeoutSeconds);

        /// <summary>
        /// Single-request HTTP limit aligned with <see cref="LlmRequestTimeoutSeconds"/> so the transport
        /// does not outlive the orchestrator/chat <c>CancelAfterSlim</c> window (notably WebGL non-streaming).
        /// </summary>
        public int EffectiveHttpRequestTimeoutSeconds
        {
            get
            {
                int http = RequestTimeoutSeconds;
                float llm = LlmRequestTimeoutSeconds;
                if (llm <= 0f) return http;

                int orchestratorCap = System.Math.Max(val1: 1, val2: (int)System.Math.Ceiling(a: llm));
                return http > 0 ? System.Math.Min(val1: http, val2: orchestratorCap) : orchestratorCap;
            }
        }

        /// <summary>Optional LLMAgent GameObject identifier.</summary>
        public string LlmUnityAgentName => ActiveSession != null ? ActiveSession.LlmUnityAgentName : llmUnityAgentName;

        /// <summary>Spawn LLM+LLMAgent at runtime when none exists in scenes.</summary>
        public bool LlmUnityAutoCreateRuntimeHost => llmUnityAutoCreateRuntimeHost;

        /// <summary>Custom name for auto-created host GameObject.</summary>
        public string LlmUnityRuntimeHostObjectName => llmUnityRuntimeHostObjectName ?? "";

        /// <summary>Warm up local GGUF server shortly after game start.</summary>
        public bool LlmUnityAutostartLocalServer => llmUnityAutostartLocalServer;

        /// <summary>Relative GGUF location for LLMUnity.</summary>
        public string GgufModelPath => (ActiveSession != null ? ActiveSession.GgufModelPath : ggufModelPath) ?? "";

        /// <summary>Persist LLMUnity host GameObject.</summary>
        public bool LlmUnityDontDestroyOnLoad => ActiveSession?.LlmUnityDontDestroyOnLoad ?? llmUnityDontDestroyOnLoad;

        /// <summary>Local model readiness timeout.</summary>
        public float LlmUnityStartupTimeoutSeconds
        {
            get
            {
                float seconds = ActiveSession?.LlmUnityStartupTimeoutSeconds ?? llmUnityStartupTimeoutSeconds;
                return seconds < 5f ? 120f : seconds;
            }
        }

        /// <summary>Cooldown after daemon ready signal.</summary>
        public float LlmUnityStartupDelaySeconds =>
            ActiveSession?.LlmUnityStartupDelaySeconds ?? llmUnityStartupDelaySeconds;

        /// <summary>Hold LLMUnity server between prompts.</summary>
        public bool LlmUnityKeepAlive => ActiveSession?.LlmUnityKeepAlive ?? llmUnityKeepAlive;

        /// <summary>Provider-specific HTTP reasoning mode.</summary>
        public LlmReasoningMode ReasoningMode => ActiveNotes?.Thinking.HasValue == true
            ? LlmReasoningMode.ProviderDefault
            : reasoningMode;

        /// <summary>Primary effort; unconfigured values resolve to Medium while explicit Off and legacy switches survive.</summary>
        public LlmReasoningEffort ReasoningEffort => LlmReasoningDialectResolver.ResolveEffort(
            effort: ActiveNotes?.Thinking ?? reasoningEffort, legacyMode: ReasoningMode);

        /// <summary>Changes reasoning for this session without writing serialized settings or reconnecting.</summary>
        public void SetSessionThinking(LlmReasoningEffort effort)
        {
            WritableNotes().Thinking = effort;
        }

        /// <summary>Primary provider reasoning wire format.</summary>
        public LlmReasoningDialect ReasoningDialect => reasoningDialect;

        /// <summary>Secondary provider reasoning effort.</summary>
        public LlmReasoningEffort SecondaryReasoningEffort => secondaryReasoningEffort;

        /// <summary>Secondary provider reasoning wire format, resolved independently of the primary.</summary>
        public LlmReasoningDialect SecondaryReasoningDialect => secondaryReasoningDialect;

        /// <summary>Secondary legacy provider reasoning mode.</summary>
        public LlmReasoningMode SecondaryReasoningMode => secondaryReasoningMode;

        /// <summary>Secondary provider thinking budget; zero omits the budget.</summary>
        public int SecondaryThinkingBudgetTokens => System.Math.Max(val1: 0, val2: secondaryThinkingBudgetTokens);

        /// <summary>Optional secondary provider request body JSON.</summary>
        public string SecondaryExtraBodyJson => secondaryExtraBodyJson ?? "";

        /// <summary>Configures typed reasoning controls for the primary endpoint.</summary>
        public void ConfigureReasoning(LlmReasoningEffort effort,
            LlmReasoningDialect dialect = LlmReasoningDialect.Auto)
        {
            reasoningEffort = effort;
            reasoningDialect = dialect;
        }

        /// <summary>Configures the fallback endpoint's independent provider reasoning and body controls.</summary>
        public void ConfigureFallbackReasoning(LlmReasoningEffort effort,
            LlmReasoningDialect dialect = LlmReasoningDialect.Auto,
            LlmReasoningMode mode = LlmReasoningMode.ProviderDefault, int thinkingBudget = 0,
            string extraBody = "")
        {
            secondaryReasoningEffort = effort;
            secondaryReasoningDialect = dialect;
            secondaryReasoningMode = mode;
            secondaryThinkingBudgetTokens = System.Math.Max(val1: 0, val2: thinkingBudget);
            secondaryExtraBodyJson = extraBody ?? "";
        }

        /// <summary>Optional provider-side thinking budget in tokens. 0 = omit.</summary>
        public int ThinkingBudgetTokens => thinkingBudgetTokens < 0 ? 0 : thinkingBudgetTokens;

        /// <summary>Optional provider-specific HTTP request body JSON.</summary>
        public string ExtraBodyJson => extraBodyJson ?? "";

        /// <summary>
        /// Safely sets a provider-specific OpenAI-compatible request-body parameter. Passing C#
        /// <see langword="null"/> removes it; use <see cref="JValue.CreateNull"/> to send JSON <c>null</c>.
        /// Invalid input leaves the asset unchanged.
        /// </summary>
        public void SetProviderBodyParameter(string key, JToken value)
        {
            string normalized = OpenAiProviderBodyParameters.Set(extraBodyJson: extraBodyJson, key: key, value: value);
            extraBodyJson = normalized;
        }

        /// <summary>Safely removes a provider-specific OpenAI-compatible request-body parameter.</summary>
        public void RemoveProviderBodyParameter(string key)
        {
            string normalized = OpenAiProviderBodyParameters.Remove(extraBodyJson: extraBodyJson, key: key);
            extraBodyJson = normalized;
        }

        /// <summary>Maximum parallel prompts configured before the LLMUnity host starts.</summary>
        public int LlmUnityMaxConcurrentChats => llmUnityMaxConcurrentChats < 1 ? 1 : llmUnityMaxConcurrentChats;

        /// <summary>Exported GPU offload depth.</summary>
        public int NumGPULayers
        {
            get
            {
                int layers = ActiveSession?.LlmUnityNumGpuLayers ?? llmUnityNumGPULayers;
                return layers < 0 ? 0 : layers;
            }
        }

        /// <summary>
        /// Port for the LLMUnity built-in OpenAI server that CoreAI drives the local model through
        /// (native tool-calling path). Clamped to a valid ephemeral-safe range; default 13333.
        /// </summary>
        public int LlmUnityServerPort => llmUnityServerPort is < 1024 or > 65535 ? 13333 : llmUnityServerPort;

        /// <summary>
        /// The tool-call channel of the built-in LLMUnity server on the legacy path (the client is built
        /// before the server starts, so there is no probe there). <see cref="LlmToolChannel.Auto"/> = native:
        /// that is how LlamaLib v2.0.5, bundled with LLMUnity 3.0.3, behaves. <see cref="LlmToolChannel.Text"/>
        /// is for a build that rejects <c>tools</c> (llama.cpp without <c>--jinja</c>).
        /// </summary>
        public LlmToolChannel LlmUnityToolChannel => llmUnityToolChannel;

        /// <summary>Universal system preamble.</summary>
        public string UniversalSystemPromptPrefix => universalSystemPromptPrefix ?? "";

        /// <inheritdoc cref="ICoreAISettings.ToolContractAdditionalInstructions"/>
        public string ToolContractAdditionalInstructions => toolContractAdditionalInstructions ?? "";

        /// <summary>Clamp for Agent Lua retries.</summary>
        public int MaxLuaRepairRetries => maxLuaRepairRetries < 1 ? 3 : maxLuaRepairRetries;

        /// <summary>Clamp for consecutive failing tool executions.</summary>
        public int MaxToolCallRetries => maxToolCallRetries < 1 ? 3 : maxToolCallRetries;

        /// <summary>Duplicate invocation guardrail.</summary>
        public bool AllowDuplicateToolCalls => allowDuplicateToolCalls;

        /// <inheritdoc cref="ICoreAISettings.AllowWorldPrimitives"/>
        public bool AllowWorldPrimitives => allowWorldPrimitives;

        /// <summary>Clamp for decorator-level HTTP retries.</summary>
        public int MaxLlmRequestRetries => maxLlmRequestRetries < 1 ? 1 : maxLlmRequestRetries;

        /// <inheritdoc cref="ICoreAISettings.MaxContextOverflowRetries"/>
        public int MaxContextOverflowRetries => maxContextOverflowRetries < 0 ? 0 : maxContextOverflowRetries;

        /// <summary>When true, <see cref="ContextWindowTokens"/> bounds client-side budgeting; when false, unlimited.</summary>
        public bool OverrideContextWindow => enableContextWindowOverriding;

        /// <summary>
        /// Estimated context-window tokens exposed to budgeting. When overriding is disabled this returns
        /// <see cref="CoreAISettings.UnlimitedContextWindowTokens"/> so client-side history budgeting never
        /// binds and the provider enforces its own real limit. Routed endpoints with explicit window
        /// knowledge still win over this value in the orchestrator.
        /// </summary>
        public int ContextWindowTokens => enableContextWindowOverriding
            ? contextWindowTokens < 256 ? CoreAISettings.DefaultContextWindowTokens : contextWindowTokens
            : CoreAISettings.UnlimitedContextWindowTokens;

        /// <summary>Global streaming flag.</summary>
        public bool EnableStreaming => enableStreaming;

        /// <summary>WebGL-only: opt in to the native fetch SSE bridge instead of UnityWebRequest.</summary>
        public bool WebGlNativeStreaming => webGlNativeStreaming;

        /// <inheritdoc cref="ICoreAISettings.EnableLuaOnWebGl"/>
        [System.Obsolete(
            message:
            "Read by nothing: Lua-CSharp runs on the WebGL player like on every other one, so there is no WebGL Lua switch. To ship a build without Lua, leave CoreAiModsLifetimeScope out of the scene (or build without the COREAI_LUA define); to keep mods but not AI-written Lua, leave the lua-builder tool profile off the roles.")]
        public bool EnableLuaOnWebGl => enableLuaOnWebGl;

        /// <inheritdoc cref="ICoreAISettings.AiModsDefaultFolder"/>
        public string AiModsDefaultFolder => aiModsDefaultFolder ?? "";

        /// <summary>WebGL-only: true sends same-origin credentials; false omits credentials.</summary>
        public bool SameOriginCredentials => sameOriginCredentials;

        /// <inheritdoc cref="ICoreAISettings.EnableTokenCalibration"/>
        public bool EnableTokenCalibration => enableTokenCalibration;

        /// <inheritdoc cref="ICoreAISettings.TokenCalibrationModelKey"/>
        public string TokenCalibrationModelKey => ModelName;

        /// <inheritdoc cref="ICoreAISettings.EnableConversationHistorySummarization"/>
        public bool EnableConversationHistorySummarization => enableConversationHistorySummarization;

        /// <inheritdoc cref="ICoreAISettings.ConversationRolledSummaryMaxTokens"/>
        public int ConversationRolledSummaryMaxTokens =>
            conversationRolledSummaryMaxTokens < 0 ? 0 : conversationRolledSummaryMaxTokens;

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionRoutingProfileId"/>
        public string ConversationCompactionRoutingProfileId => conversationCompactionRoutingProfileId ?? "";

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionFallback"/>
        public ConversationCompactionFallback ConversationCompactionFallback => conversationCompactionFallback;

        /// <inheritdoc cref="ICoreAISettings.ConversationCompactionTriggerRatio"/>
        public float ConversationCompactionTriggerRatio => conversationCompactionTriggerRatio;

        /// <inheritdoc cref="ICoreAISettings.EnableContextPruning"/>
        public bool EnableContextPruning => enableContextPruning;

        /// <summary>Max chars per tool result before truncation. 0 = no truncation.</summary>
        public int MaxToolResultChars
        {
            get => System.Math.Max(val1: 0, val2: toolResultHardCapChars);
            set => toolResultHardCapChars = System.Math.Max(val1: 0, val2: value);
        }

        /// <inheritdoc />
        public int ToolResultWarnChars
        {
            get => System.Math.Max(val1: 0, val2: toolResultWarnChars);
            set => toolResultWarnChars = System.Math.Max(val1: 0, val2: value);
        }

        /// <summary>The assumed tool result context window for routes with no known window.</summary>
        public int AssumedContextWindowTokens
        {
            get => System.Math.Max(val1: 0, val2: assumedContextWindowTokens);
            set => assumedContextWindowTokens = System.Math.Max(val1: 0, val2: value);
        }

        /// <summary>Per-tool execution timeout (ms). 0 = no per-tool timeout.</summary>
        public int DefaultToolTimeoutMs => defaultToolTimeoutMs < 0 ? 0 : defaultToolTimeoutMs;

        /// <summary>Max response chars from the model. 0 = disabled.</summary>
        public int MaxResponseChars => maxResponseChars < 0 ? 0 : maxResponseChars;

        /// <summary>Max tool-call roundtrips per request.</summary>
        // 0 is a VALID value here (= unlimited, mirrors ICoreAISettings); only a negative (corrupt) value
        // falls back to the default 0.
        public int MaxToolCallRoundtrips => System.Math.Max(val1: 0, val2: maxToolCallRoundtrips);

        /// <summary>Max concurrent tool calls within one batch. 1 = sequential. Default 4.</summary>
        public int MaxParallelToolCalls => maxParallelToolCalls < 1 ? 1 : maxParallelToolCalls;

        /// <inheritdoc cref="ICoreAISettings.ToolInvocationMarshaler"/>
        public ILlmAsyncMarshaler ToolInvocationMarshaler => UnityMainThreadLlmAsyncMarshaler.Instance;

        /// <inheritdoc />
        public bool EnableMeaiDebugLogging => enableMeaiDebugLogging;

        /// <inheritdoc />
        public bool EnableHttpDebugLogging => enableHttpDebugLogging;

        /// <inheritdoc />
        public float LlmRequestTimeoutSeconds => llmRequestTimeoutSeconds;

        /// <summary>Maximum response wait or model-delta gap; zero disables it.</summary>
        public float LlmResponseWaitTimeoutSeconds => llmResponseWaitTimeoutSeconds;

        /// <summary>Parallel orchestrator task ceiling.</summary>
        public int MaxConcurrentOrchestrations => maxConcurrentOrchestrations < 0 ? 0 : maxConcurrentOrchestrations;

        /// <summary>
        /// Whether <c>CoreAILifetimeScope</c> registers orchestrator mode (the chat agent may hand big jobs to
        /// background sub-agents). On by default, so a ready-to-play scope delegates; the bare core
        /// (<c>OrchestratorModeOptions</c>) stays off. Off registers nothing. A scope's own
        /// <c>CoreAILifetimeScope.OrchestratorMode</c> options take precedence; at runtime
        /// <c>OrchestratorChatDriver.IsActive</c> (the chat's switch) turns a registered mode off and on.
        /// </summary>
        public bool EnableOrchestratorMode => enableOrchestratorMode;

        /// <summary>Orchestrator metrics logging toggle.</summary>
        public bool LogOrchestrationMetrics => logOrchestrationMetrics;

        /// <summary>Log inbound prompts before dispatch.</summary>
        public bool LogLlmInput => logLlmInput;

        /// <summary>Log assistant completions / tool summaries.</summary>
        public bool LogLlmOutput => logLlmOutput;

        /// <inheritdoc />
        public bool LogTokenUsage => logTokenUsage;

        /// <inheritdoc />
        public bool LogLlmLatency => logLlmLatency;

        /// <inheritdoc />
        public bool LogLlmConnectionErrors => logLlmConnectionErrors;

        /// <inheritdoc />
        public bool LogToolCalls => logToolCalls;

        /// <inheritdoc />
        public bool LogToolCallArguments => logToolCallArguments;

        /// <inheritdoc />
        public bool LogToolCallResults => logToolCallResults;

        /// <inheritdoc />
        public bool LogMeaiToolCallingSteps => logMeaiToolCallingSteps;

        /// <inheritdoc cref="ICoreAISettings.TraceReasoningMaxChars"/>
        public int TraceReasoningMaxChars => traceReasoningMaxChars < 0 ? 0 : traceReasoningMaxChars;

        /// <inheritdoc cref="ICoreAISettings.InputTokenPricePer1KUsd"/>
        public float InputTokenPricePer1KUsd => inputTokenPricePer1KUsd < 0f ? 0f : inputTokenPricePer1KUsd;

        /// <inheritdoc cref="ICoreAISettings.OutputTokenPricePer1KUsd"/>
        public float OutputTokenPricePer1KUsd => outputTokenPricePer1KUsd < 0f ? 0f : outputTokenPricePer1KUsd;

        #endregion

        #region Runtime Options

        /// <summary>
        /// Builds a Unity-free settings snapshot for runtime consumers and tests.
        /// </summary>
        public CoreAISettingsOptions ToOptions()
        {
            return CoreAISettingsOptions.From(source: this);
        }

        /// <summary>
        /// Copies portable settings values into this Unity authoring asset.
        /// Unity-only backend discovery and resource lifecycle fields are intentionally unchanged.
        /// </summary>
        public void ApplyOptions(ICoreAISettings options)
        {
            if (options == null) return;

            maxLuaRepairRetries = options.MaxLuaRepairRetries < 1 ? 3 : options.MaxLuaRepairRetries;
            enableMeaiDebugLogging = options.EnableMeaiDebugLogging;
            llmRequestTimeoutSeconds = System.Math.Max(val1: 0f, val2: options.LlmRequestTimeoutSeconds);
            llmResponseWaitTimeoutSeconds = System.Math.Max(val1: 0f, val2: options.LlmResponseWaitTimeoutSeconds);
            maxLlmRequestRetries = options.MaxLlmRequestRetries < 1 ? 1 : options.MaxLlmRequestRetries;
            maxContextOverflowRetries =
                options.MaxContextOverflowRetries < 0 ? 0 : options.MaxContextOverflowRetries;
            enableHttpDebugLogging = options.EnableHttpDebugLogging;
            logTokenUsage = options.LogTokenUsage;
            logLlmLatency = options.LogLlmLatency;
            logLlmConnectionErrors = options.LogLlmConnectionErrors;
            // Portable options carry the RESOLVED window: the unlimited sentinel (or an invalid value)
            // maps back to "override off"; any explicit real window maps to "override on".
            if (options.ContextWindowTokens < 256 ||
                options.ContextWindowTokens >= CoreAISettings.UnlimitedContextWindowTokens)
            {
                enableContextWindowOverriding = false;
            }
            else
            {
                enableContextWindowOverriding = true;
                contextWindowTokens = options.ContextWindowTokens;
            }

            universalSystemPromptPrefix = options.UniversalSystemPromptPrefix ?? "";
            toolContractAdditionalInstructions = options.ToolContractAdditionalInstructions ?? "";
            float optionsTemperature = Mathf.Clamp(value: options.Temperature, min: 0f, max: 2f);
            bool optionsOverrideTemperature = options.OverrideTemperature;
            int optionsMaxTokens = options.MaxTokens;
            MutateBackend(sessionOnly: false, state =>
            {
                state.Temperature = optionsTemperature;
                state.EnableTemperatureOverriding = optionsOverrideTemperature;
                // Resolved MaxTokens: 0 = no cap (override off); positive = explicit cap (override on).
                state.EnableMaxTokensOverriding = optionsMaxTokens > 0;
                if (optionsMaxTokens > 0) state.MaxTokens = optionsMaxTokens;
            });
            reasoningEffort = options.ReasoningEffort;
            reasoningDialect = options.ReasoningDialect;
            secondaryReasoningEffort = options.SecondaryReasoningEffort;
            secondaryReasoningDialect = options.SecondaryReasoningDialect;
            maxToolCallRetries = options.MaxToolCallRetries < 1 ? 3 : options.MaxToolCallRetries;
            logToolCalls = options.LogToolCalls;
            logToolCallArguments = options.LogToolCallArguments;
            logToolCallResults = options.LogToolCallResults;
            logMeaiToolCallingSteps = options.LogMeaiToolCallingSteps;
            traceReasoningMaxChars = options.TraceReasoningMaxChars < 0 ? 0 : options.TraceReasoningMaxChars;
            allowDuplicateToolCalls = options.AllowDuplicateToolCalls;
            enableStreaming = options.EnableStreaming;
            enableTokenCalibration = options.EnableTokenCalibration;
            enableConversationHistorySummarization = options.EnableConversationHistorySummarization;
            conversationRolledSummaryMaxTokens =
                options.ConversationRolledSummaryMaxTokens < 0 ? 0 : options.ConversationRolledSummaryMaxTokens;
            conversationCompactionTriggerRatio =
                options.ConversationCompactionTriggerRatio > 1f ? 1f : options.ConversationCompactionTriggerRatio;
            conversationCompactionRoutingProfileId = options.ConversationCompactionRoutingProfileId ?? "";
            conversationCompactionFallback = options.ConversationCompactionFallback;
            enableContextPruning = options.EnableContextPruning;
            MaxToolResultChars = options.MaxToolResultChars;
            ToolResultWarnChars = options.ToolResultWarnChars;
            AssumedContextWindowTokens = options.AssumedContextWindowTokens;
            defaultToolTimeoutMs = options.DefaultToolTimeoutMs < 0 ? 0 : options.DefaultToolTimeoutMs;
            maxResponseChars = options.MaxResponseChars < 0 ? 0 : options.MaxResponseChars;
            maxToolCallRoundtrips = System.Math.Max(val1: 0, val2: options.MaxToolCallRoundtrips);
            maxParallelToolCalls = options.MaxParallelToolCalls < 1 ? 1 : options.MaxParallelToolCalls;
            allowWorldPrimitives = options.AllowWorldPrimitives;
            aiModsDefaultFolder = options.AiModsDefaultFolder ?? "";
        }

        #endregion

        #region Runtime Configuration

        /// <summary>Preserves the original full-parameter API and applies each explicit request setting.</summary>
        public void ConfigureHttpApi(string baseUrl, string key, string model, float temperature,
            int timeoutSeconds, int maxTokens, bool overrideTemperature)
        {
            ConfigureHttpApi(baseUrl: baseUrl, key: key, model: model, temperature: (float?)temperature,
                timeoutSeconds: (int?)timeoutSeconds,
                maxTokens: (int?)maxTokens, overrideTemperature: (bool?)overrideTemperature);
        }

        /// <summary>
        /// Programmatic HTTP preset (tests / runtime bootstrap). An empty <paramref name="model"/> is stored
        /// as empty — <see cref="ConfigureServerManagedApi"/> relies on that to hand the choice to the
        /// backend, and every other mode then fails with an explicit configuration error instead of
        /// silently calling a built-in default model.
        /// <para>
        /// Writes the asset itself (and an active session override, so the latest write wins). Runtime switches
        /// that must not outlive the session go through <c>CoreAiBackend</c>, which writes only the session.
        /// </para>
        /// </summary>
        public void ConfigureHttpApi(
            string baseUrl,
            string key,
            string model,
            float? temperature = null,
            int? timeoutSeconds = null,
            int? maxTokens = null,
            bool? overrideTemperature = null)
        {
            MutateBackend(sessionOnly: false, state => ApplyHttp(state: state, mode: LlmExecutionMode.ClientOwnedApi,
                baseUrl: baseUrl, key: key, model: model,
                temperature: temperature, timeoutSeconds: timeoutSeconds, maxTokens: maxTokens,
                overrideTemperature: overrideTemperature));
        }

        /// <summary>Preserves the original full-parameter API and applies each explicit request setting.</summary>
        public void ConfigureClientOwnedApi(string baseUrl, string key, string model, float temperature,
            int timeoutSeconds, int maxTokens, bool overrideTemperature)
        {
            ConfigureClientOwnedApi(baseUrl: baseUrl, key: key, model: model, temperature: (float?)temperature,
                timeoutSeconds: (int?)timeoutSeconds,
                maxTokens: (int?)maxTokens, overrideTemperature: (bool?)overrideTemperature);
        }

        /// <summary>
        /// Switches to a user-owned OpenAI-compatible HTTP API.
        /// </summary>
        public void ConfigureClientOwnedApi(
            string baseUrl,
            string key,
            string model,
            float? temperature = null,
            int? timeoutSeconds = null,
            int? maxTokens = null,
            bool? overrideTemperature = null)
        {
            ConfigureHttpApi(baseUrl: baseUrl, key: key, model: model, temperature: temperature,
                timeoutSeconds: timeoutSeconds, maxTokens: maxTokens, overrideTemperature: overrideTemperature);
        }

        /// <summary>Preserves the original full-parameter API and applies each explicit request setting.</summary>
        public void ConfigureClientLimited(string baseUrl, string key, string model, int maxRequestsPerSession,
            int maxPromptChars, float temperature, int timeoutSeconds, int maxTokens, bool overrideTemperature)
        {
            ConfigureClientLimited(baseUrl: baseUrl, key: key, model: model,
                maxRequestsPerSession: maxRequestsPerSession, maxPromptChars: maxPromptChars,
                temperature: (float?)temperature, timeoutSeconds: (int?)timeoutSeconds, maxTokens: (int?)maxTokens,
                overrideTemperature: (bool?)overrideTemperature);
        }

        /// <summary>
        /// Switches to an OpenAI-compatible HTTP API with local client-side limits.
        /// </summary>
        public void ConfigureClientLimited(
            string baseUrl,
            string key,
            string model,
            int maxRequestsPerSession,
            int maxPromptChars,
            float? temperature = null,
            int? timeoutSeconds = null,
            int? maxTokens = null,
            bool? overrideTemperature = null)
        {
            MutateBackend(sessionOnly: false, state => ApplyHttp(state: state, mode: LlmExecutionMode.ClientLimited,
                baseUrl: baseUrl, key: key, model: model,
                temperature: temperature, timeoutSeconds: timeoutSeconds, maxTokens: maxTokens,
                overrideTemperature: overrideTemperature));
            maxClientLimitedRequestsPerSession = maxRequestsPerSession < 0 ? 0 : maxRequestsPerSession;
            maxClientLimitedPromptChars = maxPromptChars < 0 ? 0 : maxPromptChars;
        }

        /// <summary>Preserves the original full-parameter API and applies each explicit request setting.</summary>
        public void ConfigureServerManagedApi(string backendBaseUrl, string model, string backendAuthToken,
            float temperature,
            int timeoutSeconds, int maxTokens, bool overrideTemperature)
        {
            ConfigureServerManagedApi(backendBaseUrl: backendBaseUrl, model: model, backendAuthToken: backendAuthToken,
                temperature: (float?)temperature,
                timeoutSeconds: (int?)timeoutSeconds, maxTokens: (int?)maxTokens,
                overrideTemperature: (bool?)overrideTemperature);
        }

        /// <summary>
        /// Switches to a backend-managed OpenAI-compatible proxy without requiring a provider key in the client.
        /// </summary>
        public void ConfigureServerManagedApi(
            string backendBaseUrl,
            string model,
            string backendAuthToken = "",
            float? temperature = null,
            int? timeoutSeconds = null,
            int? maxTokens = null,
            bool? overrideTemperature = null)
        {
            MutateBackend(sessionOnly: false, state => ApplyHttp(state: state, mode: LlmExecutionMode.ServerManagedApi,
                baseUrl: backendBaseUrl,
                key: backendAuthToken, model: model, temperature: temperature, timeoutSeconds: timeoutSeconds,
                maxTokens: maxTokens, overrideTemperature: overrideTemperature));
        }

        /// <summary>Force local GGUF routing via LLMUnity.</summary>
        public void ConfigureLlmUnity(
            string agentName = "",
            string ggufPath = "Qwen3.5-2B-Q4_K_M.gguf",
            bool keepAlive = false,
            float startupTimeout = 120f,
            float startupDelay = 1f,
            bool dontDestroyOnLoad = true,
            int numGpuLayers = 99)
        {
            MutateBackend(sessionOnly: false, state => ApplyLlmUnity(state: state, agentName: agentName,
                ggufPath: ggufPath, keepAlive: keepAlive, startupTimeout: startupTimeout,
                startupDelay: startupDelay, dontDestroyOnLoad: dontDestroyOnLoad, numGpuLayers: numGpuLayers));
        }

        /// <summary>Disable networked LLMs (offline/stub).</summary>
        public void ConfigureOffline()
        {
            ConfigureOffline(useCustomResponse: false);
        }

        /// <summary>Disable networked LLMs and optionally serve a fixed custom response for matched roles.</summary>
        public void ConfigureOffline(bool useCustomResponse, string customResponse = null, string roles = null)
        {
            MutateBackend(sessionOnly: false,
                state => ApplyOffline(state: state, useCustomResponse: useCustomResponse,
                    customResponse: customResponse, roles: roles));
        }

        /// <summary>Enable/disable the secondary fallback backend and set its URL/model/key.</summary>
        public void ConfigureFallbackBackend(
            bool enabled,
            string secondaryBaseUrl,
            string secondaryModel,
            string secondaryKey = "")
        {
            enableFallbackBackend = enabled;
            secondaryApiBaseUrl = secondaryBaseUrl ?? "";
            secondaryModelName = secondaryModel ?? "";
            secondaryApiKey = secondaryKey ?? "";
        }

        /// <summary>Sets the orchestration-level LLM cancel-after window (seconds).</summary>
        public void SetOrchestratorTimeoutSeconds(float seconds)
        {
            llmRequestTimeoutSeconds = seconds;
        }

        /// <summary>
        /// Programmatic override for the per-request tool-call roundtrip cap (tests/bootstrap).
        /// <c>0</c> is kept as-is (= unlimited); only a negative value resets to the default 0.
        /// </summary>
        public void SetMaxToolCallRoundtrips(int value)
        {
            maxToolCallRoundtrips = System.Math.Max(val1: 0, val2: value);
        }

        /// <summary>Runtime switch for <see cref="ICoreAISettings.EnableConversationHistorySummarization"/>; read on the next request.</summary>
        public void SetEnableConversationHistorySummarization(bool value)
        {
            enableConversationHistorySummarization = value;
        }

        /// <summary>Runtime value for <see cref="ICoreAISettings.TraceReasoningMaxChars"/>; a negative value becomes 0.</summary>
        public void SetTraceReasoningMaxChars(int value)
        {
            traceReasoningMaxChars = value < 0 ? 0 : value;
        }

        /// <summary>Runtime value for <see cref="ICoreAISettings.ConversationRolledSummaryMaxTokens"/>; a negative value becomes 0.</summary>
        public void SetConversationRolledSummaryMaxTokens(int value)
        {
            conversationRolledSummaryMaxTokens = value < 0 ? 0 : value;
        }

        /// <summary>Runtime value for <see cref="ICoreAISettings.ConversationCompactionTriggerRatio"/>, clamped to [0, 1].</summary>
        public void SetConversationCompactionTriggerRatio(float value)
        {
            conversationCompactionTriggerRatio = value < 0f ? 0f : value > 1f ? 1f : value;
        }

        /// <summary>Runtime value for <see cref="ICoreAISettings.ConversationCompactionRoutingProfileId"/>; empty uses the session's route.</summary>
        public void SetConversationCompactionRoutingProfileId(string profileId)
        {
            conversationCompactionRoutingProfileId = profileId?.Trim() ?? "";
        }

        /// <summary>Runtime value for <see cref="ICoreAISettings.ConversationCompactionFallback"/>; read on the next request.</summary>
        public void SetConversationCompactionFallback(ConversationCompactionFallback fallback)
        {
            conversationCompactionFallback = fallback;
        }

        /// <summary>Runtime switch for <see cref="ICoreAISettings.EnableContextPruning"/>; read on the next request.</summary>
        public void SetEnableContextPruning(bool value)
        {
            enableContextPruning = value;
        }

        /// <summary>
        /// Sets the OpenAI-compatible base URL on the asset without normalization (callers may pass raw values).
        /// For a runtime change that must not be saved into the asset use <c>CoreAiBackend.SetApiBaseUrl</c>.
        /// </summary>
        public void SetApiBaseUrl(string baseUrl)
        {
            MutateBackend(sessionOnly: false, state => state.ApiBaseUrl = baseUrl);
        }

        /// <summary>
        /// Sets the HTTP API key for the primary backend on the asset. A key supplied at runtime belongs in
        /// <c>CoreAiBackend.SetApiKey</c>, which keeps it out of the asset (and out of a Resources build).
        /// </summary>
        public void SetApiKey(string key)
        {
            MutateBackend(sessionOnly: false, state => state.ApiKey = key ?? "");
        }

        /// <summary>
        /// Sets the model identifier for the primary backend on the asset; <c>CoreAiBackend.SetModel</c> is the
        /// session-only runtime counterpart.
        /// </summary>
        public void SetModelName(string model)
        {
            MutateBackend(sessionOnly: false, state => state.ModelName = model ?? "");
        }

        /// <summary>
        /// Sets the vision/multimodal gate (runtime reconfiguration). Use <see cref="VisionSupportMode.On"/>
        /// to declare that the currently configured default endpoint and model accept images.
        /// </summary>
        public void SetVisionSupport(VisionSupportMode mode)
        {
            BackendState session = ActiveSession;
            if (session == null || VisionRoute(state: session) == VisionRoute(state: CaptureSerializedBackend()))
                visionSupport = mode;
            if (session != null) session.VisionSupport = mode;
        }

        /// <summary>Sets execution mode, legacy backend, and model identifiers for backend/model resolution.</summary>
        public void SetModelResolution(
            LlmExecutionMode mode,
            LlmBackendType backend,
            string model,
            string ggufPath)
        {
            MutateBackend(sessionOnly: false, state =>
            {
                state.ExecutionMode = mode;
                state.BackendType = backend;
                state.ModelName = model;
                state.GgufModelPath = ggufPath;
            });
        }

        /// <summary>Use automatic backend resolution (respects routing manifest + priority).</summary>
        public void ConfigureAuto()
        {
            MutateBackend(sessionOnly: false, mutate: ApplyAuto);
        }

        #endregion

        #region Session overrides

        /// <summary>
        /// The backend fields a runtime switch may change: mode, endpoint, key, model, sampling caps, the offline
        /// reply and the local-model host. One instance mirrors the serialized fields for a write to the asset; a
        /// second, non-serialized one is the session override.
        /// </summary>
        private sealed class BackendState
        {
            public int Generation;
            public bool ExplicitOffline;
            public LlmBackendType BackendType;
            public LlmExecutionMode ExecutionMode;
            public string ApiBaseUrl;
            public string ApiKey;
            public string ModelName;
            public VisionSupportMode VisionSupport;

            public float Temperature;
            public bool EnableTemperatureOverriding;
            public int MaxTokens;
            public bool EnableMaxTokensOverriding;
            public int RequestTimeoutSeconds;
            public bool OfflineUseCustomResponse;
            public string OfflineCustomResponse;
            public string OfflineCustomResponseRoles;
            public string LlmUnityAgentName;
            public string GgufModelPath;
            public bool LlmUnityKeepAlive;
            public float LlmUnityStartupTimeoutSeconds;
            public float LlmUnityStartupDelaySeconds;
            public bool LlmUnityDontDestroyOnLoad;
            public int LlmUnityNumGpuLayers;
        }

        private static int s_sessionGeneration;

        [System.NonSerialized]
        private BackendState _session;

        /// <summary>
        /// True while runtime backend switches (<c>CoreAiBackend.ApplyHttpApi</c>, <c>SetApiKey</c>, ...) shadow the
        /// asset's backend fields for this session. Those switches never write the asset, so a key supplied at
        /// runtime neither outlives Play Mode nor reaches a build. The shadow ends with
        /// <see cref="ClearSessionOverrides"/>, at Play Mode entry and exit, and at every domain reload. While it is
        /// active the inspector still edits the asset, but the session values are the ones in use.
        /// </summary>
        public bool HasSessionOverrides => ActiveSession != null;

        internal bool HasExplicitOfflineSession => ActiveSession?.ExplicitOffline == true;

        /// <summary>Drops the session override, so the asset's own backend fields apply again.</summary>
        public void ClearSessionOverrides()
        {
            _session = null;
        }

        private BackendState ActiveSession =>
            _session != null && _session.Generation == s_sessionGeneration ? _session : null;

        /// <summary>What a host told players for this session; not a backend value, so a switch keeps it.</summary>
        private sealed class SessionNotes
        {
            public int Generation;
            public string ModelSetupHint = "";
            public LlmRememberedBackend PendingKeyBackend;
            public LlmReasoningEffort? Thinking;
        }

        [System.NonSerialized]
        private SessionNotes _notes;

        private SessionNotes ActiveNotes =>
            _notes != null && _notes.Generation == s_sessionGeneration ? _notes : null;

        private SessionNotes WritableNotes()
        {
            SessionNotes notes = ActiveNotes;
            if (notes == null)
            {
                notes = new SessionNotes { Generation = s_sessionGeneration };
                _notes = notes;
            }

            return notes;
        }

        /// <summary>
        /// The sentence that tells a player of this scene where a model is set up, used by the offline Agent
        /// reply in place of its generic second sentence (for example "Press F2 to open the AI settings, choose a
        /// model, then ask again."). Empty unless a host set one for this session; it ends with the session, as
        /// runtime switches do, and a backend switch keeps it.
        /// </summary>
        public string ModelSetupHint => ActiveNotes?.ModelSetupHint ?? "";

        /// <summary>Sets <see cref="ModelSetupHint"/> for this session; null or empty restores the generic sentence.</summary>
        public void SetSessionModelSetupHint(string hint)
        {
            WritableNotes().ModelSetupHint = (hint ?? "").Trim();
        }

        /// <summary>
        /// The remembered model server this session could not use because its key is not kept between starts; null
        /// when there is none. A settings page fills its fields from it so the player only enters the key.
        /// </summary>
        public LlmRememberedBackend PendingKeyBackend => ActiveNotes?.PendingKeyBackend;

        /// <summary>Sets or clears (null) <see cref="PendingKeyBackend"/> for this session.</summary>
        internal void SetSessionPendingKeyBackend(LlmRememberedBackend backend)
        {
            WritableNotes().PendingKeyBackend = backend;
        }

        /// <summary>
        /// Ends every asset's session override at once: Play Mode entry (also with Domain Reload off) and, in the
        /// Editor, Play Mode exit, so a runtime key never lingers into edit mode or a build.
        /// </summary>
        internal static void BeginNewSession()
        {
            s_sessionGeneration++;
        }

        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetSessionOverridesOnPlayModeEntry()
        {
            BeginNewSession();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void ResetSessionOverridesOnPlayModeExit()
        {
            UnityEditor.EditorApplication.playModeStateChanged += change =>
            {
                if (change == UnityEditor.PlayModeStateChange.EnteredEditMode) BeginNewSession();
            };
        }
#endif

        /// <summary>
        /// Session-only HTTP switch used by <c>CoreAiBackend</c>: same normalization as
        /// <see cref="ConfigureHttpApi(string,string,string,float?,int?,int?,bool?)"/>, but the asset stays untouched.
        /// </summary>
        internal void ApplySessionHttpApi(
            LlmExecutionMode mode,
            string baseUrl,
            string key,
            string model,
            float? temperature,
            int? timeoutSeconds,
            int? maxTokens,
            bool? overrideTemperature)
        {
            MutateBackend(sessionOnly: true, state => ApplyHttp(state: state, mode: mode, baseUrl: baseUrl, key: key,
                model: model, temperature: temperature, timeoutSeconds: timeoutSeconds,
                maxTokens: maxTokens, overrideTemperature: overrideTemperature));
        }

        /// <summary>Session-only counterpart of <see cref="ConfigureLlmUnity"/>.</summary>
        internal void ApplySessionLlmUnity(
            string agentName,
            string ggufPath,
            bool keepAlive,
            float startupTimeout,
            float startupDelay,
            bool dontDestroyOnLoad,
            int numGpuLayers)
        {
            MutateBackend(sessionOnly: true, state => ApplyLlmUnity(state: state, agentName: agentName,
                ggufPath: ggufPath, keepAlive: keepAlive, startupTimeout: startupTimeout,
                startupDelay: startupDelay, dontDestroyOnLoad: dontDestroyOnLoad, numGpuLayers: numGpuLayers));
        }

        /// <summary>Session-only counterpart of <see cref="ConfigureOffline(bool,string,string)"/>.</summary>
        internal void ApplySessionOffline(bool useCustomResponse, string customResponse, string roles)
        {
            MutateBackend(sessionOnly: true,
                state => ApplyOffline(state: state, useCustomResponse: useCustomResponse,
                    customResponse: customResponse, roles: roles));
        }

        /// <summary>Session-only counterpart of <see cref="ConfigureAuto"/>.</summary>
        internal void ApplySessionAuto()
        {
            MutateBackend(sessionOnly: true, mutate: ApplyAuto);
        }

        /// <summary>Session-only counterpart of <see cref="SetApiBaseUrl"/>.</summary>
        internal void SetSessionApiBaseUrl(string baseUrl)
        {
            MutateBackend(sessionOnly: true, state => state.ApiBaseUrl = baseUrl);
        }

        /// <summary>Session-only counterpart of <see cref="SetApiKey"/>.</summary>
        internal void SetSessionApiKey(string key)
        {
            MutateBackend(sessionOnly: true, state => state.ApiKey = key ?? "");
        }

        /// <summary>Session-only counterpart of <see cref="SetModelName"/>.</summary>
        internal void SetSessionModelName(string model)
        {
            MutateBackend(sessionOnly: true, state => state.ModelName = model ?? "");
        }

        /// <summary>
        /// Applies one backend mutation. <paramref name="sessionOnly"/>: to the session override alone (created from
        /// the asset's values on first use). Otherwise: to the asset, and to an active session override too, so the
        /// latest explicit write wins over an earlier runtime switch of the same field.
        /// </summary>
        private void MutateBackend(bool sessionOnly, System.Action<BackendState> mutate)
        {
            BackendState session = ActiveSession;
            if (sessionOnly)
            {
                if (session == null)
                {
                    session = CaptureSerializedBackend();
                    _session = session;
                }

                ApplyBackendMutation(state: session, mutate: mutate);
                return;
            }

            BackendState serialized = CaptureSerializedBackend();
            ApplyBackendMutation(state: serialized, mutate: mutate);
            StoreSerializedBackend(state: serialized);
            if (session != null) ApplyBackendMutation(state: session, mutate: mutate);
        }

        private static void ApplyBackendMutation(BackendState state, System.Action<BackendState> mutate)
        {
            if (state.VisionSupport == VisionSupportMode.Auto)
            {
                mutate(obj: state);
                return;
            }

            (LlmExecutionMode, LlmBackendType, string, string, string, string) route = VisionRoute(state: state);
            mutate(obj: state);
            if (route != VisionRoute(state: state)) state.VisionSupport = VisionSupportMode.Auto;
        }

        private static (LlmExecutionMode, LlmBackendType, string, string, string, string) VisionRoute(BackendState state) =>
            (state.ExecutionMode, state.BackendType, state.ApiBaseUrl, state.ModelName,
                state.GgufModelPath, state.LlmUnityAgentName);

        private BackendState CaptureSerializedBackend()
        {
            return new BackendState
            {
                Generation = s_sessionGeneration,
                BackendType = backendType,
                ExecutionMode = executionMode,
                ApiBaseUrl = apiBaseUrl,
                ApiKey = apiKey,
                ModelName = modelName,
                VisionSupport = visionSupport,
                Temperature = temperature,
                EnableTemperatureOverriding = enableTemperatureOverriding,
                MaxTokens = maxTokens,
                EnableMaxTokensOverriding = enableMaxTokensOverriding,
                RequestTimeoutSeconds = requestTimeoutSeconds,
                OfflineUseCustomResponse = offlineUseCustomResponse,
                OfflineCustomResponse = offlineCustomResponse,
                OfflineCustomResponseRoles = offlineCustomResponseRoles,
                LlmUnityAgentName = llmUnityAgentName,
                GgufModelPath = ggufModelPath,
                LlmUnityKeepAlive = llmUnityKeepAlive,
                LlmUnityStartupTimeoutSeconds = llmUnityStartupTimeoutSeconds,
                LlmUnityStartupDelaySeconds = llmUnityStartupDelaySeconds,
                LlmUnityDontDestroyOnLoad = llmUnityDontDestroyOnLoad,
                LlmUnityNumGpuLayers = llmUnityNumGPULayers
            };
        }

        private void StoreSerializedBackend(BackendState state)
        {
            backendType = state.BackendType;
            executionMode = state.ExecutionMode;
            apiBaseUrl = state.ApiBaseUrl;
            apiKey = state.ApiKey;
            modelName = state.ModelName;
            visionSupport = state.VisionSupport;
            temperature = state.Temperature;
            enableTemperatureOverriding = state.EnableTemperatureOverriding;
            maxTokens = state.MaxTokens;
            enableMaxTokensOverriding = state.EnableMaxTokensOverriding;
            requestTimeoutSeconds = state.RequestTimeoutSeconds;
            offlineUseCustomResponse = state.OfflineUseCustomResponse;
            offlineCustomResponse = state.OfflineCustomResponse;
            offlineCustomResponseRoles = state.OfflineCustomResponseRoles;
            llmUnityAgentName = state.LlmUnityAgentName;
            ggufModelPath = state.GgufModelPath;
            llmUnityKeepAlive = state.LlmUnityKeepAlive;
            llmUnityStartupTimeoutSeconds = state.LlmUnityStartupTimeoutSeconds;
            llmUnityStartupDelaySeconds = state.LlmUnityStartupDelaySeconds;
            llmUnityDontDestroyOnLoad = state.LlmUnityDontDestroyOnLoad;
            llmUnityNumGPULayers = state.LlmUnityNumGpuLayers;
        }

        private static void ApplyHttp(
            BackendState state,
            LlmExecutionMode mode,
            string baseUrl,
            string key,
            string model,
            float? temperature,
            int? timeoutSeconds,
            int? maxTokens,
            bool? overrideTemperature)
        {
            state.BackendType = LlmBackendType.OpenAiHttp;
            state.ExecutionMode = mode;
            state.ExplicitOffline = false;
            state.ApiBaseUrl = string.IsNullOrWhiteSpace(value: baseUrl) ? "http://localhost:1234/v1" : baseUrl;
            state.ApiKey = key ?? "";
            state.ModelName = model ?? "";
            if (temperature.HasValue) state.Temperature = Mathf.Clamp(value: temperature.Value, min: 0f, max: 2f);

            if (overrideTemperature.HasValue) state.EnableTemperatureOverriding = overrideTemperature.Value;

            if (timeoutSeconds.HasValue)
                state.RequestTimeoutSeconds = System.Math.Max(val1: 0, val2: timeoutSeconds.Value);

            if (maxTokens.HasValue)
            {
                state.EnableMaxTokensOverriding = maxTokens.Value > 0;
                if (maxTokens.Value > 0) state.MaxTokens = maxTokens.Value;
            }
        }

        private static void ApplyLlmUnity(
            BackendState state,
            string agentName,
            string ggufPath,
            bool keepAlive,
            float startupTimeout,
            float startupDelay,
            bool dontDestroyOnLoad,
            int numGpuLayers)
        {
            state.BackendType = LlmBackendType.LlmUnity;
            state.ExecutionMode = LlmExecutionMode.LocalModel;
            state.ExplicitOffline = false;
            state.LlmUnityAgentName = agentName ?? "";
            state.GgufModelPath = string.IsNullOrWhiteSpace(value: ggufPath) ? "Qwen3.5-2B-Q4_K_M.gguf" : ggufPath;
            state.LlmUnityKeepAlive = keepAlive;
            state.LlmUnityStartupTimeoutSeconds = startupTimeout < 5f ? 120f : startupTimeout;
            state.LlmUnityStartupDelaySeconds = startupDelay;
            state.LlmUnityDontDestroyOnLoad = dontDestroyOnLoad;
            state.LlmUnityNumGpuLayers = numGpuLayers < 0 ? 0 : numGpuLayers;
        }

        private static void ApplyOffline(BackendState state, bool useCustomResponse, string customResponse,
            string roles)
        {
            state.BackendType = LlmBackendType.Offline;
            state.ExecutionMode = LlmExecutionMode.Offline;
            state.ExplicitOffline = true;
            state.OfflineUseCustomResponse = useCustomResponse;
            if (customResponse != null) state.OfflineCustomResponse = customResponse;

            if (roles != null) state.OfflineCustomResponseRoles = roles;
        }

        private static void ApplyAuto(BackendState state)
        {
            state.BackendType = LlmBackendType.Auto;
            state.ExecutionMode = LlmExecutionMode.Auto;
            state.ExplicitOffline = false;
        }

        /// <summary>
        /// Maps legacy backend settings to the public execution mode surface.
        /// </summary>
        public static LlmExecutionMode ResolveExecutionMode(LlmExecutionMode mode, LlmBackendType legacyBackend)
        {
            if (mode != LlmExecutionMode.Auto) return mode;

            switch (legacyBackend)
            {
                case LlmBackendType.LlmUnity:
                    return LlmExecutionMode.LocalModel;
                case LlmBackendType.OpenAiHttp:
                    return LlmExecutionMode.ClientOwnedApi;
                case LlmBackendType.Offline:
                    return LlmExecutionMode.Offline;
                default:
                    return LlmExecutionMode.Auto;
            }
        }

        #endregion

        void ISerializationCallbackReceiver.OnBeforeSerialize() { }

        void ISerializationCallbackReceiver.OnAfterDeserialize()
        {
            // WHY: 8000 was serialized even for hosts that never opted into a cap.
            if (maxToolResultChars > 0 && maxToolResultChars != 8000)
                MaxToolResultChars = maxToolResultChars;
            maxToolResultChars = 0;
        }

        #region Unity Editor Helpers

#if UNITY_EDITOR
        /// <summary>
        /// Restores editor defaults for newly created settings assets.
        /// Ensures global streaming and the WebGL fetch bridge default to <b>on</b>.
        /// </summary>
        private void Reset()
        {
            enableStreaming = true;
            webGlNativeStreaming = true;
        }

        private void OnValidate()
        {
            if (requestTimeoutSeconds < 0) requestTimeoutSeconds = 0;

            if (maxLuaRepairRetries < 1) maxLuaRepairRetries = 3;

            if (maxToolCallRetries < 1) maxToolCallRetries = 3;

            if (maxLlmRequestRetries < 1) maxLlmRequestRetries = 1;

            if (contextWindowTokens < 256) contextWindowTokens = CoreAISettings.DefaultContextWindowTokens;

            if (maxTokens < 0) maxTokens = 0;

            if (maxConcurrentOrchestrations < 0) maxConcurrentOrchestrations = 0;

            if (maxClientLimitedRequestsPerSession < 0) maxClientLimitedRequestsPerSession = 0;

            if (maxClientLimitedPromptChars < 0) maxClientLimitedPromptChars = 0;

            if (conversationRolledSummaryMaxTokens < 0) conversationRolledSummaryMaxTokens = 0;

            if (conversationCompactionTriggerRatio > 1f) conversationCompactionTriggerRatio = 1f;

            llmResponseWaitTimeoutSeconds = System.Math.Max(val1: 0f, val2: llmResponseWaitTimeoutSeconds);

            if (llmRequestTimeoutSeconds < 0f) llmRequestTimeoutSeconds = 0f;

            if (llmUnityStartupTimeoutSeconds < 5f) llmUnityStartupTimeoutSeconds = 120f;

            if (llmUnityStartupDelaySeconds < 0f) llmUnityStartupDelaySeconds = 1f;

            if (llmUnityMaxConcurrentChats < 1) llmUnityMaxConcurrentChats = 1;

            if (llmUnityNumGPULayers < 0) llmUnityNumGPULayers = 0;

            if (thinkingBudgetTokens < 0) thinkingBudgetTokens = 0;

            if (toolResultHardCapChars < 0) toolResultHardCapChars = 0;
            if (toolResultWarnChars < 0) toolResultWarnChars = 0;
            if (assumedContextWindowTokens < 0) assumedContextWindowTokens = 0;

            if (defaultToolTimeoutMs < 0) defaultToolTimeoutMs = 0;

            if (maxResponseChars < 0) maxResponseChars = 0;

            // 0 = unlimited is a valid choice; only clamp away negative (corrupt) values.
            maxToolCallRoundtrips = System.Math.Max(val1: 0, val2: maxToolCallRoundtrips);

            if (maxParallelToolCalls < 1) maxParallelToolCalls = 1;
        }
#endif

        #endregion
    }
}
