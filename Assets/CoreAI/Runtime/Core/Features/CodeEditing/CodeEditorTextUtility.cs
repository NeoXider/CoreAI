using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.CodeEditing
{
    public readonly struct CodeGutterPalette
    {
        public CodeGutterPalette(string markerHex, string errorHex, string caretHex, string hintHex = null)
        {
            MarkerHex = markerHex;
            ErrorHex = errorHex;
            CaretHex = caretHex;
            HintHex = hintHex;
        }

        public string MarkerHex { get; }

        public string ErrorHex { get; }

        public string CaretHex { get; }

        public string HintHex { get; }
    }

    public readonly struct CodeEnterPlan
    {
        public CodeEnterPlan(string indent, string tail, int trimStart, int trimLength)
        {
            Indent = indent ?? "";
            Tail = tail ?? "";
            TrimStart = trimStart;
            TrimLength = trimLength;
        }

        public string Indent { get; }

        public string Tail { get; }

        public int TrimStart { get; }

        public int TrimLength { get; }

        public bool IsEmpty => Indent.Length == 0 && Tail.Length == 0 && TrimLength == 0;
    }

    public static class CodeEditorTextUtility
    {
        public const string IndentUnit = "    ";

        private const char NonBreakingSpace = (char)160;

        public static string NormalizeEditorText(string text)
        {
            return NormalizeEditorText(text: text, caretIndex: 0, newCaretIndex: out _);
        }

        public static string NormalizeEditorText(string text, int caretIndex, out int newCaretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);

            StringBuilder sb = new(capacity: text.Length);
            int mappedCaret = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (i == caretIndex) mappedCaret = sb.Length;

                char c = text[index: i];
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[index: i + 1] == '\n') continue;

                    sb.Append(value: '\n');
                    continue;
                }

                if (c == '\t')
                {
                    sb.Append(value: c);
                    continue;
                }

                sb.Append(value: c);
            }

            if (caretIndex == text.Length) mappedCaret = sb.Length;

            newCaretIndex = mappedCaret;
            return sb.ToString();
        }

        public static bool NeedsEditorNormalization(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[index: i];
                if (c == '\r') return true;
            }

            return false;
        }

        public static int GuideBarCount(int indentLevel)
        {
            return indentLevel > 0 ? indentLevel : 0;
        }

        public static string InsertTab(string text, int caretIndex, out int newCaretIndex)
        {
            return InsertTab(text: text, selStart: caretIndex, selEnd: caretIndex, newCaretIndex: out newCaretIndex);
        }

        public static string InsertTab(string text, int selStart, int selEnd, out int newCaretIndex)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int column = a - LineStartIndex(text: text, caretIndex: a);
            string spaces = new(c: ' ', count: IndentUnit.Length - column % IndentUnit.Length);
            newCaretIndex = a + spaces.Length;
            return text.Remove(startIndex: a, count: b - a).Insert(startIndex: a, value: spaces);
        }

        public static string IndentLines(string text, int selStart, int selEnd, out int newStart, out int newEnd)
        {
            string updated = IndentSelection(text: text, selStart: selStart, selEnd: selEnd, newStart: out newStart,
                newEnd: out newEnd);
            if (selStart == selEnd)
            {
                int caret = Clamp(value: selStart, min: 0, max: (text ?? "").Length) + IndentUnit.Length;
                newStart = caret;
                newEnd = caret;
            }

            return updated;
        }

        public static bool TryBackspaceUnindent(string text, int caretIndex, out string updatedText,
            out int newCaretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            updatedText = text;
            newCaretIndex = caretIndex;

            int lineStart = LineStartIndex(text: text, caretIndex: caretIndex);
            if (caretIndex == lineStart) return false;

            for (int i = lineStart; i < caretIndex; i++)
                if (text[index: i] != ' ')
                    return false;

            int spacesBeforeCaret = caretIndex - lineStart;
            int previousIndentLength = (spacesBeforeCaret - 1) / IndentUnit.Length * IndentUnit.Length;
            int removedLength = spacesBeforeCaret - previousIndentLength;
            updatedText = text.Remove(startIndex: lineStart + previousIndentLength, count: removedLength);
            newCaretIndex = lineStart + previousIndentLength;
            return true;
        }

        public static string IndentSelection(string text, int selStart, int selEnd,
            out int newStart, out int newEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            List<int> lineStarts = CollectLineStarts(text: text, a: a, b: b);

            bool skipBlank = lineStarts.Count > 1;
            StringBuilder sb = new(value: text);
            int indented = 0;
            bool firstIndented = false;
            for (int k = lineStarts.Count - 1; k >= 0; k--)
            {
                if (skipBlank && IsBlankLine(text: text, lineStart: lineStarts[index: k])) continue;

                sb.Insert(index: lineStarts[index: k], value: IndentUnit);
                indented++;
                firstIndented |= k == 0;
            }

            newStart = firstIndented && lineStarts.Count > 0 && a > lineStarts[index: 0] ? a + IndentUnit.Length : a;
            newEnd = b + IndentUnit.Length * indented;
            return sb.ToString();
        }

        private static bool IsBlankLine(string text, int lineStart)
        {
            for (int i = lineStart; i < text.Length && text[index: i] != '\n'; i++)
                if (text[index: i] != ' ')
                    return false;

            return true;
        }

        public static string UnindentSelection(string text, int selStart, int selEnd,
            out int newStart, out int newEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            List<int> lineStarts = CollectLineStarts(text: text, a: a, b: b);

            StringBuilder sb = new(value: text);
            int totalRemoved = 0;
            int removedOnFirst = 0;
            for (int k = lineStarts.Count - 1; k >= 0; k--)
            {
                int ls = lineStarts[index: k];
                int spaces = 0;
                while (spaces < IndentUnit.Length && ls + spaces < sb.Length && sb[index: ls + spaces] == ' ') spaces++;

                if (spaces > 0)
                {
                    sb.Remove(startIndex: ls, length: spaces);
                    totalRemoved += spaces;
                    if (k == 0) removedOnFirst = spaces;
                }
            }

            int firstLineStart = lineStarts.Count > 0 ? lineStarts[index: 0] : a;
            newStart = Math.Max(val1: firstLineStart, val2: a - removedOnFirst);
            newEnd = Math.Max(val1: newStart, val2: b - totalRemoved);
            return sb.ToString();
        }

        private static List<int> CollectLineStarts(string text, int a, int b)
        {
            List<int> list = new();
            int firstLineStart = LineStartIndex(text: text, caretIndex: a);
            int lastRef = b > a ? b - 1 : b;
            int i = firstLineStart;
            while (true)
            {
                list.Add(item: i);
                int nextNl = text.IndexOf(value: '\n', startIndex: i);
                if (nextNl < 0 || nextNl >= lastRef) break;

                i = nextNl + 1;
            }

            return list;
        }

        private const string CommentToken = "#";

        public static string ToggleLineComment(string text, int selStart, int selEnd,
            out int newStart, out int newEnd, string commentToken = "#")
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            string[] lines = text.Split(separator: '\n');
            int firstLine = LineIndexFromCaret(text: text, caretIndex: a);
            int lastLine = LineIndexFromCaret(text: text, caretIndex: b > a ? b - 1 : b);

            bool anyContent = false;
            bool allCommented = true;
            int column = int.MaxValue;
            for (int i = firstLine; i <= lastLine; i++)
            {
                int lead = LeadingSpaces(line: lines[i]);
                if (lead >= lines[i].Length) continue;

                anyContent = true;
                column = Math.Min(val1: column, val2: lead);
                if (string.CompareOrdinal(strA: lines[i], indexA: lead, strB: commentToken, indexB: 0,
                        length: commentToken.Length) != 0)
                    allCommented = false;
            }

            if (!anyContent)
            {
                newStart = a;
                newEnd = b;
                return text;
            }

            int[] columnShift = new int[lines.Length];
            int[] shiftFrom = new int[lines.Length];
            for (int i = firstLine; i <= lastLine; i++)
            {
                int lead = LeadingSpaces(line: lines[i]);
                if (lead >= lines[i].Length) continue;

                if (allCommented)
                {
                    int removed =
                        lead + commentToken.Length < lines[i].Length &&
                        lines[i][index: lead + commentToken.Length] == ' '
                            ? commentToken.Length + 1
                            : commentToken.Length;
                    lines[i] = lines[i].Remove(startIndex: lead, count: removed);
                    columnShift[i] = -removed;
                    shiftFrom[i] = lead;
                }
                else
                {
                    lines[i] = lines[i].Insert(startIndex: column, value: commentToken + " ");
                    columnShift[i] = commentToken.Length + 1;
                    shiftFrom[i] = column;
                }
            }

            newStart = ShiftCaret(originalText: text, newLines: lines, caret: a, columnShift: columnShift,
                shiftFrom: shiftFrom);
            newEnd = ShiftCaret(originalText: text, newLines: lines, caret: b, columnShift: columnShift,
                shiftFrom: shiftFrom);
            return string.Join(separator: "\n", value: lines);
        }

        public static string MoveLines(string text, int selStart, int selEnd, bool up,
            out int newStart, out int newEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            newStart = a;
            newEnd = b;

            List<string> lines = new(collection: text.Split(separator: '\n'));
            int firstLine = LineIndexFromCaret(text: text, caretIndex: a);
            int lastLine = LineIndexFromCaret(text: text, caretIndex: b > a ? b - 1 : b);

            if (up ? firstLine == 0 : lastLine == lines.Count - 1) return text;

            int delta;
            if (up)
            {
                string moved = lines[index: firstLine - 1];
                lines.RemoveAt(index: firstLine - 1);
                lines.Insert(index: lastLine, item: moved);
                delta = -(moved.Length + 1);
            }
            else
            {
                string moved = lines[index: lastLine + 1];
                lines.RemoveAt(index: lastLine + 1);
                lines.Insert(index: firstLine, item: moved);
                delta = moved.Length + 1;
            }

            newStart = a + delta;
            newEnd = b + delta;
            return string.Join(separator: "\n", values: lines);
        }

        public static string DuplicateLines(string text, int selStart, int selEnd, bool up,
            out int newStart, out int newEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            List<string> lines = new(collection: text.Split(separator: '\n'));
            int firstLine = LineIndexFromCaret(text: text, caretIndex: a);
            int lastLine = LineIndexFromCaret(text: text, caretIndex: b > a ? b - 1 : b);

            List<string> block = lines.GetRange(index: firstLine, count: lastLine - firstLine + 1);
            lines.InsertRange(index: up ? firstLine : lastLine + 1, collection: block);

            int blockLength = 0;
            for (int i = 0; i < block.Count; i++) blockLength += block[index: i].Length + 1;

            newStart = up ? a : a + blockLength;
            newEnd = up ? b : b + blockLength;
            return string.Join(separator: "\n", values: lines);
        }

        public static string DeleteLines(string text, int selStart, int selEnd, out int newCaretIndex)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            List<string> lines = new(collection: text.Split(separator: '\n'));
            int firstLine = LineIndexFromCaret(text: text, caretIndex: a);
            int lastLine = LineIndexFromCaret(text: text, caretIndex: b > a ? b - 1 : b);

            lines.RemoveRange(index: firstLine, count: lastLine - firstLine + 1);
            if (lines.Count == 0) lines.Add(item: "");

            string result = string.Join(separator: "\n", values: lines);
            int line = Math.Min(val1: firstLine, val2: lines.Count - 1);
            newCaretIndex = Clamp(value: OffsetOfLine(lines: lines, line: line), min: 0, max: result.Length);
            return result;
        }

        public static void SelectLines(string text, int selStart, int selEnd,
            out int newStart, out int newEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            List<string> lines = new(collection: text.Split(separator: '\n'));
            int firstLine = LineIndexFromCaret(text: text, caretIndex: a);
            int lastLine = LineIndexFromCaret(text: text, caretIndex: b > a ? b - 1 : b);

            int start = OffsetOfLine(lines: lines, line: firstLine);
            int end = OffsetOfLine(lines: lines, line: lastLine) + lines[index: lastLine].Length;
            if (lastLine < lines.Count - 1) end++;

            if (start == a && end == b && lastLine < lines.Count - 1)
            {
                lastLine++;
                end = OffsetOfLine(lines: lines, line: lastLine) + lines[index: lastLine].Length;
                if (lastLine < lines.Count - 1) end++;
            }

            newStart = start;
            newEnd = end;
        }

        public static int SmartHomeCaret(string text, int caretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            int lineStart = LineStartIndex(text: text, caretIndex: caretIndex);
            int lineEnd = text.IndexOf(value: '\n', startIndex: lineStart);
            lineEnd = lineEnd < 0 ? text.Length : lineEnd;

            int firstGlyph = lineStart;
            while (firstGlyph < lineEnd && text[index: firstGlyph] == ' ') firstGlyph++;

            return caretIndex == firstGlyph ? lineStart : firstGlyph;
        }

        public static bool TryDeleteWordBefore(string text, int caretIndex, out string updatedText,
            out int newCaretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            updatedText = text;
            newCaretIndex = caretIndex;
            if (caretIndex == 0) return false;

            int i = caretIndex;
            while (i > 0 && text[index: i - 1] == ' ') i--;

            if (i > 0 && text[index: i - 1] == '\n')
            {
                i--;
            }
            else
            {
                bool word = IsWordChar(c: text[index: Math.Max(val1: 0, val2: i - 1)]);
                while (i > 0 && text[index: i - 1] != '\n' && text[index: i - 1] != ' ' &&
                       IsWordChar(c: text[index: i - 1]) == word) i--;
            }

            if (i == caretIndex) return false;

            updatedText = text.Remove(startIndex: i, count: caretIndex - i);
            newCaretIndex = i;
            return true;
        }

        public static bool TryDeleteWordAfter(string text, int caretIndex, out string updatedText,
            out int newCaretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            updatedText = text;
            newCaretIndex = caretIndex;
            if (caretIndex >= text.Length) return false;

            int i = caretIndex;
            if (text[index: i] == '\n')
            {
                i++;
            }
            else
            {
                bool word = IsWordChar(c: text[index: i]);
                while (i < text.Length && text[index: i] != '\n' && text[index: i] != ' ' &&
                       IsWordChar(c: text[index: i]) == word) i++;

                while (i < text.Length && text[index: i] == ' ') i++;
            }

            if (i == caretIndex) return false;

            updatedText = text.Remove(startIndex: caretIndex, count: i - caretIndex);
            return true;
        }

        private const string PairOpen = "([{\"'";

        private const string PairClose = ")]}\"'";

        private const string AutoCloseBefore = ";:.,=}])>";

        public enum AutoCloseEdit
        {
            None,

            TypeOver,

            Wrapped,

            Inserted,

            InsertedTriple
        }

        public static bool TryAutoClosePair(char typed, string text, int selStart, int selEnd,
            out string updatedText, out int newStart, out int newEnd)
        {
            return AutoClosePair(typed: typed, text: text, selStart: selStart, selEnd: selEnd, allowTypeOver: true,
                       updatedText: out updatedText, newStart: out newStart, newEnd: out newEnd)
                   != AutoCloseEdit.None;
        }

        public static AutoCloseEdit AutoClosePair(char typed, string text, int selStart, int selEnd,
            bool allowTypeOver, out string updatedText, out int newStart, out int newEnd)
        {
            return AutoClosePairCore(typed: typed, text: text, selStart: selStart, selEnd: selEnd,
                allowTypeOver: allowTypeOver, isCodeAtInsertion: null,
                updatedText: out updatedText, newStart: out newStart, newEnd: out newEnd);
        }

        /// <summary>Uses a host language's classification of the insertion point without rescanning it as Python.</summary>
        public static AutoCloseEdit AutoClosePair(char typed, string text, int selStart, int selEnd,
            bool allowTypeOver, bool isCodeAtInsertion, out string updatedText, out int newStart, out int newEnd)
        {
            return AutoClosePairCore(typed: typed, text: text, selStart: selStart, selEnd: selEnd,
                allowTypeOver: allowTypeOver, isCodeAtInsertion: isCodeAtInsertion,
                updatedText: out updatedText, newStart: out newStart, newEnd: out newEnd);
        }

        private static AutoCloseEdit AutoClosePairCore(char typed, string text, int selStart, int selEnd,
            bool allowTypeOver, bool? isCodeAtInsertion, out string updatedText, out int newStart, out int newEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            updatedText = text;
            newStart = a;
            newEnd = b;

            int closeIndex = PairClose.IndexOf(value: typed);
            if (allowTypeOver && a == b && closeIndex >= 0 && a < text.Length && text[index: a] == typed)
            {
                newStart = a + 1;
                newEnd = a + 1;
                return AutoCloseEdit.TypeOver;
            }

            int openIndex = PairOpen.IndexOf(value: typed);
            if (openIndex < 0) return AutoCloseEdit.None;

            char close = PairClose[index: openIndex];
            if (b > a)
            {
                updatedText = text.Insert(startIndex: b, value: close.ToString())
                    .Insert(startIndex: a, value: typed.ToString());
                newStart = a + 1;
                newEnd = b + 1;
                return AutoCloseEdit.Wrapped;
            }

            if (!(isCodeAtInsertion ?? IsCodeAt(text: text, caretIndex: a)) ||
                (a < text.Length && !IsAutoCloseBefore(next: text[index: a])))
                return AutoCloseEdit.None;

            bool quote = typed == close;
            if (quote && OpensTripleQuote(text: text, caret: a, quote: typed))
            {
                updatedText = text.Insert(startIndex: a, value: new string(c: typed, count: 4));
                newStart = a + 1;
                newEnd = a + 1;
                return AutoCloseEdit.InsertedTriple;
            }

            if (quote && a > 0 && IsWordChar(c: text[index: a - 1]) && !EndsWithStringPrefix(text: text, caret: a))
                return AutoCloseEdit.None;

            updatedText = text.Insert(startIndex: a, value: new string(value: new[] { typed, close }));
            newStart = a + 1;
            newEnd = a + 1;
            return AutoCloseEdit.Inserted;
        }

        private static bool IsAutoCloseBefore(char next)
        {
            return char.IsWhiteSpace(c: next) || AutoCloseBefore.IndexOf(value: next) >= 0;
        }

        private static bool OpensTripleQuote(string text, int caret, char quote)
        {
            return caret >= 2
                   && text[index: caret - 1] == quote
                   && text[index: caret - 2] == quote
                   && (caret < 3 || text[index: caret - 3] != quote)
                   && IsCodeAt(text: text, caretIndex: caret - 2);
        }

        private static bool EndsWithStringPrefix(string text, int caret)
        {
            int start = caret;
            while (start > 0 && IsWordChar(c: text[index: start - 1])) start--;

            string word = text.Substring(startIndex: start, length: caret - start).ToLowerInvariant();
            return word is "f" or "r" or "b" or "u" or "rb" or "br" or "fr" or "rf";
        }

        public sealed class AutoCloseTracker
        {
            private readonly List<(int Open, int Close, char Closer)> _pairs = new();

            private string _text;

            private readonly List<string> _recentTexts = new();

            private const int RecentTextLimit = 8;

            public int Count => _pairs.Count;

            private void Remember(string text)
            {
                _text = text;
                _recentTexts.Add(item: text);
                if (_recentTexts.Count > RecentTextLimit) _recentTexts.RemoveAt(index: 0);
            }

            public void Track(int open, int close, char closer, string text = null)
            {
                if (text != null) OnTextChanged(previous: _text ?? text, next: text);

                _pairs.Add(item: (open, close, closer));
            }

            public void Clear()
            {
                _pairs.Clear();
                _recentTexts.Clear();
                _text = null;
            }

            public bool IsAutoClosed(string text, int caret)
            {
                Prune(caret: caret);
                for (int i = 0; i < _pairs.Count; i++)
                {
                    (int _, int close, char closer) = _pairs[index: i];
                    if (close == caret && text != null && caret < text.Length && text[index: caret] == closer)
                        return true;
                }

                return false;
            }

            public void Prune(int caret)
            {
                for (int i = _pairs.Count - 1; i >= 0; i--)
                    if (caret <= _pairs[index: i].Open || caret > _pairs[index: i].Close)
                        _pairs.RemoveAt(index: i);
            }

            public void OnTextChanged(string previous, string next)
            {
                OnTextChangedCore(previous: previous, next: next, insertionIndex: -1);
            }

            /// <summary>Uses an exact single-character insertion position when identical characters make the text diff ambiguous.</summary>
            public void OnTextChanged(string previous, string next, int insertionIndex)
            {
                OnTextChangedCore(previous: previous, next: next, insertionIndex: insertionIndex);
            }

            private void OnTextChangedCore(string previous, string next, int insertionIndex)
            {
                next ??= "";

                if (_text != null
                    && !string.Equals(a: previous, b: _text, comparisonType: StringComparison.Ordinal)
                    && _recentTexts.Contains(item: next))
                    return;

                previous = _text ?? previous ?? "";
                Remember(text: next);
                if (_pairs.Count == 0 ||
                    string.Equals(a: previous, b: next, comparisonType: StringComparison.Ordinal)) return;
                int prefix = 0;
                int max = Math.Min(val1: previous.Length, val2: next.Length);
                while (prefix < max && previous[index: prefix] == next[index: prefix]) prefix++;

                int suffix = 0;
                while (suffix < max - prefix
                       && previous[index: previous.Length - 1 - suffix] == next[index: next.Length - 1 - suffix])
                    suffix++;

                int changedEnd = previous.Length - suffix;
                if (IsSingleCharacterInsertionAt(previous: previous, next: next, index: insertionIndex))
                {
                    prefix = insertionIndex;
                    changedEnd = insertionIndex;
                }

                int delta = next.Length - previous.Length;
                for (int i = _pairs.Count - 1; i >= 0; i--)
                {
                    int open = Shift(index: _pairs[index: i].Open, prefix: prefix, changedEnd: changedEnd,
                        delta: delta);
                    int close = Shift(index: _pairs[index: i].Close, prefix: prefix, changedEnd: changedEnd,
                        delta: delta);
                    char closer = _pairs[index: i].Closer;
                    if (open < 0 || close < 0 || open >= close || close >= next.Length || next[index: close] != closer)
                    {
                        _pairs.RemoveAt(index: i);
                        continue;
                    }

                    _pairs[index: i] = (open, close, closer);
                }
            }

            private static bool IsSingleCharacterInsertionAt(string previous, string next, int index)
            {
                return index >= 0 && index <= previous.Length && next.Length == previous.Length + 1
                       && string.CompareOrdinal(strA: previous, indexA: 0, strB: next, indexB: 0, length: index) == 0
                       && string.CompareOrdinal(strA: previous, indexA: index, strB: next, indexB: index + 1,
                           length: previous.Length - index) == 0;
            }

            private static int Shift(int index, int prefix, int changedEnd, int delta)
            {
                if (index < prefix) return index;

                return index >= changedEnd ? index + delta : -1;
            }
        }

        public static bool TryBackspacePair(string text, int caretIndex, out string updatedText,
            out int newCaretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            updatedText = text;
            newCaretIndex = caretIndex;
            if (caretIndex == 0 || caretIndex >= text.Length) return false;

            int openIndex = PairOpen.IndexOf(value: text[index: caretIndex - 1]);
            if (openIndex < 0 || text[index: caretIndex] != PairClose[index: openIndex]) return false;

            updatedText = text.Remove(startIndex: caretIndex - 1, count: 2);
            newCaretIndex = caretIndex - 1;
            return true;
        }

        public static int CaretIndexForLine(string text, int line)
        {
            text ??= "";

            long target = Math.Max(val1: 0L, val2: (long)line - 1L);
            int start = 0;
            for (long row = 0; row < target; row++)
            {
                int newline = text.IndexOf(value: '\n', startIndex: start);
                if (newline < 0) break;

                start = newline + 1;
            }

            return start;
        }

        public static int CaretIndexForError(string text, int line, int? column)
        {
            text ??= "";
            int lineStart = CaretIndexForLine(text: text, line: line);
            int lineEnd = text.IndexOf(value: '\n', startIndex: lineStart);
            lineEnd = lineEnd < 0 ? text.Length : lineEnd;
            int codeStart = lineStart +
                            LeadingSpaces(line: text.Substring(startIndex: lineStart, length: lineEnd - lineStart));
            long target = codeStart + (long)Math.Max(val1: 0, val2: column ?? 0);
            return (int)Clamp64(value: target, min: lineStart, max: lineEnd);
        }

        public const int ErrorMessageMaxLength = 90;

        public static string ShortErrorMessage(string message)
        {
            if (string.IsNullOrWhiteSpace(value: message)) return null;

            string single = message.Trim().Replace(oldChar: '\n', newChar: ' ').Replace(oldChar: '\r', newChar: ' ');
            return single.Length <= ErrorMessageMaxLength
                ? single
                : single.Substring(startIndex: 0, length: ErrorMessageMaxLength - 3).TrimEnd() + "...";
        }

        private static bool IsWordChar(char c)
        {
            return char.IsLetterOrDigit(c: c) || c == '_';
        }

        private static int LeadingSpaces(string line)
        {
            int count = 0;
            while (count < line.Length && line[index: count] == ' ') count++;

            return count;
        }

        private static int LineIndexFromCaret(string text, int caretIndex)
        {
            int line = 0;
            for (int i = 0; i < caretIndex && i < text.Length; i++)
                if (text[index: i] == '\n')
                    line++;

            return line;
        }

        public static int LineStartIndex(string text, int caretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            return caretIndex <= 0 ? 0 : text.LastIndexOf(value: '\n', startIndex: caretIndex - 1) + 1;
        }

        private static int OffsetOfLine(IReadOnlyList<string> lines, int line)
        {
            int offset = 0;
            for (int i = 0; i < line && i < lines.Count; i++) offset += lines[index: i].Length + 1;

            return offset;
        }

        private static int ShiftCaret(string originalText, IReadOnlyList<string> newLines, int caret,
            IReadOnlyList<int> columnShift, IReadOnlyList<int> shiftFrom)
        {
            int line = LineIndexFromCaret(text: originalText, caretIndex: caret);
            int column = caret - LineStartIndex(text: originalText, caretIndex: caret);
            int shift = columnShift[index: line];
            if (shift != 0 && column >= shiftFrom[index: line])
                column = Math.Max(val1: shiftFrom[index: line], val2: column + shift);

            int lineLength = newLines[index: line].Length;
            return OffsetOfLine(lines: newLines, line: line) + Math.Min(val1: column, val2: lineLength);
        }

        public static string InsertNewLineWithIndent(string text, int caretIndex, out int newCaretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            CodeEnterPlan plan = PlanPythonEnter(text: text, selStart: caretIndex, selEnd: caretIndex);
            return ApplyEnterPlan(text: text.Insert(startIndex: caretIndex, value: "\n"),
                caretAfterNewLine: caretIndex + 1, plan: plan, newCaretIndex: out newCaretIndex);
        }

        public static string ComputeNewLineIndent(string text, int caretIndex)
        {
            return PlanPythonEnter(text: text, selStart: caretIndex, selEnd: caretIndex).Indent;
        }

        public static CodeEnterPlan PlanPythonEnter(string text, int selStart, int selEnd)
        {
            text ??= "";
            int a = Clamp(value: Math.Min(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int b = Clamp(value: Math.Max(val1: selStart, val2: selEnd), min: 0, max: text.Length);
            int lineStart = LineStartIndex(text: text, caretIndex: a);
            int lineEnd = text.IndexOf(value: '\n', startIndex: b);
            lineEnd = lineEnd < 0 ? text.Length : lineEnd;
            string before = text.Substring(startIndex: lineStart, length: a - lineStart);
            bool afterBlank = IsBlank(text: text, from: b, to: lineEnd);
            string lead = before.Substring(startIndex: 0, length: LeadingIndentLength(line: before));

            if (before.Length > 0 && lead.Length == before.Length && afterBlank)
                return new CodeEnterPlan(indent: lead, tail: "", trimStart: lineStart, trimLength: before.Length);

            if (a > 0 && b < text.Length && IsCodeAt(text: text, caretIndex: a))
            {
                int open = OpenBrackets.IndexOf(value: text[index: a - 1]);
                if (open >= 0 && text[index: b] == CloseBrackets[index: open])
                    return new CodeEnterPlan(indent: lead + IndentUnit, tail: "\n" + lead, trimStart: 0, trimLength: 0);
            }

            string code = CodePartOfLine(line: before, endsInString: out bool endsInString);
            if (!endsInString && code.Length > 0)
            {
                char last = code[index: code.Length - 1];
                if (last == ':' || OpenBrackets.IndexOf(value: last) >= 0)
                    return new CodeEnterPlan(indent: lead + IndentUnit, tail: "", trimStart: 0, trimLength: 0);

                if (afterBlank && lead.Length > 0 && EndsBlock(code: code))
                {
                    int dedented = (lead.Length - 1) / IndentUnit.Length * IndentUnit.Length;
                    return new CodeEnterPlan(indent: lead.Substring(startIndex: 0, length: dedented), tail: "",
                        trimStart: 0, trimLength: 0);
                }
            }

            return new CodeEnterPlan(indent: lead, tail: "", trimStart: 0, trimLength: 0);
        }

        public static string ApplyEnterPlan(string text, int caretAfterNewLine, CodeEnterPlan plan,
            out int newCaretIndex)
        {
            text ??= "";
            int caret = Clamp(value: caretAfterNewLine, min: 0, max: text.Length);
            string updated = text.Insert(startIndex: caret, value: plan.Indent + plan.Tail);
            newCaretIndex = caret + plan.Indent.Length;
            if (plan.TrimLength > 0
                && plan.TrimStart >= 0
                && plan.TrimStart + plan.TrimLength <= caret - 1
                && IsBlank(text: updated, from: plan.TrimStart, to: plan.TrimStart + plan.TrimLength))
            {
                updated = updated.Remove(startIndex: plan.TrimStart, count: plan.TrimLength);
                newCaretIndex -= plan.TrimLength;
            }

            return updated;
        }

        private static bool EndsBlock(string code)
        {
            string statement = code.TrimStart();
            if (statement is "pass" or "break" or "continue" or "return" or "raise") return true;

            return StartsWithKeyword(statement: statement, keyword: "return") ||
                   StartsWithKeyword(statement: statement, keyword: "raise");
        }

        private static bool StartsWithKeyword(string statement, string keyword)
        {
            return statement.Length > keyword.Length
                   && statement.StartsWith(value: keyword, comparisonType: StringComparison.Ordinal)
                   && !IsWordChar(c: statement[index: keyword.Length]);
        }

        private static string CodePartOfLine(string line, out bool endsInString)
        {
            endsInString = false;
            char quote = '\0';
            int quoteLength = 0;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[index: i];
                if (quote != '\0')
                {
                    if (c == '\\')
                    {
                        i++;
                        continue;
                    }

                    if (c == quote && (quoteLength == 1 || HasQuoteRun(text: line, index: i, quote: quote)))
                    {
                        i += quoteLength - 1;
                        quote = '\0';
                    }

                    continue;
                }

                if (c == '#') return line.Substring(startIndex: 0, length: i).TrimEnd();

                if (c is '\'' or '"')
                {
                    quote = c;
                    quoteLength = HasQuoteRun(text: line, index: i, quote: c) ? 3 : 1;
                    i += quoteLength - 1;
                }
            }

            endsInString = quote != '\0';
            return line.TrimEnd();
        }

        private static int LeadingIndentLength(string line)
        {
            int count = 0;
            while (count < line.Length && line[index: count] is ' ' or '\t') count++;

            return count;
        }

        private static bool IsBlank(string text, int from, int to)
        {
            for (int i = from; i < to; i++)
                if (text[index: i] != ' ' && text[index: i] != '\t')
                    return false;

            return true;
        }

        public static bool TryAlignBlockContinuation(string text, int selStart, int selEnd,
            out string updatedText, out int newCaretIndex)
        {
            text ??= "";
            updatedText = text;
            newCaretIndex = Clamp(value: selEnd, min: 0, max: text.Length);
            if (selStart != selEnd) return false;

            int caret = Clamp(value: selStart, min: 0, max: text.Length);
            int lineStart = LineStartIndex(text: text, caretIndex: caret);
            string before = text.Substring(startIndex: lineStart, length: caret - lineStart);
            int indent = LeadingSpaces(line: before);
            string statement = before.Trim();
            string keyword = LeadingWord(statement: statement);
            string[] openers = keyword switch
            {
                "else" when statement == "else" => new[] { "if", "elif", "for", "while", "try", "except" },
                "finally" when statement == "finally" => new[] { "try", "except", "else" },
                "elif" when statement.Length > 4 => new[] { "if", "elif" },
                "except" => new[] { "try", "except" },
                _ => null
            };
            if (openers == null || !IsCodeAt(text: text, caretIndex: caret)) return false;

            int target = FindOpenerIndent(lines: text.Split(separator: '\n'),
                insideString: LineStartsInsideString(text: text),
                row: LineIndexFromCaret(text: text, caretIndex: caret), indent: indent, openers: openers);
            if (target < 0 || target == indent) return false;

            string aligned = new string(c: ' ', count: target) + before.Substring(startIndex: indent) + ":";
            updatedText = text.Substring(startIndex: 0, length: lineStart) + aligned +
                          text.Substring(startIndex: caret);
            newCaretIndex = lineStart + aligned.Length;
            return true;
        }

        private static int FindOpenerIndent(string[] lines, bool[] insideString, int row, int indent, string[] openers)
        {
            int bound = indent;
            for (int r = row - 1; r >= 0 && bound >= 0; r--)
            {
                string line = lines[r];
                string trimmed = line.Trim();

                if (trimmed.Length == 0 || trimmed[index: 0] == '#' || insideString[r]) continue;

                int own = LeadingSpaces(line: line);
                if (own > bound) continue;

                if (Array.IndexOf(array: openers, value: LeadingWord(statement: trimmed)) >= 0) return own;

                bound = own - 1;
            }

            return -1;
        }

        private static bool[] LineStartsInsideString(string text)
        {
            bool[] code = MarkCodePositions(text: text);
            List<bool> inside = new() { false };
            for (int i = 0; i < text.Length; i++)
                if (text[index: i] == '\n')
                    inside.Add(item: !code[i]);

            return inside.ToArray();
        }

        private static string LeadingWord(string statement)
        {
            int end = 0;
            while (end < statement.Length && IsWordChar(c: statement[index: end])) end++;

            return statement.Substring(startIndex: 0, length: end);
        }

        public static int LineFromCaret(string text, int caretIndex)
        {
            text ??= "";
            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);

            int line = 1;
            for (int i = 0; i < caretIndex; i++)
                if (text[index: i] == '\n')
                    line++;

            return line;
        }

        public static int CountLines(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return 1;

            int lines = 1;
            foreach (char c in text)
                if (c == '\n')
                    lines++;

            return lines;
        }

        public static string BuildGutterText(
            int totalLines,
            int? markerLine,
            int? errorLine = null,
            int? caretLine = null,
            CodeGutterPalette palette = default)
        {
            StringBuilder sb = new();
            for (int i = 1; i <= Math.Max(val1: 1, val2: totalLines); i++)
            {
                if (i > 1) sb.Append(value: '\n');

                sb.Append(value: BuildGutterLine(number: i, markerLine: markerLine, errorLine: errorLine,
                    caretLine: caretLine, palette: palette));
            }

            return sb.ToString();
        }

        public static string BuildGutterLine(
            int number,
            int? markerLine,
            int? errorLine = null,
            int? caretLine = null,
            CodeGutterPalette palette = default,
            bool hinted = false)
        {
            StringBuilder sb = new();
            if (errorLine.HasValue && errorLine.Value == number)
                AppendGutterNumber(sb: sb, number: number, colourHex: palette.ErrorHex, bold: true);
            else if (markerLine.HasValue && markerLine.Value == number)
                AppendGutterNumber(sb: sb, number: number, colourHex: palette.MarkerHex, bold: true);
            else if (hinted)
                AppendGutterNumber(sb: sb, number: number, colourHex: palette.HintHex, bold: true);
            else if (caretLine.HasValue && caretLine.Value == number)
                AppendGutterNumber(sb: sb, number: number, colourHex: palette.CaretHex, bold: false);
            else
                sb.Append(value: number);

            return sb.ToString();
        }

        private static void AppendGutterNumber(StringBuilder sb, int number, string colourHex, bool bold)
        {
            bool coloured = !string.IsNullOrEmpty(value: colourHex);
            if (coloured) sb.Append(value: "<color=").Append(value: colourHex).Append(value: '>');

            if (bold) sb.Append(value: "<b>");

            sb.Append(value: number);

            if (bold) sb.Append(value: "</b>");

            if (coloured) sb.Append(value: "</color>");
        }

        public static int CaretIndexAtPoint(string text, float x, float y, float lineHeight,
            Func<string, float> prefixWidth)
        {
            text ??= "";
            if (lineHeight <= 0f || prefixWidth == null || float.IsNaN(f: x) || float.IsNaN(f: y)) return text.Length;

            int row = y <= 0f ? 0 : (int)Math.Floor(d: y / lineHeight);
            if (row >= CountLines(text: text)) return text.Length;

            int start = 0;
            for (int i = 0; i < row; i++) start = text.IndexOf(value: '\n', startIndex: start) + 1;

            int end = text.IndexOf(value: '\n', startIndex: start);
            int length = (end < 0 ? text.Length : end) - start;
            if (x <= 0f || length == 0) return start;

            int low = 0;
            int high = length;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (prefixWidth(arg: text.Substring(startIndex: start, length: middle)) < x)
                    low = middle + 1;
                else
                    high = middle;
            }

            if (low == 0) return start;

            float right = prefixWidth(arg: text.Substring(startIndex: start, length: low));
            if (right < x) return start + length;

            float left = prefixWidth(arg: text.Substring(startIndex: start, length: low - 1));
            return start + (x - left <= right - x ? low - 1 : low);
        }

        public static void ChangedLineRange(
            IReadOnlyList<string> previous,
            IReadOnlyList<string> next,
            out int prefix,
            out int oldMiddle,
            out int newMiddle)
        {
            int oldCount = previous?.Count ?? 0;
            int newCount = next?.Count ?? 0;
            prefix = 0;
            while (prefix < oldCount && prefix < newCount
                                     && string.Equals(a: previous[index: prefix], b: next[index: prefix],
                                         comparisonType: StringComparison.Ordinal))
                prefix++;

            int suffix = 0;
            while (suffix < oldCount - prefix && suffix < newCount - prefix
                                              && string.Equals(a: previous[index: oldCount - 1 - suffix],
                                                  b: next[index: newCount - 1 - suffix],
                                                  comparisonType: StringComparison.Ordinal))
                suffix++;

            oldMiddle = oldCount - prefix - suffix;
            newMiddle = newCount - prefix - suffix;
        }

        public static int? TracebackLineFromOutput(string outputLine)
        {
            return ParseTracebackLine(outputLine: outputLine);
        }

        private static int? ParseTracebackLine(string outputLine)
        {
            if (string.IsNullOrEmpty(value: outputLine)) return null;
            int length = Math.Min(val1: outputLine.Length, val2: CodeEditorLimits.MaximumOutputCharacters);
            for (int index = 0; index < length; index++)
            {
                if (outputLine[index: index] != ':') continue;
                int start = index + 1;
                int end = start;
                while (end < length && end - start < 10 && outputLine[index: end] >= '0' &&
                       outputLine[index: end] <= '9') end++;
                if (end > start && end < length && outputLine[index: end] == ':' &&
                    int.TryParse(s: outputLine.Substring(startIndex: start, length: end - start),
                        result: out int line) && line > 0)
                    return line;
            }

            return null;
        }

        private const string OpenBrackets = "([{";

        private const string CloseBrackets = ")]}";

        public sealed class CodeMaskCache
        {
            private string _text;
            private bool[] _mask;

            public int MarkCount { get; private set; }

            internal bool[] Mask(string text)
            {
                if (_mask != null
                    && (ReferenceEquals(objA: text, objB: _text) ||
                        string.Equals(a: text, b: _text, comparisonType: StringComparison.Ordinal)))
                    return _mask;

                _text = text;
                _mask = MarkCodePositions(text: text);
                MarkCount++;
                return _mask;
            }
        }

        public static int MatchingBracketIndex(string text, int bracketIndex, CodeMaskCache cache = null)
        {
            if (string.IsNullOrEmpty(value: text) || bracketIndex < 0 || bracketIndex >= text.Length) return -1;

            char target = text[index: bracketIndex];
            int openKind = OpenBrackets.IndexOf(value: target);
            int closeKind = CloseBrackets.IndexOf(value: target);
            if (openKind < 0 && closeKind < 0) return -1;

            bool[] code = cache != null ? cache.Mask(text: text) : MarkCodePositions(text: text);
            if (!code[bracketIndex]) return -1;

            int step = openKind >= 0 ? 1 : -1;
            char opposite = openKind >= 0 ? CloseBrackets[index: openKind] : OpenBrackets[index: closeKind];
            int depth = 0;
            for (int i = bracketIndex; i >= 0 && i < text.Length; i += step)
            {
                if (!code[i]) continue;

                if (text[index: i] == target)
                {
                    depth++;
                }
                else if (text[index: i] == opposite)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }

            return -1;
        }

        public static bool TryFindBracketPair(
            string text,
            int caretIndex,
            out int first,
            out int second,
            CodeMaskCache cache = null)
        {
            first = -1;
            second = -1;
            if (string.IsNullOrEmpty(value: text)) return false;

            caretIndex = Clamp(value: caretIndex, min: 0, max: text.Length);
            for (int candidate = caretIndex - 1; candidate <= caretIndex; candidate++)
            {
                if (candidate < 0 || candidate >= text.Length) continue;

                int match = MatchingBracketIndex(text: text, bracketIndex: candidate, cache: cache);
                if (match >= 0)
                {
                    first = Math.Min(val1: candidate, val2: match);
                    second = Math.Max(val1: candidate, val2: match);
                    return true;
                }
            }

            return false;
        }

        internal static bool[] MarkCodePositions(string text)
        {
            text ??= "";
            bool[] code = new bool[text.Length];
            ScanCode(text: text, code: code, stopAt: -1);
            return code;
        }

        public static bool IsCodeAt(string text, int caretIndex)
        {
            text ??= "";
            return ScanCode(text: text, code: null, stopAt: Clamp(value: caretIndex, min: 0, max: text.Length));
        }

        private static bool ScanCode(string text, bool[] code, int stopAt)
        {
            int i = 0;
            while (i < text.Length)
            {
                if (stopAt >= 0 && i >= stopAt) return true;

                char c = text[index: i];

                if (c == '#')
                {
                    int commentStart = i;
                    while (i < text.Length && text[index: i] != '\n') i++;

                    if (stopAt > commentStart && stopAt <= i) return false;

                    continue;
                }

                if (c is '\'' or '"')
                {
                    int stringStart = i;
                    bool closed = false;
                    int quoteLength = HasQuoteRun(text: text, index: i, quote: c) ? 3 : 1;
                    i += quoteLength;
                    while (i < text.Length)
                    {
                        if (text[index: i] == '\\')
                        {
                            i += 2;
                            continue;
                        }

                        if (text[index: i] == c && (quoteLength == 1 || HasQuoteRun(text: text, index: i, quote: c)))
                        {
                            i += quoteLength;
                            closed = true;
                            break;
                        }

                        if (quoteLength == 1 && text[index: i] == '\n') break;

                        i++;
                    }

                    i = Math.Min(val1: i, val2: text.Length);
                    if (stopAt > stringStart && (closed ? stopAt < i : stopAt <= i)) return false;

                    continue;
                }

                if (code != null) code[i] = true;

                i++;
            }

            return true;
        }

        private static bool HasQuoteRun(string text, int index, char quote)
        {
            return index + 2 < text.Length && text[index: index + 1] == quote && text[index: index + 2] == quote;
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : value > max ? max : value;
        }

        private static long Clamp64(long value, long min, long max)
        {
            return value < min ? min : value > max ? max : value;
        }
    }
}
