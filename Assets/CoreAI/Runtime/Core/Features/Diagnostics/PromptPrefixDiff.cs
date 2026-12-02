using System;
using System.Collections.Generic;
using System.Text;
using CoreAI.Ai;

namespace CoreAI.Diagnostics
{
    /// <summary>One labelled piece of a rendered request, in the order the provider receives it.</summary>
    public readonly struct PromptPrefixPart
    {
        /// <summary>Creates a part.</summary>
        /// <param name="label">What the part is, e.g. <c>tools</c>, <c>system prompt</c>, <c>message 3 (user)</c>.</param>
        /// <param name="text">The part's exact text.</param>
        public PromptPrefixPart(string label, string text)
        {
            Label = label ?? "";
            Text = text ?? "";
        }

        /// <summary>What the part is.</summary>
        public string Label { get; }

        /// <summary>The part's exact text.</summary>
        public string Text { get; }
    }

    /// <summary>
    /// How much of one request the next request repeats from its start: the part a provider's prompt cache can
    /// serve. Byte counts are UTF-8 bytes of <see cref="PromptPrefixDiff.Render"/>; tokens are estimated.
    /// </summary>
    public sealed class PromptPrefixComparison
    {
        /// <summary>UTF-8 bytes both renderings share from their start.</summary>
        public int CommonBytes { get; internal set; }

        /// <summary>Estimated tokens of the shared start.</summary>
        public int CommonTokens { get; internal set; }

        /// <summary>UTF-8 bytes of the earlier rendering.</summary>
        public int PreviousBytes { get; internal set; }

        /// <summary>UTF-8 bytes of the later rendering.</summary>
        public int NextBytes { get; internal set; }

        /// <summary>True when the later request starts with the whole earlier one (it only appended).</summary>
        public bool NextExtendsPrevious { get; internal set; }

        /// <summary>Index of the part of the later request where the difference starts, or -1 when none.</summary>
        public int PartIndex { get; internal set; } = -1;

        /// <summary>Label of that part, or empty.</summary>
        public string PartLabel { get; internal set; } = "";

        /// <summary>1-based line inside that part where the difference starts, or 0.</summary>
        public int Line { get; internal set; }

        /// <summary>1-based column on that line, or 0.</summary>
        public int Column { get; internal set; }

        /// <summary>The earlier request's text around the difference.</summary>
        public string PreviousExcerpt { get; internal set; } = "";

        /// <summary>The later request's text around the difference.</summary>
        public string NextExcerpt { get; internal set; } = "";

        /// <summary>
        /// One line for a person or an agent, e.g.
        /// <c>differs at byte 1,312 (system prompt, line 14, column 3): before "...", now "..."</c>.
        /// </summary>
        public string Describe()
        {
            string common = FormattableString.Invariant(
                $"common prefix {CommonBytes:N0} of {PreviousBytes:N0} bytes (~{CommonTokens:N0} tokens)");
            if (NextExtendsPrevious) return common + ": the later request only appends";

            if (PartIndex < 0) return common;

            return common + FormattableString.Invariant(
                       $"; differs at byte {CommonBytes:N0} ({PartLabel}, line {Line}, column {Column}): ") +
                   "before \"" + PreviousExcerpt + "\", now \"" + NextExcerpt + "\"";
        }
    }

    /// <summary>
    /// Measures prompt-prefix stability: renders a request as labelled parts in wire order and finds where the
    /// next request stops repeating the previous one. A provider's prompt cache (OpenAI prefix caching, a local
    /// server's slot reuse, Anthropic's cache breakpoints) can only serve the shared start, so the position of the
    /// first difference is what explains a cache miss. See <c>dev-docs/PROMPT_CACHING.md</c>.
    /// </summary>
    public static class PromptPrefixDiff
    {
        /// <summary>Characters of context shown on each side of a difference.</summary>
        public const int DefaultExcerptChars = 48;

        /// <summary>
        /// The rendering both sides are compared in: each part as a <c>[label]</c> line, its text and a newline.
        /// </summary>
        public static string Render(IReadOnlyList<PromptPrefixPart> parts)
        {
            StringBuilder text = new();
            if (parts == null) return "";

            foreach (PromptPrefixPart part in parts)
                text.Append(value: '[').Append(value: part.Label).Append(value: "]\n").Append(value: part.Text)
                    .Append(value: '\n');

            return text.ToString();
        }

        /// <summary>Compares two requests rendered as parts.</summary>
        /// <param name="previous">The earlier request.</param>
        /// <param name="next">The later request.</param>
        /// <param name="estimator">Token estimator for <see cref="PromptPrefixComparison.CommonTokens"/>; heuristic when null.</param>
        /// <param name="excerptChars">Characters of context shown on each side of the difference.</param>
        public static PromptPrefixComparison Compare(
            IReadOnlyList<PromptPrefixPart> previous,
            IReadOnlyList<PromptPrefixPart> next,
            ITokenEstimator estimator = null,
            int excerptChars = DefaultExcerptChars)
        {
            string before = Render(parts: previous);
            string after = Render(parts: next);
            int limit = Math.Min(val1: before.Length, val2: after.Length);
            int same = 0;
            while (same < limit && before[index: same] == after[index: same]) same++;

            // WHY: never split a surrogate pair, so the byte count is of whole characters.
            if (same > 0 && same < limit && char.IsHighSurrogate(c: before[index: same - 1])) same--;

            string common = before.Substring(startIndex: 0, length: same);
            PromptPrefixComparison result = new()
            {
                CommonBytes = Encoding.UTF8.GetByteCount(s: common),
                CommonTokens = (estimator ?? new HeuristicTokenEstimator()).EstimateText(text: common),
                PreviousBytes = Encoding.UTF8.GetByteCount(s: before),
                NextBytes = Encoding.UTF8.GetByteCount(s: after),
                NextExtendsPrevious = same == before.Length
            };
            if (result.NextExtendsPrevious) return result;

            LocateInParts(parts: next, offset: same, result: result);
            int excerpt = Math.Max(val1: 8, val2: excerptChars);
            result.PreviousExcerpt = Excerpt(text: before, at: same, chars: excerpt);
            result.NextExcerpt = Excerpt(text: after, at: same, chars: excerpt);
            return result;
        }

        private static void LocateInParts(IReadOnlyList<PromptPrefixPart> parts, int offset, PromptPrefixComparison result)
        {
            int start = 0;
            for (int index = 0; index < (parts?.Count ?? 0); index++)
            {
                PromptPrefixPart part = parts[index: index];
                int header = part.Label.Length + 3;
                int end = start + header + part.Text.Length + 1;
                if (offset < end || index == parts.Count - 1)
                {
                    result.PartIndex = index;
                    result.PartLabel = part.Label;
                    int inText = Math.Max(val1: 0, val2: Math.Min(val1: offset - start - header, val2: part.Text.Length));
                    int line = 1;
                    int lineStart = 0;
                    for (int i = 0; i < inText; i++)
                        if (part.Text[index: i] == '\n')
                        {
                            line++;
                            lineStart = i + 1;
                        }

                    result.Line = line;
                    result.Column = inText - lineStart + 1;
                    return;
                }

                start = end;
            }
        }

        private static string Excerpt(string text, int at, int chars)
        {
            if (at >= text.Length) return "(end)";

            int from = Math.Max(val1: 0, val2: at - chars / 2);
            int length = Math.Min(val1: chars, val2: text.Length - from);
            string slice = text.Substring(startIndex: from, length: length);
            return slice.Replace(oldValue: "\\", newValue: "\\\\").Replace(oldValue: "\n", newValue: "\\n")
                .Replace(oldValue: "\"", newValue: "\\\"");
        }
    }
}
