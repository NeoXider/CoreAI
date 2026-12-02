using System;
using System.Collections.Generic;
using CoreAI.Ai.SubAgents;

namespace CoreAI.Ai
{
    /// <summary>
    /// How much of its tool list a role is offered (<see cref="RoleDefinition.ToolMode"/>,
    /// <see cref="AgentMemoryPolicy.SetToolMode"/>). One agent covers what used to be separate roles: <see cref="Full"/>
    /// is the working agent, <see cref="ReadOnly"/> an observer that explains without changing anything (what the
    /// Analyzer role is for), <see cref="NoTools"/> a plain talker for a weak model (what PlainChat is for).
    /// </summary>
    public enum AgentToolMode
    {
        /// <summary>Every tool of the role and of the request.</summary>
        Full = 0,

        /// <summary>
        /// Only tools that do not change the game: no tool that declares <see cref="ILlmTool.IsMutating"/>, none of
        /// <see cref="AgentToolModes.MutatingToolNames"/>, and no control that starts or continues sub-agent work.
        /// Observation, vision, logs and skill reading stay.
        /// </summary>
        ReadOnly = 1,

        /// <summary>No tools at all: the request carries no tool definitions, so it costs nothing for them.</summary>
        NoTools = 2
    }

    /// <summary>The tool filter and the default prompt notes behind <see cref="AgentToolMode"/>.</summary>
    public static class AgentToolModes
    {
        /// <summary>The line a role in <see cref="AgentToolMode.ReadOnly"/> gets after its system prompt by default.</summary>
        public const string DefaultReadOnlyPromptNote =
            "Read-only mode: you may look at the game and explain it, but not change it. When a change is asked " +
            "for, say what you would do instead of doing it.";

        /// <summary>The line a role in <see cref="AgentToolMode.NoTools"/> gets after its system prompt by default.</summary>
        public const string DefaultNoToolsPromptNote = "Tools are off in this mode: answer in plain text only.";

        /// <summary>
        /// Tools <see cref="AgentToolMode.ReadOnly"/> drops by name even when their class does not declare
        /// <see cref="ILlmTool.IsMutating"/>: the built-in tools that write a shared store (the execution policy's own
        /// mutating names) and the world-package tools that save the world or ask to replace it.
        /// </summary>
        public static readonly IReadOnlyList<string> MutatingToolNames = new[]
        {
            "memory",
            "manage_mods",
            "manage_skills",
            "world_command",
            "component_command",
            "execute_lua",
            "call_skill_tool",
            "save_world",
            "load_world",
            "load_autosave"
        };

        /// <summary>
        /// True when <see cref="AgentToolMode.ReadOnly"/> keeps <paramref name="tool"/>. <paramref name="overrideFor"/>
        /// answers first for a tool name a host classified itself (true keeps it, false drops it, null has no opinion).
        /// </summary>
        public static bool KeepsInReadOnly(ILlmTool tool, Func<string, bool?> overrideFor = null)
        {
            if (tool == null || string.IsNullOrWhiteSpace(value: tool.Name)) return false;

            string name = tool.Name.Trim();
            bool? decided = overrideFor?.Invoke(arg: name);
            if (decided.HasValue) return decided.Value;

            if (tool.IsMutating || IsMutatingName(name: name)) return false;

            // WHY by type: starting or continuing a sub-agent hands work to an agent that may change the game, and
            // the control names are configurable, so a name check would miss a renamed one.
            return !(tool is AgentStartTool || tool is AgentSendTool || tool is DelegateTaskTool ||
                     tool is DeclareTasksTool);
        }

        /// <summary>
        /// <paramref name="tools"/> as <paramref name="mode"/> offers them: unchanged for <see cref="AgentToolMode.Full"/>,
        /// filtered by <see cref="KeepsInReadOnly"/> for <see cref="AgentToolMode.ReadOnly"/>, empty for
        /// <see cref="AgentToolMode.NoTools"/>. Never returns null for a non-null list.
        /// </summary>
        public static IReadOnlyList<ILlmTool> Apply(IReadOnlyList<ILlmTool> tools, AgentToolMode mode,
            Func<string, bool?> overrideFor = null)
        {
            if (tools == null || mode == AgentToolMode.Full) return tools;

            if (mode == AgentToolMode.NoTools || tools.Count == 0) return Array.Empty<ILlmTool>();

            List<ILlmTool> kept = new(capacity: tools.Count);
            foreach (ILlmTool tool in tools)
                if (KeepsInReadOnly(tool: tool, overrideFor: overrideFor))
                    kept.Add(item: tool);

            return kept.Count == 0 ? Array.Empty<ILlmTool>() : kept;
        }

        private static bool IsMutatingName(string name)
        {
            foreach (string mutating in MutatingToolNames)
                if (string.Equals(a: mutating, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }
    }
}
