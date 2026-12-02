#if COREAI_LLM
#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Infrastructure.Llm.Gateway
{
    /// <summary>Composes a real portable server-managed chat client without a container or Unity.</summary>
    public static class GatewayClientFactory
    {
        public static GatewayChatClient Create(IOpenAiHttpSettings settings,
            IOpenAiHttpTransport completionTransport, GatewayClientOptions? options = null,
            ILlmAuthContextProvider? authContextProvider = null, IRequestHeaderProvider? headerProvider = null,
            IGatewayAuthRefresher? authRefresher = null, ILlmEntitlementPolicy? entitlementPolicy = null,
            ILlmUsageSink? usageSink = null, IGatewayHttpTransport? serviceTransport = null,
            Func<IReadOnlyList<MEAI.ChatMessage>, MEAI.ChatOptions?, GatewayRequestContext>? contextFactory = null,
            ILog? log = null, ILlmAsyncMarshaler? asyncMarshaler = null,
            bool supportsNativeToolCalling = true, CancellationToken hostLifetime = default)
        {
            if (settings == null) throw new ArgumentNullException(paramName: nameof(settings));
            if (completionTransport == null) throw new ArgumentNullException(paramName: nameof(completionTransport));
            GatewayClientOptions snapshot = (options ?? new GatewayClientOptions()).Snapshot();
            GatewayClientOptions.ValidateEndpoint(endpoint: settings.ApiBaseUrl,
                allowInsecureHttp: snapshot.AllowInsecureHttp);
            GatewayAuthorizationSettings scoped = new(
                inner: settings, authContextProvider: authContextProvider, headerProvider: headerProvider);
            IDisposable? ownedService = null;
            bool needsService = (snapshot.EnableClientPreflight && entitlementPolicy == null) ||
                                (snapshot.ReportUsageToGateway && usageSink == null);
            if (needsService)
            {
                if (string.IsNullOrWhiteSpace(value: snapshot.GatewayBaseUrl))
                    snapshot.GatewayBaseUrl = settings.ApiBaseUrl;
                if (serviceTransport == null)
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    throw new InvalidOperationException("WebGL gateway services require a host transport.");
#else
                    HttpClientGatewayTransport transport = new();
                    serviceTransport = transport;
                    ownedService = transport;
#endif
                }

                try
                {
                    GatewayServiceClient services = new(options: snapshot, transport: serviceTransport,
                        () => scoped.AuthorizationHeader);
                    entitlementPolicy ??= new GatewayEntitlementPolicy(service: services,
                        unavailable: snapshot.PreflightUnavailablePolicy);
                    usageSink ??= new GatewayUsageSink(service: services);
                }
                catch
                {
                    ownedService?.Dispose();
                    throw;
                }
            }

            MEAI.IChatClient raw = new MeaiOpenAiChatClient(settings: scoped, transport: completionTransport,
                supportsNativeToolCalling: supportsNativeToolCalling, log: log ?? NullLog.Instance,
                asyncMarshaler: asyncMarshaler);
            return new GatewayChatClient(inner: raw, settings: scoped, options: snapshot,
                entitlementPolicy: entitlementPolicy, usageSink: usageSink,
                authRefresher: authRefresher, contextFactory: contextFactory, log: log, asyncMarshaler: asyncMarshaler,
                ownedService: ownedService, hostLifetime: hostLifetime);
        }
    }
}
#endif
