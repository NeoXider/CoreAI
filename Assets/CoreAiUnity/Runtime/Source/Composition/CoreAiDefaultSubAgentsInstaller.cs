using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using VContainer;

namespace CoreAI.Composition
{
    /// <summary>Registers a default sub-agent set into a CoreAI scope that runs orchestrator mode.</summary>
    public static class CoreAiDefaultSubAgentsInstaller
    {
        /// <summary>
        /// Registers <paramref name="defaults"/> as an instance (the mods scope reads it to add the sub-agents whose
        /// tools it supplies) and registers the ones available once this scope built. Call it after every installer
        /// that fills the profiles the set reads, since build callbacks run in registration order.
        /// </summary>
        public static void RegisterCoreAiDefaultSubAgents(this IContainerBuilder builder,
            CoreAiDefaultSubAgents defaults)
        {
            CoreAiDefaultSubAgents effective = defaults ?? CoreAiDefaultSubAgents.CreateBuiltIn();
            builder.RegisterInstance(instance: effective);
            builder.RegisterBuildCallback(container =>
            {
                try
                {
                    effective.RegisterAvailable(
                        registry: container.ResolveOrDefault<ISubAgentRegistry>(),
                        policy: container.ResolveOrDefault<AgentMemoryPolicy>());
                }
                catch (VContainerException)
                {
                    // WHY: minimal containers (tests, headless tools) may omit the agent policy.
                }
            });
        }
    }
}
