#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm.Gateway;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// OpenAI-compatible client for backend-managed LLM proxy calls with dynamic authorization.
    /// Relies on <see cref="LlmAuthContextRegistry"/> and <see cref="LlmRequestContext"/> for headers.
    /// </summary>
    public sealed class ServerManagedLlmClient : ILlmClient, ILlmRequestHeaderScope, IOwnedGatewayClient
    {
        private readonly ILlmClient _client;
        private readonly ServerManagedAuthorizationSettings _authorizationSettings;
        private readonly bool _ownsGatewayResources;
        private int _disposed;

        /// <summary>
        /// Creates a backend-managed proxy client.
        /// </summary>
        public ServerManagedLlmClient(
            IOpenAiHttpSettings settings,
            ICoreAISettings coreSettings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore = null)
        {
            if (settings == null) throw new ArgumentNullException(paramName: nameof(settings));

            if (coreSettings == null) throw new ArgumentNullException(paramName: nameof(coreSettings));

            if (logger == null) throw new ArgumentNullException(paramName: nameof(logger));

            _authorizationSettings = new ServerManagedAuthorizationSettings(inner: settings);
            _client = MeaiLlmClient.CreateHttp(openAiSettings: _authorizationSettings,
                settings: coreSettings,
                logger: logger,
                supportsNativeToolCalling: true,
                memoryStore: memoryStore);
        }

        /// <summary>Uses an explicit scoped gateway binding without installing the legacy auth retry wrapper.</summary>
        internal ServerManagedLlmClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings,
            IGameLogger logger, IAgentMemoryStore memoryStore, IUnityGatewayClientBinding gatewayBinding,
            string routingProfileId = "")
        {
            if (gatewayBinding == null) throw new ArgumentNullException(paramName: nameof(gatewayBinding));
            _client = gatewayBinding.CreateClient(settings: settings, coreSettings: coreSettings, logger: logger,
                          memoryStore: memoryStore, routingProfileId: routingProfileId)
                      ?? throw new InvalidOperationException(message: "Gateway binding returned no client.");
            _ownsGatewayResources = true;
        }

        bool IOwnedGatewayClient.OwnsGatewayResources => _ownsGatewayResources;

        /// <summary>Retires only a scoped owned gateway leaf; legacy construction remains borrowed.</summary>
        public void Dispose()
        {
            if (!_ownsGatewayResources || Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;
            (_client as IDisposable)?.Dispose();
        }

        /// <inheritdoc />
        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
            _client.SetTools(tools: tools);
        }

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            _client.ResolveRequestSettings(request: request);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => _client.SupportsNativeToolCalling;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _client.SupportsSubAgentTokenBudget;

        /// <inheritdoc />
        public async Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (_ownsGatewayResources) cancellationToken.ThrowIfCancellationRequested();
            using (BeginHeaders(request: request))
            {
                return await _client.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            if (_ownsGatewayResources) cancellationToken.ThrowIfCancellationRequested();
            using (BeginHeaders(request: request))
            {
                await foreach (LlmStreamChunk chunk in _client.CompleteStreamingAsync(request: request,
                                   cancellationToken: cancellationToken))
                    yield return chunk;
            }
        }

        IDisposable ILlmRequestHeaderScope.BeginRequestHeaders(LlmCompletionRequest request)
        {
            return BeginHeaders(request: request);
        }

        private IDisposable BeginHeaders(LlmCompletionRequest request)
        {
            if (_ownsGatewayResources && Volatile.Read(location: ref _disposed) != 0)
                throw new LlmClientException(message: "The owned gateway client has retired.",
                    errorCode: LlmErrorCode.BackendUnavailable);
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));
            return _authorizationSettings != null
                ? _authorizationSettings.BeginRequestHeaders(request: request)
                : LlmRequestContext.Begin(agentRoleId: request.AgentRoleId, traceId: request.TraceId,
                    idempotencyKey: request.IdempotencyKey,
                    actorId: request.ActorId);
        }

        private sealed class ServerManagedAuthorizationSettings : IOpenAiHttpSettings
        {
            private readonly IOpenAiHttpSettings _inner;

            public ServerManagedAuthorizationSettings(IOpenAiHttpSettings inner)
            {
                _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
                HeaderProvider = new CompositeRequestHeaderProvider(inner: _inner.HeaderProvider);
            }

            public string ApiBaseUrl => _inner.ApiBaseUrl;

            public string ApiKey => _inner.ApiKey;

            public string AuthorizationHeader
            {
                get
                {
                    string explicitHeader = _inner.AuthorizationHeader;
                    if (!string.IsNullOrWhiteSpace(value: explicitHeader)) return explicitHeader.Trim();

                    return ServerManagedAuthorization.GetAuthorizationHeader();
                }
            }

            public string Model => _inner.Model;

            /// <summary>
            /// Forwarded so an empty <see cref="Model"/> reads as "the backend picks the model" instead of
            /// the strict client-owned contract that rejects it.
            /// </summary>
            public LlmExecutionMode ExecutionMode => _inner.ExecutionMode;

            public float Temperature => _inner.Temperature;

            public float? TemperatureOverride => _inner.TemperatureOverride;

            public int? MaxTokensOverride => _inner.MaxTokensOverride;

            public LlmReasoningEffort ReasoningEffort => _inner.ReasoningEffort;

            public LlmReasoningDialect ReasoningDialect => _inner.ReasoningDialect;

            public LlmApiSurface ApiSurface => _inner.ApiSurface;

            public string ExtraBodyJson => _inner.ExtraBodyJson;

            public LlmReasoningMode ReasoningMode => _inner.ReasoningMode;

            public int ThinkingBudgetTokens => _inner.ThinkingBudgetTokens;

            public int RequestTimeoutSeconds => _inner.RequestTimeoutSeconds;

            public int? ResponseWaitTimeoutSeconds => _inner.ResponseWaitTimeoutSeconds;

            public int MaxTokens => _inner.MaxTokens;

            public bool LogLlmInput => _inner.LogLlmInput;

            public bool LogLlmOutput => _inner.LogLlmOutput;

            public bool EnableHttpDebugLogging => _inner.EnableHttpDebugLogging;

            public IRequestHeaderProvider HeaderProvider { get; }

            public IDisposable BeginRequestHeaders(LlmCompletionRequest request)
            {
                return ((CompositeRequestHeaderProvider)HeaderProvider).BeginLogicalRequest(request: request);
            }

            private sealed class CompositeRequestHeaderProvider : IRequestHeaderProvider
            {
                private static readonly HashSet<string> ReservedHeaderNames =
                    new(comparer: StringComparer.OrdinalIgnoreCase)
                    {
                        "Authorization",
                        "Content-Type",
                        "Idempotency-Key",
                        "X-Request-Id"
                    };

                private readonly IRequestHeaderProvider _inner;
                private readonly ConditionalWeakTable<LlmRequestContextFrame, HeaderSnapshot> _snapshots = new();
                private readonly AsyncLocal<HeaderSnapshot> _activeSnapshot = new();

                public CompositeRequestHeaderProvider(IRequestHeaderProvider inner)
                {
                    _inner = inner;
                }

                public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
                {
                    return ResolveSnapshot().Headers;
                }

                public string IdempotencyKey => ResolveSnapshot().IdempotencyKey;

                public string RequestId => ResolveSnapshot().RequestId;

                public IDisposable BeginLogicalRequest(LlmCompletionRequest request)
                {
                    if (request == null) throw new ArgumentNullException(paramName: nameof(request));

                    HeaderSnapshot previous = _activeSnapshot.Value;
                    _activeSnapshot.Value = previous ?? BuildSnapshot();
                    return new SnapshotScope(owner: this, previous: previous);
                }

                private HeaderSnapshot ResolveSnapshot()
                {
                    HeaderSnapshot active = _activeSnapshot.Value;
                    if (active != null) return active;

                    LlmRequestContextFrame frame = LlmRequestContext.Current;
                    return frame == null
                        ? BuildSnapshot()
                        : _snapshots.GetValue(key: frame, _ => BuildSnapshot());
                }

                private HeaderSnapshot BuildSnapshot()
                {
                    IRequestHeaderProvider dynamicProvider = ServerManagedAuthorization.RequestHeaderProvider;
                    List<KeyValuePair<string, string>> headers = new();
                    AppendHeaders(destination: headers, source: _inner?.GetHeaders());
                    if (!ReferenceEquals(objA: dynamicProvider, objB: _inner))
                        AppendHeaders(destination: headers, source: dynamicProvider?.GetHeaders());

                    return new HeaderSnapshot(
                        headers: headers.ToArray(),
                        idempotencyKey: _inner?.IdempotencyKey ?? "",
                        requestId: _inner?.RequestId ?? "");
                }

                private static void AppendHeaders(
                    List<KeyValuePair<string, string>> destination,
                    IReadOnlyList<KeyValuePair<string, string>> source)
                {
                    if (source == null) return;

                    foreach (KeyValuePair<string, string> header in source)
                    {
                        string name = header.Key?.Trim() ?? "";
                        if (name.Length == 0 || ReservedHeaderNames.Contains(item: name) ||
                            Contains(headers: destination, name: name))
                            continue;

                        destination.Add(item: new KeyValuePair<string, string>(key: name, value: header.Value ?? ""));
                    }
                }

                private static bool Contains(List<KeyValuePair<string, string>> headers, string name)
                {
                    foreach (KeyValuePair<string, string> header in headers)
                        if (string.Equals(a: header.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                            return true;

                    return false;
                }

                private sealed class HeaderSnapshot
                {
                    public HeaderSnapshot(
                        IReadOnlyList<KeyValuePair<string, string>> headers,
                        string idempotencyKey,
                        string requestId)
                    {
                        Headers = headers;
                        IdempotencyKey = idempotencyKey;
                        RequestId = requestId;
                    }

                    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

                    public string IdempotencyKey { get; }

                    public string RequestId { get; }
                }

                private readonly struct SnapshotScope : IDisposable
                {
                    private readonly CompositeRequestHeaderProvider _owner;
                    private readonly HeaderSnapshot _previous;

                    public SnapshotScope(CompositeRequestHeaderProvider owner, HeaderSnapshot previous)
                    {
                        _owner = owner;
                        _previous = previous;
                    }

                    public void Dispose()
                    {
                        if (_owner != null) _owner._activeSnapshot.Value = _previous;
                    }
                }
            }
        }
    }
}
#endif
