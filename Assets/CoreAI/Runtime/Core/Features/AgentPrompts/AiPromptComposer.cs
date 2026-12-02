using CoreAI.Logging;
using System;
using System.Collections.Generic;
using CoreAI.Session;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>
    /// Composes system and user prompts for AI task requests.
    /// </summary>
    public sealed class AiPromptComposer
    {
        private readonly IAgentSystemPromptProvider _systemPrompts;
        private readonly IAgentUserPromptTemplateProvider _userTemplates;
        private readonly ILuaScriptVersionStore _luaScriptVersions;
        private readonly IDataOverlayVersionStore _dataOverlayVersions;
        private readonly AgentMemoryPolicy _memoryPolicy;
        private readonly ICoreAISettings _settings;
        private readonly IEnumerable<IAiPromptContextProvider> _contextProviders;

        /// <summary>Initializes a new instance of AiPromptComposer.</summary>
        public AiPromptComposer(
            IAgentSystemPromptProvider systemPrompts,
            IAgentUserPromptTemplateProvider userTemplates,
            ILuaScriptVersionStore luaScriptVersions,
            IDataOverlayVersionStore dataOverlayVersions = null,
            AgentMemoryPolicy memoryPolicy = null,
            ICoreAISettings settings = null,
            IEnumerable<IAiPromptContextProvider> contextProviders = null)
        {
            _systemPrompts = systemPrompts;
            _userTemplates = userTemplates;
            _luaScriptVersions = luaScriptVersions ?? new NullLuaScriptVersionStore();
            _dataOverlayVersions = dataOverlayVersions ?? new NullDataOverlayVersionStore();
            _memoryPolicy = memoryPolicy;
            _settings = settings;
            _contextProviders = contextProviders ?? Array.Empty<IAiPromptContextProvider>();
        }

        /// <summary>
        /// True when a prompt provider (a manifest, a Resources text or a built-in prompt) defines
        /// <paramref name="roleId"/>; the generic text the built-in provider writes for any id does not count.
        /// </summary>
        public bool HasRolePrompt(string roleId)
        {
            if (_systemPrompts == null || string.IsNullOrWhiteSpace(value: roleId)) return false;

            string trimmed = roleId.Trim();
            return _systemPrompts.TryGetSystemPrompt(roleId: trimmed, systemPrompt: out string prompt) &&
                   !string.IsNullOrWhiteSpace(value: prompt) &&
                   !BuiltInDefaultAgentSystemPromptProvider.IsFallbackPrompt(roleId: trimmed, prompt: prompt);
        }

        /// <summary>
        /// Builds the final system prompt for a role from global prefix, role base prompt, per-role prompt additions
        /// and the line of its tool mode (<see cref="AgentMemoryPolicy.GetToolModePromptNote"/>, none in
        /// <see cref="AgentToolMode.Full"/>). The base prompt is the request override, else the inline prompt of
        /// the role's definition, else the prompt chain looked up under the definition's prompt reference
        /// (<see cref="AgentMemoryPolicy.ResolvePromptRoleId"/>, the role itself by default).
        /// </summary>
        public string GetSystemPrompt(string roleId, string overrideBasePrompt = null) =>
            GetSystemPrompt(roleId: roleId, overrideBasePrompt: overrideBasePrompt, includeRoleAdditions: true);

        internal string GetSystemPrompt(string roleId, string overrideBasePrompt, bool includeRoleAdditions)
        {
            bool skipPrefix = _memoryPolicy != null &&
                              _memoryPolicy.IsUniversalPrefixOverridden(roleId: roleId);

            string prefix = skipPrefix
                ? ""
                : _settings?.UniversalSystemPromptPrefix ?? CoreAISettings.UniversalSystemPromptPrefix;

            string promptRoleId = _memoryPolicy?.ResolvePromptRoleId(roleId: roleId) ?? roleId;
            string basePrompt;
            if (!string.IsNullOrWhiteSpace(value: overrideBasePrompt))
                basePrompt = overrideBasePrompt.Trim();
            else if (_memoryPolicy != null &&
                     _memoryPolicy.TryGetInlineSystemPrompt(roleId: roleId, prompt: out string inline))
                basePrompt = inline;
            else if (_systemPrompts.TryGetSystemPrompt(roleId: promptRoleId, systemPrompt: out string s) &&
                     !string.IsNullOrWhiteSpace(value: s))
                basePrompt = s.Trim();
            else
                basePrompt = $"You are agent \"{roleId}\".";

            string additional = "";
            if (includeRoleAdditions && _memoryPolicy != null &&
                _memoryPolicy.TryGetAdditionalSystemPrompt(roleId: roleId, prompt: out string extra) &&
                !string.IsNullOrWhiteSpace(value: extra))
                additional = extra.Trim();

            StringBuilder sb = new();
            if (!string.IsNullOrWhiteSpace(value: prefix))
            {
                sb.Append(value: prefix.TrimEnd());
                sb.Append(value: '\n');
            }

            sb.Append(value: basePrompt);
            if (!string.IsNullOrEmpty(value: additional))
            {
                sb.Append(value: "\n\n");
                sb.Append(value: additional);
            }

            string modeNote = _memoryPolicy?.GetToolModePromptNote(roleId: roleId)?.Trim() ?? "";
            if (modeNote.Length > 0) sb.Append(value: "\n\n").Append(value: modeNote);

            return sb.ToString();
        }

        /// <summary>
        /// Header of the runtime-context block on the LEGACY path <see cref="AppendRuntimeContext"/>,
        /// where the block is appended straight into the system prompt and needs a header of its own.
        /// </summary>
        public const string RuntimeContextHeading = "## Runtime Context";

        /// <summary>
        /// Appends the request's runtime context to the end of the system prompt under the
        /// <see cref="RuntimeContextHeading"/> header. Legacy path for callers outside the orchestrator;
        /// the orchestrator itself puts the same block into a trailing <c>## World State</c> message (see
        /// <c>AiOrchestrator.BuildWorldStateInstructions</c>) and obtains it via <see cref="BuildRuntimeContext"/>.
        /// </summary>
        public string AppendRuntimeContext(string systemPrompt, AiTaskRequest request, string roleId, string traceId)
        {
            string runtimeContext = BuildRuntimeContext(request: request, roleId: roleId, traceId: traceId);
            if (runtimeContext.Length == 0) return systemPrompt ?? "";

            return (systemPrompt ?? "").TrimEnd() + "\n\n" + RuntimeContextHeading + "\n" + runtimeContext;
        }

        /// <summary>
        /// Assembles the request's runtime-context sections WITHOUT a header: first the per-role
        /// <see cref="IAgentRuntimeContextProvider"/>, then the global <see cref="IAiPromptContextProvider"/>,
        /// sections separated by a blank line. The header is supplied by whoever places the block: the
        /// orchestrator its own <c>## World State</c>, <see cref="AppendRuntimeContext"/> the
        /// <see cref="RuntimeContextHeading"/>.
        /// <para>
        /// The <c>## Runtime Context</c> header used to be emitted here, and the orchestrator wrapped it in
        /// a second one, <c>## World State</c>: the model received two headers in a row for one block, and
        /// two documents described a single block under different names.
        /// </para>
        /// </summary>
        public string BuildRuntimeContext(AiTaskRequest request, string roleId, string traceId) =>
            BuildRuntimeContext(request: request, roleId: roleId, traceId: traceId, includeBudgetedProject: true);

        internal CoreAIProjectInstructionContext GetBudgetedProjectContext(AiTaskRequest request) =>
            (_memoryPolicy?.ProjectContextProvider as ICoreAIProjectContextProvider)?.GetProjectContext(request: request);

        internal string BuildRuntimeContext(AiTaskRequest request, string roleId, string traceId,
            bool includeBudgetedProject)
        {
            if (_contextProviders == null) return "";

            StringBuilder sections = new();
            if (_memoryPolicy != null &&
                _memoryPolicy.TryGetRuntimeContextProvider(roleId: roleId,
                    provider: out IAgentRuntimeContextProvider roleProvider) &&
                roleProvider != null)
                AppendContextSection(sections: sections,
                    section: roleProvider.BuildContext(request: request, roleId: roleId, traceId: traceId));

            foreach (IAiPromptContextProvider provider in _contextProviders)
            {
                if (provider == null) continue;

                AppendContextSection(sections: sections,
                    section: provider.BuildContext(request: request, roleId: roleId, traceId: traceId));
            }

            IAiPromptContextProvider project = _memoryPolicy?.ProjectContextProvider;
            if (includeBudgetedProject || !(project is ICoreAIProjectContextProvider))
                AppendContextSection(sections: sections,
                    section: project?.BuildContext(request: request, roleId: roleId, traceId: traceId));

            if (sections.Length == 0) return "";

            return sections.ToString().TrimEnd();
        }

        private static void AppendContextSection(StringBuilder sections, string section)
        {
            if (string.IsNullOrWhiteSpace(value: section)) return;

            sections.AppendLine(value: section.Trim());
            sections.AppendLine();
        }

        /// <summary>
        /// Builds the user-facing prompt payload from session state and the requested AI task.
        /// <para>
        /// Two paths. Without a per-role user template - <see cref="BuildDefaultUserBody"/>: either the raw
        /// hint or a JSON envelope in which every substitution is escaped by <see cref="EscapeJson"/>.
        /// With a template (<see cref="IAgentUserPromptTemplateProvider"/>) the template is PROSE written by
        /// the role's author (for example <c>Designer hint: {hint}</c>), so <c>{hint}</c>, <c>{source_tag}</c>
        /// and the telemetry keys are substituted verbatim: escaping here would show the model backslashes
        /// in the middle of a sentence. The only substitution with a JSON contract is <c>{telemetry}</c>:
        /// it is a ready, self-contained object, escaped internally.
        /// </para>
        /// </summary>
        public string BuildUserPayload(GameSessionSnapshot snap, AiTaskRequest task)
        {
            string roleId = task.RoleId ?? BuiltInAgentRoleIds.Agent;
            string body;
            if (_userTemplates.TryGetUserTemplate(roleId: roleId, template: out string tmpl))
            {
                string telemetryJson = BuildTelemetryJsonObject(snap: snap);
                body = tmpl
                    .Replace(oldValue: "{telemetry}", newValue: telemetryJson)
                    .Replace(oldValue: "{hint}", newValue: task.Hint ?? "")
                    .Replace(oldValue: "{source_tag}", newValue: task.SourceTag ?? "");
                foreach (KeyValuePair<string, string> kv in snap.Telemetry)
                {
                    if (string.IsNullOrEmpty(value: kv.Key)) continue;

                    body = body.Replace(oldValue: "{" + kv.Key + "}", newValue: kv.Value ?? "");
                }
            }
            else
            {
                body = BuildDefaultUserBody(snap: snap, task: task);
            }

            body = AppendMutationStateContext(body: body, roleId: roleId, task: task);
            return AppendLuaRepairContext(body: body, task: task);
        }

        private string AppendMutationStateContext(string body, string roleId, AiTaskRequest task)
        {
            if (!string.Equals(a: roleId, b: BuiltInAgentRoleIds.Agent,
                    comparisonType: StringComparison.Ordinal)) return body;

            bool hasLua = _luaScriptVersions != null && !string.IsNullOrWhiteSpace(value: task.LuaScriptVersionKey);
            List<string> dataKeys = CollectVersionKeys(csv: task.DataOverlayVersionKeysCsv);
            bool hasData = _dataOverlayVersions != null && dataKeys.Count > 0;
            if (!hasLua && !hasData) return body;

            LuaScriptVersionRecord luaSnapshot = null;
            if (hasLua)
                _luaScriptVersions.TryGetSnapshot(scriptKey: task.LuaScriptVersionKey, snapshot: out luaSnapshot);

            List<DataOverlayVersionRecord> dataSnaps = null;
            if (hasData)
            {
                dataSnaps = new List<DataOverlayVersionRecord>(capacity: dataKeys.Count);
                for (int i = 0; i < dataKeys.Count; i++)
                {
                    _dataOverlayVersions.TryGetSnapshot(overlayKey: dataKeys[index: i],
                        snapshot: out DataOverlayVersionRecord s);
                    dataSnaps.Add(item: s);
                }
            }

            string section =
                MutationStatePromptFormatter.Format(luaKey: task.LuaScriptVersionKey, luaSnapshot: luaSnapshot,
                    dataKeys: dataKeys, dataSnapshots: dataSnaps);
            return string.IsNullOrEmpty(value: section) ? body : body + "\n\n" + section;
        }

        private static List<string> CollectVersionKeys(string csv)
        {
            List<string> list = new();
            if (string.IsNullOrWhiteSpace(value: csv)) return list;

            string[] parts = csv.Split(separator: new[] { ',', ';' }, options: StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string k = parts[i].Trim();
                if (k.Length > 0) list.Add(item: k);
            }

            return list;
        }

        private static string BuildTelemetryJsonObject(GameSessionSnapshot snap)
        {
            StringBuilder sb = new(capacity: 256);
            sb.Append(value: '{');
            bool first = true;
            foreach (KeyValuePair<string, string> kv in snap.Telemetry)
            {
                if (!first) sb.Append(value: ',');

                first = false;
                sb.Append(value: '\"').Append(value: EscapeJson(s: kv.Key)).Append(value: "\":\"")
                    .Append(value: EscapeJson(s: kv.Value)).Append(value: '\"');
            }

            sb.Append(value: '}');
            return sb.ToString();
        }

        /// <summary>
        /// Builds the default user-message body for roles that have no custom user-template.
        /// <para>
        /// The JSON envelope (<c>{"telemetry":{...},"hint":"...","ai_task_source":"..."}</c>) exists solely to
        /// deliver structured game state (telemetry) — and the task source alongside it — to autonomous
        /// agents (e.g. the Arena's Creator/Analyzer read the <c>telemetry</c> field to plan waves). When the
        /// game has published <b>no telemetry</b> (plain chat, or any turn without live game-state) the
        /// envelope carries nothing the model can act on and only wraps the user's text in confusing JSON, so
        /// the raw hint is sent instead. This keeps casual chat clean — like a normal assistant — while
        /// preserving the state-aware payload the moment the game feeds telemetry. The task source rides along
        /// with telemetry and is therefore delivered only when there is game-state context to carry it.
        /// </para>
        /// </summary>
        private static string BuildDefaultUserBody(GameSessionSnapshot snap, AiTaskRequest task)
        {
            if (snap?.Telemetry == null || snap.Telemetry.Count == 0) return task.Hint ?? "";

            StringBuilder sb = new(capacity: 256);
            sb.Append(value: '{');
            sb.Append(value: "\"telemetry\":");
            sb.Append(value: BuildTelemetryJsonObject(snap: snap));
            sb.Append(value: ',');
            sb.Append(value: "\"hint\":\"").Append(value: EscapeJson(s: task.Hint ?? "")).Append(value: "\",");
            sb.Append(value: "\"ai_task_source\":\"").Append(value: EscapeJson(s: task.SourceTag ?? ""))
                .Append(value: "\"");
            sb.Append(value: '}');
            return sb.ToString();
        }

        /// <summary>
        /// Escapes a string for insertion inside the envelope's JSON literal. EVERY character JSON forbids
        /// raw inside a string is escaped: the backslash, the quote, and control characters below U+0020.
        /// Only the backslash and the quote used to be escaped, so a newline in the learner's hint or a tab
        /// in a telemetry value produced an invalid envelope. Cyrillic and other non-ASCII stay as they
        /// are: they are legal in JSON and readable in the prompt.
        /// </summary>
        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(value: s)) return "";

            StringBuilder escaped = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[index: i];
                string replacement = c switch
                {
                    '\\' => "\\\\",
                    '"' => "\\\"",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    '\b' => "\\b",
                    '\f' => "\\f",
                    _ => c < ' ' ? "\\u" + ((int)c).ToString(format: "x4") : null
                };

                if (replacement == null)
                {
                    escaped?.Append(value: c);
                    continue;
                }

                escaped ??= new StringBuilder(capacity: s.Length + 16).Append(value: s, startIndex: 0, count: i);
                escaped.Append(value: replacement);
            }

            return escaped == null ? s : escaped.ToString();
        }

        private static string AppendLuaRepairContext(string body, AiTaskRequest task)
        {
            if (string.IsNullOrEmpty(value: task.LuaRepairErrorMessage)) return body;

            string err = ShortenForPrompt(s: task.LuaRepairErrorMessage, max: LuaRepairErrorMaxChars,
                field: "lua_error");
            string code = ShortenForPrompt(s: task.LuaRepairPreviousCode ?? "", max: LuaRepairCodeMaxChars,
                field: "fix_this_lua");
            return $"{body}; lua_repair_generation={task.LuaRepairGeneration}; lua_error={err}; fix_this_lua={code}";
        }

        /// <summary>Longest Lua error text a repair prompt carries.</summary>
        internal const int LuaRepairErrorMaxChars = 500;

        /// <summary>Longest failed Lua code a repair prompt carries.</summary>
        internal const int LuaRepairCodeMaxChars = 1200;

        /// <summary>
        /// Flattens <paramref name="s"/> to one line and clips it to <paramref name="max"/> with a
        /// <c>…[+N chars]</c> marker; a clip is logged with its numbers (repairs are rare, so every one).
        /// </summary>
        internal static string ShortenForPrompt(string s, int max, string field)
        {
            if (string.IsNullOrEmpty(value: s)) return "";

            s = s.Replace(oldChar: '\r', newChar: ' ').Replace(oldChar: '\n', newChar: ' ');
            string clipped = TruncationMarker.ClipPrefix(text: s, maxChars: max, droppedChars: out int dropped);
            if (dropped > 0)
                Log.Instance.Info(
                    message:
                    $"[AiPromptComposer] Lua repair {field} clipped for the prompt: {s.Length} chars total -> " +
                    $"{s.Length - dropped} kept, {dropped} dropped (limit {max}).",
                    tag: LogTag.Llm);

            return clipped;
        }
    }
}
