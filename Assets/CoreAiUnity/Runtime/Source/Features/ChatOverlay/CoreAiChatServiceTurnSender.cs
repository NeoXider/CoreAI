using System;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Localization;
using CoreAI.Threading;
using Cysharp.Threading.Tasks;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// Default <see cref="IChatOverlayTurnSender"/>: sends through <see cref="CoreAiChatService"/>, the service the
    /// chat panel uses, so both surfaces share the role's history and the orchestrator. Streams when the role and
    /// settings allow it, otherwise waits for the whole answer. Every observer call is made on the Unity main
    /// thread; nothing blocks, so it runs in a WebGL player.
    /// </summary>
    public sealed class CoreAiChatServiceTurnSender : IChatOverlayTurnSender, IChatOverlayDiagnosticsSource,
        IChatOverlaySessionSource, IChatConversationCompactor, IChatOverlayRetainedConversation, IDisposable
    {
        /// <summary>Source tag of the overlay's requests; the same as the chat panel's, so the pipeline treats them alike.</summary>
        public const string SourceTag = "Chat";

        private readonly CoreAiChatService _service;
        private readonly IActorIdentityProvider _identity;
        private readonly IGameLogger _logger;
        private readonly bool _enableCameraTool;
        private LlmRequestProgress _activeProgress;
        private string _activeEndpoint;
        private Turn _activeTurn;
        private ICoreAiUsageTracker _usageTracker;
        private int _usageDirty = 1;
        private string _usageText = "";
        private bool _lastShowCost;
        private bool _lastShowContext;
        private int _lastContextWindow;
        private string _lastCurrency;
        private bool _disposed;

        /// <summary>
        /// Creates the sender. A null <paramref name="service"/> makes it unavailable (the chat says the AI is not
        /// connected); a null <paramref name="identity"/> uses the default local host identity.
        /// </summary>
        public CoreAiChatServiceTurnSender(CoreAiChatService service, IActorIdentityProvider identity = null,
            IGameLogger logger = null, bool enableCameraTool = true)
        {
            _service = service;
            _identity = identity ?? CoreServicesInstaller.DefaultLocalHostIdentityProvider;
            _logger = logger;
            _enableCameraTool = enableCameraTool;
        }

        /// <inheritdoc />
        public bool IsAvailable => !_disposed && _service != null;

        public string ResolveChatRole(string roleId, out string notice)
        {
            notice = "";
            return _service == null ? roleId : _service.ResolveChatRole(roleId: roleId, notice: out notice);
        }

        public string DescribeChatSession(string roleId)
        {
            return _service?.DescribeChatSession(roleId: roleId,
                surface: CoreAiLocalization.Current.Get(key: CoreAiStringKeys.ChatSessionSurfaceInWorld,
                    fallback: "In-world chat")) ?? "";
        }

        /// <inheritdoc />
        public bool HasRetainedConversation(string roleId)
        {
            if (!IsAvailable) return false;

            try
            {
                ActorContext actor = _identity.GetActorContext(roleId: roleId);
                return _service.TryGetPersistedChatHistory(roleId: roleId, messages: out _, maxMessages: 1,
                    actorContext: actor);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(feature: GameLogFeature.Llm,
                    message: "[CoreAI Chat] Could not check retained conversation: " + ex.GetType().Name);
                return false;
            }
        }

        /// <inheritdoc />
        public string RequestStatus
        {
            get
            {
                if (_disposed || _activeTurn == null || _activeTurn.Token.IsCancellationRequested) return "";
                string status = _activeProgress?.Status ?? "";
                return status.Length == 0 || string.IsNullOrEmpty(value: _activeEndpoint)
                    ? status
                    : LlmErrorPresentation.WithEndpointContext(endpoint: _activeEndpoint, message: status);
            }
        }

        /// <inheritdoc />
        public string UsageText
        {
            get
            {
                if (_disposed || _service == null) return "";
                try
                {
                    ICoreAiUsageTracker tracker = _service.UsageTracker;
                    if (!ReferenceEquals(objA: tracker, objB: _usageTracker))
                    {
                        if (_usageTracker != null) _usageTracker.Changed -= MarkUsageDirty;
                        _usageTracker = tracker;
                        if (_usageTracker != null) _usageTracker.Changed += MarkUsageDirty;
                        MarkUsageDirty();
                    }

                    CoreAiChatUsageOptions options = _service.UsageDisplayOptions;
                    if (options?.ShowUsage != true) return "";
                    bool changed = _lastShowCost != options.ShowCost || _lastShowContext != options.ShowContextUsage ||
                                   _lastContextWindow != options.ContextWindowTokens ||
                                   !string.Equals(a: _lastCurrency, b: options.CurrencySymbol,
                                       comparisonType: StringComparison.Ordinal);
                    if (Interlocked.Exchange(location1: ref _usageDirty, value: 0) == 0 && !changed) return _usageText;
                    _lastShowCost = options.ShowCost;
                    _lastShowContext = options.ShowContextUsage;
                    _lastContextWindow = options.ContextWindowTokens;
                    _lastCurrency = options.CurrencySymbol;
                    if (CoreAiApiUsage.UsesDeviceUsageStore(tracker: tracker)) CoreAiApiUsage.Flush();
                    _usageText =
                        CoreAiChatUsageFormatter.FormatMultiline(snapshot: _service.GetUsageSnapshot(),
                            options: options);
                    return _usageText;
                }
                catch (Exception)
                {
                    // WHY: an optional reporting source must not prevent the player from chatting or stopping.
                    MarkUsageDirty();
                    return "";
                }
            }
        }

        private void MarkUsageDirty()
        {
            Interlocked.Exchange(location1: ref _usageDirty, value: 1);
        }

        /// <summary>Releases the optional usage subscription when the host disposes the sender.</summary>
        public void Dispose()
        {
            _disposed = true;
            if (_usageTracker != null) _usageTracker.Changed -= MarkUsageDirty;
            _usageTracker = null;
        }

        /// <inheritdoc />
        public IChatOverlayTurn Send(ChatOverlayTurnRequest request, IChatOverlayTurnObserver observer)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            if (observer == null) throw new ArgumentNullException(paramName: nameof(observer));

            Turn turn = new();
            if (_disposed || _service == null)
            {
                observer.OnFailed(failure: new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Error,
                    message: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.RoutingError),
                    errorCode: LlmErrorCode.RoutingError));
                turn.Dispose();
                return turn;
            }

            RunAsync(request: request, observer: observer, turn: turn).Forget();
            return turn;
        }

        /// <inheritdoc />
        public void StopAgent(string roleId)
        {
            if (_service != null && !string.IsNullOrWhiteSpace(value: roleId)) _service.StopAgent(roleId: roleId);
        }

        /// <inheritdoc />
        public System.Threading.Tasks.Task<ConversationCompactionResult> CompactAsync(string roleId,
            string instruction, CancellationToken cancellationToken)
        {
            if (_disposed || _service == null)
                return System.Threading.Tasks.Task.FromResult(result: ConversationCompactionResult.NotSupported());

            string role = string.IsNullOrWhiteSpace(value: roleId) ? CoreAiChatOptions.DefaultRoleId : roleId.Trim();
            return _service.CompactConversationAsync(roleId: role, instruction: instruction,
                actorContext: _identity.GetActorContext(roleId: role), ct: cancellationToken);
        }

        /// <summary>The request the overlay sends for <paramref name="request"/>, built like the chat panel's.</summary>
        internal AiTaskRequest BuildTaskRequest(ChatOverlayTurnRequest request)
        {
            string roleId = _service.ResolveChatRole(roleId: request.RoleId?.Trim(), notice: out _);
            ActorContext actor = _identity.GetActorContext(roleId: roleId);
            AiTaskRequest task = new()
            {
                RoleId = roleId,
                RoutingProfileId = request.RoutingProfileId ?? "",
                Hint = request.Text ?? "",
                SourceTag = SourceTag,
                ActorContext = actor,
                CancellationScope = actor.SessionId,
                TraceId = request.TraceId ?? "",
                IsSubAgentWake = request.IsSubAgentWake,
                HistoryMode = request.HistoryMode,
                Inbox = request.Inbox,
                Progress = request.Progress ?? new LlmRequestProgress()
            };
            AskUserTool.Attach(request: task, session: request.Questions);
            return task;
        }

        private async UniTaskVoid RunAsync(ChatOverlayTurnRequest request, IChatOverlayTurnObserver observer, Turn turn)
        {
            CancellationToken token = turn.Token;
            (string Endpoint, bool? KeySent) route = default;
            try
            {
                AiTaskRequest task = BuildTaskRequest(request: request);
                route = _service.DescribeChatRoute(request: task);
                _activeEndpoint = route.Endpoint;
                _activeTurn = turn;
                _activeProgress = task.Progress;
                if (_enableCameraTool) _service.TryEnsureCameraToolForRole(roleId: task.RoleId, enabled: true);

                if (_service.IsStreamingEnabled(roleId: task.RoleId, uiOverride: request.StreamingOverride))
                {
                    await foreach (LlmStreamChunk chunk in _service.SendMessageStreamingAsync(request: task, ct: token))
                    {
                        await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                            cancellationToken: CancellationToken.None);
                        if (LlmTurnFailure.IsFailure(chunk: chunk))
                        {
                            observer.OnFailed(failure: FormatFailure(route: route, code: chunk.ErrorCode,
                                detail: chunk.Error, status: chunk.HttpStatus, retryAfterSeconds: chunk.RetryAfterSeconds,
                                body: chunk.ProviderErrorBody));
                            return;
                        }
                        observer.OnChunk(chunk: chunk);
                    }
                }
                else if (_service.SupportsTaskResults)
                {
                    LlmCompletionResult result = await _service.SendMessageResultAsync(request: task, ct: token);
                    await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                        cancellationToken: CancellationToken.None);
                    if (result == null || !result.Ok)
                    {
                        LlmErrorCode code = result == null ? LlmErrorCode.EmptyResponse : result.ErrorCode;
                        ChatOverlayTurnFailure failure = FormatFailure(route: route,
                            code: LlmCancellation.ClassifyCode(code: code, callerToken: token), detail: result?.Error,
                            status: result?.HttpStatus, retryAfterSeconds: result?.RetryAfterSeconds,
                            body: result?.ProviderErrorBody);
                        if (result != null && failure.Kind == ChatOverlayTurnFailureKind.Error)
                        {
                            LlmClientException detail = new(message: result.Error, errorCode: failure.ErrorCode,
                                httpStatus: result.HttpStatus, retryAfterSeconds: result.RetryAfterSeconds,
                                providerErrorBody: result.ProviderErrorBody);
                            failure = new ChatOverlayTurnFailure(kind: failure.Kind, message: failure.Message,
                                errorCode: failure.ErrorCode, exception: detail);
                        }

                        observer.OnFailed(failure: failure);
                        return;
                    }

                    observer.OnChunk(chunk: new LlmStreamChunk { Text = result.Content ?? "", IsDone = true });
                }
                else
                {
                    string text = await _service.SendMessageAsync(request: task, ct: token);
                    await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                        cancellationToken: CancellationToken.None);
                    observer.OnChunk(chunk: new LlmStreamChunk { Text = text ?? "", IsDone = true });
                }

                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                observer.OnCompleted();
            }
            catch (OperationCanceledException ex)
            {
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                LlmErrorCode code = LlmCancellation.Classify(exception: ex, callerToken: token);
                observer.OnFailed(failure: FormatFailure(route: route, code: code, detail: ""));
            }
            catch (Exception ex)
            {
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                (_logger ?? GameLoggerUnscopedFallback.Instance).LogError(feature: GameLogFeature.Llm,
                    message:
                    $"[CoreAiChatOverlay] Turn failed: {LlmErrorPresentation.ToDiagnosticText(exception: ex)}");
                LlmClientException typed = LlmCancellation.FindClientException(exception: ex);
                observer.OnFailed(failure: FormatFailure(route: route, code: typed?.ErrorCode ?? LlmErrorCode.ProviderError,
                    detail: typed?.Message, status: typed?.HttpStatus, retryAfterSeconds: typed?.RetryAfterSeconds,
                    body: typed?.ProviderErrorBody));
            }
            finally
            {
                if (ReferenceEquals(objA: _activeTurn, objB: turn))
                {
                    _activeProgress = null;
                    _activeTurn = null;
                }

                turn.Dispose();
            }
        }

        private static ChatOverlayTurnFailure FormatFailure((string Endpoint, bool? KeySent) route, LlmErrorCode code,
            string detail, int? status = null, int? retryAfterSeconds = null, string body = null)
        {
            if (code == LlmErrorCode.None) code = LlmErrorCode.ProviderError;
            string message = CoreAiChatService.PresentChatFailure(route: route, code: code, detail: detail,
                status: status, retryAfterSeconds: retryAfterSeconds, body: body);
            return ChatOverlayTurnFailure.FromErrorCode(errorCode: code, message: message);
        }

        /// <summary>One request's cancellation; cancelling after the request ended does nothing.</summary>
        private sealed class Turn : IChatOverlayTurn, IDisposable
        {
            private CancellationTokenSource _source = new();

            public Turn()
            {
                Token = _source.Token;
            }

            public CancellationToken Token { get; }

            public void Cancel()
            {
                _source?.Cancel();
            }

            public void Dispose()
            {
                CancellationTokenSource source = _source;
                _source = null;
                source?.Dispose();
            }
        }
    }
}
