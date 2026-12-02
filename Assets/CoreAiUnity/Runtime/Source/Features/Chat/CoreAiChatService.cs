using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Localization;
using CoreAI.Messaging;
using CoreAI.Threading;
using Cysharp.Threading.Tasks;
using Microsoft.Extensions.AI;
using UnityEngine;
using VContainer;

namespace CoreAI.Chat
{
    /// <summary>
    /// Application service that sends chat requests through the AI orchestrator.
    /// </summary>
    public class CoreAiChatService
    {
        /// <summary>Whether buffered and streaming results come from a truthful typed task implementation.</summary>
        public bool SupportsTaskResults => _orchestrator is IAiTaskResultService typed && typed.SupportsTaskResults;

        private readonly IAiOrchestrationService _orchestrator;
        private readonly AgentMemoryPolicy _memoryPolicy;
        private readonly ICoreAISettings _settings;
        private readonly IAgentMemoryStore _memoryStore;
        private readonly IGameLogger _logger;
        private readonly ILlmClient _llmClient;
        private readonly Vision.IAgentCameraService _cameraService;
        private readonly IActorIdentityProvider _actorIdentityProvider;
        private readonly IAgentMemoryScopeProvider _scopeProvider;

        internal ICoreAiRoutingUiController RoutingController { get; set; }
        internal CoreAI.ChatOverlay.IPlayerChatRoleStore PlayerRoleStore { get; set; }

        internal (string Endpoint, bool? KeySent) DescribeChatRoute(AiTaskRequest request)
        {
            ICoreAiRoutingUiController routes = RoutingController ?? CoreAiRoutingUi.Controller;
            if (routes is ICoreAiPlayerEndpointUiController playerEndpoints)
            {
                string endpointId = playerEndpoints.ResolveChatEndpointId(roleId: request.RoleId,
                    explicitProfileId: request.RoutingProfileId);
                foreach (LlmEndpointSnapshot snapshot in routes.GetEndpoints())
                {
                    LlmEndpointDescriptor endpoint = snapshot.Descriptor;
                    if (endpoint?.EndpointId != endpointId) continue;
                    return (endpoint.DescribeForChatFailure(), endpoint.Kind == LlmEndpointKind.HttpOpenAi
                        ? (routes as ICoreAiCredentialUiController)?.HasKey(endpointId: endpointId)
                        : null);
                }
            }

            if (_settings == null) return ("", null);
            CoreAiBackendStatus status = CoreAiBackend.Status;
            bool? keySent = status.Mode == LlmExecutionMode.ClientOwnedApi && _settings is CoreAISettingsAsset asset
                ? !string.IsNullOrEmpty(value: asset.ApiKey)
                : null;
            if (LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: status.BaseUrl) &&
                status.Mode is LlmExecutionMode.ClientOwnedApi or LlmExecutionMode.ClientLimited or LlmExecutionMode.ServerManagedApi)
                return ("host default '" + status.Model + "' (" + status.BaseUrl + ")", keySent);
            return status.Mode == LlmExecutionMode.Offline ? ("", null) : ("host default (" + status + ")", keySent);
        }

        internal static string PresentChatFailure((string Endpoint, bool? KeySent) route, LlmErrorCode code,
            string detail, int? status = null, int? retryAfterSeconds = null, string body = null)
        {
            string message = LlmErrorPresentation.ForChatTurn(code: code, detail: detail, status: status,
                retryAfterSeconds: retryAfterSeconds, body: body,
                localEndpoint: LlmErrorPresentation.IsLocalEndpointDescription(endpoint: route.Endpoint));
            return DescribeChatFailure(route: route, message: message, status: status);
        }

        internal static string DescribeChatFailure((string Endpoint, bool? KeySent) route, string message,
            int? status = null)
        {
            return LlmErrorPresentation.WithEndpointContext(endpoint: route.Endpoint, message: message,
                keySent: status.HasValue && (route.KeySent == true ||
                    (status is 401 or 403 && !LlmErrorPresentation.IsLocalEndpointDescription(endpoint: route.Endpoint)))
                    ? route.KeySent
                    : null);
        }

        internal IReadOnlyList<string> PlayerChatRoles => _memoryPolicy?.GetPlayerChatRoles() ?? AgentMemoryPolicy.DefaultPlayerChatRoles;

        internal string ResolveChatRole(string roleId, out string notice, bool playerSelection = false)
        {
            notice = "";
            if (string.IsNullOrWhiteSpace(value: roleId)) return BuiltInAgentRoleIds.Agent;
            if (!playerSelection && _memoryPolicy == null) return roleId;
            foreach (string known in playerSelection ? PlayerChatRoles : _memoryPolicy.GetKnownRoleIds())
                if (string.Equals(a: known, b: roleId, comparisonType: StringComparison.OrdinalIgnoreCase)) return known;
            CoreAiLocalization localization = CoreAiLocalization.Current;
            notice = localization.Format(
                key: playerSelection ? CoreAiStringKeys.ChatRoleSelectedMissing
                    : CoreAiStringKeys.ChatRoleConfiguredMissing,
                fallback: playerSelection
                    ? "The selected chat role '{0}' is no longer available. Using Agent."
                    : "The configured chat role '{0}' is no longer available. Using Agent.",
                arguments: roleId);
            return BuiltInAgentRoleIds.Agent;
        }

        internal string DescribeChatSession(string roleId,
            string surface = null)
        {
            CoreAiLocalization localization = CoreAiLocalization.Current;
            string summary = localization.Get(key: CoreAiStringKeys.ChatSessionNew,
                fallback: "New session: no previous conversation was restored.");
            if (TryGetPersistedChatHistory(roleId: roleId, messages: out Ai.ChatMessage[] history))
            {
                int count = 0;
                foreach (Ai.ChatMessage message in history)
                    if (CoreAiChatPanel.ShouldRenderPersistedMessageForUi(message: message, showToolCallsInChat: false) &&
                        !string.IsNullOrWhiteSpace(value: message.Content)) count++;
                if (count > 0)
                    summary = localization.Format(key: CoreAiStringKeys.ChatSessionRestored,
                        fallback: "Earlier conversation restored: {0} messages.", arguments: count);
            }

            string label = string.IsNullOrWhiteSpace(value: surface)
                ? localization.Get(key: CoreAiStringKeys.ChatSessionLabelFallback, fallback: "AI chat")
                : surface;
            return $"{label} ({roleId}). {summary}";
        }

        /// <summary>
        /// Orchestrator mode for the chat turns of this service; <c>null</c> (the default) keeps every turn a
        /// single-agent turn. When set and active, a chat turn (source tag <c>Chat</c>, the panel's and the
        /// overlay's) becomes a lead turn that plans and delegates, and <see cref="StopAgent(string, ActorContext?)"/>
        /// also stops that role's plans and clears their queues. <see cref="TryCreateFromScope"/> sets it from the
        /// scope when the mode is registered.
        /// </summary>
        public Ai.SubAgents.OrchestratorChatDriver OrchestratorMode { get; set; }

        private ICoreAiUsageTracker _usageTracker;

        /// <summary>Replaceable measured usage source shared with player chat surfaces.</summary>
        public ICoreAiUsageTracker UsageTracker
        {
            get => _usageTracker ?? CoreAiApiUsage.Tracker;
            set => _usageTracker = value;
        }

        /// <summary>Runtime presentation defaults for panels using this service.</summary>
        public CoreAiChatUsageOptions UsageDisplayOptions { get; set; } = new();

        /// <summary>A detached usage/cost snapshot; safe for a host to expose through its own UI or Lua adapter.</summary>
        public CoreAiUsageSnapshot GetUsageSnapshot()
        {
            return UsageTracker.GetSnapshot();
        }

        public CoreAiChatService(
            IAiOrchestrationService orchestrator,
            AgentMemoryPolicy memoryPolicy = null,
            ICoreAISettings settings = null,
            IAgentMemoryStore memoryStore = null,
            IGameLogger logger = null,
            ILlmClient llmClient = null,
            Vision.IAgentCameraService cameraService = null,
            IActorIdentityProvider actorIdentityProvider = null)
            : this(orchestrator: orchestrator, memoryPolicy: memoryPolicy, settings: settings, memoryStore: memoryStore,
                logger: logger, llmClient: llmClient, cameraService: cameraService,
                actorIdentityProvider: actorIdentityProvider, scopeProvider: null)
        {
        }

        public CoreAiChatService(
            IAiOrchestrationService orchestrator,
            AgentMemoryPolicy memoryPolicy,
            ICoreAISettings settings,
            IAgentMemoryStore memoryStore,
            IGameLogger logger,
            ILlmClient llmClient,
            Vision.IAgentCameraService cameraService,
            IActorIdentityProvider actorIdentityProvider,
            IAgentMemoryScopeProvider scopeProvider)
        {
            _orchestrator = orchestrator ?? throw new ArgumentNullException(paramName: nameof(orchestrator));
            _memoryPolicy = memoryPolicy;
            _settings = settings;
            _memoryStore = memoryStore;
            _logger = logger;
            _llmClient = llmClient;
            _cameraService = cameraService;
            _actorIdentityProvider = actorIdentityProvider ??
                                     CoreServicesInstaller.DefaultLocalHostIdentityProvider;
            _scopeProvider = scopeProvider;
            if (_scopeProvider == null)
            {
                if (memoryStore != null)
                    _scopeProvider = AgentMemoryScopeKey.ResolveKnownProvider(candidate: memoryStore);
                else
                    _scopeProvider = AgentMemoryScopeKey.ResolveKnownProvider(candidate: orchestrator);
            }
        }

        /// <summary>
        /// Attempts to create a chat service from the active CoreAI lifetime scope in the scene.
        /// </summary>
        public static CoreAiChatService TryCreateFromScene()
        {
            CoreAILifetimeScope scope =
                UnityEngine.Object.FindAnyObjectByType<CoreAILifetimeScope>(
                    findObjectsInactive: FindObjectsInactive.Include);
            return TryCreateFromScope(scope: scope);
        }

        internal static CoreAiChatService TryCreateFromScope(CoreAILifetimeScope scope)
        {
            if (scope?.Container == null) return null;

            try
            {
                IAiOrchestrationService orchestrator =
                    (IAiOrchestrationService)scope.Container.Resolve(type: typeof(IAiOrchestrationService));
                IActorIdentityProvider actorIdentityProvider =
                    (IActorIdentityProvider)scope.Container.Resolve(type: typeof(IActorIdentityProvider));
                IAgentMemoryScopeProvider scopeProvider = null;
                AgentMemoryPolicy policy = null;
                ICoreAISettings settings = null;
                IAgentMemoryStore memStore = null;
                IGameLogger logger = null;
                ILlmClient llmClient = null;
                Vision.IAgentCameraService cameraService = null;

                try
                {
                    scopeProvider =
                        (IAgentMemoryScopeProvider)scope.Container.Resolve(type: typeof(IAgentMemoryScopeProvider));
                }
                catch (Exception ex)
                {
                    GameLoggerUnscopedFallback.Instance.LogDebug(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve IAgentMemoryScopeProvider (optional): {ex.Message}");
                }

                try
                {
                    policy = (AgentMemoryPolicy)scope.Container.Resolve(type: typeof(AgentMemoryPolicy));
                }
                catch (Exception ex)
                {
                    GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve AgentMemoryPolicy: {ex.Message}");
                }

                try
                {
                    settings = (ICoreAISettings)scope.Container.Resolve(type: typeof(ICoreAISettings));
                }
                catch (Exception ex)
                {
                    GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve ICoreAISettings: {ex.Message}");
                }

                try
                {
                    memStore = (IAgentMemoryStore)scope.Container.Resolve(type: typeof(IAgentMemoryStore));
                }
                catch (Exception ex)
                {
                    GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve IAgentMemoryStore: {ex.Message}");
                }

                try
                {
                    logger = (IGameLogger)scope.Container.Resolve(type: typeof(IGameLogger));
                }
                catch (Exception ex)
                {
                    GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve IGameLogger: {ex.Message}");
                }

                try
                {
                    llmClient = (ILlmClient)scope.Container.Resolve(type: typeof(ILlmClient));
                }
                catch (Exception ex)
                {
                    GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve ILlmClient: {ex.Message}");
                }

                // WHY: agent-vision is optional wiring (WorldCommandsInstaller.RegisterAgentVision registers
                // it). Minimal containers without a world executor simply resolve null, so the camera tool is
                // silently skipped and text-only chat is unaffected.
                try
                {
                    cameraService =
                        (Vision.IAgentCameraService)scope.Container.Resolve(type: typeof(Vision.IAgentCameraService));
                }
                catch (Exception ex)
                {
                    // WHY: optional service — absent whenever the scene has no world executor; Debug, not Warning.
                    GameLoggerUnscopedFallback.Instance.LogDebug(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatService] Resolve IAgentCameraService (optional): {ex.Message}");
                }

                CoreAiChatService service = new(
                    orchestrator: orchestrator, memoryPolicy: policy, settings: settings, memoryStore: memStore,
                    logger: logger, llmClient: llmClient, cameraService: cameraService,
                    actorIdentityProvider: actorIdentityProvider, scopeProvider: scopeProvider);
                if (scope.Container.TryResolve(resolved: out ICoreAiRoutingUiController routes))
                    service.RoutingController = routes;
                else if (scope.Container.TryResolve(resolved: out ILlmEndpointRegistry registry))
                    service.RoutingController = new LlmEndpointRegistryUiController(registry: registry);
                service.PlayerRoleStore = scope.Container.ResolveOrDefault<CoreAI.ChatOverlay.IPlayerChatRoleStore>();
                service.OrchestratorMode = ResolveOrchestratorMode(scope: scope);
                return service;
            }
            catch (Exception ex)
            {
                GameLoggerUnscopedFallback.Instance.LogError(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatService] Failed to create from scene: {ex}");
                return null;
            }
        }

        /// <summary>The scope's orchestrator mode driver, or <c>null</c> when the mode is not registered.</summary>
        internal static Ai.SubAgents.OrchestratorChatDriver ResolveOrchestratorMode(CoreAILifetimeScope scope)
        {
            try
            {
                return scope?.Container?.Resolve(type: typeof(Ai.SubAgents.OrchestratorChatDriver))
                    as Ai.SubAgents.OrchestratorChatDriver;
            }
            catch (Exception ex)
            {
                // WHY: optional service - registered only when orchestrator mode is enabled; Debug, not Warning.
                GameLoggerUnscopedFallback.Instance.LogDebug(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatService] Resolve OrchestratorChatDriver (optional): {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Sends a chat message through the AI orchestrator and returns the final response text.
        /// </summary>
        public System.Threading.Tasks.Task<string> SendMessageAsync(
            string userText,
            string roleId,
            CancellationToken ct = default)
        {
            AiTaskRequest request = CreateTaskRequest(userText: userText, roleId: roleId);

            return SendMessageAsync(request: request, ct: ct);
        }

        /// <summary>
        /// Sends a chat message with attachments (images for vision models, text-like files inlined into the
        /// prompt; see <see cref="AiTaskRequest.Attachments"/>) and returns the final response text. Neither the list
        /// nor the bytes are copied and both are read on every provider request of the turn, so keep them unchanged
        /// until the returned task completes (for the streaming overloads: until the stream is fully enumerated or
        /// disposed). A null or all-null list is the text-only turn.
        /// </summary>
        public System.Threading.Tasks.Task<string> SendMessageAsync(
            string userText,
            IReadOnlyList<AiAttachment> attachments,
            string roleId,
            CancellationToken ct = default)
        {
            return SendMessageAsync(
                request: CreateTaskRequest(userText: userText, roleId: roleId, attachments: attachments), ct: ct);
        }

        /// <summary>
        /// Sends a chat message through the AI orchestrator and returns the final response text.
        /// </summary>
        /// <remarks>
        /// Timeout is enforced here via <c>CancelAfterSlim</c> (UniTask, PlayerLoop-based)
        /// so WebGL builds do not rely on thread-pool timers.
        /// <para>
        /// The deadline is an IDLE/no-progress budget, not a whole-turn one: a turn is
        /// LLM -> tool calls -> LLM -> ... and durations of successive steps must not accumulate into a
        /// single cancellation. Every <see cref="CoreAi.OnToolCallStarted"/>/<see cref="CoreAi.OnToolCallCompleted"/>
        /// matching <paramref name="request"/>'s admitted actor, trace and role re-arms the deadline, so a turn with many quick
        /// tool calls keeps running as long as each individual step stays under
        /// <see cref="ICoreAISettings.LlmRequestTimeoutSeconds"/>; only a real stall still times out.
        /// </para>
        /// Exceptions are NOT swallowed; callers (e.g. <c>CoreAiChatPanel</c>) are responsible
        /// for catching and displaying errors to the user.
        /// </remarks>
        public System.Threading.Tasks.Task<string> SendMessageAsync(
            AiTaskRequest request,
            CancellationToken ct = default)
        {
            return SendMessageAsync(request: request, ct: ct, deadlineToken: CancellationToken.None);
        }

        /// <summary>
        /// <see cref="SendMessageAsync(AiTaskRequest, CancellationToken)"/> with a deadline the host runs on its own
        /// token, kept apart from <paramref name="ct"/>: when <paramref name="deadlineToken"/> fires while
        /// <paramref name="ct"/> is alive, the turn ends as <see cref="LlmOperationTimeoutException"/> exactly like
        /// the idle deadline, and the orchestrator records it as <see cref="AiLlmCompletionOutcome.DeadlineCancellation"/>.
        /// A fired <paramref name="ct"/> is a cancellation whatever the deadline says.
        /// </summary>
        public async System.Threading.Tasks.Task<string> SendMessageAsync(
            AiTaskRequest request,
            CancellationToken ct,
            CancellationToken deadlineToken)
        {
            return await SendMessageCoreAsync(request: request,
                (task, token) => _orchestrator.RunTaskAsync(task: task, cancellationToken: token), ct: ct,
                hostDeadlineToken: deadlineToken) ?? "";
        }

        /// <summary>Preserves typed task completion; a legacy string-only orchestrator is explicitly unsupported.</summary>
        public System.Threading.Tasks.Task<LlmCompletionResult> SendMessageResultAsync(
            AiTaskRequest request, CancellationToken ct = default)
        {
            return SendMessageResultAsync(request: request, ct: ct, deadlineToken: CancellationToken.None);
        }

        /// <summary>
        /// <see cref="SendMessageResultAsync(AiTaskRequest, CancellationToken)"/> with a separate host deadline; see
        /// <see cref="SendMessageAsync(AiTaskRequest, CancellationToken, CancellationToken)"/>.
        /// </summary>
        public System.Threading.Tasks.Task<LlmCompletionResult> SendMessageResultAsync(
            AiTaskRequest request, CancellationToken ct, CancellationToken deadlineToken)
        {
            if (_orchestrator is not IAiTaskResultService typed || !typed.SupportsTaskResults)
                throw new NotSupportedException(message: "The orchestrator does not expose typed task results.");
            return SendMessageCoreAsync(request: request,
                (task, token) => typed.RunTaskResultAsync(task: task, cancellationToken: token), ct: ct,
                hostDeadlineToken: deadlineToken);
        }

        private async System.Threading.Tasks.Task<TResult> SendMessageCoreAsync<TResult>(AiTaskRequest request,
            Func<AiTaskRequest, CancellationToken, System.Threading.Tasks.Task<TResult>> send, CancellationToken ct,
            CancellationToken hostDeadlineToken, bool leadTurn = false)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            BindRequestActor(request: request);
            Ai.SubAgents.OrchestratorChatDriver driver = OrchestratorMode;
            if (!leadTurn && driver != null && (request.IsSubAgentWake || driver.Applies(request: request)))
                return await driver.RunAsync(request: request,
                    (lead, token) => SendMessageCoreAsync(request: lead, send: send, ct: token,
                        hostDeadlineToken: hostDeadlineToken, leadTurn: true), cancellationToken: ct,
                    result => !(result is LlmCompletionResult completion && !completion.Ok));
            if (!leadTurn && request.IsSubAgentWake) return default;

            string admittedActorId = request.ActorContext.Value.ActorId;
            string admittedRawTraceId = request.TraceId ?? "";
            string admittedTrimmedTraceId = admittedRawTraceId.Trim();
            string admittedRoleId = string.IsNullOrWhiteSpace(value: request.RoleId)
                ? BuiltInAgentRoleIds.Agent
                : request.RoleId.Trim();
            // WHY the caller's token alone goes into CallerCancellationToken: the orchestrator attributes a cancelled
            // turn by asking "did the caller stop it?" first (AiCancellationAttributionContext.Resolve), so a host
            // deadline merged into that token was counted as a user cancellation in the metrics. The idle deadline and
            // the host deadline are joined into DeadlineCancellationToken instead, and the operation token links all
            // three.
            request.CallerCancellationToken = ct;
            request.DeadlineCancellationToken = hostDeadlineToken;

            float timeoutSec = 0f;
            CancellationTokenSource timeoutCts = null;
            CancellationTokenSource idleCts = null;
            CancellationTokenSource deadlineCts = null;
            IdleTimeoutDeadline deadline = null;
            CancellationToken deadlineToken = hostDeadlineToken;
            CancellationToken effectiveCt = ct;
            Action<LlmToolCallStarted> onToolStarted = null;
            Action<LlmToolCallCompleted> onToolCompleted = null;
            Action<LlmToolCallFailed> onToolFailed = null;
            IDisposable progressSubscription = null;
            try
            {
                timeoutSec = _settings?.LlmRequestTimeoutSeconds ?? 0f;
                if (timeoutSec > 0)
                {
                    idleCts = new CancellationTokenSource();
                    deadlineToken = LinkDeadlines(idleToken: idleCts.Token, hostDeadlineToken: hostDeadlineToken,
                        linked: out deadlineCts);
                    request.DeadlineCancellationToken = deadlineToken;
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token1: ct, token2: deadlineToken);
                    effectiveCt = timeoutCts.Token;
                    deadline = new IdleTimeoutDeadline(cts: idleCts, timeoutSec: timeoutSec, progress: request.Progress);
                    // WHY: a lead turn waits on sub-agents without tool events of its own trace; its plan reports
                    // progress on every task change, which re-arms the deadline the same way a tool event does.
                    progressSubscription = request.Progress?.Subscribe(listener: deadline.Rearm);

                    // WHY: global events can belong to another actor or turn using the same role.
                    // Capture admission metadata so caller mutation cannot redirect deadline progress.
                    bool Matches(LlmToolCallInfo info)
                    {
                        string eventRole = string.IsNullOrWhiteSpace(value: info.RoleId) ? null : info.RoleId.Trim();
                        return string.Equals(a: info.ActorId, b: admittedActorId,
                                   comparisonType: StringComparison.Ordinal) &&
                               (string.Equals(a: info.TraceId, b: admittedRawTraceId,
                                    comparisonType: StringComparison.Ordinal) ||
                                string.Equals(a: info.TraceId, b: admittedTrimmedTraceId,
                                    comparisonType: StringComparison.Ordinal)) &&
                               string.Equals(a: eventRole, b: admittedRoleId, comparisonType: StringComparison.Ordinal);
                    }

                    onToolStarted = evt =>
                    {
                        if (Matches(info: evt.Info)) deadline.Rearm();
                    };
                    onToolCompleted = evt =>
                    {
                        if (Matches(info: evt.Info)) deadline.Rearm();
                    };
                    onToolFailed = evt =>
                    {
                        if (Matches(info: evt.Info)) deadline.Rearm();
                    };
                    CoreAi.OnToolCallStarted += onToolStarted;
                    CoreAi.OnToolCallCompleted += onToolCompleted;
                    CoreAi.OnToolCallFailed += onToolFailed;
                }
                else if (hostDeadlineToken.CanBeCanceled)
                {
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token1: ct, token2: hostDeadlineToken);
                    effectiveCt = timeoutCts.Token;
                }

                TResult result = await send(arg1: request, arg2: effectiveCt);
                // Orchestrator + LLM stack use ConfigureAwait(false); marshal to player loop for UI.
                // WebGL player: see CoreAiWebGlUiThreadMarshaling (Editor WebGL keeps full switch).
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                return result;
            }
            catch (OperationCanceledException) when (IsDeadlineTimeout(deadlineToken: deadlineToken, callerToken: ct))
            {
                throw new LlmOperationTimeoutException();
            }
            finally
            {
                if (onToolStarted != null) CoreAi.OnToolCallStarted -= onToolStarted;

                if (onToolCompleted != null) CoreAi.OnToolCallCompleted -= onToolCompleted;

                if (onToolFailed != null) CoreAi.OnToolCallFailed -= onToolFailed;

                progressSubscription?.Dispose();
                deadline?.Dispose();
                timeoutCts?.Dispose();
                deadlineCts?.Dispose();
                idleCts?.Dispose();
            }
        }

        /// <summary>
        /// The token that stands for "a deadline fired": the idle deadline alone, or the idle deadline joined with the
        /// host's. <paramref name="linked"/> is the joined source the caller owns and disposes; <c>null</c> when no
        /// join was needed.
        /// </summary>
        private static CancellationToken LinkDeadlines(
            CancellationToken idleToken,
            CancellationToken hostDeadlineToken,
            out CancellationTokenSource linked)
        {
            if (!hostDeadlineToken.CanBeCanceled)
            {
                linked = null;
                return idleToken;
            }

            linked = CancellationTokenSource.CreateLinkedTokenSource(token1: idleToken, token2: hostDeadlineToken);
            return linked.Token;
        }

        /// <summary>
        /// A cancellation observed while a deadline (idle or host) had fired and the caller's token was still alive is
        /// a timeout; the caller's own stop wins over a deadline that raced it. Reads token copies only - the filter
        /// runs while the sources may already be on their way out.
        /// </summary>
        private static bool IsDeadlineTimeout(CancellationToken deadlineToken, CancellationToken callerToken)
        {
            return deadlineToken.IsCancellationRequested && !callerToken.IsCancellationRequested;
        }

        /// <summary>
        /// Sends a chat message through the AI orchestrator and streams response chunks.
        /// </summary>
        public IAsyncEnumerable<LlmStreamChunk> SendMessageStreamingAsync(
            string userText,
            string roleId,
            CancellationToken ct = default)
        {
            AiTaskRequest request = CreateTaskRequest(userText: userText, roleId: roleId);

            return SendMessageStreamingAsync(request: request, ct: ct);
        }

        /// <summary>
        /// Streams a chat message with attachments; see
        /// <see cref="SendMessageAsync(string, IReadOnlyList{AiAttachment}, string, CancellationToken)"/>.
        /// </summary>
        public IAsyncEnumerable<LlmStreamChunk> SendMessageStreamingAsync(
            string userText,
            IReadOnlyList<AiAttachment> attachments,
            string roleId,
            CancellationToken ct = default)
        {
            return SendMessageStreamingAsync(
                request: CreateTaskRequest(userText: userText, roleId: roleId, attachments: attachments), ct: ct);
        }

        internal AiTaskRequest CreateTaskRequest(
            string userText,
            string roleId,
            IReadOnlyList<AiAttachment> attachments = null)
        {
            ActorContext actorContext =
                BindActorContext(actorContext: _actorIdentityProvider.GetActorContext(roleId: roleId), roleId: roleId);
            return new AiTaskRequest
            {
                RoleId = roleId,
                Hint = userText,
                SourceTag = "Chat",
                ActorContext = actorContext,
                CancellationScope = actorContext.SessionId,
                Attachments = attachments
            };
        }

        /// <summary>
        /// Sends a chat message through the AI orchestrator and streams response chunks.
        /// </summary>
        /// <remarks>
        /// Timeout is enforced here via <c>CancelAfterSlim</c> (UniTask, PlayerLoop-based)
        /// and cancellation is propagated to the underlying async enumerator.
        /// <para>
        /// The deadline is an IDLE/no-progress budget: every yielded chunk re-arms it, so a
        /// steadily-streaming multi-tool-call turn is never cancelled purely because per-step durations
        /// add up past <see cref="ICoreAISettings.LlmRequestTimeoutSeconds"/>; only a real stall (no chunk
        /// for the full window) still times out.
        /// </para>
        /// </remarks>
        public IAsyncEnumerable<LlmStreamChunk> SendMessageStreamingAsync(
            AiTaskRequest request,
            CancellationToken ct = default)
        {
            // WHY: Actor/scope admission happens before enumeration; the private iterator merges its enumerator token.
            return SendMessageStreamingAsync(request: request, ct: ct, deadlineToken: CancellationToken.None);
        }

        /// <summary>
        /// <see cref="SendMessageStreamingAsync(AiTaskRequest, CancellationToken)"/> with a separate host deadline; see
        /// <see cref="SendMessageAsync(AiTaskRequest, CancellationToken, CancellationToken)"/>.
        /// </summary>
        public IAsyncEnumerable<LlmStreamChunk> SendMessageStreamingAsync(
            AiTaskRequest request,
            CancellationToken ct,
            CancellationToken deadlineToken)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            BindRequestActor(request: request);
            Ai.SubAgents.OrchestratorChatDriver driver = OrchestratorMode;
            if (driver != null && (request.IsSubAgentWake || driver.Applies(request: request)))
                return driver.RunStreamingAsync(request: request.Clone(),
                    (lead, token) =>
                        SendMessageStreamingCoreAsync(request: lead, ct: token, deadlineToken: deadlineToken),
                    cancellationToken: ct);
            if (request.IsSubAgentWake) return EmptyWakeStream();

            return SendMessageStreamingCoreAsync(request: request.Clone(), ct: ct, deadlineToken: deadlineToken);
        }

        private static async IAsyncEnumerable<LlmStreamChunk> EmptyWakeStream()
        {
            await System.Threading.Tasks.Task.CompletedTask;
            yield break;
        }

        private async IAsyncEnumerable<LlmStreamChunk> SendMessageStreamingCoreAsync(
            AiTaskRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken ct,
            CancellationToken deadlineToken)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            // WHY: same split as SendMessageCoreAsync - caller token alone, deadlines joined; see the comment there.
            request.CallerCancellationToken = ct;
            request.DeadlineCancellationToken = deadlineToken;

            float timeoutSec = 0f;
            CancellationTokenSource timeoutCts = null;
            CancellationTokenSource idleCts = null;
            CancellationTokenSource deadlineCts = null;
            IdleTimeoutDeadline deadline = null;
            CancellationToken anyDeadlineToken = deadlineToken;
            CancellationToken effectiveCt = ct;
            IAsyncEnumerator<LlmStreamChunk> streamEnumerator = null;
            IDisposable progressSubscription = null;
            try
            {
                timeoutSec = _settings?.LlmRequestTimeoutSeconds ?? 0f;
                if (timeoutSec > 0)
                {
                    idleCts = new CancellationTokenSource();
                    anyDeadlineToken = LinkDeadlines(idleToken: idleCts.Token, hostDeadlineToken: deadlineToken,
                        linked: out deadlineCts);
                    request.DeadlineCancellationToken = anyDeadlineToken;
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token1: ct, token2: anyDeadlineToken);
                    effectiveCt = timeoutCts.Token;
                    deadline = new IdleTimeoutDeadline(cts: idleCts, timeoutSec: timeoutSec, progress: request.Progress);
                    // WHY: a streaming lead is silent while a delegation runs; its plan's progress re-arms the window.
                    progressSubscription = request.Progress?.Subscribe(listener: deadline.Rearm);
                }
                else if (deadlineToken.CanBeCanceled)
                {
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token1: ct, token2: deadlineToken);
                    effectiveCt = timeoutCts.Token;
                }

                streamEnumerator = _orchestrator.RunStreamingAsync(task: request, cancellationToken: effectiveCt)
                    .GetAsyncEnumerator(cancellationToken: ct);
                try
                {
                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await streamEnumerator.MoveNextAsync();
                        }
                        catch (OperationCanceledException) when (IsDeadlineTimeout(deadlineToken: anyDeadlineToken,
                                                                     callerToken: ct))
                        {
                            throw new LlmOperationTimeoutException();
                        }

                        if (!hasNext) break;

                        LlmStreamChunk chunk = streamEnumerator.Current;
                        // WHY every failure code: an error chunk that arrives after the caller cancelled is the
                        // caller's stop (LlmCancellation.ClassifyCode), and must reach the panel neither as
                        // "the service is not responding" nor as a provider error.
                        bool reportedCancelled = chunk != null && chunk.ErrorCode == LlmErrorCode.Cancelled;
                        bool reportedCallerStop = chunk != null &&
                                                  (chunk.ErrorCode != LlmErrorCode.None ||
                                                   !string.IsNullOrEmpty(value: chunk.Error)) &&
                                                  LlmCancellation.IsReportedCallerStop(reported: chunk.ErrorCode,
                                                      callerToken: ct);
                        if (reportedCancelled || reportedCallerStop)
                        {
                            if (IsDeadlineTimeout(deadlineToken: anyDeadlineToken, callerToken: ct))
                                throw new LlmOperationTimeoutException();

                            // WHY the text follows the code: the chunk's own text describes the fault it
                            // carried, not the stop it is reported as.
                            throw new OperationCanceledException(
                                message: reportedCancelled && !string.IsNullOrEmpty(value: chunk.Error)
                                    ? chunk.Error
                                    : LlmCancellation.CancelledErrorText,
                                token: effectiveCt);
                        }

                        deadline?.Rearm();
                        yield return chunk;
                    }
                }
                finally
                {
                    if (streamEnumerator != null) await streamEnumerator.DisposeAsync();
                }
            }
            finally
            {
                progressSubscription?.Dispose();
                deadline?.Dispose();
                timeoutCts?.Dispose();
                deadlineCts?.Dispose();
                idleCts?.Dispose();
            }
        }

        /// <summary>
        /// Gives the chat agent <paramref name="roleId"/> the runtime <c>camera</c> tool when
        /// <paramref name="enabled"/> is true, the configured model can receive images (<see cref="IsVisionEnabled"/>,
        /// the same verdict that gates <see cref="AskWithCameraAsync(string,string,string,int,int,CancellationToken)"/>)
        /// and the agent-vision service is available. Idempotent and silently degrades (returns false) when
        /// disabled, when the model is text-only, when no vision service was resolved, or when the role already has
        /// the tool. See <see cref="CoreAiChatCameraTools"/>.
        /// </summary>
        public bool TryEnsureCameraToolForRole(string roleId, bool enabled)
        {
            return CoreAiChatCameraTools.TryAttachCameraTool(policy: _memoryPolicy, cameraService: _cameraService,
                roleId: roleId, enabled: enabled,
                visionEnabled: enabled && IsVisionEnabled(roleId: roleId));
        }

        /// <summary>Clears the stored chat history for the selected agent role.</summary>
        public void ClearHistory(string roleId)
        {
            ClearContext(roleId: roleId, clearChatHistory: true, clearLongTermMemory: false);
        }

        /// <summary>Clears selected actor-owned memory without changing another actor's context.</summary>
        public void ClearContext(string roleId, bool clearChatHistory, bool clearLongTermMemory)
        {
            ClearContext(roleId: roleId, clearChatHistory: clearChatHistory, clearLongTermMemory: clearLongTermMemory,
                actorContext: null);
        }

        /// <summary>Clears selected actor-owned memory without changing another actor's context.</summary>
        public void ClearContext(string roleId, bool clearChatHistory, bool clearLongTermMemory,
            ActorContext? actorContext)
        {
            ActorContext actor = BindActorContext(actorContext: actorContext, roleId: roleId);
            using (AgentMemoryActorScope.Enter(actorContext: actor))
            {
                CoreAi.ClearContextStores(memoryStore: _memoryStore, summaryStore: null, roleId: roleId,
                    clearChatHistory: clearChatHistory, clearLongTermMemory: clearLongTermMemory);
            }
        }

        /// <summary>
        /// Attempts to get persisted chat history and returns whether the operation succeeded.
        /// </summary>
        public bool TryGetPersistedChatHistory(string roleId, out Ai.ChatMessage[] messages, int maxMessages = 0)
        {
            return TryGetPersistedChatHistory(roleId: roleId, messages: out messages, maxMessages: maxMessages,
                actorContext: null);
        }

        public bool TryGetPersistedChatHistory(string roleId, out Ai.ChatMessage[] messages, int maxMessages,
            ActorContext? actorContext)
        {
            messages = Array.Empty<Ai.ChatMessage>();
            if (_memoryStore == null || string.IsNullOrWhiteSpace(value: roleId)) return false;

            Ai.ChatMessage[] raw;
            ActorContext actor = BindActorContext(actorContext: actorContext, roleId: roleId);
            using (AgentMemoryActorScope.Enter(actorContext: actor))
            {
                raw = _memoryStore.GetChatHistory(roleId: roleId.Trim(), maxMessages: maxMessages);
            }

            if (raw == null || raw.Length == 0) return false;

            messages = raw;
            return true;
        }

        /// <summary>Requests cancellation of active work for the selected agent role.</summary>
        public void StopAgent(string roleId)
        {
            StopAgent(roleId: roleId, actorContext: null);
        }

        /// <summary>Requests cancellation of active work for the selected agent role.</summary>
        public void StopAgent(string roleId, ActorContext? actorContext)
        {
            ActorContext actor = ResolveActor(actorContext: actorContext, roleId: roleId);
            // WHY first: Stop from the panel or the overlay ends the role's plans and clears their queues before the
            // queue cancels the lead's request, so no queued instruction starts in between.
            OrchestratorMode?.Stop(roleId: roleId, actor: actor);
            if (_orchestrator is IActorScopedAiTaskCancellation actorCancellation)
                actorCancellation.CancelActorScope(actorContext: actor, roleId: roleId,
                    cancellationScope: actor.SessionId);
            else
                _logger?.LogWarning(feature: GameLogFeature.Core,
                    message: "[CoreAiChatService] Chat-scope cancellation is unsupported by this orchestrator.");
        }

        /// <summary>
        /// Compacts the conversation the chat holds with <paramref name="roleId"/> now (what <c>/compact</c> runs): the
        /// history since the last summary becomes one frozen summary, steered by <paramref name="instruction"/> when it
        /// is not empty. Works while automatic compaction is off.
        /// </summary>
        public System.Threading.Tasks.Task<ConversationCompactionResult> CompactConversationAsync(string roleId,
            string instruction = "", ActorContext? actorContext = null, CancellationToken ct = default)
        {
            string role = string.IsNullOrWhiteSpace(value: roleId) ? CoreAiChatOptions.DefaultRoleId : roleId.Trim();
            ActorContext actor = BindActorContext(actorContext: actorContext, roleId: role);
            return _orchestrator.CompactConversationAsync(request: new ConversationCompactionRequest
            {
                RoleId = role,
                Instruction = instruction ?? "",
                ActorContext = actor,
                SourceTag = "Chat"
            }, cancellationToken: ct);
        }

        internal ActorContext BindActorContext(ActorContext? actorContext, string roleId)
        {
            ActorContext resolved = ResolveActor(actorContext: actorContext, roleId: roleId);
            resolved.AssertTrusted();
            return AgentMemoryScopeKey.CaptureKnownActorScope(actor: resolved, provider: _scopeProvider,
                roleId: roleId);
        }

        private ActorContext ResolveActor(ActorContext? actorContext, string roleId)
        {
            return actorContext ?? _actorIdentityProvider.GetActorContext(roleId: roleId);
        }

        private void BindRequestActor(AiTaskRequest request)
        {
            request.ActorContext = BindActorContext(actorContext: request.ActorContext, roleId: request.RoleId);
            if (string.IsNullOrWhiteSpace(value: request.TraceId))
                request.TraceId = Guid.NewGuid().ToString(format: "N");
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>
        /// WebGL player: incremental SSE needs the native fetch bridge; otherwise UnityWebRequest delivers one chunk.
        /// Checks DI <see cref="ICoreAISettings"/> when it is a <see cref="CoreAISettingsAsset"/>, then falls back to
        /// <see cref="CoreAISettingsAsset.Instance"/> so streaming is not accidentally disabled when settings are only
        /// injected on <c>CoreAILifetimeScope</c> and Resources holds a different asset.
        /// </summary>
        private static bool WebGlNativeStreamingBridgeEnabled(ICoreAISettings settings)
        {
            if (settings is CoreAISettingsAsset fromDi && fromDi.WebGlNativeStreaming)
            {
                return true;
            }

            CoreAISettingsAsset inst = CoreAISettingsAsset.Instance;
            return inst != null && inst.WebGlNativeStreaming;
        }

        private static bool s_loggedWebGlNativeStreamingDisabled;

        /// <summary>
        /// WebGL player: one-time hint when UI/agent would allow streaming but the fetch bridge is off.
        /// </summary>
        private void MaybeLogWebGlStreamingRequiresNativeFetch(bool uiAllowsStreaming)
        {
            if (!uiAllowsStreaming || s_loggedWebGlNativeStreamingDisabled)
            {
                return;
            }

            s_loggedWebGlNativeStreamingDisabled = true;
            const string body =
                "WebGL player: incremental chat streaming needs CoreAISettingsAsset.WebGlNativeStreaming = true " +
                "(fetch + ReadableStream via CoreAiSseFetch.jslib). While it is off, UnityWebRequest buffers the full " +
                "response and this service uses non-streaming mode; streaming markers are absent and " +
                "the reply appears all at once.";
            (_logger ?? GameLoggerUnscopedFallback.Instance)
                .LogWarning(GameLogFeature.Core, "[CoreAiChatService] " + body);
        }
#endif

        /// <summary>
        /// Resolves whether the chat turn should stream by applying WebGL transport support,
        /// the UI fallback flag, per-role memory policy, and global settings in that order.
        /// <list type="number">
        /// <item><description>WebGL requires the native fetch bridge for incremental SSE.</description></item>
        /// <item><description>A disabled UI fallback always disables streaming.</description></item>
        /// <item><description>Per-role policy wins over the global setting when available.</description></item>
        /// </list>
        /// </summary>
        public bool IsStreamingEnabled(string roleId, bool uiFallback = true)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!WebGlNativeStreamingBridgeEnabled(_settings))
            {
                MaybeLogWebGlStreamingRequiresNativeFetch(uiFallback);
                return false;
            }
#endif
            if (!uiFallback) return false;

            if (_memoryPolicy != null)
                return _memoryPolicy.IsStreamingEnabled(roleId: roleId, globalFallback: _settings);

            if (_settings != null) return _settings.EnableStreaming;

            return CoreAISettings.EnableStreaming;
        }

        /// <summary>
        /// Resolves whether the chat turn should stream when the UI may provide an explicit override.
        /// <para>
        /// A value of <c>false</c> disables streaming immediately; <c>true</c> and <c>null</c>
        /// continue through per-role policy and then <see cref="ICoreAISettings.EnableStreaming"/>.
        /// </para>
        /// </summary>
        public bool IsStreamingEnabled(string roleId, bool? uiOverride = null)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!WebGlNativeStreamingBridgeEnabled(_settings))
            {
                MaybeLogWebGlStreamingRequiresNativeFetch(uiOverride != false);
                return false;
            }
#endif
            if (uiOverride == false) return false;

            if (_memoryPolicy != null)
                return _memoryPolicy.IsStreamingEnabled(roleId: roleId, globalFallback: _settings);

            if (_settings != null) return _settings.EnableStreaming;

            return CoreAISettings.EnableStreaming;
        }

        /// <summary>
        /// Sends a chat turn using streaming when enabled, otherwise falls back to buffered completion. A failed turn
        /// throws (see <see cref="LlmTurnFailure"/>) instead of returning a partial or an error text as the reply.
        /// </summary>
        public async System.Threading.Tasks.Task<string> SendMessageSmartAsync(
            string userText,
            string roleId,
            Action<LlmStreamChunk> onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken ct = default)
        {
            return await SendMessageSmartAsync(request: CreateTaskRequest(userText: userText, roleId: roleId),
                onChunk: onChunk, uiStreamingOverride: uiStreamingOverride, ct: ct);
        }

        /// <summary>
        /// <see cref="SendMessageSmartAsync(string, string, Action{LlmStreamChunk}, bool?, CancellationToken)"/>
        /// with attachments (images and text-like files; see <see cref="AiTaskRequest.Attachments"/>).
        /// </summary>
        public System.Threading.Tasks.Task<string> SendMessageSmartAsync(
            string userText,
            IReadOnlyList<AiAttachment> attachments,
            string roleId,
            Action<LlmStreamChunk> onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken ct = default)
        {
            return SendMessageSmartAsync(
                request: CreateTaskRequest(userText: userText, roleId: roleId, attachments: attachments),
                onChunk: onChunk,
                uiStreamingOverride: uiStreamingOverride, ct: ct);
        }

        /// <summary>
        /// Sends a prepared AI task using streaming when enabled, otherwise falls back to buffered completion.
        /// <para>
        /// The reply text is never a failure: a stream that reports an error (a terminal chunk with
        /// <see cref="LlmStreamChunk.Error"/> or an error code) throws the exception <c>CoreAi.StreamAsync</c>
        /// throws, after <paramref name="onChunk"/> saw that chunk, and a failed buffered turn throws the same way
        /// when the orchestrator reports typed results (every built-in composition does). A stopped turn throws
        /// <see cref="OperationCanceledException"/>. <see cref="SendMessageSmartResultAsync"/> returns the failure
        /// as a result instead.
        /// </para>
        /// </summary>
        public async System.Threading.Tasks.Task<string> SendMessageSmartAsync(
            AiTaskRequest request,
            Action<LlmStreamChunk> onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken ct = default)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            if (IsStreamingEnabled(roleId: request.RoleId, uiOverride: uiStreamingOverride))
            {
                StringBuilder sb = new();
                await foreach (LlmStreamChunk chunk in SendMessageStreamingAsync(request: request, ct: ct))
                {
                    onChunk?.Invoke(obj: chunk);
                    LlmTurnFailure.ThrowIfFailed(chunk: chunk, operation: SmartAskOperation);
                    if (!string.IsNullOrEmpty(value: chunk.Text)) sb.Append(value: chunk.Text);
                }

                return sb.ToString();
            }

            string full = SupportsTaskResults
                ? LlmTurnFailure.ContentOrThrow(result: await SendMessageResultAsync(request: request, ct: ct),
                    operation: SmartAskOperation)
                : await SendMessageAsync(request: request, ct: ct);
            if (onChunk != null && !string.IsNullOrEmpty(value: full))
            {
                onChunk(obj: new LlmStreamChunk { Text = full });
                onChunk(obj: new LlmStreamChunk { IsDone = true });
            }

            return full;
        }

        /// <summary>
        /// <see cref="SendMessageSmartAsync(AiTaskRequest, Action{LlmStreamChunk}, bool?, CancellationToken)"/> that
        /// returns the outcome as <see cref="LlmCompletionResult"/>: <c>Ok = false</c> with the error category, HTTP
        /// status and the text streamed so far for a failed turn, instead of an exception. A stopped turn still
        /// throws <see cref="OperationCanceledException"/>, as <see cref="SendMessageResultAsync(AiTaskRequest, CancellationToken)"/>
        /// does. The buffered path needs an orchestrator with typed results (<see cref="SupportsTaskResults"/>);
        /// the streaming path does not.
        /// </summary>
        public async System.Threading.Tasks.Task<LlmCompletionResult> SendMessageSmartResultAsync(
            AiTaskRequest request,
            Action<LlmStreamChunk> onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken ct = default)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            if (!IsStreamingEnabled(roleId: request.RoleId, uiOverride: uiStreamingOverride))
            {
                LlmCompletionResult buffered = await SendMessageResultAsync(request: request, ct: ct);
                if (onChunk != null && buffered != null && buffered.Ok &&
                    !string.IsNullOrEmpty(value: buffered.Content))
                {
                    onChunk(obj: new LlmStreamChunk { Text = buffered.Content });
                    onChunk(obj: new LlmStreamChunk { IsDone = true });
                }

                return buffered ?? new LlmCompletionResult
                {
                    Ok = false,
                    Error = "No completion was returned.",
                    ErrorCode = LlmErrorCode.EmptyResponse
                };
            }

            StringBuilder text = new();
            StringBuilder reasoning = new();
            LlmStreamChunk last = null;
            await foreach (LlmStreamChunk chunk in SendMessageStreamingAsync(request: request, ct: ct))
            {
                onChunk?.Invoke(obj: chunk);
                if (chunk == null) continue;

                if (LlmTurnFailure.IsFailure(chunk: chunk))
                    return LlmTurnFailure.ToFailedResult(chunk: chunk, partialContent: text.ToString());

                text.Append(value: chunk.Text ?? "");
                reasoning.Append(value: chunk.ReasoningText ?? "");
                last = chunk;
            }

            return new LlmCompletionResult
            {
                Ok = true,
                Content = text.ToString(),
                ReasoningContent = reasoning.ToString(),
                Model = last?.Model ?? "",
                PromptTokens = last?.PromptTokens,
                LastRoundtripPromptTokens = last?.LastRoundtripPromptTokens,
                CompletionTokens = last?.CompletionTokens,
                TotalTokens = last?.TotalTokens,
                ReasoningTokens = last?.ReasoningTokens,
                CacheReadTokens = last?.CacheReadTokens ?? 0,
                CacheWriteTokens = last?.CacheWriteTokens ?? 0,
                ExecutedToolCalls = last?.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>()
            };
        }

        private const string SmartAskOperation = "CoreAi.SmartAskAsync";

        // ===== Vision / multimodal (P2) =====

        /// <summary>Whether the built-in Agent's current route accepts images.</summary>
        public bool IsVisionEnabled() => IsVisionEnabled(roleId: BuiltInAgentRoleIds.Agent);

        /// <summary>Returns the image-input verdict for the role's current route or default backend.</summary>
        public bool IsVisionEnabled(string roleId)
        {
            LlmRoleRouteSnapshot route = (_llmClient as ILlmRequestRouteSource)?.CaptureRequestRoute(
                roleId: roleId, routingProfileId: "");
            if (route?.IsRouted == true) return route.SupportsVision == true;
            if (_settings is CoreAISettingsAsset asset) return asset.IsVisionEnabled;

            return _settings == null && CoreAISettingsAsset.Instance?.IsVisionEnabled == true;
        }

        /// <summary>
        /// Captures <paramref name="cameraName"/> and sends it to a vision-capable model as a single USER
        /// message (prompt text + the JPEG screenshot as an <c>image_url</c> part). This is the working,
        /// provider-safe camera → model path. Resolves the camera on the main thread, then issues one
        /// <see cref="ILlmClient.CompleteAsync"/> call carrying the image via
        /// <see cref="LlmCompletionRequest.ChatHistory"/> (a user <see cref="Microsoft.Extensions.AI.ChatMessage"/>
        /// whose <see cref="DataContent"/> is serialized to OpenAI <c>image_url</c> by the provider client).
        /// <para>
        /// Gated by <see cref="IsVisionEnabled"/>: when the configured model is text-only this throws
        /// <see cref="InvalidOperationException"/> (the caller should not reach this path for text-only
        /// models). Returns the model's text reply.
        /// </para>
        /// </summary>
        public System.Threading.Tasks.Task<string> AskWithCameraAsync(
            string prompt,
            string cameraName = "main",
            string roleId = BuiltInAgentRoleIds.SmartChat,
            int width = 512,
            int height = 512,
            CancellationToken ct = default)
        {
            return AskWithCameraInternalAsync(prompt: prompt, cameraName: cameraName, camera: null, roleId: roleId,
                width: width, height: height, ct: ct);
        }

        /// <summary>
        /// Camera overload that accepts an already-resolved <see cref="Camera"/> (no name lookup). See
        /// <see cref="AskWithCameraAsync(string,string,string,int,int,CancellationToken)"/>.
        /// </summary>
        public System.Threading.Tasks.Task<string> AskWithCameraAsync(
            string prompt,
            Camera camera,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            int width = 512,
            int height = 512,
            CancellationToken ct = default)
        {
            if (camera == null) throw new ArgumentNullException(paramName: nameof(camera));

            return AskWithCameraInternalAsync(prompt: prompt, cameraName: null, camera: camera, roleId: roleId,
                width: width, height: height, ct: ct);
        }

        private async System.Threading.Tasks.Task<string> AskWithCameraInternalAsync(
            string prompt,
            string cameraName,
            Camera camera,
            string roleId,
            int width,
            int height,
            CancellationToken ct)
        {
            if (!IsVisionEnabled(roleId: roleId))
                throw new InvalidOperationException(
                    message: "CoreAiChatService.AskWithCameraAsync: the configured model is text-only " +
                             "(VisionSupport=Off or the model name is not vision-capable). " +
                             "Gate camera sends on IsVisionEnabled() and fall back to AskAsync for text-only models.");

            await UniTask.SwitchToMainThread(cancellationToken: ct);
            DataContent image;
            try
            {
                Camera targetCam = camera != null ? camera : CameraLlmTool.ResolveCamera(cameraName: cameraName);
                if (targetCam == null)
                    throw new InvalidOperationException(
                        message: $"CoreAiChatService.AskWithCameraAsync: no camera matching '{cameraName}' was found.");

                image = CameraLlmTool.CaptureCameraImageContent(targetCam: targetCam, width: width, height: height);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                // WHY: WebGL has no ThreadPool, so awaiting SwitchToThreadPool there never resumes and the
                // camera turn hangs until the request timeout.
                await UniTask.SwitchToThreadPool();
#endif
            }

            return await SendUserImageMessageAsync(prompt: prompt, image: image, roleId: roleId, ct: ct);
        }

        /// <summary>
        /// Legacy path: sends a separate one-shot USER message with the image carried by a camera result JSON that
        /// still has a base64 <c>dataUri</c> (extracted via <see cref="CameraLlmTool.TryExtractImageContentFromResult"/>)
        /// plus <paramref name="followUpPrompt"/>. Returns <c>null</c> when the JSON carries no usable image (today's
        /// <c>camera_capture</c> summary has none: its frame reaches the model automatically inside the turn) or
        /// vision is disabled. For an image you already hold, use
        /// <see cref="AskWithImageFollowUpAsync(string, AiAttachment, string, CancellationToken)"/>.
        /// </summary>
        public async System.Threading.Tasks.Task<string> AskWithImageFollowUpAsync(
            string followUpPrompt,
            string captureCameraResultJson,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken ct = default)
        {
            if (!IsVisionEnabled(roleId: roleId)) return null;

            if (!CameraLlmTool.TryExtractImageContentFromResult(toolResultJson: captureCameraResultJson,
                    imageContent: out DataContent image))
                return null;

            return await SendUserImageMessageAsync(prompt: followUpPrompt, image: image, roleId: roleId, ct: ct);
        }

        /// <summary>
        /// Sends <paramref name="image"/> (e.g. an <see cref="LlmToolImageResult.Images"/> entry from
        /// <c>CoreAi.OnToolExecuted</c>) with <paramref name="followUpPrompt"/> as a separate one-shot USER message
        /// and returns the reply; <c>null</c> when vision is disabled. The bytes are wrapped, not copied: keep them
        /// unchanged until the returned task completes.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="image"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="image"/> is not a supported image.</exception>
        public async System.Threading.Tasks.Task<string> AskWithImageFollowUpAsync(
            string followUpPrompt,
            AiAttachment image,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken ct = default)
        {
            if (image == null) throw new ArgumentNullException(paramName: nameof(image));

            if (image.Category != AiAttachmentCategory.Image)
                throw new ArgumentException(
                    message:
                    $"AskWithImageFollowUpAsync needs an image attachment; '{image.ResolvedMediaType}' is not a " +
                    "supported image type.", paramName: nameof(image));

            if (!IsVisionEnabled(roleId: roleId)) return null;

            return await SendUserImageMessageAsync(prompt: followUpPrompt,
                image: AiUserMessageBuilder.BuildImageContent(attachment: image),
                roleId: roleId, ct: ct);
        }

        /// <summary>
        /// Sends a single USER message carrying <paramref name="prompt"/> plus <paramref name="image"/> to
        /// the LLM client. The image rides through <see cref="LlmCompletionRequest.ChatHistory"/> as a user
        /// <see cref="Microsoft.Extensions.AI.ChatMessage"/> with a <see cref="DataContent"/>, which the provider
        /// client serializes to an OpenAI <c>image_url</c> content part. Honors the configured request timeout.
        /// </summary>
        private async System.Threading.Tasks.Task<string> SendUserImageMessageAsync(
            string prompt,
            AIContent image,
            string roleId,
            CancellationToken ct)
        {
            if (_llmClient == null)
                throw new InvalidOperationException(
                    message: "CoreAiChatService: ILlmClient was not resolved; the vision send path is unavailable. " +
                             "Ensure CoreAILifetimeScope.RegisterLlmPipeline() ran before resolving the chat service.");

            Microsoft.Extensions.AI.ChatMessage userMessage = new(role: ChatRole.User, contents: new List<AIContent>
            {
                new TextContent(text: prompt ?? ""),
                image
            });

            LlmCompletionRequest request = new()
            {
                AgentRoleId = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.SmartChat : roleId,
                SystemPrompt = "",
                UserPayload = "",
                ChatHistory = new List<Microsoft.Extensions.AI.ChatMessage> { userMessage },
                ContextWindowTokens = _settings?.ContextWindowTokens ?? CoreAISettings.DefaultContextWindowTokens
            };

            float timeoutSec = _settings?.LlmRequestTimeoutSeconds ?? 0f;
            CancellationTokenSource timeoutCts = null;
            IDisposable timerHandle = null;
            CancellationToken effectiveCt = ct;
            try
            {
                if (timeoutSec > 0)
                {
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timerHandle = timeoutCts.CancelAfterSlim(
                        delayTimeSpan: TimeSpan.FromSeconds(value: timeoutSec), delayType: DelayType.Realtime);
                    effectiveCt = timeoutCts.Token;
                }

                LlmCompletionResult result =
                    await _llmClient.CompleteAsync(request: request, cancellationToken: effectiveCt);
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                if (result == null) return "";

                return LlmTurnFailure.ContentOrThrow(result: result, operation: "CoreAiChatService vision request");
            }
            catch (OperationCanceledException) when (timeoutSec > 0f && !ct.IsCancellationRequested)
            {
                throw new LlmOperationTimeoutException();
            }
            finally
            {
                timerHandle?.Dispose();
                timeoutCts?.Dispose();
            }
        }

        /// <summary>
        /// An idle/no-progress deadline on <paramref name="cts"/>: callers push the cancellation point
        /// out on every sign of progress (a streamed chunk, a tool-call start/finish) instead of covering
        /// a whole multi-step turn with one fixed budget. The source is cancelled once no
        /// <see cref="Rearm"/> has arrived for a full <c>timeoutSec</c> window.
        /// </summary>
        /// <remarks>
        /// Each <see cref="Rearm"/> disposes the previous timer and starts a fresh
        /// realtime player-loop timer for the full idle window. A lock serializes
        /// timer replacement with disposal; a failed re-arm is ignored so it cannot break the turn.
        /// </remarks>
        internal sealed class IdleTimeoutDeadline : IDisposable
        {
            /// <summary>
            /// Test seam (InternalsVisibleTo): when set, arms the deadline through this delegate instead of
            /// the real-time player-loop timer, so a test can drive the idle window from a virtual clock
            /// rather than wall time. Null means production behaviour; whoever sets it must reset it.
            /// </summary>
            internal static Func<Action, TimeSpan, IDisposable> SchedulerOverride;

            private readonly CancellationTokenSource _cts;
            private readonly TimeSpan _window;
            private readonly LlmRequestProgress _progress;
            private readonly object _gate = new();
            private IDisposable _handle;
            private bool _disposed;
            private long _generation;

            public IdleTimeoutDeadline(CancellationTokenSource cts, float timeoutSec, LlmRequestProgress progress)
            {
                _cts = cts;
                _window = TimeSpan.FromSeconds(value: timeoutSec);
                _progress = progress;
                if (_progress?.IsIdleDeadlineSuspended != true) _handle = Schedule();
            }

            public void Rearm()
            {
                try
                {
                    lock (_gate)
                    {
                        if (_disposed) return;
                        Interlocked.Increment(location: ref _generation);
                        _handle?.Dispose();
                        _handle = _progress?.IsIdleDeadlineSuspended == true ? null : Schedule();
                    }
                }
                catch
                {
                    // WHY: a failed re-arm must never break or cancel the turn.
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                    Interlocked.Increment(location: ref _generation);
                    _handle?.Dispose();
                    _handle = null;
                }
            }

            private IDisposable Schedule()
            {
                long generation = Interlocked.Read(location: ref _generation);
                long revision = _progress?.IdleRevision ?? 0;
                Action callback = () => OnDue(generation: generation, revision: revision);
                Func<Action, TimeSpan, IDisposable> scheduler = SchedulerOverride;
                return scheduler != null
                    ? scheduler(arg1: callback, arg2: _window)
                    : PlayerLoopTimer.StartNew(interval: _window, periodic: false, delayType: DelayType.Realtime,
                        playerLoopTiming: PlayerLoopTiming.Update, cancellationToken: CancellationToken.None,
                        timerCallback: state => ((Action)state)(), state: callback);
            }

            private void OnDue(long generation, long revision)
            {
                if (_progress == null) TryExpire(generation: generation);
                else _progress.TryExpireIdleDeadline(revision: revision, expire: () => TryExpire(generation: generation));
            }

            private bool TryExpire(long generation)
            {
                if (Interlocked.Read(location: ref _generation) != generation) return false;
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (AggregateException)
                {
                }

                return true;
            }
        }
    }
}
