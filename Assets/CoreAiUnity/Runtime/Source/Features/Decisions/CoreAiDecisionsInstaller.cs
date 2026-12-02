using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using VContainer;

namespace CoreAI.Decisions
{
    /// <summary>
    /// Registers the decision block: <see cref="IDecisionClock"/>, <see cref="IDecisionEndpointSource"/>,
    /// <see cref="IDecisionRouter"/>, <see cref="IDecisionClientFactory"/>, <see cref="IDecisionHttpGet"/>,
    /// <see cref="IDecisionCapabilityProbe"/>, <see cref="IDecisionClientProvider"/> and
    /// <see cref="IDecisionTraceSink"/>. A registration made before this call wins for each of them, so any block can
    /// be replaced without editing package code. Consumers ask <see cref="IDecisionClientProvider.ForConsumer"/>.
    /// </summary>
    public static class CoreAiDecisionsInstaller
    {
        /// <summary>Registers the decision services.</summary>
        /// <param name="builder">Target container builder.</param>
        /// <param name="settings">Routes, endpoints and overrides; null registers the block with no routes.</param>
        public static void RegisterCoreAiDecisions(this IContainerBuilder builder,
            CoreAiDecisionSettings settings = null)
        {
            CoreAiDecisionSettings decisions = settings ?? new CoreAiDecisionSettings();
            if (!builder.Exists(type: typeof(CoreAiDecisionSettings))) builder.RegisterInstance(instance: decisions);

            if (!builder.Exists(type: typeof(IDecisionClock), includeInterfaceTypes: true))
                // WHY: the player-loop delay is what makes the per-call deadline fire in a WebGL player.
                builder.Register<IDecisionClock>(
                    _ => new MarshalerDecisionClock(marshaler: UnityMainThreadLlmAsyncMarshaler.Instance),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IDecisionTraceSink), includeInterfaceTypes: true))
                builder.Register(_ => new InMemoryDecisionTraceSink(), lifetime: Lifetime.Singleton)
                    .As<IDecisionTraceSink>()
                    .AsSelf();

            if (!builder.Exists(type: typeof(IDecisionEndpointSource), includeInterfaceTypes: true))
                builder.Register<IDecisionEndpointSource>(c =>
                {
                    StaticDecisionEndpointSource sidecar = new(endpoints: decisions.Endpoints);
                    return decisions.IncludeRegistryEndpoints &&
                           c.TryResolve(resolved: out ILlmEndpointRegistry registry)
                        ? new RegistryDecisionEndpointSource(registry: registry, first: sidecar)
                        : sidecar;
                }, lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IDecisionRouter), includeInterfaceTypes: true))
                builder.Register(
                        c => new DecisionRouter(table: decisions.Routes,
                            endpoints: c.Resolve<IDecisionEndpointSource>()),
                        lifetime: Lifetime.Singleton)
                    .As<IDecisionRouter>()
                    .AsSelf();

            if (!builder.Exists(type: typeof(IDecisionClientFactory), includeInterfaceTypes: true))
                builder.Register<IDecisionClientFactory>(
                    c => CreateFactory(settings: decisions, secrets: Secrets(resolver: c, settings: decisions)),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IDecisionHttpGet), includeInterfaceTypes: true))
                builder.Register<IDecisionHttpGet>(_ => CreateHttpGet(), lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IDecisionCapabilityProbe), includeInterfaceTypes: true))
                builder.Register<IDecisionCapabilityProbe>(c => new ModelListDecisionCapabilityProbe(
                        http: c.Resolve<IDecisionHttpGet>(), secrets: Secrets(resolver: c, settings: decisions),
                        clock: c.Resolve<IDecisionClock>()),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(IDecisionClientProvider), includeInterfaceTypes: true))
                builder.Register<IDecisionClientProvider>(c => new DecisionClientProvider(
                        router: c.Resolve<IDecisionRouter>(), factory: c.Resolve<IDecisionClientFactory>(),
                        clock: c.Resolve<IDecisionClock>()),
                    lifetime: Lifetime.Singleton);
        }

        private static ILlmEndpointSecretProvider Secrets(IObjectResolver resolver, CoreAiDecisionSettings settings)
        {
            if (settings.SecretProviderOverride != null) return settings.SecretProviderOverride;

            return resolver.TryResolve(resolved: out ILlmEndpointSecretProvider registered)
                ? registered
                : new EnvironmentDecisionSecretProvider();
        }

        private static IDecisionClientFactory CreateFactory(CoreAiDecisionSettings settings,
            ILlmEndpointSecretProvider secrets)
        {
#if COREAI_LLM
            return new DecisionClientFactory(transport: settings.TransportOverride ?? CreateTransport(),
                secrets: secrets,
                options: settings.FactoryOptions);
#else
            return new UnavailableDecisionClientFactory();
#endif
        }

#if COREAI_LLM
        private static IOpenAiHttpTransport CreateTransport()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WHY: decisions never stream, so the non-streaming UnityWebRequest transport is the whole WebGL path;
            // the fetch SSE bridge cannot serve a non-streaming POST at all.
            return new UnityWebRequestOpenAiTransport();
#else
            return new HttpClientOpenAiTransport();
#endif
        }
#endif

        private static IDecisionHttpGet CreateHttpGet()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new UnityWebRequestDecisionHttpGet();
#else
            return new HttpClientDecisionHttpGet();
#endif
        }
    }
}
