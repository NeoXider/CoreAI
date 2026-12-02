using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// Extracts tool-call text payloads from model responses.
    /// <para>
    /// Four forms are recognised (all of them on the fallback channel only, see
    /// <c>STREAMING_ARCHITECTURE.md</c>): JSON <c>{"name":...,"arguments":...}</c>, Hermes/Qwen XML
    /// <c>&lt;function=...&gt;</c>, a function call <c>ident(...)</c> as the whole answer, and the memory
    /// pseudo-write <c>Action=write content="..."</c>. The forms differ in how strong the evidence is:
    /// JSON and XML have structure that nobody writes by accident in a lesson; <c>ident(...)</c> has no
    /// evidence at all - it is an ordinary line of code. That is why a function call is accepted ONLY when
    /// a registry of names was supplied, and only for a declared tool.
    /// </para>
    /// </summary>
    public static class LlmToolCallTextExtractor
    {
        private static readonly Regex CodeBlockRegex = new(pattern: @"```[\s\S]*?```", options: RegexOptions.Compiled);

        // WHY: matches the Hermes / Qwen-Agent XML tool-call template many local GGUF models emit when native
        // tool_calls is empty, e.g. <function=call_skill_tool><parameter=tool_name>craft_item</parameter>
        // <parameter=arguments_json>{"item":"Flame Sword"}</parameter></function>.
        private static readonly Regex XmlFunctionRegex = new(
            pattern: @"<function\s*=\s*([^>\s]+)\s*>(.*?)</function>",
            options: RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static readonly Regex XmlParameterRegex = new(
            pattern: @"<parameter\s*=\s*([^>\s]+)\s*>(.*?)</parameter>",
            options: RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        /// <summary>
        /// One extracted tool call: function name + raw arguments JSON + the original span
        /// in <paramref name="text"/> so callers can rebuild the cleaned reply.
        /// </summary>
        public readonly struct Match
        {
            public Match(string name, string argumentsJson, int start, int length)
            {
                Name = name ?? "";
                ArgumentsJson = argumentsJson ?? "{}";
                Start = start;
                Length = length;
            }

            public string Name { get; }
            public string ArgumentsJson { get; }
            public int Start { get; }
            public int Length { get; }
        }

        /// <summary>
        /// Attempts to extract every tool-call JSON object from <paramref name="text"/>.
        /// Returns <c>true</c> when at least one match is found; otherwise <c>false</c> and
        /// <paramref name="cleanedText"/> equals the input. JSON inside <c>```...```</c> blocks
        /// is ignored.
        /// <para>
        /// The overload WITHOUT a registry of names: the caller did not say which tools are declared. JSON,
        /// XML and the memory pseudo-write are parsed by shape; the <c>ident(...)</c> form is never parsed -
        /// without a registry <c>read_skill("x")</c> and <c>print("x")</c> are indistinguishable, and a
        /// Python teacher writes the latter in every answer. To make function calls work, pass the names
        /// through the overload
        /// <c>TryExtract(text, knownToolNames, out matches, out cleanedText)</c>.
        /// </para>
        /// </summary>
        public static bool TryExtract(string text, out List<Match> matches, out string cleanedText)
        {
            return TryExtract(text: text, knownToolNames: null, matches: out matches, cleanedText: out cleanedText);
        }

        /// <summary>
        /// The same as the registry-less overload, but with a registry of declared tools. The invariant:
        /// <b>a call is an invocation of a declared tool</b>. A name outside the registry is not treated as
        /// a call in any form and stays visible text: it cannot be executed, and hiding it would take a
        /// line of the lesson away from the learner to guard against something that will not happen. The
        /// <c>ident(...)</c> form is enabled only with a registry. A unique case-insensitive
        /// match is accepted so the execution policy can repair model casing; ambiguous names fail closed.
        /// </summary>
        /// <param name="knownToolNames">
        /// The names of the declared tools (<c>ILlmTool.Name</c>). <c>null</c> means there is no registry
        /// (the behaviour of the registry-less overload). An empty collection means there is a registry and
        /// it holds nothing: no form is recognised.
        /// </param>
        public static bool TryExtract(string text, IReadOnlyCollection<string> knownToolNames,
            out List<Match> matches, out string cleanedText)
        {
            matches = new List<Match>();
            cleanedText = text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(value: text)) return false;

            string searchText = StripCodeBlocks(text: text);
            List<(int Start, int Length)> spans = FindBalancedToolCallSpans(text: searchText);
            if (spans.Count == 0)
                return TryExtractNonJsonForms(text: text, searchText: searchText, knownToolNames: knownToolNames,
                    matches: out matches, cleanedText: out cleanedText);

            StringBuilder cleanBuilder = new(capacity: text.Length);
            int lastEnd = 0;
            foreach ((int Start, int Length) span in spans)
            {
                if (span.Start >= text.Length || span.Start + span.Length > text.Length) continue;

                string original = text.Substring(startIndex: span.Start, length: span.Length);
                if (!LooksLikeToolCallJson(json: original)) continue;

                // WHY: A tool-call JSON wrapped in backticks or matching quotes is the model QUOTING
                // an example (inline code / citation), not issuing a command — never execute those.
                if (IsCitedSpan(text: text, start: span.Start, length: span.Length)) continue;

                string name;
                string argsJson;
                try
                {
                    JObject json = JObject.Parse(json: original);
                    name = json[propertyName: "name"]?.ToString()?.Trim();
                    // WHY: "arguments_json" is the Qwen3.5-via-LLMUnity spelling; accept it alongside "arguments".
                    JToken args = json[propertyName: "arguments"] ?? json[propertyName: "arguments_json"];
                    if (string.IsNullOrWhiteSpace(value: name) || args == null) continue;

                    // WHY: with a known registry, JSON carrying a foreign name is either an example from an
                    // explanation or a hallucination; it cannot be executed anyway, and cutting it out
                    // would show the learner emptiness instead of text.
                    if (!IsDeclaredTool(name: name, knownToolNames: knownToolNames)) continue;

                    if (args.Type == JTokenType.String)
                    {
                        string argsStr = args.ToString();
                        try
                        {
                            args = JToken.Parse(json: argsStr);
                        }
                        catch
                        {
                            /* keep as-is */
                        }
                    }

                    argsJson = args.ToString(formatting: Formatting.None);
                }
                catch
                {
                    continue;
                }

                matches.Add(
                    item: new Match(name: name, argumentsJson: argsJson, start: span.Start, length: span.Length));
                cleanBuilder.Append(value: text, startIndex: lastEnd, count: span.Start - lastEnd);
                lastEnd = span.Start + span.Length;
            }

            if (matches.Count == 0)
                // Every JSON candidate was rejected (a quotation, a foreign name) - the other forms are still possible.
                return TryExtractNonJsonForms(text: text, searchText: searchText, knownToolNames: knownToolNames,
                    matches: out matches, cleanedText: out cleanedText);

            if (lastEnd < text.Length)
                cleanBuilder.Append(value: text, startIndex: lastEnd, count: text.Length - lastEnd);

            cleanedText = cleanBuilder.ToString().Trim();
            return true;
        }

        /// <summary>
        /// The forms tried when the text holds no JSON call: XML, then <c>ident(...)</c>, then the memory
        /// pseudo-write. The order follows the strength of the evidence.
        /// </summary>
        private static bool TryExtractNonJsonForms(string text, string searchText,
            IReadOnlyCollection<string> knownToolNames, out List<Match> matches, out string cleanedText)
        {
            if (TryExtractXmlToolCallSyntax(text: text, searchText: searchText, knownToolNames: knownToolNames,
                    matches: out matches, cleanedText: out cleanedText))
                return true;

            if (TryExtractFunctionCallSyntax(text: text, knownToolNames: knownToolNames, matches: out matches,
                    cleanedText: out cleanedText)) return true;

            return TryExtractMemoryPseudoWriteSyntax(text: text, knownToolNames: knownToolNames, matches: out matches,
                cleanedText: out cleanedText);
        }

        /// <summary>
        /// Extracts Hermes / Qwen-Agent XML tool-call syntax that many local GGUF models emit as assistant
        /// text when their native <c>tool_calls</c> array is empty:
        /// <c>&lt;function=NAME&gt;&lt;parameter=KEY&gt;VALUE&lt;/parameter&gt;...&lt;/function&gt;</c>.
        /// Each <c>&lt;parameter&gt;</c> value is kept as a string (so an inner <c>arguments_json</c> JSON
        /// string stays intact for tools like <c>call_skill_tool</c>). The wrapping
        /// <c>&lt;tool_call&gt;</c> tags are stripped from the cleaned reply.
        /// <para>
        /// The search runs over <paramref name="searchText"/> - a copy of equal length with the code fences
        /// blanked out - while the substrings are taken from <paramref name="text"/>: an XML example inside
        /// <c>```...```</c> in an explanation is not executed.
        /// </para>
        /// </summary>
        private static bool TryExtractXmlToolCallSyntax(string text, string searchText,
            IReadOnlyCollection<string> knownToolNames, out List<Match> matches, out string cleanedText)
        {
            matches = new List<Match>();
            cleanedText = text;
            if (string.IsNullOrEmpty(value: text) ||
                searchText.IndexOf(value: "<function", comparisonType: StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            StringBuilder clean = new(capacity: text.Length);
            int lastEnd = 0;
            foreach (System.Text.RegularExpressions.Match fn in XmlFunctionRegex.Matches(input: searchText))
            {
                string name = fn.Groups[groupnum: 1].Value.Trim();
                if (string.IsNullOrEmpty(value: name) ||
                    !IsDeclaredTool(name: name, knownToolNames: knownToolNames)) continue;

                JObject args = new();
                foreach (System.Text.RegularExpressions.Match p in XmlParameterRegex.Matches(
                             input: fn.Groups[groupnum: 2].Value))
                {
                    string key = p.Groups[groupnum: 1].Value.Trim();
                    if (key.Length == 0) continue;

                    // Keep values as strings: the model wrote text, and an inner arguments_json must stay a
                    // JSON string. Tool arg binding coerces string -> number/bool where needed.
                    args[propertyName: key] = p.Groups[groupnum: 2].Value.Trim();
                }

                matches.Add(item: new Match(name: name, argumentsJson: args.ToString(formatting: Formatting.None),
                    start: fn.Index, length: fn.Length));
                clean.Append(value: text, startIndex: lastEnd, count: fn.Index - lastEnd);
                lastEnd = fn.Index + fn.Length;
            }

            if (matches.Count == 0) return false;

            clean.Append(value: text, startIndex: lastEnd, count: text.Length - lastEnd);
            cleanedText = clean.ToString()
                .Replace(oldValue: "<tool_call>", newValue: "")
                .Replace(oldValue: "</tool_call>", newValue: "")
                .Trim();
            return true;
        }

        /// <summary>
        /// Detects models that emit memory writes as pseudo key/value syntax
        /// instead of JSON tool calls, e.g. <c>Action=write content="exam on June 15"</c>. Map to the
        /// <c>memory</c> tool so the pipeline can persist and strip the noise. Only command-shaped
        /// occurrences count: the pseudo syntax must run to the end of its line (an optional prose
        /// prefix is allowed) and must not sit inside a fenced code block, so quoting the syntax in
        /// running prose never synthesizes a memory write.
        /// </summary>
        private static bool TryExtractMemoryPseudoWriteSyntax(string text, IReadOnlyCollection<string> knownToolNames,
            out List<Match> matches, out string cleanedText)
        {
            matches = new List<Match>();
            cleanedText = text ?? string.Empty;
            // WHY: the pseudo-write synthesizes a call to the memory tool SPECIFICALLY; if it was not
            // declared, there is nothing to synthesize.
            if (string.IsNullOrWhiteSpace(value: text) ||
                !IsDeclaredTool(name: MemoryToolName, knownToolNames: knownToolNames)) return false;

            // WHY: Match on the fence-stripped copy so an Action=write shown inside ```...``` as an
            // example is never executed; offsets stay valid because StripCodeBlocks preserves length.
            string search = StripCodeBlocks(text: text);
            System.Text.RegularExpressions.Match actionWrite =
                Regex.Match(input: search, pattern: @"\b[Aa]ction\s*=\s*write\b");
            if (!actionWrite.Success) return false;

            int aw = actionWrite.Index;
            string tailFromAction = search.Substring(startIndex: aw);
            System.Text.RegularExpressions.Match contentMatch = Regex.Match(
                input: tailFromAction,
                pattern: @"\bcontent\s*=\s*(?<q>[""'])(?<v>(?:\\.|(?!\k<q>).)*)\k<q>",
                options: RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (!contentMatch.Success) return false;

            string content = contentMatch.Groups[groupname: "v"].Value;
            if (string.IsNullOrWhiteSpace(value: content)) return false;

            int spanEnd = aw + contentMatch.Index + contentMatch.Length;
            string tail = search.Substring(startIndex: spanEnd);
            System.Text.RegularExpressions.Match noise =
                Regex.Match(input: tail, pattern: @"^\s*(?:\w+\s*=\s*[""'][^""']*[""']\s*)+");
            if (noise.Success) spanEnd += noise.Length;

            // WHY: A command-shaped pseudo write ends its line. Trailing prose on the same line means
            // the model was talking ABOUT the syntax ("...Action=write content=\"x\" and it worked"),
            // not issuing it — synthesizing a write from quoted text overwrote real memories.
            int lineEnd = search.IndexOf(value: '\n', startIndex: spanEnd);
            if (lineEnd < 0) lineEnd = search.Length;

            for (int k = spanEnd; k < lineEnd; k++)
                if (!char.IsWhiteSpace(c: search[index: k]))
                    return false;

            while (spanEnd > aw && spanEnd <= text.Length && char.IsWhiteSpace(c: text[index: spanEnd - 1])) spanEnd--;

            string argsJson = JsonConvert.SerializeObject(value: new Dictionary<string, object>
            {
                [key: "action"] = "write",
                [key: "content"] = content
            });

            matches.Add(item: new Match(name: MemoryToolName, argumentsJson: argsJson, start: aw,
                length: spanEnd - aw));

            string cleaned = spanEnd <= text.Length
                ? text.Substring(startIndex: 0, length: aw) + text.Substring(startIndex: spanEnd)
                : text.Substring(startIndex: 0, length: aw);

            cleanedText = cleaned.Trim();
            return true;
        }

        /// <summary>
        /// Removes any embedded tool-call JSON from <paramref name="assistantText"/> for display
        /// that does not contain matching JSON is returned unchanged.
        /// </summary>
        public static string StripForDisplay(string assistantText)
        {
            return StripForDisplay(assistantText: assistantText, knownToolNames: null);
        }

        /// <summary>
        /// The same as <c>StripForDisplay(text)</c>, but with a registry of declared tools - the semantics
        /// of the registry are described on <c>TryExtract(text, knownToolNames, ...)</c>.
        /// </summary>
        public static string StripForDisplay(string assistantText, IReadOnlyCollection<string> knownToolNames)
        {
            if (string.IsNullOrWhiteSpace(value: assistantText)) return assistantText ?? string.Empty;

            return TryExtract(text: assistantText, knownToolNames: knownToolNames, matches: out _,
                cleanedText: out string cleaned)
                ? cleaned
                : assistantText;
        }

        private const string MemoryToolName = "memory";
        private const string CodeFence = "```";

        /// <summary>
        /// Whether the name belongs to the registry of declared tools. Without a registry (<c>null</c>) the
        /// answer is "yes": the caller gave no list, and deciding by shape on their behalf is all that is
        /// left. A unique casing mismatch can be repaired by the execution policy; ambiguous names cannot.
        /// </summary>
        private static bool IsDeclaredTool(string name, IReadOnlyCollection<string> knownToolNames)
        {
            if (knownToolNames == null) return true;

            if (string.IsNullOrEmpty(value: name)) return false;

            foreach (string known in knownToolNames)
                if (string.Equals(a: known, b: name, comparisonType: StringComparison.Ordinal))
                    return true;

            string caseInsensitiveMatch = null;
            foreach (string known in knownToolNames)
                if (string.Equals(a: known, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    if (caseInsensitiveMatch != null) return false;

                    caseInsensitiveMatch = known;
                }

            return caseInsensitiveMatch != null;
        }

        /// <summary>
        /// Replaces fenced code blocks with whitespace of equal length so they are excluded
        /// from extraction without shifting the offsets of the remaining text.
        /// <para>
        /// An unclosed final fence also counts as a code block running to the end of the text. WHY: an
        /// answer cut off by the token limit in the middle of a <c>```json</c> example left that example
        /// without its closing fence, and it got executed as a call. The price: a call following a lone
        /// broken fence will be missed; a missed call the model can repeat, an executed example it cannot.
        /// </para>
        /// </summary>
        public static string StripCodeBlocks(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return text;

            string result = CodeBlockRegex.Replace(input: text, m => new string(c: ' ', count: m.Length));
            int openFence = result.IndexOf(value: CodeFence, comparisonType: StringComparison.Ordinal);
            if (openFence >= 0)
                result = result.Substring(startIndex: 0, length: openFence) +
                         new string(c: ' ', count: result.Length - openFence);

            // BUG-6 safety: StripCodeBlocks MUST preserve length so that span offsets
            // found in the replaced text map correctly back to the original.
            System.Diagnostics.Debug.Assert(condition: result.Length == text.Length,
                message: $"StripCodeBlocks length mismatch: {result.Length} vs {text.Length}");
            return result;
        }

        // WHY: Real tool names are plain identifiers (memory, read_skill). Schema placeholders a model
        // quotes back — "<tool_name>", "tool name here" — must never reach execution.
        private static readonly Regex ToolNameShapeRegex = new(
            pattern: @"^[A-Za-z][A-Za-z0-9_\-.]*$",
            options: RegexOptions.Compiled);

        /// <summary>
        /// Validates that <paramref name="json"/> is a parseable JSON object with the exact tool-call
        /// shape: a top-level <c>"name"</c> string that looks like a tool identifier plus an
        /// <c>"arguments"</c> object (or <c>"arguments_json"</c> string). A cheap substring check runs
        /// first so plain prose never pays for a JSON parse.
        /// </summary>
        public static bool LooksLikeToolCallJson(string json)
        {
            if (string.IsNullOrWhiteSpace(value: json)) return false;

            // Accept both "arguments" and "arguments_json" (Qwen3.5 via LLMUnity emits the latter).
            if (!json.Contains(value: "\"name\"") ||
                (!json.Contains(value: "\"arguments\"") && !json.Contains(value: "\"arguments_json\"")))
                return false;

            // WHY: Substring hits alone treated schema examples quoted by the model as commands.
            // Require the exact parsed shape before a candidate is considered executable.
            try
            {
                JObject obj = JObject.Parse(json: json);
                JToken nameToken = obj[propertyName: "name"];
                JToken args = obj[propertyName: "arguments"] ?? obj[propertyName: "arguments_json"];
                return nameToken != null &&
                       nameToken.Type == JTokenType.String &&
                       ToolNameShapeRegex.IsMatch(input: nameToken.ToString().Trim()) &&
                       args != null &&
                       (args.Type == JTokenType.Object || args.Type == JTokenType.String);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when the span in <paramref name="text"/> is immediately wrapped in backticks or a
        /// matching quote pair — prose markers that indicate the JSON is quoted as an example.
        /// </summary>
        private static bool IsCitedSpan(string text, int start, int length)
        {
            char prev = start > 0 ? text[index: start - 1] : '\0';
            int end = start + length;
            char next = end < text.Length ? text[index: end] : '\0';
            if (prev == '`') return true;

            return (prev == '"' || prev == '\'') && next == prev;
        }

        /// <summary>
        /// Walks <paramref name="text"/> and returns the spans of every balanced top-level
        /// <c>{...}</c> object that passes the textual heuristic. Brace counting respects
        /// strings and escapes, so JSON values containing <c>{</c> or <c>"</c> are handled.
        /// </summary>
        public static List<(int Start, int Length)> FindBalancedToolCallSpans(string text)
        {
            List<(int Start, int Length)> spans = new();
            if (string.IsNullOrEmpty(value: text)) return spans;

            int i = 0;
            while (i < text.Length)
            {
                int braceStart = text.IndexOf(value: '{', startIndex: i);
                if (braceStart < 0) break;

                int depth = 0;
                bool inString = false;
                bool escaped = false;
                int j = braceStart;

                for (; j < text.Length; j++)
                {
                    char c = text[index: j];
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }

                    if (c == '\\' && inString)
                    {
                        escaped = true;
                        continue;
                    }

                    if (c == '"')
                    {
                        inString = !inString;
                        continue;
                    }

                    if (inString) continue;

                    if (c == '{')
                    {
                        depth++;
                    }
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            string candidate = text.Substring(startIndex: braceStart, length: j - braceStart + 1);
                            if (LooksLikeToolCallJson(json: candidate))
                                spans.Add(item: (braceStart, j - braceStart + 1));

                            break;
                        }
                    }
                }

                i = depth == 0 && j < text.Length ? j + 1 : braceStart + 1;
            }

            return spans;
        }

        /// <summary>
        /// Fallback for local GGUF models (Qwen3.5 via LLMUnity) that output tool calls as
        /// function-call syntax instead of JSON, e.g.:
        /// <c>read_skill("Alchemy")</c> or <c>read_skill(Crafting)</c> or
        /// <c>call_skill_tool("get_recipes", "{\"item\":\"sword\"}")</c>
        /// <para>
        /// The only form with no evidence of its own: <c>read_skill("Alchemy")</c> and
        /// <c>print("Hello, world!")</c> are the same line of code, and a Python teacher hands the latter
        /// to the child as an entire answer. Such an answer used to become a call to a <c>print</c> tool:
        /// the model got "Unknown tool", the child got an empty bubble. That is why this branch works ONLY
        /// when a registry was supplied and only for a declared name; there is deliberately no stop-word
        /// list like print/input/len here - it would run out on the first new lesson.
        /// </para>
        /// </summary>
        private static readonly Regex FunctionCallHeadRegex = new(
            pattern: @"^([a-z_][a-z0-9_]*)\s*\(",
            options: RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static bool TryExtractFunctionCallSyntax(string text, IReadOnlyCollection<string> knownToolNames,
            out List<Match> matches, out string cleanedText)
        {
            matches = new List<Match>();
            cleanedText = text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(value: text) || knownToolNames == null) return false;

            // Only match if the ENTIRE trimmed text looks like a function call (not embedded in prose).
            string trimmed = text.Trim();
            System.Text.RegularExpressions.Match head = FunctionCallHeadRegex.Match(input: trimmed);
            if (!head.Success || !IsDeclaredTool(name: head.Groups[groupnum: 1].Value, knownToolNames: knownToolNames))
                return false;

            // WHY: The previous lazy (.*?) regex stopped at the FIRST ')', silently truncating
            // arguments that legitimately contain parentheses — lookup_item("Flame (Fire) Sword")
            // lost half its argument. Scan for the balanced closing paren, respecting quotes.
            int openParen = head.Length - 1;
            int closeParen = FindBalancedCloseParen(s: trimmed, openIndex: openParen);
            if (closeParen < 0 || closeParen + 1 < trimmed.Length * 0.8) return false;

            string funcName = head.Groups[groupnum: 1].Value;
            string rawArgs = trimmed.Substring(startIndex: openParen + 1, length: closeParen - openParen - 1).Trim();

            Dictionary<string, object> argsDict = new();
            if (!string.IsNullOrEmpty(value: rawArgs))
            {
                if (rawArgs.StartsWith(value: "{"))
                {
                    try
                    {
                        argsDict = JsonConvert.DeserializeObject<Dictionary<string, object>>(value: rawArgs)
                                   ?? new Dictionary<string, object>();
                    }
                    catch
                    {
                        argsDict[key: "input"] = rawArgs;
                    }
                }
                else
                {
                    string[] parts = SplitFunctionArgs(argsStr: rawArgs);
                    if (funcName == "call_skill_tool" && parts.Length >= 2)
                    {
                        argsDict[key: "tool_name"] = StripQuotes(s: parts[0]);
                        argsDict[key: "arguments_json"] = StripQuotes(s: parts[1]);
                    }
                    else if (funcName == "read_skill" && parts.Length >= 1)
                    {
                        argsDict[key: "skill_name"] = StripQuotes(s: parts[0]);
                    }
                    else if (!TryParseKeywordArguments(parts: parts, argsDict: argsDict))
                    {
                        // Generic positional: first arg as "input". The keyword branch above handles
                        // python-style calls — world_command(action='spawn', x=1) — which previously fell
                        // through to here and collapsed into {"input":"action='spawn'"}, failing the
                        // tool's required-argument validation (observed live in the game benchmark).
                        argsDict[key: "input"] = StripQuotes(s: parts[0]);
                    }
                }
            }

            string argsJson = JsonConvert.SerializeObject(value: argsDict);
            matches.Add(item: new Match(name: funcName, argumentsJson: argsJson, start: 0, length: text.Length));
            cleanedText = string.Empty;
            return true;
        }

        /// <summary>
        /// Parses python-style keyword arguments — <c>action='spawn', targetName="Goal", x=1, solid=true</c> —
        /// into typed values (quoted → string, true/false → bool, numeric → long/double, <c>{...}</c>/<c>[...]</c>
        /// → parsed JSON, anything else → raw string). ALL parts must be <c>ident=value</c> pairs or the
        /// method leaves <paramref name="argsDict"/> untouched and returns false, so positional calls keep
        /// their legacy handling.
        /// </summary>
        private static readonly Regex KeywordArgRegex = new(
            pattern: @"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$",
            options: RegexOptions.Compiled | RegexOptions.Singleline);

        private static bool TryParseKeywordArguments(string[] parts, Dictionary<string, object> argsDict)
        {
            if (parts == null || parts.Length == 0) return false;

            Dictionary<string, object> parsed = new();
            foreach (string part in parts)
            {
                System.Text.RegularExpressions.Match m = KeywordArgRegex.Match(input: part ?? "");
                if (!m.Success) return false;

                parsed[key: m.Groups[groupnum: 1].Value] = ParseKeywordValue(raw: m.Groups[groupnum: 2].Value.Trim());
            }

            foreach (KeyValuePair<string, object> kv in parsed) argsDict[key: kv.Key] = kv.Value;

            return true;
        }

        private static object ParseKeywordValue(string raw)
        {
            if (string.IsNullOrEmpty(value: raw)) return "";

            if (raw.Length >= 2 &&
                ((raw[index: 0] == '"' && raw[index: raw.Length - 1] == '"') ||
                 (raw[index: 0] == '\'' && raw[index: raw.Length - 1] == '\'')))
                return raw.Substring(startIndex: 1, length: raw.Length - 2);

            if (string.Equals(a: raw, b: "true", comparisonType: StringComparison.OrdinalIgnoreCase)) return true;

            if (string.Equals(a: raw, b: "false", comparisonType: StringComparison.OrdinalIgnoreCase)) return false;

            if (string.Equals(a: raw, b: "null", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: raw, b: "none", comparisonType: StringComparison.OrdinalIgnoreCase))
                return null;

            if (long.TryParse(s: raw, style: System.Globalization.NumberStyles.Integer,
                    provider: System.Globalization.CultureInfo.InvariantCulture, result: out long l))
                return l;

            if (double.TryParse(s: raw, style: System.Globalization.NumberStyles.Float,
                    provider: System.Globalization.CultureInfo.InvariantCulture, result: out double d))
                return d;

            if (raw[index: 0] == '{' || raw[index: 0] == '[')
                try
                {
                    return JsonConvert.DeserializeObject<object>(value: raw);
                }
                catch
                {
                    // fall through: keep the raw text
                }

            return raw;
        }

        private static string StripQuotes(string s)
        {
            if (string.IsNullOrEmpty(value: s)) return s;

            s = s.Trim();
            if (s.Length >= 2 &&
                ((s[index: 0] == '"' && s[index: s.Length - 1] == '"') ||
                 (s[index: 0] == '\'' && s[index: s.Length - 1] == '\'')))
                return s.Substring(startIndex: 1, length: s.Length - 2);

            return s;
        }

        /// <summary>
        /// Returns the index of the parenthesis that balances <paramref name="openIndex"/>, or
        /// <c>-1</c> when unbalanced. Parentheses inside single/double-quoted strings are ignored,
        /// matching the quote handling of <see cref="SplitFunctionArgs"/>.
        /// </summary>
        private static int FindBalancedCloseParen(string s, int openIndex)
        {
            int depth = 0;
            bool inQuote = false;
            char quoteChar = '"';
            for (int i = openIndex; i < s.Length; i++)
            {
                char c = s[index: i];
                if (inQuote)
                {
                    if (c == quoteChar && s[index: i - 1] != '\\') inQuote = false;

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    inQuote = true;
                    quoteChar = c;
                }
                else if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }

            return -1;
        }

        private static string[] SplitFunctionArgs(string argsStr)
        {
            List<string> parts = new();
            int depth = 0;
            bool inQuote = false;
            char quoteChar = '"';
            StringBuilder current = new();

            for (int i = 0; i < argsStr.Length; i++)
            {
                char c = argsStr[index: i];
                if (inQuote)
                {
                    current.Append(value: c);
                    if (c == quoteChar && (i == 0 || argsStr[index: i - 1] != '\\')) inQuote = false;
                }
                else if (c == '"' || c == '\'')
                {
                    inQuote = true;
                    quoteChar = c;
                    current.Append(value: c);
                }
                else if (c == '{')
                {
                    depth++;
                    current.Append(value: c);
                }
                else if (c == '}')
                {
                    depth--;
                    current.Append(value: c);
                }
                else if (c == ',' && depth == 0)
                {
                    parts.Add(item: current.ToString().Trim());
                    current.Clear();
                }
                else
                {
                    current.Append(value: c);
                }
            }

            if (current.Length > 0) parts.Add(item: current.ToString().Trim());

            return parts.ToArray();
        }
    }
}
