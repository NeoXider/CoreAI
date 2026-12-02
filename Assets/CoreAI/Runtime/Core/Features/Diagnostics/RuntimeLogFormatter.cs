using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// Renders engine log entries as compact text for a model or a debug client: one line per entry
    /// (<c>[seq] LEVEL message</c>), oldest first, identical consecutive entries folded into one line with
    /// <c>(xN)</c>. Over the character budget the NEWEST lines are kept and the first line says how many
    /// entries were left out.
    /// </summary>
    public static class RuntimeLogFormatter
    {
        /// <summary>Prefix of the first line when entries did not fit the budget.</summary>
        public const string OmittedMarkerPrefix = "...(+";

        /// <summary>Formats <paramref name="entries"/> within <paramref name="maxChars"/> characters.</summary>
        /// <param name="entries">Entries, oldest first.</param>
        /// <param name="maxChars">Hard cap on the returned text.</param>
        /// <param name="stackTraceLines">Stack trace lines kept per entry that has one; 0 drops them.</param>
        public static string Format(IReadOnlyList<RuntimeLogEntry> entries, int maxChars, int stackTraceLines = 0)
        {
            if (entries == null || entries.Count == 0 || maxChars <= 0) return "";

            List<(string Text, int Raw)> groups = new();
            for (int index = 0; index < entries.Count; index++)
            {
                RuntimeLogEntry first = entries[index: index];
                int end = index;
                while (end + 1 < entries.Count && entries[index: end + 1].Level == first.Level &&
                       string.Equals(a: entries[index: end + 1].Message, b: first.Message,
                           comparisonType: StringComparison.Ordinal))
                    end++;

                groups.Add(item: (
                    Line(first: first, last: entries[index: end], repeats: end - index + 1,
                        stackTraceLines: stackTraceLines), end - index + 1));
                index = end;
            }

            int[] rawBefore = new int[groups.Count + 1];
            for (int i = 0; i < groups.Count; i++) rawBefore[i + 1] = rawBefore[i] + groups[index: i].Raw;

            int kept = groups.Count;
            int used = 0;
            for (int i = groups.Count - 1; i >= 0; i--)
            {
                int cost = used + (used > 0 ? 1 : 0) + groups[index: i].Text.Length;
                int markerCost = rawBefore[i] > 0 ? Marker(omitted: rawBefore[i]).Length + 1 : 0;
                if (cost + markerCost > maxChars) break;

                used = cost;
                kept = i;
            }

            int omitted = rawBefore[kept];

            if (kept == groups.Count)
            {
                // WHY: not even the newest line fits; show its head rather than nothing.
                string newest = groups[index: groups.Count - 1].Text;
                int before = rawBefore[groups.Count - 1];
                string prefix = before > 0 ? Marker(omitted: before) + "\n" : "";
                int room = maxChars - prefix.Length;
                return room <= 0
                    ? ""
                    : prefix + newest.Substring(startIndex: 0, length: Math.Min(val1: newest.Length, val2: room));
            }

            StringBuilder text = new();
            if (omitted > 0) text.Append(value: Marker(omitted: omitted));

            for (int i = kept; i < groups.Count; i++)
            {
                if (text.Length > 0) text.Append(value: '\n');
                text.Append(value: groups[index: i].Text);
            }

            return text.ToString();
        }

        private static string Marker(int omitted)
        {
            return OmittedMarkerPrefix + omitted + " more)";
        }

        private static string Line(RuntimeLogEntry first, RuntimeLogEntry last, int repeats, int stackTraceLines)
        {
            StringBuilder line = new();
            line.Append(value: '[').Append(value: first.Sequence);
            if (repeats > 1) line.Append(value: '-').Append(value: last.Sequence);
            line.Append(value: "] ").Append(value: RuntimeLogLevels.Tag(level: first.Level)).Append(value: ' ')
                .Append(value: first.Message.Trim());
            if (repeats > 1) line.Append(value: " (x").Append(value: repeats).Append(value: ')');
            if (stackTraceLines > 0 && last.StackTrace.Length > 0)
            {
                string[] frames = last.StackTrace.Split(separator: '\n');
                int written = 0;
                foreach (string frame in frames)
                {
                    string trimmed = frame.Trim();
                    if (trimmed.Length == 0) continue;
                    line.Append(value: "\n    ").Append(value: trimmed);
                    if (++written >= stackTraceLines) break;
                }
            }

            return line.ToString();
        }
    }
}
