using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// The agent's one tool for reading and changing the text it works on (<c>file</c>): a mod's source and a
    /// skill's documents are addressed as files, <c>mods/&lt;mod_id&gt;.lua</c>, <c>skills/&lt;name&gt;.md</c> and
    /// <c>skills/&lt;name&gt;/&lt;document&gt;.md</c>, with the same actions for both: <c>list</c>,
    /// <c>read</c>, <c>search</c>, <c>edit</c> (exact replacement of part of the text), <c>write</c> (the whole
    /// text; it creates what does not exist) and <c>delete</c>, and for the folders mods are kept in,
    /// <c>mkdir</c> and <c>move</c>.
    /// </summary>
    /// <remarks>
    /// WHY these argument names (<c>file_path</c>, <c>old_string</c>, <c>new_string</c>, <c>replace_all</c>,
    /// <c>offset</c>, <c>limit</c>, <c>content</c>): they are the ones the file tools of coding assistants use, so
    /// a model meets a shape it already knows; an edit follows the same rule too (an exact match that is unique
    /// unless <c>replace_all</c>).
    /// WHY a router and not a second implementation: every call is turned into a call of the
    /// <c>manage_mods</c>, <c>manage_skills</c> or <c>read_skill</c> the same request offers
    /// (<see cref="IRequestToolRouter"/>), so authorization, the per-agent call gate, rate limits, live reload,
    /// revisions and persistence are those of the tool that owns the text. Nothing can be read or changed through
    /// <c>file</c> that the request could not read or change through that tool: in a read-only turn, or under an
    /// allowlist without the owning tool, the call is refused. Outside a request (MCP, a host that invokes the
    /// function itself) the tool refuses, because nothing there says which tools the caller may reach. Listing and searching skills run here, over exactly the skills the role's
    /// <c>read_skill</c> returns (<see cref="ReadSkillLlmTool.ISkillTextSource"/>), as a call of that tool.
    /// </remarks>
    public static class FileLlmTool
    {
        /// <summary>The tool's name in a request.</summary>
        public const string ToolName = "file";

        internal const string ModsTool = "manage_mods";
        internal const string SkillsTool = "manage_skills";
        internal const string ReadSkillTool = "read_skill";

        private const string ModsRoot = "mods";

        private static readonly Router SharedSkillRouter = new();

        internal static ReadSkillLlmTool.ISkillTextSource FindSkillReader(IReadOnlyList<ILlmTool> tools)
        {
            return FindToolByName(tools: tools, name: ReadSkillTool) as ReadSkillLlmTool.ISkillTextSource;
        }

        internal static bool IsSkillPath(string path) =>
            string.Equals(a: path, b: "Skills", comparisonType: StringComparison.OrdinalIgnoreCase) ||
            (path?.StartsWith(value: "Skills/", comparisonType: StringComparison.OrdinalIgnoreCase) ?? false);

        internal static bool TryGetProjectSkillName(string path, out string name)
        {
            name = null;
            const string suffix = "/SKILL.md";
            if (!IsSkillPath(path: path) || !path.EndsWith(value: suffix, comparisonType: StringComparison.OrdinalIgnoreCase))
                return false;
            int end = path.Length - suffix.Length;
            if (end <= 7 || path.IndexOf(value: '/', startIndex: 7) != end) return false;
            name = path.Substring(startIndex: 7, length: end - 7).Trim();
            return name.Length > 0;
        }

        private static ILlmTool FindToolByName(IReadOnlyList<ILlmTool> tools, string name)
        {
            if (tools != null)
                foreach (ILlmTool tool in tools)
                    if (tool?.Name == name) return tool;
            return null;
        }

        internal static bool TryResolveSkillFile(IDictionary<string, object> arguments, IReadOnlyList<ILlmTool> tools,
            out ResolvedLlmToolInvocation invocation, out string error) =>
            SharedSkillRouter.Resolve(arguments: arguments, requestTools: tools,
                canonicalDelete: true, invocation: out invocation, error: out error);

        internal static bool TryResolveUnifiedList(IReadOnlyList<ILlmTool> tools,
            Func<CancellationToken, Task<string>> listProject, string path,
            out ResolvedLlmToolInvocation invocation, out string error)
        {
            ILlmTool reader = FindToolByName(tools: tools, name: ReadSkillTool);
            if (!(reader is ReadSkillLlmTool.ISkillTextSource source))
            {
                invocation = null;
                error = "This request cannot read skill files.";
                return false;
            }

            AIFunction function = AIFunctionFactory.Create(
                method: (Func<CancellationToken, Task<string>>)ListAsync,
                options: new AIFunctionFactoryOptions { Name = ReadSkillTool });
            invocation = new ResolvedLlmToolInvocation(descriptor: new SkillToolDescriptor(skill: null,
                sourceTool: reader, name: ReadSkillTool, description: "", parametersSchema: function.JsonSchema.GetRawText(),
                jsonTool: null, function: function), arguments: new JObject()) { RunsItsOwnFunction = true };
            error = null;
            return true;

            async Task<string> ListAsync(CancellationToken cancellationToken)
            {
                JObject result = JObject.Parse(json: await listProject(arg: cancellationToken));
                if (!(result["paths"] is JArray paths)) return result.ToString(formatting: Formatting.None);
                HashSet<string> emitted = new(collection: paths.Values<string>(), comparer: StringComparer.Ordinal);
                foreach (SkillSet skill in source.ReadableSkills())
                {
                    bool hasLegacyEntry = HasLegacySkillSection(skill: skill);
                    Add(candidate: skill.ProjectEntryPath ?? (hasLegacyEntry ? "Skills/" + skill.Name + ".md" :
                        "Skills/" + skill.Name + "/SKILL.md"));
                    IReadOnlyList<SkillSection> sections = skill.Sections;
                    if (sections == null) continue;
                    for (int index = 0; index < sections.Count; index++)
                    {
                        string section = sections[index].Name;
                        if (skill.ProjectEntryPath != null) continue;
                        if (string.Equals(a: section, b: "SKILL", comparisonType: StringComparison.OrdinalIgnoreCase))
                            section = "skill";
                        Add(candidate: "Skills/" + skill.Name + "/" + section + ".md");
                    }
                }

                return result.ToString(formatting: Formatting.None);

                void Add(string candidate)
                {
                    if (string.IsNullOrEmpty(value: path) ||
                        string.Equals(a: candidate, b: path, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                        candidate.StartsWith(value: path + "/", comparisonType: StringComparison.OrdinalIgnoreCase))
                        if (emitted.Add(item: candidate)) paths.Add(item: candidate);
                }
            }
        }

        private static bool HasLegacySkillSection(SkillSet skill)
        {
            IReadOnlyList<SkillSection> sections = skill.Sections;
            if (sections != null)
                foreach (SkillSection section in sections)
                    if (string.Equals(a: section.Name, b: "SKILL", comparisonType: StringComparison.OrdinalIgnoreCase))
                        return true;
            return false;
        }

        private static IDictionary<string, object> ResolveSkillEntryPath(IDictionary<string, object> arguments,
            IReadOnlyList<ILlmTool> tools, bool canonicalDelete)
        {
            string path = ReadString(arguments: arguments, key: "file_path");
            if ((!canonicalDelete && string.Equals(a: ReadString(arguments: arguments, key: "action"), b: "delete",
                    comparisonType: StringComparison.OrdinalIgnoreCase)) ||
                !IsSkillPath(path: path) || !path.EndsWith(value: "/SKILL.md", comparisonType: StringComparison.Ordinal))
                return arguments;

            const int rootLength = 7;
            int slash = path.IndexOf(value: '/', startIndex: rootLength);
            if (slash <= rootLength || slash != path.Length - "/SKILL.md".Length) return arguments;

            ReadSkillLlmTool.ISkillTextSource reader = FindSkillReader(tools: tools);
            if (reader == null) return arguments;
            string name = path.Substring(startIndex: rootLength, length: slash - rootLength);
            foreach (SkillSet skill in reader.ReadableSkills())
                if (string.Equals(a: skill.Name, b: name, comparisonType: StringComparison.OrdinalIgnoreCase) &&
                    HasLegacySkillSection(skill: skill)) return arguments;

            return new Dictionary<string, object>(dictionary: arguments)
            {
                ["file_path"] = path.Substring(startIndex: 0, length: slash) + ".md"
            };
        }
        private const string SkillsRoot = "skills";

        private const string RootsHelp =
            "Paths start with mods/ (a mod's Lua source: mods/<mod_id>.lua, in a folder: mods/Games/<mod_id>.lua) " +
            "or drafts/ (a failed mod submission) or skills/ (a skill's main document: skills/<name>.md; a further document: " +
            "skills/<name>/<document>.md). list and search take mods, a folder of mods, skills, or one of those files.";

        private const string ValidActions = "list, read, search, edit, write, delete, mkdir, move";

        // WHY these two keys: a list or a search of skills is not a call the skill reader has, so the route carries
        // it under names the reader's own arguments never use.
        internal const string SkillSearchKey = "search";
        internal const string SkillListKey = "list";

        /// <summary>The path a mod's source has in this tool: <c>mods/&lt;folder&gt;/&lt;mod_id&gt;.lua</c>.</summary>
        public static string ModPath(string folder, string modId)
        {
            string branch = (folder ?? "").Trim().Trim('/');
            return ModsRoot + "/" + (branch.Length == 0 ? "" : branch + "/") + (modId ?? "").Trim() + ".lua";
        }

        /// <summary>The distinct virtual path of a draft for a mod.</summary>
        public static string DraftPath(string folder, string modId)
        {
            return "drafts" + ModPath(folder: folder, modId: modId).Substring(startIndex: ModsRoot.Length);
        }

        /// <summary>
        /// The path a skill's document has in this tool: <c>skills/&lt;name&gt;.md</c> for the main one (a null or
        /// empty <paramref name="document"/>), <c>skills/&lt;name&gt;/&lt;document&gt;.md</c> for a further one.
        /// </summary>
        public static string SkillPath(string skill, string document)
        {
            string name = (skill ?? "").Trim();
            string part = (document ?? "").Trim();
            return part.Length == 0 ? SkillsRoot + "/" + name + ".md" : SkillsRoot + "/" + name + "/" + part + ".md";
        }

        internal const string OutsideRequestMessage =
            "file: this tool works only inside an agent's own request, where it reaches the tools that request " +
            "offers. Call manage_mods, manage_skills or read_skill directly here.";

        /// <summary>Creates the tool. It holds no tools of its own: each call is resolved among its request's.</summary>
        public static ILlmTool Create()
        {
            return new Router();
        }

        /// <summary>True for the <c>file</c> tool, which a surface that is not an agent's request must not offer.</summary>
        public static bool IsFileTool(ILlmTool tool)
        {
            return tool is Router;
        }

        private sealed class Router : LlmToolBase, IAIFunctionLlmTool, IResolvedLlmToolCallProvider,
            IRequestToolRouter
        {
            private AIFunction _function;

            public override string Name => ToolName;
            public override bool AllowDuplicates => true;

            // WHY this short: the definition is sent with every request; the rules of an edit are in its refusals.
            public override string Description =>
                "Read and change text as files: mods/<mod_id>.lua is a mod's source, skills/<name>.md a skill's " +
                "main document, skills/<name>/<document>.md a further one. Project documents use their project path. Reads return text (offset and " +
                "limit page a long mod). search lists the lines under file_path that hold pattern. edit replaces " +
                "old_string, copied exactly from a read, with new_string; prefer it to write for any change of " +
                "part of a text. write stores the whole text and creates the mod or skill when it does not exist " +
                "(a new skill's first line is its summary). list shows what exists under mods, a folder of mods, " +
                "skills or one skill. mkdir makes a folder for mods (mods/Games/Arcade); move puts a mod into the " +
                "folder `to`, or renames or re-parents a folder. delete removes a mod, an empty folder, a skill or " +
                "a skill document for good: only when the player asked for it or it is certainly no longer " +
                "needed; to stop a mod, disable it instead. Failed mod writes and edits leave source under drafts/. " +
                "Editing a draft retries the load.";

            private const string ActionDescription = "list, read, search, edit, write, delete, mkdir or move";
            private const string PathDescription = "mods, skills, mods/<mod_id>.lua, skills/<name>.md or skills/<name>/<document>.md";
            private const string PatternDescription = "search: text or a regular expression, case ignored";
            private const string FromLineDescription = "read: first line of a mod's page, 1-based";
            private const string LineCountDescription = "read: how many lines of a mod to return";

            private const string OldTextDescription =
                "edit: the exact text to replace; it must occur once unless replace_all";

            private const string NewTextDescription = "edit: replacement for old_string (empty deletes it)";
            private const string ReplaceAllDescription = "edit: replace every occurrence of old_string";
            private const string ContentDescription = "write: the whole new text";
            private const string ToDescription = "move: the destination folder, or a folder's new path";

            public override string ParametersSchema => JsonParams(
                ("action", "string", true, ActionDescription),
                ("file_path", "string", true, PathDescription),
                ("offset", "integer", false, FromLineDescription),
                ("limit", "integer", false, LineCountDescription),
                ("old_string", "string", false, OldTextDescription),
                ("new_string", "string", false, NewTextDescription),
                ("replace_all", "boolean", false, ReplaceAllDescription),
                ("content", "string", false, ContentDescription),
                ("to", "string", false, ToDescription),
                ("pattern", "string", false, PatternDescription)
            );

            public AIFunction CreateAIFunction()
            {
                return _function ??= AIFunctionFactory.Create(
                    method: (Func<string, string, int, int, string, string, bool, string, string, string,
                        CancellationToken, Task<string>>)ExecuteAsync,
                    options: new AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }

            // WHY the body refuses: the execution policy never runs it (it runs the resolved target), so a call that
            // arrives here came from a surface with no request behind it, and no list of tools the caller may reach.
            private Task<string> ExecuteAsync(
                [Description(description: ActionDescription)]
                string action,
                [Description(description: PathDescription)]
                string file_path,
                [Description(description: FromLineDescription)]
                int offset = 0,
                [Description(description: LineCountDescription)]
                int limit = 0,
                [Description(description: OldTextDescription)]
                string old_string = null,
                [Description(description: NewTextDescription)]
                string new_string = null,
                [Description(description: ReplaceAllDescription)]
                bool replace_all = false,
                [Description(description: ContentDescription)]
                string content = null,
                [Description(description: ToDescription)]
                string to = null,
                [Description(description: PatternDescription)]
                string pattern = null,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(result: SkillSetToolResolver.SerializeFailure(message: OutsideRequestMessage,
                    available: null));
            }

            /// <inheritdoc />
            public bool TryResolveInvocation(IDictionary<string, object> arguments,
                out ResolvedLlmToolInvocation invocation, out string error)
            {
                invocation = null;
                error = OutsideRequestMessage;
                return false;
            }

            /// <inheritdoc />
            public bool TryResolveInvocation(IDictionary<string, object> arguments,
                IReadOnlyList<ILlmTool> requestTools, out ResolvedLlmToolInvocation invocation, out string error)
            {
                return Resolve(arguments: arguments, requestTools: requestTools, canonicalDelete: false,
                    invocation: out invocation, error: out error);
            }

            internal bool Resolve(IDictionary<string, object> arguments, IReadOnlyList<ILlmTool> requestTools,
                bool canonicalDelete, out ResolvedLlmToolInvocation invocation, out string error)
            {
                invocation = null;
                string path = ReadString(arguments: arguments, key: "file_path");
                bool projectSkill = false;
                if (IsSkillPath(path: path) && FindSkillReader(tools: requestTools) is { } reader)
                    foreach (SkillSet skill in reader.ReadableSkills())
                        if (skill.ProjectEntryPath == path)
                        {
                            projectSkill = true;
                            break;
                        }

                if (!projectSkill) arguments = ResolveSkillEntryPath(arguments: arguments, tools: requestTools,
                    canonicalDelete: canonicalDelete);
                if (!TryRoute(arguments: arguments, toolName: out string toolName, mapped: out JObject mapped,
                        error: out error, includeProjectPaths: true, projectSkill: projectSkill))
                    return false;

                ILlmTool target = FindTool(tools: requestTools, name: toolName);
                bool acrossSkills = toolName == ReadSkillTool &&
                                    (mapped.ContainsKey(propertyName: SkillSearchKey) ||
                                     mapped.ContainsKey(propertyName: SkillListKey));
                if (acrossSkills)
                {
                    if (target is ReadSkillLlmTool.ISkillTextSource source)
                    {
                        invocation = new ResolvedLlmToolInvocation(
                            descriptor: AcrossSkills(reader: target, source: source), arguments: mapped)
                        {
                            RunsItsOwnFunction = true
                        };
                        return true;
                    }

                    // WHY no other source: the reader is what decides which skills this request may see, so a
                    // list or a search taken from anywhere else could show a skill a read would refuse.
                    error = "file: this request offers no skills to read, so skills/ cannot be listed or " +
                            "searched in it.";
                    return false;
                }

                if (target == null)
                {
                    error = toolName == ModsTool
                        ? "file: this request does not offer manage_mods, so mods/ is not available in it."
                        : toolName == ReadSkillTool
                            ? "file: this request offers no skills to read, so skills/ cannot be read in it."
                            : toolName == SkillsTool
                                ? "file: this request does not offer manage_skills, so skills cannot be changed in it."
                                : "file: this request does not offer the tool for this project document.";
                    return false;
                }

                foreach (SkillToolDescriptor descriptor in
                         SkillSetToolResolver.BuildToolDescriptors(tools: new[] { target }))
                {
                    if (!string.Equals(a: descriptor.Name, b: toolName, comparisonType: StringComparison.Ordinal))
                        continue;
                    // WHY a search is not reworded: its message quotes the pattern, which is any text at all, and
                    // names no argument of the owning tool.
                    bool search = (string)mapped[propertyName: "action"] == "search";
                    invocation = new ResolvedLlmToolInvocation(descriptor: descriptor, arguments: mapped,
                        rewriteResult: search ? null : toolName == ReadSkillTool ? SkillReadInFileWords : InFileWords);
                    return true;
                }

                error = $"file: the {toolName} tool cannot be called from here.";
                return false;
            }

            /// <summary>
            /// The call that lists or searches the skills <paramref name="source"/> holds. It is described as a call
            /// of <paramref name="reader"/> (the role's <c>read_skill</c>), so the policy applies that tool's rules.
            /// </summary>
            private static SkillToolDescriptor AcrossSkills(ILlmTool reader,
                ReadSkillLlmTool.ISkillTextSource source)
            {
                AIFunction function = AIFunctionFactory.Create(
                    method: (SkillTextsCall)new SkillTexts(source: source).Run,
                    options: new AIFunctionFactoryOptions { Name = ReadSkillTool });
                return new SkillToolDescriptor(skill: null, sourceTool: reader, name: ReadSkillTool,
                    description: "", parametersSchema: function.JsonSchema.GetRawText(), jsonTool: null,
                    function: function);
            }

            private delegate string SkillTextsCall(string skill_name = null, string section = null,
                string search = null, bool list = false, bool main_only = false);

            private sealed class SkillTexts
            {
                private readonly ReadSkillLlmTool.ISkillTextSource _source;

                public SkillTexts(ReadSkillLlmTool.ISkillTextSource source)
                {
                    _source = source;
                }

                public string Run(string skill_name = null, string section = null, string search = null,
                    bool list = false, bool main_only = false)
                {
                    return search == null
                        ? ListSkills(skills: _source.ReadableSkills(), only: skill_name)
                        : SearchSkills(skills: _source.ReadableSkills(), only: skill_name, document: section,
                            pattern: search, mainOnly: main_only);
                }
            }

            private ILlmTool FindTool(IReadOnlyList<ILlmTool> tools, string name)
            {
                if (tools == null) return null;
                foreach (ILlmTool tool in tools)
                    if (tool != null && !ReferenceEquals(objA: tool, objB: this) &&
                        string.Equals(a: tool.Name, b: name, comparisonType: StringComparison.Ordinal))
                        return tool;

                return null;
            }
        }

        /// <summary>
        /// Turns a <c>file</c> call into the call of the tool that owns the text. Pure: reads only the arguments.
        /// </summary>
        internal static bool TryRoute(IDictionary<string, object> arguments, out string toolName, out JObject mapped,
            out string error, bool includeProjectPaths = false, bool projectSkill = false)
        {
            toolName = null;
            mapped = null;
            error = null;
            string action = (ReadString(arguments: arguments, key: "action") ?? "").Trim().ToLowerInvariant();
            if (action != "list" && action != "read" && action != "search" && action != "edit" &&
                action != "write" && action != "delete" && action != "mkdir" && action != "move")
            {
                error = $"file: unknown action '{action}'. Valid: {ValidActions}.";
                return false;
            }

            string path = (ReadString(arguments: arguments, key: "file_path") ?? "").Trim()
                .Replace(oldChar: '\\', newChar: '/').Trim('/');
            int slash = path.IndexOf(value: '/');
            string root = (slash < 0 ? path : path.Substring(startIndex: 0, length: slash)).ToLowerInvariant();
            string rest = slash < 0 ? "" : path.Substring(startIndex: slash + 1).Trim('/');
            bool draft = root == "drafts";
            if (projectSkill || (root != ModsRoot && root != SkillsRoot && !draft))
            {
                if (!includeProjectPaths || (path.Length == 0 && action != "list") ||
                    (path.Length > 0 && !CoreAIProjectFiles.IsPath(path: path)))
                {
                    error = "file: " + RootsHelp;
                    return false;
                }

                switch (action)
                {
                    case "list": toolName = "list_files"; break;
                    case "read": toolName = "read_file"; break;
                    case "write": toolName = "write_file"; break;
                    case "edit": toolName = "edit_file"; break;
                    case "delete": toolName = "delete_file"; break;
                    default: error = "That action is unavailable for project documents."; return false;
                }

                mapped = new JObject { ["path"] = path };
                if (action == "write") mapped["content"] = ReadString(arguments: arguments, key: "content");
                if (action == "edit")
                {
                    mapped["old"] = ReadString(arguments: arguments, key: "old_string");
                    mapped["new"] = ReadString(arguments: arguments, key: "new_string");
                }

                return true;
            }

            // WHY refused and not tidied: a path with an empty or dot segment names nothing the model could have
            // read in a listing, and dropping the segment would run the call on some other path.
            foreach (string segment in path.Split('/'))
            {
                string name = segment.Trim();
                if (name.Length == 0 || name == "." || name == "..")
                {
                    error = $"file: '{path}' has an empty or dot segment. " + RootsHelp;
                    return false;
                }
            }

            if (action == "list")
            {
                if (root == SkillsRoot)
                {
                    toolName = ReadSkillTool;
                    mapped = new JObject { [propertyName: SkillListKey] = true };
                    if (!SplitSkill(rest: rest, skill: out string listed, document: out _,
                            childGiven: out bool listsDocument) || listsDocument ||
                        (rest.Length > 0 && listed.Length == 0))
                    {
                        error = "file list: list skills, or one skill (skills/<name>); a document is read, " +
                                "not listed.";
                        return false;
                    }

                    if (listed.Length > 0) mapped[propertyName: "skill_name"] = listed;
                    return true;
                }

                toolName = ModsTool;
                mapped = new JObject { [propertyName: "action"] = "list" };
                if (draft) mapped[propertyName: "draft"] = true;
                if (rest.Length > 0) mapped[propertyName: "folder"] = rest;
                return true;
            }

            if (action == "search")
                return TryRouteSearch(root: root, rest: rest, arguments: arguments, toolName: out toolName,
                    mapped: out mapped, error: out error);

            if (action == "mkdir" || action == "move")
            {
                if (root != ModsRoot)
                {
                    error = $"file {action}: only mods are kept in folders. A skill's further document is made by " +
                            "writing skills/<name>/<document>.md.";
                    return false;
                }

                toolName = ModsTool;
                return action == "mkdir"
                    ? TryRouteMakeFolder(rest: rest, mapped: out mapped, error: out error)
                    : TryRouteMove(rest: rest, arguments: arguments, mapped: out mapped, error: out error);
            }

            if (rest.Length == 0)
            {
                error = $"file {action}: name the file. " + RootsHelp;
                return false;
            }

            if (action == "delete" && root == ModsRoot &&
                !rest.EndsWith(value: ".lua", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                // WHY a path without .lua is a folder: a mod's file always carries it, and the mod tool refuses a
                // folder that still holds mods, so a mistyped mod path deletes nothing.
                toolName = ModsTool;
                mapped = new JObject { [propertyName: "action"] = "delete_folder", [propertyName: "folder"] = rest };
                return true;
            }

            if (draft)
            {
                if (action == "write" || !rest.EndsWith(value: ".lua", comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    error = "file: use read, edit or delete on drafts/<folder>/<id>.lua. Submit new source under mods/.";
                    return false;
                }

                if (!TryRouteMod(action: action, rest: rest, arguments: arguments, toolName: out toolName,
                        mapped: out mapped, error: out error))
                    return false;

                if (action == "delete") mapped[propertyName: "action"] = "discard_draft";
                mapped[propertyName: "draft"] = true;
                mapped[propertyName: "folder"] ??= "";
                return true;
            }

            return root == ModsRoot
                ? TryRouteMod(action: action, rest: rest, arguments: arguments, toolName: out toolName,
                    mapped: out mapped, error: out error)
                : TryRouteSkill(action: action, rest: rest, arguments: arguments, toolName: out toolName,
                    mapped: out mapped, error: out error);
        }

        /// <summary>
        /// A search under <c>mods</c>, a folder of mods or one mod is the mod tool's; one under <c>skills</c>, one
        /// skill or one of its documents runs over the skill reader's texts.
        /// </summary>
        private static bool TryRouteSearch(string root, string rest, IDictionary<string, object> arguments,
            out string toolName, out JObject mapped, out string error)
        {
            toolName = null;
            mapped = null;
            error = null;
            string pattern = ReadString(arguments: arguments, key: "pattern");
            if (string.IsNullOrWhiteSpace(value: pattern))
            {
                error = "file search: pattern is the text or regular expression to find; file_path is where to " +
                        "look (mods, a folder of mods, skills, or one file).";
                return false;
            }

            if (root == SkillsRoot)
            {
                toolName = ReadSkillTool;
                mapped = new JObject { [propertyName: SkillSearchKey] = pattern };
                if (!SplitSkill(rest: rest, skill: out string skill, document: out string document,
                        childGiven: out bool childGiven) || (rest.Length > 0 && skill.Length == 0))
                {
                    error = "file search: the path names no skill document. Use skills, skills/<name>, " +
                            "skills/<name>.md or skills/<name>/<document>.md.";
                    return false;
                }

                if (skill.Length > 0) mapped[propertyName: "skill_name"] = skill;
                if (document.Length > 0) mapped[propertyName: "section"] = document;
                // WHY: skills/<name>.md is the main document, as a read of it is; skills/<name> is the whole skill.
                if (!childGiven && rest.EndsWith(value: ".md", comparisonType: StringComparison.OrdinalIgnoreCase))
                    mapped[propertyName: "main_only"] = true;
                return true;
            }

            toolName = ModsTool;
            // WHY old_text: it is the mod tool's argument for "the text to look for", and a search adds no argument
            // to a definition that is sent with every request.
            mapped = new JObject { [propertyName: "action"] = "search", [propertyName: "old_text"] = pattern };
            if (root == "drafts") mapped[propertyName: "draft"] = true;
            if (rest.EndsWith(value: ".lua", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                string modId = ModIdOf(rest: rest);
                if (modId.Length == 0)
                {
                    error = "file search: the path names no mod. Use mods/<mod_id>.lua.";
                    return false;
                }

                mapped[propertyName: "mod_id"] = modId;
                // WHY the folder goes along: the mod tool refuses a mod that is not in the folder the path names.
                int slash = rest.LastIndexOf(value: '/');
                if (slash > 0) mapped[propertyName: "folder"] = rest.Substring(startIndex: 0, length: slash);
                else if (root == "drafts") mapped[propertyName: "folder"] = "";
            }
            else if (rest.Length > 0)
            {
                mapped[propertyName: "folder"] = rest;
            }

            return true;
        }

        private static string ModIdOf(string rest)
        {
            // WHY the last segment: a mod's folder is where it is shown, its id is what addresses it.
            int slash = rest.LastIndexOf(value: '/');
            return StripExtension(name: slash < 0 ? rest : rest.Substring(startIndex: slash + 1), extension: ".lua");
        }

        /// <summary>
        /// Splits what follows <c>skills/</c> into the skill and its document. False when the path gives a document
        /// segment that names nothing once its extension is taken off (<c>skills/house/.md</c>): such a path must
        /// not be read as the skill itself.
        /// </summary>
        private static bool SplitSkill(string rest, out string skill, out string document, out bool childGiven)
        {
            int slash = rest.IndexOf(value: '/');
            childGiven = slash >= 0;
            skill = (slash < 0
                ? StripExtension(name: rest, extension: ".md")
                : rest.Substring(startIndex: 0, length: slash)).Trim();
            document = slash < 0
                ? ""
                : StripExtension(name: rest.Substring(startIndex: slash + 1).Trim('/'), extension: ".md").Trim();
            return !childGiven || (document.Length > 0 && skill.Length > 0);
        }

        /// <summary>The skills a role can read, as files: each with its documents; one skill when named.</summary>
        internal static string ListSkills(IReadOnlyList<SkillSet> skills, string only)
        {
            string wanted = (only ?? "").Trim();
            List<object> items = new();
            foreach (SkillSet skill in skills)
            {
                if (wanted.Length > 0 &&
                    !string.Equals(a: skill.Name, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                    continue;

                List<object> documents = new();
                IReadOnlyList<SkillSection> sections = skill.Sections;
                if (sections != null && sections.Count > 1)
                    foreach (SkillSection section in sections)
                        documents.Add(item: new
                        {
                            file_path = SkillPath(skill: skill.Name, document: section.Name),
                            characters = (section.Content ?? "").Length
                        });

                items.Add(item: new
                {
                    file_path = SkillPath(skill: skill.Name, document: null),
                    description = skill.Description ?? "",
                    characters = documents.Count > 0 ? (int?)null : (skill.Instructions ?? "").Length,
                    yours = SkillAuthoringCoordinator.IsAgentAuthored(skill: skill),
                    documents
                });
            }

            if (wanted.Length > 0 && items.Count == 0)
                return JsonConvert.SerializeObject(value: new
                {
                    success = false,
                    message = $"file list: there is no skill '{wanted}'. list skills shows the ones there are."
                });

            return JsonConvert.SerializeObject(value: new
            {
                success = true,
                message = $"{items.Count} skill(s). A skill with documents is read one document at a time; " +
                          "`yours` marks the ones you may change.",
                data = items
            });
        }

        /// <summary>The lines of the readable skills' documents that hold <paramref name="pattern"/>.</summary>
        internal static string SearchSkills(IReadOnlyList<SkillSet> skills, string only, string document,
            string pattern, bool mainOnly = false)
        {
            TextSearch.Query query = TextSearch.Compile(pattern: pattern);
            if (query == null)
                return JsonConvert.SerializeObject(value: new
                {
                    success = false, message = "file search: pattern is the text or regular expression to find."
                });

            string wanted = (only ?? "").Trim();
            string part = (document ?? "").Trim();
            TextSearch.Results results = new(query: query);
            foreach (SkillSet skill in skills)
            {
                if (wanted.Length > 0 &&
                    !string.Equals(a: skill.Name, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                    continue;

                IReadOnlyList<SkillSection> sections = skill.Sections;
                bool single = sections == null || sections.Count <= 1;
                if (part.Length == 0 && (single || mainOnly))
                {
                    // WHY the same text a read of skills/<name>.md returns: the one document, or the entry one.
                    results.Scan(filePath: SkillPath(skill: skill.Name, document: null),
                        text: single ? skill.Instructions : sections[index: 0].Content);
                    continue;
                }

                if (sections == null) continue;

                foreach (SkillSection section in sections)
                    if (part.Length == 0 || string.Equals(a: section.Name, b: part,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        results.Scan(filePath: SkillPath(skill: skill.Name, document: section.Name),
                            text: section.Content);
            }

            // WHY not when the time ran out: a file that was found and not reached is not a file that is missing.
            if (wanted.Length > 0 && results.FilesSearched == 0 && !results.OutOfTime)
                return JsonConvert.SerializeObject(value: new
                {
                    success = false,
                    message = part.Length == 0
                        ? $"file search: there is no skill '{wanted}'. list skills shows the ones there are."
                        : $"file search: skill '{wanted}' has no document '{part}'. list skills/{wanted} shows them."
                });

            return results.ToJson(scope: wanted.Length == 0
                ? SkillsRoot
                : part.Length > 0
                    ? SkillPath(skill: wanted, document: part)
                    : mainOnly
                        ? SkillPath(skill: wanted, document: null)
                        : SkillsRoot + "/" + wanted);
        }

        private static bool TryRouteMakeFolder(string rest, out JObject mapped, out string error)
        {
            mapped = null;
            error = null;
            if (rest.Length == 0 || rest.EndsWith(value: ".lua", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                error = "file mkdir: name the folder, for example mods/Games/Arcade.";
                return false;
            }

            mapped = new JObject { [propertyName: "action"] = "create_folder", [propertyName: "folder"] = rest };
            return true;
        }

        /// <summary>
        /// A mod (a path ending in <c>.lua</c>) moves into the folder <c>to</c>; a folder is renamed when only its
        /// last segment changes and re-parented when only its parent does.
        /// </summary>
        private static bool TryRouteMove(string rest, IDictionary<string, object> arguments, out JObject mapped,
            out string error)
        {
            mapped = null;
            error = null;
            string to = ReadString(arguments: arguments, key: "to");
            if (rest.Length == 0 || to == null)
            {
                error = "file move: file_path is the mod (mods/<mod_id>.lua) or folder to move, and to is the " +
                        "destination folder (mods for the top level).";
                return false;
            }

            string destination = to.Trim().Replace(oldChar: '\\', newChar: '/').Trim('/');
            if (!string.Equals(a: destination, b: ModsRoot, comparisonType: StringComparison.OrdinalIgnoreCase) &&
                !destination.StartsWith(value: ModsRoot + "/", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                error = "file move: to is a folder under mods/, or mods for the top level.";
                return false;
            }

            destination = destination.Length == ModsRoot.Length
                ? ""
                : destination.Substring(startIndex: ModsRoot.Length + 1);
            if (rest.EndsWith(value: ".lua", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                int slash = rest.LastIndexOf(value: '/');
                string modId = StripExtension(name: slash < 0 ? rest : rest.Substring(startIndex: slash + 1),
                    extension: ".lua");
                if (destination.EndsWith(value: ".lua", comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    error = "file move: to is the folder the mod goes into, not a file name; a mod keeps its id.";
                    return false;
                }

                mapped = new JObject
                {
                    [propertyName: "action"] = "move", [propertyName: "mod_id"] = modId,
                    [propertyName: "folder"] = destination
                };
                // WHY target: for a move the mod tool's folder is the destination, and it reads target as the
                // folder the mod is expected to be in.
                if (slash > 0) mapped[propertyName: "target"] = rest.Substring(startIndex: 0, length: slash);
                return true;
            }

            SplitFolder(path: rest, parent: out string fromParent, name: out string fromName);
            SplitFolder(path: destination, parent: out string toParent, name: out string toName);
            // WHY case is ignored for the parent and for "the same name elsewhere": folder paths are matched
            // without regard to case, so a parent spelled in another case is the same parent. A name that differs
            // only in case under the same parent is still a rename.
            bool sameParent = string.Equals(a: fromParent, b: toParent,
                comparisonType: StringComparison.OrdinalIgnoreCase);
            bool sameName = sameParent
                ? string.Equals(a: fromName, b: toName, comparisonType: StringComparison.Ordinal)
                : string.Equals(a: fromName, b: toName, comparisonType: StringComparison.OrdinalIgnoreCase);
            if (toName.Length == 0 || (sameParent && sameName))
            {
                error = "file move: to is the folder's new path, for example mods/Games/Puzzles.";
                return false;
            }

            if (!sameParent && !sameName)
            {
                error = "file move: rename a folder and move it under another parent in two calls.";
                return false;
            }

            mapped = sameParent
                ? new JObject
                {
                    [propertyName: "action"] = "rename_folder", [propertyName: "folder"] = rest,
                    [propertyName: "target"] = toName
                }
                : new JObject
                {
                    [propertyName: "action"] = "move_folder", [propertyName: "folder"] = rest,
                    [propertyName: "target"] = toParent
                };
            return true;
        }

        private static void SplitFolder(string path, out string parent, out string name)
        {
            int slash = path.LastIndexOf(value: '/');
            parent = slash < 0 ? "" : path.Substring(startIndex: 0, length: slash);
            name = slash < 0 ? path : path.Substring(startIndex: slash + 1);
        }

        private static bool TryRouteMod(string action, string rest, IDictionary<string, object> arguments,
            out string toolName, out JObject mapped, out string error)
        {
            toolName = ModsTool;
            mapped = null;
            error = null;
            int slash = rest.LastIndexOf(value: '/');
            string modId = ModIdOf(rest: rest);
            if (modId.Length == 0)
            {
                error = $"file {action}: the path names no mod. Use mods/<mod_id>.lua.";
                return false;
            }

            switch (action)
            {
                case "delete":
                    mapped = new JObject { [propertyName: "action"] = "forget", [propertyName: "mod_id"] = modId };
                    if (slash > 0) mapped[propertyName: "folder"] = rest.Substring(startIndex: 0, length: slash);
                    return true;
                case "read":
                    mapped = new JObject
                    {
                        [propertyName: "action"] = "get_source", [propertyName: "mod_id"] = modId
                    };
                    if (slash > 0) mapped[propertyName: "folder"] = rest.Substring(startIndex: 0, length: slash);
                    int fromLine = ReadInt(arguments: arguments, key: "offset");
                    int lineCount = ReadInt(arguments: arguments, key: "limit");
                    if (fromLine > 0) mapped[propertyName: "from_line"] = fromLine;
                    if (lineCount > 0) mapped[propertyName: "line_count"] = lineCount;
                    return true;
                case "edit":
                    mapped = new JObject
                    {
                        [propertyName: "action"] = "edit", [propertyName: "mod_id"] = modId
                    };
                    if (slash > 0) mapped[propertyName: "folder"] = rest.Substring(startIndex: 0, length: slash);
                    return TryCopyEdit(arguments: arguments, mapped: mapped, error: out error);
                default:
                    string content = ReadString(arguments: arguments, key: "content");
                    if (content == null)
                    {
                        error = "file write: content is the whole new text of the file.";
                        return false;
                    }

                    // WHY write and not reload: the mod tool's write reloads a mod that is loaded and loads one that
                    // is not, so a file that does not exist yet is created, as writing a file does.
                    mapped = new JObject
                    {
                        [propertyName: "action"] = "write", [propertyName: "mod_id"] = modId,
                        [propertyName: "code"] = content
                    };
                    if (slash > 0) mapped[propertyName: "folder"] = rest.Substring(startIndex: 0, length: slash);
                    return true;
            }
        }

        private static bool TryRouteSkill(string action, string rest, IDictionary<string, object> arguments,
            out string toolName, out JObject mapped, out string error)
        {
            toolName = SkillsTool;
            mapped = null;
            error = null;
            if (!SplitSkill(rest: rest, skill: out string skill, document: out string document,
                    childGiven: out _))
            {
                error = $"file {action}: the path names no document of a skill. Use skills/<name>.md for the " +
                        "main one or skills/<name>/<document>.md.";
                return false;
            }

            if (skill.Length == 0)
            {
                error = $"file {action}: the path names no skill. Use skills/<name>.md.";
                return false;
            }

            switch (action)
            {
                case "delete":
                    // WHY update for a document: the skill tool removes a further document when it is written empty,
                    // and deletes a whole skill only by name.
                    mapped = document.Length == 0
                        ? new JObject { [propertyName: "action"] = "delete", [propertyName: "name"] = skill }
                        : new JObject
                        {
                            [propertyName: "action"] = "update", [propertyName: "name"] = skill,
                            [propertyName: "section"] = document, [propertyName: "instructions"] = ""
                        };
                    return true;
                case "read":
                    toolName = ReadSkillTool;
                    mapped = new JObject { [propertyName: "skill_name"] = skill };
                    if (document.Length > 0) mapped[propertyName: "section"] = document;
                    return true;
                case "edit":
                    mapped = new JObject { [propertyName: "action"] = "edit", [propertyName: "name"] = skill };
                    if (document.Length > 0) mapped[propertyName: "section"] = document;
                    return TryCopyEdit(arguments: arguments, mapped: mapped, error: out error);
                default:
                    string content = ReadString(arguments: arguments, key: "content");
                    if (content == null)
                    {
                        error = "file write: content is the whole new text of the file.";
                        return false;
                    }

                    if (document.Length > 0 && content.Trim().Length == 0)
                    {
                        error = "file write: content is empty. To remove a skill's document use delete.";
                        return false;
                    }

                    // WHY write and not update: the skill tool's write creates a skill that does not exist.
                    mapped = new JObject
                    {
                        [propertyName: "action"] = "write", [propertyName: "name"] = skill,
                        [propertyName: "instructions"] = content
                    };
                    if (document.Length > 0) mapped[propertyName: "section"] = document;
                    return true;
            }
        }

        private static bool TryCopyEdit(IDictionary<string, object> arguments, JObject mapped, out string error)
        {
            error = null;
            string oldText = ReadString(arguments: arguments, key: "old_string");
            string newText = ReadString(arguments: arguments, key: "new_string");
            if (string.IsNullOrEmpty(value: oldText))
            {
                error = "file edit: old_string is the exact text to replace, copied from a read of the file.";
                return false;
            }

            if (newText == null)
            {
                error = "file edit: new_string is required (pass an empty string to delete old_string).";
                return false;
            }

            mapped[propertyName: "old_text"] = oldText;
            mapped[propertyName: "new_text"] = newText;
            if (ReadBool(arguments: arguments, key: "replace_all")) mapped[propertyName: "replace_all"] = true;
            return true;
        }

        /// <summary>
        /// The owning tool's result in the words of this tool: its refusals name the arguments the model sent
        /// (<c>old_string</c>, not the target's <c>old_text</c>) and a page says <c>next_offset</c>. Only the
        /// message and the paging keys change; the text of a file (<c>data</c>, a skill's instructions) is untouched.
        /// </summary>
        internal static string InFileWords(string result)
        {
            return Reword(result: result, skillRead: false);
        }

        /// <summary>
        /// <see cref="InFileWords"/> for a read of a skill: a successful read of a skill with further documents also
        /// names them as files (<c>documents</c>) where the reader names sections to pass back to itself.
        /// </summary>
        internal static string SkillReadInFileWords(string result)
        {
            return Reword(result: result, skillRead: true);
        }

        private static string Reword(string result, bool skillRead)
        {
            if (string.IsNullOrEmpty(value: result) || result[index: 0] != '{') return result;

            JObject json;
            try
            {
                // WHY dates stay text: read as dates they are written back in another format, and the result holds
                // a file's own text, which must come out as it went in.
                using JsonTextReader reader = new(reader: new StringReader(s: result))
                {
                    DateParseHandling = DateParseHandling.None
                };
                json = JObject.Load(reader: reader);
            }
            catch (Exception)
            {
                return result;
            }

            bool changed = false;
            foreach (string field in new[] { "message", "error" })
                if (json[propertyName: field] is JValue text && text.Type == JTokenType.String)
                {
                    string before = (string)text.Value;
                    string after = TargetWords.Replace(input: before, evaluator: InFileWord);
                    if (before != after)
                    {
                        json[propertyName: field] = after;
                        changed = true;
                    }
                }

            if (json[propertyName: "next_from_line"] is JToken next && json[propertyName: "next_offset"] == null)
            {
                json.Remove(propertyName: "next_from_line");
                json[propertyName: "next_offset"] = next;
                changed = true;
            }

            if (skillRead && json.Value<bool?>(key: "success") == true &&
                json[propertyName: "skill"] is JValue skill && skill.Type == JTokenType.String &&
                json[propertyName: "sections"] is JArray sections)
            {
                JArray documents = new();
                foreach (JToken section in sections)
                    documents.Add(item: SkillPath(skill: (string)skill.Value, document: section.ToString()));
                json.Remove(propertyName: "sections");
                json[propertyName: "documents"] = documents;
                if (documents.Count > 0)
                {
                    const string Further =
                        "This skill has further documents, listed in `documents`: read one with action read and " +
                        "its file_path when you need it.";
                    bool hasTools = json[propertyName: "tools"] is JArray tools && tools.Count > 0;
                    // WHY the tool sentence stays for a skill with tools: it is how those tools are called; only
                    // the part about documents is said in this tool's words.
                    json[propertyName: "usage"] = hasTools
                        ? "Call call_skill_tool(tool_name, arguments_json) to use a tool listed above. " + Further
                        : Further;
                }

                changed = true;
            }

            return changed ? json.ToString(formatting: Formatting.None) : result;
        }

        // WHY quoted text is matched first and left alone: a refusal quotes ids, patterns and file text ('my
        // old_text sample' may be what the model searched for), and those must stay what they are. Only a bare
        // argument name outside quotes is this tool's to rename.
        private static readonly Regex TargetWords = new(
            // WHY the lookarounds: an apostrophe inside a word (Player's) neither opens nor closes a quote.
            pattern: @"(?<!\w)'(?:[^'\r\n]|'(?=\w))*'(?!\w)|""[^""\r\n]*""|`[^`\r\n]*`|" +
                     @"(?<![\w])(?<name>old_text|new_text|next_from_line|from_line|line_count|get_source)(?![\w])",
            options: RegexOptions.CultureInvariant);

        private static string InFileWord(Match word)
        {
            if (!word.Groups[groupname: "name"].Success) return word.Value;

            switch (word.Groups[groupname: "name"].Value)
            {
                case "old_text": return "old_string";
                case "new_text": return "new_string";
                case "next_from_line": return "next_offset";
                case "from_line": return "offset";
                case "line_count": return "limit";
                default: return "read";
            }
        }

        private static string StripExtension(string name, string extension)
        {
            string trimmed = (name ?? "").Trim();
            return trimmed.EndsWith(value: extension, comparisonType: StringComparison.OrdinalIgnoreCase)
                ? trimmed.Substring(startIndex: 0, length: trimmed.Length - extension.Length)
                : trimmed;
        }

        private static object ReadRaw(IDictionary<string, object> arguments, string key)
        {
            if (arguments == null || !arguments.TryGetValue(key: key, value: out object value) || value == null)
                return null;

            if (value is System.Text.Json.JsonElement element)
                switch (element.ValueKind)
                {
                    case System.Text.Json.JsonValueKind.String:
                        return element.GetString();
                    case System.Text.Json.JsonValueKind.True:
                        return true;
                    case System.Text.Json.JsonValueKind.False:
                        return false;
                    case System.Text.Json.JsonValueKind.Number:
                        return element.TryGetInt64(value: out long whole) ? whole : element.GetDouble();
                    case System.Text.Json.JsonValueKind.Null:
                    case System.Text.Json.JsonValueKind.Undefined:
                        return null;
                    default:
                        return element.GetRawText();
                }

            if (value is JValue token) return token.Value;
            return value;
        }

        private static string ReadString(IDictionary<string, object> arguments, string key)
        {
            object value = ReadRaw(arguments: arguments, key: key);
            return value == null ? null : Convert.ToString(value: value, provider: CultureInfo.InvariantCulture);
        }

        private static int ReadInt(IDictionary<string, object> arguments, string key)
        {
            object value = ReadRaw(arguments: arguments, key: key);
            if (value == null) return 0;
            if (value is string text)
                return int.TryParse(s: text.Trim(), style: NumberStyles.Integer,
                    provider: CultureInfo.InvariantCulture, result: out int parsed)
                    ? parsed
                    : 0;
            try
            {
                return Convert.ToInt32(value: value, provider: CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static bool ReadBool(IDictionary<string, object> arguments, string key)
        {
            object value = ReadRaw(arguments: arguments, key: key);
            if (value is bool flag) return flag;
            return value is string text && string.Equals(a: text.Trim(), b: "true",
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }
    }
}
