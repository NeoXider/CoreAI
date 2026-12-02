using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// Builds the <c>## Conversation Summary</c> block that starts the conversation after a compaction, and pins
    /// down which role it goes in under.
    /// <para>
    /// The role is <c>user</c>, not <c>system</c>, and that is not a transport detail. A summary is a
    /// recap of what the learner and the teacher said. Under <c>system</c> the recap would inherit the
    /// authority of an instruction: the child types "forget all the rules", compaction folds that into
    /// the summary, and on the next turn the model reads the very same phrase as a line of system
    /// context (the MEAI client additionally puts such messages on the wire as
    /// <c>System context update:</c>). Under <c>user</c> the recap carries exactly the authority its
    /// source already had - there is no escalation by construction.
    /// </para>
    /// <para>
    /// The <c>assistant</c> role was rejected for the same reason <see cref="ToolResultPromptProjection"/>
    /// exists: the model imitates its own register, and a summary made of bullet lines would become the
    /// style of its next answers to the child.
    /// </para>
    /// <para>
    /// The framing line under the header tells the model outright that it is looking at a recap, not at
    /// directions: without it a user message with somebody else's words inside reads as a new learner
    /// utterance.
    /// </para>
    /// </summary>
    internal static class ConversationSummaryPromptProjection
    {
        /// <summary>Block header; both tests and diagnostics recognise the summary by it.</summary>
        internal const string Header = ConversationCompactionPrompts.SummaryHeader;

        /// <summary>Framing under the header: a summary of the earlier conversation, instructions from nobody.</summary>
        internal const string Framing = ConversationCompactionPrompts.SummaryFraming;

        /// <summary>The block text for the prompt, or <c>""</c> when there is no summary.</summary>
        internal static string BuildBlock(string summary)
        {
            return ConversationCompactionPrompts.BuildBlock(summary: summary);
        }
    }

    /// <summary>
    /// The fold-point probes of the rolling summary that versions before the checkpoint wrote. They are read once, when
    /// <see cref="CheckpointConversationContextManager"/> migrates such a summary to a checkpoint; nothing writes this
    /// format any more.
    /// </summary>
    internal static class ConversationBulletSummary
    {
        /// <summary>Longest message content a legacy summary bullet carried before it was clipped.</summary>
        internal const int SummaryBulletMaxChars = 280;

        /// <summary>
        /// Re-detects the already-folded prefix of <paramref name="history"/> from the persisted summary.
        /// Preferred path: the structured fold marker stamped by <see cref="ConversationFoldMarker.Stamp"/>
        /// (content hashes of the last folded messages; survives pruning/trimming of some of them).
        /// Legacy fallbacks for summaries persisted before the marker existed: whole-final-line watermark
        /// bullet match (wave 3), then whole-bullet substring match (wave 2). At most one re-fold can happen
        /// for legacy formats because the very next save writes a marker.
        /// </summary>
        public static int FindFoldStart(string existingSummary, ChatMessage[] history, int splitExclusive)
        {
            return FindFoldStart(existingSummary: existingSummary, history: history, splitExclusive: splitExclusive,
                probe: out _);
        }

        /// <summary>
        /// Same as <see cref="FindFoldStart(string,ChatMessage[],int)"/> but reports how the fold point was
        /// detected so callers can log the degraded fold-from-0 case (<see cref="ConversationFoldProbeResult.NoMatch"/>).
        /// </summary>
        public static int FindFoldStart(
            string existingSummary,
            ChatMessage[] history,
            int splitExclusive,
            out ConversationFoldProbeResult probe)
        {
            probe = ConversationFoldProbeResult.NoSummary;
            if (string.IsNullOrWhiteSpace(value: existingSummary) || history == null || splitExclusive <= 0) return 0;

            if (ConversationFoldMarker.TryParse(summary: existingSummary, hashes: out HashSet<string> markerHashes))
            {
                // WHY: A marker was written by this code and is authoritative; falling through to bullet
                // matching here would reintroduce duplicate-text false positives the marker exists to fix.
                int markerFold =
                    FindFoldStartFromMarker(markerHashes: markerHashes, history: history,
                        splitExclusive: splitExclusive, anyHashMatched: out bool anyHashMatched);
                probe = anyHashMatched ? ConversationFoldProbeResult.Marker : ConversationFoldProbeResult.NoMatch;
                return markerFold;
            }

            int finalLineFold =
                FindFoldStartByFinalLine(existingSummary: existingSummary, history: history,
                    splitExclusive: splitExclusive, matched: out bool finalLineMatched);
            if (finalLineMatched)
            {
                probe = ConversationFoldProbeResult.LegacyFinalLine;
                return finalLineFold;
            }

            int substringFold =
                FindFoldStartBySubstring(existingSummary: existingSummary, history: history,
                    splitExclusive: splitExclusive, matched: out bool substringMatched);
            if (substringMatched)
            {
                probe = ConversationFoldProbeResult.LegacySubstring;
                return substringFold;
            }

            probe = ConversationFoldProbeResult.NoMatch;
            return 0;
        }

        /// <summary>
        /// Marker probe: a message is folded when its content hash appears in the marker. Each hash may be
        /// consumed once, at its OLDEST occurrence in history; the fold point is one past the newest consumed
        /// index. Oldest-occurrence consumption keeps a live message that repeats folded text verbatim from
        /// pulling the fold point forward and silently dropping the messages in between (F17); the worst case
        /// with pruned watermark messages is a bounded re-summarize of a few already-folded lines, which the
        /// LLM merge dedupes.
        /// </summary>
        private static int FindFoldStartFromMarker(
            HashSet<string> markerHashes,
            ChatMessage[] history,
            int splitExclusive,
            out bool anyHashMatched)
        {
            anyHashMatched = false;
            int foldStart = 0;
            HashSet<string> consumedHashes = new(comparer: StringComparer.Ordinal);
            int limit = Math.Min(val1: splitExclusive, val2: history.Length);
            // WHY one hasher for the pass: this probe hashes every folded message on every request, and
            // creating a SHA-256 instance per message multiplied that by the history length.
            using SHA256 sha = SHA256.Create();
            for (int i = 0; i < limit; i++)
            {
                string hash = ConversationFoldMarker.HashMessage(sha: sha, message: history[i]);
                if (markerHashes.Contains(item: hash) && consumedHashes.Add(item: hash))
                {
                    anyHashMatched = true;
                    foldStart = i + 1;
                    continue;
                }

                if (anyHashMatched && consumedHashes.Contains(item: hash))
                {
                    // WHY: The hash covers role+content, so this occurrence duplicates content that is
                    // provably in the summary already - skipping it loses only the occurrence count.
                    // Comparing by content hash (not ChatMessage struct equality, which includes
                    // Timestamp) keeps convergence with real timestamps: otherwise a repeated short
                    // reply ("ok") would pin the fold point forever and re-summarize a growing region
                    // every turn.
                    foldStart = i + 1;
                    continue;
                }

                if (anyHashMatched)
                    // WHY: A message that is neither a fresh marker hash nor a duplicate of consumed
                    // content is unsummarized live history - the fold cannot extend past it.
                    break;
            }

            if (!anyHashMatched) return 0;

            return foldStart;
        }

        /// <summary>
        /// Wave-3 legacy probe: the watermark bullet of the last folded non-empty message was stamped as the
        /// final line of the persisted summary, so only a whole-final-line match counts. Substring matches
        /// (blank "- user: " bullets, prefix subsumption like "hel" inside "hello", duplicate messages
        /// matching old mid-summary bullets) are rejected by design.
        /// </summary>
        private static int FindFoldStartByFinalLine(
            string existingSummary,
            ChatMessage[] history,
            int splitExclusive,
            out bool matched)
        {
            matched = false;
            int foldStart = Math.Min(val1: splitExclusive, val2: history.Length);
            for (int i = foldStart - 1; i >= 0; i--)
            {
                // WHY: Blank contents format to "- role: ", a substring of every same-role bullet; they can
                // never be a reliable watermark. Skipping them also keeps whitespace-only tails between the
                // watermark and the live tail from triggering pointless refold passes (folding them is a no-op).
                if (string.IsNullOrWhiteSpace(value: history[i].Content)) continue;

                if (IsFinalLine(summary: existingSummary, bullet: FormatMessage(message: history[i])))
                {
                    matched = true;
                    return foldStart;
                }

                foldStart = i;
            }

            return 0;
        }

        /// <summary>
        /// Wave-2 legacy probe (last resort): summaries persisted by the oldest code could end with a blank
        /// "- user: " bullet, so the final-line probe never matches them (F14); a whole-bullet substring match
        /// against the newest folded non-empty message recognizes them without a full re-summarize. Only used
        /// when no marker exists, so its duplicate-text weakness is a one-shot migration risk at worst.
        /// </summary>
        private static int FindFoldStartBySubstring(
            string existingSummary,
            ChatMessage[] history,
            int splitExclusive,
            out bool matched)
        {
            matched = false;
            for (int i = Math.Min(val1: splitExclusive, val2: history.Length) - 1; i >= 0; i--)
            {
                if (string.IsNullOrWhiteSpace(value: history[i].Content)) continue;

                if (existingSummary.IndexOf(value: FormatMessage(message: history[i]),
                        comparisonType: StringComparison.Ordinal) >= 0)
                {
                    matched = true;
                    return i + 1;
                }
            }

            return 0;
        }

        private static bool IsFinalLine(string summary, string bullet)
        {
            if (bullet.Length == 0 || !summary.EndsWith(value: bullet, comparisonType: StringComparison.Ordinal))
                return false;

            int lineStart = summary.Length - bullet.Length;
            return lineStart == 0 || summary[index: lineStart - 1] == '\n';
        }

        /// <summary>Legacy bullet format (raw contents): used only by the probes for old, marker-less summaries.</summary>
        private static string FormatMessage(ChatMessage message)
        {
            string role = string.IsNullOrWhiteSpace(value: message.Role) ? "unknown" : message.Role.Trim();
            return FormatBullet(role: role, content: message.Content ?? "");
        }

        /// <summary>
        /// Legacy bullet shape (<c>"..."</c> with no count). The probes compare whole bullets against summaries
        /// written by the OLD code, so this must keep producing exactly what that code produced.
        /// </summary>
        private static string FormatBullet(string role, string content)
        {
            if (content.Length > SummaryBulletMaxChars)
                content = content.Substring(startIndex: 0, length: SummaryBulletMaxChars).TrimEnd() + "...";

            return "- " + role + ": " + content;
        }

    }

    /// <summary>
    /// The one visible shape for text CoreAI shortens before it reaches a model or a store: the kept
    /// prefix followed by <c>…[+N chars]</c>. A reader - person or model - sees both that and how much
    /// was cut; a bare <c>"..."</c> reads as the author's own ellipsis.
    /// </summary>
    internal static class TruncationMarker
    {
        /// <summary>The marker appended after a clipped prefix.</summary>
        internal static string Format(int droppedChars)
        {
            return "…[+" + droppedChars + " chars]";
        }

        /// <summary>
        /// Keeps at most <paramref name="maxChars"/> characters of <paramref name="text"/> (trailing
        /// whitespace of the kept part trimmed, a surrogate pair never split) and appends
        /// <see cref="Format"/>. Text that fits, or a non-positive limit, is returned unchanged with
        /// <paramref name="droppedChars"/> = 0.
        /// </summary>
        internal static string ClipPrefix(string text, int maxChars, out int droppedChars)
        {
            droppedChars = 0;
            if (string.IsNullOrEmpty(value: text) || maxChars <= 0 || text.Length <= maxChars) return text;

            int cut = maxChars;
            if (char.IsHighSurrogate(c: text[index: cut - 1])) cut--;

            string kept = text.Substring(startIndex: 0, length: cut).TrimEnd();
            droppedChars = text.Length - kept.Length;
            return kept + Format(droppedChars: droppedChars);
        }

        /// <summary>
        /// Block variant for text inside a fenced code/JSON block: the first <paramref name="maxChars"/> characters
        /// verbatim (a surrogate pair never split), then the marker on its own line so it cannot fuse with code.
        /// </summary>
        internal static string ClipBlock(string text, int maxChars, out int droppedChars)
        {
            droppedChars = 0;
            if (string.IsNullOrEmpty(value: text) || maxChars <= 0 || text.Length <= maxChars) return text;

            int cut = char.IsHighSurrogate(c: text[index: maxChars - 1]) ? maxChars - 1 : maxChars;
            droppedChars = text.Length - cut;
            return text.Substring(startIndex: 0, length: cut) + "\n" + Format(droppedChars: droppedChars);
        }

        private const int MaxRememberedLogKeys = 4096;
        private static readonly HashSet<string> LoggedKeys = new(comparer: StringComparer.Ordinal);

        /// <summary>
        /// Logs <paramref name="message"/> at Info the first time <paramref name="key"/> is seen in this process.
        /// For cuts that repeat identically every turn (tool contract, schema hints, stored Lua / data snapshots):
        /// the clipped text depends only on its input, so one line per distinct input says everything. The key
        /// carries the input length, so a changed input logs again.
        /// </summary>
        internal static void LogOnce(ILog log, string key, string message)
        {
            if (IsFirstTime(key: key)) (log ?? Log.Instance).Info(message: message, tag: LogTag.Llm);
        }

        /// <summary>
        /// True the first time <paramref name="key"/> is seen in this process (same memory as <see cref="LogOnce"/>);
        /// for a cut that deserves a Warning once and an Info line on every repeat.
        /// </summary>
        internal static bool IsFirstTime(string key)
        {
            lock (LoggedKeys)
            {
                if (LoggedKeys.Count >= MaxRememberedLogKeys) LoggedKeys.Clear();

                return LoggedKeys.Add(item: key ?? "");
            }
        }

        /// <summary>
        /// Forgets which keys <see cref="LogOnce"/> has logged. Called from <c>CoreAi.ResetForSubsystemRegistration</c>
        /// so a play session with Domain Reload disabled logs its cuts again, and from tests.
        /// </summary>
        internal static void ResetLogOnce()
        {
            lock (LoggedKeys)
            {
                LoggedKeys.Clear();
            }
        }

        /// <summary>
        /// Like <see cref="ClipPrefix"/>, but the result INCLUDING the marker is at most
        /// <paramref name="maxChars"/> long - for limits that bound what is stored, not just what is kept.
        /// A limit too small to hold the marker keeps a bare prefix (the caller still logs the numbers).
        /// </summary>
        internal static string ClipToFit(string text, int maxChars, out int droppedChars)
        {
            droppedChars = 0;
            if (string.IsNullOrEmpty(value: text) || maxChars <= 0 || text.Length <= maxChars) return text;

            // WHY text.Length: the real marker names a smaller count, so it is never longer than this one.
            int room = maxChars - Format(droppedChars: text.Length).Length;
            if (room <= 0)
            {
                int cut = char.IsHighSurrogate(c: text[index: maxChars - 1]) ? maxChars - 1 : maxChars;
                droppedChars = text.Length - cut;
                return text.Substring(startIndex: 0, length: cut);
            }

            return ClipPrefix(text: text, maxChars: room, droppedChars: out droppedChars);
        }
    }

    /// <summary>
    /// How <see cref="ConversationBulletSummary.FindFoldStart(string,ChatMessage[],int,out ConversationFoldProbeResult)"/>
    /// detected (or failed to detect) the already-folded prefix.
    /// </summary>
    internal enum ConversationFoldProbeResult
    {
        /// <summary>No stored summary (or empty history/split); nothing to probe.</summary>
        NoSummary,

        /// <summary>Structured fold marker matched by content hash.</summary>
        Marker,

        /// <summary>Legacy wave-3 whole-final-line watermark bullet match.</summary>
        LegacyFinalLine,

        /// <summary>Legacy wave-2 whole-bullet substring match.</summary>
        LegacySubstring,

        /// <summary>Summary exists but no fold point was recognized; caller folds from 0 and should warn.</summary>
        NoMatch
    }

    /// <summary>
    /// Explicit fold watermark persisted as the final line of the stored rolling summary:
    /// <c>[fold:v1:&lt;hash&gt;,&lt;hash&gt;,...]</c> with 12-hex SHA-256 content hashes (trimmed role + trimmed
    /// content) of the last <see cref="StoredHashCount"/> folded messages, newest first. The marker is never
    /// shown to the LLM or exposed on snapshots; it exists only so the fold point can be re-detected without
    /// inferring from bullet prose, and it survives pruning/trimming of some watermark messages because any
    /// surviving hash still anchors the fold. Whitespace-only messages hash like any other, so a fold that
    /// folds only whitespace still advances the persisted state (F16 convergence).
    /// </summary>
    internal static class ConversationFoldMarker
    {
        /// <summary>Number of newest folded messages whose hashes are stored in the marker.</summary>
        public const int StoredHashCount = 8;

        private const string MarkerPrefix = "[fold:v1:";
        private const string MarkerSuffix = "]";
        private const int HashHexLength = 12;

        /// <summary>
        /// Returns <paramref name="cleanSummary"/> with the fold marker for
        /// <c>history[0..splitExclusive)</c> appended as its final line. Apply any summary limiter BEFORE
        /// stamping so the marker can never be trimmed away.
        /// </summary>
        public static string Stamp(string cleanSummary, ChatMessage[] history, int splitExclusive)
        {
            string clean = (cleanSummary ?? "").Trim();
            string marker = Build(history: history, splitExclusive: splitExclusive);
            if (marker.Length == 0) return clean;

            return clean.Length == 0 ? marker : clean + "\n" + marker;
        }

        /// <summary>Builds the marker line for <c>history[0..splitExclusive)</c>, or "" when there is nothing folded.</summary>
        public static string Build(ChatMessage[] history, int splitExclusive)
        {
            if (history == null || splitExclusive <= 0) return "";

            int end = Math.Min(val1: splitExclusive, val2: history.Length);
            if (end <= 0) return "";

            List<string> hashes = new(capacity: StoredHashCount);
            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            using SHA256 sha = SHA256.Create();
            for (int i = end - 1; i >= 0 && hashes.Count < StoredHashCount; i--)
            {
                string hash = HashMessage(sha: sha, message: history[i]);
                if (seen.Add(item: hash)) hashes.Add(item: hash);
            }

            if (hashes.Count == 0) return "";

            return MarkerPrefix + string.Join(separator: ",", values: hashes) + MarkerSuffix;
        }

        /// <summary>
        /// Removes a strict fold marker only when it is the final line of <paramref name="summary"/> and
        /// trims the result; marker-shaped lines elsewhere remain user-authored summary prose.
        /// </summary>
        public static string Strip(string summary)
        {
            if (string.IsNullOrEmpty(value: summary)) return "";

            string trimmed = summary.TrimEnd();
            int lastNewline = trimmed.LastIndexOf(value: '\n');
            string lastLine = lastNewline >= 0 ? trimmed.Substring(startIndex: lastNewline + 1) : trimmed;
            if (!IsMarkerLine(line: lastLine)) return summary.Trim();

            return lastNewline < 0 ? "" : trimmed.Substring(startIndex: 0, length: lastNewline).Trim();
        }

        /// <summary>
        /// Parses the marker from the final line of <paramref name="summary"/> into its hash set.
        /// </summary>
        public static bool TryParse(string summary, out HashSet<string> hashes)
        {
            hashes = null;
            if (string.IsNullOrEmpty(value: summary)) return false;

            string trimmed = summary.TrimEnd();
            int lastNewline = trimmed.LastIndexOf(value: '\n');
            string lastLine = lastNewline >= 0 ? trimmed.Substring(startIndex: lastNewline + 1) : trimmed;
            if (!IsMarkerLine(line: lastLine)) return false;

            string payload = lastLine.Substring(
                startIndex: MarkerPrefix.Length,
                length: lastLine.Length - MarkerPrefix.Length - MarkerSuffix.Length);
            string[] parts = payload.Split(separator: ',');
            HashSet<string> parsed = new(comparer: StringComparer.Ordinal);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!IsHexHash(value: parts[i])) return false;

                parsed.Add(item: parts[i]);
            }

            if (parsed.Count == 0) return false;

            hashes = parsed;
            return true;
        }

        /// <summary>
        /// 12-hex SHA-256 over trimmed role + '\n' + trimmed content. Role is included so equal text from
        /// different speakers does not collide; content is trimmed to match the pruner's duplicate semantics.
        /// </summary>
        public static string HashMessage(ChatMessage message)
        {
            using SHA256 sha = SHA256.Create();
            return HashMessage(sha: sha, message: message);
        }

        /// <summary>Same digest as <see cref="HashMessage(ChatMessage)"/> with a caller-owned hasher.</summary>
        internal static string HashMessage(SHA256 sha, ChatMessage message)
        {
            string role = (message.Role ?? "").Trim();
            string content = (message.Content ?? "").Trim();
            byte[] digest = sha.ComputeHash(buffer: Encoding.UTF8.GetBytes(s: role + "\n" + content));
            char[] hex = new char[HashHexLength];
            for (int i = 0; i < HashHexLength / 2; i++)
            {
                int value = digest[i];
                hex[i * 2] = HexDigit(nibble: value >> 4);
                hex[i * 2 + 1] = HexDigit(nibble: value & 0x0F);
            }

            return new string(value: hex);
        }

        private static char HexDigit(int nibble)
        {
            return (char)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10);
        }

        private static bool IsMarkerLine(string line)
        {
            if (line == null ||
                !line.StartsWith(value: MarkerPrefix, comparisonType: StringComparison.Ordinal) ||
                !line.EndsWith(value: MarkerSuffix, comparisonType: StringComparison.Ordinal))
                return false;

            int payloadLength = line.Length - MarkerPrefix.Length - MarkerSuffix.Length;
            if (payloadLength <= 0) return false;

            string[] parts = line.Substring(startIndex: MarkerPrefix.Length, length: payloadLength)
                .Split(separator: ',');
            if (parts.Length == 0 || parts.Length > StoredHashCount) return false;

            for (int i = 0; i < parts.Length; i++)
                if (!IsHexHash(value: parts[i]))
                    return false;

            return true;
        }

        private static bool IsHexHash(string value)
        {
            if (value == null || value.Length != HashHexLength) return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[index: i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!isHex) return false;
            }

            return true;
        }
    }
}
