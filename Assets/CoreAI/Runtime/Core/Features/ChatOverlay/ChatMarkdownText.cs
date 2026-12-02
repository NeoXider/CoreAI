using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// Engine-free rules for chat answers written in Markdown, shared by every surface that shows them: the
    /// in-world overlay feed (<see cref="ToPlainText"/>), the optional Markdown renderer of the chat panel
    /// (<see cref="PrepareForRender"/>, streamed as stable blocks plus a live tail, see
    /// <see cref="FindStablePrefixLength"/>), and any other UI that shows model text.
    /// </summary>
    /// <remarks>
    /// Model text is untrusted and often incomplete while it streams. Every rule here is conservative: a construct it
    /// does not recognise stays as text, and no rule removes the words of an answer, only markers.
    /// </remarks>
    public static class ChatMarkdownText
    {
        /// <summary>Inserted after a <c>&lt;</c> so neither Markdown nor UI Toolkit rich text reads a tag there.</summary>
        public const char TagBreaker = '​';

        /// <summary>Shortest pause between two re-renders of a streaming answer.</summary>
        public const double MinStreamingRefreshSeconds = 0.08;

        /// <summary>Longest pause between two re-renders of a streaming answer.</summary>
        public const double MaxStreamingRefreshSeconds = 0.25;

        private const string Bullet = "• ";

        /// <summary>
        /// The words of a Markdown answer for a surface that shows plain text: emphasis, code and link markers,
        /// heading and quote prefixes, fence and rule lines and table delimiter rows are removed, bullets become
        /// <c>•</c>, code keeps its text, link text stays and the target goes. A marker still open at the end (an answer
        /// mid-stream) is dropped too. Text without Markdown is returned as is.
        /// </summary>
        public static string ToPlainText(string markdown)
        {
            if (string.IsNullOrEmpty(value: markdown)) return markdown ?? "";

            if (!ContainsMarkdownSyntax(text: markdown)) return markdown;

            List<string> lines = SplitLines(text: markdown);
            StringBuilder builder = new(capacity: markdown.Length);
            bool inFence = false;
            char fenceChar = '\0';
            int fenceLength = 0;
            int blankRun = 0;
            bool wroteLine = false;
            foreach (string line in lines)
            {
                string output;
                if (inFence)
                {
                    if (IsClosingFence(line: line, fenceChar: fenceChar, fenceLength: fenceLength))
                    {
                        inFence = false;
                        continue;
                    }

                    output = line;
                }
                else if (TryOpenFence(line: line, fenceChar: out fenceChar, fenceLength: out fenceLength,
                             indent: out _))
                {
                    inFence = true;
                    continue;
                }
                else if (IsThematicBreak(line: line) || IsSetextUnderline(line: line) ||
                         IsTableDelimiterRow(line: line))
                {
                    continue;
                }
                else
                {
                    output = PlainLine(line: line);
                }

                if (IsBlank(line: output))
                {
                    blankRun++;
                    if (blankRun > 1) continue;
                }
                else
                {
                    blankRun = 0;
                }

                if (wroteLine) builder.Append(value: '\n');

                builder.Append(value: output);
                wroteLine = true;
            }

            return builder.ToString();
        }

        /// <summary>
        /// Markdown that is safe to hand to a UI renderer.
        /// <list type="bullet">
        /// <item>Images become links (unless <paramref name="allowMedia"/>), so model text never makes the client fetch
        /// a URL by itself.</item>
        /// <item>Every <c>&lt;</c> that starts a tag (HTML or UI Toolkit rich text) gets <see cref="TagBreaker"/>, so
        /// raw HTML is shown instead of silently dropped and <c>&lt;size=…&gt;</c> cannot restyle the UI;
        /// <c>&lt;br&gt;</c> becomes a space; autolinks become ordinary links and the common entities are decoded,
        /// because renderers without those inline kinds drop them.</item>
        /// <item>A front-matter fence on the first line is defused, a fenced code block nested in a list item is
        /// lifted to the top level, and an unterminated fence is closed.</item>
        /// <item>When <paramref name="streaming"/>, markers that are open only because the answer is still arriving
        /// are hidden on the last line (see <see cref="ChatMarkdownInline.HideDangling"/>), and a lone block marker
        /// being typed (<c>#</c>, <c>-</c>, <c>---</c>, <c>1.</c>) waits for the next chunk.</item>
        /// </list>
        /// Code (fenced or inline) is never changed.
        /// </summary>
        public static string PrepareForRender(string markdown, bool streaming, bool allowMedia = false)
        {
            if (string.IsNullOrEmpty(value: markdown)) return "";

            List<string> lines = SplitLines(text: markdown);
            List<string> output = new(capacity: lines.Count + 2);
            bool inFence = false;
            char fenceChar = '\0';
            int fenceLength = 0;
            int fenceIndent = 0;
            int fenceOpenedAt = -1;
            int fenceClosedAt = -1;
            for (int index = 0; index < lines.Count; index++)
            {
                string line = lines[index: index];
                if (inFence)
                {
                    bool closes = IsClosingFence(line: line, fenceChar: fenceChar, fenceLength: fenceLength);
                    output.Add(item: Dedent(line: line, indent: fenceIndent));
                    if (closes)
                    {
                        inFence = false;
                        fenceClosedAt = output.Count - 1;
                        if (fenceIndent > 0 && index + 1 < lines.Count && !IsBlank(line: lines[index: index + 1]))
                            output.Add(item: "");
                    }

                    continue;
                }

                if (TryOpenFence(line: line, fenceChar: out fenceChar, fenceLength: out fenceLength,
                        indent: out fenceIndent))
                {
                    inFence = true;
                    // WHY: the renderer drops a code block nested in a list item, so an indented fence is lifted to
                    // the top level; the blank line ends the list before it.
                    if (fenceIndent > 0 && output.Count > 0 && !IsBlank(line: output[index: output.Count - 1]))
                        output.Add(item: "");

                    fenceOpenedAt = output.Count;
                    output.Add(item: Dedent(line: line, indent: fenceIndent));
                    continue;
                }

                output.Add(item: IsBlank(line: line) ? line : NeutralizeLine(line: line, allowMedia: allowMedia));
            }

            if (streaming && output.Count > 0)
            {
                int last = output.Count - 1;
                if (!inFence)
                {
                    if (last != fenceClosedAt) output[index: last] = HideDanglingLine(line: output[index: last]);
                }
                else if (last != fenceOpenedAt)
                {
                    output[index: last] = DropPartialFence(line: output[index: last], fenceChar: fenceChar);
                }
            }

            if (inFence) output.Add(item: new string(c: fenceChar, count: fenceLength));

            string result = string.Join(separator: "\n", values: output);
            return StartsWithFrontMatterFence(text: result) ? "\n" + result : result;
        }

        /// <summary>
        /// Length of the prefix of a streaming answer that is made of complete top-level blocks and will not change as
        /// more text arrives: it ends where the last block that follows a blank line starts, on a line that is itself
        /// complete. No boundary is placed inside an open code fence, before an indented line or before a list item (a
        /// list is never split), so the prefix renders the same on its own as inside the whole answer, and it only grows
        /// as the answer grows. 0 means the whole text is still open.
        /// </summary>
        public static int FindStablePrefixLength(string markdown)
        {
            if (string.IsNullOrEmpty(value: markdown)) return 0;

            int length = markdown.Length;
            int position = 0;
            int boundary = 0;
            bool inFence = false;
            bool previousBlank = false;
            char fenceChar = '\0';
            int fenceLength = 0;
            while (position < length)
            {
                int lineEnd = markdown.IndexOf(value: '\n', startIndex: position);
                bool complete = lineEnd >= 0;
                if (!complete) lineEnd = length;

                string line = markdown.Substring(startIndex: position, length: lineEnd - position)
                    .TrimEnd(trimChar: '\r');
                if (inFence)
                {
                    if (complete && IsClosingFence(line: line, fenceChar: fenceChar, fenceLength: fenceLength))
                        inFence = false;

                    previousBlank = false;
                }
                else if (IsBlank(line: line))
                {
                    previousBlank = true;
                }
                else
                {
                    // WHY complete lines only: until its newline arrives a line can still turn into a list item
                    // ("1" -> "1."), and a boundary that moves back would re-render the whole bubble.
                    if (previousBlank && complete && IsBoundaryLine(line: line)) boundary = position;

                    if (TryOpenFence(line: line, fenceChar: out char openedChar, fenceLength: out int openedLength,
                            indent: out _))
                    {
                        inFence = true;
                        fenceChar = openedChar;
                        fenceLength = openedLength;
                    }

                    previousBlank = false;
                }

                position = complete ? lineEnd + 1 : length;
            }

            return boundary;
        }

        /// <summary>
        /// How long a streaming answer may wait between two re-renders: short for a short open tail, longer as the
        /// tail that has to be re-rendered grows (bounded by <see cref="MinStreamingRefreshSeconds"/> and
        /// <see cref="MaxStreamingRefreshSeconds"/>).
        /// </summary>
        public static double StreamingRefreshSeconds(int pendingCharacters)
        {
            double seconds = MinStreamingRefreshSeconds + Math.Max(val1: 0, val2: pendingCharacters) / 20000d;
            return Math.Min(val1: MaxStreamingRefreshSeconds, val2: seconds);
        }

        /// <summary>
        /// Splits prepared Markdown into text segments and GitHub-style pipe tables (a header row, a delimiter row such
        /// as <c>|---|:--:|</c> with the same number of cells, then rows until a blank line). Tables inside code fences
        /// are not tables.
        /// </summary>
        public static IReadOnlyList<ChatMarkdownSegment> SplitTables(string markdown)
        {
            List<ChatMarkdownSegment> segments = new();
            if (string.IsNullOrEmpty(value: markdown)) return segments;

            if (markdown.IndexOf(value: '|') < 0)
            {
                segments.Add(item: ChatMarkdownSegment.ForMarkdown(markdown: markdown));
                return segments;
            }

            List<string> lines = SplitLines(text: markdown);
            List<string> pending = new();
            bool inFence = false;
            char fenceChar = '\0';
            int fenceLength = 0;
            for (int index = 0; index < lines.Count; index++)
            {
                string line = lines[index: index];
                if (inFence)
                {
                    pending.Add(item: line);
                    inFence = !IsClosingFence(line: line, fenceChar: fenceChar, fenceLength: fenceLength);
                    continue;
                }

                if (TryOpenFence(line: line, fenceChar: out fenceChar, fenceLength: out fenceLength, indent: out _))
                {
                    inFence = true;
                    pending.Add(item: line);
                    continue;
                }

                if (index + 1 < lines.Count &&
                    TryReadTableHeader(line: line, delimiterLine: lines[index: index + 1],
                        header: out List<string> header,
                        alignments: out List<ChatMarkdownTableAlignment> alignments))
                {
                    FlushMarkdown(pending: pending, segments: segments);
                    List<IReadOnlyList<string>> rows = new();
                    int row = index + 2;
                    while (row < lines.Count && !IsBlank(line: lines[index: row]) &&
                           lines[index: row].IndexOf(value: '|') >= 0 &&
                           !TryOpenFence(line: lines[index: row], fenceChar: out _, fenceLength: out _, indent: out _))
                    {
                        rows.Add(item: FitCells(cells: SplitTableCells(line: lines[index: row]), count: header.Count));
                        row++;
                    }

                    segments.Add(
                        item: ChatMarkdownSegment.ForTable(header: header, alignments: alignments, rows: rows));
                    index = row - 1;
                    continue;
                }

                pending.Add(item: line);
            }

            FlushMarkdown(pending: pending, segments: segments);
            return segments;
        }

        private static bool ContainsMarkdownSyntax(string text)
        {
            foreach (char value in text)
                switch (value)
                {
                    case '*':
                    case '_':
                    case '`':
                    case '~':
                    case '#':
                    case '>':
                    case '[':
                    case '<':
                    case '\\':
                    case '|':
                    case '-':
                    case '+':
                    case '=':
                        return true;
                }

            return false;
        }

        private static List<string> SplitLines(string text)
        {
            string normalized = text.IndexOf(value: '\r') >= 0
                ? text.Replace(oldValue: "\r\n", newValue: "\n").Replace(oldChar: '\r', newChar: '\n')
                : text;
            return new List<string>(collection: normalized.Split(separator: '\n'));
        }

        private static bool IsBlank(string line)
        {
            foreach (char value in line)
                if (!char.IsWhiteSpace(c: value))
                    return false;

            return true;
        }

        private static int LeadingWhitespace(string line)
        {
            int index = 0;
            while (index < line.Length && (line[index: index] == ' ' || line[index: index] == '\t')) index++;

            return index;
        }

        private static string Dedent(string line, int indent)
        {
            int remove = Math.Min(val1: indent, val2: LeadingWhitespace(line: line));
            return remove > 0 ? line.Substring(startIndex: remove) : line;
        }

        /// <summary>
        /// A code fence opener: three or more backticks or tildes (backtick info strings hold no backtick). Any
        /// indentation is accepted, because answers put fences inside list items.
        /// </summary>
        private static bool TryOpenFence(string line, out char fenceChar, out int fenceLength, out int indent)
        {
            fenceChar = '\0';
            fenceLength = 0;
            indent = LeadingWhitespace(line: line);
            int index = indent;
            if (index >= line.Length || (line[index: index] != '`' && line[index: index] != '~')) return false;

            char marker = line[index: index];
            int run = ChatMarkdownInline.RunLength(text: line, start: index, marker: marker);
            if (run < 3 || (marker == '`' && line.IndexOf(value: '`', startIndex: index + run) >= 0)) return false;

            fenceChar = marker;
            fenceLength = run;
            return true;
        }

        private static bool IsClosingFence(string line, char fenceChar, int fenceLength)
        {
            int index = LeadingWhitespace(line: line);
            int run = index < line.Length
                ? ChatMarkdownInline.RunLength(text: line, start: index, marker: fenceChar)
                : 0;
            if (run < fenceLength) return false;

            for (int rest = index + run; rest < line.Length; rest++)
                if (!char.IsWhiteSpace(c: line[index: rest]))
                    return false;

            return true;
        }

        private static string DropPartialFence(string line, char fenceChar)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) return line;

            foreach (char value in trimmed)
                if (value != fenceChar)
                    return line;

            return "";
        }

        private static bool IsThematicBreak(string line)
        {
            char marker = '\0';
            int count = 0;
            foreach (char value in line)
            {
                if (value == ' ' || value == '\t') continue;

                if (value != '-' && value != '*' && value != '_') return false;

                if (marker != '\0' && value != marker) return false;

                marker = value;
                count++;
            }

            return count >= 3;
        }

        private static bool IsSetextUnderline(string line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) return false;

            foreach (char value in trimmed)
                if (value != '=')
                    return false;

            return true;
        }

        private static bool IsTableDelimiterRow(string line)
        {
            if (line.IndexOf(value: '|') < 0 || line.IndexOf(value: '-') < 0) return false;

            List<string> cells = SplitTableCells(line: line);
            if (cells.Count == 0) return false;

            foreach (string cell in cells)
                if (!IsDelimiterCell(cell: cell))
                    return false;

            return true;
        }

        private static bool IsDelimiterCell(string cell)
        {
            string value = cell.Trim();
            int start = value.StartsWith(value: ":", comparisonType: StringComparison.Ordinal) ? 1 : 0;
            int end = value.EndsWith(value: ":", comparisonType: StringComparison.Ordinal) && value.Length > start
                ? value.Length - 1
                : value.Length;
            if (end - start < 1) return false;

            for (int index = start; index < end; index++)
                if (value[index: index] != '-')
                    return false;

            return true;
        }

        private static ChatMarkdownTableAlignment AlignmentOf(string cell)
        {
            string value = cell.Trim();
            bool left = value.StartsWith(value: ":", comparisonType: StringComparison.Ordinal);
            bool right = value.EndsWith(value: ":", comparisonType: StringComparison.Ordinal);
            if (left && right) return ChatMarkdownTableAlignment.Center;

            if (right) return ChatMarkdownTableAlignment.Right;

            return left ? ChatMarkdownTableAlignment.Left : ChatMarkdownTableAlignment.None;
        }

        private static bool TryReadTableHeader(string line, string delimiterLine, out List<string> header,
            out List<ChatMarkdownTableAlignment> alignments)
        {
            header = null;
            alignments = null;
            if (line.IndexOf(value: '|') < 0 || !IsTableDelimiterRow(line: delimiterLine) ||
                BlockPrefixLength(line: line) != LeadingWhitespace(line: line))
                return false;

            List<string> cells = SplitTableCells(line: line);
            List<string> delimiters = SplitTableCells(line: delimiterLine);
            if (cells.Count == 0 || cells.Count != delimiters.Count) return false;

            header = cells;
            alignments = new List<ChatMarkdownTableAlignment>(capacity: delimiters.Count);
            foreach (string delimiter in delimiters) alignments.Add(item: AlignmentOf(cell: delimiter));

            return true;
        }

        /// <summary>Cells of one table row: outer pipes removed, split on unescaped pipes outside code spans, trimmed.</summary>
        private static List<string> SplitTableCells(string line)
        {
            string row = line.Trim();
            if (row.StartsWith(value: "|", comparisonType: StringComparison.Ordinal))
                row = row.Substring(startIndex: 1);

            if (row.EndsWith(value: "|", comparisonType: StringComparison.Ordinal) &&
                !row.EndsWith(value: "\\|", comparisonType: StringComparison.Ordinal))
                row = row.Substring(startIndex: 0, length: row.Length - 1);

            List<string> cells = new();
            StringBuilder cell = new();
            for (int index = 0; index < row.Length; index++)
            {
                char value = row[index: index];
                if (value == '\\' && index + 1 < row.Length)
                {
                    cell.Append(value: value).Append(value: row[index: index + 1]);
                    index++;
                    continue;
                }

                if (value == '`')
                {
                    int run = ChatMarkdownInline.RunLength(text: row, start: index, marker: '`');
                    int close = ChatMarkdownInline.FindBacktickRun(text: row, from: index + run, run: run);
                    int end = close >= 0 ? close + run : index + run;
                    cell.Append(value: row, startIndex: index, count: end - index);
                    index = end - 1;
                    continue;
                }

                if (value == '|')
                {
                    cells.Add(item: cell.ToString().Trim());
                    cell.Clear();
                    continue;
                }

                cell.Append(value: value);
            }

            cells.Add(item: cell.ToString().Trim());
            return cells;
        }

        private static IReadOnlyList<string> FitCells(List<string> cells, int count)
        {
            while (cells.Count < count) cells.Add(item: "");

            if (cells.Count > count) cells.RemoveRange(index: count, count: cells.Count - count);

            return cells;
        }

        private static void FlushMarkdown(List<string> pending, List<ChatMarkdownSegment> segments)
        {
            if (pending.Count == 0) return;

            bool hasText = false;
            foreach (string line in pending) hasText |= !IsBlank(line: line);

            if (hasText)
                segments.Add(
                    item: ChatMarkdownSegment.ForMarkdown(markdown: string.Join(separator: "\n", values: pending)));

            pending.Clear();
        }

        /// <summary>
        /// Length of a line's block prefix: indentation, quote markers, then one list marker or heading marker.
        /// </summary>
        private static int BlockPrefixLength(string line)
        {
            int index = LeadingWhitespace(line: line);
            while (index < line.Length && line[index: index] == '>')
            {
                index++;
                while (index < line.Length && line[index: index] == ' ') index++;
            }

            if (index >= line.Length) return index;

            char marker = line[index: index];
            if ((marker == '-' || marker == '*' || marker == '+') && index + 1 < line.Length &&
                (line[index: index + 1] == ' ' || line[index: index + 1] == '\t'))
                return index + 2;

            int ordered = OrderedMarkerLength(line: line, start: index);
            if (ordered > 0 && index + ordered < line.Length && line[index: index + ordered] == ' ')
                return index + ordered + 1;

            if (marker == '#')
            {
                int run = ChatMarkdownInline.RunLength(text: line, start: index, marker: '#');
                if (run <= 6 && index + run < line.Length && line[index: index + run] == ' ') return index + run + 1;
            }

            return index;
        }

        /// <summary>Length of <c>12.</c> or <c>3)</c> at <paramref name="start"/>; 0 when there is none.</summary>
        private static int OrderedMarkerLength(string line, int start)
        {
            int index = start;
            while (index < line.Length && index - start < 9 && line[index: index] >= '0' &&
                   line[index: index] <= '9') index++;

            if (index == start || index >= line.Length ||
                (line[index: index] != '.' && line[index: index] != ')')) return 0;

            return index - start + 1;
        }

        private static bool IsListItemStart(string line)
        {
            int index = LeadingWhitespace(line: line);
            if (index >= line.Length) return false;

            char marker = line[index: index];
            if (marker == '-' || marker == '*' || marker == '+')
                return index + 1 >= line.Length || line[index: index + 1] == ' ' || line[index: index + 1] == '\t';

            int ordered = OrderedMarkerLength(line: line, start: index);
            return ordered > 0 && (index + ordered >= line.Length || line[index: index + ordered] == ' ');
        }

        private static bool IsBoundaryLine(string line)
        {
            return line.Length > 0 && !char.IsWhiteSpace(c: line[index: 0]) && !IsListItemStart(line: line);
        }

        private static string PlainLine(string line)
        {
            int indent = LeadingWhitespace(line: line);
            int index = indent;
            while (index < line.Length && line[index: index] == '>')
            {
                index++;
                while (index < line.Length && line[index: index] == ' ') index++;
            }

            string bullet = "";
            if (index < line.Length)
            {
                char marker = line[index: index];
                if ((marker == '-' || marker == '*' || marker == '+') && index + 1 < line.Length &&
                    (line[index: index + 1] == ' ' || line[index: index + 1] == '\t'))
                {
                    bullet = Bullet;
                    index += 2;
                }
                else if (marker == '#')
                {
                    int run = ChatMarkdownInline.RunLength(text: line, start: index, marker: '#');
                    if (run <= 6 && (index + run == line.Length || line[index: index + run] == ' '))
                    {
                        index = Math.Min(val1: line.Length, val2: index + run + 1);
                        return line.Substring(startIndex: 0, length: indent) +
                               ChatMarkdownInline.ToPlain(
                                   text: TrimClosingHashes(heading: line.Substring(startIndex: index)));
                    }
                }
            }

            string content = line.Substring(startIndex: index);
            if (content.TrimStart().StartsWith(value: "|", comparisonType: StringComparison.Ordinal))
            {
                List<string> cells = SplitTableCells(line: content);
                for (int cell = 0; cell < cells.Count; cell++)
                    cells[index: cell] = ChatMarkdownInline.ToPlain(text: cells[index: cell]);

                return line.Substring(startIndex: 0, length: indent) + bullet +
                       string.Join(separator: " | ", values: cells);
            }

            return line.Substring(startIndex: 0, length: indent) + bullet + ChatMarkdownInline.ToPlain(text: content);
        }

        private static string TrimClosingHashes(string heading)
        {
            string trimmed = heading.TrimEnd();
            int end = trimmed.Length;
            while (end > 0 && trimmed[index: end - 1] == '#') end--;

            if (end == trimmed.Length) return heading;

            return end == 0 || trimmed[index: end - 1] == ' '
                ? trimmed.Substring(startIndex: 0, length: end).TrimEnd()
                : heading;
        }

        private static string HideDanglingLine(string line)
        {
            if (IsBlank(line: line)) return line;

            if (IsBareBlockMarker(trimmed: line.Trim())) return "";

            int prefix = BlockPrefixLength(line: line);
            return line.Substring(startIndex: 0, length: prefix) +
                   ChatMarkdownInline.HideDangling(text: line.Substring(startIndex: prefix));
        }

        /// <summary>
        /// A line that is only the start of a block still being typed: hashes, a bullet, an ordered marker, or a run of
        /// rule/underline/emphasis characters. Rendered now it would flash as an empty heading, an empty item, or turn
        /// the paragraph above into a heading for one frame.
        /// </summary>
        private static bool IsBareBlockMarker(string trimmed)
        {
            if (trimmed.Length == 0) return false;

            if (OrderedMarkerLength(line: trimmed, start: 0) == trimmed.Length) return true;

            char first = trimmed[index: 0];
            if (first != '#' && first != '-' && first != '=' && first != '*' && first != '_' && first != '+' &&
                first != '~')
                return false;

            foreach (char value in trimmed)
                if (value != first && value != ' ')
                    return false;

            return first != '#' || trimmed.Length <= 6;
        }

        private static bool StartsWithFrontMatterFence(string text)
        {
            if (!text.StartsWith(value: "---", comparisonType: StringComparison.Ordinal)) return false;

            int index = 3;
            while (index < text.Length && (text[index: index] == ' ' || text[index: index] == '\t')) index++;

            return index == text.Length || text[index: index] == '\n';
        }

        /// <summary>
        /// Neutralises one line outside code: tag starts get <see cref="TagBreaker"/>, <c>&lt;br&gt;</c> becomes a
        /// space, autolinks become links, entities are decoded and, unless <paramref name="allowMedia"/>, the
        /// <c>!</c> of an image is dropped so it renders as a link.
        /// </summary>
        private static string NeutralizeLine(string line, bool allowMedia)
        {
            StringBuilder builder = null;
            int length = line.Length;
            for (int index = 0; index < length; index++)
            {
                char value = line[index: index];
                if (value == '`')
                {
                    int run = ChatMarkdownInline.RunLength(text: line, start: index, marker: '`');
                    int close = ChatMarkdownInline.FindBacktickRun(text: line, from: index + run, run: run);
                    int end = close >= 0 ? close + run : index + run;
                    builder?.Append(value: line, startIndex: index, count: end - index);
                    index = end - 1;
                    continue;
                }

                if (value == '\\' && index + 1 < length && line[index: index + 1] != '<')
                {
                    builder?.Append(value: line, startIndex: index, count: 2);
                    index++;
                    continue;
                }

                string replacement = null;
                int consumed = 1;
                if (value == '<')
                {
                    int autolinkEnd = ChatMarkdownInline.MatchAutolink(text: line, start: index);
                    if (autolinkEnd > index)
                    {
                        replacement =
                            AutolinkAsLink(target: line.Substring(startIndex: index + 1,
                                length: autolinkEnd - index - 2));
                        consumed = autolinkEnd - index;
                    }
                    else if (TryMatchBreakTag(line: line, start: index, end: out int breakEnd))
                    {
                        replacement = " ";
                        consumed = breakEnd - index;
                    }
                    else if (index + 1 < length && IsTagStart(value: line[index: index + 1]))
                    {
                        replacement = "<" + TagBreaker;
                    }
                }
                else if (value == '&')
                {
                    if (TryDecodeEntity(line: line, start: index, decoded: out string decoded, end: out int entityEnd))
                    {
                        replacement = decoded;
                        consumed = entityEnd - index;
                    }
                }
                else if (value == '!' && !allowMedia && index + 1 < length && line[index: index + 1] == '[')
                {
                    replacement = "";
                }

                if (replacement == null)
                {
                    builder?.Append(value: value);
                    continue;
                }

                if (builder == null)
                {
                    builder = new StringBuilder(capacity: length + 16);
                    builder.Append(value: line, startIndex: 0, count: index);
                }

                builder.Append(value: replacement);
                index += consumed - 1;
            }

            return builder?.ToString() ?? line;
        }

        private static bool IsTagStart(char value)
        {
            return (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z') || value == '/' ||
                   value == '!' || value == '?' || value == '#';
        }

        private static bool TryMatchBreakTag(string line, int start, out int end)
        {
            end = start;
            int index = start + 1;
            if (index + 1 >= line.Length || char.ToLowerInvariant(c: line[index: index]) != 'b' ||
                char.ToLowerInvariant(c: line[index: index + 1]) != 'r')
                return false;

            index += 2;
            while (index < line.Length && line[index: index] == ' ') index++;

            if (index < line.Length && line[index: index] == '/') index++;

            if (index >= line.Length || line[index: index] != '>') return false;

            end = index + 1;
            return true;
        }

        private static string AutolinkAsLink(string target)
        {
            bool email = target.IndexOf(value: ':') < 0 && target.IndexOf(value: '@') > 0;
            string destination = email ? "mailto:" + target : target;
            StringBuilder label = new(capacity: target.Length + 8);
            foreach (char value in target)
            {
                if (value == '\\' || value == '*' || value == '_' || value == '[' || value == ']' || value == '`' ||
                    value == '<' || value == '>' || value == '~')
                    label.Append(value: '\\');

                label.Append(value: value);
            }

            return "[" + label + "](<" + destination + ">)";
        }

        private static readonly Dictionary<string, char> NamedEntities = new(comparer: StringComparer.Ordinal)
        {
            { "amp", '&' },
            { "lt", '<' },
            { "gt", '>' },
            { "quot", '"' },
            { "apos", '\'' },
            { "nbsp", ' ' }
        };

        /// <summary>
        /// Decodes <c>&amp;amp;</c>-style named entities from a short list and numeric ones. The result is written as
        /// Markdown that shows the character literally (<c>\&amp;</c>, <c>\&gt;</c>, a broken tag start for <c>&lt;</c>).
        /// </summary>
        private static bool TryDecodeEntity(string line, int start, out string decoded, out int end)
        {
            decoded = null;
            end = start;
            int semicolon = line.IndexOf(value: ';', startIndex: start + 1);
            if (semicolon < 0 || semicolon - start > 10) return false;

            string name = line.Substring(startIndex: start + 1, length: semicolon - start - 1);
            int codePoint;
            if (NamedEntities.TryGetValue(key: name, value: out char named))
            {
                codePoint = named;
            }
            else if (name.Length > 1 && name[index: 0] == '#')
            {
                bool hex = name[index: 1] == 'x' || name[index: 1] == 'X';
                string digits = hex ? name.Substring(startIndex: 2) : name.Substring(startIndex: 1);
                bool parsed = hex
                    ? int.TryParse(s: digits, style: NumberStyles.AllowHexSpecifier,
                        provider: CultureInfo.InvariantCulture, result: out codePoint)
                    : int.TryParse(s: digits, style: NumberStyles.None, provider: CultureInfo.InvariantCulture,
                        result: out codePoint);
                if (!parsed || codePoint <= 0 || codePoint > 0x10FFFF || (codePoint >= 0xD800 && codePoint <= 0xDFFF))
                    return false;
            }
            else
            {
                return false;
            }

            if (codePoint == '<')
                decoded = "<" + TagBreaker;
            else if (codePoint < 128 && ChatMarkdownInline.IsAsciiPunctuation(value: (char)codePoint))
                decoded = "\\" + (char)codePoint;
            else if (codePoint < 32)
                return false;
            else
                decoded = char.ConvertFromUtf32(utf32: codePoint);

            end = semicolon + 1;
            return true;
        }
    }
}
