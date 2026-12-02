using System;
using System.Collections.Generic;

namespace CoreAI.CodeEditing
{
    public enum LuaLexKind : byte
    {
        Whitespace,
        Identifier,
        Keyword,
        Number,
        String,
        LongString,
        Comment,
        Operator
    }

    /// <summary>One lexical token; <see cref="Start"/> is an index into the whole document.</summary>
    public readonly struct LuaLexToken
    {
        public LuaLexToken(LuaLexKind kind, int start, int length, bool closed = true, char quote = '\0')
        {
            Kind = kind;
            Start = start;
            Length = length;
            Closed = closed;
            Quote = quote;
        }

        public LuaLexKind Kind { get; }
        public int Start { get; }
        public int Length { get; }
        public int End => Start + Length;

        /// <summary>For strings and comments: false while the literal is still open at the token's end.</summary>
        public bool Closed { get; }

        /// <summary>The opening quote of a short string ('"', '\'' or '`'); '\0' otherwise.</summary>
        public char Quote { get; }

        public bool IsCode => Kind != LuaLexKind.String && Kind != LuaLexKind.LongString && Kind != LuaLexKind.Comment;
    }

    /// <summary>
    /// A line-at-a-time Lua/Luau lexer. The state carried between lines is the only thing a multi-line literal needs
    /// (a long string or comment with its level, or a short string continued by a backslash), so a document is
    /// re-lexed from any line whose start state is known. Never throws on unfinished source.
    /// </summary>
    public static class LuaCodeLexer
    {
        /// <summary>The state at the start of a document.</summary>
        public const int Normal = 0;

        private const int LongStringState = 1 << 16;
        private const int LongCommentState = 2 << 16;
        private const int ShortStringState = 3 << 16;

        private static readonly HashSet<string> KeywordSet = new(comparer: StringComparer.Ordinal)
        {
            "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if", "in", "local",
            "nil", "not", "or", "repeat", "return", "then", "true", "until", "while", "continue", "export", "type"
        };

        private static readonly string[] MultiCharOperators =
        {
            "...", "..=", "//=", "==", "~=", "<=", ">=", "::", "+=", "-=", "*=", "/=", "%=", "^=", "//", "..", "->"
        };

        /// <summary>Lua and Luau reserved words, including the soft keywords <c>continue</c>, <c>export</c> and <c>type</c>.</summary>
        public static IReadOnlyCollection<string> Keywords => KeywordSet;

        public static bool IsKeyword(string word)
        {
            return word != null && KeywordSet.Contains(item: word);
        }

        public static bool IsIdentifierStart(char character)
        {
            return char.IsLetter(c: character) || character == '_';
        }

        public static bool IsIdentifierPart(char character)
        {
            return char.IsLetterOrDigit(c: character) || character == '_';
        }

        /// <summary>True when <paramref name="state"/> continues a literal or comment from the previous line.</summary>
        public static bool IsInsideLiteral(int state)
        {
            return state != Normal;
        }

        /// <summary>
        /// Lexes <paramref name="text"/> from <paramref name="start"/> to <paramref name="end"/> (one line, or the part of
        /// one before the caret) starting in <paramref name="state"/>; appends the tokens and returns the state at
        /// <paramref name="end"/>.
        /// </summary>
        public static int LexLine(string text, int start, int end, int state, List<LuaLexToken> tokens)
        {
            text ??= "";
            end = Math.Min(val1: end, val2: text.Length);
            int position = Math.Max(val1: 0, val2: start);
            bool afterMember = false;
            return LexLineBatch(text: text, position: ref position, end: end, batchEnd: end,
                state: state, afterMember: ref afterMember, tokens: tokens);
        }

        internal static int LexLineBatch(string text, ref int position, int end, int batchEnd, int state,
            ref bool afterMember, List<LuaLexToken> tokens)
        {
            int kind = state & ~0xFFFF;
            int argument = state & 0xFFFF;
            if (kind == LongStringState || kind == LongCommentState)
            {
                int closer = FindLongClose(text: text, from: position, end: end, level: argument);
                LuaLexKind tokenKind = kind == LongStringState ? LuaLexKind.LongString : LuaLexKind.Comment;
                if (closer < 0)
                {
                    if (end > position)
                        tokens?.Add(item: new LuaLexToken(kind: tokenKind, start: position, length: end - position,
                            closed: false));
                    position = end;
                    return state;
                }

                tokens?.Add(item: new LuaLexToken(kind: tokenKind, start: position, length: closer - position));
                position = closer;
                state = Normal;
            }
            else if (kind == ShortStringState)
            {
                char quote = (char)argument;
                int stop = ScanShortStringBody(text: text, position: position, end: end, quote: quote,
                    closed: out bool closed, continues: out bool continues);
                if (stop > position)
                    tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.String, start: position, length: stop - position,
                        closed: closed, quote: quote));
                position = stop;
                if (!closed) return continues ? state : Normal;
                state = Normal;
            }

            while (position < batchEnd)
            {
                int tokenStart = position;
                char character = text[index: position];
                if (character == ' ' || character == '\t' || character == '\r' || character == '\n')
                {
                    while (position < end && (text[index: position] == ' ' || text[index: position] == '\t' ||
                                              text[index: position] == '\r' || text[index: position] == '\n'))
                        position++;
                    tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.Whitespace, start: tokenStart,
                        length: position - tokenStart));
                    continue;
                }

                if (character == '-' && position + 1 < end && text[index: position + 1] == '-')
                {
                    position += 2;
                    if (TryLongOpen(text: text, position: position, end: end, level: out int commentLevel))
                    {
                        int closer = FindLongClose(text: text, from: position + commentLevel + 2, end: end,
                            level: commentLevel);
                        if (closer < 0)
                        {
                            tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.Comment, start: tokenStart,
                                length: end - tokenStart, closed: false));
                            position = end;
                            return LongCommentState | commentLevel;
                        }

                        position = closer;
                    }
                    else
                    {
                        position = end;
                    }

                    tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.Comment, start: tokenStart,
                        length: position - tokenStart));
                    continue;
                }

                if (character == '"' || character == '\'' || character == '`')
                {
                    int stop = ScanShortStringBody(text: text, position: position + 1, end: end, quote: character,
                        closed: out bool closed, continues: out bool continues);
                    tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.String, start: tokenStart,
                        length: stop - tokenStart, closed: closed, quote: character));
                    position = stop;
                    if (!closed) return continues ? ShortStringState | character : Normal;
                    continue;
                }

                if (character == '[' && TryLongOpen(text: text, position: position, end: end, level: out int level))
                {
                    int closer = FindLongClose(text: text, from: position + level + 2, end: end, level: level);
                    if (closer < 0)
                    {
                        tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.LongString, start: tokenStart,
                            length: end - tokenStart, closed: false));
                        position = end;
                        return LongStringState | level;
                    }

                    tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.LongString, start: tokenStart,
                        length: closer - tokenStart));
                    position = closer;
                    continue;
                }

                if (char.IsDigit(c: character) ||
                    (character == '.' && position + 1 < end && char.IsDigit(c: text[index: position + 1])))
                {
                    position = ScanNumber(text: text, position: position, end: end);
                    tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.Number, start: tokenStart,
                        length: position - tokenStart));
                    continue;
                }

                if (IsIdentifierStart(character: character))
                {
                    while (position < end && IsIdentifierPart(character: text[index: position])) position++;
                    bool keyword = !afterMember &&
                                   IsKeywordAt(text: text, start: tokenStart, length: position - tokenStart) &&
                                   SoftKeywordApplies(text: text, start: tokenStart, wordEnd: position, end: end);
                    tokens?.Add(item: new LuaLexToken(kind: keyword ? LuaLexKind.Keyword : LuaLexKind.Identifier,
                        start: tokenStart, length: position - tokenStart));
                    afterMember = false;
                    continue;
                }

                position = ScanOperator(text: text, position: position, end: end);
                tokens?.Add(item: new LuaLexToken(kind: LuaLexKind.Operator, start: tokenStart,
                    length: position - tokenStart));
                afterMember = position - tokenStart == 1 && (character == '.' || character == ':');
            }

            return state;
        }

        /// <summary>Lexes a whole document from its start; convenient for small sources and tests.</summary>
        public static List<LuaLexToken> Lex(string text)
        {
            List<LuaLexToken> tokens = new();
            LexDocument(text: text ?? "", tokens: tokens, lineStarts: null);
            return tokens;
        }

        /// <summary>Lexes source into caller-owned buffers, recording line starts and continued literals when requested.</summary>
        internal static void LexDocument(string text, List<LuaLexToken> tokens, List<int> lineStarts)
        {
            tokens.Clear();
            lineStarts?.Clear();
            int state = Normal;
            int lineStart = 0;
            while (lineStart <= text.Length)
                lineStart = LexDocumentLine(text: text, start: lineStart, tokens: tokens, lineStarts: lineStarts,
                    state: ref state);
        }

        internal static int LexDocumentLine(string text, int start, List<LuaLexToken> tokens, List<int> lineStarts,
            ref int state)
        {
            lineStarts?.Add(item: start);
            int newline = text.IndexOf(value: '\n', startIndex: start);
            int end = newline < 0 ? text.Length : newline;
            state = LexLine(text: text, start: start, end: end, state: state, tokens: tokens);
            if (newline < 0) return text.Length + 1;
            if (lineStarts != null) tokens.Add(item: DocumentNewline(position: newline, state: state));
            return newline + 1;
        }

        internal static LuaLexToken DocumentNewline(int position, int state)
        {
            LuaLexKind kind = KindOfState(state: state);
            return new LuaLexToken(kind: kind, start: position, length: 1, closed: kind == LuaLexKind.Whitespace);
        }

        /// <summary>The token kind a literal continued past a line break has at that break.</summary>
        public static LuaLexKind KindOfState(int state)
        {
            int kind = state & ~0xFFFF;
            return kind == LongStringState ? LuaLexKind.LongString
                : kind == LongCommentState ? LuaLexKind.Comment
                : kind == ShortStringState ? LuaLexKind.String
                : LuaLexKind.Whitespace;
        }

        /// <summary>
        /// Luau's soft keywords are keywords only in their statement shape: <c>type Name =</c>, <c>export type</c> and a
        /// bare <c>continue</c>; elsewhere (<c>type(x)</c>, <c>t.type</c>, <c>continue = 1</c>) they are names.
        /// </summary>
        private static bool SoftKeywordApplies(string text, int start, int wordEnd, int end)
        {
            int length = wordEnd - start;
            bool type = length == 4 && string.CompareOrdinal(strA: text, indexA: start, strB: "type", indexB: 0, length: 4) == 0;
            bool export = length == 6 &&
                          string.CompareOrdinal(strA: text, indexA: start, strB: "export", indexB: 0, length: 6) == 0;
            bool next = length == 8 &&
                        string.CompareOrdinal(strA: text, indexA: start, strB: "continue", indexB: 0, length: 8) == 0;
            if (!type && !export && !next) return true;
            int cursor = wordEnd;
            while (cursor < end && (text[index: cursor] == ' ' || text[index: cursor] == '\t')) cursor++;
            if (type) return cursor < end && IsIdentifierStart(character: text[index: cursor]);
            if (export)
                return cursor + 4 <= end &&
                       string.CompareOrdinal(strA: text, indexA: cursor, strB: "type", indexB: 0, length: 4) == 0 &&
                       (cursor + 4 == end || !IsIdentifierPart(character: text[index: cursor + 4]));
            return cursor >= end || text[index: cursor] == ';' || IsIdentifierStart(character: text[index: cursor]) ||
                   (text[index: cursor] == '-' && cursor + 1 < end && text[index: cursor + 1] == '-');
        }

        private static readonly string[][] KeywordsByLength = BuildKeywordsByLength();

        private static string[][] BuildKeywordsByLength()
        {
            List<string>[] lists = new List<string>[9];
            foreach (string keyword in KeywordSet) (lists[keyword.Length] ??= new List<string>()).Add(item: keyword);
            string[][] result = new string[9][];
            for (int length = 0; length < result.Length; length++)
                result[length] = lists[length]?.ToArray() ?? Array.Empty<string>();
            return result;
        }

        private static bool IsKeywordAt(string text, int start, int length)
        {
            if (length < 2 || length > 8) return false;
            char first = text[index: start];
            if (first < 'a' || first > 'w') return false;
            foreach (string keyword in KeywordsByLength[length])
                if (keyword[index: 0] == first && string.CompareOrdinal(strA: text, indexA: start, strB: keyword,
                        indexB: 0, length: length) == 0)
                    return true;
            return false;
        }

        private static int ScanShortStringBody(string text, int position, int end, char quote, out bool closed,
            out bool continues)
        {
            closed = false;
            continues = false;
            while (position < end)
            {
                char character = text[index: position];
                if (character == '\\')
                {
                    if (position + 1 >= end)
                    {
                        continues = true;
                        return end;
                    }

                    if (text[index: position + 1] == 'z')
                    {
                        int after = position + 2;
                        while (after < end && char.IsWhiteSpace(c: text[index: after])) after++;
                        if (after >= end)
                        {
                            continues = true;
                            return end;
                        }

                        position = after;
                        continue;
                    }

                    position += 2;
                    continue;
                }

                position++;
                if (character == quote)
                {
                    closed = true;
                    return position;
                }
            }

            return end;
        }

        private static bool TryLongOpen(string text, int position, int end, out int level)
        {
            level = 0;
            if (position >= end || text[index: position] != '[') return false;
            int cursor = position + 1;
            while (cursor < end && text[index: cursor] == '=')
            {
                level++;
                cursor++;
            }

            return cursor < end && text[index: cursor] == '[';
        }

        /// <summary>Index just past the long-bracket closer of <paramref name="level"/>, or -1 before <paramref name="end"/>.</summary>
        private static int FindLongClose(string text, int from, int end, int level)
        {
            for (int index = Math.Max(val1: 0, val2: from); index < end; index++)
            {
                if (text[index: index] != ']') continue;
                int cursor = index + 1;
                int equals = 0;
                while (cursor < end && text[index: cursor] == '=')
                {
                    equals++;
                    cursor++;
                }

                if (equals == level && cursor < end && text[index: cursor] == ']') return cursor + 1;
            }

            return -1;
        }

        private static int ScanNumber(string text, int position, int end)
        {
            if (text[index: position] == '0' && position + 1 < end &&
                (text[index: position + 1] == 'x' || text[index: position + 1] == 'X'))
            {
                position += 2;
                while (position < end && (Uri.IsHexDigit(character: text[index: position]) ||
                                          text[index: position] == '_' || text[index: position] == '.'))
                    position++;
                if (position < end && (text[index: position] == 'p' || text[index: position] == 'P'))
                {
                    position++;
                    if (position < end && (text[index: position] == '+' || text[index: position] == '-')) position++;
                    while (position < end && char.IsDigit(c: text[index: position])) position++;
                }

                return position;
            }

            if (text[index: position] == '0' && position + 1 < end &&
                (text[index: position + 1] == 'b' || text[index: position + 1] == 'B'))
            {
                position += 2;
                while (position < end && (text[index: position] == '0' || text[index: position] == '1' ||
                                          text[index: position] == '_'))
                    position++;
                return position;
            }

            while (position < end && (char.IsDigit(c: text[index: position]) || text[index: position] == '_'))
                position++;
            if (position < end && text[index: position] == '.' &&
                !(position + 1 < end && text[index: position + 1] == '.'))
            {
                position++;
                while (position < end && (char.IsDigit(c: text[index: position]) || text[index: position] == '_'))
                    position++;
            }

            if (position < end && (text[index: position] == 'e' || text[index: position] == 'E'))
            {
                int save = position++;
                if (position < end && (text[index: position] == '+' || text[index: position] == '-')) position++;
                if (position < end && char.IsDigit(c: text[index: position]))
                    while (position < end && char.IsDigit(c: text[index: position]))
                        position++;
                else position = save;
            }

            return position;
        }

        private static int ScanOperator(string text, int position, int end)
        {
            char first = text[index: position];
            // WHY: most operators are one character; only these start a longer one.
            if (position + 1 >= end || "./=~<>:+-*%^".IndexOf(value: first) < 0) return position + 1;
            foreach (string op in MultiCharOperators)
                if (position + op.Length <= end && string.CompareOrdinal(strA: text, indexA: position, strB: op,
                        indexB: 0, length: op.Length) == 0)
                    return position + op.Length;
            return position + 1;
        }
    }
}
