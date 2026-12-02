using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using MessagePipe;
using MessagePipe.VContainer;
using VContainer;

namespace CoreAI.Composition
{
    /// <summary>
    /// Ensures the global MessagePipe broker is available before CoreAI services start.
    /// </summary>
    public static class GlobalMessagePipeMinimalBootstrap
    {
        /// <summary>
        /// Initializes a minimal global MessagePipe provider for LLM diagnostics when no main lifetime scope exists yet.
        /// </summary>
        public static void EnsureInitializedForLlmDiagnostics()
        {
            if (GlobalMessagePipe.IsInitialized) return;

            ContainerBuilder builder = new();
            MessagePipeOptions opts = builder.RegisterMessagePipe();
            builder.RegisterMessageBroker<LlmBackendSelected>(options: opts);
            builder.RegisterMessageBroker<LlmRequestStarted>(options: opts);
            builder.RegisterMessageBroker<LlmRequestCompleted>(options: opts);
            builder.RegisterMessageBroker<LlmUsageReported>(options: opts);
            builder.RegisterMessageBroker<LlmToolCallStarted>(options: opts);
            builder.RegisterMessageBroker<LlmToolCallCompleted>(options: opts);
            builder.RegisterMessageBroker<LlmToolCallFailed>(options: opts);
            builder.RegisterMessageBroker<LlmAuthExpired>(options: opts);

            IObjectResolver resolver = builder.Build();
            GlobalMessagePipe.SetProvider(provider: resolver.AsServiceProvider());
        }
    }
}
