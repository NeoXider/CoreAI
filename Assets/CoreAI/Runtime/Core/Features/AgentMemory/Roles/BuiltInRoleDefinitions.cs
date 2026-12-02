using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// The shipped definitions of the built-in roles (<see cref="BuiltInAgentRoleIds.AllBuiltInRoles"/>).
    /// <see cref="AgentMemoryPolicy"/>'s constructor applies them, so a fresh policy holds exactly this data; a host
    /// changes a built-in role by applying its own definition over it (start from <see cref="Create"/> to change only
    /// some fields). Any other agent is defined by the game (<see cref="ExampleAgentRoles"/> shows how).
    /// </summary>
    public static class BuiltInRoleDefinitions
    {
        /// <summary>Returns fresh copies of all built-in definitions, in <see cref="BuiltInAgentRoleIds.AllBuiltInRoles"/> order.</summary>
        public static IReadOnlyList<RoleDefinition> CreateAll()
        {
            List<RoleDefinition> definitions = new(capacity: BuiltInAgentRoleIds.AllBuiltInRoles.Count);
            foreach (string roleId in BuiltInAgentRoleIds.AllBuiltInRoles)
                definitions.Add(item: Create(roleId: roleId));

            return definitions.AsReadOnly();
        }

        /// <summary>Returns a fresh copy of the shipped definition of a built-in role.</summary>
        /// <exception cref="ArgumentException">The role is not built in.</exception>
        public static RoleDefinition Create(string roleId)
        {
            if (!TryCreate(roleId: roleId, definition: out RoleDefinition definition))
                throw new ArgumentException(message: $"'{roleId}' is not a built-in role.", paramName: nameof(roleId));

            return definition;
        }

        /// <summary>
        /// A copy of the built-in role <paramref name="roleId"/> under the id <paramref name="newId"/>, with its prompt
        /// borrowed from the original: how a project keeps an agent under an old name, in one line:
        /// <c>policy.ApplyRoleDefinition(BuiltInRoleDefinitions.CreateAs(BuiltInAgentRoleIds.Agent, "OldName"));</c>
        /// </summary>
        /// <exception cref="ArgumentException">The role is not built in, or <paramref name="newId"/> is empty.</exception>
        public static RoleDefinition CreateAs(string roleId, string newId)
        {
            if (string.IsNullOrWhiteSpace(value: newId))
                throw new ArgumentException(message: "The copy needs an id.", paramName: nameof(newId));

            RoleDefinition copy = Create(roleId: roleId);
            copy.Id = newId.Trim();
            copy.PromptRoleId = roleId.Trim();
            return copy;
        }

        /// <summary>Returns a fresh copy of the shipped definition when <paramref name="roleId"/> is built in.</summary>
        public static bool TryCreate(string roleId, out RoleDefinition definition)
        {
            definition = roleId switch
            {
                BuiltInAgentRoleIds.Analyzer => new RoleDefinition(id: BuiltInAgentRoleIds.Analyzer)
                {
                    ToolProfiles = new[] { BuiltInToolProfileIds.Observer }
                },
                // WHY history off: chat-source runs turn history on per run without changing the role
                // (AiOrchestratorHistoryEditModeTests), and that one chat session is persisted (PersistChatSession) so
                // the player's conversation survives a restart; it compacts like every role (a long build session
                // reaches its threshold, and the window is only the fallback); Full tool results because
                // iterating on Lua needs the exact error text of the previous run; unlimited roundtrips (0) because
                // a Lua generate-run-fix loop takes many tool calls in one turn and must not be cut off mid-task.
                BuiltInAgentRoleIds.Agent => new RoleDefinition(id: BuiltInAgentRoleIds.Agent)
                {
                    WithChatHistory = false,
                    PersistChatSession = true,
                    ToolResultMemory = ToolResultMemoryPolicy.Full,
                    MaxToolCallRoundtrips = 0,
                    ToolProfiles = new[] { BuiltInToolProfileIds.Vision, BuiltInToolProfileIds.LuaBuilder }
                },
                BuiltInAgentRoleIds.AiNpc => new RoleDefinition(id: BuiltInAgentRoleIds.AiNpc)
                {
                    ToolProfiles = new[] { BuiltInToolProfileIds.Npc }
                },
                BuiltInAgentRoleIds.PlainChat => new RoleDefinition(id: BuiltInAgentRoleIds.PlainChat)
                {
                    UseMemoryTool = false,
                    PersistChatHistory = true
                },
                BuiltInAgentRoleIds.SmartChat => new RoleDefinition(id: BuiltInAgentRoleIds.SmartChat)
                {
                    PersistChatHistory = true
                },
                _ => null
            };

            return definition != null;
        }
    }
}
