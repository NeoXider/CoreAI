using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// Named group of related tools that an agent can load on demand through
    /// <c>read_skill</c> instead of exposing every tool schema on every request.
    /// </summary>
    /// <example>
    /// <code>
    /// var craftingSkill = new SkillSet("Crafting",
    ///     "Forge weapons, armor, and items from raw materials",
    ///     "1. Call get_recipes to see available recipes.\n" +
    ///     "2. Call check_inventory to verify materials.\n" +
    ///     "3. Call craft_item with recipe_id and quality.",
    ///     new DelegateLlmTool("get_recipes", "List recipes", (string type) => ...),
    ///     new DelegateLlmTool("craft_item", "Craft an item", (string id) => ...));
    /// var agent = new AgentBuilder("GameMaster")
    ///     .WithSkill(craftingSkill)
    ///     .WithSkill(combatSkill)
    ///     .Build();
    /// // Model sees: catalog with "Crafting" + "Combat" + read_skill tool.
    /// // Model decides what to read on its own.
    /// await orch.RunTaskAsync(new AiTaskRequest {
    ///     RoleId = "GameMaster",
    ///     Hint = "I want to craft an iron sword"
    /// });
    /// </code>
    /// </example>
    /// <summary>
    /// One addressable part of a skill's instructions: the name a reader asks for, and its body.
    /// </summary>
    public readonly struct SkillSection
    {
        [Newtonsoft.Json.JsonConstructor]
        [System.Text.Json.Serialization.JsonConstructor]
        public SkillSection(string name, string content)
        {
            Name = name ?? "";
            Content = content ?? "";
        }

        /// <summary>The name a reader passes to <c>read_skill</c> to fetch this part.</summary>
        public string Name { get; }

        /// <summary>The part's own text, without the joining heading.</summary>
        public string Content { get; }
    }

    public sealed class SkillSet
    {
        /// <summary>Human-readable name of this skill (e.g. "Quiz", "Crafting", "Combat").</summary>
        public string Name { get; }

        internal string ProjectEntryPath { get; set; }

        /// <summary>
        /// Short catalog description shown to the model before it decides whether to call
        /// <c>read_skill</c>.
        /// </summary>
        /// <example>"Forge weapons, armor, and items from raw materials"</example>
        public string Description { get; }

        /// <summary>
        /// Full procedural instructions returned by <c>read_skill</c> when this skill is selected.
        /// </summary>
        public string Instructions { get; }

        /// <summary>
        /// The named parts this skill's instructions were assembled from, in order. The FIRST is the
        /// entry document; the rest are references a reader fetches only when it needs them.
        /// A single-source skill has exactly one section and behaves as it always did.
        /// </summary>
        /// <remarks>
        /// WHY: this is the third disclosure level, and it exists because the reader has no file
        /// system. Claude Code gets away with plain `[foo](references/foo.md)` links because its agent
        /// can open the file itself; a CoreAI agent reaches a skill only through <c>read_skill</c>, so
        /// an unfetchable link would just be dead text. Keeping the parts addressable lets
        /// <c>read_skill</c> hand back the entry document plus an index, and fetch one section on a
        /// second call — the same staged cost, through the door this reader actually has.
        /// </remarks>
        public IReadOnlyList<SkillSection> Sections { get; }

        /// <summary>Tools that belong to this skill.</summary>
        public IReadOnlyList<ILlmTool> Tools { get; }

        /// <summary>
        /// Stable names of tools available through this skill's <c>call_skill_tool</c> proxy.
        /// </summary>
        private readonly string[] _toolNames;

        public string[] ToolNames => (string[])_toolNames.Clone();

        /// <summary>
        /// Creates a skill with name, description, full instructions, and tools.
        /// </summary>
        /// <param name="name">Human-readable skill name.</param>
        /// <param name="description">
        /// Short one-line description for the skill catalog.
        /// If null/empty, the name is used as description.
        /// </param>
        /// <param name="instructions">
        /// Full instructions loaded on demand via <c>read_skill</c>.
        /// Null or empty means the tool descriptions are sufficient.
        /// </param>
        /// <param name="tools">Tools that belong to this skill.</param>
        public SkillSet(string name, string description, string instructions, params ILlmTool[] tools)
            : this(sections: null, name: name, description: description, instructions: instructions, tools: tools)
        {
        }

        /// <summary>
        /// Creates a skill whose instructions were assembled from named parts, keeping those parts
        /// addressable so <c>read_skill</c> can hand back one at a time.
        /// </summary>
        private SkillSet(IReadOnlyList<SkillSection> sections, string name, string description,
            string instructions, params ILlmTool[] tools)
        {
            Name = name?.Trim() ?? throw new ArgumentNullException(paramName: nameof(name));
            if (Name.Length == 0)
                throw new ArgumentException(message: "Skill name must not be empty.", paramName: nameof(name));
            Description = string.IsNullOrWhiteSpace(value: description) ? name : description;
            Instructions = instructions ?? "";
            Sections = new List<SkillSection>(collection: sections ?? new[]
                { new SkillSection(name: name, content: Instructions) }).AsReadOnly();
            tools ??= Array.Empty<ILlmTool>();

            List<ILlmTool> toolList = new(capacity: tools.Length);
            foreach (ILlmTool tool in tools)
            {
                if (tool == null) continue;

                toolList.Add(item: tool);
            }

            Tools = toolList.AsReadOnly();
            _toolNames = SkillSetToolResolver.BuildToolNames(tools: toolList);
        }

        /// <summary>
        /// Creates a skill without detailed instructions (tool descriptions are sufficient).
        /// </summary>
        public SkillSet(string name, string description, params ILlmTool[] tools)
            : this(name: name, description: description, instructions: null, tools: tools)
        {
        }

        /// <summary>
        /// Creates a skill from an enumerable of tools.
        /// </summary>
        public SkillSet(string name, string description, string instructions, IEnumerable<ILlmTool> tools)
            : this(name: name, description: description, instructions: instructions, tools: ToArray(tools: tools))
        {
        }

        /// <summary>
        /// Merges the <see cref="ToolNames"/> of multiple skills into a single allowlist.
        /// Useful when a request should restrict to specific skills via <see cref="AiTaskRequest.AllowedToolNames"/>.
        /// </summary>
        public static string[] MergeToolNames(params SkillSet[] skills)
        {
            if (skills == null || skills.Length == 0) return Array.Empty<string>();

            List<string> merged = new();
            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            foreach (SkillSet skill in skills)
            {
                if (skill?.ToolNames == null) continue;

                foreach (string name in skill.ToolNames)
                    if (seen.Add(item: name))
                        merged.Add(item: name);
            }

            return merged.ToArray();
        }

        /// <summary>
        /// Builds a lightweight skill catalog for the system prompt.
        /// The model uses <c>read_skill(name)</c> to load full instructions on demand.
        /// </summary>
        public static string BuildCatalog(IReadOnlyList<SkillSet> skills)
        {
            if (skills == null || skills.Count == 0) return "";

            // WHY: call_skill_tool is offered only while a skill has tools (AgentMemoryPolicy.GetToolsForRole),
            // so a catalog of instruction-only skills must not send the model to it.
            bool anyTools = false;
            foreach (SkillSet skill in skills) anyTools |= skill?.Tools != null && skill.Tools.Count > 0;

            System.Text.StringBuilder sb = new();
            sb.AppendLine(value: "## Available Skills");
            if (anyTools)
            {
                sb.AppendLine(value: "Call `read_skill(skill_name)` to see full instructions and available tools.");
                sb.AppendLine(value: "Then call `call_skill_tool(tool_name, arguments_json)` to use a tool.");
            }
            else
            {
                sb.AppendLine(
                    value: "Call `read_skill(skill_name)` to read a skill's instructions when the task needs them.");
            }

            sb.AppendLine();

            foreach (SkillSet skill in skills)
            {
                if (skill == null) continue;

                sb.Append(value: "- **").Append(value: skill.Name).Append(value: "** - ")
                    .Append(value: skill.Description);
                sb.AppendLine();
            }

            return sb.ToString().TrimEnd();
        }

        private static ILlmTool[] ToArray(IEnumerable<ILlmTool> tools)
        {
            if (tools == null) throw new ArgumentNullException(paramName: nameof(tools));

            List<ILlmTool> list = new();
            foreach (ILlmTool t in tools) list.Add(item: t);

            return list.ToArray();
        }

        /// <summary>
        /// Creates a skill set by loading instructions from a text file at runtime.
        /// </summary>
        /// <param name="name">Skill name.</param>
        /// <param name="description">Short one-line description for catalog.</param>
        /// <param name="instructionsFilePath">
        /// Path to a <c>.txt</c> / <c>.md</c> file containing full skill instructions.
        /// </param>
        /// <param name="tools">Tools that belong to this skill.</param>
        public static SkillSet FromFile(string name, string description,
            string instructionsFilePath, params ILlmTool[] tools)
        {
            if (string.IsNullOrWhiteSpace(value: instructionsFilePath))
                throw new ArgumentException(message: "File path must not be empty.",
                    paramName: nameof(instructionsFilePath));

            string instructions = System.IO.File.ReadAllText(path: instructionsFilePath);
            return FromTextContent(name: name, description: description, instructionsContent: instructions,
                tools: tools);
        }

        /// <summary>
        /// Creates a skill set from pre-loaded text content (e.g. Unity <c>TextAsset.text</c>,
        /// embedded resource, or any string source). A text written in sections — every part opened by a
        /// <see cref="FormatSectionMarker"/> line — keeps its sections addressable exactly like
        /// <see cref="FromTextParts"/>; any other text is one document, unchanged.
        /// </summary>
        /// <param name="name">Skill name.</param>
        /// <param name="description">Short one-line description for catalog.</param>
        /// <param name="instructionsContent">Pre-loaded instructions text.</param>
        /// <param name="tools">Tools that belong to this skill.</param>
        /// <exception cref="ArgumentException">A section marker names an invalid or duplicate section.</exception>
        public static SkillSet FromTextContent(string name, string description,
            string instructionsContent, params ILlmTool[] tools)
        {
            IReadOnlyList<KeyValuePair<string, string>> parts = ParseSectionMarkup(text: instructionsContent);
            return parts == null
                ? new SkillSet(name: name, description: description, instructions: instructionsContent, tools: tools)
                : FromTextParts(name: name, description: description, namedParts: parts, tools: tools);
        }

        private const string SectionMarkerPrefix = "<!-- section:";
        private const string SectionMarkerSuffix = "-->";

        /// <summary>
        /// The line that opens section <paramref name="sectionName"/> in a single sectioned skill text:
        /// <c>&lt;!-- section: name --&gt;</c>.
        /// </summary>
        /// <remarks>
        /// WHY a marker line and not a Markdown heading: section bodies carry their own <c>##</c> and
        /// <c>###</c> headings, so no heading level could tell a section boundary from a sub-heading. The
        /// shipped built-in texts are generated in this form (<c>tools/generate_skills.py</c>), so a host
        /// that hands the Resources text to <see cref="FromTextContent"/> gets the same sections as the
        /// built-in constant.
        /// </remarks>
        public static string FormatSectionMarker(string sectionName)
        {
            return SectionMarkerPrefix + " " + NormalizeSectionPath(path: sectionName) + " " + SectionMarkerSuffix;
        }

        /// <summary>
        /// Splits a sectioned skill text into ordered (section name, content) parts: each
        /// <see cref="FormatSectionMarker"/> line opens a section that runs to the next marker, with the
        /// blank lines around it trimmed. Text before the first marker belongs to the first section.
        /// Returns null when the text holds no marker line, so a plain text stays one document.
        /// </summary>
        public static IReadOnlyList<KeyValuePair<string, string>> ParseSectionMarkup(string text)
        {
            if (string.IsNullOrEmpty(value: text) ||
                text.IndexOf(value: SectionMarkerPrefix, comparisonType: StringComparison.Ordinal) < 0)
                return null;

            string[] lines = text.Replace(oldValue: "\r\n", newValue: "\n").Split(separator: '\n');
            List<KeyValuePair<string, string>> parts = new();
            System.Text.StringBuilder preamble = new();
            System.Text.StringBuilder body = null;
            string current = null;
            foreach (string line in lines)
            {
                if (TryReadSectionMarker(line: line, sectionName: out string sectionName))
                {
                    if (current != null)
                        parts.Add(item: new KeyValuePair<string, string>(key: current,
                            value: TrimBlankLines(text: body.ToString())));

                    current = sectionName;
                    body = new System.Text.StringBuilder();
                    if (parts.Count == 0 && !string.IsNullOrWhiteSpace(value: preamble.ToString()))
                        body.Append(value: preamble);

                    continue;
                }

                (body ?? preamble).Append(value: line).Append(value: '\n');
            }

            if (current == null) return null;

            parts.Add(
                item: new KeyValuePair<string, string>(key: current, value: TrimBlankLines(text: body.ToString())));
            return parts.AsReadOnly();
        }

        private static bool TryReadSectionMarker(string line, out string sectionName)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith(value: SectionMarkerPrefix, comparisonType: StringComparison.Ordinal) &&
                trimmed.EndsWith(value: SectionMarkerSuffix, comparisonType: StringComparison.Ordinal) &&
                trimmed.Length >= SectionMarkerPrefix.Length + SectionMarkerSuffix.Length)
            {
                sectionName = trimmed.Substring(startIndex: SectionMarkerPrefix.Length,
                    length: trimmed.Length - SectionMarkerPrefix.Length - SectionMarkerSuffix.Length).Trim();
                return true;
            }

            sectionName = null;
            return false;
        }

        private static string TrimBlankLines(string text)
        {
            return text.Trim(trimChar: '\n');
        }

        /// <summary>
        /// Creates a skill set from several named instruction parts (e.g. Unity <c>TextAsset</c>
        /// name/text pairs where there is no file system). Parts join in order, each under a
        /// <c>## partName</c> heading; empty parts are skipped.
        /// </summary>
        /// <param name="name">Skill name.</param>
        /// <param name="description">Short one-line description for catalog.</param>
        /// <param name="namedParts">Ordered (partName, content) pairs.</param>
        /// <param name="tools">Tools that belong to this skill.</param>
        public static SkillSet FromTextParts(string name, string description,
            IEnumerable<KeyValuePair<string, string>> namedParts, params ILlmTool[] tools)
        {
            if (namedParts == null) throw new ArgumentNullException(paramName: nameof(namedParts));

            List<KeyValuePair<string, string>> parts = new(collection: namedParts);
            if (parts.Count == 0)
                throw new ArgumentException(message: "At least one instruction part is required.",
                    paramName: nameof(namedParts));

            HashSet<string> names = new(comparer: StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < parts.Count; i++)
            {
                string path = NormalizeSectionPath(path: parts[index: i].Key);
                if (!names.Add(item: path))
                    throw new ArgumentException(message: $"Duplicate instruction path '{path}'.",
                        paramName: nameof(namedParts));
                parts[index: i] = new KeyValuePair<string, string>(key: path, value: parts[index: i].Value ?? "");
            }

            List<SkillSection> sections = new(capacity: parts.Count);
            foreach (KeyValuePair<string, string> part in parts)
                // WHY: preserve the entry even when empty; a reference must never silently become the entry.
                if (sections.Count == 0 || !string.IsNullOrWhiteSpace(value: part.Value))
                    sections.Add(item: new SkillSection(name: part.Key, content: part.Value));

            return new SkillSet(sections: sections.Count > 0 ? sections : null, name: name, description: description,
                instructions: sections.Count == 1
                    ? sections[index: 0].Content
                    : JoinInstructionParts(namedParts: parts), tools: tools);
        }

        /// <summary>
        /// Finds one instruction section by name, case-insensitively. False when this skill has no
        /// such part.
        /// </summary>
        public bool TryGetSection(string sectionName, out SkillSection section)
        {
            if (!string.IsNullOrWhiteSpace(value: sectionName) && Sections != null)
            {
                string wanted;
                try
                {
                    wanted = NormalizeSectionPath(path: sectionName);
                }
                catch (ArgumentException)
                {
                    section = default;
                    return false;
                }

                foreach (SkillSection candidate in Sections)
                    if (string.Equals(a: candidate.Name, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        section = candidate;
                        return true;
                    }
            }

            section = default;
            return false;
        }

        /// <summary>Normalizes a portable relative document path and rejects ambiguous or escaping paths.</summary>
        public static string NormalizeSectionPath(string path)
        {
            if (string.IsNullOrWhiteSpace(value: path))
                throw new ArgumentException(message: "Instruction path must not be empty.", paramName: nameof(path));

            string normalized = path.Trim().Replace(oldChar: '\\', newChar: '/');
            if (normalized.StartsWith(value: "/", comparisonType: StringComparison.Ordinal) ||
                normalized.IndexOf(value: ':') >= 0)
                throw new ArgumentException(message: "Instruction path must be relative.", paramName: nameof(path));

            string[] segments = normalized.Split(separator: '/');
            foreach (string segment in segments)
                if (string.IsNullOrWhiteSpace(value: segment) || segment == "." || segment == ".." ||
                    segment.IndexOf(value: '\0') >= 0)
                    throw new ArgumentException(message: "Instruction path contains an invalid segment.",
                        paramName: nameof(path));

            return normalized;
        }

        /// <summary>
        /// Joins named instruction parts into one <c>read_skill</c> body: every non-empty part under a
        /// <c>## partName</c> heading, in order, separated by a blank line.
        /// </summary>
        /// <remarks>
        /// WHY: exposed so a host that assembles a multi-part skill outside this class — the Unity
        /// <c>SkillSetAsset</c> joining several TextAssets, for one — produces a body identical to
        /// <see cref="FromTextParts"/>. Two joining rules would drift, and the model would then read a
        /// different document depending on which door the same skill came through.
        /// </remarks>
        public static string JoinInstructionParts(IEnumerable<KeyValuePair<string, string>> namedParts)
        {
            if (namedParts == null) throw new ArgumentNullException(paramName: nameof(namedParts));

            List<string> blocks = new();
            foreach (KeyValuePair<string, string> part in namedParts)
            {
                if (string.IsNullOrWhiteSpace(value: part.Value)) continue;

                blocks.Add(item: "## " + part.Key + "\n" + part.Value);
            }

            return string.Join(separator: "\n\n", values: blocks);
        }

        /// <summary>
        /// Creates a skill set by loading instructions from several text files at runtime.
        /// Files read in the given order; each file becomes a <c>## filename</c> section.
        /// </summary>
        /// <param name="name">Skill name.</param>
        /// <param name="description">Short one-line description for catalog.</param>
        /// <param name="instructionFilePaths">Ordered paths to instruction files.</param>
        /// <param name="tools">Tools that belong to this skill.</param>
        public static SkillSet FromFiles(string name, string description,
            IEnumerable<string> instructionFilePaths, params ILlmTool[] tools)
        {
            if (instructionFilePaths == null) throw new ArgumentNullException(paramName: nameof(instructionFilePaths));

            List<string> paths = new(collection: instructionFilePaths);
            if (paths.Count == 0)
                throw new ArgumentException(message: "At least one instruction file is required.",
                    paramName: nameof(instructionFilePaths));

            for (int i = 0; i < paths.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(value: paths[index: i]))
                    throw new ArgumentException(message: $"File path at index {i} must not be empty.",
                        paramName: nameof(instructionFilePaths));
                paths[index: i] = System.IO.Path.GetFullPath(path: paths[index: i]);
            }

            return FromFiles(name: name, description: description,
                baseDirectory: System.IO.Path.GetDirectoryName(path: paths[index: 0]), instructionFilePaths: paths,
                tools: tools);
        }

        /// <summary>Loads ordered files under an explicit skill root, retaining their relative document paths.</summary>
        public static SkillSet FromFiles(string name, string description, string baseDirectory,
            IEnumerable<string> instructionFilePaths, params ILlmTool[] tools)
        {
            if (string.IsNullOrWhiteSpace(value: baseDirectory))
                throw new ArgumentException(message: "Skill root is required.", paramName: nameof(baseDirectory));
            if (instructionFilePaths == null) throw new ArgumentNullException(paramName: nameof(instructionFilePaths));

            string root = System.IO.Path.GetFullPath(path: baseDirectory);
            List<string> paths = new(collection: instructionFilePaths);
            List<KeyValuePair<string, string>> parts = new(capacity: paths.Count);
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(value: path))
                    throw new ArgumentException(message: "Instruction file path is required.",
                        paramName: nameof(instructionFilePaths));
                string fullPath = System.IO.Path.GetFullPath(path: System.IO.Path.Combine(path1: root, path2: path));
                string relative =
                    NormalizeSectionPath(path: System.IO.Path.GetRelativePath(relativeTo: root, path: fullPath));
                string content = System.IO.File.ReadAllText(path: fullPath);
                parts.Add(item: new KeyValuePair<string, string>(key: relative, value: content));
            }

            return FromTextParts(name: name, description: description, namedParts: parts, tools: tools);
        }
    }
}
