using System;
using System.Collections.Generic;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// Role definitions, tool profiles, enforced agent modes and the unknown-role diagnostic.
    /// </summary>
    public sealed partial class AgentMemoryPolicy
    {
        private const string InternalRolePrefix = "__CoreAI_";

        private readonly Dictionary<string, RoleDefinition> _roleDefinitions = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _roleToolProfiles = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, ToolProfileState> _toolProfiles = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, Dictionary<string, MaterializedProfileTool>> _profileToolInstances =
            new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, List<SkillSet>> _roleInlineSkills = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, List<SkillSet>> _derivedSkills = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, AgentMode> _enforcedModes = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, AgentToolMode> _toolModes = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, bool> _readOnlyToolOverrides =
            new(comparer: StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<AgentToolMode, string> _toolModePromptNotes = new()
        {
            [key: AgentToolMode.ReadOnly] = AgentToolModes.DefaultReadOnlyPromptNote,
            [key: AgentToolMode.NoTools] = AgentToolModes.DefaultNoToolsPromptNote
        };

        private readonly HashSet<string> _warnedUnknownRoles = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _warnedProfileToolFailures = new(comparer: StringComparer.Ordinal);
        private IReadOnlyList<string> _playerChatRoles = DefaultPlayerChatRoles;

        /// <summary>The roles offered to a player before the host configures chat.</summary>
        public static IReadOnlyList<string> DefaultPlayerChatRoles { get; } =
            Array.AsReadOnly(array: new[] { BuiltInAgentRoleIds.Agent });

        /// <summary>Returns the live roles offered in both player chats.</summary>
        public IReadOnlyList<string> GetPlayerChatRoles()
        {
            lock (_lock) return _playerChatRoles;
        }

        /// <summary>Offers or withdraws a registered public role in both player chats. Agent is always offered.</summary>
        public void SetPlayerChatRoleOffered(string roleId, bool offered)
        {
            string id = (roleId ?? "").Trim();
            lock (_lock)
            {
                List<string> roles = new(collection: _playerChatRoles);
                int existing = roles.FindIndex(match: role => string.Equals(a: role, b: id,
                    comparisonType: StringComparison.OrdinalIgnoreCase));
                if (existing == 0) return;
                if (!offered)
                {
                    if (existing < 0) return;
                    roles.RemoveAt(index: existing);
                }
                else
                {
                    if (existing >= 0) return;
                    if (!_roleConfigs.ContainsKey(key: id) || id.StartsWith(value: "__", comparisonType: StringComparison.Ordinal))
                        throw new ArgumentException(message: "Register a public player chat role before offering it.", paramName: nameof(roleId));
                    roles.Add(item: id);
                }

                _playerChatRoles = roles.AsReadOnly();
            }
        }

        /// <summary>
        /// Log that receives this policy's diagnostics (unknown roles, failing tool-profile factories).
        /// Null uses <see cref="Log.Instance"/>.
        /// </summary>
        public ILog DiagnosticsLog { get; set; }

        private sealed class ProfileToolEntry
        {
            public ProfileToolEntry(string name, Func<string, ILlmTool> factory, ILlmTool sharedInstance)
            {
                Name = name;
                Factory = factory;
                SharedInstance = sharedInstance;
            }

            public string Name { get; }
            public Func<string, ILlmTool> Factory { get; }
            public ILlmTool SharedInstance { get; }
        }

        private sealed class ToolProfileState
        {
            public readonly List<ProfileToolEntry> Tools = new();
            public readonly List<SkillSet> Skills = new();
        }

        private sealed class MaterializedProfileTool
        {
            public MaterializedProfileTool(ProfileToolEntry entry, ILlmTool tool)
            {
                Entry = entry;
                Tool = tool;
            }

            public ProfileToolEntry Entry { get; }
            public ILlmTool Tool { get; }
        }

        private readonly struct PendingProfileTool
        {
            public PendingProfileTool(string key, ProfileToolEntry entry)
            {
                Key = key;
                Entry = entry;
            }

            public string Key { get; }
            public ProfileToolEntry Entry { get; }
        }

        /// <summary>
        /// Applies a role definition: the role's memory, history and LLM settings, prompt reference and overlay,
        /// universal-prefix opt-out, streaming preference, tool profiles, skills and routing profile all become
        /// what the definition says. Applying a definition for a built-in role overrides the shipped one. Tools a
        /// host added directly with <see cref="AddToolForRole"/> and skills added with <see cref="AddSkillForRole"/>
        /// are kept; tools and skills that came from the previous definition's profiles are replaced.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
        /// <exception cref="ArgumentException">The definition has no id.</exception>
        public void ApplyRoleDefinition(RoleDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(paramName: nameof(definition));

            string roleId = (definition.Id ?? "").Trim();
            if (roleId.Length == 0)
                throw new ArgumentException(message: "The role definition has no id.", paramName: nameof(definition));

            RoleDefinition snapshot = definition.Clone();
            snapshot.Id = roleId;
            lock (_lock)
            {
                _roleDefinitions[key: roleId] = snapshot;
                _roleConfigs[key: roleId] = snapshot.ToRoleMemoryConfig();

                if (snapshot.OverrideUniversalPrefix)
                    _overrideUniversalPrefix.Add(item: roleId);
                else
                    _overrideUniversalPrefix.Remove(item: roleId);

                if (snapshot.PersistChatSession)
                    _persistedChatSessions.Add(item: roleId);
                else
                    _persistedChatSessions.Remove(item: roleId);

                if (snapshot.EnableStreaming.HasValue)
                    _streamingOverrides[key: roleId] = snapshot.EnableStreaming.Value;
                else
                    _streamingOverrides.Remove(key: roleId);

                if (string.IsNullOrWhiteSpace(value: snapshot.AdditionalSystemPrompt))
                    _additionalSystemPrompts.Remove(key: roleId);
                else
                    _additionalSystemPrompts[key: roleId] = snapshot.AdditionalSystemPrompt.Trim();

                _enforcedModes.Remove(key: roleId);
                SetToolModeLocked(roleId: roleId, mode: snapshot.ToolMode);
                SetRoleToolProfilesLocked(roleId: roleId, profileIds: snapshot.NormalizedToolProfiles());
                List<SkillSet> inline = NonNullSkills(skills: snapshot.Skills);
                if (inline.Count > 0)
                    _roleInlineSkills[key: roleId] = inline;
                else
                    _roleInlineSkills.Remove(key: roleId);
            }

            SyncDerivedSkills(roleId: roleId);
        }

        /// <summary>Applies each definition in order; a later definition for the same role wins.</summary>
        public void ApplyRoleDefinitions(IEnumerable<RoleDefinition> definitions)
        {
            if (definitions == null) return;

            foreach (RoleDefinition definition in definitions)
                if (definition != null)
                    ApplyRoleDefinition(definition: definition);
        }

        /// <summary>
        /// Returns a copy of the definition last applied to <paramref name="roleId"/> (the shipped one for a
        /// built-in role nobody replaced). Later setter or <see cref="AgentBuilder"/> calls change the live role
        /// without editing this record.
        /// </summary>
        public bool TryGetRoleDefinition(string roleId, out RoleDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                if (_roleDefinitions.TryGetValue(key: roleId.Trim(), value: out RoleDefinition stored))
                {
                    definition = stored.Clone();
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The role id whose system-prompt chain supplies <paramref name="roleId"/>'s base prompt: the definition's
        /// <see cref="RoleDefinition.PromptRoleId"/> when set, otherwise the role itself.
        /// </summary>
        public string ResolvePromptRoleId(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return roleId;

            string trimmed = roleId.Trim();
            lock (_lock)
            {
                if (_roleDefinitions.TryGetValue(key: trimmed, value: out RoleDefinition definition) &&
                    !string.IsNullOrWhiteSpace(value: definition.PromptRoleId))
                    return definition.PromptRoleId.Trim();
            }

            return trimmed;
        }

        /// <summary>Returns the inline base system prompt of the role's definition, when it has one.</summary>
        public bool TryGetInlineSystemPrompt(string roleId, out string prompt)
        {
            prompt = null;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                if (_roleDefinitions.TryGetValue(key: roleId.Trim(), value: out RoleDefinition definition) &&
                    !string.IsNullOrWhiteSpace(value: definition.SystemPrompt))
                {
                    prompt = definition.SystemPrompt.Trim();
                    return true;
                }
            }

            return false;
        }

        /// <summary>Returns the LLM routing profile the role's definition prefers, when it names one.</summary>
        public bool TryGetRoutingProfile(string roleId, out string routingProfileId)
        {
            routingProfileId = null;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                if (_roleDefinitions.TryGetValue(key: roleId.Trim(), value: out RoleDefinition definition) &&
                    !string.IsNullOrWhiteSpace(value: definition.RoutingProfileId))
                {
                    routingProfileId = definition.RoutingProfileId.Trim();
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Registers <paramref name="tool"/> into a tool profile, replacing a tool of the same name (ordinal).
        /// Every role whose profiles include <paramref name="profileId"/> receives this same instance; use the
        /// factory overload for a tool that must know the role it serves.
        /// </summary>
        public ToolRegistrationChange AddToolToProfile(string profileId, ILlmTool tool)
        {
            if (tool == null || string.IsNullOrWhiteSpace(value: tool.Name)) return ToolRegistrationChange.None;

            ILlmTool shared = tool;
            return AddProfileEntry(profileId: profileId, toolName: tool.Name, _ => shared, sharedInstance: shared);
        }

        /// <summary>
        /// Registers a tool factory into a tool profile under <paramref name="toolName"/>, replacing an entry of the
        /// same name (ordinal). The factory receives the role id and runs once per role that uses the profile, the
        /// first time that role's tools are read, so a tool bound to an actor identity serves the right role.
        /// </summary>
        public ToolRegistrationChange AddToolToProfile(string profileId, string toolName,
            Func<string, ILlmTool> factory)
        {
            if (factory == null || string.IsNullOrWhiteSpace(value: toolName)) return ToolRegistrationChange.None;

            return AddProfileEntry(profileId: profileId, toolName: toolName.Trim(), factory: factory,
                sharedInstance: null);
        }

        private ToolRegistrationChange AddProfileEntry(string profileId, string toolName,
            Func<string, ILlmTool> factory, ILlmTool sharedInstance)
        {
            if (string.IsNullOrWhiteSpace(value: profileId)) return ToolRegistrationChange.None;

            profileId = profileId.Trim();
            lock (_lock)
            {
                ToolProfileState profile = GetOrCreateProfileLocked(profileId: profileId);
                for (int i = 0; i < profile.Tools.Count; i++)
                {
                    ProfileToolEntry existing = profile.Tools[index: i];
                    if (!string.Equals(a: existing.Name, b: toolName, comparisonType: StringComparison.Ordinal))
                        continue;

                    if (sharedInstance != null && ReferenceEquals(objA: existing.SharedInstance, objB: sharedInstance))
                        return ToolRegistrationChange.None;

                    profile.Tools[index: i] =
                        new ProfileToolEntry(name: toolName, factory: factory, sharedInstance: sharedInstance);
                    return ToolRegistrationChange.Replaced;
                }

                profile.Tools.Add(item: new ProfileToolEntry(name: toolName, factory: factory,
                    sharedInstance: sharedInstance));
                return ToolRegistrationChange.Added;
            }
        }

        internal bool TryClaimProfileTool(string profileId, ILlmTool tool)
        {
            if (string.IsNullOrWhiteSpace(value: profileId) || tool == null) return false;
            string name = tool.Name;
            if (string.IsNullOrWhiteSpace(value: name)) return false;

            lock (_lock)
            {
                ToolProfileState profile = GetOrCreateProfileLocked(profileId: profileId.Trim());
                foreach (ProfileToolEntry entry in profile.Tools)
                    if (string.Equals(a: entry.Name, b: name, comparisonType: StringComparison.Ordinal))
                        return ReferenceEquals(objA: entry.SharedInstance, objB: tool);

                profile.Tools.Add(item: new ProfileToolEntry(name: name, factory: _ => tool, sharedInstance: tool));
                return true;
            }
        }

        /// <summary>Removes the tool named <paramref name="toolName"/> from a profile. Returns true when one was removed.</summary>
        public bool RemoveToolFromProfile(string profileId, string toolName) =>
            RemoveProfileTool(profileId: profileId, toolName: toolName, expected: null);

        internal bool RemoveOwnedProfileTool(string profileId, string toolName, ILlmTool expected) =>
            expected != null && RemoveProfileTool(profileId: profileId, toolName: toolName, expected: expected);

        private bool RemoveProfileTool(string profileId, string toolName, ILlmTool expected)
        {
            if (string.IsNullOrWhiteSpace(value: profileId) || string.IsNullOrWhiteSpace(value: toolName)) return false;

            lock (_lock)
            {
                if (!_toolProfiles.TryGetValue(key: profileId.Trim(), value: out ToolProfileState profile))
                    return false;

                string name = toolName.Trim();
                return profile.Tools.RemoveAll(entry =>
                    string.Equals(a: entry.Name, b: name, comparisonType: StringComparison.Ordinal)
                    && (expected == null || ReferenceEquals(objA: expected, objB: entry.SharedInstance))) > 0;
            }
        }

        /// <summary>
        /// Adds a skill to a tool profile (replacing a skill of the same name). Every role whose profiles include
        /// <paramref name="profileId"/> gets it in its <c>read_skill</c> catalog, and the first skill a role
        /// receives registers its <c>read_skill</c> / <c>call_skill_tool</c> meta-tools, as
        /// <see cref="AddSkillForRole"/> does.
        /// </summary>
        public void AddSkillToProfile(string profileId, SkillSet skill)
        {
            if (string.IsNullOrWhiteSpace(value: profileId) || skill == null ||
                string.IsNullOrWhiteSpace(value: skill.Name)) return;

            profileId = profileId.Trim();
            List<string> affectedRoles = new();
            lock (_lock)
            {
                ToolProfileState profile = GetOrCreateProfileLocked(profileId: profileId);
                int index = profile.Skills.FindIndex(existing =>
                    string.Equals(a: existing.Name, b: skill.Name, comparisonType: StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                    profile.Skills[index: index] = skill;
                else
                    profile.Skills.Add(item: skill);

                foreach (KeyValuePair<string, List<string>> role in _roleToolProfiles)
                    if (role.Value.Contains(item: profileId))
                        affectedRoles.Add(item: role.Key);
            }

            foreach (string roleId in affectedRoles) SyncDerivedSkills(roleId: roleId);
        }

        /// <summary>Names of every profile that has been registered into or referenced, sorted (ordinal).</summary>
        public IReadOnlyList<string> GetToolProfileIds()
        {
            lock (_lock)
            {
                List<string> ids = new(collection: _toolProfiles.Keys);
                ids.Sort(comparer: StringComparer.Ordinal);
                return ids;
            }
        }

        /// <summary>Snapshot of one profile, or null when nothing was ever registered into it.</summary>
        public ToolProfile GetToolProfile(string profileId)
        {
            if (string.IsNullOrWhiteSpace(value: profileId)) return null;

            lock (_lock)
            {
                if (!_toolProfiles.TryGetValue(key: profileId.Trim(), value: out ToolProfileState profile)) return null;

                List<string> names = new(capacity: profile.Tools.Count);
                foreach (ProfileToolEntry entry in profile.Tools) names.Add(item: entry.Name);

                return new ToolProfile(id: profileId.Trim(), toolNames: names.AsReadOnly(),
                    skills: new List<SkillSet>(collection: profile.Skills).AsReadOnly());
            }
        }

        /// <summary>The tool profiles <paramref name="roleId"/> currently draws tools from, in order.</summary>
        public IReadOnlyList<string> GetToolProfilesForRole(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return Array.Empty<string>();

            lock (_lock)
            {
                return _roleToolProfiles.TryGetValue(key: roleId.Trim(), value: out List<string> profiles)
                    ? new List<string>(collection: profiles).AsReadOnly()
                    : (IReadOnlyList<string>)Array.Empty<string>();
            }
        }

        /// <summary>
        /// Replaces the tool profiles of one role without touching the rest of its configuration. An empty list
        /// detaches the role from every profile; skills that came from the old profiles leave its catalog.
        /// </summary>
        public void SetToolProfilesForRole(string roleId, IReadOnlyList<string> profileIds)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            roleId = roleId.Trim();
            lock (_lock)
            {
                SetRoleToolProfilesLocked(roleId: roleId,
                    profileIds: RoleDefinition.NormalizeProfileIds(profileIds: profileIds));
            }

            SyncDerivedSkills(roleId: roleId);
        }

        /// <summary>
        /// Returns the agent mode enforced for a role (set by an <see cref="AgentBuilder"/> built with
        /// <see cref="AgentBuilder.WithModeEnforcement"/>). Roles without enforcement report false.
        /// </summary>
        public bool TryGetEnforcedMode(string roleId, out AgentMode mode)
        {
            mode = AgentMode.ToolsAndChat;
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                return _enforcedModes.TryGetValue(key: roleId.Trim(), value: out mode);
            }
        }

        /// <summary>
        /// Sets how much of its tool list <paramref name="roleId"/> is offered, from its next request on: the tools of
        /// its profiles and its direct tools (<see cref="GetToolsForRole"/>) and the tools a request brings
        /// (<see cref="ApplyToolMode"/>). The role definition's <see cref="RoleDefinition.ToolMode"/> is the startup
        /// value; applying a definition again resets it. An <see cref="AgentBuilder"/> for the role keeps it.
        /// </summary>
        public void SetToolMode(string roleId, AgentToolMode mode)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            lock (_lock)
            {
                SetToolModeLocked(roleId: roleId.Trim(), mode: mode);
            }
        }

        /// <summary>The tool mode of <paramref name="roleId"/>; <see cref="AgentToolMode.Full"/> unless one was set.</summary>
        public AgentToolMode GetToolMode(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return AgentToolMode.Full;

            lock (_lock)
            {
                return _toolModes.TryGetValue(key: roleId.Trim(), value: out AgentToolMode mode)
                    ? mode
                    : AgentToolMode.Full;
            }
        }

        /// <summary>
        /// Classifies a tool for <see cref="AgentToolMode.ReadOnly"/> by name, over what the tool declares: true keeps
        /// it (an inspection tool that does not declare itself), false drops it (a host tool with a side effect that
        /// does not set <see cref="ILlmTool.IsMutating"/>), null forgets the override. Applies from the next request.
        /// </summary>
        public void SetReadOnlyModeTool(string toolName, bool? keep)
        {
            if (string.IsNullOrWhiteSpace(value: toolName)) return;

            lock (_lock)
            {
                if (keep.HasValue)
                    _readOnlyToolOverrides[key: toolName.Trim()] = keep.Value;
                else
                    _readOnlyToolOverrides.Remove(key: toolName.Trim());
            }
        }

        /// <summary>
        /// Replaces the line a role in <paramref name="mode"/> gets after its system prompt; null restores the default
        /// (<see cref="AgentToolModes.DefaultReadOnlyPromptNote"/>, <see cref="AgentToolModes.DefaultNoToolsPromptNote"/>),
        /// empty sends none. <see cref="AgentToolMode.Full"/> has no line.
        /// </summary>
        public void SetToolModePromptNote(AgentToolMode mode, string note)
        {
            if (mode == AgentToolMode.Full) return;

            lock (_lock)
            {
                _toolModePromptNotes[key: mode] = note == null
                    ? mode == AgentToolMode.ReadOnly
                        ? AgentToolModes.DefaultReadOnlyPromptNote
                        : AgentToolModes.DefaultNoToolsPromptNote
                    : note.Trim();
            }
        }

        /// <summary>The line the role's tool mode adds after its system prompt; empty in <see cref="AgentToolMode.Full"/>.</summary>
        public string GetToolModePromptNote(string roleId)
        {
            AgentToolMode mode = GetToolMode(roleId: roleId);
            if (mode == AgentToolMode.Full) return "";

            lock (_lock)
            {
                return _toolModePromptNotes.TryGetValue(key: mode, value: out string note) ? note ?? "" : "";
            }
        }

        /// <summary>
        /// <paramref name="tools"/> as <paramref name="roleId"/>'s tool mode offers them (see <see cref="AgentToolModes.Apply"/>
        /// and <see cref="SetReadOnlyModeTool"/>). The orchestrator passes a request's own tools through it, so the mode
        /// holds for the tools a host or the orchestrator mode adds to one request too.
        /// </summary>
        public IReadOnlyList<ILlmTool> ApplyToolMode(string roleId, IReadOnlyList<ILlmTool> tools)
        {
            if (tools == null || tools.Count == 0) return tools;

            AgentToolMode mode = GetToolMode(roleId: roleId);
            if (mode == AgentToolMode.Full) return tools;

            Dictionary<string, bool> overrides;
            lock (_lock)
            {
                overrides = _readOnlyToolOverrides.Count == 0
                    ? null
                    : new Dictionary<string, bool>(dictionary: _readOnlyToolOverrides,
                        comparer: StringComparer.OrdinalIgnoreCase);
            }

            // WHY outside the lock: the filter reads tool metadata, which is host code.
            return AgentToolModes.Apply(tools: tools, mode: mode,
                overrideFor: overrides == null
                    ? null
                    : name => overrides.TryGetValue(key: name, value: out bool keep) ? keep : (bool?)null);
        }

        private void SetToolModeLocked(string roleId, AgentToolMode mode)
        {
            if (mode == AgentToolMode.Full)
                _toolModes.Remove(key: roleId);
            else
                _toolModes[key: roleId] = mode;
        }

        /// <summary>Skills of the named profiles, in profile order, de-duplicated by name (first wins).</summary>
        internal List<SkillSet> SnapshotProfileSkills(IReadOnlyList<string> profileIds)
        {
            List<SkillSet> skills = new();
            if (profileIds == null || profileIds.Count == 0) return skills;

            lock (_lock)
            {
                AppendProfileSkillsLocked(profileIds: RoleDefinition.NormalizeProfileIds(profileIds: profileIds),
                    into: skills);
            }

            return skills;
        }

        private ToolProfileState GetOrCreateProfileLocked(string profileId)
        {
            if (!_toolProfiles.TryGetValue(key: profileId, value: out ToolProfileState profile))
            {
                profile = new ToolProfileState();
                _toolProfiles[key: profileId] = profile;
            }

            return profile;
        }

        private void SetRoleToolProfilesLocked(string roleId, List<string> profileIds)
        {
            _profileToolInstances.Remove(key: roleId);
            if (profileIds == null || profileIds.Count == 0)
            {
                _roleToolProfiles.Remove(key: roleId);
                return;
            }

            _roleToolProfiles[key: roleId] = profileIds;
            foreach (string profileId in profileIds) GetOrCreateProfileLocked(profileId: profileId);
        }

        private void AppendProfileSkillsLocked(List<string> profileIds, List<SkillSet> into)
        {
            foreach (string profileId in profileIds)
            {
                if (!_toolProfiles.TryGetValue(key: profileId, value: out ToolProfileState profile)) continue;

                foreach (SkillSet skill in profile.Skills) AddSkillUnique(skills: into, skill: skill);
            }
        }

        private static void AddSkillUnique(List<SkillSet> skills, SkillSet skill)
        {
            if (skill == null || string.IsNullOrWhiteSpace(value: skill.Name)) return;

            foreach (SkillSet existing in skills)
                if (string.Equals(a: existing.Name, b: skill.Name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return;

            skills.Add(item: skill);
        }

        private static List<SkillSet> NonNullSkills(IReadOnlyList<SkillSet> skills)
        {
            List<SkillSet> result = new();
            if (skills == null) return result;

            foreach (SkillSet skill in skills) AddSkillUnique(skills: result, skill: skill);

            return result;
        }

        /// <summary>
        /// Brings the role's skill catalog in line with the skills its definition and profiles supply: stale
        /// derived skills leave, new ones are added, and the meta-tools appear with the first skill.
        /// </summary>
        private void SyncDerivedSkills(string roleId)
        {
            MutableSkillCatalog catalog;
            List<SkillSet> desired = new();
            List<SkillSet> previous;
            bool createdCatalog = false;
            lock (_lock)
            {
                if (_roleInlineSkills.TryGetValue(key: roleId, value: out List<SkillSet> inline))
                    foreach (SkillSet skill in inline)
                        AddSkillUnique(skills: desired, skill: skill);

                if (_roleToolProfiles.TryGetValue(key: roleId, value: out List<string> profiles))
                    AppendProfileSkillsLocked(profileIds: profiles, into: desired);

                _derivedSkills.TryGetValue(key: roleId, value: out previous);
                _roleSkillCatalogs.TryGetValue(key: roleId, value: out catalog);
                if (desired.Count == 0 && (previous == null || previous.Count == 0)) return;

                if (catalog == null && desired.Count > 0)
                {
                    catalog = new MutableSkillCatalog();
                    _roleSkillCatalogs[key: roleId] = catalog;
                    createdCatalog = true;
                }

                if (desired.Count > 0)
                    _derivedSkills[key: roleId] = desired;
                else
                    _derivedSkills.Remove(key: roleId);
            }

            if (catalog == null) return;

            if (previous != null)
                foreach (SkillSet stale in previous)
                    if (!desired.Contains(item: stale) &&
                        ReferenceEquals(objA: catalog.Get(name: stale.Name), objB: stale))
                        catalog.Remove(name: stale.Name);

            foreach (SkillSet skill in desired)
                if (!ReferenceEquals(objA: catalog.Get(name: skill.Name), objB: skill))
                    catalog.AddOrReplace(skill: skill);

            if (createdCatalog)
            {
                RegisterSkillCatalogTools(roleId: roleId, host: catalog);
                return;
            }

            if (catalog.Count == 0) RemoveEmptyCatalog(roleId: roleId, catalog: catalog);
        }

        /// <summary>
        /// Drops a catalog that lost its last skill together with its meta-tools, so a role whose profiles no
        /// longer carry skills is not left offering a <c>read_skill</c> with nothing to read.
        /// </summary>
        private void RemoveEmptyCatalog(string roleId, MutableSkillCatalog catalog)
        {
            lock (_lock)
            {
                // WHY authoring roles keep theirs: the same catalog holds the skills the agent writes next, and its
                // coordinator publishes into it; dropping it would hide every skill authored afterwards.
                if (!_roleSkillCatalogs.TryGetValue(key: roleId, value: out MutableSkillCatalog current) ||
                    !ReferenceEquals(objA: current, objB: catalog) || catalog.Count > 0 ||
                    _builderSkillAuthoring.ContainsKey(key: roleId))
                    return;

                _roleSkillCatalogs.Remove(key: roleId);
                if (!_externalSkillCatalogs.ContainsKey(key: roleId) &&
                    _customTools.TryGetValue(key: roleId, value: out List<ILlmTool> tools))
                {
                    RemoveSkillMetaTools(tools: tools);
                    if (tools.Count == 0) _customTools.Remove(key: roleId);
                }
            }
        }

        /// <summary>Profile tool entries this role uses that have no instance for it yet.</summary>
        private List<PendingProfileTool> CollectMissingProfileTools(string roleId)
        {
            if (roleId == null) return null;

            List<PendingProfileTool> missing = null;
            lock (_lock)
            {
                if (!_roleToolProfiles.TryGetValue(key: roleId, value: out List<string> profiles)) return null;

                _profileToolInstances.TryGetValue(key: roleId,
                    value: out Dictionary<string, MaterializedProfileTool> instances);
                foreach (string profileId in profiles)
                {
                    if (!_toolProfiles.TryGetValue(key: profileId, value: out ToolProfileState profile)) continue;

                    foreach (ProfileToolEntry entry in profile.Tools)
                    {
                        string key = ProfileToolKey(profileId: profileId, toolName: entry.Name);
                        if (instances != null &&
                            instances.TryGetValue(key: key, value: out MaterializedProfileTool cached) &&
                            ReferenceEquals(objA: cached.Entry, objB: entry))
                            continue;

                        missing ??= new List<PendingProfileTool>();
                        missing.Add(item: new PendingProfileTool(key: key, entry: entry));
                    }
                }
            }

            return missing;
        }

        /// <summary>
        /// Runs the missing factories outside the policy lock (they are host code) and publishes the results;
        /// a concurrent reader that published first wins, so a role never sees two instances of one entry.
        /// </summary>
        private void MaterializeProfileTools(string roleId, List<PendingProfileTool> missing)
        {
            List<MaterializedProfileTool> created = new(capacity: missing.Count);
            foreach (PendingProfileTool pending in missing)
            {
                ILlmTool tool = null;
                try
                {
                    tool = pending.Entry.Factory(arg: roleId);
                }
                catch (Exception ex)
                {
                    WarnProfileToolFailure(roleId: roleId, toolName: pending.Entry.Name, ex: ex);
                }

                created.Add(item: new MaterializedProfileTool(entry: pending.Entry, tool: tool));
            }

            lock (_lock)
            {
                if (!_profileToolInstances.TryGetValue(key: roleId,
                        value: out Dictionary<string, MaterializedProfileTool> instances))
                {
                    instances = new Dictionary<string, MaterializedProfileTool>(comparer: StringComparer.Ordinal);
                    _profileToolInstances[key: roleId] = instances;
                }

                for (int i = 0; i < missing.Count; i++)
                {
                    string key = missing[index: i].Key;
                    if (instances.TryGetValue(key: key, value: out MaterializedProfileTool existing) &&
                        ReferenceEquals(objA: existing.Entry, objB: missing[index: i].Entry))
                        continue;

                    instances[key: key] = created[index: i];
                }
            }
        }

        /// <summary>
        /// The role's profile tools, in profile and registration order, without a name already supplied by an
        /// earlier profile or by the role's direct tools (direct tools win). Called under <see cref="_lock"/>.
        /// </summary>
        private List<ILlmTool> ResolveProfileToolsLocked(string roleId, List<ILlmTool> directTools)
        {
            List<ILlmTool> tools = new();
            if (!_roleToolProfiles.TryGetValue(key: roleId, value: out List<string> profiles) ||
                !_profileToolInstances.TryGetValue(key: roleId,
                    value: out Dictionary<string, MaterializedProfileTool> instances))
                return tools;

            HashSet<string> taken = new(comparer: StringComparer.Ordinal);
            if (directTools != null)
                foreach (ILlmTool direct in directTools)
                    if (direct != null && !string.IsNullOrEmpty(value: direct.Name))
                        taken.Add(item: direct.Name);

            foreach (string profileId in profiles)
            {
                if (!_toolProfiles.TryGetValue(key: profileId, value: out ToolProfileState profile)) continue;

                foreach (ProfileToolEntry entry in profile.Tools)
                {
                    if (!instances.TryGetValue(key: ProfileToolKey(profileId: profileId, toolName: entry.Name),
                            value: out MaterializedProfileTool made) ||
                        !ReferenceEquals(objA: made.Entry, objB: entry) || made.Tool == null)
                        continue;

                    string name = string.IsNullOrEmpty(value: made.Tool.Name) ? entry.Name : made.Tool.Name;
                    if (taken.Add(item: name)) tools.Add(item: made.Tool);
                }
            }

            return tools;
        }

        private static string ProfileToolKey(string profileId, string toolName)
        {
            return profileId + "\n" + toolName;
        }

        private bool IsChatOnlyEnforcedLocked(string roleId)
        {
            return _enforcedModes.TryGetValue(key: roleId, value: out AgentMode mode) && mode == AgentMode.ChatOnly;
        }

        /// <summary>
        /// True the first time a non-empty role id with no configuration of any kind is read. Called under
        /// <see cref="_lock"/>.
        /// </summary>
        private bool ShouldWarnUnknownRoleLocked(string roleId)
        {
            if (string.IsNullOrEmpty(value: roleId) || IsRoleConfiguredLocked(roleId: roleId)) return false;

            return _warnedUnknownRoles.Add(item: roleId);
        }

        /// <summary>
        /// True when <paramref name="roleId"/> (ordinal, trimmed) has configuration of any kind: a built-in or applied
        /// role definition, a role config, tools, tool profiles, skills, a prompt overlay, a mode or a runtime context.
        /// CoreAI's internal roles count as configured. The orchestrator refuses a request for a role that is neither
        /// configured here nor given a prompt by the prompt providers.
        /// </summary>
        public bool IsRoleConfigured(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                return IsRoleConfiguredLocked(roleId: roleId.Trim());
            }
        }

        private bool IsRoleConfiguredLocked(string roleId)
        {
            return roleId.StartsWith(value: InternalRolePrefix, comparisonType: StringComparison.Ordinal) ||
                   _roleConfigs.ContainsKey(key: roleId) ||
                   _customTools.ContainsKey(key: roleId) ||
                   _roleSkillCatalogs.ContainsKey(key: roleId) ||
                   _roleToolProfiles.ContainsKey(key: roleId) ||
                   _roleDefinitions.ContainsKey(key: roleId) ||
                   _additionalSystemPrompts.ContainsKey(key: roleId) ||
                   _overrideUniversalPrefix.Contains(item: roleId) ||
                   _streamingOverrides.ContainsKey(key: roleId) ||
                   _toolModes.ContainsKey(key: roleId) ||
                   _runtimeContextProviders.ContainsKey(key: roleId);
        }

        /// <summary>
        /// Persists (or stops persisting) the chat-surface conversation of <paramref name="roleId"/>, from its next
        /// chat turn (<see cref="RoleDefinition.PersistChatSession"/>).
        /// </summary>
        public void SetChatSessionPersisted(string roleId, bool persisted)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            lock (_lock)
            {
                if (persisted)
                    _persistedChatSessions.Add(item: roleId.Trim());
                else
                    _persistedChatSessions.Remove(item: roleId.Trim());
            }
        }

        /// <summary>Whether the chat-surface conversation of <paramref name="roleId"/> is persisted.</summary>
        public bool IsChatSessionPersisted(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (_lock)
            {
                return _persistedChatSessions.Contains(item: roleId.Trim());
            }
        }

        /// <summary>
        /// The loud refusal for a request whose role nothing registers: it names the id, the case-insensitive match
        /// when there is one, and the ways to register the role.
        /// </summary>
        public string DescribeUnknownRole(string roleId)
        {
            string id = roleId?.Trim() ?? "";
            string similar;
            lock (_lock)
            {
                similar = FindCaseInsensitiveRoleLocked(roleId: id);
            }

            string hint = similar != null
                ? $" Role ids are case-sensitive: did you mean '{similar}'?"
                : AgentRoleRegistration.IsPending(roleId: id)
                    ? " An AgentBuilder.Build() for it is queued and applied when CoreAI initialises: send after that."
                    : $" Register it before sending: new AgentBuilder(\"{id}\").WithSystemPrompt(...).Build()" +
                      $".ApplyToPolicy(policy), policy.ApplyRoleDefinition(new RoleDefinition(\"{id}\")) or an " +
                      "AgentRoleDefinitionAsset.";
            return $"Unknown agent role '{id}': nothing registers it.{hint} Built-in roles: " +
                   string.Join(separator: ", ", values: BuiltInAgentRoleIds.AllBuiltInRoles) + ".";
        }

        private string FindCaseInsensitiveRoleLocked(string roleId)
        {
            foreach (string known in _roleConfigs.Keys)
                if (string.Equals(a: known, b: roleId, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return known;

            return null;
        }

        private void WarnUnknownRole(string roleId)
        {
            string similar;
            lock (_lock)
            {
                similar = FindCaseInsensitiveRoleLocked(roleId: roleId);
            }

            string hint = similar != null
                ? $" Role ids are case-sensitive: did you mean '{similar}'?"
                : AgentRoleRegistration.IsPending(roleId: roleId)
                    ? " An AgentBuilder.Build() for this role ran before CoreAI started and is queued; it is " +
                      "applied by AgentBuilder.ApplyPendingBuilds when CoreAI initialises."
                    : " Register it with AgentBuilder, AgentMemoryPolicy.ApplyRoleDefinition or a role " +
                      "definition asset; a role that really needs no configuration can be registered with an " +
                      "empty RoleDefinition to silence this warning.";
            (DiagnosticsLog ?? Log.Instance ?? NullLog.Instance).Warn(
                message: $"[AgentMemoryPolicy] Role '{roleId}' has no configuration, so it runs with the defaults " +
                         $"(memory tool only, chat history on, no role prompt overlay).{hint}",
                tag: LogTag.Core);
        }

        private void WarnProfileToolFailure(string roleId, string toolName, Exception ex)
        {
            bool first;
            lock (_lock)
            {
                first = _warnedProfileToolFailures.Add(item: roleId + "\n" + toolName);
            }

            if (!first) return;

            (DiagnosticsLog ?? Log.Instance ?? NullLog.Instance).Error(
                message:
                $"[AgentMemoryPolicy] The tool-profile factory for '{toolName}' failed for role '{roleId}', so the " +
                $"role is offered no '{toolName}' tool: {ex.GetType().Name}: {ex.Message}",
                tag: LogTag.Core);
        }
    }
}
