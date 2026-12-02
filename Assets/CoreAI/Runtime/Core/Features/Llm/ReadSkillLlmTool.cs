using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// LLM tool that reads skill instructions and metadata. Public so hosts and installers can
    /// attach a read_skill catalog to built-in roles that are not assembled via AgentBuilder.
    /// </summary>
    public static class ReadSkillLlmTool
    {
        /// <summary>
        /// The texts a role's <c>read_skill</c> would return, for a caller that looks across them (the <c>file</c>
        /// tool's <c>list</c> and <c>search</c>). It holds exactly the skills a read by name succeeds for.
        /// </summary>
        internal interface ISkillTextSource
        {
            /// <summary>The readable skills, by name.</summary>
            IReadOnlyList<SkillSet> ReadableSkills();
        }

        /// <summary>
        /// Creates the <c>read_skill</c> tool.
        /// </summary>
        public static ILlmTool Create(IReadOnlyList<SkillSet> skills)
        {
            return Create(skills: skills, allowedToolNames: null);
        }

        internal static ILlmTool Create(IReadOnlyList<SkillSet> skills, IReadOnlyCollection<string> allowedToolNames)
        {
            return new ReadSkillProxy(skills: skills, allowedToolNames: allowedToolNames);
        }

        internal static IReadOnlyList<ILlmTool> BindProjectSkills(IReadOnlyList<ILlmTool> tools,
            ILiveSkillCatalog project)
        {
            List<ILlmTool> bound = null;
            bool projectFilesOffered = false;
            for (int index = 0; index < tools.Count; index++)
            {
                ILlmTool tool = tools[index];
                projectFilesOffered |= tool?.Name == "list_files";
                if (!(tool is ReadSkillProxy reader)) continue;

                bound ??= new List<ILlmTool>(collection: tools);
                bound[index] = reader.BindProject(project: project);
            }

            if (bound == null && projectFilesOffered)
            {
                bound = new List<ILlmTool>(collection: tools)
                {
                    new ReadSkillProxy(skills: Array.Empty<SkillSet>(), allowedToolNames: null, project: project)
                };
            }

            return bound ?? tools;
        }

        internal static bool IsReadSkillProxy(ILlmTool proxy)
        {
            return proxy is ReadSkillProxy;
        }

        /// <summary>
        /// True for a <c>read_skill</c> proxy whose catalog is empty right now. <c>AgentMemoryPolicy.GetToolsForRole</c>
        /// does not offer it: there is nothing to read, and its definition would be paid on every request.
        /// </summary>
        internal static bool OffersNoSkills(ILlmTool tool)
        {
            return tool is ReadSkillProxy proxy && proxy.IsEmpty;
        }

        public static ILlmTool BindForRole(ILlmTool proxy, IAgentMemoryStore store, string roleId)
        {
            if (!IsReadSkillProxy(proxy: proxy)) return proxy;
            return BindForRole(proxy: proxy,
                binding: new CallSkillToolLlmTool.RoleBinding(store: store, roleId: roleId));
        }

        internal static ILlmTool BindForRole(ILlmTool proxy, CallSkillToolLlmTool.RoleBinding binding)
        {
            if (!IsReadSkillProxy(proxy: proxy)) return proxy;
            return ((ReadSkillProxy)proxy).BindForRole(binding: binding);
        }

        /// <summary>Shared read contract for model tools and host adapters: complete entry, one document, or all.</summary>
        public static string ReadSkillJson(IReadOnlyList<SkillSet> skills, string skillName,
            string section = null, bool all = false, IReadOnlyCollection<string> allowedToolNames = null)
        {
            if (skills == null) throw new ArgumentNullException(paramName: nameof(skills));
            List<SkillSet> snapshot = new(collection: skills);
            SkillSetToolResolver.ValidateCatalog(skills: snapshot);
            Dictionary<string, SkillSet> byName = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (SkillSet skill in snapshot)
                if (skill != null)
                    byName.Add(key: skill.Name, value: skill);
            return Execute(skillName: skillName, sectionName: section, all: all, skillsByName: byName,
                allowedToolNames: allowedToolNames);
        }

        private sealed class ReadSkillProxy : LlmToolBase, IAIFunctionLlmTool, ISkillSetMetaLlmTool,
            ISkillTextSource
        {
            private readonly IReadOnlyList<SkillSet> _skills;
            private readonly ILiveSkillCatalog _project;
            private readonly CallSkillToolLlmTool.RoleBinding _roleBinding;

            // WHY: When the backing list is a live MutableSkillCatalog (skill authoring), the index follows
            // the catalog so a skill the model just created/updated is immediately visible here. It is
            // rebuilt only when the catalog's version moves: indexing creates every skill tool's MEAI
            // function by reflection, and doing that per call made every read_skill and every per-request
            // allowlist probe pay the cost of registering the whole catalog again.
            private readonly ILiveSkillCatalog _liveCatalog;
            private readonly object _liveIndexGate = new();
            private readonly SkillIndex _staticIndex;
            private readonly IReadOnlyCollection<string> _allowedToolNames;
            private SkillIndex _liveIndex;
            private string _parametersSchema;

            private sealed class SkillIndex
            {
                public SkillIndex(long version, long projectVersion = 0)
                {
                    Version = version;
                    ProjectVersion = projectVersion;
                }

                public long Version { get; }
                public long ProjectVersion { get; }

                public Dictionary<string, SkillSet> SkillsByName { get; } =
                    new(comparer: StringComparer.OrdinalIgnoreCase);

                public HashSet<string> ToolNames { get; } = new(comparer: StringComparer.OrdinalIgnoreCase);
            }

            public ReadSkillProxy(IReadOnlyList<SkillSet> skills, IReadOnlyCollection<string> allowedToolNames,
                CallSkillToolLlmTool.RoleBinding roleBinding = null, ILiveSkillCatalog project = null)
            {
                _project = project;
                if (skills == null) throw new ArgumentNullException(paramName: nameof(skills));
                _roleBinding = roleBinding;
                _liveCatalog = skills as ILiveSkillCatalog;
                _skills = _liveCatalog ?? (IReadOnlyList<SkillSet>)new List<SkillSet>(collection: skills).AsReadOnly();
                // WHY live catalogs are not walked here: they validate every change themselves, and walking one makes
                // a scoped catalog read its store while the policy that builds this proxy holds its lock.
                if (roleBinding == null && _liveCatalog == null) SkillSetToolResolver.ValidateCatalog(skills: _skills);
                _allowedToolNames = allowedToolNames == null
                    ? null
                    : new List<string>(collection: allowedToolNames).AsReadOnly();
                _staticIndex = _liveCatalog != null || project != null
                    ? null
                    : IndexSkills(skills: _skills, version: 0, roleBinding: roleBinding);
            }

            private static SkillIndex IndexSkills(IReadOnlyList<SkillSet> skills, long version,
                CallSkillToolLlmTool.RoleBinding roleBinding = null, ILiveSkillCatalog project = null, long projectVersion = 0)
            {
                SkillIndex index = new(version: version, projectVersion: projectVersion);
                if (project != null)
                    foreach (SkillSet skill in project)
                        index.SkillsByName[key: skill.Name] = skill;
                foreach (SkillSet skill in skills)
                {
                    if (skill != null && !string.IsNullOrWhiteSpace(value: skill.Name))
                        index.SkillsByName[key: skill.Name] = skill;

                    IEnumerable<SkillToolDescriptor> descriptors = roleBinding == null
                        ? SkillSetToolResolver.BuildDescriptors(skill: skill)
                        : roleBinding.GetDescriptors(skill: skill);
                    foreach (SkillToolDescriptor descriptor in descriptors)
                        if (!string.IsNullOrWhiteSpace(value: descriptor.Name))
                            index.ToolNames.Add(item: descriptor.Name);
                }

                return index;
            }

            private SkillIndex ResolveIndex()
            {
                if (_liveCatalog == null && _project == null) return _staticIndex;

                SkillIndex cached = Volatile.Read(location: ref _liveIndex);
                if (cached != null && cached.Version == (_liveCatalog?.Version ?? 0) &&
                    cached.ProjectVersion == (_project?.Version ?? 0)) return cached;

                lock (_liveIndexGate)
                {
                    cached = _liveIndex;
                    // WHY the version is read BEFORE indexing: a catalog change that lands during the
                    // build leaves the index tagged with the older version, so the next call rebuilds.
                    long version = _liveCatalog?.Version ?? 0;
                    long projectVersion = _project?.Version ?? 0;
                    if (cached != null && cached.Version == version && cached.ProjectVersion == projectVersion)
                        return cached;

                    SkillIndex index = IndexSkills(skills: _skills, version: version, roleBinding: _roleBinding,
                        project: _project, projectVersion: projectVersion);
                    Volatile.Write(location: ref _liveIndex, value: index);
                    return index;
                }
            }

            private Dictionary<string, SkillSet> ResolveSkillsByName()
            {
                return ResolveIndex().SkillsByName;
            }

            /// <inheritdoc />
            public IReadOnlyList<SkillSet> ReadableSkills()
            {
                Dictionary<string, SkillSet> byName = ResolveSkillsByName();
                List<string> names = new(collection: byName.Keys);
                names.Sort(comparer: StringComparer.OrdinalIgnoreCase);
                List<SkillSet> readable = new(capacity: names.Count);
                foreach (string name in names)
                {
                    SkillSet skill = byName[key: name];
                    if (skill == null) continue;

                    // WHY this test and not the catalog's list of names: it is the one a read applies (a skill that
                    // declares tools and has none left for this request is refused), also when no allowlist is set.
                    bool declaresTools = skill.Tools != null && skill.Tools.Count > 0;
                    if (declaresTools)
                    {
                        IEnumerable<SkillToolDescriptor> descriptors = _roleBinding == null
                            ? SkillSetToolResolver.BuildDescriptors(skill: skill)
                            : _roleBinding.GetDescriptors(skill: skill);
                        if (!descriptors.Any(predicate: descriptor =>
                                IsAllowed(toolName: descriptor.Name, allowedToolNames: _allowedToolNames)))
                            continue;
                    }

                    readable.Add(item: skill);
                }

                return readable;
            }

            public override string Name => "read_skill";

            // WHY no call_skill_tool sentence: that proxy is offered only while a skill has tools, and a skill that
            // has them lists the call in its own result (usage).
            public override string Description =>
                "Read a skill's instructions (and its tools, if it has any) by the skill name your prompt or catalog " +
                "gives. Returns the entry document and a list of sections; pass section for one, all=true for all.";

            // WHY cached: the schema is derived by reflection from a fixed delegate and never changes, yet
            // this property is read several times per request (token budgeting, logging, the text tool
            // contract), and each read used to create a whole MEAI function and serialize its schema.
            public override string ParametersSchema =>
                _parametersSchema ??= CreateAIFunction().JsonSchema.GetRawText();

            public override bool AllowDuplicates => true;

            public bool IsEmpty => _skills.Count == 0;

            public bool ContainsSkillTool(string toolName)
            {
                return !string.IsNullOrWhiteSpace(value: toolName) &&
                       ResolveIndex().ToolNames.Contains(item: toolName.Trim());
            }

            public ILlmTool RestrictTo(IReadOnlyCollection<string> allowedToolNames)
            {
                return new ReadSkillProxy(skills: _skills,
                    allowedToolNames: SkillSetToolResolver.IntersectAllowlist(current: _allowedToolNames,
                        requested: allowedToolNames), roleBinding: _roleBinding, project: _project);
            }

            public ILlmTool BindForRole(CallSkillToolLlmTool.RoleBinding binding)
            {
                return new ReadSkillProxy(skills: _skills, allowedToolNames: _allowedToolNames,
                    roleBinding: binding, project: _project);
            }

            internal ILlmTool BindProject(ILiveSkillCatalog project) =>
                new ReadSkillProxy(skills: _skills, allowedToolNames: _allowedToolNames,
                    roleBinding: _roleBinding, project: project);

            public AIFunction CreateAIFunction()
            {
                return AIFunctionFactory.Create(
                    method: (Func<string, string, bool, CancellationToken, string>)Execute,
                    options: new AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }

            private string Execute(
                [Description(description: "Skill name exactly as listed in the catalog.")]
                string skill_name,
                [Description(description: "Optional section name from a previous read_skill call's sections index.")]
                string section = null,
                [Description(description: "Read every document in order. Cannot be combined with section.")]
                bool all = false,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ReadSkillLlmTool.Execute(skillName: skill_name, sectionName: section, all: all,
                    skillsByName: ResolveSkillsByName(),
                    allowedToolNames: _allowedToolNames, roleBinding: _roleBinding);
            }
        }

        private static string Execute(string skillName, string sectionName, bool all,
            Dictionary<string, SkillSet> skillsByName,
            IReadOnlyCollection<string> allowedToolNames,
            CallSkillToolLlmTool.RoleBinding roleBinding = null)
        {
            return JsonConvert.SerializeObject(
                value: ExecuteObject(skillName: skillName, sectionName: sectionName, all: all,
                    skillsByName: skillsByName, allowedToolNames: allowedToolNames, roleBinding: roleBinding));
        }

        private static object ExecuteObject(string skillName, string sectionName, bool all,
            Dictionary<string, SkillSet> skillsByName,
            IReadOnlyCollection<string> allowedToolNames,
            CallSkillToolLlmTool.RoleBinding roleBinding = null)
        {
            if (string.IsNullOrWhiteSpace(value: skillName))
                return new
                {
                    success = false,
                    error = "skill_name is required.",
                    available = AvailableSkillNames(skillsByName: skillsByName, allowedToolNames: allowedToolNames,
                        roleBinding: roleBinding)
                };

            string trimmed = skillName.Trim();

            if (skillsByName.TryGetValue(key: trimmed, value: out SkillSet skill))
            {
                List<object> toolSchemas = new();
                IEnumerable<SkillToolDescriptor> boundDescriptors = roleBinding == null
                    ? SkillSetToolResolver.BuildDescriptors(skill: skill)
                    : roleBinding.GetDescriptors(skill: skill);
                foreach (SkillToolDescriptor descriptor in boundDescriptors)
                {
                    if (!IsAllowed(toolName: descriptor.Name, allowedToolNames: allowedToolNames)) continue;

                    toolSchemas.Add(item: new
                    {
                        tool_name = descriptor.Name,
                        description = descriptor.Description,
                        parameters_schema = ParseSchemaOrRaw(schema: descriptor.ParametersSchema),
                        invocable = descriptor.CanInvoke
                    });
                }

                // WHY: A skill that declares tools but has them all filtered out by the allowlist is genuinely
                // unavailable. An instructions-only skill (no tools at all — common for agent-authored
                // skills) is still readable: return its instructions with an empty tool list.
                bool declaresTools = skill.Tools != null && skill.Tools.Count > 0;
                if (toolSchemas.Count == 0 && declaresTools)
                    return new
                    {
                        success = false,
                        error = $"Skill '{trimmed}' is not available for the current tool allowlist.",
                        available = AvailableSkillNames(skillsByName: skillsByName, allowedToolNames: allowedToolNames,
                            roleBinding: roleBinding)
                    };

                object result = BuildSkillResult(skill: skill, sectionName: sectionName, all: all,
                    toolSchemas: toolSchemas);
                return SkillAuthoringCoordinator.IsAgentAuthored(skill: skill)
                    ? MarkAgentAuthored(result: result)
                    : result;
            }

            foreach (KeyValuePair<string, SkillSet> kvp in skillsByName)
                if (kvp.Key.IndexOf(value: trimmed, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                    trimmed.IndexOf(value: kvp.Key, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0)
                    return new
                    {
                        success = false,
                        error = $"Skill '{trimmed}' not found. Did you mean '{kvp.Key}'?",
                        available = AvailableSkillNames(skillsByName: skillsByName, allowedToolNames: allowedToolNames,
                            roleBinding: roleBinding)
                    };

            return new
            {
                success = false,
                error = $"Skill '{trimmed}' not found.",
                available = AvailableSkillNames(skillsByName: skillsByName, allowedToolNames: allowedToolNames,
                    roleBinding: roleBinding)
            };
        }

        /// <summary>
        /// Builds the same JSON payload <c>read_skill</c> returns for a single skill (name, instructions,
        /// tool schemas, usage), for host-side preloading of a skill into agent history without the agent
        /// having to call the tool. Unlike the interactive path this is not gated on the skill having
        /// callable tools — an instructions-only skill still yields a payload. Returns null for a null or
        /// unnamed skill.
        /// <para>
        /// WHY this path is deliberately NOT staged like the interactive one: preloading is the host
        /// putting a skill into history on purpose, so it wants the whole document. Handing back an
        /// entry page plus an index nobody asked the agent to follow would leave a preloaded skill
        /// permanently half-loaded.
        /// </para>
        /// </summary>
        internal static string BuildSkillPayloadJson(SkillSet skill)
        {
            if (skill == null || string.IsNullOrWhiteSpace(value: skill.Name)) return null;

            return ReadSkillJson(skills: new[] { skill }, skillName: skill.Name, all: true);
        }

        /// <summary>
        /// Builds the read_skill payload, staged: the entry document plus a section index when the
        /// skill has several parts, or one named section when the caller asks for it.
        /// </summary>
        /// <remarks>
        /// WHY: a skill assembled from five documents used to arrive as one blob, so a reader paid for
        /// all of it to use any of it. A single-part skill is returned exactly as it always was — the
        /// staging must not change what an existing skill looks like.
        /// </remarks>
        private static object BuildSkillResult(SkillSet skill, string sectionName, bool all,
            List<object> toolSchemas)
        {
            const string ToolUsage =
                "Call call_skill_tool(tool_name, arguments_json) to use any tool listed above. " +
                "arguments_json is a JSON object string with the parameter names and values.";
            const string StagedUsage =
                "This skill is written across several documents: the text above is its entry document, and " +
                "`sections` lists the others. Read one with read_skill(skill_name, section) when you need it; " +
                "all=true returns every document at once and may be cut short.";
            const string SectionOnlyUsage =
                "One document of this skill; read_skill(skill_name) returns its entry document and the others' names.";

            IReadOnlyList<SkillSection> sections = skill.Sections;
            bool staged = sections != null && sections.Count > 1;
            // WHY: a skill without tools has nothing to call, and a sectioned one is read several times per
            // turn, so the call_skill_tool sentence would be paid on every read for no use. Single-document
            // skills keep their usage text unchanged.
            bool hasTools = toolSchemas.Count > 0;

            if (all && !string.IsNullOrWhiteSpace(value: sectionName))
                return new { success = false, skill = skill.Name, error = "Choose either section or all, not both." };

            if (all)
                return new
                {
                    success = true,
                    skill = skill.Name,
                    instructions = skill.Instructions,
                    sections = SectionNames(sections: sections, startIndex: 0),
                    tools = toolSchemas,
                    usage = ToolUsage
                };

            if (!string.IsNullOrWhiteSpace(value: sectionName))
            {
                if (skill.TryGetSection(sectionName: sectionName, section: out SkillSection wanted))
                    return new
                    {
                        success = true,
                        skill = skill.Name,
                        section = wanted.Name,
                        instructions = wanted.Content,
                        tools = toolSchemas,
                        usage = staged && !hasTools ? SectionOnlyUsage : ToolUsage
                    };

                return new
                {
                    success = false,
                    skill = skill.Name,
                    error = $"Skill '{skill.Name}' has no section '{sectionName.Trim()}'.",
                    sections = SectionNames(sections: sections, startIndex: 0)
                };
            }

            if (!staged)
                return new
                {
                    success = true,
                    skill = skill.Name,
                    instructions = skill.Instructions,
                    tools = toolSchemas,
                    usage = ToolUsage
                };

            return new
            {
                success = true,
                skill = skill.Name,
                section = sections[index: 0].Name,
                instructions = sections[index: 0].Content,
                sections = SectionNames(sections: sections, startIndex: 1),
                tools = toolSchemas,
                usage = hasTools ? ToolUsage + " " + StagedUsage : StagedUsage
            };
        }

        /// <summary>
        /// Labels a skill an agent wrote with <c>manage_skills</c>, so its text reads as agent notes rather than host
        /// instructions. Host skills are returned unchanged.
        /// </summary>
        private static object MarkAgentAuthored(object result)
        {
            JObject marked = JObject.FromObject(o: result);
            marked[propertyName: "agent_authored"] = true;
            return marked;
        }

        /// <summary>Section names from <paramref name="startIndex"/> onward, for the index a reader picks from.</summary>
        private static string[] SectionNames(IReadOnlyList<SkillSection> sections, int startIndex)
        {
            if (sections == null || sections.Count <= startIndex) return Array.Empty<string>();

            string[] names = new string[sections.Count - startIndex];
            for (int i = startIndex; i < sections.Count; i++) names[i - startIndex] = sections[index: i].Name;

            return names;
        }

        private static bool IsAllowed(string toolName, IReadOnlyCollection<string> allowedToolNames)
        {
            if (allowedToolNames == null) return true;

            foreach (string allowed in allowedToolNames)
                if (string.Equals(a: allowed?.Trim(), b: toolName, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private static List<string> AvailableSkillNames(Dictionary<string, SkillSet> skillsByName,
            IReadOnlyCollection<string> allowedToolNames,
            CallSkillToolLlmTool.RoleBinding roleBinding = null)
        {
            if (allowedToolNames == null) return new List<string>(collection: skillsByName.Keys);

            List<string> names = new();
            foreach (KeyValuePair<string, SkillSet> kvp in skillsByName)
            {
                // WHY: Instructions-only skills (no tools) are always listable; tool-bearing skills are listed
                // only when at least one of their tools survives the allowlist.
                bool declaresTools = kvp.Value?.Tools != null && kvp.Value.Tools.Count > 0;
                IEnumerable<SkillToolDescriptor> descriptors = roleBinding == null
                    ? SkillSetToolResolver.BuildDescriptors(skill: kvp.Value)
                    : roleBinding.GetDescriptors(skill: kvp.Value);
                bool anyToolAllowed = !declaresTools || descriptors
                    .Any(d => IsAllowed(toolName: d.Name, allowedToolNames: allowedToolNames));
                if (anyToolAllowed) names.Add(item: kvp.Key);
            }

            return names;
        }

        private static object ParseSchemaOrRaw(string schema)
        {
            if (string.IsNullOrWhiteSpace(value: schema)) return new JObject();

            try
            {
                return JToken.Parse(json: schema);
            }
            catch
            {
                return schema;
            }
        }
    }
}
