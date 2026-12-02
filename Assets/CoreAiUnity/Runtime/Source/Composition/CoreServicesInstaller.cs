using CoreAI.Audit;
using CoreAI.Authority;
using CoreAI.Diagnostics;
using CoreAI.Features.Audit;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Messaging;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Unity.Logging;
using MessagePipe;
using MessagePipe.VContainer;
using VContainer;

namespace CoreAI.Composition
{
    /// <summary>
    /// Registers shared logging, MessagePipe brokers, and the global MessagePipe service provider
    /// used by CoreAI runtime services.
    /// </summary>
    public static class CoreServicesInstaller
    {
        private sealed class ActorIdentityCompositionEntryPoint
        {
        }

        /// <summary>
        /// Composition-issued host identity used by every unconfigured single-player path.
        /// </summary>
        internal static IActorIdentityProvider DefaultLocalHostIdentityProvider { get; } =
            ActorIdentityComposition.CreateLocalHost(compositionEntryPoint: new ActorIdentityCompositionEntryPoint());

        /// <summary>Registers CoreAI domain services with the dependency injection container.</summary>
        public static void RegisterCore(this IContainerBuilder builder)
        {
            if (!builder.Exists(type: typeof(IActorIdentityProvider), includeInterfaceTypes: true))
                builder.RegisterInstance<IActorIdentityProvider>(instance: DefaultLocalHostIdentityProvider);

            builder.Register<UnityGameLogSink>(lifetime: Lifetime.Singleton).AsSelf().As<IGameLogSink>();
            builder.Register<FilteringGameLogger>(lifetime: Lifetime.Singleton).As<IGameLogger>();

            builder.Register<UnityLog>(lifetime: Lifetime.Singleton).As<ILog>();

            // WHY host-first: a host that registered its own log or performance source keeps it; otherwise the
            // process-wide Unity readers serve every scope, so their history survives scene loads.
            if (!builder.Exists(type: typeof(IRuntimeLogSource), includeInterfaceTypes: true))
                builder.RegisterInstance<IRuntimeLogSource>(instance: UnityRuntimeLogCapture.Shared);

            if (!builder.Exists(type: typeof(IRuntimePerformanceSource), includeInterfaceTypes: true))
                builder.RegisterInstance<IRuntimePerformanceSource>(instance: UnityRuntimePerformanceMonitor.Shared);

            builder.RegisterBuildCallback(static resolver =>
            {
                (resolver.ResolveOrDefault<IRuntimeLogSource>() as UnityRuntimeLogCapture)?.EnsureStarted();
                (resolver.ResolveOrDefault<IRuntimePerformanceSource>() as UnityRuntimePerformanceMonitor)
                    ?.EnsureStarted();
            });

            MessagePipeOptions opts = builder.RegisterMessagePipe();
            builder.RegisterMessageBroker<ApplyAiGameCommand>(options: opts);
            builder.RegisterMessageBroker<LlmBackendSelected>(options: opts);
            builder.RegisterMessageBroker<LlmRequestStarted>(options: opts);
            builder.RegisterMessageBroker<LlmRequestCompleted>(options: opts);
            builder.RegisterMessageBroker<LlmUsageReported>(options: opts);
            builder.RegisterMessageBroker<LlmToolCallStarted>(options: opts);
            builder.RegisterMessageBroker<LlmToolCallCompleted>(options: opts);
            builder.RegisterMessageBroker<LlmToolCallFailed>(options: opts);
            // Published by RefreshOnUnauthorizedDecorator when a server-managed auth refresh fails so host
            // UI can prompt for re-login. Without this broker GetPublisher<LlmAuthExpired> threw and the
            // event was silently swallowed.
            builder.RegisterMessageBroker<LlmAuthExpired>(options: opts);

            // WebGL/IL2CPP: VContainer's TypeAnalyzer may fail on constructor metadata for
            // MessagePipeAiCommandSink; explicit factory matches QueuedAiOrchestrator registration.
            builder.Register<IAiGameCommandSink>(c =>
                    new MessagePipeAiCommandSink(publisher: c.Resolve<IPublisher<ApplyAiGameCommand>>()),
                lifetime: Lifetime.Singleton);

            builder.RegisterBuildCallback(static resolver =>
            {
                Log.Instance = resolver.Resolve<ILog>();
                GlobalMessagePipe.SetProvider(provider: resolver.AsServiceProvider());
            });

            // WHY: Audit interceptors resolve in their build callback and must see this scope's
            // MessagePipe provider before subscribing.
            builder.RegisterAuditLog();
        }
    }
}
