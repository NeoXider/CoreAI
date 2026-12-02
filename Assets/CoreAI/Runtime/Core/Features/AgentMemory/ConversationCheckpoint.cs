using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>
    /// The frozen state of a long conversation between two compactions: the summary a compaction wrote (never
    /// edited afterwards) and an anchor at the first stored message the prompt carries. A request sends
    /// <c>[tools + system] + [summary block] + [messages since the anchor]</c>, so between compactions it only grows
    /// at its end. The next compaction replaces the summary together with everything after it.
    /// <para>
    /// A fallback window (compaction failed or is switched off) moves the anchor forward and keeps the summary: the
    /// messages it skips are counted in <see cref="UnsummarizedMessages"/>, and the next successful compaction still
    /// summarizes them, so the window keeps them out of the prompt only until then.
    /// </para>
    /// <para>
    /// Persisted in <see cref="IConversationSummaryStore"/> as the summary text followed by one machine line
    /// (<see cref="Encode"/>); <see cref="StripMarker"/> removes it for display.
    /// </para>
    /// </summary>
    public sealed class ConversationCheckpoint
    {
        /// <summary>How many of the messages before the anchor its fingerprint hashes.</summary>
        public const int TailHashCount = 8;

        internal const string MarkerPrefix = "[checkpoint:v2:";
        private const string MarkerSuffix = "]";
        private const int HashHexLength = 12;
        private const int MaxErrorChars = 240;

        private readonly string[] _tailHashes;

        /// <summary>Creates a checkpoint; prefer <see cref="Capture"/>, which fingerprints the messages before the anchor.</summary>
        public ConversationCheckpoint(string summary, int anchorMessages, IReadOnlyList<string> tailHashes,
            long anchorTimestamp, int anchorTieCount, int unsummarizedMessages, long createdAtUnixSeconds,
            string lastCompactionError, long anchorSequence = 0, long coveredSequence = 0)
        {
            Summary = (summary ?? "").Trim();
            AnchorMessages = Math.Max(val1: 0, val2: anchorMessages);
            _tailHashes = tailHashes == null ? Array.Empty<string>() : new List<string>(collection: tailHashes).ToArray();
            AnchorTimestamp = anchorTimestamp;
            AnchorSequence = anchorSequence;
            CoveredSequence = coveredSequence;
            AnchorTieCount = Math.Max(val1: 0, val2: anchorTieCount);
            UnsummarizedMessages = Math.Max(val1: 0, val2: Math.Min(val1: unsummarizedMessages, val2: AnchorMessages));
            CreatedAtUnixSeconds = createdAtUnixSeconds;
            LastCompactionError = OneLine(text: lastCompactionError, maxChars: MaxErrorChars);
        }

        /// <summary>The summary the last compaction wrote; empty when only a fallback window exists.</summary>
        public string Summary { get; }

        /// <summary>Stored messages before the anchor when it was written (the prompt starts after them).</summary>
        public int AnchorMessages { get; }

        /// <summary>Content hashes of the messages right before the anchor, oldest first.</summary>
        public IReadOnlyList<string> TailHashes => _tailHashes;

        /// <summary>Timestamp of the message right before the anchor.</summary>
        public long AnchorTimestamp { get; }

        /// <summary>Durable transcript cursor of the last row before the window.</summary>
        public long AnchorSequence { get; }

        /// <summary>Durable transcript cursor of the last summarized row.</summary>
        public long CoveredSequence { get; }

        /// <summary>Messages before the anchor sharing <see cref="AnchorTimestamp"/>, counted back from the anchor.</summary>
        public int AnchorTieCount { get; }

        /// <summary>
        /// Messages right before the anchor that the summary does not cover: a fallback window skipped them. The next
        /// compaction folds them in; 0 without a window.
        /// </summary>
        public int UnsummarizedMessages { get; }

        /// <summary>When the summary (or the window) was written, Unix seconds.</summary>
        public long CreatedAtUnixSeconds { get; }

        /// <summary>Why the last compaction attempt failed; empty when it succeeded.</summary>
        public string LastCompactionError { get; }

        /// <summary>True when a fallback window keeps messages the summary does not cover out of the prompt.</summary>
        public bool HasFallbackWindow => UnsummarizedMessages > 0;

        /// <summary>
        /// A checkpoint whose prompt starts at <c>history[anchorMessages]</c>: fingerprints the messages before it so the
        /// anchor is found again after a restart, after identical messages repeat and after a bounded store evicted old
        /// ones.
        /// </summary>
        public static ConversationCheckpoint Capture(string summary, ChatMessage[] history, int anchorMessages,
            int unsummarizedMessages, long createdAtUnixSeconds, string lastCompactionError = "")
        {
            int end = Math.Max(val1: 0, val2: Math.Min(val1: anchorMessages, val2: history?.Length ?? 0));
            int gap = Math.Max(val1: 0, val2: Math.Min(val1: end, val2: unsummarizedMessages));
            List<string> tail = new(capacity: TailHashCount);
            long lastTimestamp = 0;
            int tie = 0;
            if (end > 0)
            {
                using SHA256 sha = SHA256.Create();
                for (int i = Math.Max(val1: 0, val2: end - TailHashCount); i < end; i++)
                    tail.Add(item: HashMessage(sha: sha, message: history[i]));

                lastTimestamp = history[end - 1].Timestamp;
                for (int i = end - 1; i >= 0 && history[i].Timestamp == lastTimestamp; i--) tie++;
            }

            return new ConversationCheckpoint(summary: summary, anchorMessages: end, tailHashes: tail,
                anchorTimestamp: lastTimestamp, anchorTieCount: tie, unsummarizedMessages: gap,
                createdAtUnixSeconds: createdAtUnixSeconds, lastCompactionError: lastCompactionError,
                anchorSequence: end > 0 ? history[end - 1].Sequence : 0,
                coveredSequence: end > gap ? history[end - gap - 1].Sequence : 0);
        }

        /// <summary>The stored form: the summary, then the anchor as its final line.</summary>
        public string Encode()
        {
            StringBuilder marker = new(capacity: 160);
            marker.Append(value: MarkerPrefix)
                .Append(value: "n=").Append(value: AnchorMessages.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ";h=").Append(value: string.Join(separator: ",", values: (IEnumerable<string>)_tailHashes))
                .Append(value: ";t=").Append(value: AnchorTimestamp.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ";c=").Append(value: AnchorTieCount.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ";u=").Append(value: UnsummarizedMessages.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ";at=").Append(value: CreatedAtUnixSeconds.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ";e=").Append(value: Uri.EscapeDataString(stringToEscape: LastCompactionError))
                .Append(value: ";s=").Append(value: AnchorSequence.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ";cs=").Append(value: CoveredSequence.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: MarkerSuffix);
            return Summary.Length == 0 ? marker.ToString() : Summary + "\n" + marker;
        }

        /// <summary>
        /// Reads a stored checkpoint. False for an empty store and for text written by the rolling summary of earlier
        /// versions (<see cref="IsLegacySummary"/> tells that case apart).
        /// </summary>
        public static bool TryDecode(string stored, out ConversationCheckpoint checkpoint)
        {
            checkpoint = null;
            if (string.IsNullOrWhiteSpace(value: stored)) return false;

            string trimmed = stored.TrimEnd();
            int lastNewline = trimmed.LastIndexOf(value: '\n');
            string lastLine = lastNewline >= 0 ? trimmed.Substring(startIndex: lastNewline + 1) : trimmed;
            if (!TryParseMarker(line: lastLine, fields: out Dictionary<string, string> fields)) return false;

            string summary = lastNewline >= 0 ? trimmed.Substring(startIndex: 0, length: lastNewline) : "";
            if (!TryInt(fields: fields, key: "n", value: out int anchor) ||
                !TryLong(fields: fields, key: "t", value: out long timestamp) ||
                !TryInt(fields: fields, key: "c", value: out int tie) ||
                !TryInt(fields: fields, key: "u", value: out int unsummarized) ||
                !TryLong(fields: fields, key: "at", value: out long createdAt) ||
                !fields.TryGetValue(key: "h", value: out string hashText) ||
                !fields.TryGetValue(key: "e", value: out string errorText))
                return false;

            string[] hashes = hashText.Length == 0
                ? Array.Empty<string>()
                : hashText.Split(separator: ',');
            if (hashes.Length > TailHashCount) return false;

            for (int i = 0; i < hashes.Length; i++)
                if (!IsHexHash(value: hashes[i]))
                    return false;

            string error;
            try
            {
                error = Uri.UnescapeDataString(stringToUnescape: errorText);
            }
            catch (UriFormatException)
            {
                return false;
            }

            checkpoint = new ConversationCheckpoint(summary: summary, anchorMessages: anchor, tailHashes: hashes,
                anchorTimestamp: timestamp, anchorTieCount: tie, unsummarizedMessages: unsummarized,
                createdAtUnixSeconds: createdAt, lastCompactionError: error,
                anchorSequence: TryLong(fields: fields, key: "s", value: out long sequence) ? sequence : 0,
                coveredSequence: TryLong(fields: fields, key: "cs", value: out long covered) ? covered : 0);
            return true;
        }

        /// <summary>
        /// True for stored text that is not a checkpoint: the rolling summary of earlier versions, with or without its
        /// fold marker. The context manager migrates it once to a checkpoint at the fold point it records.
        /// </summary>
        public static bool IsLegacySummary(string stored)
        {
            return !string.IsNullOrWhiteSpace(value: stored) && !TryDecode(stored: stored, checkpoint: out _);
        }

        /// <summary>
        /// The prose of stored summary text for display or estimates: the checkpoint line (or an earlier version's fold
        /// marker) removed when it is the final line.
        /// </summary>
        public static string StripMarker(string stored)
        {
            if (string.IsNullOrWhiteSpace(value: stored)) return "";

            return TryDecode(stored: stored, checkpoint: out ConversationCheckpoint checkpoint)
                ? checkpoint.Summary
                : ConversationFoldMarker.Strip(summary: stored);
        }

        /// <summary>The 12-hex content hash the anchor stores for <paramref name="message"/> (trimmed role and content).</summary>
        public static string HashMessage(ChatMessage message)
        {
            using SHA256 sha = SHA256.Create();
            return HashMessage(sha: sha, message: message);
        }

        internal static string HashMessage(SHA256 sha, ChatMessage message)
        {
            return ConversationFoldMarker.HashMessage(sha: sha, message: message);
        }

        private static bool TryParseMarker(string line, out Dictionary<string, string> fields)
        {
            fields = null;
            if (line == null || !line.StartsWith(value: MarkerPrefix, comparisonType: StringComparison.Ordinal) ||
                !line.EndsWith(value: MarkerSuffix, comparisonType: StringComparison.Ordinal))
                return false;

            string body = line.Substring(startIndex: MarkerPrefix.Length,
                length: line.Length - MarkerPrefix.Length - MarkerSuffix.Length);
            Dictionary<string, string> parsed = new(comparer: StringComparer.Ordinal);
            foreach (string pair in body.Split(separator: ';'))
            {
                int equals = pair.IndexOf(value: '=');
                if (equals <= 0) return false;

                string key = pair.Substring(startIndex: 0, length: equals);
                if (parsed.ContainsKey(key: key)) return false;

                parsed[key: key] = pair.Substring(startIndex: equals + 1);
            }

            fields = parsed;
            return true;
        }

        private static bool TryInt(Dictionary<string, string> fields, string key, out int value)
        {
            value = 0;
            return fields.TryGetValue(key: key, value: out string text) &&
                   int.TryParse(s: text, style: NumberStyles.Integer, provider: CultureInfo.InvariantCulture,
                       result: out value) && value >= 0;
        }

        private static bool TryLong(Dictionary<string, string> fields, string key, out long value)
        {
            value = 0;
            return fields.TryGetValue(key: key, value: out string text) &&
                   long.TryParse(s: text, style: NumberStyles.Integer, provider: CultureInfo.InvariantCulture,
                       result: out value);
        }

        private static bool IsHexHash(string value)
        {
            if (value == null || value.Length != HashHexLength) return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[index: i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }

            return true;
        }

        private static string OneLine(string text, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(value: text)) return "";

            string line = text.Replace(oldChar: '\r', newChar: ' ').Replace(oldChar: '\n', newChar: ' ').Trim();
            return line.Length <= maxChars ? line : line.Substring(startIndex: 0, length: maxChars);
        }
    }

    /// <summary>How <see cref="ConversationCheckpointAnchor.Resolve"/> found the anchor in the stored history.</summary>
    public enum ConversationAnchorMatch
    {
        /// <summary>No checkpoint: everything stored is sent.</summary>
        None = 0,

        /// <summary>At its recorded position: nothing was evicted since it was written.</summary>
        Position = 1,

        /// <summary>By timestamps: the store evicted its oldest messages and the anchor moved with them.</summary>
        Timestamp = 2,

        /// <summary>By the content fingerprint alone (the timestamps were not usable).</summary>
        Fingerprint = 3,

        /// <summary>Every message before the anchor was evicted: all stored messages are sent.</summary>
        Evicted = 4,

        /// <summary>Not found (the history was replaced under the summary): everything stored is sent.</summary>
        NotFound = 5,

        /// <summary>The store's durable row cursor located the boundary.</summary>
        Sequence = 6
    }

    /// <summary>Where a checkpoint's anchor is in a stored history.</summary>
    public readonly struct ConversationCheckpointPosition
    {
        /// <summary>Creates a position.</summary>
        public ConversationCheckpointPosition(int windowStart, int coveredEnd, ConversationAnchorMatch match)
        {
            WindowStart = windowStart;
            CoveredEnd = coveredEnd;
            Match = match;
        }

        /// <summary>Index of the first message the prompt carries.</summary>
        public int WindowStart { get; }

        /// <summary>
        /// Index of the first message the summary does not cover: <see cref="WindowStart"/> without a fallback window,
        /// earlier with one (the window's skipped messages still wait for the next compaction).
        /// </summary>
        public int CoveredEnd { get; }

        /// <summary>How the anchor was found.</summary>
        public ConversationAnchorMatch Match { get; }
    }

    /// <summary>
    /// Finds a <see cref="ConversationCheckpoint"/>'s anchor in the stored history. A bounded store drops its oldest
    /// messages and nothing else, and it keeps the append order, so the anchor is looked for in three ways, most
    /// exact first: at its recorded position (no eviction; repeated identical messages cannot confuse a position), by
    /// timestamps (eviction shifted every index by the same amount, and the messages before the anchor are not newer
    /// than it), and by the content fingerprint alone. Every way checks the fingerprint, so the anchor never lands
    /// after a different message.
    /// </summary>
    public static class ConversationCheckpointAnchor
    {
        /// <summary>Where <paramref name="checkpoint"/>'s anchor is in <paramref name="history"/>.</summary>
        public static ConversationCheckpointPosition Resolve(ConversationCheckpoint checkpoint, ChatMessage[] history)
        {
            if (checkpoint == null)
                return new ConversationCheckpointPosition(windowStart: 0, coveredEnd: 0,
                    match: ConversationAnchorMatch.None);

            if (checkpoint.AnchorSequence != 0 && history is { Length: > 0 } && history[0].Sequence != 0)
            {
                int sequenceEnd = EndAtSequence(history: history, sequence: checkpoint.AnchorSequence);
                return new ConversationCheckpointPosition(windowStart: sequenceEnd,
                    coveredEnd: Math.Min(val1: sequenceEnd,
                        val2: EndAtSequence(history: history, sequence: checkpoint.CoveredSequence)),
                    match: ConversationAnchorMatch.Sequence);
            }

            int windowStart = ResolveAnchor(checkpoint: checkpoint, history: history,
                match: out ConversationAnchorMatch match);
            int coveredEnd = Math.Max(val1: 0, val2: windowStart - checkpoint.UnsummarizedMessages);
            return new ConversationCheckpointPosition(windowStart: windowStart, coveredEnd: coveredEnd, match: match);
        }

        private static int EndAtSequence(ChatMessage[] history, long sequence)
        {
            if (sequence == 0) return 0;
            int index = 0;
            while (index < history.Length && history[index].Sequence <= sequence) index++;
            return index;
        }

        private static int ResolveAnchor(ConversationCheckpoint checkpoint, ChatMessage[] history,
            out ConversationAnchorMatch match)
        {
            int length = history?.Length ?? 0;
            int anchor = checkpoint.AnchorMessages;
            if (anchor <= 0)
            {
                match = ConversationAnchorMatch.Position;
                return 0;
            }

            if (length == 0)
            {
                match = ConversationAnchorMatch.Evicted;
                return 0;
            }

            if (checkpoint.AnchorSequence == 0 && history[0].Sequence != 0 && checkpoint.AnchorTimestamp > 0 &&
                history[0].Timestamp == checkpoint.AnchorTimestamp)
            {
                // WHY: A pre-cursor checkpoint over a bounded store cannot distinguish old and new rows in this second.
                match = ConversationAnchorMatch.NotFound;
                return 0;
            }

            using SHA256 sha = SHA256.Create();
            if (anchor <= length && TailMatches(sha: sha, history: history, end: anchor, checkpoint: checkpoint) &&
                TimestampFits(history: history, end: anchor, checkpoint: checkpoint))
            {
                match = ConversationAnchorMatch.Position;
                return anchor;
            }

            long stamp = checkpoint.AnchorTimestamp;
            if (stamp > 0 && IsMonotonic(history: history))
            {
                int older = 0;
                while (older < length && history[older].Timestamp < stamp) older++;

                int same = older;
                while (same < length && history[same].Timestamp == stamp) same++;

                if (older > 0)
                {
                    // WHY exact: messages older than the anchor's own second survive, so none of that second's messages
                    // before the anchor were evicted (eviction takes the oldest first) and the tie count is complete.
                    int end = older + Math.Min(val1: checkpoint.AnchorTieCount, val2: same - older);
                    if (TailMatches(sha: sha, history: history, end: end, checkpoint: checkpoint))
                    {
                        match = ConversationAnchorMatch.Timestamp;
                        return end;
                    }
                }
                else
                {
                    for (int end = Math.Min(val1: checkpoint.AnchorTieCount, val2: same); end >= 1; end--)
                        if (TailMatches(sha: sha, history: history, end: end, checkpoint: checkpoint))
                        {
                            match = ConversationAnchorMatch.Timestamp;
                            return end;
                        }

                    if (same == 0)
                    {
                        match = ConversationAnchorMatch.Evicted;
                        return 0;
                    }
                }
            }

            for (int end = Math.Min(val1: anchor, val2: length); end >= 1; end--)
                if (TailMatches(sha: sha, history: history, end: end, checkpoint: checkpoint))
                {
                    match = ConversationAnchorMatch.Fingerprint;
                    return end;
                }

            match = ConversationAnchorMatch.NotFound;
            return 0;
        }

        /// <summary>
        /// The messages before the anchor that are still stored end at <paramref name="end"/>: the fingerprint's last
        /// <c>min(TailHashCount, end)</c> hashes match the messages before it.
        /// </summary>
        private static bool TailMatches(SHA256 sha, ChatMessage[] history, int end, ConversationCheckpoint checkpoint)
        {
            IReadOnlyList<string> tail = checkpoint.TailHashes;
            if (tail.Count == 0 || end <= 0 || end > history.Length) return false;

            int compare = Math.Min(val1: tail.Count, val2: end);
            for (int j = 1; j <= compare; j++)
                if (!string.Equals(a: ConversationCheckpoint.HashMessage(sha: sha, message: history[end - j]),
                        b: tail[index: tail.Count - j], comparisonType: StringComparison.Ordinal))
                    return false;

            return true;
        }

        private static bool TimestampFits(ChatMessage[] history, int end, ConversationCheckpoint checkpoint)
        {
            if (checkpoint.AnchorTimestamp <= 0) return true;

            return history[end - 1].Timestamp == checkpoint.AnchorTimestamp &&
                   (end == history.Length || history[end].Timestamp >= checkpoint.AnchorTimestamp);
        }

        private static bool IsMonotonic(ChatMessage[] history)
        {
            for (int i = 0; i < history.Length; i++)
            {
                if (history[i].Timestamp <= 0) return false;

                if (i > 0 && history[i].Timestamp < history[i - 1].Timestamp) return false;
            }

            return true;
        }
    }
}
