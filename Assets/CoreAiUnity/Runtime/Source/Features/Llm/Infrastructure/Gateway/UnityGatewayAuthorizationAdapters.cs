using System;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
#if COREAI_LLM
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
#endif

namespace CoreAI.Infrastructure.Llm.Gateway
{
    /// <summary>Opt-in scoped server-client construction; the legacy path works when omitted.</summary>
    public interface IUnityGatewayClientBinding
    {
        /// <summary>Creates a new client whose gateway lifetime transfers to the calling route owner.</summary>
        ILlmClient CreateClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings,
            IGameLogger logger, IAgentMemoryStore memoryStore, string routingProfileId = "");
    }

    /// <summary>Explicit ownership capability; registry retirement never infers ownership from IDisposable.</summary>
    internal interface IOwnedGatewayClient : IDisposable
    {
        bool OwnsGatewayResources { get; }
    }

#if COREAI_LLM
    /// <summary>Preserves one owned leaf across borrowed decorators and cancels admitted work on retirement.</summary>
    internal sealed class OwnedGatewayClientChain : ILlmClient, ILlmRequestHeaderScope, IOwnedGatewayClient
    {
        private readonly ILlmClient _inner;
        private readonly IOwnedGatewayClient _owned;
        private readonly CancellationTokenSource _retirement = new();
        private readonly CancellationToken _stop;
        private int _disposed;

        public OwnedGatewayClientChain(ILlmClient inner, IOwnedGatewayClient owned)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            _owned = owned ?? throw new ArgumentNullException(paramName: nameof(owned));
            _stop = _retirement.Token;
        }

        public bool OwnsGatewayResources => true;
        public bool SupportsNativeToolCalling => _inner.SupportsNativeToolCalling;
        public bool SupportsSubAgentTokenBudget => _inner.SupportsSubAgentTokenBudget;

        public bool SupportsNativeToolCallingForRole(string roleId)
        {
            return _inner.SupportsNativeToolCallingForRole(agentRoleId: roleId);
        }

        public bool SupportsNativeToolCallingForRole(string roleId, string profileId)
        {
            return _inner.SupportsNativeToolCallingForRole(agentRoleId: roleId, routingProfileId: profileId);
        }

        public int? ResolveContextWindowTokensForRole(string roleId, string profileId)
        {
            return _inner.ResolveContextWindowTokensForRole(agentRoleId: roleId, routingProfileId: profileId);
        }

        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            _inner.ResolveRequestSettings(request: request);
        }

        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
            _inner.SetTools(tools: tools);
        }

        public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfRetired();
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken, token2: _stop);
            return await _inner.CompleteAsync(request: request, cancellationToken: linked.Token);
        }

        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfRetired();
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken, token2: _stop);
            await foreach (LlmStreamChunk chunk in _inner.CompleteStreamingAsync(request: request,
                               cancellationToken: linked.Token))
                yield return chunk;
        }

        IDisposable ILlmRequestHeaderScope.BeginRequestHeaders(LlmCompletionRequest request)
        {
            ThrowIfRetired();
            return LlmRequestHeaderScopes.Begin(client: _inner, request: request);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;
            try
            {
                _retirement.Cancel();
            }
            finally
            {
                try
                {
                    _owned.Dispose();
                }
                finally
                {
                    _retirement.Dispose();
                }
            }
        }

        private void ThrowIfRetired()
        {
            if (Volatile.Read(location: ref _disposed) != 0)
                throw new LlmClientException(message: "The owned gateway route has retired.",
                    errorCode: LlmErrorCode.BackendUnavailable);
        }
    }

    /// <summary>Owns one host lifetime, without owning caller-provided providers or transports.</summary>
    public sealed class UnityGatewayClientBinding : IUnityGatewayClientBinding, IDisposable
    {
        private readonly GatewayClientOptions _options;
        private readonly ILlmAuthContextProvider _auth;
        private readonly IRequestHeaderProvider _headers;
        private readonly IGatewayAuthRefresher _refresher;
        private readonly ILlmEntitlementPolicy _policy;
        private readonly ILlmUsageSink _sink;
        private readonly IGatewayHttpTransport _serviceTransport;
        private readonly ILog _log;
        private readonly Func<IReadOnlyList<MEAI.ChatMessage>, MEAI.ChatOptions, GatewayRequestContext> _contextFactory;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _stop;
        private int _disposed;

        public UnityGatewayClientBinding(GatewayClientOptions options,
            ILlmAuthContextProvider auth = null, IRequestHeaderProvider headers = null,
            IGatewayAuthRefresher refresher = null, ILlmEntitlementPolicy policy = null,
            ILlmUsageSink sink = null, IGatewayHttpTransport serviceTransport = null, ILog log = null,
            Func<IReadOnlyList<MEAI.ChatMessage>, MEAI.ChatOptions, GatewayRequestContext> contextFactory = null)
        {
            _options = (options ?? throw new ArgumentNullException(paramName: nameof(options))).Snapshot();
            _auth = auth;
            _headers = headers;
            _refresher = refresher;
            _policy = policy;
            _sink = sink;
            _serviceTransport = serviceTransport ?? new UnityWebRequestGatewayTransport();
            _log = log ?? NullLog.Instance;
            _contextFactory = contextFactory;
            _stop = _lifetime.Token;
        }

        public ILlmClient CreateClient(IOpenAiHttpSettings settings, ICoreAISettings coreSettings,
            IGameLogger logger, IAgentMemoryStore memoryStore, string routingProfileId = "")
        {
            if (Volatile.Read(location: ref _disposed) != 0)
                throw new ObjectDisposedException(objectName: nameof(UnityGatewayClientBinding));
            _stop.ThrowIfCancellationRequested();
            return MeaiLlmClient.CreateHttp(openAiSettings: settings, settings: coreSettings, logger: logger,
                supportsNativeToolCalling: true, memoryStore: memoryStore,
                (http, completionTransport) => GatewayClientFactory.Create(settings: http,
                    completionTransport: completionTransport,
                    options: _options, authContextProvider: _auth, headerProvider: _headers, authRefresher: _refresher,
                    entitlementPolicy: _policy, usageSink: _sink, serviceTransport: _serviceTransport,
                    (messages, chatOptions) =>
                    {
                        GatewayRequestContext context = _contextFactory == null
                            ? GatewayRequestContext.FromMessages(messages: messages, options: chatOptions)
                            : _contextFactory(arg1: messages, arg2: chatOptions);
                        if (context == null)
                            throw new InvalidOperationException(
                                message: "Gateway context factory returned no context.");
                        context = context.Snapshot(messages: messages);
                        if (!string.IsNullOrWhiteSpace(value: routingProfileId))
                        {
                            context.Request.RoutingProfileId = routingProfileId;
                            context.Profile.ProfileId = routingProfileId;
                        }

                        context.Profile.Mode = LlmExecutionMode.ServerManagedApi;
                        context.Profile.Model = http.Model;
                        return context;
                    }, log: _log, asyncMarshaler: UnityMainThreadLlmAsyncMarshaler.Instance,
                    supportsNativeToolCalling: true, hostLifetime: _stop));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;
            try
            {
                _lifetime.Cancel();
            }
            finally
            {
                _lifetime.Dispose();
            }
        }
    }

    /// <summary>Adapts existing host auth interfaces without changing their static compatibility APIs.</summary>
    public sealed class UnityGatewayAuthorizationAdapter : ILlmAuthContextProvider, IGatewayAuthRefresher
    {
        private readonly IServerManagedAuthProvider _auth;
        private readonly IServerManagedAuthRefresher _refresher;

        public UnityGatewayAuthorizationAdapter(IServerManagedAuthProvider auth,
            IServerManagedAuthRefresher refresher = null)
        {
            _auth = auth ?? throw new ArgumentNullException(paramName: nameof(auth));
            _refresher = refresher;
        }

        public string GetAuthorizationHeader()
        {
            return _auth.GetAuthorizationHeader() ?? "";
        }

        public string TenantId => "";
        public string UserId => "";
        public string SessionId => "";

        public Task<bool> RefreshAsync(CancellationToken cancellationToken)
        {
            return _refresher == null
                ? Task.FromResult(result: false)
                : _refresher.RefreshAsync(cancellationToken: cancellationToken);
        }
    }
#endif
}
