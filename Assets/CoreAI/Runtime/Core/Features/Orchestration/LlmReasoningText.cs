using System;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>
    /// Splits model reasoning written into the answer text (<c>&lt;think&gt;R&lt;/think&gt;A</c>, an orphan
    /// <c>R&lt;/think&gt;A</c>, an unterminated <c>&lt;think&gt;R</c>) off the visible answer, with the same rules the
    /// streaming display filter (<see cref="ThinkBlockStreamFilter"/>) applies.
    /// <para>
    /// The rule it serves: reasoning never goes back to the model in a later turn. The orchestrator splits it at the
    /// moment a turn's final content is decided, so validation, the published command, the trace, the returned result
    /// and the history append all see the same clean answer, and the bytes stored for a message are the bytes every
    /// later request sends (a position-dependent strip, done again at every request, would rewrite the previous answer
    /// once per turn). The reasoning itself goes to its own channel (<see cref="LlmCompletionResult.ReasoningContent"/>,
    /// the turn trace).
    /// </para>
    /// </summary>
    public static class LlmReasoningText
    {
        /// <summary>
        /// The visible answer of <paramref name="content"/>, trimmed, with <paramref name="reasoning"/> set to the
        /// reasoning it carried (empty when none). Content without think tags is returned unchanged.
        /// </summary>
        public static string Split(string content, out string reasoning)
        {
            reasoning = "";
            if (string.IsNullOrEmpty(value: content) || !HasThinkTag(text: content)) return content ?? "";

            StringBuilder hidden = new();
            ThinkBlockStreamFilter filter = new() { ReasoningSink = span => hidden.Append(value: span) };
            string visible = (filter.ProcessChunk(chunk: content) + filter.Flush()).Trim();
            reasoning = hidden.ToString().Trim();
            return visible;
        }

        /// <summary>True when <paramref name="text"/> has an opening or closing think tag.</summary>
        public static bool HasThinkTag(string text)
        {
            return !string.IsNullOrEmpty(value: text) &&
                   (text.IndexOf(value: "<think", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf(value: "</think", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>
        /// <paramref name="existing"/> and <paramref name="addition"/> joined by a blank line (either may be empty), so
        /// the reasoning of several roundtrips or of the provider channel and inline tags reads as one record.
        /// </summary>
        public static string Append(string existing, string addition)
        {
            if (string.IsNullOrWhiteSpace(value: addition)) return existing ?? "";

            if (string.IsNullOrWhiteSpace(value: existing)) return addition.Trim();

            return existing.TrimEnd() + "\n\n" + addition.Trim();
        }
    }
}
