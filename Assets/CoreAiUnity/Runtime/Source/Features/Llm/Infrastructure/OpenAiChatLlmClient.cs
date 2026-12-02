#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Config;
using CoreAI.Infrastructure.Logging;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// OpenAI-compatible chat completion client.
    /// </summary>
    public sealed class OpenAiChatLlmClient : ILlmClient, ILlmThinkingController, ILlmApiKeyController,
        ILlmApiSurfaceController, ILlmAnthropicPromptCacheController
    {
        private readonly MeaiLlmClient _client;

        public OpenAiChatLlmClient(OpenAiHttpLlmSettings settings, bool supportsNativeToolCalling,
            IAgentMemoryStore? memoryStore = null)
            : this(settings: settings, coreSettings: CoreAISettingsAsset.Instance,
                logger: GameLoggerUnscopedFallback.Instance,
                supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore)
        {
        }

        public OpenAiChatLlmClient(CoreAISettingsAsset settings, bool supportsNativeToolCalling,
            IAgentMemoryStore? memoryStore = null)
            : this(settings: new HttpSettingsAdapter(s: settings), coreSettings: settings,
                logger: GameLoggerUnscopedFallback.Instance,
                supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore)
        {
        }

        /// <param name="supportsNativeToolCalling">
        /// The endpoint's channel after a probe or an explicit setting. This synchronous constructor does
        /// not check the server: pass the runtime factory's decision, or a capability known for the
        /// specific adapter.
        /// </param>
        public OpenAiChatLlmClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings, IGameLogger logger,
            bool supportsNativeToolCalling, IAgentMemoryStore? memoryStore = null)
        {
            if (settings == null) throw new ArgumentNullException(paramName: nameof(settings));

            if (coreSettings == null) throw new ArgumentNullException(paramName: nameof(coreSettings));

            if (logger == null) throw new ArgumentNullException(paramName: nameof(logger));

            _client = MeaiLlmClient.CreateHttp(openAiSettings: settings,
                settings: coreSettings,
                logger: logger,
                supportsNativeToolCalling: supportsNativeToolCalling,
                memoryStore: memoryStore);
        }

        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
            _client.SetTools(tools: tools);
        }

        /// <inheritdoc />
        public bool SetApiKey(string key)
        {
            return _client.SetApiKey(key: key);
        }

        public bool SetThinking(LlmReasoningEffort effort)
        {
            return _client.SetThinking(effort: effort);
        }

        /// <inheritdoc />
        public bool SetAnthropicPromptCache(AnthropicPromptCache policy)
            => _client.SetAnthropicPromptCache(policy: policy);

        /// <inheritdoc />
        public bool SetApiSurface(LlmApiSurface surface)
        {
            return _client.SetApiSurface(surface: surface);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => _client.SupportsNativeToolCalling;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _client.SupportsSubAgentTokenBudget;

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            _client.ResolveRequestSettings(request: request);
        }

        public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return _client.CompleteAsync(request: request, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Streams a completion through the OpenAI-compatible HTTP client.
        /// </summary>
        public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return _client.CompleteStreamingAsync(request: request, cancellationToken: cancellationToken);
        }

        private sealed class HttpSettingsAdapter : IOpenAiHttpSettings, IDefaultVisionRoute
        {
            private readonly CoreAISettingsAsset _s;

            public HttpSettingsAdapter(CoreAISettingsAsset s)
            {
                _s = s;
            }

            public string ApiBaseUrl => _s.ApiBaseUrl;
            public string ApiKey => _s.ApiKey;
            public string AuthorizationHeader => "";
            public string Model => _s.ModelName;
            public bool SupportsVision => _s.IsVisionEnabled;
            public VisionSupportMode VisionMode => _s.VisionSupport;

            // WHY: a declaration applies to this model. Protocol fallback may still use the same model.
            public bool UseAdvisedModelOnSurfaceFallback => !SupportsVision && !_s.HasSessionOverrides &&
                _s.ExecutionMode != LlmExecutionMode.ServerManagedApi;

            public async Task<LlmModelListing> ListSurfaceFallbackModelsAsync(CancellationToken cancellationToken)
            {
                string address = ApiBaseUrl;
                string key = ApiKey;
                await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
                ILlmConnectionHttp http = CoreAiBackend.ConnectionHttp;
                if (http == null) return null;
                bool browser = Application.platform == RuntimePlatform.WebGLPlayer;
                return await LlmConnectionCheck.ListModelsAsync(http: http, baseUrl: address, apiKey: key,
                    timeoutSeconds: 5, inBrowser: browser, pageUrl: browser ? Application.absoluteURL : "",
                    cancellationToken: cancellationToken);
            }
            public LlmExecutionMode ExecutionMode => _s.ExecutionMode;
            public float Temperature => _s.Temperature;
            public float? TemperatureOverride => _s.OverrideTemperature ? _s.Temperature : null;
            public int RequestTimeoutSeconds => _s.EffectiveHttpRequestTimeoutSeconds;

            public int? ResponseWaitTimeoutSeconds =>
                Math.Max(val1: 0, val2: (int)Math.Ceiling(a: _s.LlmResponseWaitTimeoutSeconds));

            public int MaxTokens => _s.MaxTokens;
            public int? MaxTokensOverride => _s.OverrideMaxTokens ? _s.MaxTokens : null;
            public string ExtraBodyJson => _s.ExtraBodyJson;
            public LlmReasoningMode ReasoningMode => _s.ReasoningMode;
            public LlmReasoningEffort ReasoningEffort => _s.ReasoningEffort;
            public LlmReasoningDialect ReasoningDialect => _s.ReasoningDialect;
            public int ThinkingBudgetTokens => _s.ThinkingBudgetTokens;
            public bool LogLlmInput => _s.LogLlmInput;
            public bool LogLlmOutput => _s.LogLlmOutput;
            public bool EnableHttpDebugLogging => _s.EnableHttpDebugLogging;

            public IRequestHeaderProvider? HeaderProvider => null;
        }
    }
}
#endif
