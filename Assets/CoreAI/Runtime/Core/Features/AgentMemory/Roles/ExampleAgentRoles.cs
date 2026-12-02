using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>Ids of the example agent roles (<see cref="ExampleAgentRoles"/>).</summary>
    public static class ExampleAgentRoleIds
    {
        /// <summary>Session designer over the native world tool (<c>world_command</c>); the Roguelite Arena plans its waves with it.</summary>
        public const string Creator = "Creator";

        /// <summary>Every example role id.</summary>
        public static readonly IReadOnlyList<string> All = new[] { Creator };

        /// <summary>True when <paramref name="roleId"/> is one of <see cref="All"/> (ordinal).</summary>
        public static bool IsExample(string roleId)
        {
            if (string.IsNullOrEmpty(value: roleId)) return false;

            foreach (string id in All)
                if (string.Equals(a: id, b: roleId, comparisonType: StringComparison.Ordinal))
                    return true;

            return false;
        }
    }

    /// <summary>
    /// The prompts of the example roles. The default prompt provider answers them by id
    /// (<see cref="BuiltInDefaultAgentSystemPromptProvider"/>), so an <c>AgentPromptsManifest</c> or
    /// <c>Resources/AgentPrompts/System</c> override of one wins once the role is registered.
    /// </summary>
    public static class ExampleAgentRolePrompts
    {
        /// <summary>Prompt of <see cref="ExampleAgentRoleIds.Creator"/>.</summary>
        public const string Creator =
            "You are the Creator agent in a CoreAI game session. " +
            "Use the world_command tool to spawn, move, or manipulate game objects. " +
            "Propose session-level changes (waves, modifiers, beats) as tool calls when tools are available. " +
            "For building tasks, place every object yourself: one spawn tool call per object with explicit coordinates " +
            "(one Unity unit is one meter) and a DISTINCT targetName; use scaleX/scaleY/scaleZ for walls, floors, towers " +
            "and other non-uniform parts, and tint groups with action='set_color' (stringValue as an HTML color) - an " +
            "all-grey scene reads as unfinished. Issue as many tool calls as the scene needs and keep building until the " +
            "request is complete - do not stop early and do not ask questions mid-build. Vary positions, sizes and angles. " +
            "Never output executable code (Lua/C#). Do not claim the world already changed-the host validates and applies commands. " +
            "If asked for analysis only, use short bullet points.";

        /// <summary>The prompt of example role <paramref name="roleId"/>; false for any other id.</summary>
        public static bool TryGet(string roleId, out string prompt)
        {
            prompt = roleId == ExampleAgentRoleIds.Creator ? Creator : null;
            return prompt != null;
        }
    }

    /// <summary>
    /// A small example of defining an agent with the public API: a <see cref="RoleDefinition"/> (memory, history and
    /// tool-result policy, roundtrip cap, tool profiles) plus a prompt (<see cref="ExampleAgentRolePrompts"/>). CoreAI's
    /// own agent is <see cref="BuiltInAgentRoleIds.Agent"/>; a game that wants another agent defines it the same way in
    /// one line, or applies this example: <code>ExampleAgentRoles.Apply(policy, ExampleAgentRoleIds.Creator);</code>
    /// The Creator's response check (<see cref="CreatorResponsePolicy"/>) stays registered by id.
    /// </summary>
    public static class ExampleAgentRoles
    {
        /// <summary>
        /// The Creator: a session designer that changes the scene through the native <c>world_command</c> tool
        /// (the <see cref="BuiltInToolProfileIds.WorldBuilder"/> profile) and never writes code.
        /// </summary>
        public static RoleDefinition CreateCreator()
        {
            // WHY unlimited roundtrips (0): a build takes many tool calls in one turn and must not be cut off mid-way.
            return new RoleDefinition(id: ExampleAgentRoleIds.Creator)
            {
                MaxToolCallRoundtrips = 0,
                ToolProfiles = new[] { BuiltInToolProfileIds.WorldBuilder }
            };
        }

        /// <summary>A fresh definition of example role <paramref name="roleId"/>; false for any other id.</summary>
        public static bool TryCreate(string roleId, out RoleDefinition definition)
        {
            definition = roleId == ExampleAgentRoleIds.Creator ? CreateCreator() : null;
            return definition != null;
        }

        /// <summary>Fresh definitions of every example role, in <see cref="ExampleAgentRoleIds.All"/> order.</summary>
        public static IReadOnlyList<RoleDefinition> CreateAll()
        {
            List<RoleDefinition> definitions = new(capacity: ExampleAgentRoleIds.All.Count);
            foreach (string roleId in ExampleAgentRoleIds.All)
                if (TryCreate(roleId: roleId, definition: out RoleDefinition definition))
                    definitions.Add(item: definition);

            return definitions.AsReadOnly();
        }

        /// <summary>
        /// Applies the example roles <paramref name="roleIds"/> (all of them when none is named) to
        /// <paramref name="policy"/>, replacing whatever definition those ids had. Returns the ids applied.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="policy"/> is null.</exception>
        /// <exception cref="ArgumentException">A named id is not an example role.</exception>
        public static IReadOnlyList<string> Apply(AgentMemoryPolicy policy, params string[] roleIds)
        {
            if (policy == null) throw new ArgumentNullException(paramName: nameof(policy));

            IReadOnlyList<string> ids = roleIds == null || roleIds.Length == 0 ? ExampleAgentRoleIds.All : roleIds;
            List<string> applied = new(capacity: ids.Count);
            foreach (string roleId in ids)
            {
                if (!TryCreate(roleId: roleId?.Trim(), definition: out RoleDefinition definition))
                    throw new ArgumentException(message: $"'{roleId}' is not an example role.",
                        paramName: nameof(roleIds));

                policy.ApplyRoleDefinition(definition: definition);
                applied.Add(item: definition.Id);
            }

            return applied.AsReadOnly();
        }

        /// <summary>
        /// Applies example role <paramref name="roleId"/> only when <paramref name="policy"/> does not configure that id
        /// yet (no definition, no <see cref="AgentBuilder"/> registration), so a host's own role of that id wins.
        /// Returns whether it was applied.
        /// </summary>
        public static bool ApplyIfMissing(AgentMemoryPolicy policy, string roleId)
        {
            if (policy == null || !TryCreate(roleId: roleId?.Trim(), definition: out RoleDefinition definition) ||
                policy.HasRole(roleId: definition.Id) ||
                policy.TryGetRoleDefinition(roleId: definition.Id, definition: out _))
                return false;

            policy.ApplyRoleDefinition(definition: definition);
            return true;
        }
    }
}
