#if COREAI_LLM
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Config;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm.Gateway;
using CoreAI.Logging;
using CoreAI.Infrastructure.World;
using Cysharp.Threading.Tasks;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
using LLMUnity;
#endif
using WorldLlmTool = CoreAI.Infrastructure.Llm.WorldLlmTool;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Microsoft.Extensions.AI client wrapper used by CoreAI orchestration.
    /// </summary>
    public sealed class MeaiLlmClient : ILlmClient, IOwnedGatewayClient
    {
        private readonly MEAI.IChatClient _innerClient;
        private readonly MEAI.IChatClient _budgetedInnerClient;
        private readonly IGameLogger _logger;
        private readonly IAgentMemoryStore? _memoryStore;
        private readonly ICoreAISettings _settings;
        private readonly bool _supportsNativeToolCalling;
        private readonly IOpenAiHttpSettings? _endpointSettings;
        private readonly IDisposable? _ownedGatewayResource;
        private int _gatewayResourceDisposed;

        private const int HybridToolJsonHeldTailMaxChars = 64 * 1024;

        private void ThrowIfOwnedGatewayRetired(CancellationToken cancellationToken)
        {
            if (_ownedGatewayResource != null) cancellationToken.ThrowIfCancellationRequested();
            if (_ownedGatewayResource != null && Volatile.Read(location: ref _gatewayResourceDisposed) != 0)
                throw new LlmClientException(message: "The owned gateway client has retired.",
                    errorCode: LlmErrorCode.BackendUnavailable);
        }

        /// <summary>Creates a client using the original constructor signature and inferred endpoint settings.</summary>
        public MeaiLlmClient(MEAI.IChatClient innerClient, IGameLogger logger, ICoreAISettings settings,
            bool supportsNativeToolCalling, IAgentMemoryStore? memoryStore)
            : this(innerClient: innerClient, logger: logger, settings: settings,
                supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore, endpointSettings: null)
        {
        }

        /// <param name="supportsNativeToolCalling">
        /// Whether this endpoint accepts the native tools channel. Callers should pass its probed
        /// or explicitly configured capability. There is no implicit channel default.
        /// </param>
        public MeaiLlmClient(MEAI.IChatClient innerClient, IGameLogger logger, ICoreAISettings settings,
            bool supportsNativeToolCalling, IAgentMemoryStore? memoryStore = null,
            IOpenAiHttpSettings? endpointSettings = null)
            : this(innerClient: innerClient, logger: logger, settings: settings,
                supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore,
                endpointSettings: endpointSettings, ownedGatewayResource: null)
        {
        }

        /// <summary>Retains ownership only for an explicitly constructed gateway leaf.</summary>
        internal MeaiLlmClient(MEAI.IChatClient innerClient, IGameLogger logger, ICoreAISettings settings,
            bool supportsNativeToolCalling, IAgentMemoryStore? memoryStore,
            IOpenAiHttpSettings? endpointSettings, IDisposable? ownedGatewayResource)
        {
            if (innerClient == null) throw new ArgumentNullException(paramName: nameof(innerClient));
            _innerClient = supportsNativeToolCalling || (innerClient is MeaiOpenAiChatClient &&
                (endpointSettings as OpenAiHttpOptions)?.ManagedToolChannel != null)
                ? innerClient : StripNativeToolChannel(innerClient: innerClient);
            _budgetedInnerClient = innerClient is MeaiOpenAiChatClient
                ? _innerClient : new SubAgentBudgetedChatClient(innerClient: _innerClient);
            _logger = logger ?? throw new ArgumentNullException(paramName: nameof(logger));
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _memoryStore = memoryStore;
            _supportsNativeToolCalling = supportsNativeToolCalling;
            _endpointSettings = endpointSettings ?? (innerClient as MeaiOpenAiChatClient)?.RequestSettings;
            _ownedGatewayResource = ownedGatewayResource;
        }

        /// <summary>Disposes explicit gateway ownership while leaving legacy borrowed clients unchanged.</summary>
        bool IOwnedGatewayClient.OwnsGatewayResources => _ownedGatewayResource != null;

        /// <summary>Disposes explicit gateway ownership while leaving legacy borrowed clients unchanged.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(location1: ref _gatewayResourceDisposed, value: 1) == 0)
                _ownedGatewayResource?.Dispose();
        }

        /// <summary>
        /// Hides the native tool channel from an endpoint that has none, while the local MEAI function
        /// bindings stay available to the invocation layer above. The native
        /// <see cref="MEAI.ConfigureOptionsChatClient"/> does the wrapping: it hands the callback a
        /// CLONE of the caller's options (or a fresh instance when the caller passed none), so the
        /// request the endpoint sees loses the tool declarations and forced tool choice without the
        /// caller's own options object ever being touched.
        /// </summary>
        internal static MEAI.IChatClient StripNativeToolChannel(MEAI.IChatClient innerClient)
        {
            return new MEAI.ConfigureOptionsChatClient(innerClient: innerClient, options =>
            {
                options.Tools = null;
                options.ToolMode = null;
                options.AllowMultipleToolCalls = null;
                // Raw passthrough copies of the same three fields, for transports that read them from
                // AdditionalProperties instead of the typed options.
                options.AdditionalProperties?.Remove(key: "tools");
                options.AdditionalProperties?.Remove(key: "tool_choice");
                options.AdditionalProperties?.Remove(key: "parallel_tool_calls");
            });
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => (_endpointSettings as OpenAiHttpOptions)?.SupportsNativeTools(
            fallback: _supportsNativeToolCalling) ?? _supportsNativeToolCalling;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => true;

        /// <summary>
        /// Creates an OpenAI-compatible HTTP-backed MEAI client.
        /// </summary>
        /// <param name="supportsNativeToolCalling">
        /// Whether this endpoint accepts native tool calls. This is an endpoint capability, including
        /// local llama.cpp/LLMUnity servers, and must follow probing or explicit configuration.
        /// </param>
        public static MeaiLlmClient CreateHttp(
            IOpenAiHttpSettings openAiSettings,
            ICoreAISettings settings,
            IGameLogger logger,
            bool supportsNativeToolCalling,
            IAgentMemoryStore? memoryStore = null)
        {
            return CreateHttp(openAiSettings: openAiSettings, settings: settings, logger: logger,
                supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore, gatewayFactory: null);
        }

        /// <summary>Uses the platform transport with an owned scoped factory result; the transport remains borrowed.</summary>
        public static MeaiLlmClient CreateHttp(
            IOpenAiHttpSettings openAiSettings,
            ICoreAISettings settings,
            IGameLogger logger,
            bool supportsNativeToolCalling,
            IAgentMemoryStore? memoryStore,
            Func<IOpenAiHttpSettings, IOpenAiHttpTransport, MEAI.IChatClient>? gatewayFactory)
        {
            if (openAiSettings == null) throw new ArgumentNullException(paramName: nameof(openAiSettings));

            if (settings == null) throw new ArgumentNullException(paramName: nameof(settings));

            if (logger == null) throw new ArgumentNullException(paramName: nameof(logger));

            IOpenAiHttpTransport transport;
#if UNITY_WEBGL && !UNITY_EDITOR
            bool nativeStreaming = false;
            bool sameOrigin = false;
            if (settings is CoreAISettingsAsset asset)
            {
                nativeStreaming = asset.WebGlNativeStreaming;
                sameOrigin = asset.SameOriginCredentials;
            }
            // Native streaming uses the fetch SSE bridge for chat, but that transport cannot serve
            // non-streaming completions (internal agents like TeacherLessonFeedback). Wrap it in a
            // composite that routes non-streaming POSTs to UnityWebRequest so both paths work.
            transport = nativeStreaming
                ? (IOpenAiHttpTransport)new WebGlCompositeOpenAiTransport(
                    new FetchSseOpenAiTransport(sameOrigin),
                    new UnityWebRequestOpenAiTransport())
                : new UnityWebRequestOpenAiTransport();
#else
            transport = new HttpClientOpenAiTransport();
#endif
            MEAI.IChatClient innerClient = gatewayFactory != null
                ? gatewayFactory(arg1: openAiSettings, arg2: transport)
                : new MeaiOpenAiChatClient(settings: openAiSettings, transport: transport,
                    supportsNativeToolCalling: supportsNativeToolCalling);
            return new MeaiLlmClient(innerClient: innerClient, logger: logger, settings: settings,
                supportsNativeToolCalling: supportsNativeToolCalling,
                memoryStore: memoryStore, endpointSettings: openAiSettings,
                ownedGatewayResource: gatewayFactory != null ? innerClient : null);
        }

        /// <summary>
        /// Creates an OpenAI-compatible HTTP-backed MEAI client from a Unity settings asset.
        /// </summary>
        public static MeaiLlmClient CreateHttp(
            CoreAISettingsAsset settings,
            IGameLogger logger,
            bool supportsNativeToolCalling,
            IAgentMemoryStore? memoryStore = null)
        {
            if (settings == null) throw new ArgumentNullException(paramName: nameof(settings));

            if (logger == null) throw new ArgumentNullException(paramName: nameof(logger));

            HttpSettingsAdapter adapter = new(s: settings);
            return CreateHttp(openAiSettings: adapter, settings: settings, logger: logger,
                supportsNativeToolCalling: supportsNativeToolCalling, memoryStore: memoryStore);
        }

        /// <inheritdoc />
        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
        }

        /// <inheritdoc />
        public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            ThrowIfOwnedGatewayRetired(cancellationToken: cancellationToken);
            string roleId = request.AgentRoleId ?? "Unknown";
            using LlmRequestContext.Scope ctxScope = LlmRequestContext.Begin(
                agentRoleId: roleId,
                traceId: request.TraceId,
                idempotencyKey: EnsureIdempotencyKey(request: request),
                actorId: request.ActorId);
            bool replayingSchema = request.ToolSchemaOverride != null;
            bool toolsOff = request.EffectiveToolMode == LlmToolChoiceMode.None;
            // WHY: an opt-in ephemeral turn keeps provider declarations but no binding that could invoke a call;
            // main's cache-friendly tools-off request still keeps its filtered definitions and bindings.
            bool declarationsOnly = toolsOff && request.PreserveToolDefinitions && !replayingSchema;
            bool keepDefinitions = toolsOff && request.KeepToolDefinitions &&
                                   !declarationsOnly && !replayingSchema;
            IReadOnlyList<ILlmTool> boundTools =
                replayingSchema || (toolsOff && !keepDefinitions && !declarationsOnly)
                    ? Array.Empty<ILlmTool>()
                    : BuildInvocationTools(tools: request.Tools, roleId: roleId);
            IReadOnlyList<ILlmTool> invocationTools = declarationsOnly ? Array.Empty<ILlmTool>() : boundTools;
            List<MEAI.AIFunction> aiTools = replayingSchema
                ? new List<MEAI.AIFunction>()
                : BuildAIFunctions(tools: boundTools, roleId: roleId,
                    requestToolNames: request.RequestToolNames);
            string bindingError = RequiredToolBindingError(request: request, tools: aiTools);
            if (bindingError != null)
                return new LlmCompletionResult
                    { Ok = false, ErrorCode = LlmErrorCode.InvalidRequest, Error = bindingError };


            if (_settings.LogMeaiToolCallingSteps)
                _logger.LogInfo(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: SmartToolCallingChatClient created with {aiTools.Count} tools, max consecutive errors={_settings.MaxToolCallRetries}");

            bool allowDuplicates = request.AllowDuplicateToolCalls ?? _settings.AllowDuplicateToolCalls;
            bool allowTextShapedToolCalls = InterpretsProseAsToolCalls(request: request);
            SmartToolCallingChatClient functionClient = new(
                innerClient: request.SubAgentTokenBudget == null ? _innerClient : _budgetedInnerClient, logger: Log.Instance,
                settings: _settings, allowDuplicateToolCalls: allowDuplicates,
                tools: invocationTools, roleId: roleId, maxConsecutiveErrors: _settings.MaxToolCallRetries,
                traceId: request.TraceId,
                eventPublisher: MessagePipeToolCallEventPublisher.Instance,
                notifier: CoreAiToolExecutionNotifier.Instance,
                maxRoundtripsOverride: request.MaxToolCallRoundtrips, actorId: request.ActorId,
                allowTextShapedToolCalls: allowTextShapedToolCalls)
            {
                Inbox = request.Inbox,
                ModVerification = request.ModVerification,
                ReviewModErrors = request.ReviewModErrors,
                ToolJobs = request.ToolJobs,
                ToolJobOwner = request.ToolJobOwner,
                ToolCallGate = request.ToolCallGate,
                ToolCaller = request.AgentMember,
                LoopCompaction = ToolLoopCompactionOptions.From(request: request, settings: _settings)
            };

            List<MEAI.ChatMessage> chatMessages = BuildMeaiChatMessages(request: request);

            _logger.LogInfo(feature: GameLogFeature.Llm,
                message:
                $"MeaiLlmClient: Initial prompt (system={chatMessages[index: 0].Contents?.Count ?? 0} parts, user={chatMessages[index: 1].Contents?.Count ?? 0} parts)");

            if (aiTools.Count > 0)
                foreach (MEAI.AIFunction tool in aiTools)
                    _logger.LogInfo(feature: GameLogFeature.Llm, message: $"MeaiLlmClient: Tool: {tool.Name}");

            MEAI.ChatOptions chatOptions = BuildChatOptions(request: request);

            if (aiTools.Count > 0) chatOptions.Tools = aiTools.Cast<MEAI.AITool>().ToList();
            ApplyForcedToolMode(options: chatOptions, request: request, aiTools: aiTools);
            if (keepDefinitions) SmartToolCallingChatClient.MarkKeepToolDefinitions(options: chatOptions);

            MEAI.ChatResponse response;
            try
            {
                _logger.LogInfo(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: Calling GetResponseAsync with {chatMessages.Count} messages, {aiTools.Count} tools");
                CaptureToolSchema(request, chatOptions, cancellationToken);
                response = await functionClient
                    .GetResponseAsync(chatMessages: chatMessages, options: chatOptions,
                        cancellationToken: cancellationToken);
                _logger.LogInfo(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: GetResponseAsync completed, has {response.Messages?.Count ?? 0} messages in response");
            }
            catch (LlmOperationTimeoutException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // WHY: A buffered tool turn may have mutated the world before the library timeout; retain its traces for the retry owner.
                LlmCompletionResult failure =
                    FromException(ex: ex, executedToolCalls: functionClient.LastExecutedToolCalls);
                ApplyLastRoundtripPromptTokens(result: failure, lastRoundtripUsage: functionClient.LastRoundtripUsage);
                return failure;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.Llm, message: $"MeaiLlmClient: {ex.Message}");
                LlmCompletionResult failure =
                    FromException(ex: ex, executedToolCalls: functionClient.LastExecutedToolCalls);
                ApplyLastRoundtripPromptTokens(result: failure, lastRoundtripUsage: functionClient.LastRoundtripUsage);
                return failure;
            }

            if (response.Messages != null)
                foreach (MEAI.ChatMessage msg in response.Messages)
                {
                    string role = msg.Role.ToString();
                    string content = msg.Contents != null
                        ? string.Join(separator: " | ", values: msg.Contents.Select(c => c.ToString()))
                        : "(empty)";
                    _logger.LogInfo(feature: GameLogFeature.Llm,
                        message:
                        $"MeaiLlmClient: Response message role={role}, content={content.Substring(startIndex: 0, length: Math.Min(val1: 200, val2: content.Length))}...");
                }

            if (_settings?.EnableMeaiDebugLogging == true)
            {
                _logger.LogInfo(feature: GameLogFeature.Llm,
                    message: $"MeaiLlmClient: Final response: {response.Text}");
                if (response.Usage != null)
                    _logger.LogInfo(feature: GameLogFeature.Llm,
                        message:
                        $"MeaiLlmClient: Tokens - Input: {response.Usage.InputTokenCount}, Output: {response.Usage.OutputTokenCount}, Total: {response.Usage.TotalTokenCount}");
            }

            bool endedByTool = functionClient.LastTurnEndedByTool;
            // WHY: the loop retains pre-tool narration on its MEAI response, but no assistant message followed the tool.
            string text = endedByTool ? "" : GetFinalAssistantText(response: response, toolsOff: toolsOff);
            text = SanitizeAssistantVisibleText(text: text, request: request);
            string reasoningText = ConcatenateAssistantReasoningText(response: response);

            if (string.IsNullOrEmpty(value: text) && !endedByTool)
                // Even though the FINAL assistant text is empty, earlier iterations of this same
                // non-streaming tool loop may have already executed real tools (e.g. a model that spawns
                // an object, then goes blank instead of summarizing). Carry those traces out here too -
                // same as the success path below and every terminal streaming chunk already does - so
                // callers (orchestrator history, benchmarks, telemetry) don't silently lose evidence that
                // a tool ran just because the wrapping turn ended in an empty-response error.
                return new LlmCompletionResult
                {
                    Ok = false,
                    Error = "Empty response from LLM",
                    ErrorCode = LlmErrorCode.EmptyResponse,
                    ReasoningContent = reasoningText,
                    Model = ResolveModelName(providerReportedModel: response.ModelId),
                    ExecutedToolCalls = functionClient.LastExecutedToolCalls,
                    LastRoundtripPromptTokens =
                        ToLastRoundtripPromptTokens(lastRoundtripUsage: functionClient.LastRoundtripUsage)
                };

            LlmCompletionResult result = new()
            {
                Ok = true,
                Content = text,
                FinalAssistantContent = text,
                ReasoningContent = reasoningText,
                Model = ResolveModelName(providerReportedModel: response.ModelId)
            };
            if (response.Usage != null)
            {
                result.PromptTokens = (int)(response.Usage.InputTokenCount ?? 0);
                result.CompletionTokens = (int)(response.Usage.OutputTokenCount ?? 0);
                result.TotalTokens = (int)(response.Usage.TotalTokenCount ?? 0);
                result.ReasoningTokens = ExtractReasoningTokens(counts: response.Usage.AdditionalCounts);
                (result.CacheReadTokens, result.CacheWriteTokens) =
                    ExtractCacheTokenCounts(additionalCounts: response.Usage.AdditionalCounts);
                // WHY: PromptTokens stays the whole-turn CUMULATIVE sum (Prompt + Completion == Total
                // for cost telemetry); the prompt-size calibration reads the dedicated last-roundtrip
                // field instead. Zero counts are ignored (zero-emitting providers must not pollute it).
            }

            ApplyLastRoundtripPromptTokens(result: result, lastRoundtripUsage: functionClient.LastRoundtripUsage);

            // Carry the tool-call diagnostic out of the smart-tool client so the logging
            // decorator can render the same `tools=[...]` line for stream and non-stream paths.
            result.ExecutedToolCalls = functionClient.LastExecutedToolCalls;
            return result;
        }

        /// <summary>
        /// Only the final assistant message is user-visible after the native tool loop.
        /// <see cref="MEAI.ChatResponse.Text"/> is deliberately NOT used here: it concatenates EVERY
        /// message of the response, so the tool transcript would be pasted into the teacher's reply.
        /// Per-message <see cref="MEAI.ChatMessage.Text"/> is the native concatenation of that one
        /// message's text contents.
        /// </summary>
        private static string GetFinalAssistantText(MEAI.ChatResponse response, bool toolsOff)
        {
            for (int index = response.Messages.Count - 1; index >= 0; index--)
            {
                MEAI.ChatMessage message = response.Messages[index: index];
                if (message.Role == MEAI.ChatRole.Tool) break;
                if (message.Role == MEAI.ChatRole.Assistant)
                    return !toolsOff && message.Contents.Any(content => content is MEAI.FunctionCallContent)
                        ? ""
                        : message.Text;
            }

            return string.Empty;
        }

        private LlmCompletionResult FromException(
            Exception ex,
            IReadOnlyList<LlmToolCallTrace> executedToolCalls = null)
        {
            // WHY: A TimeoutException is an internal transport/provider timeout, never a user stop:
            // it must map to Timeout (retry/fallback eligible), not Cancelled or ProviderError.
            if (ex is TimeoutException or LlmOperationTimeoutException)
                return new LlmCompletionResult
                {
                    Ok = false,
                    Error = ex.Message,
                    ErrorCode = LlmErrorCode.Timeout,
                    Model = ResolveModelName(),
                    ExecutedToolCalls = executedToolCalls ?? Array.Empty<LlmToolCallTrace>()
                };

            if (ex is LlmClientException llmEx)
                return new LlmCompletionResult
                {
                    Ok = false,
                    Error = llmEx.Message,
                    ErrorCode = llmEx.ErrorCode,
                    HttpStatus = llmEx.HttpStatus,
                    RetryAfterSeconds = llmEx.RetryAfterSeconds,
                    ProviderErrorBody = llmEx.ProviderErrorBody,
                    IsLocalEndpoint = llmEx.IsLocalEndpoint,
                    Model = ResolveModelName(),
                    ExecutedToolCalls = executedToolCalls ?? Array.Empty<LlmToolCallTrace>()
                };

            return new LlmCompletionResult
            {
                Ok = false,
                Error = ex.Message,
                ErrorCode = LlmErrorCode.ProviderError,
                Model = ResolveModelName(),
                ExecutedToolCalls = executedToolCalls ?? Array.Empty<LlmToolCallTrace>()
            };
        }

        private static List<MEAI.ChatMessage> BuildMeaiChatMessages(LlmCompletionRequest request)
        {
            return LlmChatMessageAssembly.Build(request: request);
        }

        /// <summary>
        /// Model name reported on the completion result.
        /// <para>
        /// The provider's own answer wins: a proxy or router may serve a different model than the client
        /// asked for, and under <c>ServerManagedApi</c> the client asks for nothing at all — the backend
        /// decides. The configured name is only a fallback for providers that do not echo one (and for
        /// error paths, where there is no response to read).
        /// </para>
        /// </summary>
        /// <param name="providerReportedModel">Model id taken from the provider response, if any.</param>
        private string ResolveModelName(string providerReportedModel = null)
        {
            if (!string.IsNullOrWhiteSpace(value: providerReportedModel)) return providerReportedModel.Trim();

            return _settings switch
            {
                CoreAISettingsAsset asset => asset.ModelName,
                _ => ""
            };
        }

        /// <summary>
        /// Streams a completion and preserves CoreAI tool-call semantics across MEAI backends.
        /// <para>
        /// The streaming path handles three provider shapes:
        /// <list type="number">
        /// <item><description>native text chunks;</description></item>
        /// <item><description>tool calls surfaced as MEAI function calls;</description></item>
        /// <item><description>tool calls encoded as text-shaped JSON.</description></item>
        /// </list>
        /// </para>
        /// <para>
        /// Tool execution can require additional model turns, so the method yields assistant text,
        /// tool-call chunks, and final completion chunks as they become available.
        /// </para>
        /// <para>
        /// WHY this loop is not <c>FunctionInvokingChatClient</c>, unlike the non-streaming one in
        /// <see cref="SmartToolCallingChatClient"/>: MEAI's loop cannot invoke a tool until it has
        /// materialised the iteration's messages, i.e. until the iteration's stream has ended. Handing
        /// streaming to it stops the visible reply at the first tool call and resumes it only after the
        /// tool has run — the teacher freezes mid-sentence. This loop instead executes a call the moment
        /// its argument JSON is complete, while the model is still producing the rest of the turn.
        /// Do not "unify" the two loops onto MEAI without measuring that on a live model first.
        /// </para>
        /// <para>
        /// WebGL transports may use the browser fetch bridge while editor and standalone players use
        /// <c>UnityWebRequest</c>.
        /// </para>
        /// </summary>
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            ThrowIfOwnedGatewayRetired(cancellationToken: cancellationToken);
            int maxChars = _settings.MaxResponseChars;
            int keptChars = 0;
            long droppedChars = 0;
            await foreach (LlmStreamChunk chunk in CompleteStreamingCoreAsync(request: request,
                               cancellationToken: cancellationToken))
            {
                string text = chunk.Text ?? "";
                if (maxChars > 0 && text.Length > 0)
                {
                    int kept = droppedChars > 0
                        ? 0
                        : Math.Min(val1: text.Length, val2: Math.Max(val1: 0, val2: maxChars - keptChars));
                    if (kept > 0 && keptChars + kept == maxChars &&
                        char.IsHighSurrogate(c: text[index: kept - 1])) kept--;

                    chunk.Text = text.Substring(startIndex: 0, length: kept);
                    keptChars += kept;
                    droppedChars += text.Length - kept;
                }

                if (chunk.IsDone && droppedChars > 0)
                {
                    string marker = "…[response truncated at " + maxChars + " chars: +" + droppedChars + " chars]";
                    if (chunk.Text.Length > 0)
                        chunk.Text += "\n" + marker;
                    else
                        yield return new LlmStreamChunk { Text = (keptChars > 0 ? "\n" : "") + marker };

                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        $"MeaiLlmClient: Streaming response text truncated at {maxChars} chars: {keptChars} kept, {droppedChars} dropped.");
                }

                yield return chunk;
            }
        }

        private async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingCoreAsync(
            LlmCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            MEAI.IChatClient provider = request.SubAgentTokenBudget == null ? _innerClient : _budgetedInnerClient;
            string roleId = request.AgentRoleId ?? "Unknown";
            using LlmRequestContext.Scope ctxScope = LlmRequestContext.Begin(
                agentRoleId: roleId,
                traceId: request.TraceId,
                idempotencyKey: EnsureIdempotencyKey(request: request),
                actorId: request.ActorId);

            List<MEAI.ChatMessage> chatMessages = BuildMeaiChatMessages(request: request);
            // WHY: everything before this index is the request the orchestrator built (system, history, tail, the
            // turn's own message); the loop appends after it, and only that part is ever compacted.
            int loopStart = chatMessages.Count;
            ToolLoopCompactionOptions loopCompaction = ToolLoopCompactionOptions.From(request: request, settings: _settings);
            HashSet<string>? liftedCameraCallIds = null;

            bool replayingSchema = request.ToolSchemaOverride != null;
            bool toolsOff = request.EffectiveToolMode == LlmToolChoiceMode.None;
            // WHY as in CompleteAsync: an opt-in ephemeral turn keeps declarations but no invocable binding;
            // main's cache-friendly tools-off request still keeps the conversation's definitions and bindings.
            bool declarationsOnly = toolsOff && request.PreserveToolDefinitions && !replayingSchema;
            bool keepDefinitions = toolsOff && request.KeepToolDefinitions &&
                                   !declarationsOnly && !replayingSchema;
            IReadOnlyList<ILlmTool> boundTools =
                replayingSchema || (toolsOff && !keepDefinitions && !declarationsOnly)
                    ? Array.Empty<ILlmTool>()
                    : BuildInvocationTools(tools: request.Tools, roleId: roleId);
            IReadOnlyList<ILlmTool> invocationTools = declarationsOnly ? Array.Empty<ILlmTool>() : boundTools;
            List<MEAI.AIFunction> aiTools = replayingSchema
                ? new List<MEAI.AIFunction>()
                : BuildAIFunctions(tools: boundTools, roleId: roleId,
                    requestToolNames: request.RequestToolNames);
            string bindingError = RequiredToolBindingError(request: request, tools: aiTools);
            if (bindingError != null)
            {
                yield return new LlmStreamChunk
                    { IsDone = true, ErrorCode = LlmErrorCode.InvalidRequest, Error = bindingError };
                yield break;
            }

            MEAI.ChatOptions chatOptions = BuildChatOptions(request: request);

            if (aiTools.Count > 0) chatOptions.Tools = aiTools.Cast<MEAI.AITool>().ToList();
            ApplyForcedToolMode(options: chatOptions, request: request, aiTools: aiTools);

            _logger.LogInfo(feature: GameLogFeature.Llm,
                message: $"MeaiLlmClient: Starting streaming with {chatMessages.Count} messages");

            int maxToolIterations =
                ResolveStreamingMaxToolRoundtrips(requestMaxToolCallRoundtrips: request.MaxToolCallRoundtrips,
                    settings: _settings);
            int toolIteration = 0;
            int overflowRecoveries = 0;
            bool emittedAnyVisibleText = false;
            // One-shot guard for the reasoning-runaway rescue at the terminal path.
            bool emptyResponseNudgeSent = false;
            // WHY: RequireAny / RequireSpecific promise the caller a tool call (AiTaskRequest.ForcedToolMode).
            // The non-streaming path gets that postcondition from SmartToolCallingChatClient; this loop
            // drives the provider directly, so it must enforce the same contract itself or a prose-only
            // answer ends the turn as a clean success while no action happened.
            bool requiredToolMode = request.EffectiveToolMode == LlmToolChoiceMode.RequireAny ||
                                    request.EffectiveToolMode == LlmToolChoiceMode.RequireSpecific;
            string? requiredToolName = request.EffectiveToolMode == LlmToolChoiceMode.RequireSpecific
                ? request.RequiredToolName?.Trim()
                : null;
            int missingRequiredToolResponses = 0;
            bool anyToolCallEmittedInStream = false;
            // The boundary between messages inside ONE stream. The loop below is several turns of the model
            // (after every tool round it speaks anew), while outwards they leave as a single continuous
            // stream of chunks. The flag is raised on entering the next iteration and cleared on the very
            // first visible chunk: without it the consumer glued the end of one message straight onto the
            // start of the next, and the learner read "Проверь себя:**Ход завершён…**".
            bool visibleMessageBoundaryPending = false;
            string lastVisibleMessageId = null;

            // The single point that emits visible text: it marks the start of a new message EXACTLY once and
            // keeps track of "was there any visible speech at all". These two facts used to be scattered
            // across fourteen places, and any new emission site silently lost the boundary.
            LlmStreamChunk MarkVisibleChunk(LlmStreamChunk visibleChunk)
            {
                emittedAnyVisibleText = true;
                if (visibleMessageBoundaryPending)
                {
                    visibleMessageBoundaryPending = false;
                    visibleChunk.StartsNewMessage = true;
                }

                return visibleChunk;
            }

            if (aiTools.Count == 0 && invocationTools.Count > 0)
                _logger.LogWarning(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: Streaming role='{roleId}' requested {invocationTools.Count} tool(s) but 0 AIFunction(s) were bound. " +
                    "Tool calls will be stripped from output without execution. Verify tool registration.");

            bool allowDuplicates = request.AllowDuplicateToolCalls ?? _settings.AllowDuplicateToolCalls;
            ToolExecutionPolicy policy = new(logger: Log.Instance, settings: _settings, originalTools: invocationTools,
                allowDuplicateToolCalls: allowDuplicates,
                roleId: roleId, maxConsecutiveErrors: _settings.MaxToolCallRetries, traceId: request.TraceId,
                eventPublisher: MessagePipeToolCallEventPublisher.Instance,
                notifier: CoreAiToolExecutionNotifier.Instance,
                actorId: request.ActorId)
            {
                ToolJobs = request.ToolJobs, ToolJobOwner = request.ToolJobOwner, ToolCallGate = request.ToolCallGate,
                ToolCaller = request.AgentMember, Inbox = request.Inbox,
                ModVerification = request.ModVerification, ReviewModErrors = request.ReviewModErrors
            };
            policy.SetResultContextBudget(compaction: loopCompaction, messages: chatMessages, options: chatOptions);
            // WHY: the policy's registry rather than ILlmTool.Name - the provider is offered a wrapper's
            // functions, so a text-shaped call to one must be recognised, executed and stripped like any other.
            IReadOnlyList<string> declaredToolNames = policy.KnownToolNames;
            string? pendingFailedToolRetryInstruction = null;
            int emptyResponsesAfterToolFailure = 0;
            int emptyResponsesAfterToolSuccess = 0;
            // True only after a batch with at least one GENUINE success (!batch.AllFailed) - an
            // all-failed batch must fall through to the emptyResponsesAfterToolFailure path above instead.
            bool anyToolCallSucceededInStream = false;
            int streamedExecutedCallCount = 0;
            MEAI.UsageDetails turnUsage = null;
            // WHY: PromptTokens remains cumulative across all tool roundtrips for usage and cost metrics;
            // LastRoundtripPromptTokens carries the final prompt size used by calibration.
            MEAI.UsageDetails lastRoundtripUsage = null;

            // WHY: a finished summary can only be replaced once if live errors arrive while it runs.
            bool finalSummaryTurnRan = false;
            bool finalSummaryCorrectionRan = false;

            // WHY: a tools-disabled summary can describe what was accomplished after the roundtrip or error cap.
            // Its buffered text can be checked against late live errors before it is published.
            async IAsyncEnumerable<LlmStreamChunk> RunFinalNoToolsSummaryTurnAsync(
                string stopReason,
                LlmStreamChunk fallbackTerminal,
                MEAI.UsageDetails usageSoFar,
                string model)
            {
                if (finalSummaryTurnRan)
                {
                    ApplyStreamingUsageFields(chunk: fallbackTerminal, usage: usageSoFar, model: model);
                    OverrideTerminalPromptTokensWithLastRoundtrip(chunk: fallbackTerminal,
                        lastRoundtripUsage: lastRoundtripUsage);
                    yield return fallbackTerminal;
                    yield break;
                }

                finalSummaryTurnRan = true;
                _logger.LogWarning(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: {stopReason}; running one final tools-disabled roundtrip so the model can summarize.");

                List<MEAI.ChatMessage> summaryMessages = new(collection: chatMessages);
                // WHY before the budget prompt: the summary is the turn's last word, so a line the player sent
                // meanwhile is answered in it instead of being left behind.
                summaryMessages = SmartToolCallingChatClient.PrepareInboxRequest(inbox: policy.InboxForNextRequest,
                    messages: summaryMessages, canDelegate: false);
                summaryMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                    content: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn));

                // Tools deliberately omitted (not just ToolMode=None): the model physically cannot
                // emit another native tool call in this extra roundtrip.
                MEAI.ChatOptions summaryOptions = chatOptions.Clone();
                summaryOptions.Tools = null;
                summaryOptions.ToolMode = MEAI.ChatToolMode.None;

                ThinkBlockStreamFilter summaryFilter = new(allowOrphanClose: false);
                System.Text.StringBuilder summaryVisible = new();
                MEAI.UsageDetails summaryUsage = usageSoFar;
                bool summaryFailed = false;

                HashSet<string>? liftedForSummary = null;
                SmartToolCallingChatClient.LiftCameraImages(messages: summaryMessages,
                    liftedCallIds: ref liftedForSummary);
                await policy.TryReadModErrorsAsync(cancellationToken: cancellationToken);
                IAsyncEnumerable<MEAI.ChatResponseUpdate> summaryStream =
                    provider.GetStreamingResponseAsync(messages: policy.WithModErrorNote(messages: summaryMessages),
                        options: summaryOptions,
                        cancellationToken: cancellationToken);
                await using IAsyncEnumerator<MEAI.ChatResponseUpdate> summaryEnumerator =
                    summaryStream.GetAsyncEnumerator(cancellationToken: cancellationToken);
                while (true)
                {
                    MEAI.ChatResponseUpdate summaryUpdate;
                    try
                    {
                        if (!await summaryEnumerator.MoveNextAsync()) break;

                        summaryUpdate = summaryEnumerator.Current;
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException)
                    {
                        // Consumer is gone; propagate exactly like the main streaming loop.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        summaryFailed = true;
                        if (ex is LlmClientException { ErrorCode: LlmErrorCode.ContextLengthExceeded } overflow &&
                            policy.RecordToolDelivery(messages: summaryMessages, refused: true))
                        {
                            LlmClientException refusal = policy.ClassifyToolResultRefusal(cause: overflow);
                            fallbackTerminal.Error = refusal.Message;
                            fallbackTerminal.ErrorCode = refusal.ErrorCode;
                            fallbackTerminal.HttpStatus = refusal.HttpStatus;
                            fallbackTerminal.ProviderErrorBody = refusal.ProviderErrorBody;
                            fallbackTerminal.ExecutedToolCalls = policy.ExecutedTraces.ToArray();
                        }
                        _logger.LogWarning(feature: GameLogFeature.Llm,
                            message: "MeaiLlmClient: Final tools-disabled summary roundtrip failed " +
                                     $"({ex.GetType().Name}: {ex.Message}); falling back to the terminal chunk.");
                        break;
                    }

                    if (summaryUpdate.Contents != null)
                        foreach (MEAI.AIContent summaryContent in summaryUpdate.Contents)
                            if (summaryContent is MEAI.UsageContent summaryUsageContent &&
                                summaryUsageContent.Details != null)
                            {
                                summaryUsage = AccumulateTurnUsage(total: summaryUsage,
                                    add: summaryUsageContent.Details);
                                lastRoundtripUsage = summaryUsageContent.Details;
                            }

                    string summaryRaw = GetStreamingUpdateText(update: summaryUpdate);
                    if (!string.IsNullOrEmpty(value: summaryRaw))
                    {
                        string summaryChunk = summaryFilter.ProcessChunk(chunk: summaryRaw);
                        if (!string.IsNullOrEmpty(value: summaryChunk)) summaryVisible.Append(value: summaryChunk);
                    }
                }

                if (!summaryFailed) policy.RecordToolDelivery(messages: summaryMessages, refused: false);
                summaryVisible.Append(value: summaryFilter.Flush());

                bool modLogChanged = !summaryFailed &&
                    await policy.TryReadModErrorsAsync(cancellationToken: cancellationToken);
                if (modLogChanged && !finalSummaryCorrectionRan)
                {
                    finalSummaryCorrectionRan = true;
                    finalSummaryTurnRan = false;
                    await foreach (LlmStreamChunk corrected in RunFinalNoToolsSummaryTurnAsync(stopReason: stopReason,
                                       fallbackTerminal: fallbackTerminal, usageSoFar: summaryUsage, model: model))
                        yield return corrected;
                    yield break;
                }

                // WHY: this turn runs with tools disabled, so nothing here can execute — the strip is purely
                // cosmetic, and cosmetics must not delete a teacher's JSON example. It therefore follows
                // the same channel rule as everything else: only where a call can be written as prose.
                string summaryProse = modLogChanged ? policy.UnstableModVerificationReply : summaryVisible.ToString();
                if (InterpretsProseAsToolCalls(request: request))
                    summaryProse = StripEmbeddedToolCallJsonForDisplay(assistantText: summaryProse,
                        knownToolNames: declaredToolNames);

                string summaryText = summaryFailed
                    ? string.Empty
                    : SanitizeAssistantVisibleText(text: summaryProse, request: request);
                if (string.IsNullOrWhiteSpace(value: summaryText))
                {
                    ApplyStreamingUsageFields(chunk: fallbackTerminal, usage: summaryUsage, model: model);
                    OverrideTerminalPromptTokensWithLastRoundtrip(chunk: fallbackTerminal,
                        lastRoundtripUsage: lastRoundtripUsage);
                    yield return fallbackTerminal;
                    yield break;
                }

                // A final turn without tools is a message of its own: both speech and tool rounds have
                // already passed before it.
                visibleMessageBoundaryPending |= emittedAnyVisibleText;
                cancellationToken.ThrowIfCancellationRequested();
                yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = summaryText });

                // The model got to summarize, so the turn ends as a graceful stop: traces still
                // carry every failure for telemetry, but the consumer sees prose, not a raw error.
                LlmStreamChunk summaryTerminal = new()
                {
                    IsDone = true,
                    Text = string.Empty,
                    FinalAssistantContent = summaryText,
                    ExecutedToolCalls = policy.ExecutedTraces.ToList()
                };
                ApplyStreamingUsageFields(chunk: summaryTerminal, usage: summaryUsage, model: model);
                OverrideTerminalPromptTokensWithLastRoundtrip(chunk: summaryTerminal,
                    lastRoundtripUsage: lastRoundtripUsage);
                yield return summaryTerminal;
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                toolIteration++;
                // A new iteration is a new message from the model, but only if the previous one already said
                // something: otherwise the "boundary" lands at the very start of the answer and the consumer
                // puts a separator before the first word.
                visibleMessageBoundaryPending |= emittedAnyVisibleText;
                string streamModel = ResolveModelName();
                if (maxToolIterations > 0 && toolIteration > maxToolIterations)
                {
                    if (requiredToolMode && !anyToolCallEmittedInStream)
                    {
                        // WHY: the tools-disabled summary turn below ends CLEAN whenever it yields prose,
                        // which would report a required-tool turn as success although no call happened.
                        _logger.LogWarning(feature: GameLogFeature.Llm,
                            message:
                            "MeaiLlmClient: Streaming roundtrip cap reached before the required tool call was emitted; failing the turn.");
                        yield return BuildMissingRequiredToolChunk(
                            policy: policy, requiredToolName: requiredToolName, turnUsage: turnUsage,
                            streamModel: streamModel, lastRoundtripUsage: lastRoundtripUsage);
                        yield break;
                    }

                    IReadOnlyList<LlmToolCallTrace> executedToolCalls = policy.ExecutedTraces.ToList();
                    // Any successful tool call is enough for a clean completion — visible text must NOT be
                    // required here: a ToolsOnly agent (e.g. the G6 free-build) never emits visible text, so
                    // requiring it sent every capped-but-successful build down the error path, which dropped
                    // the whole run's capture stats (turns/tool-calls/tokens all read 0 in the report while
                    // the world clearly held the build).
                    if (executedToolCalls.Any(t => t.Success))
                    {
                        // Cap reached with real progress: give the model one tools-disabled turn to
                        // summarize; on any failure the legacy clean-but-empty terminal chunk goes out.
                        LlmStreamChunk capFallback = new()
                        {
                            IsDone = true,
                            Text = string.Empty,
                            ExecutedToolCalls = executedToolCalls
                        };
                        await foreach (LlmStreamChunk summaryChunk in RunFinalNoToolsSummaryTurnAsync(
                                           stopReason:
                                           "Streaming tool loop reached the roundtrip cap after successful tool calls",
                                           fallbackTerminal: capFallback, usageSoFar: turnUsage, model: streamModel))
                            yield return summaryChunk;

                        yield break;
                    }

                    LlmStreamChunk capErrorFallback = new()
                    {
                        IsDone = true,
                        Error = $"The model used {maxToolIterations} tool-call rounds without completing the turn",
                        ErrorCode = LlmErrorCode.ToolLoopLimit,
                        ExecutedToolCalls = executedToolCalls
                    };
                    await foreach (LlmStreamChunk summaryChunk in RunFinalNoToolsSummaryTurnAsync(
                                       stopReason:
                                       "Streaming tool loop exceeded the roundtrip cap without a successful tool call",
                                       fallbackTerminal: capErrorFallback, usageSoFar: turnUsage, model: streamModel))
                        yield return summaryChunk;

                    yield break;
                }

                // WHY: the forced mode is dropped after the first EMITTED tool call, not after the first
                // iteration. Once tool results are fed back the model must decide naturally (a pinned
                // constraint would loop forever: forced call, result, forced again), but a corrective
                // retry after a text-only forced roundtrip must stay forced or the requirement evaporates.
                MEAI.ChatOptions iterationOptions = chatOptions;
                if (anyToolCallEmittedInStream && chatOptions.ToolMode != null &&
                    chatOptions.ToolMode is not MEAI.AutoChatToolMode)
                    iterationOptions = CloneOptionsWithAutoToolMode(source: chatOptions, fullTools: aiTools);

                ThinkBlockStreamFilter thinkFilter = new(allowOrphanClose: false);
                // WHY: The filter suppresses inline <think> spans synchronously inside ProcessChunk;
                // buffering them here lets the iterator re-emit each span as a ReasoningText chunk
                // right after the call (an iterator cannot yield from inside a callback).
                List<string> pendingInlineReasoning = new();
                thinkFilter.ReasoningSink = pendingInlineReasoning.Add;
                List<string> visibleChunks = new();
                System.Text.StringBuilder iterationVisible = new();
                System.Text.StringBuilder rawIterationText = new();
                // WHY per roundtrip: the assistant message rebuilt for the next request of this turn carries the
                // roundtrip's reasoning (SmartToolCallingChatClient.WithRoundtripReasoning); it never outlives the turn.
                System.Text.StringBuilder iterationReasoning = new();
                List<MEAI.FunctionCallContent> nativeToolCalls = new();
                // Execute-as-you-stream: when the SSE parser surfaces a complete native tool call
                // mid-stream (see MeaiOpenAiChatClient's DrainCompleted), run it IMMEDIATELY instead
                // of holding the whole turn's calls for one end-of-stream batch — a long build turn
                // then mutates the world call by call while the model is still generating. The turn
                // still closes with the exact batch protocol (assistant tool_calls + one tool-role
                // results message), so the model sees no difference.
                ToolExecutionPolicy.StreamedTurn streamedTurn = null;
                // Local mirror of how many calls were handed to the policy this turn: executed
                // inline in sequential mode, or scheduled for parallel execution (the policy
                // returns null for those and their results surface at turn completion). The
                // streamed turn's slot count is internal to CoreAI.Core (not visible from this
                // assembly), and the mid-stream failure handler below must know whether any call
                // may already have mutated the world.
                int chunkCount = 0;
                bool toolsDeclared = invocationTools.Count > 0;
                bool unboundToolsRequested = toolsDeclared && aiTools.Count == 0;
                // WHY: failed local binding does not change the endpoint protocol or authorize parsing prose.
                bool interpretProseAsToolCalls = toolsDeclared && InterpretsProseAsToolCalls(request: request);
                // Hold the prose back exactly when we parse it as calls - there is no other reason to.
                bool hybridToolJsonHold = interpretProseAsToolCalls;
                bool holdForModVerification = policy.HoldReplyForModVerification;
                bool streamLiveVisibleText = !hybridToolJsonHold && !holdForModVerification;
                int hybridRawExclusiveEndEmitted = 0;
                bool emittedHybridHoldTypingHint = false;
                bool emittedToolProgressTypingHint = false;
                bool streamedVisibleToConsumer = false;
                bool hybridToolJsonCandidateOverflow = false;

                if (hybridToolJsonHold)
                {
                    if (unboundToolsRequested)
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            "MeaiLlmClient: Unbound-tool streaming - tools are declared but no MEAI AIFunctions are bound for this role. " +
                            "Prose may stream incrementally; output from the opening `{` of a text-shaped tool call is held until the JSON object completes or the turn ends, then stripped if applicable.");
                    else
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            "MeaiLlmClient: Hybrid tool-json hold (bound tools) - assistant text streams only through the safe prefix; " +
                            "from the opening `{` of a text-shaped tool call, output is held until the JSON object completes or the turn ends, then stripped before user-visible emission.");

                    yield return new LlmStreamChunk { BufferedStreamingNoToolBinding = true };
                }

                // Hybrid tool-json hold, on-the-fly (Kilo/Cline-style): given the accumulated visible text so
                // far, emit every prose range that is already resolvable as live tokens, hide every completed
                // text-shaped tool-call JSON span, and stop before the first still-incomplete `{...}` object.
                // Prose AFTER a closed tool JSON resumes streaming live - only the tool-call JSON is hidden,
                // never the surrounding prose/preamble. `hybridRawExclusiveEndEmitted` advances over both
                // emitted prose and skipped JSON, so downstream suffix reconciliation stays in sync.
                IEnumerable<LlmStreamChunk> DrainHybridSafeSegments(string full)
                {
                    List<HybridProseSegment> segments = GetHybridSafeSegments(text: full,
                        exclusiveSafeEnd: out int safeEnd, knownToolNames: declaredToolNames);
                    int heldLength = full.Length - safeEnd;
                    if (heldLength > HybridToolJsonHeldTailMaxChars)
                    {
                        hybridToolJsonCandidateOverflow = true;
                        _logger.LogWarning(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: Held text-shaped tool-call candidate exceeded {HybridToolJsonHeldTailMaxChars} chars; failing closed instead of streaming the raw JSON tail.");
                    }

                    foreach (HybridProseSegment segment in segments)
                    {
                        int absoluteStart = segment.Start;
                        if (absoluteStart + segment.Length <=
                            hybridRawExclusiveEndEmitted) continue; // already consumed in a previous update

                        int from = Math.Max(val1: absoluteStart, val2: hybridRawExclusiveEndEmitted);
                        int len = absoluteStart + segment.Length - from;
                        if (len <= 0) continue;

                        if (!segment.IsToolJson)
                        {
                            string prose = full.Substring(startIndex: from, length: len);
                            streamedVisibleToConsumer = true;
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = prose });
                        }
                        // else: completed tool-call JSON span - hidden (never emitted), only the cursor advances.
                    }

                    if (safeEnd > hybridRawExclusiveEndEmitted) hybridRawExclusiveEndEmitted = safeEnd;

                    if (safeEnd < full.Length && !emittedHybridHoldTypingHint)
                    {
                        emittedHybridHoldTypingHint = true;
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            "MeaiLlmClient: Tool-json hold started - emitting only the safe prose; the trailing `{...}` is hidden behind the tool progress indicator until the object closes or the stream ends.");
                        yield return new LlmStreamChunk
                        {
                            BufferedStreamingNoToolBinding = true,
                            BufferedStreamingUseToolProgressHint = true
                        };
                    }
                }

                // Manual enumeration instead of `await foreach`: MoveNextAsync sits inside a
                // try/catch (yield-free, so legal in an iterator) to intercept mid-stream
                // transport failures AFTER tool calls have already executed. Without this, an
                // abandoned streamedTurn skipped CompleteStreamedTurn — no consecutive-error
                // record, no echo-signature registration — and a partially-mutated world
                // surfaced to callers as a clean, blind-retryable transport failure. The
                // chunk-yielding body stays OUTSIDE the catch; the `await using` declaration
                // disposes the enumerator on every exit path (try/finally is yield-safe).
                // WHY: lifting right before every streaming request is what lets typed tool images reach the image channel from every append site (a repaired malformed-JSON call loops back here without a lift of its own), since an unlifted typed result would send its text only; lifting is idempotent.
                SmartToolCallingChatClient.LiftCameraImages(messages: chatMessages,
                    liftedCallIds: ref liftedCameraCallIds);
                // WHY here: the last batch's tool results are in the history by now, so a line the player sent
                // meanwhile reaches the model right after what the tool returned - the stream and the thinking
                // that were running when it was sent are never touched.
                // WHY here, before every roundtrip: between compactions the loop only appends; at the threshold one
                // summarizing call through the same client replaces the older exchanges (ToolLoopCompaction).
                bool spentCompactionUsage = false;
                // WHY: the admitted player reply has room in the next request before adding a compaction prompt.
                (ToolLoopCompaction.Outcome _, int compactedAway) = await ToolLoopCompaction.CompactIfDueAsync(
                    messages: chatMessages, loopStart: loopStart,
                    options: policy.HasPendingPlayerDelivery ? null : loopCompaction, chatOptions: iterationOptions,
                    summarize: async (summaryRequest, summaryOptions, token) =>
                    {
                        MEAI.ChatResponse summary = await policy.TrackCompactionDeliveryAsync(messages: summaryRequest,
                            send: () => provider.GetResponseAsync(messages: summaryRequest,
                                options: summaryOptions, cancellationToken: token));
                        spentCompactionUsage = summary?.Usage != null;
                        turnUsage = AccumulateTurnUsage(total: turnUsage, add: summary?.Usage);
                        return summary;
                    },
                    log: Log.Instance, roleId: roleId, force: false, cancellationToken: cancellationToken);
                policy.OnToolHistoryTrimmed(removedMessages: compactedAway);
                if (spentCompactionUsage)
                {
                    LlmStreamChunk compactionUsage = new();
                    ApplyStreamingUsageFields(chunk: compactionUsage, usage: turnUsage, model: streamModel);
                    yield return compactionUsage;
                }
                List<MEAI.ChatMessage> outgoing = policy.WithModErrorNote(messages:
                    SmartToolCallingChatClient.PrepareInboxRequest(inbox: policy.InboxForNextRequest, messages: chatMessages));
                MEAI.ChatOptions continuationOptions = iterationOptions.ToolMode is MEAI.RequiredChatToolMode
                    ? CloneOptionsWithAutoToolMode(source: chatOptions, fullTools: aiTools)
                    : iterationOptions;
                policy.CaptureInteractiveResultContext(messages: outgoing, options: iterationOptions,
                    continuationOptions: continuationOptions);
                if (toolIteration == 1)
                    CaptureToolSchema(request: request, options: iterationOptions,
                        cancellationToken: cancellationToken);
                IAsyncEnumerable<MEAI.ChatResponseUpdate> updateStream = provider.GetStreamingResponseAsync(
                    messages: outgoing, options: iterationOptions, cancellationToken: cancellationToken);
                string? midStreamFailureMessage = null;
                LlmErrorCode midStreamFailureCode = LlmErrorCode.None;
                LlmClientException? midStreamProviderFailure = null;
                LlmClientException? overflowToRecover = null;
                bool refusedToolDelivery = false;
                await using (IAsyncEnumerator<MEAI.ChatResponseUpdate> updateEnumerator =
                    updateStream.GetAsyncEnumerator(cancellationToken: cancellationToken))
                while (true)
                {
                    MEAI.ChatResponseUpdate update;
                    try
                    {
                        if (!await updateEnumerator.MoveNextAsync()) break;

                        update = updateEnumerator.Current;
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    catch (Exception ex)
                    {
                        if (ex is LlmClientException { ErrorCode: LlmErrorCode.ContextLengthExceeded } overflow)
                        {
                            refusedToolDelivery = policy.RecordToolDelivery(messages: chatMessages, refused: true);
                            if (overflowRecoveries < ToolLoopCompaction.MaxOverflowRecoveries &&
                                chunkCount == 0 && streamedTurn == null)
                            {
                                overflowToRecover = overflow;
                                break;
                            }
                        }

                        if (streamedExecutedCallCount == 0 && !refusedToolDelivery)
                            // No tool has mutated the world yet: preserve legacy behavior and let
                            // the exception escape (FallbackLlmClientDecorator relies on
                            // pre-first-chunk failures propagating so it can fall back).
                            throw;

                        // Tool calls were already handed to the policy mid-stream (with parallel
                        // execution some may still be IN FLIGHT): close the turn so in-flight
                        // calls are drained, the consecutive-error counter records once and the
                        // turn signature is registered (echo guard, batch parity) before the
                        // failure surfaces. CancellationToken.None on purpose: finalization of
                        // already-started calls must not itself be cancelled - the per-call tasks
                        // already carry the request token, and any slot left unfinished collates
                        // as an explicit failed result inside the policy. CompleteStreamedTurnAsync
                        // self-bounds the drain by the per-call tool timeout, so passing None here
                        // still cannot hang finalization on a cancellation-ignoring tool.
                        if (streamedTurn != null)
                            await policy.CompleteStreamedTurnAsync(turn: streamedTurn,
                                cancellationToken: CancellationToken.None, executeDeferred: false);

                        _logger.LogWarning(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: Streaming transport failed after {streamedExecutedCallCount} tool call(s) " +
                            "started mid-stream; finalizing the partial turn instead of abandoning it " +
                            $"({ex.GetType().Name}: {ex.Message}).");

                        if (ex is OperationCanceledException)
                            // Consumer is gone; turn state is finalized, cancellation propagates as before.
                            throw;

                        // A partially-applied turn must surface as a graded failure WITH traces,
                        // not as a retryable transport exception a caller might blindly replay.
                        midStreamFailureMessage =
                            $"stream failed after {streamedExecutedCallCount} executed tool call(s): {ex.Message}";
                        // WHY: the category the transport named (a timeout, a rate limit) must reach the
                        // consumer: without it a turn the request deadline cut reads as "the assistant is
                        // unavailable". Replaying is still ruled out by the executed calls this chunk carries.
                        midStreamProviderFailure = ex as LlmClientException;
                        midStreamFailureCode = midStreamProviderFailure?.ErrorCode ?? LlmErrorCode.None;
                        break;
                    }

                    // WHY: OpenAI-compatible providers repeat the SERVED model on every chunk. Adopting it
                    // means usage/cost telemetry reports what actually answered - a router or a
                    // ServerManagedApi backend routinely picks a model the client never named.
                    if (!string.IsNullOrWhiteSpace(value: update.ModelId))
                        streamModel = ResolveModelName(providerReportedModel: update.ModelId);

                    if (IsGenerationProgressUpdate(update: update))
                    {
                        // WHY: backend liveness, not content: the model is still generating but said
                        // nothing displayable yet. Surfaced as an additive marker only - no Text, no
                        // ReasoningText, no visible-message boundary, no think-filter input - so empty
                        // role frames stay non-semantic and the caller's own cancellation still ends
                        // the request through the existing token checks.
                        yield return new LlmStreamChunk { GenerationInProgress = true };
                        continue;
                    }

                    if (MeaiOpenAiChatClient.TryReadToolCallComposing(update: update,
                            toolName: out string composingTool,
                            characters: out int composingCharacters))
                    {
                        // WHY with the liveness flag: a consumer that knows only "still generating" keeps
                        // waiting exactly as before; one that knows the composing fields can say what is
                        // being written and how much of it there is.
                        yield return new LlmStreamChunk
                        {
                            GenerationInProgress = true,
                            ComposingToolName = composingTool,
                            ComposingToolCharacters = composingCharacters
                        };
                        continue;
                    }

                    int nativeToolCountBeforeUpdate = nativeToolCalls.Count;
                    if (update.Contents != null)
                        foreach (MEAI.AIContent content in update.Contents)
                            if (content is MEAI.FunctionCallContent fcc)
                            {
                                // WHY: An unsolicited provider call cannot override the caller's execution prohibition.
                                if (request.EffectiveToolMode == LlmToolChoiceMode.None) continue;
                                nativeToolCalls.Add(item: fcc);
                                if (aiTools.Count > 0)
                                {
                                    streamedTurn ??= policy.BeginStreamedTurn();
                                    int eagerBefore = streamedTurn.EagerCallCount;
                                    await policy.ExecuteStreamedAsync(
                                        turn: streamedTurn, fc: fcc, chatOptions: chatOptions,
                                        cancellationToken: cancellationToken);
                                    streamedExecutedCallCount += streamedTurn.EagerCallCount - eagerBefore;
                                }
                                else
                                {
                                    // No AIFunction is bound for this role: the call cannot execute.
                                    // Trace it per-call (the session-start warning alone leaves these
                                    // invisible in ExecutedTraces / diagnostics dashboards).
                                    policy.RecordSyntheticTrace(toolName: fcc.Name ?? "", success: false,
                                        durationMs: 0d, source: "unbound-native",
                                        detail:
                                        "Native tool call arrived but no MEAI AIFunction is bound for this role; call not executed.");
                                }
                            }
                            else if (content is MEAI.TextReasoningContent reasoningContent &&
                                     !string.IsNullOrEmpty(value: reasoningContent.Text))
                            {
                                // WHY: Provider-side reasoning (delta.reasoning_content) surfaces on a
                                // dedicated chunk field so the UI can render a collapsible thinking
                                // section; it never joins Text, keeping the visible answer clean.
                                iterationReasoning.Append(value: reasoningContent.Text);
                                yield return new LlmStreamChunk { ReasoningText = reasoningContent.Text };
                            }
                            else if (content is MEAI.UsageContent usageContent && usageContent.Details != null)
                            {
                                // Providers report usage once per roundtrip (final SSE chunk with
                                // stream_options.include_usage); sum across roundtrips so a multi-tool
                                // turn reports the whole turn, not just the last roundtrip.
                                turnUsage = AccumulateTurnUsage(total: turnUsage, add: usageContent.Details);
                                lastRoundtripUsage = usageContent.Details;
                                policy.ObserveInteractiveInputUsage(usage: usageContent.Details);
                                // Surface cumulative usage immediately: RoutingLlmClient keeps the last
                                // usage-bearing chunk and publishes LlmUsageReported even when the turn
                                // is later cancelled or times out mid-roundtrip, so token diagnostics
                                // never show zero for a turn that already burned tokens.
                                LlmStreamChunk usageProgress = new() { Text = string.Empty };
                                ApplyStreamingUsageFields(chunk: usageProgress, usage: turnUsage, model: streamModel);
                                yield return usageProgress;
                            }

                    if (aiTools.Count > 0 &&
                        nativeToolCalls.Count > nativeToolCountBeforeUpdate &&
                        !emittedToolProgressTypingHint)
                    {
                        emittedToolProgressTypingHint = true;
                        yield return new LlmStreamChunk
                        {
                            BufferedStreamingNoToolBinding = true,
                            BufferedStreamingUseToolProgressHint = true
                        };
                    }

                    string raw = GetStreamingUpdateText(update: update);
                    if (string.IsNullOrEmpty(value: raw)) continue;

                    if (!string.IsNullOrEmpty(value: update.MessageId))
                    {
                        if (lastVisibleMessageId != null &&
                            !string.Equals(a: lastVisibleMessageId, b: update.MessageId,
                                comparisonType: StringComparison.Ordinal))
                            visibleMessageBoundaryPending |= emittedAnyVisibleText;

                        lastVisibleMessageId = update.MessageId;
                    }

                    rawIterationText.Append(value: raw);
                    string visible = thinkFilter.ProcessChunk(chunk: raw);
                    if (pendingInlineReasoning.Count > 0)
                    {
                        foreach (string inlineReasoning in pendingInlineReasoning)
                        {
                            iterationReasoning.Append(value: inlineReasoning);
                            yield return new LlmStreamChunk { ReasoningText = inlineReasoning };
                        }

                        pendingInlineReasoning.Clear();
                    }

                    if (string.IsNullOrEmpty(value: visible)) continue;

                    chunkCount++;
                    iterationVisible.Append(value: visible);
                    visibleChunks.Add(item: visible);
                    if (streamLiveVisibleText)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = visible });
                        streamedVisibleToConsumer = true;
                    }
                    else if (hybridToolJsonHold && !holdForModVerification)
                    {
                        foreach (LlmStreamChunk part in DrainHybridSafeSegments(full: iterationVisible.ToString()))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return part;
                        }
                    }
                }

                if (overflowToRecover != null)
                {
                    overflowRecoveries++;
                    int reported = AiOrchestrator.TryParseReportedContextTokens(overflowToRecover.Message,
                        overflowToRecover.ProviderErrorBody);
                    if (reported > 0)
                        loopCompaction.ContextWindowTokens = loopCompaction.ContextWindowTokens > 0
                            ? Math.Min(val1: loopCompaction.ContextWindowTokens, val2: reported)
                            : reported;

                    (ToolLoopCompaction.Outcome _, int recovered) = await ToolLoopCompaction.CompactIfDueAsync(
                        messages: chatMessages, loopStart: loopStart, options: loopCompaction,
                        chatOptions: iterationOptions, summarize: null, log: Log.Instance, roleId: roleId,
                        force: true, cancellationToken: cancellationToken);
                    if (recovered > 0)
                    {
                        policy.OnToolHistoryTrimmed(removedMessages: recovered);
                        toolIteration--;
                        continue;
                    }

                    if (policy.ExecutedTraces.Count == 0) throw overflowToRecover;
                    midStreamFailureMessage = overflowToRecover.Message;
                    midStreamFailureCode = overflowToRecover.ErrorCode;
                    midStreamProviderFailure = overflowToRecover;
                }

                if (midStreamFailureMessage != null)
                {
                    if (refusedToolDelivery && midStreamProviderFailure != null)
                    {
                        midStreamProviderFailure = policy.ClassifyToolResultRefusal(cause: midStreamProviderFailure);
                        midStreamFailureCode = midStreamProviderFailure.ErrorCode;
                    }

                    // Mirror the max-errors terminal chunk: the consumer gets a graded failure
                    // carrying every executed trace so the partial world mutation is visible and
                    // attributable instead of looking like a retryable transport error.
                    LlmStreamChunk streamFailChunk = new()
                    {
                        IsDone = true,
                        Error = midStreamFailureMessage,
                        ErrorCode = midStreamFailureCode,
                        HttpStatus = midStreamProviderFailure?.HttpStatus,
                        RetryAfterSeconds = midStreamProviderFailure?.RetryAfterSeconds,
                        ProviderErrorBody = midStreamProviderFailure?.ProviderErrorBody ?? "",
                        IsLocalEndpoint = midStreamProviderFailure?.IsLocalEndpoint == true,
                        ExecutedToolCalls = policy.ExecutedTraces.ToList()
                    };
                    ApplyStreamingUsageFields(chunk: streamFailChunk, usage: turnUsage, model: streamModel);
                    OverrideTerminalPromptTokensWithLastRoundtrip(chunk: streamFailChunk,
                        lastRoundtripUsage: lastRoundtripUsage);
                    yield return streamFailChunk;
                    yield break;
                }

                policy.RecordToolDelivery(messages: chatMessages, refused: false);
                cancellationToken.ThrowIfCancellationRequested();

                string tail = thinkFilter.Flush();
                if (pendingInlineReasoning.Count > 0)
                {
                    foreach (string inlineReasoning in pendingInlineReasoning)
                    {
                        iterationReasoning.Append(value: inlineReasoning);
                        yield return new LlmStreamChunk { ReasoningText = inlineReasoning };
                    }

                    pendingInlineReasoning.Clear();
                }

                if (!string.IsNullOrEmpty(value: tail))
                {
                    iterationVisible.Append(value: tail);
                    visibleChunks.Add(item: tail);
                    if (streamLiveVisibleText)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = tail });
                        streamedVisibleToConsumer = true;
                    }
                    else if (hybridToolJsonHold && !holdForModVerification)
                    {
                        foreach (LlmStreamChunk part in DrainHybridSafeSegments(full: iterationVisible.ToString()))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return part;
                        }
                    }
                }

                string visibleText = iterationVisible.ToString();
                // WHY: Same channel gate. This only produces a diagnostic, but on a native endpoint the
                // diagnostic would be a lie: JSON inside <think> there is the model reasoning about an
                // example, not a call we dropped.
                // WHY the roundtrip's reasoning too: the transport now splits inline think text off the visible
                // stream, so a call written inside <think> arrives as reasoning, not as raw text with tags.
                bool hiddenThinkToolCall = interpretProseAsToolCalls &&
                                           (ContainsCompleteThinkBlockToolCall(rawText: rawIterationText.ToString()) ||
                                            ContainsReasoningToolCall(reasoning: iterationReasoning.ToString()));
                if (string.IsNullOrWhiteSpace(value: visibleText) &&
                    nativeToolCalls.Count == 0 &&
                    !string.IsNullOrWhiteSpace(value: pendingFailedToolRetryInstruction) &&
                    emptyResponsesAfterToolFailure < Math.Max(val1: 1, val2: _settings.MaxToolCallRetries))
                {
                    emptyResponsesAfterToolFailure++;
                    chatMessages.Add(item: new MEAI.ChatMessage(
                        role: MEAI.ChatRole.User,
                        content: pendingFailedToolRetryInstruction));
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        "MeaiLlmClient: Streaming model returned an empty response after a failed tool call; " +
                        $"feeding explicit tool-error retry instruction ({emptyResponsesAfterToolFailure}/{Math.Max(val1: 1, val2: _settings.MaxToolCallRetries)}).");
                    continue;
                }

                // Empty response after a genuinely SUCCESSFUL tool call (not a failed one, handled above)
                // mid-task. Left alone this used to end the whole request immediately even when a generous
                // roundtrip budget (e.g. the G6 free-build's 1000-call cap, meant for a long iterative
                // session) had barely been used - the model did something, then trailed off. Nudge it to
                // continue or say it is finished, bounded the same way tool-error retries are. Gated on
                // anyToolCallSucceededInStream so a genuinely disengaged first response (no tool ever
                // attempted), or a batch that failed entirely, still falls through to the normal
                // empty-response path below instead of being nudged as if it were progress.
                if (string.IsNullOrWhiteSpace(value: visibleText) &&
                    nativeToolCalls.Count == 0 &&
                    anyToolCallSucceededInStream &&
                    emptyResponsesAfterToolSuccess < Math.Max(val1: 1, val2: _settings.MaxToolCallRetries))
                {
                    emptyResponsesAfterToolSuccess++;
                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                        content: ToolLoopFallbackPrompts.EmptyResponseNudge));
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        "MeaiLlmClient: Streaming model returned an empty response after a successful tool call; " +
                        $"nudging to continue ({emptyResponsesAfterToolSuccess}/{Math.Max(val1: 1, val2: _settings.MaxToolCallRetries)}).");
                    continue;
                }

                // === Path 1: Native tool calls from SSE delta.tool_calls ===
                if (nativeToolCalls.Count > 0 && aiTools.Count > 0)
                {
                    anyToolCallEmittedInStream = true;
                    if (!emittedToolProgressTypingHint)
                    {
                        emittedToolProgressTypingHint = true;
                        yield return new LlmStreamChunk
                        {
                            BufferedStreamingNoToolBinding = true,
                            BufferedStreamingUseToolProgressHint = true
                        };
                    }

                    if (_settings.LogMeaiToolCallingSteps)
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: Streaming detected {nativeToolCalls.Count} NATIVE tool call(s), executing...");

                    // Emit any visible text that preceded the tool calls (skip if already streamed token-by-token).
                    if (!streamedVisibleToConsumer && !string.IsNullOrWhiteSpace(value: visibleText))
                    {
                        string visibleProse = SanitizeAssistantVisibleText(
                            text: StripEmbeddedToolCallJsonForDisplay(assistantText: visibleText,
                                knownToolNames: declaredToolNames), request: request);
                        if (!string.IsNullOrWhiteSpace(value: visibleProse))
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = visibleProse });
                    }
                    else if (streamedVisibleToConsumer && hybridToolJsonHold &&
                             hybridRawExclusiveEndEmitted < visibleText.Length)
                    {
                        // The hybrid hold streamed only the safe prefix; whatever prose it was still
                        // holding when the native tool calls arrived must be flushed now or it is
                        // silently dropped for this roundtrip (mirrors the text-extraction path).
                        string heldSuffix = GetHybridUnemittedSuffix(visibleText: visibleText,
                            hybridRawExclusiveEndEmitted: hybridRawExclusiveEndEmitted,
                            knownToolNames: declaredToolNames);
                        if (!string.IsNullOrEmpty(value: heldSuffix))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = heldSuffix });
                        }
                    }

                    List<MEAI.AIContent> assistantContents = nativeToolCalls.Cast<MEAI.AIContent>().ToList();
                    if (!string.IsNullOrWhiteSpace(value: visibleText))
                        assistantContents.Add(item: new MEAI.TextContent(text: visibleText));

                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        contents: SmartToolCallingChatClient.WithRoundtripReasoning(contents: assistantContents,
                            reasoning: iterationReasoning.ToString())));

                    // Streamed turn: every call was executed or scheduled the moment it arrived —
                    // close the turn (drain any in-flight parallel calls, one consecutive-error
                    // record + echo signature, batch parity) and reuse its arrival-ordered
                    // results. Otherwise fall back to the classic end-of-stream batch.
                    policy.SetResultBatchAssistantMessages(messages: new[] { chatMessages[^1] });
                    ToolExecutionPolicy.BatchToolCallResult batch = streamedTurn != null
                        ? await policy.CompleteStreamedTurnAsync(turn: streamedTurn,
                            cancellationToken: cancellationToken)
                        : await policy.ExecuteBatchAsync(toolCalls: nativeToolCalls, chatOptions: chatOptions,
                            cancellationToken: cancellationToken);
                    if (_settings.LogMeaiToolCallingSteps)
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: native tool batch complete (streamed={streamedTurn != null}, anyFailed={batch.AnyFailed}, allFailed={batch.AllFailed}); continuing the turn");
                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: batch.Results));
                    // WHY: Streaming owns its own tool loop, so the native client's image lift never runs.
                    SmartToolCallingChatClient.LiftCameraImages(messages: chatMessages,
                        liftedCallIds: ref liftedCameraCallIds);
                    if (!batch.AllFailed) anyToolCallSucceededInStream = true;
                    yield return new LlmStreamChunk
                    {
                        EndsToolBatch = true, ExecutedToolCalls = policy.ExecutedTraces.ToList()
                    };

                    pendingFailedToolRetryInstruction = batch.AllFailed
                        ? BuildFailedToolRetryInstruction(traces: policy.ExecutedTraces)
                        : null;
                    if (!batch.AnyFailed) emptyResponsesAfterToolFailure = 0;

                    if (policy.IsMaxErrorsReached)
                    {
                        LlmStreamChunk errChunk = new()
                        {
                            IsDone = true,
                            Error = "max consecutive tool errors reached",
                            ExecutedToolCalls = policy.ExecutedTraces.ToList()
                        };
                        await foreach (LlmStreamChunk summaryChunk in RunFinalNoToolsSummaryTurnAsync(
                                           stopReason:
                                           "Streaming tool loop hit max consecutive tool errors (native path)",
                                           fallbackTerminal: errChunk, usageSoFar: turnUsage, model: streamModel))
                            yield return summaryChunk;

                        yield break;
                    }

                    if (policy.TurnEndingToolSucceeded)
                    {
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message: "MeaiLlmClient: Streaming turn closed by a turn-ending tool (native path); " +
                                     "the tool result is NOT sent back for another roundtrip.");
                        yield return BuildTurnEndedByToolChunk(
                            policy: policy, turnUsage: turnUsage, streamModel: streamModel,
                            lastRoundtripUsage: lastRoundtripUsage);
                        yield break;
                    }

                    continue;
                }

                // === Path 2: Text-based tool call extraction (primary for local models) ===
                // Run extraction whenever the *request* declared tools, not just when the
                // backend successfully bound AIFunctions. This way, a tool that was requested
                // but couldn't be bound (e.g., MemoryLlmTool with a null store) still has its
                // Resolve and cache required local values.
                if (interpretProseAsToolCalls && TryExtractToolCallsFromText(text: visibleText,
                        toolCalls: out List<MEAI.FunctionCallContent> toolCalls, cleanedText: out string cleanedText,
                        knownToolNames: declaredToolNames))
                {
                    if (aiTools.Count == 0)
                    {
                        // Tool was requested but no AIFunction is bound. Strip the JSON, warn,
                        // must not loop forever asking a model that has no tools to call them.
                        foreach (MEAI.FunctionCallContent fc in toolCalls)
                            policy.RecordSyntheticTrace(toolName: fc.Name ?? "", success: false, durationMs: 0d,
                                source: "missing");

                        _logger.LogWarning(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: Streaming saw {toolCalls.Count} text-shaped tool call(s) but no AIFunction is bound for this role. " +
                            "Stripping JSON and emitting cleaned text. Check tool registration / IAgentMemoryStore wiring.");

                        if (!string.IsNullOrWhiteSpace(value: cleanedText))
                        {
                            if (!streamedVisibleToConsumer)
                            {
                                yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = cleanedText });
                            }
                            else if (hybridToolJsonHold && hybridRawExclusiveEndEmitted > 0)
                            {
                                string suffix = GetHybridUnemittedSuffix(
                                    visibleText: visibleText,
                                    hybridRawExclusiveEndEmitted: hybridRawExclusiveEndEmitted,
                                    knownToolNames: declaredToolNames);
                                if (!string.IsNullOrEmpty(value: suffix))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = suffix });
                                }
                            }
                        }

                        LlmStreamChunk doneStrip = new()
                        {
                            IsDone = true,
                            Text = string.Empty,
                            ExecutedToolCalls = policy.ExecutedTraces.ToList()
                        };
                        ApplyStreamingUsageFields(chunk: doneStrip, usage: turnUsage, model: streamModel);
                        OverrideTerminalPromptTokensWithLastRoundtrip(chunk: doneStrip,
                            lastRoundtripUsage: lastRoundtripUsage);
                        yield return doneStrip;
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: Streaming completed (text-only, JSON stripped, length={cleanedText?.Length ?? 0})");
                        yield break;
                    }

                    anyToolCallEmittedInStream = true;
                    if (_settings.LogMeaiToolCallingSteps)
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            $"MeaiLlmClient: Streaming detected {toolCalls.Count} text-extracted tool call(s), executing...");

                    if (!streamedVisibleToConsumer && !string.IsNullOrWhiteSpace(value: cleanedText))
                    {
                        yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = cleanedText });
                    }
                    else if (streamedVisibleToConsumer && hybridToolJsonHold && hybridRawExclusiveEndEmitted > 0 &&
                             !string.IsNullOrWhiteSpace(value: cleanedText))
                    {
                        string suffix = GetHybridUnemittedSuffix(
                            visibleText: visibleText, hybridRawExclusiveEndEmitted: hybridRawExclusiveEndEmitted,
                            knownToolNames: declaredToolNames);
                        if (!string.IsNullOrEmpty(value: suffix))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = suffix });
                        }
                    }

                    List<MEAI.AIContent> assistantContents = toolCalls.Cast<MEAI.AIContent>().ToList();
                    if (!string.IsNullOrWhiteSpace(value: cleanedText))
                        assistantContents.Add(item: new MEAI.TextContent(text: cleanedText));

                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        contents: SmartToolCallingChatClient.WithRoundtripReasoning(contents: assistantContents,
                            reasoning: iterationReasoning.ToString())));

                    if (!emittedToolProgressTypingHint)
                    {
                        emittedToolProgressTypingHint = true;
                        yield return new LlmStreamChunk
                        {
                            BufferedStreamingNoToolBinding = true,
                            BufferedStreamingUseToolProgressHint = true
                        };
                    }

                    // Execute through shared policy (same as non-streaming)
                    policy.SetResultBatchAssistantMessages(messages: new[] { chatMessages[^1] });
                    ToolExecutionPolicy.BatchToolCallResult batch =
                        await policy.ExecuteBatchAsync(toolCalls: toolCalls, chatOptions: chatOptions,
                            cancellationToken: cancellationToken);
                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: batch.Results));
                    // WHY: Text-shaped camera calls need the same image feedback as native calls.
                    SmartToolCallingChatClient.LiftCameraImages(messages: chatMessages,
                        liftedCallIds: ref liftedCameraCallIds);

                    // WHY: mirror the native path's streamedExecutedCallCount bump for text-extracted tool
                    // calls too — these ran through ExecuteBatchAsync and may have mutated the world, so a
                    // later-roundtrip transport failure (line ~821) must finalize-and-report (graded
                    // failure WITH traces) instead of a bare throw that lets the fallback/retry decorators
                    // replay the original request and double-execute a side-effecting tool.
                    streamedExecutedCallCount += toolCalls.Count;
                    if (!batch.AllFailed) anyToolCallSucceededInStream = true;
                    yield return new LlmStreamChunk
                    {
                        EndsToolBatch = true, ExecutedToolCalls = policy.ExecutedTraces.ToList()
                    };

                    pendingFailedToolRetryInstruction = batch.AllFailed
                        ? BuildFailedToolRetryInstruction(traces: policy.ExecutedTraces)
                        : null;
                    if (!batch.AnyFailed) emptyResponsesAfterToolFailure = 0;

                    if (policy.IsMaxErrorsReached)
                    {
                        LlmStreamChunk errChunk2 = new()
                        {
                            IsDone = true,
                            Error = "max consecutive tool errors reached",
                            ExecutedToolCalls = policy.ExecutedTraces.ToList()
                        };
                        await foreach (LlmStreamChunk summaryChunk in RunFinalNoToolsSummaryTurnAsync(
                                           stopReason:
                                           "Streaming tool loop hit max consecutive tool errors (text-extraction path)",
                                           fallbackTerminal: errChunk2, usageSoFar: turnUsage, model: streamModel))
                            yield return summaryChunk;

                        yield break;
                    }

                    if (policy.TurnEndingToolSucceeded)
                    {
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            "MeaiLlmClient: Streaming turn closed by a turn-ending tool (text-extraction path); " +
                            "the tool result is NOT sent back for another roundtrip.");
                        yield return BuildTurnEndedByToolChunk(
                            policy: policy, turnUsage: turnUsage, streamModel: streamModel,
                            lastRoundtripUsage: lastRoundtripUsage);
                        yield break;
                    }

                    continue;
                }

                if (hiddenThinkToolCall)
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        "MeaiLlmClient: Streaming dropped a complete text-shaped tool call inside a <think> block. " +
                        "The hidden reasoning text was not streamed or executed; move tool-call JSON outside <think>.");

                // WHY: Same gate, and this one EXECUTES: it repairs a truncated JSON object out of the prose
                // and runs it as a tool call. On a native endpoint that is an example the tutor did not
                // finish typing, not a call - the most expensive possible way to be wrong about prose.
                if (interpretProseAsToolCalls && TryBuildMalformedTextToolCall(
                        text: visibleText,
                        requestedTools: invocationTools,
                        aiTools: aiTools,
                        toolCall: out MEAI.FunctionCallContent malformedToolCall,
                        cleanedText: out string malformedCleanedText,
                        reason: out string malformedReason,
                        forceMalformed: hybridToolJsonCandidateOverflow))
                {
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        $"MeaiLlmClient: Streaming held malformed/truncated text-shaped tool JSON ({malformedReason}); failing closed without emitting it as assistant text.");

                    if (!streamedVisibleToConsumer && !string.IsNullOrWhiteSpace(value: malformedCleanedText))
                    {
                        string sanitizedMalformedCleaned =
                            SanitizeAssistantVisibleText(text: malformedCleanedText, request: request);
                        if (!string.IsNullOrWhiteSpace(value: sanitizedMalformedCleaned))
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk
                                { Text = sanitizedMalformedCleaned });
                    }

                    if (aiTools.Count == 0)
                    {
                        policy.RecordSyntheticTrace(toolName: malformedToolCall.Name ?? "", success: false,
                            durationMs: 0d, source: "parse-error",
                            detail: "Text-shaped tool JSON was malformed/truncated and no AIFunction is bound.");
                        LlmStreamChunk doneParseStrip = new()
                        {
                            IsDone = true,
                            Text = string.Empty,
                            ExecutedToolCalls = policy.ExecutedTraces.ToList()
                        };
                        ApplyStreamingUsageFields(chunk: doneParseStrip, usage: turnUsage, model: streamModel);
                        OverrideTerminalPromptTokensWithLastRoundtrip(chunk: doneParseStrip,
                            lastRoundtripUsage: lastRoundtripUsage);
                        yield return doneParseStrip;
                        yield break;
                    }

                    anyToolCallEmittedInStream = true;
                    if (!emittedToolProgressTypingHint)
                    {
                        emittedToolProgressTypingHint = true;
                        yield return new LlmStreamChunk
                        {
                            BufferedStreamingNoToolBinding = true,
                            BufferedStreamingUseToolProgressHint = true
                        };
                    }

                    List<MEAI.FunctionCallContent> malformedCalls = new() { malformedToolCall };
                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        contents: SmartToolCallingChatClient.WithRoundtripReasoning(
                            contents: malformedCalls.Cast<MEAI.AIContent>().ToList(),
                            reasoning: iterationReasoning.ToString())));
                    policy.SetResultBatchAssistantMessages(messages: new[] { chatMessages[^1] });
                    ToolExecutionPolicy.BatchToolCallResult malformedBatch =
                        await policy.ExecuteBatchAsync(toolCalls: malformedCalls, chatOptions: chatOptions,
                            cancellationToken: cancellationToken);
                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool,
                        contents: malformedBatch.Results));
                    if (!malformedBatch.AllFailed) anyToolCallSucceededInStream = true;
                    yield return new LlmStreamChunk
                    {
                        EndsToolBatch = true, ExecutedToolCalls = policy.ExecutedTraces.ToList()
                    };

                    pendingFailedToolRetryInstruction = malformedBatch.AllFailed
                        ? BuildFailedToolRetryInstruction(traces: policy.ExecutedTraces)
                        : null;

                    if (policy.IsMaxErrorsReached)
                    {
                        LlmStreamChunk errChunk3 = new()
                        {
                            IsDone = true,
                            Error = "max consecutive tool errors reached",
                            ExecutedToolCalls = policy.ExecutedTraces.ToList()
                        };
                        await foreach (LlmStreamChunk summaryChunk in RunFinalNoToolsSummaryTurnAsync(
                                           stopReason:
                                           "Streaming tool loop hit max consecutive tool errors (malformed-tool-json path)",
                                           fallbackTerminal: errChunk3, usageSoFar: turnUsage, model: streamModel))
                            yield return summaryChunk;

                        yield break;
                    }

                    if (policy.TurnEndingToolSucceeded)
                    {
                        _logger.LogInfo(feature: GameLogFeature.Llm,
                            message:
                            "MeaiLlmClient: Streaming turn closed by a turn-ending tool (malformed-tool-json path); " +
                            "the tool result is NOT sent back for another roundtrip.");
                        yield return BuildTurnEndedByToolChunk(
                            policy: policy, turnUsage: turnUsage, streamModel: streamModel,
                            lastRoundtripUsage: lastRoundtripUsage);
                        yield break;
                    }

                    continue;
                }

                if (await policy.TryReadModErrorsAsync(cancellationToken: cancellationToken))
                {
                    if (policy.RetryModVerification()) continue;

                    visibleText = policy.UnstableModVerificationReply;
                    visibleChunks.Clear();
                    visibleChunks.Add(item: visibleText);
                }

                if (!streamedVisibleToConsumer)
                {
                    string sanitizedFull = SanitizeAssistantVisibleText(text: visibleText, request: request);
                    if (!string.Equals(a: visibleText, b: sanitizedFull, comparisonType: StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(value: sanitizedFull))
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = sanitizedFull });
                    }
                    else
                    {
                        foreach (string chunk in visibleChunks)
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = chunk });
                    }
                }
                else if (hybridToolJsonHold && hybridRawExclusiveEndEmitted < visibleText.Length)
                {
                    string rest = visibleText.Substring(startIndex: hybridRawExclusiveEndEmitted);
                    if (!string.IsNullOrEmpty(value: rest))
                    {
                        string restSan = SanitizeAssistantVisibleText(text: rest, request: request);
                        if (!string.IsNullOrEmpty(value: restSan))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return MarkVisibleChunk(visibleChunk: new LlmStreamChunk { Text = restSan });
                        }
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Reasoning-runaway rescue: a reasoning model can burn the ENTIRE output budget on
                // hidden thinking and end the roundtrip with zero visible text, zero tool calls and
                // finish_reason=length - the user would see "Could not get a response". Retry ONCE
                // with an explicit act-now nudge before surfacing the empty turn.
                if (request.EffectiveToolMode != LlmToolChoiceMode.None && !emittedAnyVisibleText &&
                    nativeToolCalls.Count == 0 &&
                    string.IsNullOrWhiteSpace(
                        value: SanitizeAssistantVisibleText(text: visibleText, request: request)) &&
                    !emptyResponseNudgeSent)
                {
                    emptyResponseNudgeSent = true;
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        "MeaiLlmClient: roundtrip produced no visible text and no tool calls (likely reasoning runaway consumed the output budget) - retrying once with an act-now nudge.");
                    chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                        content:
                        "Your previous response was empty - you likely spent the whole token budget on hidden reasoning. " +
                        "Act NOW: reply with the direct tool call or a short plain-text answer. Keep reasoning minimal."));
                    continue;
                }

                if (requiredToolMode && !anyToolCallEmittedInStream)
                {
                    int maxMissingRequiredToolResponses = Math.Max(val1: 1, val2: _settings.MaxToolCallRetries);
                    if (missingRequiredToolResponses < maxMissingRequiredToolResponses)
                    {
                        missingRequiredToolResponses++;
                        // WHY: the prose goes back as history so the correction reads in context. It is a
                        // contract violation, never a call: text that looks like a call is not parsed or
                        // executed here, only answered with the same instruction the non-streaming path uses.
                        if (!string.IsNullOrWhiteSpace(value: visibleText))
                            chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                                contents: SmartToolCallingChatClient.WithRoundtripReasoning(
                                    contents: new List<MEAI.AIContent> { new MEAI.TextContent(text: visibleText) },
                                    reasoning: iterationReasoning.ToString())));

                        chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                            content: BuildMissingRequiredToolInstruction(requiredToolName: requiredToolName)));
                        _logger.LogWarning(feature: GameLogFeature.Llm,
                            message: "MeaiLlmClient: Streaming roundtrip ended without the required tool call " +
                                     $"(text length={visibleText.Length}); retrying with a contract-violation instruction " +
                                     $"({missingRequiredToolResponses}/{maxMissingRequiredToolResponses}).");
                        continue;
                    }

                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message:
                        $"MeaiLlmClient: Streaming model never emitted the required tool call after {missingRequiredToolResponses} correction(s); " +
                        "failing the turn instead of reporting success.");
                    yield return BuildMissingRequiredToolChunk(
                        policy: policy, requiredToolName: requiredToolName, turnUsage: turnUsage,
                        streamModel: streamModel, lastRoundtripUsage: lastRoundtripUsage);
                    yield break;
                }

                if (request.Inbox?.HasDeliveryDue == true)
                {
                    // WHY one more round: the player wrote while the model was giving this answer. The answer is
                    // already on screen and stays in the history; the next request carries the line, and its reply
                    // streams as a new message of the same turn.
                    string answered = SanitizeAssistantVisibleText(text: visibleText, request: request);
                    if (!string.IsNullOrWhiteSpace(value: answered))
                        chatMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                            contents: SmartToolCallingChatClient.WithRoundtripReasoning(
                                contents: new List<MEAI.AIContent> { new MEAI.TextContent(text: answered) },
                                reasoning: iterationReasoning.ToString())));

                    _logger.LogInfo(feature: GameLogFeature.Llm,
                        message:
                        $"MeaiLlmClient: {request.Inbox.PendingCount} line(s) from the player arrived during the answer; " +
                        "running one more round so the model answers them.");
                    continue;
                }

                LlmStreamChunk terminal = new()
                {
                    IsDone = true,
                    Text = string.Empty,
                    ExecutedToolCalls = policy.ExecutedTraces.ToList()
                };
                ApplyStreamingUsageFields(chunk: terminal, usage: turnUsage, model: streamModel);
                OverrideTerminalPromptTokensWithLastRoundtrip(chunk: terminal, lastRoundtripUsage: lastRoundtripUsage);
                yield return terminal;
                string sanitizedForLog = SanitizeAssistantVisibleText(text: visibleText, request: request);
                int emittedLen = sanitizedForLog.Length;
                _logger.LogInfo(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: Streaming completed ({chunkCount} raw deltas, raw length={visibleText.Length}, sanitized length={emittedLen}, streamed live={streamedVisibleToConsumer})");
                yield break;
            }
        }

        private static string BuildFailedToolRetryInstruction(IReadOnlyList<LlmToolCallTrace> traces)
        {
            LlmToolCallTrace failed = default;
            bool found = false;
            if (traces != null)
                for (int i = traces.Count - 1; i >= 0; i--)
                    if (!traces[index: i].Success)
                    {
                        failed = traces[index: i];
                        found = true;
                        break;
                    }

            if (!found)
                return
                    "The previous tool call failed. Inspect the tool error, fix the arguments or code, and retry with a corrected tool call. Do not return an empty response.";

            string name = string.IsNullOrWhiteSpace(value: failed.Name) ? "tool" : failed.Name.Trim();
            string detail = ClipFailedToolDetail(toolName: name, detail: failed.Detail);
            return string.IsNullOrWhiteSpace(value: detail)
                ? $"The previous `{name}` tool call failed. Fix the arguments or code and retry with a corrected tool call. Do not return an empty response."
                : $"The previous `{name}` tool call failed with this error: {detail}. Fix the arguments or code and retry with a corrected tool call. Do not return an empty response.";
        }

        /// <summary>
        /// The failed tool's message for the retry instruction. A JSON <c>message</c>/<c>error</c> goes whole; plain
        /// text is clipped to 240 chars with <c>…[+N chars]</c> and the cut is logged with its numbers. Extraction is
        /// the orchestrator's, so both paths read a detail alike.
        /// </summary>
        internal static string ClipFailedToolDetail(string toolName, string detail)
        {
            string clipped = AiOrchestrator.ExtractToolTraceMessage(detail: detail, originalChars: out int total,
                droppedChars: out int dropped);
            if (dropped > 0)
                Log.Instance.Info(
                    message: $"[MeaiLlmClient] Failed tool '{toolName}' detail clipped in the retry instruction: " +
                             $"{total} chars total -> {total - dropped} kept, {dropped} dropped.",
                    tag: LogTag.Llm);

            return clipped;
        }

        /// <summary>
        /// Accumulates per-roundtrip provider usage into a whole-turn total so multi-roundtrip tool
        /// turns report the sum of every roundtrip instead of only the last one. Delegates to the
        /// shared <see cref="LlmUsageAccumulator"/> so the non-streaming loop
        /// (<see cref="SmartToolCallingChatClient"/>) sums with identical semantics.
        /// </summary>
        private static MEAI.UsageDetails AccumulateTurnUsage(MEAI.UsageDetails total, MEAI.UsageDetails add)
        {
            return LlmUsageAccumulator.Accumulate(total: total, add: add);
        }

        /// <summary>
        /// Non-streaming counterpart of <see cref="OverrideTerminalPromptTokensWithLastRoundtrip"/>:
        /// stamps every terminal <see cref="LlmCompletionResult"/> with the last roundtrip's prompt
        /// size, including paths whose response carries no usage object.
        /// </summary>
        private static void ApplyLastRoundtripPromptTokens(
            LlmCompletionResult result,
            MEAI.UsageDetails lastRoundtripUsage)
        {
            if (result == null) return;

            result.LastRoundtripPromptTokens = ToLastRoundtripPromptTokens(lastRoundtripUsage: lastRoundtripUsage);
        }

        /// <summary>
        /// Reads the calibration prompt size from the last roundtrip's usage, if reported.
        /// </summary>
        private static int? ToLastRoundtripPromptTokens(MEAI.UsageDetails lastRoundtripUsage)
        {
            if (!(lastRoundtripUsage?.InputTokenCount > 0)) return null;

            return (int)lastRoundtripUsage.InputTokenCount.Value;
        }

        /// <summary>
        /// Stamps the terminal chunk's <see cref="LlmStreamChunk.LastRoundtripPromptTokens"/> from the
        /// final roundtrip's usage. PromptTokens stays the whole-turn CUMULATIVE sum so
        /// Prompt + Completion == Total holds for every LlmUsageReported consumer; the prompt-size
        /// calibration (AiOrchestrator) reads this dedicated field instead. Zero/absent input counts
        /// are ignored so a zero-emitting provider cannot pollute the calibration channel.
        /// </summary>
        private static void OverrideTerminalPromptTokensWithLastRoundtrip(
            LlmStreamChunk chunk, MEAI.UsageDetails? lastRoundtripUsage)
        {
            if (chunk == null || lastRoundtripUsage == null || !(lastRoundtripUsage.InputTokenCount > 0)) return;

            chunk.LastRoundtripPromptTokens = ClampTokenCount(value: lastRoundtripUsage.InputTokenCount.Value);
        }

        /// <summary>
        /// Terminal chunk for a turn a tool declaring <see cref="ILlmTool.EndsTurn"/> closed after a
        /// SUCCESSFUL call. Carries the executed-call traces and the usage fields exactly like every other
        /// clean end of the streaming loop: a terminal chunk without them makes the turn read as
        /// zero-token and tool-less to the orchestrator's accounting, and a turn that produced no visible
        /// prose loses the very traces the tool-only completion line is synthesized from.
        /// </summary>
        private static LlmStreamChunk BuildTurnEndedByToolChunk(
            ToolExecutionPolicy policy,
            MEAI.UsageDetails turnUsage,
            string streamModel,
            MEAI.UsageDetails lastRoundtripUsage)
        {
            LlmStreamChunk chunk = new()
            {
                IsDone = true,
                Text = string.Empty,
                FinalAssistantContent = string.Empty,
                ExecutedToolCalls = policy.ExecutedTraces.ToList()
            };
            ApplyStreamingUsageFields(chunk: chunk, usage: turnUsage, model: streamModel);
            OverrideTerminalPromptTokensWithLastRoundtrip(chunk: chunk, lastRoundtripUsage: lastRoundtripUsage);
            return chunk;
        }

        /// <summary>
        /// Correction fed back when a forced roundtrip ended without a tool call; same wording as the
        /// non-streaming <see cref="SmartToolCallingChatClient"/> so both paths teach the model one rule.
        /// </summary>
        private static string BuildMissingRequiredToolInstruction(string? requiredToolName)
        {
            string target = string.IsNullOrWhiteSpace(value: requiredToolName)
                ? "one of the available tools"
                : $"the '{requiredToolName}' tool";
            return "Tool-call contract violation: call " + target +
                   " now with valid arguments. Do not answer with plain text.";
        }

        /// <summary>
        /// Terminal chunk for a required-tool turn that ended without the call. The caller asked for a
        /// guaranteed action, so the turn fails explicitly instead of completing as a text answer;
        /// <see cref="LlmErrorCode.EmptyResponse"/> because nothing usable was produced and the retry
        /// decorators already treat that code as a bounded, pre-commit-only replay.
        /// </summary>
        private static LlmStreamChunk BuildMissingRequiredToolChunk(
            ToolExecutionPolicy policy,
            string? requiredToolName,
            MEAI.UsageDetails? turnUsage,
            string streamModel,
            MEAI.UsageDetails? lastRoundtripUsage)
        {
            string target = string.IsNullOrWhiteSpace(value: requiredToolName)
                ? "a required tool"
                : $"required tool '{requiredToolName}'";
            LlmStreamChunk chunk = new()
            {
                IsDone = true,
                Text = string.Empty,
                Error = "Required tool call missing: " + target + ".",
                ErrorCode = LlmErrorCode.EmptyResponse,
                ExecutedToolCalls = policy.ExecutedTraces.ToList()
            };
            ApplyStreamingUsageFields(chunk: chunk, usage: turnUsage, model: streamModel);
            OverrideTerminalPromptTokensWithLastRoundtrip(chunk: chunk, lastRoundtripUsage: lastRoundtripUsage);
            return chunk;
        }

        private static int? ExtractReasoningTokens(MEAI.AdditionalPropertiesDictionary<long>? counts)
        {
            return CoreAI.Diagnostics.LlmUsageCountKeys.ReasoningTokens(counts: counts);
        }

        private static void ApplyStreamingUsageFields(LlmStreamChunk chunk, MEAI.UsageDetails? usage, string model)
        {
            if (chunk == null || usage == null) return;

            chunk.PromptTokens = (int)(usage.InputTokenCount ?? 0);
            chunk.CompletionTokens = (int)(usage.OutputTokenCount ?? 0);
            chunk.TotalTokens = (int)(usage.TotalTokenCount ?? 0);
            chunk.ReasoningTokens = ExtractReasoningTokens(counts: usage.AdditionalCounts);
            (chunk.CacheReadTokens, chunk.CacheWriteTokens) =
                ExtractCacheTokenCounts(additionalCounts: usage.AdditionalCounts);
            if (!string.IsNullOrEmpty(value: model)) chunk.Model = model;
        }

        /// <summary>
        /// Prompt-cache reads and writes, from the one place they travel: <c>AdditionalCounts</c>.
        /// </summary>
        /// <remarks>
        /// WHY not <c>UsageDetails.CachedInputTokenCount</c>: that property arrives only in
        /// Microsoft.Extensions.AI 10.x, and the framework must compile against the consumer's floor of
        /// 9.10.2 (Unity 6 forces its own System.Text.Json 8.0.0.0, so the consumer cannot move up).
        /// Cache WRITES have no typed field in any MEAI version anyway — Anthropic-style
        /// <c>cache_creation_*</c> counters exist only as vendor keys — so a typed read would have
        /// covered half the question and left this reader in place regardless. One reader, one carrier.
        /// <para>
        /// Every matching key is SUMMED. Providers name cache counters in one dialect at a time
        /// (OpenAI/OpenRouter <c>prompt_tokens_details.cached_tokens</c>, DeepSeek
        /// <c>prompt_cache_hit_tokens</c>, Anthropic-style <c>cache_read_input_tokens</c>), so summing
        /// is right for a single response. A provider that reported the SAME number under two names
        /// would be counted twice — if one ever shows up, fix it by naming that provider's dialect, not
        /// by adding a second precedence path here.
        /// </para>
        /// </remarks>
        internal static (int CacheReadTokens, int CacheWriteTokens) ExtractCacheTokenCounts(
            MEAI.AdditionalPropertiesDictionary<long>? additionalCounts)
        {
            return CoreAI.Diagnostics.LlmUsageCountKeys.CacheTokens(counts: additionalCounts);
        }

        private static int ClampTokenCount(long value)
        {
            if (value <= 0) return 0;

            return value > int.MaxValue ? int.MaxValue : (int)value;
        }

        /// <summary>
        /// Concatenates every <see cref="MEAI.TextReasoningContent"/> the provider surfaced on the
        /// response (DeepSeek/Qwen <c>reasoning_content</c> and stripped inline <c>&lt;think&gt;</c>
        /// blocks) so <see cref="LlmCompletionResult.ReasoningContent"/> can feed a UI thinking section.
        /// <para>
        /// WHY hand-written: MEAI's own joins sit on the wrong side of this split. <c>ChatMessage.Text</c>
        /// and <c>ChatResponse.Text</c> deliberately EXCLUDE reasoning (<c>TextReasoningContent</c> does
        /// not derive from <c>TextContent</c>) — which is exactly what keeps the visible answer clean —
        /// and <c>AIContentExtensions.ConcatText</c>, the only join taking arbitrary content, is internal
        /// to the assembly in 9.10.2. No public MEAI call returns the reasoning parts on their own.
        /// </para>
        /// </summary>
        private static string ConcatenateAssistantReasoningText(MEAI.ChatResponse response)
        {
            if (response?.Messages == null || response.Messages.Count == 0) return string.Empty;

            System.Text.StringBuilder sb = new();
            foreach (MEAI.ChatMessage message in response.Messages)
            {
                if (message?.Contents == null) continue;

                foreach (MEAI.AIContent content in message.Contents)
                    if (content is MEAI.TextReasoningContent reasoning &&
                        !string.IsNullOrEmpty(value: reasoning.Text))
                        sb.Append(value: reasoning.Text);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Visible prose of one streaming update. The concatenation itself is
        /// <see cref="MEAI.ChatResponseUpdate.Text"/> — it already joins every
        /// <see cref="MEAI.TextContent"/> of the update and excludes
        /// <see cref="MEAI.TextReasoningContent"/>, which does not derive from it. All this adds is the
        /// role gate: a tool or usage update carries no text the learner may see.
        /// </summary>
        private static string GetStreamingUpdateText(MEAI.ChatResponseUpdate update)
        {
            if (update.Role.HasValue && update.Role.Value != MEAI.ChatRole.Assistant) return string.Empty;

            return update.Text;
        }

        /// <summary>
        /// True when the update is a backend generation-liveness signal
        /// (<see cref="MeaiOpenAiChatClient.GenerationProgressMetadataKey"/>): whitelisted phase only,
        /// read back from the MEAI update metadata the transport stamped it with.
        /// </summary>
        private static bool IsGenerationProgressUpdate(MEAI.ChatResponseUpdate update)
        {
            if (update?.AdditionalProperties == null) return false;

            if (!update.AdditionalProperties.TryGetValue<string>(
                    key: MeaiOpenAiChatClient.GenerationProgressMetadataKey, value: out string marker))
                return false;

            return string.Equals(a: marker?.Trim(), b: MeaiOpenAiChatClient.GenerationProgressPhaseProcessing,
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether this endpoint's answers may be read as tool calls at all: only where a call CAN be
        /// written as prose — no native tool channel — or where the host explicitly opted in for an
        /// endpoint that advertises one and then answers with JSON in the text.
        /// </summary>
        private bool InterpretsProseAsToolCalls(LlmCompletionRequest request)
        {
            return LlmToolChannelPolicy.InterpretsProse(
                supportsNativeToolCalling: SupportsNativeToolCalling,
                explicitNativeFallback: request?.AllowTextShapedToolCallsOnNativeEndpoint,
                toolMode: request?.EffectiveToolMode ?? LlmToolChoiceMode.Auto);
        }

        private string SanitizeAssistantVisibleText(string text, LlmCompletionRequest request)
        {
            if (string.IsNullOrEmpty(value: text)) return text;

            string stripped =
                LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: text, systemPrompt: request.SystemPrompt);
            if (!string.Equals(a: text, b: stripped, comparisonType: StringComparison.Ordinal))
                _logger.LogWarning(feature: GameLogFeature.Llm,
                    message:
                    $"MeaiLlmClient: Removed leading system-prompt echo from assistant text ({text.Length} -> {stripped.Length} chars).");

            return stripped;
        }

        internal static int ResolveStreamingMaxToolRoundtrips(int? requestMaxToolCallRoundtrips,
            ICoreAISettings settings)
        {
            return requestMaxToolCallRoundtrips ?? settings.MaxToolCallRoundtrips;
        }

        /// <summary>True when reasoning text (a provider channel or split think text) holds a complete tool-call JSON.</summary>
        internal static bool ContainsReasoningToolCall(string reasoning)
        {
            return !string.IsNullOrWhiteSpace(value: reasoning) &&
                   FindToolCallJsonSpans(text: StripCodeBlocks(text: reasoning)).Count > 0;
        }

        internal static bool ContainsCompleteThinkBlockToolCall(string rawText)
        {
            if (string.IsNullOrWhiteSpace(value: rawText)) return false;

            foreach (Match match in Regex.Matches(input: rawText, pattern: @"<think\b[^>]*>([\s\S]*?)</think>",
                         options: RegexOptions.IgnoreCase))
            {
                string hidden = match.Groups.Count > 1 ? match.Groups[groupnum: 1].Value : string.Empty;
                if (string.IsNullOrWhiteSpace(value: hidden)) continue;

                if (FindToolCallJsonSpans(text: StripCodeBlocks(text: hidden)).Count > 0) return true;
            }

            return false;
        }

        internal static bool TryBuildMalformedTextToolCall(
            string text,
            IReadOnlyList<ILlmTool> requestedTools,
            IReadOnlyList<MEAI.AIFunction> aiTools,
            out MEAI.FunctionCallContent toolCall,
            out string cleanedText,
            out string reason,
            bool forceMalformed = false)
        {
            toolCall = null;
            cleanedText = text ?? string.Empty;
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(value: text)) return false;

            string search = StripCodeBlocks(text: text);
            int incompleteStart = GetFirstIncompleteBraceStart(search: search);
            if (incompleteStart >= 0 && incompleteStart < search.Length)
            {
                string candidate = text.Substring(startIndex: incompleteStart);
                if (forceMalformed || LooksLikeJsonObjectPrefix(candidate: candidate))
                {
                    string name = ResolveMalformedToolName(candidate: candidate, requestedTools: requestedTools,
                        aiTools: aiTools);
                    toolCall = CreateMalformedToolCall(name: name, raw: candidate);
                    cleanedText = text.Substring(startIndex: 0, length: incompleteStart).TrimEnd();
                    reason = forceMalformed
                        ? "candidate-too-large"
                        : "incomplete-json-object";
                    return true;
                }
            }

            foreach (JsonSpan span in FindBalancedObjectSpans(text: search))
            {
                if (span.Start >= text.Length || span.Start + span.Length > text.Length) continue;

                string candidate = text.Substring(startIndex: span.Start, length: span.Length);
                if (!LooksLikeToolCallObject(candidate: candidate)) continue;

                if (TryParseToolCallJson(candidate: candidate)) continue;

                string name = ResolveMalformedToolName(candidate: candidate, requestedTools: requestedTools,
                    aiTools: aiTools);
                toolCall = CreateMalformedToolCall(name: name, raw: candidate);
                cleanedText = (text.Substring(startIndex: 0, length: span.Start) +
                               text.Substring(startIndex: span.Start + span.Length)).Trim();
                reason = "malformed-tool-json";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Pattern-aware tool call extraction from text. Delegates to the portable
        /// <see cref="LlmToolCallTextExtractor"/> so both layers share one parser: exact call shape
        /// (top-level <c>"name"</c> string plus <c>"arguments"</c> object / <c>"arguments_json"</c>
        /// string), backtick/quote-cited spans and fenced ``` blocks skipped, and pseudo-syntax
        /// memory writes (e.g. Qwen: <c>Action=write content="..."</c>) picked up as fallback.
        /// <para>
        /// WHY MEAI does not replace this: MEAI reads calls off the native tool channel only. An
        /// endpoint without that channel (llama.cpp behind LLMUnity, some local proxies) can express a
        /// call ONLY by writing JSON into the reply text, so this is its single path to a tool. Deleting
        /// it does not raise an error anywhere — every tool on those endpoints simply stops running,
        /// silently. The gate that keeps it off native endpoints is
        /// <see cref="InterpretsProseAsToolCalls"/>, not the absence of this parser.
        /// </para>
        /// </summary>
        internal static bool TryExtractToolCallsFromText(
            string text,
            out List<MEAI.FunctionCallContent> toolCalls,
            out string cleanedText,
            IReadOnlyCollection<string> knownToolNames = null)
        {
            // WHY: delegates to the hardened portable extractor instead of a local parser so
            // cited schema examples never execute and the guards aren't duplicated.
            return TryPortableToolExtract(text: text, toolCalls: out toolCalls, cleanedText: out cleanedText,
                knownToolNames: knownToolNames);
        }

        /// <summary>
        /// Delegates to <see cref="LlmToolCallTextExtractor"/> for parity with <see cref="SmartToolCallingChatClient"/>
        /// and picks up pseudo-syntax memory writes (Qwen / llama.cpp) when brace-count JSON extraction finds nothing.
        /// </summary>
        private static bool TryPortableToolExtract(
            string text,
            out List<MEAI.FunctionCallContent> toolCalls,
            out string cleanedText,
            IReadOnlyCollection<string> knownToolNames)
        {
            toolCalls = new List<MEAI.FunctionCallContent>();
            cleanedText = text ?? string.Empty;
            if (!LlmToolCallTextExtractor.TryExtract(text: text, knownToolNames: knownToolNames,
                    matches: out List<LlmToolCallTextExtractor.Match> matches,
                    cleanedText: out cleanedText))
                return false;

            foreach (LlmToolCallTextExtractor.Match m in matches)
                try
                {
                    Dictionary<string, object?> arguments =
                        JsonConvert.DeserializeObject<Dictionary<string, object?>>(value: m.ArgumentsJson,
                            settings: ToolExecutionPolicy.RawArgumentJsonSettings(name: m.Name))
                        ?? new Dictionary<string, object?>();

                    // Normalize JObject/JArray values to strings for MEAI compatibility.
                    NormalizeJTokenValues(arguments: arguments);

                    string callId = $"stream_call_{m.Name}_{Guid.NewGuid():N}";
                    toolCalls.Add(
                        item: new MEAI.FunctionCallContent(callId: callId, name: m.Name, arguments: arguments));
                }
                catch
                {
                }

            return toolCalls.Count > 0;
        }

        /// <summary>
        /// Strips embedded tool-call JSON (<c>name</c> + <c>arguments</c>) from assistant text for chat UI.
        /// Used when the orchestrator could not separate tool JSON from prose in the streaming path
        /// (same rules as <see cref="TryExtractToolCallsFromText"/>; does not execute tools).
        /// </summary>
        public static string StripEmbeddedToolCallJsonForDisplay(string assistantText,
            IReadOnlyCollection<string> knownToolNames = null)
        {
            if (string.IsNullOrWhiteSpace(value: assistantText)) return assistantText ?? string.Empty;

            return TryExtractToolCallsFromText(text: assistantText, toolCalls: out _, cleanedText: out string cleaned,
                knownToolNames: knownToolNames)
                ? cleaned
                : assistantText;
        }

        /// <summary>Removes fenced code blocks (```...```) from text to prevent false positive tool call detection.</summary>
        internal static string StripCodeBlocks(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return text;

            // Replace ```...``` blocks with whitespace of the same length to preserve positions
            return Regex.Replace(input: text, pattern: @"```[\s\S]*?```", m => new string(c: ' ', count: m.Length));
        }

        /// <summary>Checks if a JSON string has the exact tool-call shape (top-level "name" string plus "arguments" object or "arguments_json" string).</summary>
        internal static bool IsValidToolCallJson(string json)
        {
            // WHY: Shared with the portable extractor so the hybrid-hold span detection and the
            // execution path agree on what counts as a tool call (substring hits alone treated
            // quoted schema examples as commands).
            return LlmToolCallTextExtractor.LooksLikeToolCallJson(json: json);
        }

        /// <summary>
        /// Converts any <see cref="JObject"/>/<see cref="JArray"/> values in the dictionary to
        /// their JSON string representation. MEAI's <c>AIFunctionFactory</c> cannot convert
        /// nested Newtonsoft tokens directly.
        /// </summary>
        private static void NormalizeJTokenValues<T>(Dictionary<string, T> arguments)
        {
            if (arguments == null) return;

            List<string> keys = new(collection: arguments.Keys);
            foreach (string key in keys)
            {
                object val = arguments[key: key];
                if (val is JObject jo)
                    arguments[key: key] = (T)(object)jo.ToString(formatting: Formatting.None);
                else if (val is JArray ja) arguments[key: key] = (T)(object)ja.ToString(formatting: Formatting.None);
            }
        }

        /// <summary>
        /// Find balanced JSON object spans in text that look like tool calls.
        /// Uses brace-counting to find balanced {} regions, then validates structure.
        /// </summary>
        internal static List<JsonSpan> FindToolCallJsonSpans(string text)
        {
            List<JsonSpan> spans = new();
            if (string.IsNullOrEmpty(value: text)) return spans;

            int i = 0;
            while (i < text.Length)
            {
                int braceStart = text.IndexOf(value: '{', startIndex: i);
                if (braceStart < 0) break;

                // Try to find matching closing brace
                int depth = 0;
                bool inString = false;
                bool escaped = false;
                int j = braceStart;

                for (; j < text.Length; j++)
                {
                    char c = text[index: j];

                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }

                    if (c == '\\' && inString)
                    {
                        escaped = true;
                        continue;
                    }

                    if (c == '"')
                    {
                        inString = !inString;
                        continue;
                    }

                    if (inString) continue;

                    if (c == '{')
                    {
                        depth++;
                    }
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            string candidate = text.Substring(startIndex: braceStart, length: j - braceStart + 1);
                            if (IsValidToolCallJson(json: candidate))
                                spans.Add(item: new JsonSpan { Start = braceStart, Length = j - braceStart + 1 });

                            break;
                        }
                    }
                }

                i = depth == 0 && j < text.Length ? j + 1 : braceStart + 1;
            }

            return spans;
        }

        private static List<JsonSpan> FindBalancedObjectSpans(string text)
        {
            List<JsonSpan> spans = new();
            if (string.IsNullOrEmpty(value: text)) return spans;

            int i = 0;
            while (i < text.Length)
            {
                int braceStart = text.IndexOf(value: '{', startIndex: i);
                if (braceStart < 0) break;

                int depth = 0;
                bool inString = false;
                bool escaped = false;
                int j = braceStart;

                for (; j < text.Length; j++)
                {
                    char c = text[index: j];
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }

                    if (c == '\\' && inString)
                    {
                        escaped = true;
                        continue;
                    }

                    if (c == '"')
                    {
                        inString = !inString;
                        continue;
                    }

                    if (inString) continue;

                    if (c == '{')
                    {
                        depth++;
                    }
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            spans.Add(item: new JsonSpan { Start = braceStart, Length = j - braceStart + 1 });
                            break;
                        }
                    }
                }

                i = depth == 0 && j < text.Length ? j + 1 : braceStart + 1;
            }

            return spans;
        }

        /// <summary>Matches a candidate whose first key's value opens ANOTHER container; see <see cref="LooksLikeJsonObjectPrefix"/>.</summary>
        private static readonly Regex NestedContainerPrefixPattern =
            new(pattern: @"^\{\s*""[^""]+""\s*:\s*[\{\[]", options: RegexOptions.Compiled);

        /// <summary>
        /// WHY: a truncated object is held only while it might still grow into a tool call. Requiring the
        /// literal <c>"name"</c>/<c>"arguments"</c>/<c>"arguments_json"</c> keys (rather than any quoted
        /// key at all) keeps an unrelated JSON example a teacher is typing — e.g. <c>{"key": value</c> with
        /// no tool-call shape — from being misread as a malformed call and swallowed at turn end.
        /// <para>
        /// A second, narrower branch (<see cref="NestedContainerPrefixPattern"/>) also holds a candidate
        /// whose first key's value opens ANOTHER container (<c>{"function": {</c>, <c>{"call": [</c>) even
        /// before <c>name</c>/<c>arguments</c> has appeared: some providers wrap the call one level deeper
        /// (<c>{"function":{"name":...,"arguments":...}}</c>), and truncation can cut the stream off before
        /// that inner key is visible at all. The branch is deliberately narrower than "any quoted key"
        /// (which used to swallow the <c>{"key": value</c> example above): it requires the value to itself
        /// start a container, not just any value, so a scalar-valued key never qualifies.
        /// </para>
        /// </summary>
        private static bool LooksLikeJsonObjectPrefix(string candidate)
        {
            string trimmed = candidate?.TrimStart() ?? string.Empty;
            if (!trimmed.StartsWith(value: "{", comparisonType: StringComparison.Ordinal)) return false;

            return trimmed.Contains(value: "\"name\"", comparisonType: StringComparison.Ordinal) ||
                   trimmed.Contains(value: "\"arguments\"", comparisonType: StringComparison.Ordinal) ||
                   trimmed.Contains(value: "\"arguments_json\"", comparisonType: StringComparison.Ordinal) ||
                   NestedContainerPrefixPattern.IsMatch(input: trimmed);
        }

        private static bool LooksLikeToolCallObject(string candidate)
        {
            return !string.IsNullOrWhiteSpace(value: candidate) &&
                   candidate.Contains(value: "\"name\"", comparisonType: StringComparison.Ordinal) &&
                   (candidate.Contains(value: "\"arguments\"", comparisonType: StringComparison.Ordinal) ||
                    candidate.Contains(value: "\"arguments_json\"", comparisonType: StringComparison.Ordinal));
        }

        private static bool TryParseToolCallJson(string candidate)
        {
            try
            {
                JObject json = JObject.Parse(json: candidate);
                string functionName = json[propertyName: "name"]?.ToString()?.Trim();
                JToken argsToken = json[propertyName: "arguments"] ?? json[propertyName: "arguments_json"];
                if (string.IsNullOrWhiteSpace(value: functionName) || argsToken == null) return false;

                string argsStr = argsToken.Type == JTokenType.String
                    ? argsToken.ToString()
                    : argsToken.ToString(formatting: Formatting.None);

                return JsonConvert.DeserializeObject<Dictionary<string, object?>>(value: argsStr) != null;
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveMalformedToolName(
            string candidate,
            IReadOnlyList<ILlmTool> requestedTools,
            IReadOnlyList<MEAI.AIFunction> aiTools)
        {
            Match match = Regex.Match(input: candidate ?? string.Empty, pattern: @"""name""\s*:\s*""([^""]+)""");
            if (match.Success && !string.IsNullOrWhiteSpace(value: match.Groups[groupnum: 1].Value))
                return match.Groups[groupnum: 1].Value.Trim();

            string boundName = aiTools?.FirstOrDefault()?.Name;
            if (!string.IsNullOrWhiteSpace(value: boundName)) return boundName;

            string requestedName = requestedTools?.FirstOrDefault()?.Name;
            return string.IsNullOrWhiteSpace(value: requestedName)
                ? "tool_call_parse_error"
                : requestedName;
        }

        private static MEAI.FunctionCallContent CreateMalformedToolCall(string name, string raw)
        {
            Dictionary<string, object?> arguments = new()
            {
                { ToolCallArgumentMarkers.RawArgumentsKey, raw ?? string.Empty },
                { ToolCallArgumentMarkers.ParseErrorKey, true }
            };
            return new MEAI.FunctionCallContent(callId: $"stream_parse_error_{Guid.NewGuid():N}", name: name,
                arguments: arguments);
        }

        /// <summary>
        /// On-the-fly hybrid hold: prose in <paramref name="visibleText"/> up to
        /// <paramref name="hybridRawExclusiveEndEmitted"/> has already been streamed live (with any tool-call
        /// JSON in that region hidden). After the turn ends and tool calls are extracted, the only prose that
        /// still needs to be emitted is the JSON-stripped remainder of the held tail
        /// (<c>visibleText[hybridRawExclusiveEndEmitted..]</c>). This returns that suffix, or <c>null</c> when
        /// the held tail was only tool-call JSON / whitespace.
        /// </summary>
        internal static string? GetHybridUnemittedSuffix(string visibleText, int hybridRawExclusiveEndEmitted,
            IReadOnlyCollection<string> knownToolNames = null)
        {
            if (string.IsNullOrEmpty(value: visibleText) || hybridRawExclusiveEndEmitted >= visibleText.Length)
                return null;

            int from = Math.Max(val1: 0, val2: hybridRawExclusiveEndEmitted);
            string heldTail = visibleText.Substring(startIndex: from);
            if (string.IsNullOrWhiteSpace(value: heldTail)) return null;

            // Strip any tool-call JSON that lived in the held tail so only prose remains.
            string strippedTail = TryExtractToolCallsFromText(text: heldTail, toolCalls: out _,
                cleanedText: out string cleanedTail, knownToolNames: knownToolNames)
                ? cleanedTail
                : heldTail;

            return string.IsNullOrEmpty(value: strippedTail) ? null : strippedTail;
        }

        /// <summary>
        /// One contiguous range of <c>text</c> that is safe to stream live in hybrid tool-json hold:
        /// either prose (outside any tool-call JSON) or skipped tool-call JSON that must be hidden.
        /// </summary>
        internal readonly struct HybridProseSegment
        {
            public HybridProseSegment(int start, int length, bool isToolJson)
            {
                Start = start;
                Length = length;
                IsToolJson = isToolJson;
            }

            /// <summary>Inclusive start index into the source text.</summary>
            public int Start { get; }

            /// <summary>Length of the segment in characters.</summary>
            public int Length { get; }

            /// <summary>When <c>true</c> this span is a complete text-shaped tool-call JSON object to hide (never emit).</summary>
            public bool IsToolJson { get; }
        }

        /// <summary>
        /// Hybrid tool-json hold, Kilo/Cline-style: instead of holding everything from the first <c>{</c>
        /// to the end of the turn, this walks <paramref name="text"/> and returns the ranges that can be
        /// resolved <em>now</em> — prose ranges (safe to stream as visible tokens) and completed text-shaped
        /// tool-call JSON spans (hidden) — up to <paramref name="exclusiveSafeEnd"/>. Everything at or after
        /// <paramref name="exclusiveSafeEnd"/> is an <em>incomplete</em> object that may still become a tool
        /// call and must stay held until it closes or the turn ends.
        /// <para>
        /// This is what keeps prose streaming live <em>after</em> a tool call: once a text-shaped tool JSON
        /// closes, the prose that follows it is immediately a safe prose segment again.
        /// </para>
        /// Indices align with <paramref name="text"/> because <see cref="StripCodeBlocks"/> preserves length.
        /// </summary>
        internal static List<HybridProseSegment> GetHybridSafeSegments(string text, out int exclusiveSafeEnd,
            IReadOnlyCollection<string> knownToolNames = null)
        {
            List<HybridProseSegment> segments = new();
            exclusiveSafeEnd = 0;
            if (string.IsNullOrEmpty(value: text)) return segments;

            string search = StripCodeBlocks(text: text);

            // Hold boundary = start of the first STILL-INCOMPLETE (unclosed) brace that could grow into a
            // tool call. Completed tool-call JSON spans do NOT lower this boundary - they are hidden in
            // place so prose after their closing `}` keeps streaming live.
            int holdBoundary = GetFirstIncompleteBraceStart(search: search);

            // Completed text-shaped tool-call JSON spans (to hide) that fall before the hold boundary.
            LlmToolCallTextExtractor.TryExtract(text: text, knownToolNames: knownToolNames,
                matches: out List<LlmToolCallTextExtractor.Match> toolSpans, cleanedText: out _);

            // WHY in place: this method runs once per streamed chunk whenever prose is being parsed for
            // tool calls, and OrderBy allocated its iterator, key array and comparer every time just to
            // order a handful of spans. The list is freshly built by TryExtract, so nobody else can
            // observe the reordering, and (Start, Length) is a total order over the non-overlapping
            // spans it produces, so the sequence is the one the stable LINQ sort produced.
            toolSpans.Sort(comparison: ByStartThenLength);

            int cursor = 0;
            foreach (LlmToolCallTextExtractor.Match span in toolSpans)
            {
                if (span.Start >= holdBoundary) break;

                if (span.Start > cursor)
                    segments.Add(item: new HybridProseSegment(start: cursor, length: span.Start - cursor,
                        isToolJson: false));

                segments.Add(item: new HybridProseSegment(start: span.Start, length: span.Length, isToolJson: true));
                cursor = span.Start + span.Length;
            }

            if (holdBoundary > cursor)
                segments.Add(item: new HybridProseSegment(start: cursor, length: holdBoundary - cursor,
                    isToolJson: false));

            exclusiveSafeEnd = holdBoundary;
            return segments;
        }

        /// <summary>
        /// Ascending span order for <see cref="GetHybridSafeSegments"/>. One cached delegate: the sort
        /// happens on a per-chunk path, so it must not allocate a comparer on every call.
        /// </summary>
        private static readonly Comparison<LlmToolCallTextExtractor.Match> ByStartThenLength =
            (left, right) => left.Start != right.Start
                ? left.Start.CompareTo(value: right.Start)
                : left.Length.CompareTo(value: right.Length);

        /// <summary>
        /// Returns the index of the first still-open (unbalanced) <c>{</c> in <paramref name="search"/> — the
        /// point from which output must be held because the object may still grow into a tool call. Returns
        /// <c>search.Length</c> when every brace is balanced (nothing pending). <paramref name="search"/> must
        /// already be code-block-stripped so indices align with the source text.
        /// </summary>
        private static int GetFirstIncompleteBraceStart(string search)
        {
            if (string.IsNullOrEmpty(value: search)) return 0;

            int i = 0;
            while (i < search.Length)
            {
                int braceStart = search.IndexOf(value: '{', startIndex: i);
                if (braceStart < 0) break;

                int depth = 0;
                bool inString = false;
                bool escaped = false;
                int j = braceStart;

                for (; j < search.Length; j++)
                {
                    char c = search[index: j];

                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }

                    if (c == '\\' && inString)
                    {
                        escaped = true;
                        continue;
                    }

                    if (c == '"')
                    {
                        inString = !inString;
                        continue;
                    }

                    if (inString) continue;

                    if (c == '{')
                    {
                        depth++;
                    }
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) break;
                    }
                }

                if (depth != 0)
                    // Unbalanced from braceStart to end of text: hold from here.
                    return braceStart;

                i = j + 1;
            }

            return search.Length;
        }

        /// <summary>Represents a span of JSON text within a larger string.</summary>
        internal struct JsonSpan
        {
            public int Start;
            public int Length;
        }

        private static string RequiredToolBindingError(LlmCompletionRequest request,
            IReadOnlyList<MEAI.AIFunction> tools)
        {
            if (request.ToolSchemaOverride != null) return null;
            if (request.ForcedToolMode == LlmToolChoiceMode.RequireAny && !tools.Any(tool => tool != null))
                return
                    "A tool call is required, but no callable tool is bound for this request. Check tool registration and memory-store wiring.";
            if (request.ForcedToolMode != LlmToolChoiceMode.RequireSpecific &&
                !(request.PreserveToolDefinitions && !string.IsNullOrWhiteSpace(request.RequiredToolName)))
                return null;
            string requiredName = request.RequiredToolName?.Trim();
            if (string.IsNullOrEmpty(value: requiredName))
                return "RequireSpecific needs a non-empty RequiredToolName.";
            return FindToolFunction(tools: tools, name: requiredName) != null
                ? null
                : $"Required tool '{requiredName}' has no callable binding for this request. Check tool registration and memory-store wiring.";
        }

        /// <summary>
        /// Maps <see cref="LlmCompletionRequest.ForcedToolMode"/> onto
        /// <see cref="MEAI.ChatOptions.ToolMode"/>. Called only when the request actually
        /// contains tools and an explicit forced-tool setting.
        /// <para>
        /// Multi-round streaming: the caller is responsible for resetting the mode to
        /// <see cref="MEAI.ChatToolMode.Auto"/> once the first tool call has been emitted via
        /// <see cref="CloneOptionsWithAutoToolMode"/>; otherwise the model would be forced
        /// to keep emitting tool calls forever (it's pinned to "RequireAny" each turn).
        /// </para>
        /// </summary>
        private void ApplyForcedToolMode(MEAI.ChatOptions options, LlmCompletionRequest request,
            IReadOnlyList<MEAI.AIFunction> aiTools)
        {
            switch (request.EffectiveToolMode)
            {
                case LlmToolChoiceMode.Auto:
                    return;
                case LlmToolChoiceMode.None:
                    options.ToolMode = MEAI.ChatToolMode.None;
                    if (request.ToolSchemaOverride is LlmToolSchemaSnapshot snapshot)
                    {
                        options.Tools = snapshot.Declarations.Cast<MEAI.AITool>().ToList();
                    }
                    else if (request.PreserveToolDefinitions)
                    {
                        // WHY: These declarations keep the first request cacheable while making execution
                        // impossible even if the provider or an inner middleware ignores ToolMode.None.
                        string name = request.RequiredToolName?.Trim() ?? "";
                        options.Tools = name.Length > 0
                            ? new List<MEAI.AITool> { FindToolFunction(aiTools, name)!.AsDeclarationOnly() }
                            : aiTools.Select(tool => (MEAI.AITool)tool.AsDeclarationOnly()).ToList();
                    }
                    return;
                case LlmToolChoiceMode.RequireAny:
                    options.ToolMode = MEAI.ChatToolMode.RequireAny;
                    return;
                case LlmToolChoiceMode.RequireSpecific:
                    string targetName = request.RequiredToolName?.Trim();
                    MEAI.AIFunction targetTool = null;
                    for (int i = 0; i < aiTools.Count; i++)
                        if (string.Equals(a: aiTools[index: i].Name, b: targetName,
                                comparisonType: StringComparison.Ordinal))
                        {
                            targetTool = aiTools[index: i];
                            break;
                        }

                    // Force the specific tool WITHOUT an OpenAI specific-function tool_choice: local
                    // llama.cpp / LM Studio servers reject {"type":"function","function":{"name":X}} with
                    // HTTP 400. "required" (RequireAny) + a tools list narrowed to just the target forces
                    // exactly that tool and is accepted by every OpenAI-compatible backend (cloud included).
                    // The narrowing is undone once a tool call has been emitted (see CloneOptionsWithAutoToolMode,
                    // which restores the full tool set), so only the forced roundtrips see the single tool.
                    options.ToolMode = MEAI.ChatToolMode.RequireAny;
                    options.Tools = new List<MEAI.AITool> { targetTool };
                    return;
            }
        }

        /// <summary>Replaces the session credential used by the next HTTP request.</summary>
        public bool SetApiKey(string key)
        {
            if (_endpointSettings is not OpenAiHttpOptions options) return false;
            string value = key ?? "";
            if (options.ApiKey == value) return true;
            options.ApiKey = value;
            options.RequestCompatibility?.ForgetConfirmedSurface();
            return true;
        }

        /// <summary>Updates endpoint reasoning for the next request without reconnecting.</summary>
        public bool SetThinking(LlmReasoningEffort effort)
        {
            if (_endpointSettings is not OpenAiHttpOptions options) return false;
            options.ReasoningEffort = effort;
            options.ReasoningMode = LlmReasoningMode.ProviderDefault;
            return true;
        }

        /// <summary>Updates the endpoint HTTP API (Chat Completions, Responses or Auto) for the next request.</summary>
        public bool SetApiSurface(LlmApiSurface surface)
        {
            if (_endpointSettings is not OpenAiHttpOptions options) return false;
            options.ApiSurface = surface;
            return true;
        }

        /// <summary>Applies the cache policy on the next Anthropic Messages request.</summary>
        public bool SetAnthropicPromptCache(AnthropicPromptCache policy)
        {
            if (_endpointSettings is not OpenAiHttpOptions options) return false;
            options.AnthropicPromptCache = policy;
            return true;
        }

        private static MEAI.AIFunction? FindToolFunction(IReadOnlyList<MEAI.AIFunction> tools, string? name)
        {
            return tools.FirstOrDefault(tool => tool != null &&
                                                string.Equals(a: tool.Name, b: name,
                                                    comparisonType: StringComparison.Ordinal));
        }

        private void CaptureToolSchema(LlmCompletionRequest request, MEAI.ChatOptions options,
            CancellationToken cancellationToken)
        {
            Action<LlmToolSchemaSnapshot>? observer = request.ToolSchemaCaptured;
            if (observer == null || request.ToolSchemaOverride != null || request.PreserveToolDefinitions)
                return;

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                MEAI.AIFunctionDeclaration[] declarations = _supportsNativeToolCalling
                    ? options.Tools?.OfType<MEAI.AIFunctionDeclaration>().ToArray() ??
                      Array.Empty<MEAI.AIFunctionDeclaration>()
                    : Array.Empty<MEAI.AIFunctionDeclaration>();
                observer(new LlmToolSchemaSnapshot(declarations: declarations, toolMode: request.ForcedToolMode,
                    requiredToolName: request.ForcedToolMode == LlmToolChoiceMode.RequireSpecific
                        ? request.RequiredToolName
                        : ""));
            }
            catch (Exception exception)
            {
                _logger.LogWarning(feature: GameLogFeature.Llm,
                    message:
                    $"Could not observe provider tool declarations: {exception.GetType().Name}.");
            }
        }

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            request.EffectiveTemperature = request.TemperatureOverride ??
                                           (request.SendTemperature && !request.TemperatureIsFallback
                                               ? request.Temperature
                                               : (float?)null) ??
                                           _endpointSettings?.TemperatureOverride ??
                                           (request.SendTemperature ? request.Temperature :
                                               _settings.OverrideTemperature ? _settings.Temperature : (float?)null);
            request.EffectiveMaxOutputTokens = ResolveMaxOutputTokens(perRequest: request.MaxOutputTokens);
            LlmReasoningEffort effort = request.RouteReasoningEffort;
            if (effort == LlmReasoningEffort.Default)
                effort = request.Reasoning?.Effort ?? LlmReasoningEffort.Default;
            if (effort == LlmReasoningEffort.Default)
                effort = _endpointSettings?.ReasoningEffort ?? LlmReasoningEffort.Default;

            LlmReasoningMode legacyMode = _endpointSettings?.ReasoningMode ?? LlmReasoningMode.ProviderDefault;
            LlmReasoningDialect dialect = _endpointSettings?.ReasoningDialect ?? LlmReasoningDialect.Auto;
            request.EffectiveReasoningDialect = LlmReasoningDialectResolver.IsOpenAiReasoningModel(
                apiBaseUrl: _endpointSettings?.ApiBaseUrl, model: _endpointSettings?.Model)
                ? LlmReasoningDialect.OpenAi
                : LlmReasoningDialectResolver.Resolve(apiBaseUrl: _endpointSettings?.ApiBaseUrl, dialect: dialect,
                    effort: effort, legacyMode: legacyMode);
            request.EffectiveReasoningEffort = LlmReasoningDialectResolver.ResolveEffort(effort: effort,
                legacyMode: legacyMode, inherited: _settings.ReasoningEffort);
            if (LlmReasoningDialectResolver.RequiresResponsesForTools(apiBaseUrl: _endpointSettings?.ApiBaseUrl,
                    model: _endpointSettings?.Model) &&
                request.EffectiveReasoningEffort is LlmReasoningEffort.None or LlmReasoningEffort.Minimal)
                request.EffectiveReasoningEffort = LlmReasoningEffort.Low;
            if (LlmReasoningDialectResolver.IsOpenAiNonReasoningModel(apiBaseUrl: _endpointSettings?.ApiBaseUrl,
                    model: _endpointSettings?.Model))
                request.EffectiveReasoningEffort = LlmReasoningEffort.None;
            // WHY: Chat Completions refuses these models' function tools with any effort but none; the Responses
            // surface takes tools and the requested effort together, so the effort stays when the request goes there.
            if (SupportsNativeToolCalling && request.Tools?.Count > 0 &&
                LlmReasoningDialectResolver.RequiresToolReasoningOff(apiBaseUrl: _endpointSettings?.ApiBaseUrl,
                    model: _endpointSettings?.Model) &&
                _endpointSettings?.ApiSurface == LlmApiSurface.ChatCompletions)
                request.EffectiveReasoningEffort = LlmReasoningEffort.None;
        }

        private MEAI.ChatOptions BuildChatOptions(LlmCompletionRequest request)
        {
            ResolveRequestSettings(request: request);
            request.ProviderResponseState ??= new LlmProviderResponseState();
            MEAI.ChatOptions options = new()
            {
                Temperature = request.EffectiveTemperature,
                MaxOutputTokens = request.EffectiveMaxOutputTokens,
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                {
                    [key: "coreai.max_tokens_resolved"] = true
                }
            };
            options.AdditionalProperties[key: "coreai.reasoning"] = new LlmReasoningOptions(
                effort: request.EffectiveReasoningEffort, budgetTokens: request.Reasoning?.BudgetTokens);
            options.AdditionalProperties[key: LlmProviderResponseState.MetadataKey] = request.ProviderResponseState;
            if (request.SubAgentTokenBudget != null)
                options.AdditionalProperties[key: SubAgentProviderBudget.MetadataKey] = request.SubAgentTokenBudget;
            CoreAI.Diagnostics.AgentRequestJournalScope.Attach(options: options, request: request);

            LlmSamplingOptions? sampling = request.Sampling;
            if (sampling != null)
            {
                options.TopP = sampling.TopP;
                options.Seed = sampling.Seed;
                options.StopSequences = sampling.Stop?.ToList();
                options.FrequencyPenalty = sampling.FrequencyPenalty;
                options.PresencePenalty = sampling.PresencePenalty;
            }

            return options;
        }

        /// <summary>
        /// Resolves the call or agent cap, endpoint override, then global cap. Zero means unlimited.
        /// </summary>
        private int? ResolveMaxOutputTokens(int? perRequest)
        {
            if (perRequest.HasValue)
            {
                if (perRequest.Value > 0) return perRequest.Value;

                if (perRequest.Value == 0) return null; // explicit "unlimited" — do not fall back to the settings cap
            }

            int settingsValue = _endpointSettings?.MaxTokensOverride ?? _settings?.MaxTokens ?? 0;
            return settingsValue > 0 ? settingsValue : (int?)null;
        }

        /// <summary>
        /// Returns a shallow copy of <paramref name="source"/> with <see cref="MEAI.ChatToolMode.Auto"/>.
        /// Used in the streaming loop once a tool call has been emitted so the model isn't forced
        /// to keep emitting tool calls after each tool result is fed back. The full tool set is
        /// restored from <paramref name="fullTools"/> because a first-iteration
        /// <see cref="LlmToolChoiceMode.RequireSpecific"/> narrows <c>source.Tools</c> to the single
        /// forced tool — later iterations must see every tool again.
        /// <para>
        /// The copy itself is the native <see cref="MEAI.ChatOptions.Clone"/>: it carries EVERY option
        /// field over and hands back fresh <c>Tools</c>/<c>StopSequences</c>/<c>AdditionalProperties</c>
        /// collections, so reassigning them here cannot reach the first iteration's object. A copy that
        /// listed fields by hand would silently drop whatever a later request starts setting — and the
        /// drop would show up as a model answering iteration two under different options than one.
        /// </para>
        /// </summary>
        private static MEAI.ChatOptions CloneOptionsWithAutoToolMode(
            MEAI.ChatOptions source, IReadOnlyList<MEAI.AIFunction> fullTools)
        {
            MEAI.ChatOptions clone = source.Clone();
            clone.ToolMode = MEAI.ChatToolMode.Auto;
            if (fullTools != null && fullTools.Count > 0) clone.Tools = fullTools.Cast<MEAI.AITool>().ToList();

            return clone;
        }

        private List<MEAI.AIFunction> BuildRequestToolFunctions(LlmCompletionRequest request, string roleId,
            out IReadOnlyList<ILlmTool> invocationTools)
        {
            if (request.ToolSchemaOverride != null)
            {
                invocationTools = Array.Empty<ILlmTool>();
                return new List<MEAI.AIFunction>();
            }

            bool disabled = request.EffectiveToolMode == LlmToolChoiceMode.None;
            IReadOnlyList<ILlmTool> tools = !disabled || request.PreserveToolDefinitions
                ? BuildInvocationTools(request.Tools, roleId)
                : Array.Empty<ILlmTool>();
            invocationTools = disabled ? Array.Empty<ILlmTool>() : tools;
            return BuildAIFunctions(tools, roleId);
        }

        private IReadOnlyList<ILlmTool> BuildInvocationTools(IReadOnlyList<ILlmTool>? tools, string roleId)
        {
            if (tools == null || tools.Count == 0) return Array.Empty<ILlmTool>();
            if (_memoryStore == null) return new List<ILlmTool>(collection: tools).AsReadOnly();
            return CallSkillToolLlmTool.BindToolsForRole(tools: tools, store: _memoryStore, roleId: roleId);
        }

        internal List<MEAI.AIFunction> BuildAIFunctions(IReadOnlyList<ILlmTool>? tools, string roleId,
            IReadOnlyCollection<string>? requestToolNames = null)
        {
            List<MEAI.AIFunction> result = new();
            if (tools == null) return result;

            foreach (ILlmTool tool in AiToolOrder.Of(tools: tools, requestToolNames: requestToolNames))
                try
                {
                    switch (tool)
                    {
                        case MemoryLlmTool:
                            if (_memoryStore != null)
                            {
                                MemoryTool mt = new(store: _memoryStore, roleId: roleId);
                                result.Add(item: mt.CreateAIFunction());
                            }
                            else
                            {
                                // WHY: a missing store is a binding problem, not permission to interpret prose.
                                // Required calls fail validation before the provider; optional calls stay unavailable.
                                _logger.LogWarning(feature: GameLogFeature.Llm,
                                    message:
                                    $"MeaiLlmClient: 'memory' tool requested for role '{roleId}' but IAgentMemoryStore is null. " +
                                    "The memory tool is unavailable and cannot persist changes. " +
                                    "Wire IAgentMemoryStore (CoreServicesInstaller) to enable persistence.");
                            }

                            break;
                        case DelegateLlmTool dt:
                            result.Add(item: dt.CreateAIFunction());
                            break;
                        case IAIFunctionLlmTool functionTool:
                            result.Add(item: functionTool.CreateAIFunction());
                            break;
                        case Vision.CameraLlmTool camera:
                            result.AddRange(collection: camera.ForRoute(supportsVision: _endpointSettings?.SupportsVision == true,
                                resolveUnknownVision: _endpointSettings is IDefaultVisionRoute { VisionMode: VisionSupportMode.Auto }
                                    ? ResolveDefaultCameraVisionAsync : null).CreateAIFunctions());
                            break;
                        case IAIFunctionsLlmTool functionTools:
                            result.AddRange(collection: functionTools.CreateAIFunctions());
                            break;
                        default:
                            _logger.LogWarning(feature: GameLogFeature.Llm,
                                message:
                                $"MeaiLlmClient: Tool '{tool.Name}' does not implement a MEAI function binding interface and cannot be exposed to the model.");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message: $"MeaiLlmClient: Tool '{tool.Name}' failed: {ex.Message}");
                }

            return result;
        }

        private async UniTask<bool> ResolveDefaultCameraVisionAsync(CancellationToken cancellationToken)
        {
            if (_endpointSettings is not IDefaultVisionRoute { VisionMode: VisionSupportMode.Auto })
                return _endpointSettings?.SupportsVision == true;
            string origin = _endpointSettings.ApiBaseUrl;
            string model = _endpointSettings.Model;
            bool? result = await Vision.VisionSelfProbe.ResolveDefaultAsync(client: this, origin: origin,
                model: model, key: _endpointSettings.ApiKey, timeoutSeconds: 8, cancellationToken: cancellationToken);
            return origin == _endpointSettings.ApiBaseUrl && model == _endpointSettings.Model &&
                   _endpointSettings is IDefaultVisionRoute { VisionMode: not VisionSupportMode.Off } && result == true;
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

        /// <summary>
        /// One stable idempotency key per <paramref name="request"/> instance so HTTP retries
        /// (e.g. <see cref="RefreshOnUnauthorizedDecorator"/>) reuse <c>Idempotency-Key</c>.
        /// </summary>
        private static string EnsureIdempotencyKey(LlmCompletionRequest request)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            if (string.IsNullOrEmpty(value: request.IdempotencyKey))
                request.IdempotencyKey = Guid.NewGuid().ToString(format: "N");

            return request.IdempotencyKey;
        }
    }
}
#endif
