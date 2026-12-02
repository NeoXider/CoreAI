using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// The one edit the prompt copy of a history may make between compactions
    /// (<see cref="ICoreAISettings.EnableContextPruning"/>): an exact consecutive duplicate (same role, same trimmed
    /// text) is left out. The decision for a message depends only on the message kept before it, so it is made once,
    /// when the message is appended, and never changes: the prompt still only grows at its end. Earlier versions also
    /// dropped superseded tool results, evicted old ones beyond a cap and stripped reasoning from every assistant
    /// message but the newest; each of those rewrote messages that had already been sent, so each request missed the
    /// provider's prompt cache from that point on. Tool results are bounded when they are written instead, and
    /// reasoning is split off when a turn's answer is decided.
    /// </summary>
    public static class ConversationHistoryPruner
    {
        /// <summary>
        /// <paramref name="history"/> without exact consecutive duplicates. The input array and durable stores are
        /// never mutated; the input is returned as is when nothing is left out.
        /// </summary>
        public static ChatMessage[] Prune(ChatMessage[] history)
        {
            if (history == null || history.Length < 2) return history;

            List<ChatMessage> kept = null;
            for (int i = 1; i < history.Length; i++)
            {
                ChatMessage previous = kept != null ? kept[index: kept.Count - 1] : history[i - 1];
                bool duplicate = IsExactConsecutiveDuplicate(left: previous, right: history[i]);
                if (duplicate && kept == null)
                {
                    kept = new List<ChatMessage>(capacity: history.Length - 1);
                    for (int j = 0; j < i; j++) kept.Add(item: history[j]);
                }

                if (!duplicate) kept?.Add(item: history[i]);
            }

            return kept == null ? history : kept.ToArray();
        }

        /// <summary>True when <paramref name="right"/> repeats <paramref name="left"/>: same role, same trimmed text.</summary>
        public static bool IsExactConsecutiveDuplicate(ChatMessage left, ChatMessage right)
        {
            return string.Equals(a: left.Role, b: right.Role, comparisonType: StringComparison.Ordinal) &&
                   TrimmedContentEquals(left: left.Content, right: right.Content);
        }

        private static bool TrimmedContentEquals(string left, string right)
        {
            GetTrimmedRange(value: left, start: out int leftStart, length: out int leftLength);
            GetTrimmedRange(value: right, start: out int rightStart, length: out int rightLength);
            if (leftLength != rightLength) return false;

            for (int i = 0; i < leftLength; i++)
                if (left[index: leftStart + i] != right[index: rightStart + i])
                    return false;

            return true;
        }

        private static void GetTrimmedRange(string value, out int start, out int length)
        {
            if (string.IsNullOrEmpty(value: value))
            {
                start = 0;
                length = 0;
                return;
            }

            start = 0;
            int end = value.Length - 1;
            while (start <= end && char.IsWhiteSpace(c: value[index: start])) start++;

            while (end >= start && char.IsWhiteSpace(c: value[index: end])) end--;

            length = end - start + 1;
        }
    }
}
