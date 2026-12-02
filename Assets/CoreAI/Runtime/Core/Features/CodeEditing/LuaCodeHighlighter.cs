using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.CodeEditing
{
    /// <summary>Rich-text colours (hex RGB without '#') of the Lua highlighter; replace any of them at runtime.</summary>
    public sealed class LuaCodePalette
    {
        public string Keyword { get; set; } = "61AFEF";
        public string String { get; set; } = "98C379";
        public string Escape { get; set; } = "56B6C2";
        public string Comment { get; set; } = "8A929E";
        public string Number { get; set; } = "D19A66";
        public string Global { get; set; } = "56B6C2";
        public string Call { get; set; } = "E5C07B";
    }

    /// <summary>
    /// Incremental Lua highlighter and document index. Each line keeps its text, its start state, its markup and the
    /// identifiers and field accesses it contains, so a keystroke re-lexes the changed lines (and the lines after them
    /// only while their start state differs) instead of the whole document. One instance serves one editor.
    /// </summary>
    public sealed class LuaCodeHighlighter
    {
        private sealed class Line
        {
            public string Text;
            public int StartState;
            public int EndState;
            public string Markup;
            public string[] Words;
            public FieldAccess[] Fields;
        }

        /// <summary>A <c>receiver.name</c> or <c>receiver:name</c> seen in the document.</summary>
        public readonly struct FieldAccess
        {
            public FieldAccess(string receiver, string name, bool method)
            {
                Receiver = receiver;
                Name = name;
                Method = method;
            }

            public string Receiver { get; }
            public string Name { get; }
            public bool Method { get; }
        }

        private static readonly string[] NoWords = Array.Empty<string>();
        private static readonly FieldAccess[] NoFields = Array.Empty<FieldAccess>();
        private readonly List<LuaLexToken> _scratch = new();
        private readonly StringBuilder _markup = new();
        private const int DiffBlock = 256;
        private List<int> _lineStarts = new();
        private List<int> _nextStarts = new();
        private readonly Dictionary<string, int> _wordCounts = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, Dictionary<string, int>> _fieldCounts =
            new(comparer: StringComparer.Ordinal);

        private HashSet<string> _globals = new(comparer: StringComparer.Ordinal)
        {
            "game", "workspace", "script", "task", "shared", "_G", "Enum", "Instance"
        };

        private List<Line> _lines = new();
        private List<Line> _spareLines = new();
        private readonly Dictionary<int, (string Text, List<int> Columns)> _marks = new();
        private string[] _markupLines = { "" };
        private string _text;

        public LuaCodeHighlighter(LuaCodePalette palette = null)
        {
            Palette = palette ?? new LuaCodePalette();
        }

        /// <summary>Colours used from the next rebuilt line; call <see cref="Invalidate"/> to repaint everything.</summary>
        public LuaCodePalette Palette { get; set; }

        /// <summary>Lines lexed by the last <see cref="Update"/>; the incremental-work measure.</summary>
        public int LastRelexedLines { get; private set; }

        public int LineCount => _lines.Count;

        /// <summary>Global names coloured as globals (built-in libraries, datatypes, engine globals).</summary>
        public IReadOnlyCollection<string> Globals => _globals;

        /// <summary>Replaces the global-name set and repaints from the next update.</summary>
        public void SetGlobals(IEnumerable<string> names)
        {
            HashSet<string> next = new(comparer: StringComparer.Ordinal);
            if (names != null)
                foreach (string name in names)
                    if (!string.IsNullOrEmpty(value: name))
                        next.Add(item: name);
            _globals = next;
            Invalidate();
        }

        /// <summary>Drops the cache; the next update lexes every line.</summary>
        public void Invalidate()
        {
            _marks.Clear();
            _lines = new List<Line>();
            _text = null;
            _wordCounts.Clear();
            _fieldCounts.Clear();
        }

        /// <summary>
        /// Highlighted markup per line for <paramref name="text"/> (LF line breaks). The list is reused: it is valid
        /// until the next update.
        /// </summary>
        public IReadOnlyList<string> HighlightDocument(string text)
        {
            Update(text: text);
            return _markupLines;
        }

        /// <summary>Brings the cache to <paramref name="text"/>; unchanged text costs one comparison.</summary>
        public void Update(string text)
        {
            text ??= "";
            if (_text != null && string.Equals(a: _text, b: text, comparisonType: StringComparison.Ordinal))
            {
                LastRelexedLines = 0;
                return;
            }

            List<Line> old = _lines;
            int oldCount = old.Count;
            int prefix = 0;
            int firstSuffix = oldCount;
            int delta = 0;
            _nextStarts.Clear();
            if (_text == null || oldCount == 0 || _lineStarts.Count != oldCount)
            {
                _nextStarts.Add(item: 0);
                ScanLineStarts(text: text, from: 0, end: text.Length, starts: _nextStarts);
                oldCount = 0;
                firstSuffix = 0;
            }
            else
            {
                string previousText = _text;
                int common = CommonPrefix(a: previousText, b: text);
                int tail = CommonSuffix(a: previousText, b: text,
                    limit: Math.Min(val1: previousText.Length, val2: text.Length) - common);
                delta = text.Length - previousText.Length;
                while (prefix + 1 < oldCount && _lineStarts[index: prefix + 1] <= common) prefix++;
                while (firstSuffix - 1 > prefix && _lineStarts[index: firstSuffix - 1] - 1 >= previousText.Length - tail)
                    firstSuffix--;
                for (int index = 0; index <= prefix; index++) _nextStarts.Add(item: _lineStarts[index: index]);
                int suffixStart = firstSuffix < oldCount ? _lineStarts[index: firstSuffix] + delta : text.Length + 1;
                ScanLineStarts(text: text, from: _lineStarts[index: prefix], end: suffixStart - 1, starts: _nextStarts);
                for (int index = firstSuffix; index < oldCount; index++)
                    _nextStarts.Add(item: _lineStarts[index: index] + delta);
            }

            (_lineStarts, _nextStarts) = (_nextStarts, _lineStarts);
            int count = _lineStarts.Count;
            int suffix = oldCount - firstSuffix;
            // WHY: a character diff ends inside a line; whole lines at the edges of the changed span that kept their
            // text (the old line after an inserted line) are reused rather than lexed again.
            while (firstSuffix > prefix && count - suffix > prefix &&
                   SameText(line: old[index: firstSuffix - 1], text: text, index: count - suffix - 1))
            {
                firstSuffix--;
                suffix++;
            }

            while (prefix < firstSuffix && prefix < count - suffix &&
                   SameText(line: old[index: prefix], text: text, index: prefix))
                prefix++;
            List<Line> next = _spareLines;
            next.Clear();
            if (next.Capacity < count) next.Capacity = count;
            for (int index = 0; index < prefix; index++) next.Add(item: old[index: index]);
            for (int index = prefix; index < firstSuffix; index++) Forget(line: old[index: index]);
            int relexed = 0;
            int state = prefix == 0 ? LuaCodeLexer.Normal : old[index: prefix - 1].EndState;
            for (int index = prefix; index < count - suffix; index++)
            {
                Line line = Build(text: text, index: index, state: state);
                next.Add(item: line);
                state = line.EndState;
                relexed++;
            }

            bool settled = false;
            for (int offset = 0; offset < suffix; offset++)
            {
                Line previous = old[index: firstSuffix + offset];
                if (settled || previous.StartState == state)
                {
                    settled = true;
                    next.Add(item: previous);
                    state = previous.EndState;
                    continue;
                }

                Forget(line: previous);
                Line line = Build(text: text, index: count - suffix + offset, state: state, known: previous.Text);
                next.Add(item: line);
                state = line.EndState;
                relexed++;
            }

            // WHY: typing changes one line of thousands; a character diff finds it without comparing every line, and
            // reusing the line buffers keeps a keystroke from allocating arrays the size of the document.
            old.Clear();
            _spareLines = old;
            _lines = next;
            _text = text;
            LastRelexedLines = relexed;
            if (_markupLines.Length != count) _markupLines = new string[count];
            for (int index = 0; index < count; index++) _markupLines[index] = next[index: index].Markup;
        }

        private bool SameText(Line line, string text, int index)
        {
            int start = _lineStarts[index: index];
            int end = index + 1 < _lineStarts.Count ? _lineStarts[index: index + 1] - 1 : text.Length;
            return line.Text.Length == end - start &&
                   line.Text.AsSpan().SequenceEqual(other: text.AsSpan(start: start, length: end - start));
        }

        private static void ScanLineStarts(string text, int from, int end, List<int> starts)
        {
            end = Math.Min(val1: end, val2: text.Length);
            for (int index = from; index < end; index++)
            {
                index = text.IndexOf(value: '\n', startIndex: index, count: end - index);
                if (index < 0) return;
                starts.Add(item: index + 1);
            }
        }

        private static int CommonPrefix(string a, string b)
        {
            int limit = Math.Min(val1: a.Length, val2: b.Length);
            ReadOnlySpan<char> left = a.AsSpan();
            ReadOnlySpan<char> right = b.AsSpan();
            int index = 0;
            while (index + DiffBlock <= limit &&
                   left.Slice(start: index, length: DiffBlock).SequenceEqual(other: right.Slice(start: index, length: DiffBlock)))
                index += DiffBlock;
            while (index < limit && a[index: index] == b[index: index]) index++;
            return index;
        }

        private static int CommonSuffix(string a, string b, int limit)
        {
            ReadOnlySpan<char> left = a.AsSpan();
            ReadOnlySpan<char> right = b.AsSpan();
            int length = 0;
            while (length + DiffBlock <= limit &&
                   left.Slice(start: a.Length - length - DiffBlock, length: DiffBlock)
                       .SequenceEqual(other: right.Slice(start: b.Length - length - DiffBlock, length: DiffBlock)))
                length += DiffBlock;
            while (length < limit && a[index: a.Length - 1 - length] == b[index: b.Length - 1 - length]) length++;
            return length;
        }

        /// <summary>The lexer state at the start of zero-based <paramref name="line"/> of the current text.</summary>
        public int StateAtLine(string text, int line)
        {
            Update(text: text);
            return line <= 0 || _lines.Count == 0 ? LuaCodeLexer.Normal
                : _lines[index: Math.Min(val1: line, val2: _lines.Count - 1)].StartState;
        }

        /// <summary>Zero-based line holding <paramref name="index"/> in the current text.</summary>
        public int LineOf(string text, int index)
        {
            Update(text: text);
            int low = 0;
            int high = _lineStarts.Count - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (_lineStarts[index: middle] <= index) low = middle;
                else high = middle - 1;
            }

            return low;
        }

        /// <summary>Start index of zero-based <paramref name="line"/> in the current text.</summary>
        public int LineStart(string text, int line)
        {
            Update(text: text);
            return _lineStarts[index: Math.Max(val1: 0, val2: Math.Min(val1: line, val2: _lineStarts.Count - 1))];
        }

        /// <summary>
        /// Tokens from the start of <paramref name="firstLine"/> to <paramref name="end"/> (usually the caret), lexed
        /// from the cached start state of that line.
        /// </summary>
        public void TokensBefore(string text, int firstLine, int end, List<LuaLexToken> tokens)
        {
            Update(text: text);
            tokens.Clear();
            end = Math.Max(val1: 0, val2: Math.Min(val1: end, val2: text.Length));
            int line = Math.Max(val1: 0, val2: Math.Min(val1: firstLine, val2: _lineStarts.Count - 1));
            int state = StateAtLine(text: text, line: line);
            for (; line < _lineStarts.Count; line++)
            {
                int start = _lineStarts[index: line];
                if (start > end) break;
                int lineEnd = line + 1 < _lineStarts.Count ? _lineStarts[index: line + 1] - 1 : text.Length;
                state = LuaCodeLexer.LexLine(text: text, start: start, end: Math.Min(val1: lineEnd, val2: end),
                    state: state, tokens: tokens);
                if (lineEnd >= end) break;
                // WHY: a line break inside a long string, a block comment or a continued string is part of that
                // literal; as whitespace it would make column 0 of the next line look like code.
                LuaLexKind breakKind = LuaCodeLexer.KindOfState(state: state);
                tokens.Add(item: new LuaLexToken(kind: breakKind, start: lineEnd, length: 1,
                    closed: breakKind == LuaLexKind.Whitespace));
            }
        }

        /// <summary>True when the character before <paramref name="caret"/> is code, not a string or comment.</summary>
        public bool IsCodeAt(string text, int caret)
        {
            text ??= "";
            if (caret <= 0) return true;
            if (caret > text.Length) return false;
            int line = LineOf(text: text, index: caret - 1);
            TokensBefore(text: text, firstLine: line, end: caret, tokens: _scratch);
            for (int index = _scratch.Count - 1; index >= 0; index--)
            {
                LuaLexToken token = _scratch[index: index];
                if (token.Start < caret && token.End >= caret) return token.IsCode;
            }

            return true;
        }

        /// <summary>Plain identifiers of the document with their occurrence counts.</summary>
        public IReadOnlyDictionary<string, int> WordCounts => _wordCounts;

        /// <summary>Names seen after <c>receiver.</c> (or <c>receiver:</c> when <paramref name="method"/>), with counts.</summary>
        public IReadOnlyDictionary<string, int> FieldsOf(string receiver, bool method)
        {
            return receiver != null &&
                   _fieldCounts.TryGetValue(key: receiver + (method ? ":" : "."), value: out Dictionary<string, int> names)
                ? names
                : EmptyCounts;
        }

        private static readonly Dictionary<string, int> EmptyCounts = new(comparer: StringComparer.Ordinal);

        /// <summary>Non-incremental highlighting of separate lines; the same markup the document path produces.</summary>
        public string[] HighlightLines(string[] lines)
        {
            LuaCodeHighlighter scratch = new(palette: Palette) { _globals = _globals };
            IReadOnlyList<string> markup =
                scratch.HighlightDocument(text: string.Join(separator: "\n", value: lines ?? Array.Empty<string>()));
            string[] result = new string[markup.Count];
            for (int index = 0; index < result.Length; index++) result[index] = markup[index: index];
            return result;
        }

        private Line Build(string text, int index, int state, string known = null)
        {
            int start = _lineStarts[index: index];
            int end = index + 1 < _lineStarts.Count ? _lineStarts[index: index + 1] - 1 : text.Length;
            string lineText = known ?? text.Substring(startIndex: start, length: end - start);
            _scratch.Clear();
            int endState = LuaCodeLexer.LexLine(text: lineText, start: 0, end: lineText.Length, state: state,
                tokens: _scratch);
            Line line = new()
            {
                Text = lineText, StartState = state, EndState = endState,
                Markup = Render(text: lineText, tokens: _scratch, marks: MarksFor(line: index, text: lineText))
            };
            Index(line: line, tokens: _scratch);
            return line;
        }

        private string Render(string text, List<LuaLexToken> tokens, List<int> marks = null)
        {
            _markup.Clear();
            for (int index = 0; index < tokens.Count; index++)
            {
                LuaLexToken token = tokens[index: index];
                bool marked = marks != null && marks.Contains(item: token.Start);
                if (marked) _markup.Append(value: "<u>");
                if (token.Kind == LuaLexKind.String && token.Length > 1)
                    AppendString(text: text, token: token);
                else
                    Append(text: text, start: token.Start, length: token.Length,
                        color: ColorOf(text: text, tokens: tokens, index: index));
                if (marked) _markup.Append(value: "</u>");
            }

            return _markup.ToString();
        }

        /// <summary>
        /// Underlines the tokens that start at the given 1-based line and column of <paramref name="text"/> (the API
        /// check's findings). A mark sticks to its line's exact text, so an edited line drops it until the next call.
        /// </summary>
        public void SetMarks(string text, IReadOnlyList<(int Line, int Column)> marks)
        {
            Update(text: text);
            HashSet<int> touched = new(collection: _marks.Keys);
            _marks.Clear();
            if (marks != null)
                foreach ((int line, int column) in marks)
                {
                    int index = line - 1;
                    if (index < 0 || index >= _lines.Count || column < 1) continue;
                    if (!_marks.TryGetValue(key: index, value: out (string Text, List<int> Columns) entry))
                    {
                        entry = (_lines[index: index].Text, new List<int>());
                        _marks.Add(key: index, value: entry);
                    }

                    entry.Columns.Add(item: column - 1);
                    touched.Add(item: index);
                }

            foreach (int index in touched)
            {
                if (index >= _lines.Count) continue;
                Line line = _lines[index: index];
                _scratch.Clear();
                LuaCodeLexer.LexLine(text: line.Text, start: 0, end: line.Text.Length, state: line.StartState,
                    tokens: _scratch);
                line.Markup = Render(text: line.Text, tokens: _scratch, marks: MarksFor(line: index, text: line.Text));
                if (index < _markupLines.Length) _markupLines[index] = line.Markup;
            }
        }

        /// <summary>Marked lines, for diagnostics and tests.</summary>
        public int MarkedLineCount => _marks.Count;

        private List<int> MarksFor(int line, string text)
        {
            return _marks.TryGetValue(key: line, value: out (string Text, List<int> Columns) entry) &&
                   string.Equals(a: entry.Text, b: text, comparisonType: StringComparison.Ordinal)
                ? entry.Columns
                : null;
        }

        private void AppendString(string text, LuaLexToken token)
        {
            int position = token.Start;
            int end = token.End;
            int run = position;
            while (position < end)
            {
                if (text[index: position] != '\\' || position + 1 >= end)
                {
                    position++;
                    continue;
                }

                Append(text: text, start: run, length: position - run, color: Palette.String);
                int escapeEnd = EscapeEnd(text: text, position: position, end: end);
                Append(text: text, start: position, length: escapeEnd - position, color: Palette.Escape);
                position = escapeEnd;
                run = position;
            }

            Append(text: text, start: run, length: end - run, color: Palette.String);
        }

        private static int EscapeEnd(string text, int position, int end)
        {
            int cursor = position + 1;
            char kind = text[index: cursor];
            if (kind == 'x')
            {
                cursor++;
                for (int digits = 0; digits < 2 && cursor < end && Uri.IsHexDigit(character: text[index: cursor]); digits++)
                    cursor++;
                return cursor;
            }

            if (char.IsDigit(c: kind))
            {
                for (int digits = 0; digits < 3 && cursor < end && char.IsDigit(c: text[index: cursor]); digits++)
                    cursor++;
                return cursor;
            }

            if (kind == 'u' && cursor + 1 < end && text[index: cursor + 1] == '{')
            {
                int close = text.IndexOf(value: '}', startIndex: cursor + 2, count: end - cursor - 2);
                return close < 0 ? end : close + 1;
            }

            return cursor + 1;
        }

        private void Append(string text, int start, int length, string color)
        {
            if (length <= 0) return;
            if (color != null) _markup.Append(value: "<color=#").Append(value: color).Append(value: '>');
            for (int index = start; index < start + length; index++)
            {
                char character = text[index: index];
                _markup.Append(value: character);
                if (character == '<') _markup.Append(value: '\u200B');
            }

            if (color != null) _markup.Append(value: "</color>");
        }

        private string ColorOf(string text, List<LuaLexToken> tokens, int index)
        {
            LuaLexToken token = tokens[index: index];
            switch (token.Kind)
            {
                case LuaLexKind.Keyword:
                    return Palette.Keyword;
                case LuaLexKind.String:
                case LuaLexKind.LongString:
                    return Palette.String;
                case LuaLexKind.Comment:
                    return Palette.Comment;
                case LuaLexKind.Number:
                    return Palette.Number;
                case LuaLexKind.Identifier:
                    if (FollowedByCall(text: text, tokens: tokens, index: index)) return Palette.Call;
                    return !IsMemberName(text: text, tokens: tokens, index: index) &&
                           _globals.Contains(item: text.Substring(startIndex: token.Start, length: token.Length))
                        ? Palette.Global
                        : null;
                default:
                    return null;
            }
        }

        private static bool FollowedByCall(string text, List<LuaLexToken> tokens, int index)
        {
            for (int next = index + 1; next < tokens.Count; next++)
            {
                LuaLexToken token = tokens[index: next];
                if (token.Kind == LuaLexKind.Whitespace) continue;
                return token.Kind == LuaLexKind.Operator && token.Length == 1 && text[index: token.Start] == '(';
            }

            return false;
        }

        private static bool IsMemberName(string text, List<LuaLexToken> tokens, int index)
        {
            if (index == 0) return false;
            LuaLexToken previous = tokens[index: index - 1];
            return previous.Kind == LuaLexKind.Operator && previous.Length == 1 &&
                   (text[index: previous.Start] == '.' || text[index: previous.Start] == ':');
        }

        private void Index(Line line, List<LuaLexToken> tokens)
        {
            List<string> words = null;
            List<FieldAccess> fields = null;
            string text = line.Text;
            string chain = null;
            for (int index = 0; index < tokens.Count; index++)
            {
                LuaLexToken token = tokens[index: index];
                if (token.Kind != LuaLexKind.Identifier)
                {
                    bool dot = token.Kind == LuaLexKind.Operator && token.Length == 1 &&
                               (text[index: token.Start] == '.' || text[index: token.Start] == ':');
                    if (!dot) chain = null;
                    continue;
                }

                string word = text.Substring(startIndex: token.Start, length: token.Length);
                LuaLexToken previous = index > 0 ? tokens[index: index - 1] : default;
                bool member = index > 0 && previous.Kind == LuaLexKind.Operator && previous.Length == 1 &&
                              (text[index: previous.Start] == '.' || text[index: previous.Start] == ':');
                if (member && chain != null)
                {
                    bool method = text[index: previous.Start] == ':';
                    (fields ??= new List<FieldAccess>()).Add(item: new FieldAccess(receiver: chain, name: word,
                        method: method));
                    chain = method ? null : chain + "." + word;
                    continue;
                }

                if (!member) (words ??= new List<string>()).Add(item: word);
                chain = member ? null : word;
            }

            line.Words = words?.ToArray() ?? NoWords;
            line.Fields = fields?.ToArray() ?? NoFields;
            foreach (string word in line.Words)
                _wordCounts[key: word] = _wordCounts.TryGetValue(key: word, value: out int count) ? count + 1 : 1;
            foreach (FieldAccess field in line.Fields)
            {
                string key = field.Receiver + (field.Method ? ":" : ".");
                if (!_fieldCounts.TryGetValue(key: key, value: out Dictionary<string, int> names))
                {
                    names = new Dictionary<string, int>(comparer: StringComparer.Ordinal);
                    _fieldCounts.Add(key: key, value: names);
                }

                names[key: field.Name] = names.TryGetValue(key: field.Name, value: out int count) ? count + 1 : 1;
            }
        }

        private void Forget(Line line)
        {
            foreach (string word in line.Words)
                if (_wordCounts.TryGetValue(key: word, value: out int count))
                {
                    if (count <= 1) _wordCounts.Remove(key: word);
                    else _wordCounts[key: word] = count - 1;
                }

            foreach (FieldAccess field in line.Fields)
            {
                string key = field.Receiver + (field.Method ? ":" : ".");
                if (!_fieldCounts.TryGetValue(key: key, value: out Dictionary<string, int> names) ||
                    !names.TryGetValue(key: field.Name, value: out int count)) continue;
                if (count <= 1) names.Remove(key: field.Name);
                else names[key: field.Name] = count - 1;
                if (names.Count == 0) _fieldCounts.Remove(key: key);
            }
        }
    }
}
