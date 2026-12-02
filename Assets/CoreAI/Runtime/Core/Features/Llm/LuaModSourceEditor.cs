using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>What <see cref="LuaModSourceEditor.Replace"/> did with a mod's source.</summary>
    internal enum LuaModSourceEditStatus
    {
        /// <summary><c>old_text</c> was replaced; <see cref="LuaModSourceEdit.Source"/> is the new source.</summary>
        Applied = 0,

        /// <summary><c>old_text</c> occurs nowhere in the source, not even with CRLF line endings read as LF.</summary>
        NotFound = 1,

        /// <summary><c>old_text</c> occurs more than once and replacing every occurrence was not asked for.</summary>
        Ambiguous = 2,

        /// <summary><c>old_text</c> and <c>new_text</c> are the same text once line endings are ignored.</summary>
        NoChange = 3
    }

    /// <summary>The outcome of one <see cref="LuaModSourceEditor.Replace"/>.</summary>
    internal sealed class LuaModSourceEdit
    {
        public LuaModSourceEdit(LuaModSourceEditStatus status, string source, int occurrences,
            IReadOnlyList<int> lines, int firstLine, int lastLine, int totalLines, bool readCrlfAsLf)
        {
            Status = status;
            Source = source;
            Occurrences = occurrences;
            Lines = lines;
            FirstLine = firstLine;
            LastLine = lastLine;
            TotalLines = totalLines;
            ReadCrlfAsLf = readCrlfAsLf;
        }

        /// <summary>What happened.</summary>
        public LuaModSourceEditStatus Status { get; }

        /// <summary>The edited source when <see cref="Status"/> is <see cref="LuaModSourceEditStatus.Applied"/>; otherwise the source unchanged.</summary>
        public string Source { get; }

        /// <summary>How many times <c>old_text</c> was found (0 when not found).</summary>
        public int Occurrences { get; }

        /// <summary>
        /// 1-based line numbers for the model to look at: where each occurrence starts (Ambiguous), or the lines that
        /// hold the first line of <c>old_text</c> when the whole of it was not found (NotFound). At most
        /// <see cref="LuaModSourceEditor.MaxListedLines"/>.
        /// </summary>
        public IReadOnlyList<int> Lines { get; }

        /// <summary>Applied: the line of the edited source where the first replacement starts.</summary>
        public int FirstLine { get; }

        /// <summary>Applied: the line of the edited source where the last replacement ends.</summary>
        public int LastLine { get; }

        /// <summary>Applied: how many lines the edited source has; otherwise how many the source has.</summary>
        public int TotalLines { get; }

        /// <summary>True when <c>old_text</c> was found only after reading CRLF line endings as LF on both sides.</summary>
        public bool ReadCrlfAsLf { get; }
    }

    /// <summary>
    /// The text half of every partial edit an agent makes (<c>manage_mods edit</c>, an authored skill's document) and
    /// of <c>get_source</c> paging: line numbering and exact replacement in a
    /// mod's source, with no runtime involved. A line is the text up to and including its <c>\n</c>, so the lines of a
    /// source concatenate back to it exactly.
    /// </summary>
    /// <remarks>
    /// <c>old_text</c> must occur in the source exactly. When it does not, it is looked up once more with every CRLF
    /// read as LF on both sides: a source saved on Windows can hold CRLF while a model writes LF (or the reverse), and
    /// a correct edit must not be refused for that alone. <c>new_text</c> is always written in the line endings the
    /// source mostly uses, so an edit does not mix them. No other whitespace is ignored: indentation and spaces must
    /// match, because Lua strings and long comments can depend on them.
    /// </remarks>
    internal static class LuaModSourceEditor
    {
        /// <summary>Most line numbers a refusal lists.</summary>
        internal const int MaxListedLines = 10;

        /// <summary>The start index of every line; empty for an empty source. A final <c>\n</c> starts no new line.</summary>
        public static IReadOnlyList<int> LineStarts(string source)
        {
            string text = source ?? "";
            List<int> starts = new();
            if (text.Length == 0) return starts;

            starts.Add(item: 0);
            for (int index = 0; index < text.Length; index++)
                if (text[index: index] == '\n' && index + 1 < text.Length)
                    starts.Add(item: index + 1);

            return starts;
        }

        /// <summary>True when the two texts are the same once CRLF is read as LF.</summary>
        public static bool IsSameText(string left, string right)
        {
            return string.Equals(a: ToLf(text: left), b: ToLf(text: right), comparisonType: StringComparison.Ordinal);
        }

        /// <summary>
        /// Replaces <paramref name="oldText"/> with <paramref name="newText"/> in <paramref name="source"/>: the only
        /// occurrence, or every non-overlapping occurrence when <paramref name="replaceAll"/> is true.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="oldText"/> is null or empty.</exception>
        public static LuaModSourceEdit Replace(string source, string oldText, string newText, bool replaceAll)
        {
            if (string.IsNullOrEmpty(value: oldText))
                throw new ArgumentException(message: "old_text is empty.", paramName: nameof(oldText));

            string text = source ?? "";
            string replacementText = newText ?? "";
            if (IsSameText(left: oldText, right: replacementText))
                return new LuaModSourceEdit(status: LuaModSourceEditStatus.NoChange, source: text, occurrences: 0,
                    lines: Array.Empty<int>(), firstLine: 0, lastLine: 0,
                    totalLines: LineStarts(source: text).Count, readCrlfAsLf: false);

            List<int> starts = new();
            List<int> ends = new();
            FindExact(text: text, find: oldText, starts: starts, ends: ends);
            bool readCrlfAsLf = false;
            if (starts.Count == 0 && (oldText.IndexOf(value: '\r') >= 0 || text.IndexOf(value: '\r') >= 0))
            {
                FindReadingCrlfAsLf(text: text, find: oldText, starts: starts, ends: ends);
                readCrlfAsLf = starts.Count > 0;
            }

            if (starts.Count == 0)
                return new LuaModSourceEdit(status: LuaModSourceEditStatus.NotFound, source: text, occurrences: 0,
                    lines: LinesHolding(text: text, find: oldText), firstLine: 0,
                    lastLine: 0, totalLines: LineStarts(source: text).Count, readCrlfAsLf: false);

            if (starts.Count > 1 && !replaceAll)
                return new LuaModSourceEdit(status: LuaModSourceEditStatus.Ambiguous, source: text,
                    occurrences: starts.Count,
                    lines: LinesAt(text: text, starts: starts), firstLine: 0, lastLine: 0,
                    totalLines: LineStarts(source: text).Count, readCrlfAsLf: readCrlfAsLf);

            string replacement = InLineEndingsOf(source: text, text: replacementText);
            StringBuilder built =
                new(capacity: text.Length +
                              Math.Max(val1: 0, val2: replacement.Length - (ends[index: 0] - starts[index: 0])) *
                              starts.Count);
            int copied = 0;
            int firstStart = 0;
            int lastStart = 0;
            for (int index = 0; index < starts.Count; index++)
            {
                built.Append(value: text, startIndex: copied, count: starts[index: index] - copied);
                if (index == 0) firstStart = built.Length;

                lastStart = built.Length;
                built.Append(value: replacement);
                copied = ends[index: index];
            }

            built.Append(value: text, startIndex: copied, count: text.Length - copied);
            string edited = built.ToString();
            int totalLines = LineStarts(source: edited).Count;
            int firstLine = Math.Min(val1: LineAt(text: edited, index: firstStart),
                val2: Math.Max(val1: 1, val2: totalLines));
            int lastLine = replacement.Length == 0
                ? Math.Min(val1: LineAt(text: edited, index: lastStart), val2: Math.Max(val1: 1, val2: totalLines))
                : LineAt(text: edited, index: lastStart + replacement.Length - 1);
            return new LuaModSourceEdit(status: LuaModSourceEditStatus.Applied, source: edited,
                occurrences: starts.Count, lines: Array.Empty<int>(),
                firstLine: firstLine, lastLine: Math.Max(val1: firstLine, val2: lastLine), totalLines: totalLines,
                readCrlfAsLf: readCrlfAsLf);
        }

        private static string ToLf(string text)
        {
            return (text ?? "").Replace(oldValue: "\r\n", newValue: "\n");
        }

        private static void FindExact(string text, string find, List<int> starts, List<int> ends)
        {
            int from = 0;
            while (from <= text.Length - find.Length)
            {
                int at = text.IndexOf(value: find, startIndex: from, comparisonType: StringComparison.Ordinal);
                if (at < 0) return;

                starts.Add(item: at);
                ends.Add(item: at + find.Length);
                from = at + find.Length;
            }
        }

        /// <summary>
        /// Finds <paramref name="find"/> in an LF view of <paramref name="text"/> and maps every match back to the
        /// range it covers in the original, so a matched CRLF is replaced whole.
        /// </summary>
        private static void FindReadingCrlfAsLf(string text, string find, List<int> starts, List<int> ends)
        {
            StringBuilder view = new(capacity: text.Length);
            int[] original = new int[text.Length + 1];
            int index = 0;
            while (index < text.Length)
            {
                original[view.Length] = index;
                if (text[index: index] == '\r' && index + 1 < text.Length && text[index: index + 1] == '\n')
                {
                    view.Append(value: '\n');
                    index += 2;
                }
                else
                {
                    view.Append(value: text[index: index]);
                    index++;
                }
            }

            original[view.Length] = text.Length;
            string lfText = view.ToString();
            string lfFind = ToLf(text: find);
            if (lfFind.Length == 0) return;

            List<int> viewStarts = new();
            List<int> viewEnds = new();
            FindExact(text: lfText, find: lfFind, starts: viewStarts, ends: viewEnds);
            for (int match = 0; match < viewStarts.Count; match++)
            {
                starts.Add(item: original[viewStarts[index: match]]);
                ends.Add(item: original[viewEnds[index: match]]);
            }
        }

        /// <summary><paramref name="text"/> in CRLF when the source mostly uses CRLF, otherwise in LF.</summary>
        private static string InLineEndingsOf(string source, string text)
        {
            string lf = ToLf(text: text);
            int newlines = 0;
            int crlf = 0;
            for (int index = 0; index < source.Length; index++)
                if (source[index: index] == '\n')
                {
                    newlines++;
                    if (index > 0 && source[index: index - 1] == '\r') crlf++;
                }

            return crlf * 2 > newlines ? lf.Replace(oldValue: "\n", newValue: "\r\n") : lf;
        }

        /// <summary>1-based line of the character at <paramref name="index"/>.</summary>
        private static int LineAt(string text, int index)
        {
            int line = 1;
            int end = Math.Min(val1: index, val2: text.Length);
            for (int position = 0; position < end; position++)
                if (text[index: position] == '\n')
                    line++;

            return line;
        }

        private static IReadOnlyList<int> LinesAt(string text, List<int> starts)
        {
            List<int> lines = new(capacity: Math.Min(val1: starts.Count, val2: MaxListedLines));
            int line = 1;
            int position = 0;
            for (int match = 0; match < starts.Count && lines.Count < MaxListedLines; match++)
            {
                for (; position < starts[index: match]; position++)
                    if (text[index: position] == '\n')
                        line++;

                lines.Add(item: line);
            }

            return lines;
        }

        /// <summary>The lines that contain the first non-blank line of <paramref name="find"/>, trimmed.</summary>
        private static IReadOnlyList<int> LinesHolding(string text, string find)
        {
            string probe = "";
            foreach (string line in ToLf(text: find).Split(separator: '\n'))
                if (line.Trim().Length > 0)
                {
                    probe = line.Trim();
                    break;
                }

            List<int> lines = new();
            if (probe.Length == 0) return lines;

            string[] sourceLines = ToLf(text: text).Split(separator: '\n');
            for (int index = 0; index < sourceLines.Length && lines.Count < MaxListedLines; index++)
                if (sourceLines[index].IndexOf(value: probe, comparisonType: StringComparison.Ordinal) >= 0)
                    lines.Add(item: index + 1);

            return lines;
        }
    }
}
