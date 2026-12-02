using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using Cysharp.Threading.Tasks;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm.Gateway;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM
using LLMUnity;
#endif
using UnityEngine;
using IAgentMemoryStore = CoreAI.Ai.IAgentMemoryStore;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Registry of LLM clients used for role and profile routing.
    /// </summary>
    public sealed class LlmClientRegistry : ILlmClientRegistry, ILlmRoutingController, ILlmEndpointRegistry, ILlmPlayerEndpointRegistry,
        ILlmEndpointRegistryPersistenceStatus, ILlmEndpointThinkingController, ILlmEndpointCredentialController,
        ILlmEndpointPricingController, ILlmEndpointApiSurfaceController, ILlmEndpointAnthropicCacheController,
        IPlayerChatRoleStore, IDisposable
    {
        /// <inheritdoc />
        public string GetEndpointKey(string endpointId)
        {
            lock (_gate)
            {
                return _runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint)
                    ? endpoint.SessionApiKey
                    : "";
            }
        }

        internal bool HasEndpointCredential(string endpointId)
        {
            lock (_gate)
                return _runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint) &&
                    (!string.IsNullOrEmpty(value: endpoint.SessionApiKey) || !string.IsNullOrEmpty(value: endpoint.HostApiKey));
        }

        internal void SetEndpointRemember(string endpointId, bool remember)
        {
            lock (_gate)
            {
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint)) return;
                CoreAiDeviceKeys.SaveEndpoint(descriptor: endpoint.Descriptor, key: endpoint.SessionApiKey, remember: remember);
            }
        }

        internal string ResolveHostKeyForProbe(LlmEndpointDescriptor endpoint)
        {
            lock (_gate)
                return _runtimeEndpoints.TryGetValue(key: endpoint.EndpointId, value: out RuntimeEndpoint published) &&
                    CoreAiDeviceKeys.SameOrigin(first: published.Descriptor.BaseUrl, second: endpoint.BaseUrl) &&
                    !string.IsNullOrWhiteSpace(value: published.Descriptor.SecretReference) &&
                    _secretProvider.TryResolve(secretReference: published.Descriptor.SecretReference.Trim(), secret: out string key)
                    ? key ?? "" : "";
        }

        /// <inheritdoc />
        public void ForgetEndpointKey(string endpointId)
        {
            lock (_gate)
            {
                if (_pendingEndpoints.ContainsKey(key: endpointId))
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before forgetting its key.");
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint)) return;
                if (endpoint.ActivationTask != null && !endpoint.ActivationTask.IsCompleted)
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before forgetting its key.");
                if (endpoint.State == LlmEndpointLifecycleState.Ready && !string.IsNullOrEmpty(value: endpoint.SessionApiKey) &&
                    (endpoint.Client is not ILlmApiKeyController credentials || !credentials.SetApiKey(key: endpoint.HostApiKey)))
                    throw new InvalidOperationException(
                        message:
                        "This endpoint adapter cannot clear live credentials. Deactivate it before forgetting the key.");
                endpoint.SessionApiKey = "";
                endpoint.Descriptor.RequestCompatibility?.ForgetConfirmedSurface();
                endpoint.Descriptor.RequestCompatibility?.ForgetModelVerification();
                CoreAiDeviceKeys.ForgetEndpoint(descriptor: endpoint.Descriptor);
            }

            Changed?.Invoke();
        }

        /// <inheritdoc />
        public string PersistenceError { get; private set; } = "";

        /// <inheritdoc />
        public void SetEndpointThinking(string endpointId, LlmReasoningEffort effort)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                if (_pendingEndpoints.ContainsKey(key: endpointId))
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before changing Thinking.");
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint))
                    throw new KeyNotFoundException(message: "Unknown endpoint: " + endpointId);
                if (endpoint.ActivationTask != null && !endpoint.ActivationTask.IsCompleted)
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before changing Thinking.");
                if (endpoint.State == LlmEndpointLifecycleState.Ready &&
                    endpoint.Descriptor.Kind != LlmEndpointKind.Offline &&
                    (endpoint.Client is not ILlmThinkingController thinking || !thinking.SetThinking(effort: effort)))
                    throw new NotSupportedException(
                        message: "This endpoint adapter does not support live Thinking changes.");
                endpoint.Descriptor.ReasoningEffort = effort;
                endpoint.Descriptor.ReasoningMode = LlmReasoningMode.ProviderDefault;
            }

            SaveRuntimeState();
            Changed?.Invoke();
        }

        /// <summary>
        /// Changes and persists the HTTP API surface of an endpoint; a running endpoint uses it from its next
        /// request without reactivation.
        /// </summary>
        public void SetEndpointApiSurface(string endpointId, LlmApiSurface surface)
            => UpdateEndpointTransportSetting(endpointId: endpointId,
                apply: client => client is ILlmApiSurfaceController controller && controller.SetApiSurface(surface: surface),
                save: descriptor => descriptor.ApiSurface = surface);

        /// <inheritdoc />
        public void SetEndpointAnthropicPromptCache(string endpointId, AnthropicPromptCache policy)
            => UpdateEndpointTransportSetting(endpointId: endpointId,
                apply: client => client is ILlmAnthropicPromptCacheController controller &&
                    controller.SetAnthropicPromptCache(policy: policy),
                save: descriptor => descriptor.AnthropicPromptCache = policy);

        private void UpdateEndpointTransportSetting(string endpointId, Func<ILlmClient, bool> apply,
            Action<LlmEndpointDescriptor> save)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                if (_pendingEndpoints.ContainsKey(key: endpointId))
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before changing the HTTP setting.");
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint))
                    throw new KeyNotFoundException(message: "Unknown endpoint: " + endpointId);
                if (endpoint.ActivationTask != null && !endpoint.ActivationTask.IsCompleted)
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before changing the HTTP setting.");
                if (endpoint.State == LlmEndpointLifecycleState.Ready &&
                    endpoint.Descriptor.Kind != LlmEndpointKind.Offline &&
                    !apply(arg: endpoint.Client))
                    throw new NotSupportedException(
                        message: "This endpoint adapter does not support the requested HTTP setting.");
                save(obj: endpoint.Descriptor);
            }

            SaveRuntimeState();
            Changed?.Invoke();
        }

        /// <summary>Changes and persists optional USD-per-million token prices without reactivating the endpoint.</summary>
        public void SetEndpointPrices(string endpointId, double? inputPricePerMillion, double? outputPricePerMillion)
            => UpdateEndpointPrices(endpointId: endpointId, inputPricePerMillion: inputPricePerMillion,
                outputPricePerMillion: outputPricePerMillion, updateCachePrices: false, cacheRead: null, cacheWrite: null);

        /// <summary>Changes and persists standard and cache prices for a running endpoint.</summary>
        public void SetEndpointPrices(string endpointId, double? inputPricePerMillion, double? outputPricePerMillion,
            double? cacheRead, double? cacheWrite)
            => UpdateEndpointPrices(endpointId: endpointId, inputPricePerMillion: inputPricePerMillion,
                outputPricePerMillion: outputPricePerMillion, updateCachePrices: true, cacheRead: cacheRead, cacheWrite: cacheWrite);

        private void UpdateEndpointPrices(string endpointId, double? inputPricePerMillion, double? outputPricePerMillion,
            bool updateCachePrices, double? cacheRead, double? cacheWrite)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                if (_pendingEndpoints.ContainsKey(key: endpointId))
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before changing prices.");
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint))
                    throw new KeyNotFoundException(message: "Unknown endpoint: " + endpointId);
                if (endpoint.ActivationTask != null && !endpoint.ActivationTask.IsCompleted)
                    throw new InvalidOperationException(
                        message: "Wait for endpoint activation before changing prices.");
                if (!updateCachePrices)
                {
                    cacheRead = endpoint.Descriptor.CacheReadPricePerMillion;
                    cacheWrite = endpoint.Descriptor.CacheWritePricePerMillion;
                }
                CoreAiApiUsage.SetPrices(endpoint: endpointId, input: inputPricePerMillion,
                    output: outputPricePerMillion, cacheRead: cacheRead, cacheWrite: cacheWrite);
                endpoint.Descriptor.CacheReadPricePerMillion = cacheRead;
                endpoint.Descriptor.CacheWritePricePerMillion = cacheWrite;
                endpoint.Descriptor.InputPricePerMillion = inputPricePerMillion;
                endpoint.Descriptor.OutputPricePerMillion = outputPricePerMillion;
            }

            SaveRuntimeState();
            Changed?.Invoke();
        }

        private static void PublishEndpointPrices(LlmEndpointDescriptor descriptor)
        {
            CoreAiApiUsage.SetPrices(endpoint: descriptor.EndpointId, input: descriptor.InputPricePerMillion,
                output: descriptor.OutputPricePerMillion, cacheRead: descriptor.CacheReadPricePerMillion,
                cacheWrite: descriptor.CacheWritePricePerMillion);
        }

        /// <summary>Reserved diagnostic profile id reported when no routing rule matched.</summary>
        internal const string LegacyFallbackProfileId = "fallback";

        /// <summary>Bounded drain before an owned llama.cpp host is force-released (see release path).</summary>
        private const int OwnedHostDrainTimeoutMs = 120_000;

        /// <summary>Poll interval of the in-flight drain loop before an owned host is released.</summary>
        private const int DrainPollIntervalMs = 10;

        private readonly IGameLogger _logger;
        private readonly IAgentMemoryStore _memoryStore;
        private readonly ICoreAISettings _settings;
        private readonly ILlmEndpointRegistryStore _persistenceStore;
        private readonly ILlmEndpointClientFactory _endpointClientFactory;
        private readonly ILlmEndpointSecretProvider _secretProvider;
        private readonly IUnityGatewayClientBinding _gatewayBinding;
        private readonly object _gate = new();
        private readonly object _persistenceGate = new();
        private Dictionary<string, OpenAiHttpLlmSettings> _httpByProfileId = new(comparer: StringComparer.Ordinal);
        private Dictionary<string, LlmReasoningEffort> _reasoningByProfileId = new(comparer: StringComparer.Ordinal);
        private static readonly LlmProviderTemplateCatalog PricingProviders = new();
        private readonly Dictionary<string, (string Host, bool IsLocal, bool KeylessIsLocal)> _pricingOrigins =
            new(comparer: StringComparer.Ordinal);

        private ILlmClient _legacyFallback = new StubLlmClient();
        private LlmExecutionMode _legacyFallbackMode = LlmExecutionMode.Auto;
        private Dictionary<string, ILlmClient> _byProfileId = new(comparer: StringComparer.Ordinal);
        private Dictionary<string, int> _contextByProfileId = new(comparer: StringComparer.Ordinal);
        private Dictionary<string, int?> _maxOutputTokensByProfileId = new(comparer: StringComparer.Ordinal);
        private Dictionary<string, LlmExecutionMode> _modeByProfileId = new(comparer: StringComparer.Ordinal);
        private ILlmRouteResolver _routeResolver = new LlmRouteResolver(table: new LlmRouteTable());
        private bool _useManifestRouting;
        private readonly Dictionary<string, RuntimeEndpoint> _runtimeEndpoints = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, RuntimeEndpoint> _pendingEndpoints = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, LlmRuntimeProfile> _runtimeProfiles = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, string> _runtimeRoleProfiles = new(comparer: StringComparer.Ordinal);
        private string _playerChatRole = "";

        public string ReadPlayerChatRole()
        {
            lock (_gate) return _playerChatRole;
        }

        public string SavePlayerChatRole(string roleId)
        {
            ThrowIfDisposed();
            string role = roleId?.Trim() ?? "";
            lock (_gate)
            {
                if (_playerChatRole == role && string.IsNullOrEmpty(value: PersistenceError)) return "";
                _playerChatRole = role;
            }
            SaveRuntimeState();
            return string.IsNullOrEmpty(value: PersistenceError) ? "" :
                "Chat role selected for this session. " + PersistenceError;
        }
        private long _generation;
        private long _persistenceRevision;
        private long _persistedRevision;
        private bool _disposed;

        private sealed class RuntimeEndpoint
        {
            public LlmEndpointDescriptor Descriptor;
            public ILlmClient Client;
            public LlmEndpointLifecycleState State;
            public long Generation;
            public string Error = "";
            public int? ReadinessStatus;
            public bool? ProbeKeySent;
            public string SessionApiKey = "";
            public string HostApiKey = "";
            public bool? PendingRememberKey;
            public bool PendingChatSelection;
            public bool Restoring;
            public bool RetryStartupProbe;
            public Task<LlmEndpointSnapshot> ActivationTask;
            public CancellationTokenSource ActivationCancellation;
            public int InFlightRequests;
            public LlmExecutionMode Mode;
            public Func<Task> ReleaseOwnedHostAsync;
            public int ReleaseRequested;
            public Task HostReleaseTask;
        }

        private sealed class OwnedHostRelease
        {
            public RuntimeEndpoint Endpoint;
            public ILlmClient Client;
            public Task Activation;
            public TaskCompletionSource<bool> Completion;
        }

        private sealed class RoutingUnavailableClient : ILlmClient
        {
            private readonly string _profileId;
            private readonly string _detail;
            private readonly LlmEndpointDescriptor _endpoint;
            private readonly int? _readinessStatus;
            private readonly bool? _keySent;
            private readonly IGameLogger _logger;

            public RoutingUnavailableClient(string profileId, string detail = "", LlmEndpointDescriptor endpoint = null,
                int? readinessStatus = null, bool? keySent = null, IGameLogger logger = null)
            {
                _profileId = profileId ?? "";
                _detail = detail ?? "";
                _endpoint = endpoint;
                _readinessStatus = readinessStatus;
                _keySent = keySent;
                _logger = logger;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                string sentence = DescribeUnavailableRoute(profileId: _profileId, detail: _detail, endpoint: _endpoint,
                    readinessStatus: _readinessStatus, keySent: _keySent);
                if (_profileId.Length > 0)
                    _logger?.LogInfo(feature: GameLogFeature.Llm, message: "Chat route unavailable for profile '" + _profileId + "'.");
                // WHY the envelope: it marks the sentence as written for the player by CoreAI, so every chat shows
                // it (LlmErrorPresentation keeps authored text) instead of "no backend is configured" for a route
                // that is configured but dead.
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false,
                    Error = sentence,
                    ErrorCode = LlmErrorCode.RoutingError,
                    ProviderErrorBody = new Newtonsoft.Json.Linq.JObject
                    {
                        [propertyName: "error_code"] = "routing_unavailable",
                        [propertyName: "request_id"] = "local-routing",
                        [propertyName: "message"] = sentence
                    }.ToString(formatting: Formatting.None)
                });
            }
        }

        /// <summary>
        /// What a player reads when the endpoint chosen for a chat cannot answer: the endpoint's name and base URL
        /// (never the key), the reason, and what to do.
        /// </summary>
        internal static string DescribeUnavailableRoute(string profileId, string detail, LlmEndpointDescriptor endpoint,
            int? readinessStatus = null, bool? keySent = null)
        {
            string id = (profileId ?? "").Trim();
            if (id.Length == 0 && endpoint == null)
                return LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.RoutingError);
            if (endpoint == null)
                return "The endpoint chosen for this chat is not saved on this device any more. " +
                       "Open F2 AI Settings > Model and pick another endpoint.";

            string label = "The endpoint " + endpoint.DescribeForChatFailure();
            if (readinessStatus is 401 or 403 && !LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: endpoint.BaseUrl))
                return LlmErrorPresentation.DescribeAuthorizationRefusal(
                    subject: label, status: readinessStatus.Value, keySent: keySent);

            string reason = (detail ?? "").Trim().TrimEnd('.');
            // WHY: only an authorization refusal warrants suggesting that the player add a key.
            return LlmErrorPresentation.WithEndpointContext(endpoint: label,
                       message: (reason.Length > 0 ? reason : "The request did not complete") + ".",
                       keySent: keySent == true ? true : (bool?)null)
                   + " Open F2 AI Settings > Model to fix it or pick another endpoint.";
        }

        private sealed class EnvironmentSecretProvider : ILlmEndpointSecretProvider
        {
            public bool TryResolve(string secretReference, out string secret)
            {
                secret = string.IsNullOrWhiteSpace(value: secretReference)
                    ? ""
                    : Environment.GetEnvironmentVariable(variable: secretReference.Trim()) ?? "";
                return !string.IsNullOrEmpty(value: secret);
            }
        }

        private sealed class ActivatingEndpointClient : ILlmClient
        {
            private readonly RuntimeEndpoint _endpoint;
            private readonly LlmClientRegistry _registry;
            private readonly string _roleId;
            private readonly string _profileId;
            private readonly Task<LlmEndpointSnapshot> _activation;
            private readonly bool _retryStartupProbe;
            private readonly bool _supportsNativeTools;

            public ActivatingEndpointClient(
                LlmClientRegistry registry,
                string roleId,
                string profileId,
                RuntimeEndpoint endpoint)
            {
                _registry = registry;
                _endpoint = endpoint;
                _roleId = roleId;
                _profileId = profileId;
                _activation = endpoint.ActivationTask;
                _retryStartupProbe = endpoint.RetryStartupProbe;
                _supportsNativeTools = endpoint.Descriptor.Kind != LlmEndpointKind.Offline;
            }

            public bool SupportsNativeToolCallingForRole(string agentRoleId)
            {
                return _supportsNativeTools;
            }

            public bool SupportsSubAgentTokenBudget => true;

            public void ResolveRequestSettings(LlmCompletionRequest request)
            {
                // WHY: diagnostics may inspect a pending route without waiting for or restarting activation.
                _endpoint.Client?.ResolveRequestSettings(request: request);
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await AwaitWithoutCancellingSharedActivation(activation: _retryStartupProbe
                        ? _registry.RetryStartupProbe(runtime: _endpoint)
                        : _activation,
                    cancellationToken: cancellationToken);
                ILlmClient ready = ReadyClient(request: request);
                return await ready.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await AwaitWithoutCancellingSharedActivation(activation: _retryStartupProbe
                        ? _registry.RetryStartupProbe(runtime: _endpoint)
                        : _activation,
                    cancellationToken: cancellationToken);
                ILlmClient ready = ReadyClient(request: request);
                await foreach (LlmStreamChunk chunk in ready.CompleteStreamingAsync(request: request,
                                   cancellationToken: cancellationToken))
                    yield return chunk;
            }

            private ILlmClient ReadyClient(LlmCompletionRequest request)
            {
                LlmRoleRouteSnapshot captured = request?.CapturedRoute;
                if (captured == null)
                    return RequireBudgetSupport(client: _registry.ResolveClientForRole(roleId: _roleId,
                        explicitProfileId: _profileId), request: request);

                LlmRoleRouteSnapshot ready = _registry.ResolveRouteForRole(roleId: _roleId, explicitProfileId: _profileId);
                if (ready.Generation != captured.Generation || ready.EndpointId != captured.EndpointId ||
                    ready.Client is ActivatingEndpointClient ||
                    ready.Client.SupportsNativeToolCallingForRole(agentRoleId: _roleId) != _supportsNativeTools)
                    throw new LlmClientException(message: "The selected LLM route changed before it was ready. Retry the turn.",
                        errorCode: LlmErrorCode.BackendUnavailable);

                return RequireBudgetSupport(client: ready.Client, request: request);
            }

            private static ILlmClient RequireBudgetSupport(ILlmClient client, LlmCompletionRequest request)
            {
                if (request?.SubAgentTokenBudget != null && client?.SupportsSubAgentTokenBudget != true)
                    throw request.SubAgentTokenBudget.Reject(message: CoreAI.Ai.SubAgents.SubAgentTokenBudget.Unsupported);
                return client;
            }

            private static async Task AwaitWithoutCancellingSharedActivation(
                Task activation,
                CancellationToken cancellationToken)
            {
                // WHY: an await-based wait instead of a Task.Yield poll — polling hot-spins a
                // thread-pool worker for the entire activation when resumed off the Unity main thread.
                if (cancellationToken.CanBeCanceled && !activation.IsCompleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // WHY no RunContinuationsAsynchronously: this source is consumed by Task.WhenAny,
                    // whose internal continuation captures no synchronization context. With the flag,
                    // cancelling handed that continuation to the thread pool - which a WebGL player does
                    // not have - so cancelling a wait for endpoint activation parked the caller forever
                    // instead of throwing. Inline completion is safe here: the registration only
                    // completes a promise, and our own await (no ConfigureAwait(false)) posts back to
                    // the host loop.
                    TaskCompletionSource<bool> cancelled = new();
                    using CancellationTokenRegistration registration =
                        cancellationToken.Register(() => cancelled.TrySetResult(result: true));
                    await Task.WhenAny(activation, cancelled.Task);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                await activation;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private sealed class TrackedEndpointClient : ILlmClient, IDisposable
        {
            private readonly LlmClientRegistry _registry;
            private readonly RuntimeEndpoint _endpoint;
            private readonly long _generation;
            private readonly ILlmClient _client;

            private readonly LlmReasoningEffort _effort;

            public bool SupportsSubAgentTokenBudget => _client.SupportsSubAgentTokenBudget;

            public TrackedEndpointClient(LlmClientRegistry registry, RuntimeEndpoint endpoint, LlmReasoningEffort effort)
            {
                _effort = effort;
                _registry = registry;
                _endpoint = endpoint;
                _generation = endpoint.Generation;
                _client = endpoint.Client;
            }

            // WHY: the lease is taken when a request actually starts, never at resolve time.
            // RoutingLlmClient resolves a route just to read the tool contract or the context window
            // (SupportsNativeToolCallingForRole, ResolveContextWindowTokensForRole) and neither
            // executes nor disposes the handle, so a resolve-time lease never came back and the
            // endpoint drain waited forever.
            private sealed class RequestLease : IDisposable
            {
                private RuntimeEndpoint _endpoint;

                public RequestLease(LlmClientRegistry registry, RuntimeEndpoint endpoint, long generation)
                {
                    // WHY: retirement and lease admission must share one boundary; a metadata handle
                    // cannot resurrect a released host or silently enter a later generation.
                    lock (registry._gate)
                    {
                        if (registry._disposed || endpoint.ReleaseRequested != 0 ||
                            endpoint.Generation != generation || !endpoint.Descriptor.Active ||
                            endpoint.State != LlmEndpointLifecycleState.Ready ||
                            !registry._runtimeEndpoints.TryGetValue(key: endpoint.Descriptor.EndpointId,
                                value: out RuntimeEndpoint current) ||
                            !ReferenceEquals(objA: current, objB: endpoint))
                            throw new LlmClientException(
                                message: "The resolved LLM endpoint retired before request admission.",
                                errorCode: LlmErrorCode.BackendUnavailable);
                        _endpoint = endpoint;
                        Client = endpoint.Client;
                        Interlocked.Increment(location: ref endpoint.InFlightRequests);
                    }
                }

                internal ILlmClient Client { get; }

                public void Dispose()
                {
                    RuntimeEndpoint endpoint = Interlocked.Exchange(location1: ref _endpoint, value: null);
                    if (endpoint != null) Interlocked.Decrement(location: ref endpoint.InFlightRequests);
                }
            }

            public void Dispose()
            {
            }

            public bool SupportsNativeToolCallingForRole(string agentRoleId)
            {
                return _client.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId);
            }

            public void ResolveRequestSettings(LlmCompletionRequest request)
            {
                request.RouteReasoningEffort = _effort;
                _client.ResolveRequestSettings(request: request);
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                using RequestLease lease = new(registry: _registry, endpoint: _endpoint, generation: _generation);
                request.RouteReasoningEffort = _effort;
                return await lease.Client.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                using RequestLease lease = new(registry: _registry, endpoint: _endpoint, generation: _generation);
                request.RouteReasoningEffort = _effort;
                await foreach (LlmStreamChunk chunk in
                               lease.Client.CompleteStreamingAsync(request: request,
                                   cancellationToken: cancellationToken))
                    yield return chunk;
            }
        }

        /// <inheritdoc />
        public event Action Changed;

        /// <summary>Cancels endpoint activations owned by this registry scope.</summary>
        public void Dispose()
        {
            RuntimeEndpoint[] endpoints;
            CancellationTokenSource[] cancellations;
            OwnedHostRelease[] releases;
            ILlmClient[] ownedCandidates = null;
            try
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    _disposed = true;
                    endpoints = _runtimeEndpoints.Values.Concat(second: _pendingEndpoints.Values).Distinct().ToArray();
                    ownedCandidates = _byProfileId.Values.Concat(second: new[] { _legacyFallback })
                        .Concat(second: endpoints.Select(endpoint => endpoint.Client)).Distinct().ToArray();
                    _byProfileId.Clear();
                    _legacyFallback = new StubLlmClient();
                    cancellations = endpoints.Select(endpoint => endpoint.ActivationCancellation)
                        .Where(cancellation => cancellation != null).Distinct().ToArray();
                    releases = endpoints.Select(selector: PublishOwnedHostReleaseLocked).Where(work => work != null)
                        .ToArray();
                    foreach (RuntimeEndpoint endpoint in endpoints) endpoint.ActivationCancellation = null;
                    _pendingEndpoints.Clear();
                }

                // WHY: A replaceable activation's cancellation callback can throw or reenter the registry.
                // Publish every release first, then settle each callback outside the mutation lock.
                foreach (CancellationTokenSource cancellation in cancellations)
                    try
                    {
                        CancelAndDisposeActivation(cancellation: cancellation);
                    }
                    catch (Exception)
                    {
                        try
                        {
                            _logger.LogWarning(feature: GameLogFeature.Llm,
                                message: "Endpoint activation cancellation cleanup failed.");
                        }
                        catch
                        {
                        }
                    }

                foreach (OwnedHostRelease release in releases) ExecuteOwnedHostRelease(work: release);
            }
            finally
            {
                if (ownedCandidates != null)
                {
                    foreach (ILlmClient client in ownedCandidates) RetireOwnedGatewayClient(client: client);
                    Changed = null;
                }
            }
        }

        /// <summary>Throws when the registry scope has been disposed.</summary>
        private void ThrowIfDisposed()
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(LlmClientRegistry));
            }
        }

        /// <param name="logger">The logger value.</param>
        public LlmClientRegistry(
            IGameLogger logger,
            ICoreAISettings settings,
            IAgentMemoryStore memoryStore = null,
            ILlmEndpointRegistryStore persistenceStore = null,
            ILlmEndpointClientFactory endpointClientFactory = null,
            ILlmEndpointSecretProvider secretProvider = null)
            : this(logger: logger, settings: settings, memoryStore: memoryStore, persistenceStore: persistenceStore,
                endpointClientFactory: endpointClientFactory, secretProvider: secretProvider, gatewayBinding: null)
        {
        }

        /// <summary>Creates a registry with optional scope-owned server-managed client construction.</summary>
        internal LlmClientRegistry(IGameLogger logger, ICoreAISettings settings,
            IAgentMemoryStore memoryStore, ILlmEndpointRegistryStore persistenceStore,
            ILlmEndpointClientFactory endpointClientFactory, ILlmEndpointSecretProvider secretProvider,
            IUnityGatewayClientBinding gatewayBinding)
        {
            _logger = logger ?? throw new ArgumentNullException(paramName: nameof(logger));
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _memoryStore = memoryStore;
            _persistenceStore = persistenceStore;
            _endpointClientFactory =
                endpointClientFactory ??
                new LlmEndpointClientFactory(settings: settings, logger: logger, memoryStore: memoryStore);
            _secretProvider = secretProvider ?? new EnvironmentSecretProvider();
            _gatewayBinding = gatewayBinding;
            RestoreRuntimeState();
        }

        /// <summary>Legacy LLM client used when no route-specific client is available.</summary>
        public void SetLegacyFallback(ILlmClient legacy)
        {
            ThrowIfDisposed();
            ILlmClient retired;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(LlmClientRegistry));
                retired = _legacyFallback;
                _legacyFallback = legacy ?? new StubLlmClient();
                _legacyFallbackMode = _settings is CoreAISettingsAsset unitySettings
                    ? unitySettings.ExecutionMode
                    : LlmExecutionMode.Auto;
            }

            if (!ReferenceEquals(objA: retired, objB: legacy)) RetireOwnedGatewayClient(client: retired);
        }

        private void RetireOwnedGatewayClient(ILlmClient client)
        {
            if (client is not IOwnedGatewayClient owned || !owned.OwnsGatewayResources) return;
            try
            {
                owned.Dispose();
            }
            catch (Exception)
            {
                try
                {
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message: "Owned gateway retirement cleanup failed.");
                }
                catch
                {
                }
            }
        }

        /// <inheritdoc />
        public void ApplyManifest(LlmRoutingManifest manifest)
        {
            ApplyRouteTable(
                routeTable: manifest != null ? manifest.ToRouteTable() : null,
                profiles: manifest != null ? manifest.Profiles : null,
                enableRouting: manifest != null && manifest.EnableRoleRouting);
        }

        /// <summary>
        /// Applies a portable route table snapshot while using Unity profile entries only to build backend adapters.
        /// </summary>
        public void ApplyRouteTable(
            LlmRouteTable routeTable,
            IReadOnlyList<LlmBackendProfileEntry> profiles,
            bool enableRouting = true)
        {
            ThrowIfDisposed();
            List<ILlmClient> retired = new();
            try
            {
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(objectName: nameof(LlmClientRegistry));
                    if (!enableRouting || routeTable == null)
                    {
                        _useManifestRouting = false;
                        retired.AddRange(collection: _byProfileId.Values);
                        _byProfileId.Clear();
                        _contextByProfileId.Clear();
                        _maxOutputTokensByProfileId.Clear();
                        _modeByProfileId.Clear();
                        _httpByProfileId.Clear();
                        _reasoningByProfileId.Clear();
                        _routeResolver = new LlmRouteResolver(table: new LlmRouteTable());
                        return;
                    }

                    _useManifestRouting = true;
                    IReadOnlyList<string> validationErrors = routeTable.Validate();
                    foreach (string error in validationErrors)
                        _logger.LogWarning(feature: GameLogFeature.Llm, message: "LlmRoutingManifest: " + error);

                    _routeResolver = new LlmRouteResolver(table: routeTable);
                    _maxOutputTokensByProfileId = routeTable.ProfilesById().ToDictionary(
                        pair => pair.Key, pair => pair.Value.MaxOutputTokens, comparer: StringComparer.Ordinal);
                    _reasoningByProfileId = routeTable.ProfilesById().ToDictionary(
                        pair => pair.Key, pair => pair.Value.ReasoningEffort, comparer: StringComparer.Ordinal);
                    Dictionary<string, ILlmClient> newClients = new(comparer: StringComparer.Ordinal);
                    Dictionary<string, int> newContexts = new(comparer: StringComparer.Ordinal);
                    Dictionary<string, LlmExecutionMode> newModes = new(comparer: StringComparer.Ordinal);
                    Dictionary<string, OpenAiHttpLlmSettings> newHttp = new(comparer: StringComparer.Ordinal);
                    try
                    {
                        foreach (LlmBackendProfileEntry profile in profiles ?? Array.Empty<LlmBackendProfileEntry>())
                        {
                            if (string.IsNullOrWhiteSpace(value: profile?.profileId)) continue;
                            string id = profile.profileId.Trim();
                            if (newClients.ContainsKey(key: id)) continue;
                            ILlmClient client = BuildProfileClient(p: profile);
                            if (client == null) continue;
                            newClients[key: id] = client;
                            newContexts[key: id] = profile.contextWindowTokens < 256
                                ? CoreAISettings.DefaultContextWindowTokens
                                : profile.contextWindowTokens;
                            LlmExecutionMode profileMode = ResolveProfileMode(p: profile);
                            newModes[key: id] = profileMode;
                            if (profile.httpSettings != null && profileMode is LlmExecutionMode.ClientOwnedApi or
                                LlmExecutionMode.ClientLimited or LlmExecutionMode.ServerManagedApi)
                                newHttp[key: id] = profile.httpSettings;
                        }
                    }
                    catch
                    {
                        retired.AddRange(collection: newClients.Values);
                        throw;
                    }

                    HashSet<ILlmClient> retained = new(collection: newClients.Values);
                    retired.AddRange(
                        collection: _byProfileId.Values.Where(previous => !retained.Contains(item: previous)));
                    _byProfileId = newClients;
                    _contextByProfileId = newContexts;
                    _modeByProfileId = newModes;
                    _httpByProfileId = newHttp;
                }
            }
            finally
            {
                foreach (ILlmClient client in retired.Distinct()) RetireOwnedGatewayClient(client: client);
            }
        }

        /// <inheritdoc />
        public ILlmClient ResolveClientForRole(string roleId)
        {
            return ResolveClientForRole(roleId: roleId, explicitProfileId: "");
        }

        /// <inheritdoc />
        public ILlmClient ResolveClientForRole(string roleId, string explicitProfileId)
        {
            string role = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(LlmClientRegistry));
                string runtimeProfile =
                    ResolveEffectiveRuntimeProfileLocked(roleId: role, explicitProfileId: explicitProfileId);
                if (!string.IsNullOrEmpty(value: runtimeProfile) &&
                    TryResolveReadyRuntimeEndpointLocked(profileId: runtimeProfile,
                        endpoint: out RuntimeEndpoint endpoint, effectiveProfileId: out string servedProfile))
                    return new TrackedEndpointClient(registry: this, endpoint: endpoint,
                        effort: _runtimeProfiles[key: servedProfile].ReasoningEffort);

                if (!string.IsNullOrEmpty(value: runtimeProfile) &&
                    TryResolveActivatingRuntimeEndpointLocked(profileId: runtimeProfile,
                        endpoint: out RuntimeEndpoint activating))
                    return new ActivatingEndpointClient(registry: this, roleId: role, profileId: explicitProfileId,
                        endpoint: activating);

                if (!string.IsNullOrEmpty(value: runtimeProfile) &&
                    _byProfileId.TryGetValue(key: runtimeProfile, value: out ILlmClient explicitManifestClient))
                    return explicitManifestClient;

                if (!string.IsNullOrEmpty(value: runtimeProfile))
                {
                    RuntimeEndpoint unavailable = null;
                    if (_runtimeProfiles.TryGetValue(key: runtimeProfile, value: out LlmRuntimeProfile profile))
                        _runtimeEndpoints.TryGetValue(key: profile.EndpointId, value: out unavailable);
                    else _runtimeEndpoints.TryGetValue(key: runtimeProfile, value: out unavailable);
                    return new RoutingUnavailableClient(profileId: runtimeProfile, detail: unavailable?.Error ?? "",
                        endpoint: unavailable?.Descriptor, readinessStatus: unavailable?.ReadinessStatus,
                        keySent: unavailable?.ProbeKeySent, logger: _logger);
                }

                if (!_useManifestRouting || _byProfileId.Count == 0) return ResolveLegacyClient(roleId: role);

                LlmRouteResolution resolution = _routeResolver.Resolve(roleId: role);
                if (resolution.Found &&
                    _byProfileId.TryGetValue(key: resolution.Profile.ProfileId, value: out ILlmClient client))
                    return client;

                return ResolveLegacyClient(roleId: role);
            }
        }

        internal ILlmClient ResolveDefaultVisionProbeClient()
        {
            lock (_gate) return _legacyFallback;
        }

        private ILlmClient ResolveLegacyClient(string roleId)
        {
            if (roleId == BuiltInAgentRoleIds.Agent && _legacyFallback is OfflineLlmClient &&
                _settings is CoreAISettingsAsset settings && !settings.ShouldUseOfflineCustomResponse(roleId: roleId))
                return new RoutingUnavailableClient(profileId: "");
            return _legacyFallback;
        }

        public int ResolveContextWindowForRole(string roleId)
        {
            return ResolveContextWindowForRole(roleId: roleId, explicitProfileId: "");
        }

        /// <inheritdoc />
        public int ResolveContextWindowForRole(string roleId, string explicitProfileId)
        {
            ThrowIfDisposed();
            string role = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            lock (_gate)
                return ResolveContextWindowLocked(roleId: role, explicitProfileId: explicitProfileId,
                    isDefault: out _);
        }

        /// <summary>Effective window for the route and whether only the host default was available.</summary>
        private int ResolveContextWindowLocked(string roleId, string explicitProfileId, out bool isDefault)
        {
            isDefault = true;
            string runtimeProfile =
                ResolveEffectiveRuntimeProfileLocked(roleId: roleId, explicitProfileId: explicitProfileId);
            if (!string.IsNullOrEmpty(value: runtimeProfile) &&
                TryResolveReadyRuntimeEndpointLocked(profileId: runtimeProfile,
                    endpoint: out RuntimeEndpoint effectiveEndpoint, effectiveProfileId: out _))
            {
                isDefault = false;
                return effectiveEndpoint.Descriptor.ContextWindowTokens;
            }

            if (!string.IsNullOrEmpty(value: runtimeProfile) &&
                _runtimeProfiles.TryGetValue(key: runtimeProfile, value: out LlmRuntimeProfile profile) &&
                _runtimeEndpoints.TryGetValue(key: profile.EndpointId, value: out RuntimeEndpoint endpoint))
            {
                isDefault = false;
                return endpoint.Descriptor.ContextWindowTokens;
            }

            if (!string.IsNullOrEmpty(value: runtimeProfile) &&
                _contextByProfileId.TryGetValue(key: runtimeProfile, value: out int explicitContext))
            {
                if (explicitContext >= 256)
                {
                    isDefault = false;
                    return explicitContext;
                }
                return CoreAISettings.DefaultContextWindowTokens;
            }

            if (_useManifestRouting && _contextByProfileId.Count > 0)
            {
                LlmRouteResolution resolution = _routeResolver.Resolve(roleId: roleId);
                if (resolution.Found &&
                    _contextByProfileId.TryGetValue(key: resolution.Profile.ProfileId, value: out int ctx) &&
                    ctx >= 256)
                {
                    isDefault = false;
                    return ctx;
                }
            }

            return CoreAISettings.DefaultContextWindowTokens;
        }

        public LlmExecutionMode ResolveExecutionModeForRole(string roleId)
        {
            return ResolveExecutionModeForRole(roleId: roleId, explicitProfileId: "");
        }

        /// <inheritdoc />
        public LlmExecutionMode ResolveExecutionModeForRole(string roleId, string explicitProfileId)
        {
            ThrowIfDisposed();
            string profileId = ResolveProfileIdForRole(roleId: roleId, explicitProfileId: explicitProfileId);
            lock (_gate)
            {
                if (!string.IsNullOrEmpty(value: profileId) &&
                    TryResolveReadyRuntimeEndpointLocked(profileId: profileId,
                        endpoint: out RuntimeEndpoint effectiveEndpoint, effectiveProfileId: out _))
                    return effectiveEndpoint.Mode;

                if (_runtimeProfiles.TryGetValue(key: profileId, value: out LlmRuntimeProfile profile) &&
                    _runtimeEndpoints.TryGetValue(key: profile.EndpointId, value: out RuntimeEndpoint endpoint))
                    return endpoint.State == LlmEndpointLifecycleState.Ready
                        ? endpoint.Mode
                        : EndpointMode(kind: endpoint.Descriptor.Kind);

                return !string.IsNullOrEmpty(value: profileId) &&
                       _modeByProfileId.TryGetValue(key: profileId, value: out LlmExecutionMode mode)
                    ? mode
                    : _legacyFallbackMode;
            }
        }

        /// <inheritdoc />
        public LlmRoleRouteSnapshot ResolveRouteForRole(string roleId, string explicitProfileId)
        {
            // WHY: one _gate acquisition (Monitor is re-entrant) so a concurrent endpoint switch
            // cannot pair endpoint A's client with endpoint B's profile/context-window/mode.
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(LlmClientRegistry));
                string profileId = ResolveProfileIdForRole(roleId: roleId, explicitProfileId: explicitProfileId);
                long generation = 0;
                string endpointId = "";
                bool? supportsVision = null;
                CoreAISettingsAsset host = _settings as CoreAISettingsAsset;
                string model = host?.ModelName ?? "";
                string apiBaseUrl = host?.ApiBaseUrl ?? "";
                bool hasKey = !string.IsNullOrWhiteSpace(value: host?.ApiKey);
                if (!string.IsNullOrEmpty(value: profileId) &&
                    TryResolveReadyRuntimeEndpointLocked(profileId: profileId, endpoint: out RuntimeEndpoint served,
                        effectiveProfileId: out _))
                {
                    generation = served.Generation;
                    endpointId = served.Descriptor.EndpointId;
                    model = served.Descriptor.Model;
                    supportsVision = served.Descriptor.ResolveVision() == true;
                    apiBaseUrl = served.Descriptor.BaseUrl;
                    hasKey = served.SessionApiKey.Length > 0 || served.HostApiKey.Length > 0;
                }
                else if (!string.IsNullOrEmpty(value: profileId) &&
                         TryResolveActivatingRuntimeEndpointLocked(profileId: profileId,
                             endpoint: out RuntimeEndpoint activating))
                {
                    // WHY: a request that resolves while the endpoint is still activating must still be
                    // able to report health for the generation it will be served by; generation 0 would
                    // silently drop those reports.
                    generation = activating.Generation;
                    endpointId = activating.Descriptor.EndpointId;
                    model = activating.Descriptor.Model;
                    supportsVision = activating.Descriptor.ResolveVision() == true;
                    apiBaseUrl = activating.Descriptor.BaseUrl;
                    hasKey = activating.SessionApiKey.Length > 0 || activating.HostApiKey.Length > 0;
                }

                else if (_httpByProfileId.TryGetValue(key: profileId, value: out OpenAiHttpLlmSettings http))
                {
                    endpointId = profileId;
                    model = http.Model;
                    supportsVision = http.SupportsVision;
                    apiBaseUrl = http.ApiBaseUrl;
                    hasKey = !string.IsNullOrWhiteSpace(value: http.ApiKey);
                }

                LlmExecutionMode mode = ResolveExecutionModeForRole(roleId: roleId, explicitProfileId: explicitProfileId);
                string contextRole = string.IsNullOrWhiteSpace(value: roleId)
                    ? BuiltInAgentRoleIds.Agent : roleId.Trim();
                int contextWindow = ResolveContextWindowLocked(roleId: contextRole, explicitProfileId: explicitProfileId,
                    isDefault: out bool contextWindowIsDefault);
                (string pricingHost, bool localAddress, bool keylessIsLocal) = PricingOriginLocked(baseUrl: apiBaseUrl);
                bool local = mode == LlmExecutionMode.LocalModel || localAddress ||
                             (!hasKey && mode != LlmExecutionMode.ServerManagedApi && keylessIsLocal);

                return new LlmRoleRouteSnapshot
                {
                    Client = ResolveClientForRole(roleId: roleId, explicitProfileId: explicitProfileId),
                    ProfileId = profileId,
                    EndpointId = endpointId,
                    Model = model,
                    SupportsVision = supportsVision,
                    PricingHost = pricingHost,
                    IsLocal = local,
                    ContextWindowTokens = contextWindow,
                    ReportedContextWindowTokens = contextWindowIsDefault ? null : contextWindow,
                    MaxOutputTokens = generation == 0 && _byProfileId.ContainsKey(key: profileId) &&
                                      _maxOutputTokensByProfileId.TryGetValue(key: profileId, value: out int? cap)
                        ? cap
                        : null,
                    Mode = mode,
                    ReasoningEffort = generation == 0 && _byProfileId.ContainsKey(key: profileId) &&
                                      _reasoningByProfileId.TryGetValue(key: profileId, value: out LlmReasoningEffort effort)
                        ? effort
                        : LlmReasoningEffort.Default,
                    IsRouted = !string.IsNullOrEmpty(value: profileId) &&
                               (_runtimeProfiles.ContainsKey(key: profileId) ||
                                _byProfileId.ContainsKey(key: profileId)),
                    Generation = generation
                };
            }
        }

        private (string Host, bool IsLocal, bool KeylessIsLocal) PricingOriginLocked(string baseUrl)
        {
            if (string.IsNullOrEmpty(value: baseUrl)) return ("", false, false);
            if (_pricingOrigins.TryGetValue(key: baseUrl, value: out (string Host, bool IsLocal, bool KeylessIsLocal) value))
                return value;
            if (!Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute, result: out Uri uri))
                return ("", false, false);

            bool local = LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: baseUrl);
            value = (uri.IdnHost, local, !local && !PricingProviders.RequiresApiKey(baseUrl: baseUrl));
            if (_pricingOrigins.Count >= 64) _pricingOrigins.Clear();
            _pricingOrigins[key: baseUrl] = value;
            return value;
        }

        /// <inheritdoc />
        public void ReportRouteFailure(string profileId, long generation, LlmErrorCode errorCode, string error)
        {
            ThrowIfDisposed();
            string profile = profileId?.Trim() ?? "";
            if (profile.Length == 0 ||
                string.Equals(a: profile, b: LegacyFallbackProfileId, comparisonType: StringComparison.Ordinal)) return;

            bool changed = false;
            lock (_gate)
            {
                if (_runtimeProfiles.TryGetValue(key: profile, value: out LlmRuntimeProfile runtimeProfile) &&
                    _runtimeEndpoints.TryGetValue(key: runtimeProfile.EndpointId, value: out RuntimeEndpoint runtime) &&
                    runtime.State == LlmEndpointLifecycleState.Ready &&
                    generation != 0 && runtime.Generation == generation)
                {
                    // WHY (generation check): a late completion from a replaced endpoint must not mark
                    // or clear its successor's health — only reports from the serving generation count.
                    // Unknown generation (0, e.g. a request that resolved while activating) is dropped
                    // rather than treated as a wildcard that could mutate an unrelated generation.
                    // WHY: the endpoint stays Ready so traffic still flows and a transient outage
                    // needs no manual re-activation, but the failure must be visible on the snapshot —
                    // otherwise the UI keeps reporting a healthy endpoint whose key expired mid-session.
                    string note = errorCode == LlmErrorCode.None
                        ? ""
                        : string.IsNullOrWhiteSpace(value: error)
                            ? $"Degraded: {errorCode}."
                            : $"Degraded: {errorCode}: {error.Trim()}";
                    if (!string.Equals(a: runtime.Error, b: note, comparisonType: StringComparison.Ordinal))
                    {
                        runtime.Error = note;
                        changed = true;
                    }
                }
            }

            if (changed) Changed?.Invoke();
        }

        public string ResolveProfileIdForRole(string roleId)
        {
            return ResolveProfileIdForRole(roleId: roleId, explicitProfileId: "");
        }

        /// <inheritdoc />
        public string ResolveProfileIdForRole(string roleId, string explicitProfileId)
        {
            ThrowIfDisposed();
            string role = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            lock (_gate)
            {
                string runtimeProfile =
                    ResolveEffectiveRuntimeProfileLocked(roleId: role, explicitProfileId: explicitProfileId);
                if (!string.IsNullOrEmpty(value: runtimeProfile))
                {
                    if (TryResolveReadyRuntimeEndpointLocked(profileId: runtimeProfile, endpoint: out _,
                            effectiveProfileId: out string effectiveProfileId))
                        return effectiveProfileId;

                    return runtimeProfile;
                }

                if (!_useManifestRouting || _byProfileId.Count == 0) return LegacyFallbackProfileId;

                LlmRouteResolution resolution = _routeResolver.Resolve(roleId: role);
                if (resolution.Found && _byProfileId.ContainsKey(key: resolution.Profile.ProfileId))
                    return resolution.Profile.ProfileId;

                return LegacyFallbackProfileId;
            }
        }

        /// <inheritdoc />
        /// <summary>Detects vision on a specific ready endpoint and persists evidence for that model identity.</summary>
        public async Task<bool?> DetectEndpointVisionAsync(string endpointId, CancellationToken cancellationToken)
        {
            RuntimeEndpoint runtime;
            string identity;
            lock (_gate)
            {
                if (!_runtimeEndpoints.TryGetValue(key: endpointId ?? "", value: out runtime) ||
                    runtime.State != LlmEndpointLifecycleState.Ready || runtime.Descriptor.Kind == LlmEndpointKind.Offline)
                    throw new InvalidOperationException(message: "Select a saved, ready model endpoint before detecting vision.");
                identity = runtime.Descriptor.GetVisionIdentity();
                bool? currentVerdict = runtime.Descriptor.ResolveVision();
                if (currentVerdict.HasValue) return currentVerdict;
            }

            bool? result = await Vision.VisionSelfProbe.ProbeClientAsync(client: runtime.Client,
                timeoutSeconds: 8, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.HasValue) return null;
            lock (_gate)
            {
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint current) ||
                    !ReferenceEquals(objA: current, objB: runtime) || current.Descriptor.GetVisionIdentity() != identity)
                    return null;
                if (current.Descriptor.VisionEvidenceIdentity != identity)
                    current.Descriptor.VisionMetadata = null;
                current.Descriptor.VisionEvidenceIdentity = identity;
                current.Descriptor.VisionProbeResult = result;
            }
            SaveRuntimeState();
            return result;
        }

        public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                return _runtimeEndpoints.Values.Select(selector: ToSnapshot).ToArray();
            }
        }

        /// <summary>Returns a replacement while the published endpoint continues to serve requests.</summary>
        public LlmEndpointSnapshot GetPendingEndpoint(string endpointId)
        {
            lock (_gate)
                return _pendingEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint pending)
                    ? ToSnapshot(runtime: pending) : null;
        }

        /// <inheritdoc />
        public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                return _runtimeProfiles.Values.Select(selector: FileLlmEndpointRegistryStore.CloneProfile).ToArray();
            }
        }

        /// <inheritdoc />
        public Task<LlmEndpointSnapshot> AddOrUpdateEndpointAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey = null,
            CancellationToken cancellationToken = default)
        {
            return SaveEndpointAsync(descriptor: descriptor, sessionApiKey: sessionApiKey, rememberKey: null,
                useForChat: false, cancellationToken: cancellationToken);
        }

        public Task<LlmEndpointSnapshot> SavePlayerEndpointAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
            bool rememberKey, bool useForChat, CancellationToken cancellationToken = default)
        {
            return SaveEndpointAsync(descriptor: descriptor, sessionApiKey: sessionApiKey, rememberKey: rememberKey,
                useForChat: useForChat, cancellationToken: cancellationToken);
        }

        internal Task<LlmEndpointSnapshot> SaveEndpointAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
            bool? rememberKey, bool useForChat, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (descriptor == null || descriptor.Validate().Count > 0)
                throw new ArgumentException(message: descriptor == null
                    ? "Endpoint descriptor is null."
                    : string.Join(separator: " ", values: descriptor.Validate()));

            if (descriptor.Kind == LlmEndpointKind.HttpOpenAi && string.IsNullOrWhiteSpace(value: descriptor.Model))
                throw new ArgumentException(message: "HTTP endpoint model is required.", paramName: nameof(descriptor));

            string id = descriptor.EndpointId.Trim();
            LlmEndpointDescriptor copy = FileLlmEndpointRegistryStore.CloneDescriptor(source: descriptor);
            RuntimeEndpoint runtime;
            RuntimeEndpoint replacedRuntime = null;
            Task<LlmEndpointSnapshot> activationToAwait;
            LlmEndpointSnapshot immediateSnapshot;
            CancellationTokenSource supersededPendingActivation = null;
            CancellationTokenSource supersededRuntimeActivation = null;
            lock (_gate)
            {
                string effectiveSessionApiKey = sessionApiKey;
                _runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint published);
                bool sameOrigin = published != null && CoreAiDeviceKeys.SameOrigin(first: published.Descriptor.BaseUrl,
                    second: copy.BaseUrl);
                if (rememberKey.HasValue)
                    copy.SecretReference = sameOrigin ? published.Descriptor.SecretReference : "";
                if (effectiveSessionApiKey == null)
                {
                    RuntimeEndpoint credentialSource = null;
                    if (_pendingEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint existingPending))
                        credentialSource = existingPending;
                    else if (_runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint existingRuntime))
                        credentialSource = existingRuntime;

                    effectiveSessionApiKey = credentialSource != null &&
                                             CoreAiDeviceKeys.SameOrigin(first: credentialSource.Descriptor.BaseUrl,
                                                 second: copy.BaseUrl) &&
                                             string.Equals(
                                                 a: credentialSource.Descriptor.SecretReference?.Trim() ?? "",
                                                 b: copy.SecretReference?.Trim() ?? "",
                                                 comparisonType: StringComparison.Ordinal)
                        ? credentialSource.SessionApiKey
                        : "";
                }

                bool sameCredential = sameOrigin && published.SessionApiKey == effectiveSessionApiKey;
                copy.CredentialRevision = sameCredential ? published.Descriptor.CredentialRevision : "";
                copy.PlayerKeyExpected = sameCredential && published.Descriptor.PlayerKeyExpected;
                if (rememberKey.HasValue && copy.Kind == LlmEndpointKind.HttpOpenAi)
                {
                    if (string.IsNullOrEmpty(value: copy.CredentialRevision))
                        copy.CredentialRevision = Guid.NewGuid().ToString(format: "N");
                    copy.PlayerKeyExpected = !string.IsNullOrEmpty(value: effectiveSessionApiKey) &&
                                             !LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: copy.BaseUrl);
                }

                if (copy.Kind == LlmEndpointKind.HttpOpenAi)
                {
                    bool sameBackend = published != null && published.Descriptor.Kind == copy.Kind &&
                                       published.Descriptor.BaseUrl == copy.BaseUrl &&
                                       published.Descriptor.Model == copy.Model &&
                                       published.Descriptor.DeclaredApiSurface == copy.DeclaredApiSurface &&
                                       published.Descriptor.SecretReference == copy.SecretReference &&
                                       published.SessionApiKey == effectiveSessionApiKey;
                    copy.RequestCompatibility = sameBackend ? published.Descriptor.RequestCompatibility : null;
                    copy.RequestCompatibility ??= new OpenAiRequestCompatibility();
                    if (sameBackend && !SameEndpointDraft(first: published.Descriptor, second: copy))
                    {
                        copy.RequestCompatibility = copy.RequestCompatibility.Copy();
                        copy.RequestCompatibility.ForgetModelVerification();
                    }
                    LlmConnectionVerification test = descriptor.PassedConnectionTest;
                    if (test != null)
                    {
                        string key = effectiveSessionApiKey;
                        if (string.IsNullOrEmpty(value: key) && !string.IsNullOrWhiteSpace(value: copy.SecretReference))
                            _secretProvider.TryResolve(secretReference: copy.SecretReference, secret: out key);
                        LlmApiSurface surface = LlmEndpointClientFactory.ResolveReadinessSurface(descriptor: copy);
                        if (test.Matches(baseUrl: copy.BaseUrl, model: copy.Model, key: key, surface: surface))
                        {
                            if (ReferenceEquals(objA: copy.RequestCompatibility, objB: published?.Descriptor.RequestCompatibility))
                                copy.RequestCompatibility = copy.RequestCompatibility.Copy();
                            copy.RequestCompatibility.VerifyModel(surface: surface, source: "Test connection",
                                atUtc: test.VerifiedAtUtc, replace: true, notify: false);
                        }
                    }
                }

                bool playerSave = rememberKey.HasValue || useForChat;
                if (_pendingEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint pending) && !playerSave &&
                    pending.ActivationTask != null && !pending.ActivationTask.IsCompleted &&
                    DescriptorFingerprint(descriptor: pending.Descriptor) == DescriptorFingerprint(descriptor: copy) &&
                    string.Equals(a: pending.SessionApiKey, b: effectiveSessionApiKey ?? "",
                        comparisonType: StringComparison.Ordinal))
                    return AwaitActivationForCallerAsync(activation: pending.ActivationTask,
                        cancellationToken: cancellationToken);

                if (_runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint currentRuntime) && !playerSave &&
                    currentRuntime.ActivationTask != null && !currentRuntime.ActivationTask.IsCompleted &&
                    DescriptorFingerprint(descriptor: currentRuntime.Descriptor) ==
                    DescriptorFingerprint(descriptor: copy) &&
                    string.Equals(a: currentRuntime.SessionApiKey, b: effectiveSessionApiKey ?? "",
                        comparisonType: StringComparison.Ordinal))
                    return AwaitActivationForCallerAsync(activation: currentRuntime.ActivationTask,
                        cancellationToken: cancellationToken);

                if (_pendingEndpoints.TryGetValue(key: id, value: out pending))
                    supersededPendingActivation = pending.ActivationCancellation;

                if (_runtimeEndpoints.TryGetValue(key: id, value: out currentRuntime) &&
                    currentRuntime.ActivationTask != null && !currentRuntime.ActivationTask.IsCompleted)
                    supersededRuntimeActivation = currentRuntime.ActivationCancellation;

                runtime = new RuntimeEndpoint
                {
                    Descriptor = copy,
                    Client = new StubLlmClient(),
                    Generation = Interlocked.Increment(location: ref _generation),
                    State = LlmEndpointLifecycleState.Inactive,
                    SessionApiKey = effectiveSessionApiKey ?? "",
                    Mode = EndpointMode(kind: copy.Kind)
                };
                TrackRequestCompatibility(runtime: runtime, existing: published);
                bool stageReplacement = copy.Active &&
                                        _runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint existing) &&
                                        existing.Descriptor.Active && existing.State == LlmEndpointLifecycleState.Ready;
                if (stageReplacement)
                {
                    runtime.PendingRememberKey = rememberKey;
                    runtime.PendingChatSelection = useForChat;
                    _pendingEndpoints[key: id] = runtime;
                }
                else
                {
                    if (rememberKey.HasValue)
                        CoreAiDeviceKeys.SaveEndpoint(descriptor: copy, key: runtime.SessionApiKey, remember: rememberKey.Value);
                    // WHY: publishing directly can evict a Ready endpoint whose activation already
                    // completed; nothing else observes that instance again, so its owned llama.cpp
                    // host (server/VRAM/GameObject) must be released here or it leaks.
                    if (_runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint evicted) &&
                        !ReferenceEquals(objA: evicted, objB: runtime))
                        replacedRuntime = evicted;

                    _runtimeEndpoints[key: id] = runtime;
                    _pendingEndpoints.Remove(key: id);
                    PublishEndpointPrices(descriptor: copy);
                }

                if (!_runtimeProfiles.ContainsKey(key: id))
                    _runtimeProfiles[key: id] = new LlmRuntimeProfile
                    {
                        ProfileId = id,
                        DisplayName = descriptor.DisplayName,
                        EndpointId = id
                    };
                else if (string.Equals(a: _runtimeProfiles[key: id].EndpointId, b: id,
                             comparisonType: StringComparison.Ordinal))
                    _runtimeProfiles[key: id].DisplayName = descriptor.DisplayName;

                if (!stageReplacement && useForChat) SetPlayerRouteLocked(profileId: PlayerProfileLocked(endpoint: copy));
                if (!stageReplacement)
                {
                    SaveRuntimeState();
                    RetireDeviceCredential(previous: replacedRuntime, next: runtime);
                }
                if (copy.Active || copy.KeepWarm)
                    runtime.ActivationTask =
                        BeginActivationLocked(runtime: runtime, cancellationToken: cancellationToken);

                // WHY: snapshot under the lock — State/Error/Descriptor flags mutate in place under
                // _gate elsewhere, so snapshotting outside can observe a torn Active/State pair.
                activationToAwait = runtime.ActivationTask;
                immediateSnapshot = activationToAwait == null ? ToSnapshot(runtime: runtime) : null;
            }

            CancelSupersededActivation(cancellation: supersededPendingActivation);
            CancelSupersededActivation(cancellation: supersededRuntimeActivation);
            RequestOwnedHostRelease(runtime: replacedRuntime);
            Changed?.Invoke();
            return activationToAwait != null
                ? AwaitActivationForCallerAsync(activation: activationToAwait, cancellationToken: cancellationToken)
                : Task.FromResult(result: immediateSnapshot);
        }

        /// <inheritdoc />
        public Task<LlmEndpointSnapshot> SetEndpointActiveAsync(
            string endpointId,
            bool active,
            bool keepWarm = false,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeEndpoint runtime;
            RuntimeEndpoint release = null;
            RuntimeEndpoint pendingRelease = null;
            Task<LlmEndpointSnapshot> activationToAwait;
            LlmEndpointSnapshot immediateSnapshot;
            OwnedHostRelease releaseWork;
            OwnedHostRelease pendingReleaseWork;
            CancellationTokenSource releaseCancellation = null;
            CancellationTokenSource pendingCancellation = null;
            lock (_gate)
            {
                string id = endpointId?.Trim() ?? "";
                if (!_runtimeEndpoints.TryGetValue(key: id, value: out runtime))
                    throw new KeyNotFoundException(message: "Unknown endpoint: " + endpointId);

                runtime.Descriptor.Active = active;
                runtime.Descriptor.KeepWarm = keepWarm;
                if (!active && !keepWarm)
                {
                    if (_pendingEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint pending))
                    {
                        pendingCancellation = pending.ActivationCancellation;
                        pending.ActivationCancellation = null;
                        _pendingEndpoints.Remove(key: id);
                        pendingRelease = pending;
                    }

                    releaseCancellation = runtime.ActivationCancellation;
                    runtime.ActivationCancellation = null;
                    runtime.State = LlmEndpointLifecycleState.Inactive;
                    runtime.Error = "";
                    release = runtime;
                }
                else if (runtime.State != LlmEndpointLifecycleState.Ready)
                {
                    if (runtime.ActivationTask == null || runtime.ActivationTask.IsCompleted)
                    {
                        runtime.Generation = Interlocked.Increment(location: ref _generation);
                        runtime.ActivationTask =
                            BeginActivationLocked(runtime: runtime, cancellationToken: cancellationToken);
                    }
                }

                // WHY: publish retirement before reactivation can reuse this mutable endpoint.
                pendingReleaseWork = PublishOwnedHostReleaseLocked(runtime: pendingRelease);
                releaseWork = PublishOwnedHostReleaseLocked(runtime: release);

                // WHY: snapshot under the lock — see AddOrUpdateEndpointAsync.
                activationToAwait = runtime.ActivationTask != null && !runtime.ActivationTask.IsCompleted
                    ? runtime.ActivationTask
                    : null;
                immediateSnapshot = activationToAwait == null ? ToSnapshot(runtime: runtime) : null;
            }

            try
            {
                try
                {
                    CancelAndDisposeActivation(cancellation: pendingCancellation);
                }
                finally
                {
                    CancelAndDisposeActivation(cancellation: releaseCancellation);
                }
            }
            finally
            {
                ExecuteOwnedHostRelease(work: pendingReleaseWork);
                ExecuteOwnedHostRelease(work: releaseWork);
            }

            SaveRuntimeState();
            Changed?.Invoke();
            return activationToAwait != null
                ? AwaitActivationForCallerAsync(activation: activationToAwait, cancellationToken: cancellationToken)
                : Task.FromResult(result: immediateSnapshot);
        }

        /// <inheritdoc />
        public Task<bool> RemoveEndpointAsync(
            string endpointId,
            LlmEndpointRemovalMode mode = LlmEndpointRemovalMode.Drain,
            string replacementEndpointId = null,
            CancellationToken cancellationToken = default)
        {
            (bool removed, _) = RemoveEndpoint(endpointId: endpointId, mode: mode,
                replacementEndpointId: replacementEndpointId, cancellationToken: cancellationToken);
            return Task.FromResult(result: removed);
        }

        internal (bool Removed, string PersistenceProblem) RemovePlayerEndpoint(string endpointId,
            CancellationToken cancellationToken) => RemoveEndpoint(endpointId: endpointId, mode: LlmEndpointRemovalMode.Drain,
                replacementEndpointId: null, cancellationToken: cancellationToken);

        private (bool Removed, string PersistenceProblem) RemoveEndpoint(string endpointId, LlmEndpointRemovalMode mode,
            string replacementEndpointId, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            bool removed;
            RuntimeEndpoint release = null;
            RuntimeEndpoint pendingRelease = null;
            CancellationTokenSource runtimeActivation = null;
            CancellationTokenSource pendingActivation = null;
            if (mode == LlmEndpointRemovalMode.CancelInFlight)
                // WHY: this registry cannot prove cancellation of tracked in-flight calls; the
                // contract requires an unambiguous rejection instead of a false-success or a
                // "false" that is indistinguishable from "endpoint not found".
                throw new NotSupportedException(
                    message: "LlmClientRegistry cannot cancel tracked in-flight requests. " +
                             "Use LlmEndpointRemovalMode.Drain instead.");

            string persistenceProblem = "";
            lock (_gate)
            {
                string id = endpointId?.Trim() ?? "";
                string replacementId = replacementEndpointId?.Trim() ?? "";
                if (!string.IsNullOrEmpty(value: replacementId) &&
                    (string.Equals(a: id, b: replacementId, comparisonType: StringComparison.Ordinal) ||
                     !_runtimeEndpoints.ContainsKey(key: replacementId)))
                    throw new KeyNotFoundException(message: "Unknown replacement endpoint: " + replacementEndpointId);

                if (_runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint runtime))
                {
                    runtimeActivation = runtime.ActivationCancellation;
                    release = runtime;
                }

                if (_pendingEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint pending))
                {
                    pendingActivation = pending.ActivationCancellation;
                    _pendingEndpoints.Remove(key: id);
                    pendingRelease = pending;
                }

                removed = _runtimeEndpoints.Remove(key: id);
                foreach (string profileId in _runtimeProfiles.Values
                             .Where(p => string.Equals(a: p.EndpointId, b: id,
                                 comparisonType: StringComparison.Ordinal))
                             .Select(p => p.ProfileId).ToArray())
                    if (!string.IsNullOrEmpty(value: replacementId))
                    {
                        _runtimeProfiles[key: profileId].EndpointId = replacementId;
                    }
                    else
                    {
                        _runtimeProfiles.Remove(key: profileId);
                        foreach (string role in _runtimeRoleProfiles
                                     .Where(pair => string.Equals(a: pair.Value, b: profileId,
                                         comparisonType: StringComparison.Ordinal))
                                     .Select(pair => pair.Key).ToArray())
                            _runtimeRoleProfiles.Remove(key: role);
                    }
                if (removed)
                {
                    SaveRuntimeState();
                    persistenceProblem = PersistenceError;
                    if (persistenceProblem.Length == 0 && _persistenceStore != null)
                        CoreAiDeviceKeys.ForgetEndpoint(descriptor: release.Descriptor);
                }
            }

            CancelSupersededActivation(cancellation: pendingActivation);
            CancelSupersededActivation(cancellation: runtimeActivation);
            RequestOwnedHostRelease(runtime: pendingRelease);
            RequestOwnedHostRelease(runtime: release);

            if (removed) Changed?.Invoke();
            return (removed, persistenceProblem);
        }

        /// <inheritdoc />
        public void AddOrUpdateProfile(LlmRuntimeProfile profile)
        {
            ThrowIfDisposed();
            if (profile == null || profile.Validate().Count > 0)
                throw new ArgumentException(message: profile == null
                    ? "Profile is null."
                    : string.Join(separator: " ", values: profile.Validate()));

            lock (_gate)
            {
                if (!_runtimeEndpoints.ContainsKey(key: profile.EndpointId))
                    throw new KeyNotFoundException(message: "Unknown endpoint: " + profile.EndpointId);

                _runtimeProfiles[key: profile.ProfileId.Trim()] =
                    FileLlmEndpointRegistryStore.CloneProfile(source: profile);
            }

            SaveRuntimeState();
            Changed?.Invoke();
        }

        /// <inheritdoc />
        public bool RemoveProfile(string profileId, string replacementProfileId = null)
        {
            ThrowIfDisposed();
            bool removed;
            lock (_gate)
            {
                string id = profileId?.Trim() ?? "";
                string replacementId = replacementProfileId?.Trim() ?? "";
                if (!string.IsNullOrEmpty(value: replacementId) &&
                    (string.Equals(a: id, b: replacementId, comparisonType: StringComparison.Ordinal) ||
                     !_runtimeProfiles.ContainsKey(key: replacementId)))
                    throw new KeyNotFoundException(message: "Unknown replacement profile: " + replacementProfileId);

                removed = _runtimeProfiles.Remove(key: id);
                foreach (string role in (removed
                             ? _runtimeRoleProfiles.Where(pair => pair.Value == id)
                             : Enumerable.Empty<KeyValuePair<string, string>>())
                         .Select(pair => pair.Key).ToArray())
                    if (string.IsNullOrEmpty(value: replacementId))
                        _runtimeRoleProfiles.Remove(key: role);
                    else
                        _runtimeRoleProfiles[key: role] = replacementId;
            }

            if (removed)
            {
                SaveRuntimeState();
                Changed?.Invoke();
            }

            return removed;
        }

        /// <inheritdoc />
        public void AssignRoleProfile(string rolePattern, string profileId, int sortOrder = 0)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                string profile = profileId?.Trim() ?? "";
                if (!_runtimeProfiles.ContainsKey(key: profile))
                    throw new KeyNotFoundException(message: "Unknown profile: " + profileId);

                _runtimeRoleProfiles[key: string.IsNullOrWhiteSpace(value: rolePattern) ? "*" : rolePattern.Trim()] =
                    profile;
            }

            SaveRuntimeState();
            Changed?.Invoke();
        }

        /// <inheritdoc />
        public bool ClearRoleProfile(string rolePattern)
        {
            ThrowIfDisposed();
            bool removed;
            lock (_gate)
            {
                string role = string.IsNullOrWhiteSpace(value: rolePattern) ? "*" : rolePattern.Trim();
                removed = _runtimeRoleProfiles.Remove(key: role);
            }

            if (removed)
            {
                SaveRuntimeState();
                Changed?.Invoke();
            }

            return removed;
        }

        /// <inheritdoc />
        public string GetRoleProfile(string roleId)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                return ResolveRuntimeProfileIdLocked(roleId: roleId, explicitProfileId: "");
            }
        }

        public void SelectPlayerEndpoint(string endpointId)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                string profileId = "";
                if (!string.IsNullOrEmpty(value: endpointId))
                {
                    if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint runtime))
                        throw new KeyNotFoundException(message: "Unknown endpoint: " + endpointId);
                    profileId = PlayerProfileLocked(endpoint: runtime.Descriptor);
                }
                SetPlayerRouteLocked(profileId: profileId);
            }

            SaveRuntimeState();
            Changed?.Invoke();
        }

        public string GetRoleProfileOverride(string rolePattern)
        {
            ThrowIfDisposed();
            lock (_gate)
                return _runtimeRoleProfiles.TryGetValue(key: rolePattern, value: out string profile) ? profile : "";
        }

        public void SelectRoleEndpoint(string roleId, string endpointId)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(value: roleId) || roleId.Contains(value: "*"))
                throw new ArgumentException(message: "Choose one chat role.", paramName: nameof(roleId));
            if (string.IsNullOrEmpty(value: endpointId))
            {
                ClearRoleProfile(rolePattern: roleId);
                return;
            }

            lock (_gate)
            {
                if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint runtime))
                    throw new KeyNotFoundException(message: "Unknown endpoint: " + endpointId);
                _runtimeRoleProfiles[key: roleId.Trim()] = PlayerProfileLocked(endpoint: runtime.Descriptor);
            }
            SaveRuntimeState();
            Changed?.Invoke();
        }

        private string PlayerProfileLocked(LlmEndpointDescriptor endpoint)
        {
            string id = endpoint.EndpointId;
            if (_runtimeProfiles.TryGetValue(key: id, value: out LlmRuntimeProfile named) && named.EndpointId == id)
                return id;
            string prefix = id + "-player";
            string profileId = prefix;
            for (int suffix = 2; _runtimeProfiles.TryGetValue(key: profileId, value: out LlmRuntimeProfile existing); suffix++)
            {
                if (existing.EndpointId == id) return profileId;
                profileId = prefix + "-" + suffix.ToString(provider: System.Globalization.CultureInfo.InvariantCulture);
            }
            _runtimeProfiles[key: profileId] = new LlmRuntimeProfile
                { ProfileId = profileId, DisplayName = endpoint.DisplayName, EndpointId = id };
            return profileId;
        }

        private void SetPlayerRouteLocked(string profileId)
        {
            foreach (string role in new[] { "*", BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.SmartChat })
                if (string.IsNullOrEmpty(value: profileId)) _runtimeRoleProfiles.Remove(key: role);
                else _runtimeRoleProfiles[key: role] = profileId;
        }

        internal string ResolveRuntimeChatEndpointId(string roleId, string explicitProfileId)
        {
            lock (_gate)
            {
                string profileId = ResolveEffectiveRuntimeProfileLocked(roleId: roleId,
                    explicitProfileId: explicitProfileId);
                if (TryResolveReadyRuntimeEndpointLocked(profileId: profileId, endpoint: out RuntimeEndpoint ready,
                        effectiveProfileId: out _)) return ready.Descriptor.EndpointId;
                return _runtimeProfiles.TryGetValue(key: profileId, value: out LlmRuntimeProfile profile)
                    ? profile.EndpointId
                    : profileId;
            }
        }

        private string ResolveEffectiveRuntimeProfileLocked(string roleId, string explicitProfileId)
        {
            string profile = ResolveRuntimeProfileIdLocked(roleId: roleId, explicitProfileId: explicitProfileId);
            if (!string.Equals(a: roleId, b: BuiltInAgentRoleIds.Agent, comparisonType: StringComparison.Ordinal) ||
                !string.IsNullOrWhiteSpace(value: explicitProfileId) ||
                !_runtimeRoleProfiles.TryGetValue(key: "*", value: out string defaultProfile) ||
                profile == defaultProfile || TryResolveReadyRuntimeEndpointLocked(profileId: profile,
                    endpoint: out _, effectiveProfileId: out _) || _byProfileId.ContainsKey(key: profile)) return profile;

            if (TryResolveReadyRuntimeEndpointLocked(profileId: defaultProfile, endpoint: out _, effectiveProfileId: out _) ||
                _byProfileId.ContainsKey(key: defaultProfile)) return defaultProfile;
            return !IsRuntimeProfileUsableLocked(profileId: profile) && IsRuntimeProfileUsableLocked(profileId: defaultProfile)
                ? defaultProfile : profile;
        }

        private bool IsRuntimeProfileUsableLocked(string profileId)
        {
            return TryResolveReadyRuntimeEndpointLocked(profileId: profileId, endpoint: out _, effectiveProfileId: out _) ||
                   TryResolveActivatingRuntimeEndpointLocked(profileId: profileId, endpoint: out _) ||
                   _byProfileId.ContainsKey(key: profileId);
        }

        private string ResolveRuntimeProfileIdLocked(string roleId, string explicitProfileId)
        {
            string explicitId = explicitProfileId?.Trim() ?? "";
            if (!string.IsNullOrEmpty(value: explicitId))
                // WHY: "fallback" is the reserved diagnostic id reported when no route matched.
                // Retry decorators echo the annotated request back with it as an explicit profile;
                // unless a real profile with that name exists it must re-resolve like "no explicit
                // profile" instead of routing every retry to RoutingUnavailableClient.
                if (!string.Equals(a: explicitId, b: LegacyFallbackProfileId,
                        comparisonType: StringComparison.Ordinal) ||
                    _runtimeProfiles.ContainsKey(key: explicitId) ||
                    _byProfileId.ContainsKey(key: explicitId))
                    return explicitId;

            string role = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            if (_runtimeRoleProfiles.TryGetValue(key: role, value: out string profile)) return profile;

            // WHY: AssignRoleProfile documents pattern keys; "npc.*" must match "npc.guard".
            // Exact match wins above; here the longest wildcard prefix wins, with bare "*" as the
            // zero-length prefix that matches every role.
            string bestProfile = "";
            int bestPrefixLength = -1;
            foreach (KeyValuePair<string, string> assignment in _runtimeRoleProfiles)
            {
                string pattern = assignment.Key;
                if (!pattern.EndsWith(value: "*", comparisonType: StringComparison.Ordinal)) continue;

                string prefix = pattern.Substring(startIndex: 0, length: pattern.Length - 1);
                if (prefix.Length > bestPrefixLength &&
                    role.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal))
                {
                    bestProfile = assignment.Value;
                    bestPrefixLength = prefix.Length;
                }
            }

            return bestPrefixLength >= 0 ? bestProfile : "";
        }

        private bool TryResolveReadyRuntimeEndpointLocked(
            string profileId,
            out RuntimeEndpoint endpoint,
            out string effectiveProfileId)
        {
            endpoint = null;
            effectiveProfileId = "";
            HashSet<string> visited = new(comparer: StringComparer.Ordinal);
            Queue<string> pending = new();
            pending.Enqueue(item: profileId);
            while (pending.Count > 0)
            {
                string candidate = pending.Dequeue();
                if (!visited.Add(item: candidate) ||
                    !_runtimeProfiles.TryGetValue(key: candidate, value: out LlmRuntimeProfile profile)) continue;

                if (_runtimeEndpoints.TryGetValue(key: profile.EndpointId, value: out RuntimeEndpoint runtime) &&
                    runtime.Descriptor.Active && runtime.State == LlmEndpointLifecycleState.Ready &&
                    runtime.Client != null)
                {
                    endpoint = runtime;
                    effectiveProfileId = candidate;
                    return true;
                }

                foreach (string fallback in profile.FallbackProfileIds ?? Array.Empty<string>())
                    if (!string.IsNullOrWhiteSpace(value: fallback))
                        pending.Enqueue(item: fallback.Trim());
            }

            return false;
        }

        private bool TryResolveActivatingRuntimeEndpointLocked(
            string profileId,
            out RuntimeEndpoint endpoint)
        {
            endpoint = null;
            HashSet<string> visited = new(comparer: StringComparer.Ordinal);
            Queue<string> pending = new();
            pending.Enqueue(item: profileId);
            while (pending.Count > 0)
            {
                string candidate = pending.Dequeue();
                if (!visited.Add(item: candidate) ||
                    !_runtimeProfiles.TryGetValue(key: candidate, value: out LlmRuntimeProfile profile)) continue;

                if (_runtimeEndpoints.TryGetValue(key: profile.EndpointId, value: out RuntimeEndpoint runtime) &&
                    runtime.Descriptor.Active && (runtime.RetryStartupProbe ||
                    (runtime.ActivationTask != null && !runtime.ActivationTask.IsCompleted &&
                     runtime.State is LlmEndpointLifecycleState.StartingNative or LlmEndpointLifecycleState.WaitingForHttp)))
                {
                    endpoint = runtime;
                    return true;
                }

                foreach (string fallback in profile.FallbackProfileIds ?? Array.Empty<string>())
                    if (!string.IsNullOrWhiteSpace(value: fallback))
                        pending.Enqueue(item: fallback.Trim());
            }

            return false;
        }

        private Task<LlmEndpointSnapshot> RetryStartupProbe(RuntimeEndpoint runtime)
        {
            lock (_gate)
            {
                if (!_disposed && runtime.RetryStartupProbe && runtime.Descriptor.Active &&
                    _runtimeEndpoints.TryGetValue(key: runtime.Descriptor.EndpointId, value: out RuntimeEndpoint current) &&
                    ReferenceEquals(objA: runtime, objB: current))
                {
                    runtime.RetryStartupProbe = false;
                    runtime.ActivationTask = BeginActivationLocked(runtime: runtime, cancellationToken: CancellationToken.None);
                }

                return runtime.ActivationTask;
            }
        }

        private Task<LlmEndpointSnapshot> BeginActivationLocked(
            RuntimeEndpoint runtime,
            CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(value: runtime.Descriptor.SecretReference))
            {
                string secretReference = runtime.Descriptor.SecretReference.Trim();
                if (_secretProvider.TryResolve(secretReference: secretReference, secret: out string resolvedSecret))
                    runtime.HostApiKey = resolvedSecret ?? "";

                if (runtime.Restoring && string.IsNullOrWhiteSpace(value: runtime.SessionApiKey) &&
                    string.IsNullOrWhiteSpace(value: runtime.HostApiKey) &&
                    !LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: runtime.Descriptor.BaseUrl))
                {
                    runtime.Error = $"Waiting for the host to provide endpoint secret '{secretReference}'.";
                    return null;
                }
            }

            Task priorHostRelease = runtime.HostReleaseTask;
            runtime.ActivationCancellation?.Dispose();
            runtime.ActivationCancellation = new CancellationTokenSource();
            runtime.ReleaseRequested = 0;
            runtime.State = runtime.Descriptor.Kind == LlmEndpointKind.LlmUnity
                ? LlmEndpointLifecycleState.StartingNative
                : LlmEndpointLifecycleState.WaitingForHttp;
            runtime.Error = "";
            runtime.ReadinessStatus = null;
            runtime.ProbeKeySent = null;
            return ActivateAfterHostReleaseAsync(
                runtime: runtime,
                priorHostRelease: priorHostRelease,
                cancellationToken: runtime.ActivationCancellation.Token);
        }

        private async Task<LlmEndpointSnapshot> ActivateAfterHostReleaseAsync(
            RuntimeEndpoint runtime,
            Task priorHostRelease,
            CancellationToken cancellationToken)
        {
            if (priorHostRelease != null) await priorHostRelease;

            cancellationToken.ThrowIfCancellationRequested();
            return await ActivateRuntimeAsync(runtime: runtime, cancellationToken: cancellationToken);
        }

        private async Task<LlmEndpointSnapshot> ActivateRuntimeAsync(
            RuntimeEndpoint runtime,
            CancellationToken cancellationToken)
        {
            LlmEndpointClientActivation activation = null;
            Exception failure = null;
            string apiKey = string.IsNullOrEmpty(value: runtime.SessionApiKey) ? runtime.HostApiKey : runtime.SessionApiKey;
            try
            {
                activation = await BuildRuntimeClientAsync(
                    descriptor: runtime.Descriptor, sessionApiKey: apiKey,
                    cancellationToken: cancellationToken, restored: runtime.Restoring);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (Monitor.IsEntered(obj: _gate))
                // WHY: a synchronously-completing factory keeps this method inline inside
                // BeginActivationLocked's caller, which holds _gate; yielding here keeps the publish
                // epilogue (persistence write and the Changed event into UI subscribers) out of that
                // lock so subscribers can never observe or re-enter the registry mid-mutation.
                await Task.Yield();

            RuntimeEndpoint replacedGeneration = null;
            bool releaseActivation = false;
            ILlmClient unpublishedClient = null;
            LlmEndpointSnapshot snapshot;
            lock (_gate)
            {
                runtime.ReleaseOwnedHostAsync = activation?.ReleaseOwnedHostAsync;
                string id = runtime.Descriptor.EndpointId;
                bool isPublished = _runtimeEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint current) &&
                                   ReferenceEquals(objA: current, objB: runtime);
                bool isPending = _pendingEndpoints.TryGetValue(key: id, value: out RuntimeEndpoint pending) &&
                                 ReferenceEquals(objA: pending, objB: runtime);
                if (isPending && failure == null && !_disposed && !cancellationToken.IsCancellationRequested &&
                    runtime.PendingRememberKey.HasValue && (runtime.Descriptor.Active || runtime.Descriptor.KeepWarm))
                    try
                    {
                        CoreAiDeviceKeys.SaveEndpoint(descriptor: runtime.Descriptor, key: runtime.SessionApiKey,
                            remember: runtime.PendingRememberKey.Value);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                runtime.RetryStartupProbe = isPublished && runtime.Restoring &&
                                            failure is LlmEndpointReadinessException { IsTransient: true };
                runtime.Restoring = false;
                if (!isPublished && !isPending)
                {
                    releaseActivation = true;
                    snapshot = ToSnapshot(runtime: runtime);
                }
                else if (_disposed || cancellationToken.IsCancellationRequested ||
                         failure is OperationCanceledException ||
                         (!runtime.Descriptor.Active && !runtime.Descriptor.KeepWarm))
                {
                    runtime.State = LlmEndpointLifecycleState.Inactive;
                    runtime.Error = "";
                    releaseActivation = true;
                    if (isPending) _pendingEndpoints.Remove(key: id);

                    snapshot = ToSnapshot(runtime: runtime);
                }
                else if (failure != null)
                {
                    runtime.Client = new StubLlmClient();
                    runtime.State = LlmEndpointLifecycleState.Failed;
                    runtime.Error = failure.Message;
                    if (failure is LlmEndpointReadinessException readiness)
                    {
                        runtime.ReadinessStatus = readiness.StatusCode;
                        runtime.ProbeKeySent = !string.IsNullOrWhiteSpace(value: apiKey);
                    }
                    releaseActivation = true;
                    if (isPending) _pendingEndpoints.Remove(key: id);

                    snapshot = ToSnapshot(runtime: runtime);
                }
                else
                {
                    runtime.Client = activation?.Client ?? new StubLlmClient();
                    runtime.Mode = activation?.Mode ?? EndpointMode(kind: runtime.Descriptor.Kind);
                    runtime.State = LlmEndpointLifecycleState.Ready;
                    runtime.Error = "";
                    if (isPending)
                    {
                        replacedGeneration = current;
                        _runtimeEndpoints[key: id] = runtime;
                        _pendingEndpoints.Remove(key: id);
                        if (runtime.PendingChatSelection)
                            SetPlayerRouteLocked(profileId: PlayerProfileLocked(endpoint: runtime.Descriptor));
                        // WHY: A staged descriptor must not change accounting while the previous client still serves requests.
                        PublishEndpointPrices(descriptor: runtime.Descriptor);
                    }

                    snapshot = ToSnapshot(runtime: runtime);
                }

                if (releaseActivation) unpublishedClient = activation?.Client;
            }

            RetireOwnedGatewayClient(client: unpublishedClient);
            if (releaseActivation) RequestOwnedHostRelease(runtime: runtime);

            RequestOwnedHostRelease(runtime: replacedGeneration);

            if (failure == null)
            {
                SaveRuntimeState();
                RetireDeviceCredential(previous: replacedGeneration, next: runtime);
            }

            Changed?.Invoke();
            return snapshot;
        }

        private void RequestOwnedHostRelease(RuntimeEndpoint runtime)
        {
            OwnedHostRelease work;
            lock (_gate)
            {
                work = PublishOwnedHostReleaseLocked(runtime: runtime);
            }

            ExecuteOwnedHostRelease(work: work);
        }

        private OwnedHostRelease PublishOwnedHostReleaseLocked(RuntimeEndpoint runtime)
        {
            if (runtime == null || runtime.ReleaseRequested != 0) return null;
            runtime.ReleaseRequested = 1;
            TaskCompletionSource<bool> completion = new();
            runtime.HostReleaseTask = completion.Task;
            return new OwnedHostRelease
            {
                // WHY: reactivation can replace ActivationTask after publication; release must await its retired generation.
                Endpoint = runtime, Client = runtime.Client,
                Activation = runtime.ActivationTask, Completion = completion
            };
        }

        private void ExecuteOwnedHostRelease(OwnedHostRelease work)
        {
            if (work == null) return;
            RetireOwnedGatewayClient(client: work.Client);
            _ = CompleteOwnedHostReleaseAsync(work: work);
        }

        /// <summary>
        /// Cancels an activation that an endpoint update or removal superseded. Runs after the registry
        /// mutation lock exits; a host cancellation callback that throws is logged and never propagated.
        /// <para>
        /// WHY: a token callback runs synchronously inside <see cref="CancellationTokenSource.Cancel()"/>.
        /// Called under the lock, a throwing callback aborted the update or removal half-way, so a removed
        /// endpoint stayed registered and its owned host was never released; a reentrant callback ran
        /// against half-mutated registry state. Dispose already settled cancellations this way.
        /// </para>
        /// </summary>
        private void CancelSupersededActivation(CancellationTokenSource cancellation)
        {
            if (cancellation == null) return;

            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // WHY: registry disposal may have cancelled and disposed the same source first.
            }
            catch (Exception ex)
            {
                try
                {
                    _logger.LogWarning(feature: GameLogFeature.Llm,
                        message: "Endpoint activation cancellation callback failed: " + ex.GetType().Name);
                }
                catch
                {
                    // WHY: a failing logger must not reintroduce the abort this method exists to prevent.
                }
            }
        }

        private static void CancelAndDisposeActivation(CancellationTokenSource cancellation)
        {
            if (cancellation == null) return;
            try
            {
                cancellation.Cancel();
            }
            finally
            {
                cancellation.Dispose();
            }
        }

        private async Task CompleteOwnedHostReleaseAsync(OwnedHostRelease work)
        {
            try
            {
                await ReleaseOwnedHostAfterDrainAsync(work: work);
                work.Completion.TrySetResult(result: true);
            }
            catch (Exception ex)
            {
                work.Completion.TrySetException(exception: ex);
            }
        }

        private async Task ReleaseOwnedHostAfterDrainAsync(OwnedHostRelease work)
        {
            RuntimeEndpoint runtime = work.Endpoint;
            Task activation = work.Activation;
            if (runtime.ReleaseOwnedHostAsync == null && activation != null && !activation.IsCompleted)
                try
                {
                    await activation;
                }
                catch
                {
                }

            // WHY: take the release delegate BEFORE draining. With nothing to release the drain is pure
            // waiting, and on WebGL that wait never ends (no threads, no timers), so HostReleaseTask never
            // completes and the next activation — which awaits it — leaves the endpoint in WaitingForHttp
            // forever.
            RetireOwnedGatewayClient(client: runtime.Client);
            Func<Task> release = Interlocked.Exchange(location1: ref runtime.ReleaseOwnedHostAsync, value: null);
            if (release == null) return;

            int drainWaitedMs = 0;
            while (Volatile.Read(location: ref runtime.InFlightRequests) > 0)
            {
                if (drainWaitedMs >= OwnedHostDrainTimeoutMs)
                {
                    // WHY: an SSE stream that never completes would otherwise hold the llama.cpp host
                    // (VRAM, GameObject) forever AND hang any later re-activation that awaits this
                    // release. Forcing the release after a bounded drain is the lesser harm.
                    _logger.LogWarning(
                        feature: GameLogFeature.Llm,
                        message:
                        $"LlmClientRegistry: forcing owned host release for '{runtime.Descriptor?.EndpointId}' " +
                        $"after {OwnedHostDrainTimeoutMs / 1000}s drain timeout with " +
                        $"{Volatile.Read(location: ref runtime.InFlightRequests)} request(s) still tracked.");
                    break;
                }

                // WHY: paced poll instead of Task.Yield — there is no completion source for the in-flight
                // counter, and a yield loop hot-spins a worker for long SSE streams. UniTask.Delay (not
                // Task.Delay) because Task.Delay needs System.Threading.Timer, which does not exist on
                // WebGL/Emscripten and would never resume there.
                await UniTask.Delay(millisecondsDelay: DrainPollIntervalMs, delayType: DelayType.Realtime);
                drainWaitedMs += DrainPollIntervalMs;
            }

            try
            {
                await release();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    feature: GameLogFeature.Llm,
                    message: "LlmClientRegistry: owned endpoint host release failed: " + ex.Message);
            }
        }

        private static string DescriptorFingerprint(LlmEndpointDescriptor descriptor)
        {
            return JsonConvert.SerializeObject(value: descriptor, formatting: Formatting.None);
        }

        private static bool SameEndpointDraft(LlmEndpointDescriptor first, LlmEndpointDescriptor second)
        {
            JObject a = JObject.FromObject(o: first);
            JObject b = JObject.FromObject(o: second);
            a.Remove(propertyName: nameof(LlmEndpointDescriptor.RequestCompatibility));
            b.Remove(propertyName: nameof(LlmEndpointDescriptor.RequestCompatibility));
            return JToken.DeepEquals(t1: a, t2: b);
        }

        private async Task<LlmEndpointClientActivation> BuildRuntimeClientAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            CancellationToken cancellationToken, bool restored)
        {
            LlmEndpointClientActivation activation = restored
                ? await _endpointClientFactory.RestoreAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                    cancellationToken: cancellationToken)
                : await _endpointClientFactory.ActivateAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                    cancellationToken: cancellationToken);
            return activation ?? new LlmEndpointClientActivation
            {
                Client = new StubLlmClient(),
                Mode = EndpointMode(kind: descriptor.Kind)
            };
        }

        private static LlmExecutionMode EndpointMode(LlmEndpointKind kind)
        {
            return kind == LlmEndpointKind.LlmUnity
                ? LlmExecutionMode.LocalModel
                : kind == LlmEndpointKind.Offline
                    ? LlmExecutionMode.Offline
                    : LlmExecutionMode.ClientOwnedApi;
        }

        private static async Task<LlmEndpointSnapshot> AwaitActivationForCallerAsync(
            Task<LlmEndpointSnapshot> activation,
            CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled) return await activation;

            cancellationToken.ThrowIfCancellationRequested();
            // WHY no RunContinuationsAsynchronously: see AwaitWithoutCancellingSharedActivation. The
            // flag combined with Task.WhenAny is exactly the pair that dies in a WebGL player, and this
            // is the endpoint-activation cancellation path the old guard allowlist described as "not
            // reproduced in production, so left alone".
            TaskCompletionSource<bool> cancelled = new();
            using CancellationTokenRegistration registration =
                cancellationToken.Register(() => cancelled.TrySetResult(result: true));
            Task completed = await Task.WhenAny(activation, cancelled.Task);
            if (completed == cancelled.Task) cancellationToken.ThrowIfCancellationRequested();

            LlmEndpointSnapshot snapshot = await activation;
            cancellationToken.ThrowIfCancellationRequested();
            return snapshot;
        }

        private static LlmEndpointSnapshot ToSnapshot(RuntimeEndpoint runtime)
        {
            string verified = runtime.Descriptor.RequestCompatibility?.DescribeModelVerification(
                surface: LlmEndpointClientFactory.ResolveReadinessSurface(descriptor: runtime.Descriptor)) ?? "";
            return new LlmEndpointSnapshot
            {
                Descriptor = FileLlmEndpointRegistryStore.CloneDescriptor(source: runtime.Descriptor),
                State = runtime.State,
                Generation = runtime.Generation,
                ModelVerified = runtime.Descriptor.Kind != LlmEndpointKind.HttpOpenAi || verified.Length > 0,
                ModelVerification = verified,
                Error = runtime.Error,
                InFlightRequests = Volatile.Read(location: ref runtime.InFlightRequests)
            };
        }

        private void RestoreRuntimeState()
        {
            LlmEndpointRegistryState state = _persistenceStore?.Load();
            if (state == null) return;

            // WHY: BeginActivationLocked requires _gate; the constructor is the only caller and an
            // activation continuation can re-enter registry state on another thread immediately.
            lock (_gate)
            {
                RestoreRuntimeStateLocked(state: state);
            }
        }

        private void RestoreRuntimeStateLocked(LlmEndpointRegistryState state)
        {
            _playerChatRole = state.PlayerChatRole?.Trim() ?? "";
            foreach (LlmEndpointDescriptor descriptor in state.Endpoints ?? Array.Empty<LlmEndpointDescriptor>())
            {
                if (descriptor == null || descriptor.Validate().Count > 0) continue;

                LlmEndpointDescriptor copy = FileLlmEndpointRegistryStore.CloneDescriptor(source: descriptor);
                if (copy.Kind == LlmEndpointKind.HttpOpenAi)
                    copy.RequestCompatibility ??= new OpenAiRequestCompatibility();
                RuntimeEndpoint restored = new()
                {
                    Descriptor = copy,
                    SessionApiKey = CoreAiDeviceKeys.Get(id: CoreAiDeviceKeys.EndpointSlot(descriptor: copy)),
                    Client = new StubLlmClient(),
                    State = LlmEndpointLifecycleState.Inactive,
                    Generation = Interlocked.Increment(location: ref _generation),
                    Mode = EndpointMode(kind: copy.Kind)
                };
                TrackRequestCompatibility(runtime: restored);
                _runtimeEndpoints[key: copy.EndpointId] = restored;
                PublishEndpointPrices(descriptor: copy);
            }

            foreach (LlmRuntimeProfile profile in state.Profiles ?? Array.Empty<LlmRuntimeProfile>())
            {
                if (profile == null || profile.Validate().Count > 0 ||
                    !_runtimeEndpoints.ContainsKey(key: profile.EndpointId))
                    continue;

                _runtimeProfiles[key: profile.ProfileId.Trim()] =
                    FileLlmEndpointRegistryStore.CloneProfile(source: profile);
            }

            foreach (LlmPersistedRoleProfile assignment in
                     state.RoleProfiles ?? Array.Empty<LlmPersistedRoleProfile>())
            {
                string pattern = assignment?.RolePattern?.Trim() ?? "";
                string profileId = assignment?.ProfileId?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(value: pattern) && _runtimeProfiles.ContainsKey(key: profileId))
                    _runtimeRoleProfiles[key: pattern] = profileId;
            }

            // WHY: Explicit Offline suppresses all hosts. A legacy backend waiting for its own key must not
            // block a separately selected HTTP endpoint whose device credential was remembered by the player.
            CoreAISettingsAsset offlineCheck = _settings as CoreAISettingsAsset;
            bool waitingForLegacyKey = offlineCheck?.UseOffline == true && !offlineCheck.HasExplicitOfflineSession &&
                                       offlineCheck.PendingKeyBackend != null;
            string savedPlayerProfile = ResolveRuntimeProfileIdLocked(roleId: BuiltInAgentRoleIds.Agent,
                explicitProfileId: "");
            string savedPlayerEndpoint = _runtimeProfiles.TryGetValue(key: savedPlayerProfile,
                value: out LlmRuntimeProfile savedProfile) ? savedProfile.EndpointId : "";
            bool restorePlayerChoice = offlineCheck?.UseOffline == true && !offlineCheck.HasExplicitOfflineSession &&
                                       _runtimeEndpoints.TryGetValue(key: savedPlayerEndpoint,
                                           value: out RuntimeEndpoint savedDefault) &&
                                       (savedDefault.Descriptor.Kind == LlmEndpointKind.HttpOpenAi ||
                                        (_runtimeRoleProfiles.TryGetValue(key: "*", value: out string wildcard) &&
                                         wildcard == savedPlayerProfile &&
                                         _runtimeRoleProfiles.ContainsKey(key: BuiltInAgentRoleIds.Agent)));
            if (offlineCheck?.UseOffline == true && !waitingForLegacyKey && !restorePlayerChoice)
            {
                LogRestoredRoute(profileId: savedPlayerProfile, endpointId: savedPlayerEndpoint);
                return;
            }

            foreach (RuntimeEndpoint endpoint in _runtimeEndpoints.Values)
            {
                if (restorePlayerChoice && endpoint.Descriptor.Kind != LlmEndpointKind.HttpOpenAi &&
                    endpoint.Descriptor.EndpointId != savedPlayerEndpoint) continue;
                if (!endpoint.Descriptor.Active && !endpoint.Descriptor.KeepWarm) continue;

                // WHY: a player save with Remember off deliberately stores no credential. Re-probing a keyed
                // remote endpoint with no secret reference and no resolved host/session key on reload would send
                // an empty key and contradict that save, so such a saved-but-unselected endpoint stays inactive
                // until the player enters the key or activates it. Local/keyless routes need no secret, a
                // remembered key is already available, and a selected chat route stays active keyless so the
                // provider - not the client - decides whether it needs a key.
                bool servesSelectedRoute = _runtimeRoleProfiles.Values.Any(profileId =>
                    _runtimeProfiles.TryGetValue(key: profileId, value: out LlmRuntimeProfile profile) &&
                    profile.EndpointId == endpoint.Descriptor.EndpointId);
                bool hasCredential = !string.IsNullOrWhiteSpace(value: endpoint.Descriptor.SecretReference) ||
                                     !string.IsNullOrWhiteSpace(value: endpoint.HostApiKey) ||
                                     !string.IsNullOrWhiteSpace(value: endpoint.SessionApiKey);
                if (endpoint.Descriptor.PlayerKeyExpected &&
                    !LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: endpoint.Descriptor.BaseUrl) &&
                    !CoreAiDeviceKeys.RememberEndpoint(descriptor: endpoint.Descriptor) &&
                    !servesSelectedRoute && !hasCredential) continue;

                if (waitingForLegacyKey &&
                    (endpoint.Descriptor.Kind != LlmEndpointKind.HttpOpenAi ||
                     !_runtimeRoleProfiles.Values.Any(profileId =>
                         _runtimeProfiles.TryGetValue(key: profileId, value: out LlmRuntimeProfile profile) &&
                         profile.EndpointId == endpoint.Descriptor.EndpointId))) continue;

                endpoint.Restoring = endpoint.Descriptor.Kind == LlmEndpointKind.HttpOpenAi;
                endpoint.ActivationTask =
                    BeginActivationLocked(runtime: endpoint, cancellationToken: CancellationToken.None);
            }

            LogRestoredRoute(profileId: savedPlayerProfile, endpointId: savedPlayerEndpoint);
        }

        private void LogRestoredRoute(string profileId, string endpointId)
        {
            if (!_runtimeEndpoints.TryGetValue(key: endpointId, value: out RuntimeEndpoint endpoint)) return;
            LlmEndpointDescriptor descriptor = endpoint.Descriptor;
            _runtimeRoleProfiles.TryGetValue(key: "*", value: out string defaultProfile);
            string url = Uri.TryCreate(uriString: descriptor.BaseUrl, uriKind: UriKind.Absolute, result: out Uri uri)
                ? uri.Scheme + "://" + uri.Authority + uri.AbsolutePath
                : "";
            bool hasKey = !string.IsNullOrEmpty(value: endpoint.SessionApiKey) || !string.IsNullOrEmpty(value: endpoint.HostApiKey);
            string learnedSurface = OpenAiApiSurfaceResolver.TryReadSurface(compatibility: descriptor.RequestCompatibility,
                surface: out LlmApiSurface confirmed) ? confirmed.ToString() : "none";
            _logger.LogInfo(feature: GameLogFeature.Llm,
                message: $"Restored Agent endpoint: profile={profileId}, defaultProfile={defaultProfile}, " +
                         $"endpoint={endpointId}, url={url}, model={descriptor.Model}, mode={endpoint.Mode}, " +
                         $"hostMode={(_settings as CoreAISettingsAsset)?.ExecutionMode}, state={endpoint.State}, " +
                         $"active={descriptor.Active}, keepWarm={descriptor.KeepWarm}, keyPresent={hasKey}, " +
                         $"remember={CoreAiDeviceKeys.RememberEndpoint(descriptor: descriptor)}, api={descriptor.ApiSurface}, " +
                         $"learnedApi={learnedSurface}, storageArmed={CoreAiWebGlPersistence.IsAutoSyncEnabled}.");
        }

        private void TrackRequestCompatibility(RuntimeEndpoint runtime, RuntimeEndpoint existing = null)
        {
            if (runtime.Descriptor.RequestCompatibility == null || _persistenceStore == null ||
                ReferenceEquals(objA: runtime.Descriptor.RequestCompatibility,
                    objB: existing?.Descriptor.RequestCompatibility)) return;
            runtime.Descriptor.RequestCompatibility.Changed += () =>
            {
                // WHY: a retired generation can finish a turn while the replacement is live.
                lock (_gate)
                {
                    if (_disposed || !_runtimeEndpoints.TryGetValue(key: runtime.Descriptor.EndpointId,
                            value: out RuntimeEndpoint current) ||
                        !ReferenceEquals(objA: current.Descriptor.RequestCompatibility,
                            objB: runtime.Descriptor.RequestCompatibility)) return;
                }

                SaveRuntimeState();
            };
        }

        private void SaveRuntimeState()
        {
            if (_persistenceStore == null) return;

            LlmEndpointRegistryState state;
            long revision;
            lock (_gate)
            {
                state = new LlmEndpointRegistryState
                {
                    PlayerChatRole = _playerChatRole,
                    Endpoints = _runtimeEndpoints.Values
                        .Select(endpoint => FileLlmEndpointRegistryStore.CloneDescriptor(source: endpoint.Descriptor))
                        .ToArray(),
                    Profiles = _runtimeProfiles.Values
                        .Select(selector: FileLlmEndpointRegistryStore.CloneProfile)
                        .ToArray(),
                    RoleProfiles = _runtimeRoleProfiles.Select(pair => new LlmPersistedRoleProfile
                    {
                        RolePattern = pair.Key,
                        ProfileId = pair.Value
                    }).ToArray()
                };
                revision = ++_persistenceRevision;
            }

            lock (_persistenceGate)
            {
                if (revision <= _persistedRevision) return;

                try
                {
                    _persistenceStore.Save(state: state);
                    PersistenceError = "";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    PersistenceError = ex.Message;
                    // WHY: the in-memory mutation already happened; letting the write failure escape skips
                    // the caller's Changed notification and leaves every subscriber on stale state.
                    _logger.LogWarning(
                        feature: GameLogFeature.Llm,
                        message: "LlmClientRegistry: could not persist the endpoint registry: " + ex.Message);
                    return;
                }

                _persistedRevision = revision;
            }
        }

        private void RetireDeviceCredential(RuntimeEndpoint previous, RuntimeEndpoint next)
        {
            if (_persistenceStore == null || PersistenceError.Length > 0 || previous == null) return;
            if (CoreAiDeviceKeys.EndpointSlot(descriptor: previous.Descriptor) ==
                CoreAiDeviceKeys.EndpointSlot(descriptor: next.Descriptor)) return;
            CoreAiDeviceKeys.ForgetEndpoint(descriptor: previous.Descriptor);
        }

        private ILlmClient BuildProfileClient(LlmBackendProfileEntry p)
        {
            LlmExecutionMode mode = ResolveProfileMode(p: p);
            switch (mode)
            {
                case LlmExecutionMode.Offline:
                    if (p.kind == LlmBackendKind.Stub) return new StubLlmClient();

                    return _settings is CoreAISettingsAsset unitySettings
                        ? new OfflineLlmClient(settings: unitySettings)
                        : new StubLlmClient();
                case LlmExecutionMode.ClientOwnedApi:
                case LlmExecutionMode.ClientLimited:
                case LlmExecutionMode.ServerManagedApi:
#if !COREAI_LLM
                    return new StubLlmClient();
#else
                    if (p.httpSettings == null || !p.httpSettings.UseOpenAiCompatibleHttp)
                    {
                        _logger.LogWarning(
                            feature: GameLogFeature.Llm,
                            message:
                            $"LlmClientRegistry: profile '{p.profileId}' uses OpenAiHttp without valid httpSettings.");
                        return new StubLlmClient();
                    }

                    ILlmClient http = mode == LlmExecutionMode.ServerManagedApi
                        ? _gatewayBinding != null
                            ? new ServerManagedLlmClient(settings: p.httpSettings, coreSettings: _settings,
                                logger: _logger, memoryStore: _memoryStore,
                                gatewayBinding: _gatewayBinding, routingProfileId: p.profileId)
                            : (ILlmClient)new RefreshOnUnauthorizedDecorator(
                                inner: new ServerManagedLlmClient(settings: p.httpSettings, coreSettings: _settings,
                                    logger: _logger, memoryStore: _memoryStore))
                        : new OpenAiChatLlmClient(settings: p.httpSettings, coreSettings: _settings, logger: _logger,
                            supportsNativeToolCalling: true, memoryStore: _memoryStore);
                    if (http is IOwnedGatewayClient owned && owned.OwnsGatewayResources)
                        http = new OwnedGatewayClientChain(inner: http, owned: owned);
                    if (mode != LlmExecutionMode.ClientLimited) return http;

                    int maxRequests = p.maxRequestsPerSession > 0
                        ? p.maxRequestsPerSession
                        : p.httpSettings.MaxRequestsPerSession;
                    int maxPromptChars = p.maxPromptChars > 0 ? p.maxPromptChars : p.httpSettings.MaxPromptChars;
                    return new ClientLimitedLlmClientDecorator(inner: http, maxRequestsPerSession: maxRequests,
                        maxPromptChars: maxPromptChars);
#endif
                case LlmExecutionMode.LocalModel:
#if !COREAI_HAS_LLMUNITY || UNITY_WEBGL || !COREAI_LLM
#if UNITY_WEBGL
                    return new UnsupportedLocalModelLlmClient(platform: Application.platform);
#else
                    return new UnsupportedLocalModelLlmClient(
                        LocalModelPlatformSupport.IntegrationUnavailableMessage);
#endif
#else
                    if (!LocalModelPlatformSupport.IsSupported(Application.platform))
                    {
                        return new UnsupportedLocalModelLlmClient(Application.platform);
                    }

                    LLMAgent agent = null;
                    if (!string.IsNullOrWhiteSpace(p.unityAgentGameObjectName))
                    {
                        GameObject go = GameObject.Find(p.unityAgentGameObjectName);
                        if (go != null)
                        {
                            agent = go.GetComponent<LLMAgent>();
                        }
                    }

                    agent ??= UnityEngine.Object.FindFirstObjectByType<LLMAgent>();
                    if (agent == null)
                    {
                        return new StubLlmClient();
                    }

                    LLM llm = agent.GetComponent<LLM>();
                    if (llm != null)
                    {
                        LlmUnityModelBootstrap.TryAutoAssignResolvableModel(llm, _logger);
                    }

                    if (llm != null && string.IsNullOrWhiteSpace(llm.model))
                    {
                        return new StubLlmClient();
                    }

                    if (_settings is not CoreAISettingsAsset llmUnityAssetSettings)
                    {
                        return new StubLlmClient();
                    }

                    string modelName = llm != null && !string.IsNullOrWhiteSpace(llm.model)
                        ? llm.model
                        : Path.GetFileName(llmUnityAssetSettings.GgufModelPath);
                    if (string.IsNullOrWhiteSpace(modelName))
                    {
                        modelName = "local";
                    }

                    LlmUnityServerHttpSettings adapter = new(
                        llmUnityAssetSettings, llmUnityAssetSettings.LlmUnityServerPort, modelName, "");
                    // WHY: llama.cpp DOES have the channel (native tool_calls with a jinja template), and
                    // the LlamaLib v2.0.5 server bundled with LLMUnity turns jinja on by default - verified
                    // by a live run on 2026-09-06. The profile builds its client synchronously, before the
                    // server starts, so there is no probe and the channel comes from the asset setting
                    // (Auto = native, on that established fact; Text = for a build without jinja). The old
                    // hardcoded `false` with its "the server has no channel" note was a lie, and it
                    // silently downgraded the profile to prose parsing.
                    LlmToolChannelDecision toolChannel = LlmToolChannelResolution.ResolveWithoutProbe(
                        llmUnityAssetSettings.LlmUnityToolChannel,
                        LlmToolChannelResolution.BundledLlamaLibReason);
                    _logger.LogInfo(
                        GameLogFeature.Llm,
                        LlmToolChannelLog.Format(p.profileId, agent.gameObject.name, toolChannel));
                    return new OpenAiChatLlmClient(adapter, _settings, _logger, supportsNativeToolCalling: toolChannel.Native, memoryStore: _memoryStore);
#endif
                default:
                    return new StubLlmClient();
            }
        }

        private static LlmExecutionMode ResolveProfileMode(LlmBackendProfileEntry p)
        {
            if (p == null) return LlmExecutionMode.Offline;

            if (p.executionMode != LlmExecutionMode.Auto) return p.executionMode;

            if (p.httpSettings != null && p.httpSettings.ExecutionMode != LlmExecutionMode.ClientOwnedApi)
                return p.httpSettings.ExecutionMode;

            switch (p.kind)
            {
                case LlmBackendKind.LlmUnity:
                case LlmBackendKind.LocalModel:
                    return LlmExecutionMode.LocalModel;
                case LlmBackendKind.ClientLimited:
                    return LlmExecutionMode.ClientLimited;
                case LlmBackendKind.ServerManagedApi:
                    return LlmExecutionMode.ServerManagedApi;
                case LlmBackendKind.Stub:
                case LlmBackendKind.Offline:
                    return LlmExecutionMode.Offline;
                default:
                    return LlmExecutionMode.ClientOwnedApi;
            }
        }
    }
}
