using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Defines built-in agent role identifiers used by CoreAI. <see cref="Agent"/> is the one universal agent: it
    /// talks and changes the game through Lua and its tools, in the main chat and as each sub-agent. <see cref="AiNpc"/>
    /// is the character agent kind; <see cref="SmartChat"/>, <see cref="PlainChat"/> and <see cref="Analyzer"/> remain
    /// for hosts without world tools. Any other role is defined by the game (<see cref="AgentBuilder"/>,
    /// <see cref="AgentMemoryPolicy.ApplyRoleDefinition"/>, <see cref="ExampleAgentRoles"/> for an example).
    /// </summary>
    public static class BuiltInAgentRoleIds
    {
        /// <summary>The universal agent: talks and changes the game through Lua and the Roblox-shaped API.</summary>
        public const string Agent = "Agent";

        /// <summary>Observer that reports from telemetry; the Agent in <see cref="AgentToolMode.ReadOnly"/> covers it.</summary>
        public const string Analyzer = "Analyzer";

        /// <summary>In-world NPC character agent.</summary>
        public const string AiNpc = "AINpc";

        /// <summary>Talker without tools; the Agent in <see cref="AgentToolMode.NoTools"/> covers it.</summary>
        public const string PlainChat = "PlainChat";

        /// <summary>Player-facing chat with persistent history and memory, for a host without world tools.</summary>
        public const string SmartChat = "SmartChat";

        /// <summary>
        /// Reserved id, never a playable agent. Earlier versions routed the compaction request under it; a compaction
        /// now runs on the role's own route (so it reads the conversation's prompt cache) or on
        /// <see cref="ICoreAISettings.ConversationCompactionRoutingProfileId"/>.
        /// </summary>
        public const string ContextCompactionAux = "__CoreAI_ContextCompaction";

        /// <summary>The built-in roles a fresh <see cref="AgentMemoryPolicy"/> holds.</summary>
        public static readonly IReadOnlyList<string> AllBuiltInRoles = new[]
        {
            Agent,
            Analyzer,
            AiNpc,
            PlainChat,
            SmartChat
        };

        /// <summary>
        /// Returns <c>true</c> when <paramref name="roleId"/> matches one of the built-in roles
        /// listed in <see cref="AllBuiltInRoles"/>. Built-in roles always have a manifest/Resources
        /// fallback prompt, so callers (e.g. <c>AgentBuilder</c> validation) can skip
        /// "missing system prompt" warnings for them.
        /// </summary>
        public static bool IsBuiltIn(string roleId)
        {
            if (string.IsNullOrEmpty(value: roleId)) return false;

            for (int i = 0; i < AllBuiltInRoles.Count; i++)
                if (string.Equals(a: AllBuiltInRoles[index: i], b: roleId,
                        comparisonType: System.StringComparison.Ordinal))
                    return true;

            return false;
        }
    }
}
