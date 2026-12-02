using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;

namespace CoreAI.Composition
{
    /// <summary>
    /// One sub-agent of a default set: the role that runs it and the tool profiles its allowlist is read from, so
    /// the allowlist follows whatever the installers registered into those profiles instead of naming tools.
    /// </summary>
    public sealed class DefaultSubAgentSpec
    {
        /// <summary>Creates a spec; <paramref name="toolProfileIds"/> must name at least one profile.</summary>
        /// <param name="id">Name the lead passes as <c>subagent</c>.</param>
        /// <param name="roleId">Agent role that runs a delegated task.</param>
        /// <param name="description">What the sub-agent is good at, written for the lead.</param>
        /// <param name="toolProfileIds">The tool profiles whose tools the sub-agent may call.</param>
        /// <param name="instructions">Optional per-sub-agent instructions (the request's cache-safe tail).</param>
        /// <param name="additionalToolNames">Explicit tools in addition to the profiles, such as scoped skill authoring.</param>
        /// <param name="excludedToolNames">
        /// Tools of the profiles this sub-agent does not get: a task-specific tool set, so a copy does not pay for
        /// tools its jobs never need.
        /// </param>
        public DefaultSubAgentSpec(string id, string roleId, string description,
            IReadOnlyList<string> toolProfileIds, string instructions = "",
            IReadOnlyList<string> additionalToolNames = null, IReadOnlyList<string> excludedToolNames = null)
        {
            if (toolProfileIds == null || toolProfileIds.Count == 0)
                throw new ArgumentException(message: "A default sub-agent reads its tools from at least one profile.",
                    paramName: nameof(toolProfileIds));

            Id = id ?? "";
            RoleId = roleId ?? "";
            Description = description ?? "";
            ToolProfileIds = toolProfileIds;
            Instructions = instructions ?? "";
            AdditionalToolNames = additionalToolNames ?? Array.Empty<string>();
            ExcludedToolNames = excludedToolNames ?? Array.Empty<string>();
        }

        /// <summary>Name the lead passes as <c>subagent</c>.</summary>
        public string Id { get; }

        /// <summary>Agent role that runs a delegated task.</summary>
        public string RoleId { get; }

        /// <summary>What the sub-agent is good at, written for the lead.</summary>
        public string Description { get; }

        /// <summary>The tool profiles whose tools the sub-agent may call.</summary>
        public IReadOnlyList<string> ToolProfileIds { get; }

        /// <summary>Optional per-sub-agent instructions.</summary>
        public string Instructions { get; }

        /// <summary>Explicit host-configured tools in addition to the profiles, such as scoped skill authoring.</summary>
        public IReadOnlyList<string> AdditionalToolNames { get; }

        /// <summary>Tools of the profiles this sub-agent does not get.</summary>
        public IReadOnlyList<string> ExcludedToolNames { get; }
    }

    /// <summary>
    /// The sub-agents orchestrator mode offers when the host supplies none: ONE sub-agent, <see cref="AgentId"/>, a copy
    /// of the universal <see cref="BuiltInAgentRoleIds.Agent"/> over the Lua tools (without the world save and load
    /// tools, which stay with the chat agent) that takes one whole job in the background. Its members are named
    /// <c>agent-1</c>, <c>agent-2</c>.
    /// <para>
    /// It is registered once the Lua tools exist (the mods scope calls <see cref="RegisterAvailable"/> again after it
    /// filled the profile); a scope without the Lua tools has no default sub-agent, and a game that wants one adds a
    /// spec in one line. A host replaces the set through <c>CoreAILifetimeScope.DefaultSubAgents</c>, or supplies its own
    /// definitions through <c>CoreAILifetimeScope.SubAgents</c>, which turns the defaults off. <see cref="Add"/> and
    /// <see cref="Remove"/> change the set while the game runs: the lead's next turn lists the change.
    /// </para>
    /// </summary>
    public sealed class CoreAiDefaultSubAgents
    {
        /// <summary>Id of the default sub-agent: a copy of the Agent with one task.</summary>
        public const string AgentId = "agent";

        /// <summary>
        /// The short WORKER add-on a sub-agent copy gets after the Agent's base prompt (the request's cache-safe tail),
        /// so the base prompt stays the same bytes as the chat agent's.
        /// </summary>
        public const string WorkerInstructions =
            "## Your task\nUse your tools on the assigned task. Continue from the hand-off and existing work. " +
            "Keep the final report short. Give live evidence and relevant names or positions, or say what remains.";

        /// <summary>
        /// The world-package tools the default sub-agent leaves to the chat agent: saving and replacing the whole world
        /// is the player's and the chat agent's call, never part of one delegated job (304 tokens per sub-agent request).
        /// </summary>
        public static readonly IReadOnlyList<string> WorldSaveToolNames = new[]
        {
            "save_world", "load_world", "list_autosaves", "load_autosave"
        };

        // WHY named here and not read from a profile: the skill catalog tool is added by the policy to any role that
        // carries skills, so no profile lists it, and without it a sub-agent cannot open the skills its profile gives.
        private const string ReadSkillToolName = "read_skill";

        /// <summary>
        /// The skill authoring tool a copy keeps when the host turned authoring on for the Agent: an allowlist entry
        /// only, so a host without authoring pays nothing, and a host with it sends the copy the same system prompt as
        /// the chat agent (the authoring line follows the tool).
        /// </summary>
        public const string SkillAuthoringToolName = "manage_skills";

        private readonly object _gate = new();
        private readonly List<DefaultSubAgentSpec> _specs = new();
        private readonly Dictionary<string, SubAgentDefinition> _registered = new(comparer: StringComparer.OrdinalIgnoreCase);
        private SubAgentRegistry _registry;
        private AgentMemoryPolicy _policy;

        /// <summary>Creates a set from <paramref name="specs"/>; null or empty is an empty set.</summary>
        public CoreAiDefaultSubAgents(IEnumerable<DefaultSubAgentSpec> specs)
        {
            if (specs != null)
                foreach (DefaultSubAgentSpec spec in specs)
                    if (spec != null)
                        _specs.Add(item: spec);
        }

        /// <summary>The specs of this set, in order (a snapshot).</summary>
        public IReadOnlyList<DefaultSubAgentSpec> Specs
        {
            get
            {
                lock (_gate)
                {
                    return new List<DefaultSubAgentSpec>(collection: _specs).AsReadOnly();
                }
            }
        }

        /// <summary>The shipped set: the one Agent sub-agent (<see cref="CreateAgentSpec"/>).</summary>
        public static CoreAiDefaultSubAgents CreateBuiltIn()
        {
            return new CoreAiDefaultSubAgents(specs: new[] { CreateAgentSpec() });
        }

        /// <summary>
        /// The default sub-agent: the Agent role over the lua-builder profile without <see cref="WorldSaveToolNames"/>,
        /// plus <see cref="SkillAuthoringToolName"/> when the Agent has it, with the <see cref="WorkerInstructions"/>
        /// add-on.
        /// </summary>
        public static DefaultSubAgentSpec CreateAgentSpec()
        {
            return new DefaultSubAgentSpec(
                id: AgentId,
                roleId: BuiltInAgentRoleIds.Agent,
                description:
                "A copy of you that does one whole job in the background with the Lua tools: builds and scripts the " +
                "world, writes or fixes a mod. Give it every fact it needs (sizes, places, names, the target cell).",
                toolProfileIds: new[] { BuiltInToolProfileIds.LuaBuilder },
                instructions: WorkerInstructions,
                additionalToolNames: new[] { SkillAuthoringToolName },
                excludedToolNames: WorldSaveToolNames);
        }

        /// <summary>
        /// Registers every spec whose id is free and whose profiles hold at least one tool now; a spec whose profiles
        /// are still empty is left for a later call (the mods scope calls again once the Lua tools exist). Returns the
        /// ids it registered. Nothing happens without a registry or a policy. The set remembers both, so a later
        /// <see cref="Add"/> or <see cref="Remove"/> applies at once.
        /// </summary>
        public IReadOnlyList<string> RegisterAvailable(ISubAgentRegistry registry, AgentMemoryPolicy policy)
        {
            if (!(registry is SubAgentRegistry writable) || policy == null) return Array.Empty<string>();

            lock (_gate)
            {
                _registry = writable;
                _policy = policy;
                return RegisterAvailableLocked();
            }
        }

        /// <summary>Adds <paramref name="spec"/> (replacing one with the same id) and registers it when it can.</summary>
        public void Add(DefaultSubAgentSpec spec)
        {
            if (spec == null) throw new ArgumentNullException(paramName: nameof(spec));

            lock (_gate)
            {
                int index = IndexOfLocked(id: spec.Id);
                if (index >= 0)
                {
                    UnregisterLocked(id: spec.Id);
                    _specs[index: index] = spec;
                }
                else
                {
                    _specs.Add(item: spec);
                }

                RegisterAvailableLocked();
            }
        }

        /// <summary>Removes the spec <paramref name="id"/> and the sub-agent it registered; returns whether it existed.</summary>
        public bool Remove(string id)
        {
            lock (_gate)
            {
                int index = IndexOfLocked(id: id);
                if (index < 0) return false;

                _specs.RemoveAt(index: index);
                UnregisterLocked(id: id.Trim());
                return true;
            }
        }

        /// <summary>The definition of <paramref name="spec"/> from the profiles as they are now; null while they hold no tool.</summary>
        internal static SubAgentDefinition TryBuild(DefaultSubAgentSpec spec, AgentMemoryPolicy policy)
        {
            List<string> tools = new();
            bool hasSkills = false;
            foreach (string profileId in spec.ToolProfileIds)
            {
                ToolProfile profile = policy.GetToolProfile(profileId: profileId);
                if (profile == null) continue;

                foreach (string name in profile.ToolNames)
                    if (!string.IsNullOrWhiteSpace(value: name) && !tools.Contains(item: name) &&
                        !Contains(names: spec.ExcludedToolNames, name: name))
                        tools.Add(item: name);

                hasSkills |= profile.Skills != null && profile.Skills.Count > 0;
            }

            if (tools.Count == 0) return null;

            if (hasSkills)
            {
                if (!tools.Contains(item: ReadSkillToolName) && !Contains(names: spec.ExcludedToolNames, name: ReadSkillToolName))
                    tools.Add(item: ReadSkillToolName);
                const string skillProxy = "call_skill_tool";
                if (!tools.Contains(item: skillProxy) && !Contains(names: spec.ExcludedToolNames, name: skillProxy))
                    tools.Add(item: skillProxy);
            }

            foreach (string name in spec.AdditionalToolNames)
                if (!string.IsNullOrWhiteSpace(value: name) && !tools.Contains(item: name.Trim()))
                    tools.Add(item: name.Trim());

            return new SubAgentDefinition(id: spec.Id, roleId: spec.RoleId, description: spec.Description,
                allowedToolNames: tools,
                instructions: spec.Instructions);
        }

        private static bool Contains(IReadOnlyList<string> names, string name)
        {
            foreach (string candidate in names)
                if (string.Equals(a: candidate?.Trim(), b: name, comparisonType: StringComparison.Ordinal))
                    return true;

            return false;
        }

        private List<string> RegisterAvailableLocked()
        {
            List<string> added = new();
            if (_registry == null || _policy == null) return added;

            foreach (DefaultSubAgentSpec spec in _specs)
            {
                _registry.TryGet(id: spec.Id, definition: out SubAgentDefinition current);
                if (current != null && (!_registered.TryGetValue(key: spec.Id, value: out SubAgentDefinition owned) ||
                                        !ReferenceEquals(objA: owned, objB: current))) continue;

                SubAgentDefinition definition = TryBuild(spec: spec, policy: _policy);
                if (current == null)
                {
                    if (definition == null) continue;
                    _registry.Register(definition: definition);
                    _registered[definition.Id] = definition;
                    added.Add(item: definition.Id);
                    continue;
                }

                const string history = SubAgentWorldHistoryRoutes.ToolName;
                bool wasOffered = current.AllowsTool(toolName: history);
                bool nowOffered = definition?.AllowsTool(toolName: history) == true;
                if (wasOffered == nowOffered) continue;

                List<string> tools = new(collection: current.AllowedToolNames);
                if (nowOffered) tools.Add(item: history);
                else tools.Remove(item: history);
                SubAgentDefinition updated = current.WithAllowedTools(tools: tools);
                if (_registry.TryReplace(existing: current, replacement: updated))
                    _registered[updated.Id] = updated;
            }

            return added;
        }

        private void UnregisterLocked(string id)
        {
            if (_registry == null || !_registered.Remove(key: id)) return;
            _registry.Remove(id: id);
        }

        private int IndexOfLocked(string id)
        {
            if (string.IsNullOrWhiteSpace(value: id)) return -1;

            string trimmed = id.Trim();
            for (int i = 0; i < _specs.Count; i++)
                if (string.Equals(a: _specs[index: i].Id, b: trimmed, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return i;

            return -1;
        }
    }
}
