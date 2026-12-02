using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// LLM tool (<c>manage_skills</c>) that lets an agent author, persist, refine, and reuse its own
    /// skills. A skill bundles procedural <c>instructions</c> with an allowlist of <b>existing</b>
    /// registered tool names; once created it appears in the same agent's <c>read_skill</c> catalog so
    /// the model can immediately reuse what it just wrote. Mirrors the <c>manage_mods</c> action-dispatch
    /// and success/failure JSON shape.
    /// <para>
    /// Actions: <c>create</c>, <c>update</c>, <c>edit</c>, <c>list</c>, <c>get</c>, <c>delete</c>. Each change is
    /// persisted via <see cref="ISkillStore"/> and recorded as a new revision (auditable, auto-incrementing
    /// version). <c>edit</c> replaces part of one document by exact text, as <c>manage_mods edit</c> does for a
    /// mod; <c>update</c> with <c>section</c> writes one further document of the skill whole. The model cannot
    /// invent C# tools — a skill may only reference tools already registered for the role.
    /// </para>
    /// <para>
    /// <c>write</c> is the action the <c>file</c> tool's write maps to and is not advertised here: it stores a
    /// document whole and creates the skill when it does not exist, taking the summary from the text's first line.
    /// </para>
    /// </summary>
    public sealed class ManageSkillsLlmTool : LlmToolBase, IAIFunctionLlmTool
    {
        internal const string DisabledMessage = "Skill authoring is disabled for this role; nothing changed.";

        private readonly SkillAuthoringCoordinator _coordinator;
        private readonly Func<bool> _isEnabled;

        /// <param name="coordinator">Authoring brain that persists, versions, and surfaces skills.</param>
        public ManageSkillsLlmTool(SkillAuthoringCoordinator coordinator)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(paramName: nameof(coordinator));
        }

        /// <param name="coordinator">Authoring brain that persists, versions, and surfaces skills.</param>
        /// <param name="isEnabled">Read on every call, so a function captured before authoring went off refuses.</param>
        internal ManageSkillsLlmTool(SkillAuthoringCoordinator coordinator, Func<bool> isEnabled) : this(
            coordinator: coordinator)
        {
            _isEnabled = isEnabled;
        }

        /// <inheritdoc />
        public override string Name => "manage_skills";

        /// <inheritdoc />
        public override bool AllowDuplicates => true;

        // WHY this short: the definition is sent with every request while authoring is on. The per-action argument
        // list used to be repeated here and in the schema, while the name rule a create is checked against was
        // missing; "host skills are read-only" is the authoring prompt line's job.
        /// <inheritdoc />
        public override string Description =>
            "Save a reusable procedure as your own skill, or update, edit, list, get or delete one. A skill is " +
            "instructions plus an optional list of tools you already have (you cannot add tools). Read it later " +
            "with read_skill and call its tools with call_skill_tool. To change part of a skill use edit " +
            "(old_text copied exactly, new_text), not update.";

        private const string ActionDescription = "create, update, edit, list, get or delete";
        private const string NameDescription = "Skill name: lowercase a-z, digits, _ or -, starting with a letter";
        private const string SummaryDescription = "One-line summary shown by list";

        private const string InstructionsDescription =
            "Main instructions; update replaces only the main document (omit to keep it)";

        private const string ToolNamesDescription =
            "JSON array of your existing tool names the skill uses; update: omit or leave empty to keep, [] clears";

        private const string SectionDescription =
            "edit, update: a further document of the skill by name (omit for the main one); update creates it";

        private const string OldTextDescription =
            "edit: the exact text to replace, copied from the skill; it must occur once unless replace_all";

        private const string NewTextDescription = "edit: replacement for old_text (empty deletes it)";
        private const string ReplaceAllDescription = "edit: replace every occurrence of old_text";

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(
            ("action", "string", true, ActionDescription),
            ("name", "string", false, NameDescription),
            ("description", "string", false, SummaryDescription),
            ("instructions", "string", false, InstructionsDescription),
            ("tool_names", "string", false, ToolNamesDescription),
            ("section", "string", false, SectionDescription),
            ("old_text", "string", false, OldTextDescription),
            ("new_text", "string", false, NewTextDescription),
            ("replace_all", "boolean", false, ReplaceAllDescription)
        );

        /// <summary>Creates the MEAI function surface for <c>manage_skills</c>.</summary>
        public AIFunction CreateAIFunction()
        {
            Func<string, string, string, string, string, string, string, string, bool, CancellationToken,
                Task<string>> func = ExecuteAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = Name,
                Description = Description
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }

        /// <summary>The call as it was before a skill had documents; kept for callers that pass arguments by position.</summary>
        public Task<string> ExecuteAsync(string action, string name, string description, string instructions,
            string tool_names, CancellationToken cancellationToken)
        {
            return ExecuteAsync(action: action, name: name, description: description, instructions: instructions,
                tool_names: tool_names, section: null, old_text: null, new_text: null, replace_all: false,
                cancellationToken: cancellationToken);
        }

        /// <summary>Executes a skill-management action and returns a JSON result for the model.</summary>
        public Task<string> ExecuteAsync(
            [Description(description: ActionDescription)]
            string action,
            [Description(description: NameDescription)]
            string name = null,
            [Description(description: SummaryDescription)]
            string description = null,
            [Description(description: InstructionsDescription)]
            string instructions = null,
            [Description(description: ToolNamesDescription)]
            string tool_names = null,
            [Description(description: SectionDescription)]
            string section = null,
            [Description(description: OldTextDescription)]
            string old_text = null,
            [Description(description: NewTextDescription)]
            string new_text = null,
            [Description(description: ReplaceAllDescription)]
            bool replace_all = false,
            CancellationToken cancellationToken = default)
        {
            return MeaiToolTaskBridge.Publish(body: ExecuteCoreAsync(action: action, name: name,
                description: description, instructions: instructions, toolNames: tool_names, section: section,
                oldText: old_text, newText: new_text, replaceAll: replace_all,
                cancellationToken: cancellationToken));
        }

        private async Task<string> ExecuteCoreAsync(string action, string name, string description, string instructions,
            string toolNames, string section, string oldText, string newText, bool replaceAll,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string normalized = (action ?? "").Trim().ToLowerInvariant();
            if (_isEnabled != null && !_isEnabled()) return Fail(message: DisabledMessage);
            string result;
            try
            {
                result = normalized switch
                {
                    "create" => await CreateAsync(name: name, description: description, instructions: instructions,
                        toolNames: toolNames, cancellationToken: cancellationToken),
                    "update" => await UpdateAsync(name: name, description: description, instructions: instructions,
                        toolNames: toolNames, section: section, cancellationToken: cancellationToken),
                    "edit" => FromResult(r: await _coordinator.EditDocumentAsync(id: name, section: section,
                        oldText: oldText, newText: newText, replaceAll: replaceAll,
                        cancellationToken: cancellationToken)),
                    "write" => await WriteAsync(name: name, description: description, instructions: instructions,
                        section: section, cancellationToken: cancellationToken),
                    "list" => await ListSkillsAsync(cancellationToken: cancellationToken),
                    "get" => await GetSkillAsync(name: name, cancellationToken: cancellationToken),
                    "delete" => await DeleteAsync(name: name, cancellationToken: cancellationToken),
                    _ => Fail(message: $"Unknown action '{normalized}'. Valid: create, update, edit, list, get, delete.")
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SkillStoreDurabilityException ex)
            {
                result = JsonConvert.SerializeObject(value: new
                {
                    success = false, message = ex.Message,
                    committed = ex.Committed, durable = ex.Durable, published = ex.Published, retryable = ex.Retryable
                });
            }
            catch (SkillStorePublicationException ex)
            {
                result = JsonConvert.SerializeObject(value: new
                {
                    success = false, message = ex.Message,
                    committed = true, durable = true, published = false, retryable = false
                });
            }
            catch (Exception ex)
            {
                result = Fail(message: $"manage_skills '{normalized}' failed: {ex.Message}");
            }

            return result;
        }

        private async Task<string> CreateAsync(string name, string description, string instructions, string toolNames,
            CancellationToken cancellationToken)
        {
            SkillAuthoringResult r = await _coordinator.CreateAsync(id: name, description: description,
                instructions: instructions,
                toolNames: ParseToolNames(raw: toolNames), cancellationToken: cancellationToken);
            return FromResult(r: r);
        }

        private async Task<string> UpdateAsync(string name, string description, string instructions, string toolNames,
            string section, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(value: section))
            {
                // WHY one thing per call: a document write and a change of the summary or the tools are separate
                // revisions, and a refusal of one must not leave the other half applied.
                if (description != null || toolNames != null)
                    return Fail(message: "update: with section, pass only instructions (that document's whole text); " +
                                         "change description or tool_names in a call without section.");
                if (instructions == null)
                    return Fail(message: "update: with section, instructions is that document's whole text " +
                                         "(empty removes the document).");
                return FromResult(r: await _coordinator.WriteDocumentAsync(id: name, section: section,
                    content: instructions, cancellationToken: cancellationToken));
            }

            // WHY: blank means unchanged - a model fills every optional argument with "" as often as it leaves one
            // out, and an empty string wiped the skill's tools without a word (TODO 5126). An explicit [] clears them.
            List<string> parsed = string.IsNullOrWhiteSpace(value: toolNames) ? null : ParseToolNames(raw: toolNames);
            // WHY: a list of blank names (as [""]) is as empty as a blank argument, so only a literal [] clears the tools.
            if (parsed != null && parsed.Count == 0 && !IsEmptyJsonArray(raw: toolNames)) parsed = null;
            SkillAuthoringResult r =
                await _coordinator.UpdateAsync(id: name, description: description, instructions: instructions,
                    toolNames: parsed, cancellationToken: cancellationToken);
            return FromResult(r: r);
        }

        /// <summary>
        /// Stores one document whole, as writing a file does: an existing skill's document is replaced (or a
        /// further one added), and a skill that does not exist is created from its main document.
        /// </summary>
        private async Task<string> WriteAsync(string name, string description, string instructions, string section,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(value: name)) return Fail(message: "write: 'name' is required.");
            if (instructions == null) return Fail(message: "write: the document's whole text is required.");

            bool further = !string.IsNullOrWhiteSpace(value: section);
            SkillRecord existing = await _coordinator.GetSkillAsync(id: name, cancellationToken: cancellationToken);
            if (existing == null)
            {
                if (further)
                    return Fail(message: $"write: there is no skill '{name.Trim()}' yet. Write its main document " +
                                         "first; a further document is added to a skill that exists.");
                if (instructions.Trim().Length == 0)
                    return Fail(message: "write: a new skill needs its text; nothing was created.");

                return FromResult(r: await _coordinator.CreateAsync(id: name,
                    description: string.IsNullOrWhiteSpace(value: description)
                        ? SummaryFromText(text: instructions, limit: _coordinator.MaxDescriptionCharacters)
                        : description,
                    instructions: instructions, toolNames: new List<string>(),
                    cancellationToken: cancellationToken));
            }

            if (further)
                return FromResult(r: await _coordinator.WriteDocumentAsync(id: name, section: section,
                    content: instructions, cancellationToken: cancellationToken));

            // WHY the document path for the main document too: an update replaces the skill's whole text, which
            // for a skill with further documents would drop them.
            return FromResult(r: await _coordinator.WriteDocumentAsync(id: name, section: null,
                content: instructions, cancellationToken: cancellationToken));
        }

        /// <summary>The summary a skill written as a file gets: its first line of text, without heading marks.</summary>
        internal static string SummaryFromText(string text, int limit)
        {
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim().TrimStart('#', '*', '-', ' ', '\t').Trim();
                if (line.Length == 0) continue;
                if (line.Length <= limit) return line;

                // WHY not inside a surrogate pair: half of one is not a character a store or a model can keep.
                int cut = limit > 0 && char.IsHighSurrogate(c: line[index: limit - 1]) ? limit - 1 : limit;
                return line.Substring(startIndex: 0, length: Math.Max(val1: 0, val2: cut)).TrimEnd();
            }

            return "";
        }

        private async Task<string> ListSkillsAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<SkillRecord>
                skills = await _coordinator.ListSkillsAsync(cancellationToken: cancellationToken);
            List<object> items = new(capacity: skills.Count);
            foreach (SkillRecord s in skills)
                items.Add(item: new
                {
                    name = s.Id,
                    description = s.Description,
                    version = s.Version,
                    tool_names = s.ToolNames
                });

            return Ok(message: $"{items.Count} skill(s).", data: items);
        }

        private async Task<string> GetSkillAsync(string name, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(value: name)) return Fail(message: "get: 'name' is required.");

            SkillRecord record = await _coordinator.GetSkillAsync(id: name, cancellationToken: cancellationToken);
            if (record == null) return Fail(message: $"get: skill '{name.Trim()}' not found.");

            IReadOnlyList<LuaScriptRevision> revisions =
                await _coordinator.ListRevisionsAsync(id: record.Id, cancellationToken: cancellationToken);
            return Ok(message: $"Skill '{record.Id}' (version {record.Version}).", data: new
            {
                name = record.Id,
                description = record.Description,
                instructions = record.Instructions,
                sections = record.Sections,
                tool_names = record.ToolNames,
                version = record.Version,
                revision_count = revisions.Count
            });
        }

        private async Task<string> DeleteAsync(string name, CancellationToken cancellationToken)
        {
            SkillAuthoringResult r = await _coordinator.DeleteAsync(id: name, cancellationToken: cancellationToken);
            return FromResult(r: r);
        }

        private static bool IsEmptyJsonArray(string raw)
        {
            try
            {
                return JToken.Parse(json: raw.Trim()) is JArray array && array.Count == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static List<string> ParseToolNames(string raw)
        {
            List<string> names = new();
            if (string.IsNullOrWhiteSpace(value: raw)) return names;

            string trimmed = raw.Trim();
            if (trimmed.StartsWith(value: "["))
                try
                {
                    JArray array = JArray.Parse(json: trimmed);
                    foreach (JToken token in array)
                    {
                        string value = token?.ToString();
                        if (!string.IsNullOrWhiteSpace(value: value)) names.Add(item: value.Trim());
                    }

                    return names;
                }
                catch
                {
                    // Fall through to comma-separated parsing.
                }

            foreach (string part in trimmed.Split(separator: ','))
                if (!string.IsNullOrWhiteSpace(value: part))
                    names.Add(item: part.Trim());

            return names;
        }

        private static string FromResult(SkillAuthoringResult r)
        {
            return r.Success
                ? Ok(message: r.Message, data: r.Record == null
                    ? null
                    : new
                    {
                        name = r.Record.Id, version = r.Record.Version, committed = r.Committed,
                        revision_recorded = r.RevisionRecorded, warning = r.Warning
                    })
                : Fail(message: r.Message);
        }

        private static string Ok(string message, object data = null)
        {
            return JsonConvert.SerializeObject(value: new { success = true, message, data });
        }

        private static string Fail(string message)
        {
            return JsonConvert.SerializeObject(value: new { success = false, message });
        }
    }
}
