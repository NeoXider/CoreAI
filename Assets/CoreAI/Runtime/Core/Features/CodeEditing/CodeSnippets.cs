using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.CodeEditing
{
    /// <summary>
    /// A snippet: typing <see cref="Prefix"/> offers <see cref="Body"/>. The body may hold placeholders
    /// <c>${1:name}</c>, <c>$1</c> and a final caret <c>$0</c>; a tab or a newline in the body follows the line's
    /// indentation. Accepting puts the caret on the first placeholder and selects its text.
    /// </summary>
    public sealed class CodeSnippet
    {
        public CodeSnippet(string prefix, string body, string description = null, string preview = null)
        {
            if (string.IsNullOrWhiteSpace(value: prefix))
                throw new ArgumentException(message: "A snippet prefix is required.", paramName: nameof(prefix));
            if (string.IsNullOrEmpty(value: body))
                throw new ArgumentException(message: "A snippet body is required.", paramName: nameof(body));
            Prefix = prefix;
            Body = body;
            Description = description ?? "";
            Preview = string.IsNullOrEmpty(value: preview) ? CodeSnippetExpansion.Preview(body: body) : preview;
        }

        public string Prefix { get; }
        public string Body { get; }
        public string Description { get; }

        /// <summary>One-line preview shown as the row's detail.</summary>
        public string Preview { get; }
    }

    /// <summary>
    /// A replaceable, runtime-editable list of snippets. Editors read it on each request, so an added or removed
    /// snippet shows from the next keystroke.
    /// </summary>
    public sealed class CodeSnippetTable
    {
        private readonly List<CodeSnippet> _snippets = new();

        public CodeSnippetTable(IEnumerable<CodeSnippet> snippets = null)
        {
            if (snippets != null)
                foreach (CodeSnippet snippet in snippets)
                    Add(snippet: snippet);
        }

        public IReadOnlyList<CodeSnippet> Snippets => _snippets;

        /// <summary>Adds a snippet or replaces the one with the same prefix.</summary>
        public void Add(CodeSnippet snippet)
        {
            if (snippet == null) throw new ArgumentNullException(paramName: nameof(snippet));
            Remove(prefix: snippet.Prefix);
            _snippets.Add(item: snippet);
        }

        public bool Remove(string prefix)
        {
            for (int index = 0; index < _snippets.Count; index++)
                if (string.Equals(a: _snippets[index: index].Prefix, b: prefix, comparisonType: StringComparison.Ordinal))
                {
                    _snippets.RemoveAt(index: index);
                    return true;
                }

            return false;
        }

        public void Clear()
        {
            _snippets.Clear();
        }
    }

    /// <summary>Turns a snippet body into inserted text and the caret range of its first placeholder.</summary>
    public static class CodeSnippetExpansion
    {
        /// <summary>
        /// Expands <paramref name="body"/> for a line indented by <paramref name="indent"/>: placeholders become their
        /// default text, tabs become <see cref="CodeEditorTextUtility.IndentUnit"/>, newlines repeat the indent.
        /// </summary>
        public static string Expand(string body, string indent, out int caretOffset, out int selectionLength)
        {
            body ??= "";
            indent ??= "";
            StringBuilder output = new(capacity: body.Length + 16);
            int bestOrder = int.MaxValue;
            caretOffset = -1;
            selectionLength = 0;
            int finalCaret = -1;
            for (int index = 0; index < body.Length; index++)
            {
                char character = body[index: index];
                if (character == '\\' && index + 1 < body.Length && body[index: index + 1] == '$')
                {
                    output.Append(value: '$');
                    index++;
                    continue;
                }

                if (character == '\t')
                {
                    output.Append(value: CodeEditorTextUtility.IndentUnit);
                    continue;
                }

                if (character == '\n')
                {
                    output.Append(value: '\n').Append(value: indent);
                    continue;
                }

                if (character != '$' || index + 1 >= body.Length)
                {
                    output.Append(value: character);
                    continue;
                }

                if (TryReadPlaceholder(body: body, start: index, end: out int end, order: out int order,
                        text: out string text))
                {
                    int at = output.Length;
                    output.Append(value: text);
                    if (order == 0)
                    {
                        finalCaret = at;
                    }
                    else if (order < bestOrder)
                    {
                        bestOrder = order;
                        caretOffset = at;
                        selectionLength = text.Length;
                    }

                    index = end;
                    continue;
                }

                output.Append(value: character);
            }

            if (caretOffset < 0 && finalCaret >= 0)
            {
                caretOffset = finalCaret;
                selectionLength = 0;
            }

            return output.ToString();
        }

        /// <summary>The body on one line with placeholders as their text, newlines as spaces and bodies as "...".</summary>
        public static string Preview(string body)
        {
            string expanded = Expand(body: body, indent: "", caretOffset: out _, selectionLength: out _);
            StringBuilder preview = new(capacity: expanded.Length);
            bool space = false;
            foreach (char character in expanded)
            {
                if (char.IsWhiteSpace(c: character))
                {
                    space = preview.Length > 0;
                    continue;
                }

                if (space) preview.Append(value: ' ');
                space = false;
                preview.Append(value: character);
            }

            return preview.ToString();
        }

        private static bool TryReadPlaceholder(string body, int start, out int end, out int order, out string text)
        {
            end = start;
            order = 0;
            text = "";
            int index = start + 1;
            if (index < body.Length && char.IsDigit(c: body[index: index]))
            {
                while (index < body.Length && char.IsDigit(c: body[index: index]))
                    order = order * 10 + (body[index: index++] - '0');
                end = index - 1;
                return true;
            }

            if (index >= body.Length || body[index: index] != '{') return false;
            index++;
            int digits = index;
            while (index < body.Length && char.IsDigit(c: body[index: index]))
                order = order * 10 + (body[index: index++] - '0');
            if (index == digits || index >= body.Length) return false;
            if (body[index: index] == '}')
            {
                end = index;
                return true;
            }

            if (body[index: index] != ':') return false;
            int close = body.IndexOf(value: '}', startIndex: index + 1);
            if (close < 0) return false;
            text = body.Substring(startIndex: index + 1, length: close - index - 1);
            end = close;
            return true;
        }
    }
}
