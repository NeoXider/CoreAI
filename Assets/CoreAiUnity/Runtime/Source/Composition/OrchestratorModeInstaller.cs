using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Chat;
using CoreAI.ChatOverlay;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Composition
{
    /// <summary>
    /// Registers orchestrator mode (the chat agent hands big jobs to background sub-agents, or, in Plan style, a
    /// lead plans and delegates every message) in a lifetime scope.
    /// <see cref="OrchestratorModeOptions.Enabled"/> sets the driver's initial state. The driver remains
    /// available for the host to enable while the game is running.
    /// <para>
    /// Sub-agents run through the <see cref="AiOrchestrator"/> itself, below the admission queue: a Plan-style lead's
    /// turn holds a queue slot while it waits for a delegation's result, so a sub-agent queued behind it could wait
    /// for a slot the lead never frees; Team-style sub-agents are bounded by the mode's own parallelism. Deadlines use the Unity frame-driven marshaler, which also exists in the
    /// WebGL player. Call it after <c>RegisterCore</c>, which registers the orchestrator and the log.
    /// </para>
    /// <para>
    /// It also registers the <see cref="OrchestratorChatDriver"/> the chat service hands chat turns to (the chat
    /// panel and the in-world overlay both pick it up) and <see cref="OrchestratorModeChatPresenter"/>, which
    /// forwards tool activity to the plans and, when the overlay is registered (before or after this call), shows
    /// the plan on its status line and feed and adds the <c>/orchestrator</c> command.
    /// </para>
    /// </summary>
    public static class OrchestratorModeInstaller
    {
        /// <summary>
        /// Registers <see cref="OrchestratorModeOptions"/>, <see cref="ISubAgentRegistry"/>,
        /// <see cref="ILeadInstructionsProvider"/>, the singleton <see cref="OrchestratorSessionRegistry"/>, the
        /// <see cref="OrchestratorChatDriver"/> and the presenter entry point when options are supplied. Returns
        /// whether anything was registered.
        /// </summary>
        /// <param name="builder">The scope's container builder.</param>
        /// <param name="options">Mode options; registered as the instance every session reads.</param>
        /// <param name="definitions">The sub-agents the lead may delegate to (validated when registered).</param>
        /// <param name="leadInstructions">Lead instructions; null uses <see cref="DefaultLeadInstructionsProvider"/>.</param>
        public static bool RegisterOrchestratorMode(
            this IContainerBuilder builder,
            OrchestratorModeOptions options,
            IEnumerable<SubAgentDefinition> definitions,
            ILeadInstructionsProvider leadInstructions = null)
        {
            if (builder == null) throw new ArgumentNullException(paramName: nameof(builder));

            if (options == null) return false;

            SubAgentRegistry subAgents = new(definitions: definitions, delegateToolName: options.DelegateToolName);
            ILeadInstructionsProvider lead = leadInstructions ?? new DefaultLeadInstructionsProvider();
            builder.RegisterInstance(instance: options);
            builder.RegisterInstance<ISubAgentRegistry>(instance: subAgents);
            builder.RegisterInstance<ILeadInstructionsProvider>(instance: lead);
            builder.Register<OrchestratorSessionRegistry>(c => new OrchestratorSessionRegistry(
                    options: options,
                    subAgents: subAgents,
                    subAgentRunner: c.Resolve<AiOrchestrator>(),
                    asyncMarshaler: UnityMainThreadLlmAsyncMarshaler.Instance,
                    log: c.Resolve<ILog>(),
                    leadInstructions: lead,
                    worldHistory: c.ResolveOrDefault<ISubAgentWorldHistory>(),
                    worldHistoryRoutes: c.ResolveOrDefault<AgentMemoryPolicy>()?.WorldHistoryRoutes),
                lifetime: Lifetime.Singleton);
            builder.Register<OrchestratorChatDriver>(c => new OrchestratorChatDriver(
                    sessions: c.Resolve<OrchestratorSessionRegistry>(),
                    log: c.Resolve<ILog>()),
                lifetime: Lifetime.Singleton);
            builder.RegisterEntryPoint(c => new OrchestratorModeChatPresenter(
                    driver: c.Resolve<OrchestratorChatDriver>(),
                    overlay: c.ResolveOrDefault<ChatOverlayController>(),
                    commands: c.ResolveOrDefault<IChatCommandRegistry>()),
                lifetime: Lifetime.Singleton);
            return true;
        }
    }
}
