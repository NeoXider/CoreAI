using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.CodeEditing
{
    public sealed class PythonSyntaxHighlighter : ISyntaxHighlighter
    {
        private readonly CodeSyntaxPalette Palette;

        public PythonSyntaxHighlighter() : this(palette: CodeSyntaxPalette.Load(language: "python"))
        {
        }

        public PythonSyntaxHighlighter(CodeSyntaxPalette palette)
        {
            Palette = palette ?? CodeSyntaxPalette.Load(language: "python");
        }

        private static readonly HashSet<string> Keywords = new(comparer: StringComparer.Ordinal)
        {
            "and",
            "as",
            "assert",
            "async",
            "await",
            "break",
            "class",
            "continue",
            "def",
            "del",
            "elif",
            "else",
            "except",
            "finally",
            "for",
            "from",
            "global",
            "if",
            "import",
            "in",
            "is",
            "lambda",
            "nonlocal",
            "not",
            "or",
            "pass",
            "raise",
            "return",
            "try",
            "while",
            "with",
            "yield"
        };

        private static readonly HashSet<string> Constants = new(comparer: StringComparer.Ordinal)
            { "True", "False", "None" };

        private static readonly HashSet<string> Builtins = new(comparer: StringComparer.Ordinal)
        {
            "abs",
            "all",
            "any",
            "bin",
            "bool",
            "bytes",
            "chr",
            "dict",
            "dir",
            "divmod",
            "enumerate",
            "filter",
            "float",
            "format",
            "frozenset",
            "hex",
            "id",
            "input",
            "int",
            "isinstance",
            "iter",
            "len",
            "list",
            "map",
            "max",
            "min",
            "next",
            "object",
            "oct",
            "open",
            "ord",
            "pow",
            "print",
            "range",
            "repr",
            "reversed",
            "round",
            "set",
            "slice",
            "sorted",
            "str",
            "sum",
            "super",
            "tuple",
            "type",
            "zip"
        };

        public string[] Highlight(string[] dedentedLines)
        {
            string[] result = new string[dedentedLines.Length];

            string activeTriple = null;
            for (int i = 0; i < dedentedLines.Length; i++)
                result[i] = HighlightLine(code: dedentedLines[i], activeTriple: ref activeTriple);

            return result;
        }

        private string HighlightLine(string code, ref string activeTriple)
        {
            StringBuilder builder = new();
            int i = 0;

            if (activeTriple != null)
            {
                int close = code.IndexOf(value: activeTriple, comparisonType: StringComparison.Ordinal);
                if (close < 0)
                {
                    SyntaxHighlightText.AppendColored(builder: builder, text: code, color: Palette.String);
                    return builder.ToString();
                }

                int end = close + activeTriple.Length;
                SyntaxHighlightText.AppendColored(builder: builder, text: code[..end], color: Palette.String);
                activeTriple = null;
                i = end;
            }

            string prevToken = string.Empty;

            for (; i < code.Length;)
            {
                if (code[index: i] == '#')
                {
                    SyntaxHighlightText.AppendColored(builder: builder, text: code[i..], color: Palette.Comment);
                    break;
                }

                if (IsStringStart(code: code, index: i))
                {
                    int start = i;
                    int quoteIndex = GetStringQuoteIndex(code: code, index: i);
                    bool tripleQuoted = IsTripleQuoted(code: code, index: quoteIndex);
                    char quote = code[index: quoteIndex];
                    i = quoteIndex + (tripleQuoted ? 3 : 1);

                    bool closed = false;
                    while (i < code.Length)
                    {
                        if (!tripleQuoted && code[index: i] == '\\' && i + 1 < code.Length)
                        {
                            i += 2;
                            continue;
                        }

                        if (tripleQuoted)
                        {
                            if (i + 2 < code.Length && code[index: i] == quote && code[index: i + 1] == quote &&
                                code[index: i + 2] == quote)
                            {
                                i += 3;
                                closed = true;
                                break;
                            }
                        }
                        else if (code[index: i] == quote)
                        {
                            i++;
                            closed = true;
                            break;
                        }

                        i++;
                    }

                    SyntaxHighlightText.AppendColored(builder: builder, text: code[start..i], color: Palette.String);

                    if (tripleQuoted && !closed) activeTriple = new string(c: quote, count: 3);

                    continue;
                }

                if (char.IsDigit(c: code[index: i]))
                {
                    int start = i++;
                    while (i < code.Length && (char.IsLetterOrDigit(c: code[index: i]) || code[index: i] == '.' ||
                                               code[index: i] == '_')) i++;

                    SyntaxHighlightText.AppendColored(builder: builder, text: code[start..i], color: Palette.Number);
                    continue;
                }

                if (char.IsLetter(c: code[index: i]) || code[index: i] == '_')
                {
                    int start = i++;
                    while (i < code.Length && (char.IsLetterOrDigit(c: code[index: i]) || code[index: i] == '_')) i++;

                    string token = code[start..i];

                    if (Keywords.Contains(item: token) || Constants.Contains(item: token))
                    {
                        SyntaxHighlightText.AppendColored(builder: builder, text: token, color: Palette.Keyword);
                        prevToken = token;
                        continue;
                    }

                    if (token == "self" || token == "cls")
                    {
                        SyntaxHighlightText.AppendColored(builder: builder, text: token, color: Palette.Variable);
                        prevToken = token;
                        continue;
                    }

                    if (prevToken == "class")
                    {
                        SyntaxHighlightText.AppendColored(builder: builder, text: token, color: Palette.Type);
                        prevToken = token;
                        continue;
                    }

                    if (prevToken == "def")
                    {
                        SyntaxHighlightText.AppendColored(builder: builder, text: token, color: Palette.Function);
                        prevToken = token;
                        continue;
                    }

                    int lookahead = i;
                    while (lookahead < code.Length && char.IsWhiteSpace(c: code[index: lookahead]) &&
                           code[index: lookahead] != '\n')
                        lookahead++;

                    bool isCall = lookahead < code.Length && code[index: lookahead] == '(';

                    if (Builtins.Contains(item: token) || isCall)
                    {
                        SyntaxHighlightText.AppendColored(builder: builder, text: token, color: Palette.Function);
                        prevToken = token;
                        continue;
                    }

                    builder.Append(value: SyntaxHighlightText.Escape(text: token));
                    prevToken = token;
                    continue;
                }

                if (code[index: i] is '(' or ')' or '[' or ']' or '{' or '}')
                {
                    SyntaxHighlightText.AppendColored(builder: builder, text: code[index: i].ToString(),
                        color: Palette.Bracket);
                    i++;
                    continue;
                }

                builder.Append(value: SyntaxHighlightText.Escape(text: code[index: i].ToString()));
                i++;
            }

            return builder.ToString();
        }

        private static bool IsStringStart(string code, int index)
        {
            return GetStringQuoteIndex(code: code, index: index) >= 0;
        }

        private static int GetStringQuoteIndex(string code, int index)
        {
            if (index >= code.Length) return -1;

            char current = code[index: index];
            if (current == '"' || current == '\'') return index;

            if (!IsStringPrefix(symbol: current) || index + 1 >= code.Length) return -1;

            char next = code[index: index + 1];
            if (next == '"' || next == '\'') return index + 1;

            if (IsStringPrefix(symbol: next) && index + 2 < code.Length &&
                (code[index: index + 2] == '"' || code[index: index + 2] == '\''))
                return index + 2;

            return -1;
        }

        private static bool IsStringPrefix(char symbol)
        {
            return symbol == 'r' || symbol == 'R' ||
                   symbol == 'f' || symbol == 'F' ||
                   symbol == 'b' || symbol == 'B' ||
                   symbol == 'u' || symbol == 'U';
        }

        private static bool IsTripleQuoted(string code, int index)
        {
            char quote = code[index: index];
            return index + 2 < code.Length && code[index: index + 1] == quote && code[index: index + 2] == quote;
        }
    }
}
