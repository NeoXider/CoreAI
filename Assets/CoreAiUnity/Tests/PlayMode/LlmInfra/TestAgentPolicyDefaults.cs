using CoreAI.AgentMemory;
using CoreAI.Ai;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Shared PlayMode LLM-test agent configuration mirroring production setup through
    /// <see cref="AgentBuilder"/>, <see cref="AgentMode.ToolsAndChat"/>, and <see cref="MemoryLlmTool"/>.
    /// Call after <c>new AgentMemoryPolicy()</c> for the default LLM scenario role
    /// (<see cref="ExampleAgentRoleIds.Creator"/>).
    /// </summary>
    public static class TestAgentPolicyDefaults
    {
        /// <summary>A game's own crafting role: what the live crafting scenarios run, defined the way a game does.</summary>
        public const string CraftingRole = "Crafting";

        /// <summary>The crafting role's prompt.</summary>
        public const string CraftingPrompt =
            "You are the crafting agent: crafting, loot rolls, compatibility and numeric outcomes within designer " +
            "limits. Prefer structured output - small JSON with numeric fields and flags - when the user asks for a " +
            "result. No free-form story unless requested; no code generation. Keep probabilities and stats " +
            "plausible and bounded.";

        /// <summary>Applies the <see cref="CraftingRole"/> with its prompt, ToolsAndChat and append-mode memory.</summary>
        public static void ApplyCraftingRole(AgentMemoryPolicy policy)
        {
            AgentConfig cfg = new AgentBuilder(roleId: CraftingRole)
                .WithSystemPrompt(prompt: CraftingPrompt)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .WithMemory(defaultAction: MemoryToolAction.Append)
                .Build();
            cfg.ApplyToPolicy(policy: policy);
        }

        /// <summary>
        /// Applies ToolsAndChat plus append-mode memory to the policy for the requested role.
        /// </summary>
        public static void ApplyToolsAndChatWithMemory(AgentMemoryPolicy policy, string roleId = null)
        {
            string id = string.IsNullOrWhiteSpace(value: roleId) ? ExampleAgentRoleIds.Creator : roleId.Trim();
            AgentConfig cfg = new AgentBuilder(roleId: id)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .WithMemory(defaultAction: MemoryToolAction.Append)
                .Build();
            cfg.ApplyToPolicy(policy: policy);
        }
    }
}
