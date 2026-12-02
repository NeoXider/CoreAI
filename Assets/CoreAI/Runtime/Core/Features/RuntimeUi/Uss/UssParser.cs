using System;
using System.Collections.Generic;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// A forgiving parser for the supported USS subset. It never throws: a broken rule is reported with
    /// its line and skipped, and parsing resumes at the next rule.
    /// </summary>
    public static class UssParser
    {
        /// <summary>Parses a style sheet.</summary>
        public static UssStyleSheet Parse(string text, RuntimeUiParseLimits limits = null)
        {
            RuntimeUiParseLimits effective = limits ?? RuntimeUiParseLimits.Default;
            RuntimeUiDiagnosticList diagnostics = new(capacity: effective.MaxDiagnostics);
            string source = text ?? string.Empty;
            if (source.Length > effective.MaxTextLength)
            {
                diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssLimitExceeded,
                    severity: RuntimeUiDiagnosticSeverity.Error,
                    source: RuntimeUiSource.Uss, line: 1, column: 1,
                    message: "the style sheet is " + source.Length + " characters; the limit is " +
                             effective.MaxTextLength);
                return new UssStyleSheet(rules: Array.Empty<UssRule>(), diagnostics: diagnostics.ToArray());
            }

            RuntimeUiLineMap lines = new(text: source);
            string clean = StripComments(text: source, lines: lines, diagnostics: diagnostics,
                source: RuntimeUiSource.Uss);
            List<UssRule> rules = new();
            int pos = 0;
            bool limitReported = false;
            while (pos < clean.Length)
            {
                pos = SkipWhitespace(text: clean, pos: pos);
                if (pos >= clean.Length) break;

                char c = clean[index: pos];
                if (c == '@')
                {
                    pos = SkipAtRule(text: clean, pos: pos, lines: lines, diagnostics: diagnostics);
                    continue;
                }

                if (c == '}')
                {
                    lines.Locate(offset: pos, line: out int strayLine, column: out int strayColumn);
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        source: RuntimeUiSource.Uss, line: strayLine, column: strayColumn, message: "unexpected '}'");
                    pos++;
                    continue;
                }

                int selectorStart = pos;
                int brace = FindTopLevel(text: clean, pos: pos, target: '{', stoppedAt: out char stoppedAt);
                if (brace < 0)
                {
                    lines.Locate(offset: selectorStart, line: out int line, column: out int column);
                    string what = stoppedAt == '\0' ? "the end of the text" : "'" + stoppedAt + "'";
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        source: RuntimeUiSource.Uss, line: line, column: column,
                        message: "expected '{' after the selector, found " + what);
                    int skip = FindTopLevel(text: clean, pos: pos, target: ';', stoppedAt: out _);
                    int stray = clean.IndexOf(value: '}', startIndex: pos);
                    int next = skip >= 0 ? skip : stray;
                    if (stray >= 0 && (next < 0 || stray < next)) next = stray;

                    pos = next < 0 ? clean.Length : next + 1;
                    continue;
                }

                int close = FindBlockEnd(text: clean, openBrace: brace, nested: out bool nested);
                lines.Locate(offset: selectorStart, line: out int ruleLine, column: out int ruleColumn);
                if (nested)
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        source: RuntimeUiSource.Uss, line: ruleLine, column: ruleColumn,
                        message: "nested rules are not supported in USS; the nested block was skipped");

                if (close < 0)
                {
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        source: RuntimeUiSource.Uss, line: ruleLine, column: ruleColumn,
                        message: "the rule's '{' is never closed");
                    close = clean.Length;
                }

                if (rules.Count >= effective.MaxRules)
                {
                    if (!limitReported)
                    {
                        diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssLimitExceeded,
                            severity: RuntimeUiDiagnosticSeverity.Error,
                            source: RuntimeUiSource.Uss, line: ruleLine, column: ruleColumn,
                            message: "more than " + effective.MaxRules + " rules; the rest of the sheet was skipped");
                        limitReported = true;
                    }

                    pos = close + 1;
                    continue;
                }

                UssComplexSelector[] selectors = ParseSelectorGroup(text: clean, start: selectorStart, end: brace,
                    lines: lines, diagnostics: diagnostics);
                List<UssDeclaration> declarations = new();
                ParseDeclarations(text: clean, start: brace + 1, end: Math.Min(val1: close, val2: clean.Length),
                    lines: lines, lineOffset: 0,
                    source: RuntimeUiSource.Uss, diagnostics: diagnostics, output: declarations,
                    skipNestedBlocks: nested);
                if (selectors.Length > 0)
                    rules.Add(item: new UssRule(selectors: selectors, declarations: declarations.ToArray(),
                        line: ruleLine, order: rules.Count));

                pos = close + 1;
            }

            return new UssStyleSheet(rules: rules.ToArray(), diagnostics: diagnostics.ToArray());
        }

        /// <summary>
        /// Parses a declaration list such as a UXML <c>style</c> attribute (<c>width: 10px; color: red</c>).
        /// </summary>
        /// <param name="text">Declarations.</param>
        /// <param name="baseLine">Line of the text in its document; reports add the line offset inside it.</param>
        /// <param name="source">Source reported for the declarations.</param>
        /// <param name="diagnostics">Report sink.</param>
        public static UssDeclaration[] ParseInlineDeclarations(
            string text,
            int baseLine,
            RuntimeUiSource source,
            RuntimeUiDiagnosticList diagnostics)
        {
            string value = text ?? string.Empty;
            if (value.Trim().Length == 0) return Array.Empty<UssDeclaration>();

            RuntimeUiLineMap lines = new(text: value);
            string clean = StripComments(text: value, lines: lines, diagnostics: diagnostics, source: source);
            List<UssDeclaration> declarations = new();
            ParseDeclarations(text: clean, start: 0, end: clean.Length, lines: lines,
                lineOffset: Math.Max(val1: 0, val2: baseLine - 1), source: source, diagnostics: diagnostics,
                output: declarations, skipNestedBlocks: false);
            return declarations.ToArray();
        }

        private static UssComplexSelector[] ParseSelectorGroup(string text, int start, int end, RuntimeUiLineMap lines,
            RuntimeUiDiagnosticList diagnostics)
        {
            List<UssComplexSelector> selectors = new();
            int itemStart = start;
            for (int i = start; i <= end; i++)
            {
                if (i < end && text[index: i] != ',') continue;

                string item = text.Substring(startIndex: itemStart, length: i - itemStart);
                int offset = itemStart + (item.Length - item.TrimStart().Length);
                lines.Locate(offset: offset, line: out int line, column: out int column);
                if (item.Trim().Length == 0)
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        source: RuntimeUiSource.Uss, line: line, column: column,
                        message: "an empty selector in a selector list");
                else if (UssComplexSelector.TryParse(text: item, line: line, column: column,
                             selector: out UssComplexSelector selector,
                             error: out string error))
                    selectors.Add(item: selector);
                else
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssUnsupportedSelector,
                        severity: RuntimeUiDiagnosticSeverity.Warning,
                        source: RuntimeUiSource.Uss, line: line, column: column,
                        message: "'" + item.Trim() + "' was dropped: " + error);

                itemStart = i + 1;
            }

            return selectors.ToArray();
        }

        private static void ParseDeclarations(
            string text,
            int start,
            int end,
            RuntimeUiLineMap lines,
            int lineOffset,
            RuntimeUiSource source,
            RuntimeUiDiagnosticList diagnostics,
            List<UssDeclaration> output,
            bool skipNestedBlocks)
        {
            int segmentStart = start;
            int depth = 0;
            int braceDepth = 0;
            char quote = '\0';
            for (int i = start; i <= end; i++)
            {
                bool atEnd = i >= end;
                char c = atEnd ? ';' : text[index: i];
                if (!atEnd)
                {
                    if (quote != '\0')
                    {
                        if (c == quote) quote = '\0';

                        continue;
                    }

                    if (c == '"' || c == '\'')
                    {
                        quote = c;
                        continue;
                    }

                    if (c == '(')
                    {
                        depth++;
                        continue;
                    }

                    if (c == ')')
                    {
                        depth = depth > 0 ? depth - 1 : 0;
                        continue;
                    }

                    if (c == '{')
                    {
                        braceDepth++;
                        continue;
                    }

                    if (c == '}')
                    {
                        braceDepth = braceDepth > 0 ? braceDepth - 1 : 0;
                        if (braceDepth == 0 && skipNestedBlocks) segmentStart = i + 1;

                        continue;
                    }
                }

                if (c != ';' || depth != 0 || braceDepth != 0) continue;

                AddDeclaration(text: text, start: segmentStart, end: i, lines: lines, lineOffset: lineOffset,
                    source: source, diagnostics: diagnostics, output: output);
                segmentStart = i + 1;
            }
        }

        private static void AddDeclaration(string text, int start, int end, RuntimeUiLineMap lines, int lineOffset,
            RuntimeUiSource source, RuntimeUiDiagnosticList diagnostics, List<UssDeclaration> output)
        {
            string segment = text.Substring(startIndex: start, length: end - start);
            if (segment.Trim().Length == 0) return;

            int offset = start + (segment.Length - segment.TrimStart().Length);
            lines.Locate(offset: offset, line: out int line, column: out int column);
            line += lineOffset;
            int colon = segment.IndexOf(value: ':');
            if (colon < 0)
            {
                diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax, severity: RuntimeUiDiagnosticSeverity.Error,
                    source: source, line: line,
                    column: column, message: "expected 'property: value' but found '" + segment.Trim() + "'");
                return;
            }

            string name = segment.Substring(startIndex: 0, length: colon).Trim();
            string value = segment.Substring(startIndex: colon + 1).Trim();
            int important = value.LastIndexOf(value: "!important", comparisonType: StringComparison.OrdinalIgnoreCase);
            if (important >= 0 && value.Substring(startIndex: important).Trim().Length == "!important".Length)
            {
                diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssUnsupportedImportant,
                    severity: RuntimeUiDiagnosticSeverity.Warning,
                    source: source, line: line, column: column,
                    message: "'!important' does not exist in USS; '" + name + "' is applied without it");
                value = value.Substring(startIndex: 0, length: important).Trim();
            }

            UssDeclaration declaration = UssDeclaration.Create(property: name, value: value, line: line, column: column,
                source: source, diagnostics: diagnostics);
            if (declaration != null) output.Add(item: declaration);
        }

        private static int SkipAtRule(string text, int pos, RuntimeUiLineMap lines, RuntimeUiDiagnosticList diagnostics)
        {
            lines.Locate(offset: pos, line: out int line, column: out int column);
            int nameEnd = pos + 1;
            while (nameEnd < text.Length &&
                   (char.IsLetterOrDigit(c: text[index: nameEnd]) || text[index: nameEnd] == '-')) nameEnd++;

            string name = text.Substring(startIndex: pos, length: nameEnd - pos);
            diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssUnsupportedAtRule,
                severity: RuntimeUiDiagnosticSeverity.Warning,
                source: RuntimeUiSource.Uss, line: line, column: column,
                message: "the at-rule '" + name + "' is not supported and was skipped" +
                         (name == "@import" ? "; pass each style sheet's text to the host instead" : string.Empty));
            int semicolon = FindTopLevel(text: text, pos: nameEnd, target: ';', stoppedAt: out _);
            int brace = FindTopLevel(text: text, pos: nameEnd, target: '{', stoppedAt: out _);
            if (brace >= 0 && (semicolon < 0 || brace < semicolon))
            {
                int close = FindBlockEnd(text: text, openBrace: brace, nested: out _);
                return close < 0 ? text.Length : close + 1;
            }

            return semicolon < 0 ? text.Length : semicolon + 1;
        }

        private static int SkipWhitespace(string text, int pos)
        {
            while (pos < text.Length && char.IsWhiteSpace(c: text[index: pos])) pos++;

            return pos;
        }

        /// <summary>Finds <paramref name="target"/> outside strings and parentheses; stops at a brace or semicolon.</summary>
        private static int FindTopLevel(string text, int pos, char target, out char stoppedAt)
        {
            stoppedAt = '\0';
            int depth = 0;
            char quote = '\0';
            for (int i = pos; i < text.Length; i++)
            {
                char c = text[index: i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                    continue;
                }

                if (c == '(')
                {
                    depth++;
                    continue;
                }

                if (c == ')')
                {
                    depth = depth > 0 ? depth - 1 : 0;
                    continue;
                }

                if (depth > 0) continue;

                if (c == target) return i;

                if (c == '{' || c == '}' || c == ';')
                {
                    stoppedAt = c;
                    return -1;
                }
            }

            return -1;
        }

        private static int FindBlockEnd(string text, int openBrace, out bool nested)
        {
            nested = false;
            int depth = 0;
            char quote = '\0';
            for (int i = openBrace; i < text.Length; i++)
            {
                char c = text[index: i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                }
                else if (c == '{')
                {
                    depth++;
                    if (depth > 1) nested = true;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }

            return -1;
        }

        private static string StripComments(string text, RuntimeUiLineMap lines, RuntimeUiDiagnosticList diagnostics,
            RuntimeUiSource source)
        {
            int open = text.IndexOf(value: "/*", comparisonType: StringComparison.Ordinal);
            if (open < 0) return text;

            char[] chars = text.ToCharArray();
            while (open >= 0)
            {
                int close = text.IndexOf(value: "*/", startIndex: open + 2, comparisonType: StringComparison.Ordinal);
                int end = close < 0 ? text.Length : close + 2;
                if (close < 0)
                {
                    lines.Locate(offset: open, line: out int line, column: out int column);
                    diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssSyntax,
                        severity: RuntimeUiDiagnosticSeverity.Error, source: source, line: line,
                        column: column, message: "a comment is never closed");
                }

                for (int i = open; i < end; i++)
                    if (chars[i] != '\n')
                        chars[i] = ' ';

                open = close < 0
                    ? -1
                    : text.IndexOf(value: "/*", startIndex: end, comparisonType: StringComparison.Ordinal);
            }

            return new string(value: chars);
        }
    }
}
