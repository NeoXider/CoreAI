using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// Shared formatter for the tool-contract system prompt section used by orchestrator requests and diagnostics.
    /// </summary>
    internal static class AiToolContractPromptFormatter
    {
        public static string AppendToolContract(
            string system,
            IReadOnlyList<ILlmTool> tools,
            AiTaskRequest task,
            ICoreAISettings settings,
            bool supportsNativeToolCalling = false)
        {
            return AppendToolContractCore(
                system: system,
                tools: tools,
                task: task,
                settings: settings,
                supportsNativeToolCalling: supportsNativeToolCalling,
                includeFullDefinitions: !supportsNativeToolCalling,
                includeRequestGuidance: true,
                definitionsHeading: "Available tools:",
                requestToolNames: null);
        }

        /// <summary>
        /// Appends the deterministic, role-wide tool contract used by the cacheable provider prefix.
        /// <para>
        /// On the native channel the definitions block (names, descriptions, <c>schema:</c> from
        /// <see cref="ILlmTool.ParametersSchema"/>) is NOT printed: the definitions go to the provider in
        /// the request's tool list, generated from the delegate's signature. A second, hand-written copy in
        /// the system prefix drifted away from it and was paid for in tokens on every request - the same
        /// rule under which the diagnostic <see cref="AppendToolContract"/> has long skipped the block. The
        /// prefix stays byte-stable: it depends only on the role's tools and on the channel, not on the
        /// request.
        /// </para>
        /// </summary>
        public static string AppendStableRoleToolContract(
            string system,
            IReadOnlyList<ILlmTool> roleTools,
            ICoreAISettings settings,
            bool supportsNativeToolCalling = false,
            IReadOnlyCollection<string> requestToolNames = null)
        {
            return AppendToolContractCore(
                system: system,
                tools: roleTools,
                task: null,
                settings: settings,
                supportsNativeToolCalling: supportsNativeToolCalling,
                includeFullDefinitions: !supportsNativeToolCalling,
                includeRequestGuidance: false,
                definitionsHeading: "Role tool definitions:",
                requestToolNames: requestToolNames);
        }

        /// <summary>
        /// Builds deterministic current-turn tool availability guidance for a system-role tail message.
        /// </summary>
        public static string BuildRequestToolAvailabilityMessage(
            IReadOnlyList<ILlmTool> requestTools,
            AiTaskRequest task,
            IReadOnlyCollection<string> requestToolNames = null)
        {
            bool hasTools = requestTools != null && requestTools.Count > 0;
            bool hasPerRequestPolicy = task != null &&
                                       (task.AllowedToolNames != null ||
                                        task.EffectiveToolMode != LlmToolChoiceMode.Auto ||
                                        !string.IsNullOrWhiteSpace(value: task.RequiredToolName));
            if (!hasTools && !hasPerRequestPolicy) return "";

            StringBuilder sb = new();
            sb.AppendLine(value: "## Tool Availability (current request)");
            sb.AppendLine(value: "Available tools:");
            AppendCanonicalToolNames(sb: sb, tools: requestTools, requestToolNames: requestToolNames);

            if (task?.AllowedToolNames != null)
            {
                sb.AppendLine(value: "Request allowlist entries:");
                AppendCanonicalNames(sb: sb, names: task.AllowedToolNames);
            }

            LlmToolChoiceMode mode = task?.EffectiveToolMode ?? LlmToolChoiceMode.Auto;
            if (mode == LlmToolChoiceMode.None && task?.FinishTask != null &&
                task?.IsEphemeralTurn != true && requestTools.Contains(value: task.FinishTask))
                mode = LlmToolChoiceMode.Auto;
            switch (mode)
            {
                case LlmToolChoiceMode.None:
                    sb.AppendLine(value: "Tool selection mode: none. Do not emit a tool call.");
                    break;
                case LlmToolChoiceMode.RequireAny:
                    sb.AppendLine(value: "Tool selection mode: require any. Call at least one available tool.");
                    break;
                case LlmToolChoiceMode.RequireSpecific:
                    sb.AppendLine(value: "Tool selection mode: require specific.");
                    if (!string.IsNullOrWhiteSpace(value: task?.RequiredToolName))
                        sb.Append(value: "Required tool: '").Append(value: task.RequiredToolName.Trim())
                            .AppendLine(value: "'.");

                    break;
                default:
                    sb.AppendLine(value: "Tool selection mode: auto.");
                    if (!string.IsNullOrWhiteSpace(value: task?.RequiredToolName))
                        sb.Append(value: "Inactive required-tool value: '")
                            .Append(value: task.RequiredToolName.Trim())
                            .AppendLine(value: "'.");

                    break;
            }

            sb.AppendLine(
                value:
                "Do not call any tool not listed under Available tools, even if it appears in the shared role contract.");
            return sb.ToString().TrimEnd();
        }

        private static string AppendToolContractCore(
            string system,
            IReadOnlyList<ILlmTool> tools,
            AiTaskRequest task,
            ICoreAISettings settings,
            bool supportsNativeToolCalling,
            bool includeFullDefinitions,
            bool includeRequestGuidance,
            string definitionsHeading,
            IReadOnlyCollection<string> requestToolNames)
        {
            if (tools == null || tools.Count == 0) return system;

            StringBuilder sb = new();
            sb.Append(value: string.IsNullOrWhiteSpace(value: system) ? "" : system.Trim());
            sb.AppendLine();
            sb.AppendLine();
            if (supportsNativeToolCalling)
                AiOrchestratorToolContractDefaults.AppendNativeSection(sb: sb);
            else
                AiOrchestratorToolContractDefaults.AppendStandardSection(sb: sb);

            string extra = settings?.ToolContractAdditionalInstructions?.Trim();
            if (!string.IsNullOrEmpty(value: extra)) sb.AppendLine(value: extra);

            IReadOnlyList<ILlmTool> canonicalTools = AiToolOrder.Of(tools: tools, requestToolNames: requestToolNames);
            bool hasMemoryTool = false;
            foreach (ILlmTool tool in canonicalTools)
                if (tool != null &&
                    string.Equals(a: tool.Name?.Trim(), b: "memory",
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    hasMemoryTool = true;
                    break;
                }

            // WHY: Positive memory trigger — applies to BOTH native and text-shaped tool-calling. Without it a role
            // whose base prompt never mentions memory (e.g. Creator) silently ignores "remember the ..." because
            // nothing maps that soft verb to the memory tool. This guidance previously lived only AFTER the
            // native early-return below, so native tool-calling roles received no memory instruction at all.
            if (hasMemoryTool)
                sb.AppendLine(
                    value:
                    "Memory: when memory is listed as available for the current request and the task asks you to " +
                    "remember, save, note, record, or persist something, you MUST " +
                    "call the memory tool (action \"append\") to persist it before answering — prose or " +
                    "reasoning alone never saves anything.");

            if (!supportsNativeToolCalling && hasMemoryTool)
                sb.AppendLine(
                    value:
                    "Example memory tool call for text-shaped backends: {\"name\":\"memory\",\"arguments\":{\"action\":\"append\",\"content\":\"fact to remember\"}}");

            if (includeRequestGuidance) AppendForcedToolInstruction(sb: sb, task: task);

            if (includeFullDefinitions)
            {
                sb.AppendLine(value: definitionsHeading);
                foreach (ILlmTool tool in canonicalTools)
                {
                    if (tool == null || string.IsNullOrWhiteSpace(value: tool.Name)) continue;

                    sb.Append(value: "- ");
                    sb.Append(value: tool.Name.Trim());
                    if (!string.IsNullOrWhiteSpace(value: tool.Description))
                    {
                        sb.Append(value: ": ");
                        sb.Append(value: ClipToolDescription(toolName: tool.Name.Trim(),
                            description: tool.Description));
                    }

                    sb.AppendLine();

                    if (!string.IsNullOrWhiteSpace(value: tool.ParametersSchema) &&
                        tool.ParametersSchema.Trim() != "{}")
                    {
                        sb.Append(value: "  schema: ");
                        sb.AppendLine(value: SingleLine(value: CanonicalizeSchemaOrRaw(schema: tool.ParametersSchema),
                            maxChars: 0));
                    }
                }
            }

            return sb.ToString();
        }

        private static void AppendCanonicalToolNames(StringBuilder sb, IReadOnlyList<ILlmTool> tools,
            IReadOnlyCollection<string> requestToolNames = null)
        {
            if (tools == null || tools.Count == 0)
            {
                sb.AppendLine(value: "- (none)");
                return;
            }

            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            foreach (ILlmTool tool in AiToolOrder.Of(tools: tools, requestToolNames: requestToolNames))
            foreach (string listed in ListedToolNames(tool: tool))
            {
                string name = listed?.Trim();
                if (!string.IsNullOrEmpty(value: name) && seen.Add(item: name))
                    sb.Append(value: "- ").AppendLine(value: name);
            }

            if (seen.Count == 0) sb.AppendLine(value: "- (none)");
        }

        /// <summary>
        /// The names a tool is listed under as available: a multi-function wrapper's function names, any
        /// other tool's own name.
        /// </summary>
        /// <remarks>
        /// WHY: the provider is offered a wrapper's functions (<c>camera_look</c>), never the wrapper's own
        /// name (<c>camera</c>), and this list closes with "do not call any tool not listed" - listing the
        /// wrapper told the model to stay away from exactly the functions it can call.
        /// </remarks>
        private static IEnumerable<string> ListedToolNames(ILlmTool tool)
        {
            return tool is IAIFunctionsLlmTool
                ? SkillSetToolResolver.GetCallableToolNames(tool: tool)
                : new[] { tool?.Name };
        }

        private static void AppendCanonicalNames(StringBuilder sb, IReadOnlyList<string> names)
        {
            List<string> canonical = new();
            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            if (names != null)
                for (int i = 0; i < names.Count; i++)
                {
                    string name = names[index: i]?.Trim();
                    if (!string.IsNullOrEmpty(value: name) && seen.Add(item: name)) canonical.Add(item: name);
                }

            canonical.Sort(comparer: StringComparer.Ordinal);
            if (canonical.Count == 0)
            {
                sb.AppendLine(value: "- (none)");
                return;
            }

            for (int i = 0; i < canonical.Count; i++) sb.Append(value: "- ").AppendLine(value: canonical[index: i]);
        }

        private static void AppendForcedToolInstruction(StringBuilder sb, AiTaskRequest task)
        {
            if (task != null && task.ForcedToolMode == LlmToolChoiceMode.RequireSpecific &&
                !string.IsNullOrWhiteSpace(value: task.RequiredToolName))
                sb.AppendLine(value: $"This request requires calling tool '{task.RequiredToolName.Trim()}'.");
            else if (task != null && task.ForcedToolMode == LlmToolChoiceMode.RequireAny)
                sb.AppendLine(value: "This request requires calling at least one available tool.");
        }

        /// <summary>Longest tool description the tool contract carries.</summary>
        internal const int ToolDescriptionMaxChars = 500;

        /// <summary>
        /// One-line tool description clipped with <c>…[+N chars]</c>. The result depends only on the description,
        /// so the cacheable prefix stays byte-identical across turns; the cut is logged once per tool and length.
        /// </summary>
        internal static string ClipToolDescription(string toolName, string description)
        {
            string line = SingleLine(value: description, maxChars: 0);
            string clipped = TruncationMarker.ClipPrefix(text: line, maxChars: ToolDescriptionMaxChars,
                droppedChars: out int dropped);
            if (dropped > 0)
                TruncationMarker.LogOnce(log: null, key: $"tool-description|{toolName}|{line.Length}",
                    message:
                    $"[AiToolContractPromptFormatter] Tool '{toolName}' description clipped in the tool contract: " +
                    $"{line.Length} chars total -> {line.Length - dropped} shown, {dropped} dropped " +
                    $"(limit {ToolDescriptionMaxChars}). Logged once per description.");

            return clipped;
        }

        private static string SingleLine(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value: value)) return "";

            string normalized = value.Replace(oldChar: '\r', newChar: ' ').Replace(oldChar: '\n', newChar: ' ').Trim();
            while (normalized.Contains(value: "  ", comparisonType: StringComparison.Ordinal))
                normalized = normalized.Replace(oldValue: "  ", newValue: " ");

            return TruncationMarker.ClipPrefix(text: normalized, maxChars: maxChars, droppedChars: out _);
        }

        /// <summary>Upper bound on memoized canonical schemas; the table is cleared when reached.</summary>
        private const int CanonicalSchemaCacheCapacity = 256;

        private static readonly object CanonicalSchemaGate = new();

        private static readonly Dictionary<string, string> CanonicalSchemaCache =
            new(comparer: StringComparer.Ordinal);

        /// <summary>
        /// Key-sorted compact JSON of a tool schema, memoized by the schema text.
        /// <para>
        /// WHY: on a text-shaped endpoint the role tool contract is rebuilt for every request, and each
        /// rebuild parsed, sorted and re-serialized the schema of every tool - the same few dozen constant
        /// strings, request after request. The canonical form is a pure function of the text, so the
        /// table (strings only, bounded) returns it without a parse.
        /// </para>
        /// </summary>
        internal static string CanonicalizeSchemaOrRaw(string schema)
        {
            if (string.IsNullOrWhiteSpace(value: schema)) return schema ?? "";

            lock (CanonicalSchemaGate)
            {
                if (CanonicalSchemaCache.TryGetValue(key: schema, value: out string cached)) return cached;
            }

            string canonical = CanonicalizeSchemaOrRawUncached(schema: schema);
            lock (CanonicalSchemaGate)
            {
                if (CanonicalSchemaCache.Count >= CanonicalSchemaCacheCapacity) CanonicalSchemaCache.Clear();

                CanonicalSchemaCache[key: schema] = canonical;
            }

            return canonical;
        }

        private static string CanonicalizeSchemaOrRawUncached(string schema)
        {
            try
            {
                JToken token = JToken.Parse(json: schema);
                JToken sorted = SortObjectKeys(token: token);
                using StringWriter stringWriter = new(formatProvider: CultureInfo.InvariantCulture);
                using JsonTextWriter jsonWriter = new(textWriter: stringWriter)
                {
                    Formatting = Formatting.None,
                    Culture = CultureInfo.InvariantCulture
                };

                sorted.WriteTo(writer: jsonWriter);
                return stringWriter.ToString();
            }
            catch
            {
                return schema;
            }
        }

        private static JToken SortObjectKeys(JToken token)
        {
            switch (token)
            {
                case JObject obj:
                {
                    JObject sorted = new();
                    List<JProperty> properties = new(collection: obj.Properties());
                    properties.Sort((a, b) => StringComparer.Ordinal.Compare(x: a.Name, y: b.Name));
                    foreach (JProperty property in properties)
                        sorted.Add(propertyName: property.Name, value: SortObjectKeys(token: property.Value));

                    return sorted;
                }
                case JArray array:
                {
                    JArray sorted = new();
                    foreach (JToken item in array) sorted.Add(item: SortObjectKeys(token: item));

                    return sorted;
                }
                default:
                    return token.DeepClone();
            }
        }
    }
}
