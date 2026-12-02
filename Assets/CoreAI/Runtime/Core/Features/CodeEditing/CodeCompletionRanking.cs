using System;
using System.Collections.Generic;

namespace CoreAI.CodeEditing
{
    /// <summary>
    /// How well a candidate matches what was typed. Tiers, best first: exact-case prefix, case-insensitive
    /// prefix, camel-hump (<c>gs</c> -> <c>GetService</c>), subsequence.
    /// </summary>
    public static class CodeCompletionMatcher
    {
        public const int ExactCasePrefix = 0;
        public const int IgnoreCasePrefix = 1;
        public const int CamelHump = 2;
        public const int Subsequence = 3;
        public const int NoMatch = int.MaxValue;
        private const int MaximumFuzzyLength = 128;
        private const int MaximumCamelSteps = 2048;

        /// <summary>The match tier of <paramref name="candidate"/> for <paramref name="query"/>; gaps rank fuzzy matches.</summary>
        public static int Match(string candidate, string query, out int gaps)
        {
            gaps = 0;
            if (string.IsNullOrEmpty(value: candidate)) return NoMatch;
            if (string.IsNullOrEmpty(value: query)) return ExactCasePrefix;
            if (candidate.StartsWith(value: query, comparisonType: StringComparison.Ordinal)) return ExactCasePrefix;
            if (candidate.StartsWith(value: query, comparisonType: StringComparison.OrdinalIgnoreCase))
                return IgnoreCasePrefix;
            // WHY: one typed character fuzzily matches nearly every identifier; only prefixes are useful there.
            if (query.Length < 2 || candidate.Length > MaximumFuzzyLength || query.Length > candidate.Length)
                return NoMatch;
            int budget = MaximumCamelSteps;
            if (CamelMatches(candidate: candidate, query: query, queryIndex: 0, from: 0, previous: -1,
                    budget: ref budget)) return CamelHump;
            return SubsequenceMatches(candidate: candidate, query: query, gaps: out gaps) ? Subsequence : NoMatch;
        }

        /// <summary>
        /// A case-insensitive set of the characters in <paramref name="text"/> (letters, digits, '_', the rest folded):
        /// a candidate can only match a query whose mask bits it has all of.
        /// </summary>
        public static ulong CharacterMask(string text)
        {
            ulong mask = 0;
            if (text == null) return mask;
            foreach (char character in text)
            {
                char lower = char.ToLowerInvariant(c: character);
                int bit = lower >= 'a' && lower <= 'z' ? lower - 'a'
                    : lower >= '0' && lower <= '9' ? 26 + (lower - '0')
                    : lower == '_' ? 36
                    : 37 + lower % 27;
                mask |= 1UL << bit;
            }

            return mask;
        }

        /// <summary>True where an identifier word starts: the first letter, an upper-case hump, after '_' or a digit run.</summary>
        public static bool IsWordStart(string text, int index)
        {
            if (index <= 0) return true;
            char current = text[index: index];
            char previous = text[index: index - 1];
            if (previous == '_' && current != '_') return true;
            if (char.IsUpper(c: current))
                return !char.IsUpper(c: previous) ||
                       (index + 1 < text.Length && char.IsLower(c: text[index: index + 1]));
            return char.IsDigit(c: current) && !char.IsDigit(c: previous);
        }

        private static bool CamelMatches(string candidate, string query, int queryIndex, int from, int previous,
            ref int budget)
        {
            if (queryIndex == query.Length) return true;
            char wanted = char.ToLowerInvariant(c: query[index: queryIndex]);
            for (int index = from; index < candidate.Length; index++)
            {
                // WHY: backtracking is exponential on pathological input; a bounded search falls back to subsequence.
                if (--budget < 0) return false;
                bool continues = previous >= 0 && index == previous + 1;
                if (!continues && !IsWordStart(text: candidate, index: index)) continue;
                if (char.ToLowerInvariant(c: candidate[index: index]) != wanted) continue;
                if (CamelMatches(candidate: candidate, query: query, queryIndex: queryIndex + 1, from: index + 1,
                        previous: index, budget: ref budget)) return true;
            }

            return false;
        }

        private static bool SubsequenceMatches(string candidate, string query, out int gaps)
        {
            gaps = 0;
            int start = -1;
            char first = char.ToLowerInvariant(c: query[index: 0]);
            for (int index = 0; index < candidate.Length; index++)
                if (IsWordStart(text: candidate, index: index) &&
                    char.ToLowerInvariant(c: candidate[index: index]) == first)
                {
                    start = index;
                    break;
                }

            if (start < 0) return false;
            int position = start + 1;
            for (int queryIndex = 1; queryIndex < query.Length; queryIndex++)
            {
                char wanted = char.ToLowerInvariant(c: query[index: queryIndex]);
                int found = -1;
                for (int index = position; index < candidate.Length; index++)
                    if (char.ToLowerInvariant(c: candidate[index: index]) == wanted)
                    {
                        found = index;
                        break;
                    }

                if (found < 0) return false;
                gaps += found - position;
                position = found + 1;
            }

            return true;
        }
    }

    /// <summary>Remembers the most recently accepted labels; newer wins ties in the ranking. Bounded.</summary>
    public sealed class CodeCompletionRecency
    {
        public const int Capacity = 64;
        private readonly Dictionary<string, long> _stamps = new(comparer: StringComparer.Ordinal);
        private long _clock;

        public int Count => _stamps.Count;

        public void Note(string label)
        {
            if (string.IsNullOrEmpty(value: label)) return;
            _stamps[key: label] = ++_clock;
            if (_stamps.Count <= Capacity) return;
            string oldest = null;
            long oldestStamp = long.MaxValue;
            foreach (KeyValuePair<string, long> pair in _stamps)
                if (pair.Value < oldestStamp)
                {
                    oldestStamp = pair.Value;
                    oldest = pair.Key;
                }

            _stamps.Remove(key: oldest);
        }

        /// <summary>0 when never accepted; otherwise larger is more recent.</summary>
        public long StampOf(string label)
        {
            return label != null && _stamps.TryGetValue(key: label, value: out long stamp) ? stamp : 0;
        }

        public void Clear()
        {
            _stamps.Clear();
        }
    }

    /// <summary>Orders candidates by match tier, recency, fuzzy gaps, availability, priority and name.</summary>
    public static class CodeCompletionRanker
    {
        private readonly struct Ranked
        {
            public Ranked(CodeCompletionItem item, int tier, long stamp, int gaps)
            {
                Item = item;
                Tier = tier;
                Stamp = stamp;
                Gaps = gaps;
            }

            public CodeCompletionItem Item { get; }
            public int Tier { get; }
            public long Stamp { get; }
            public int Gaps { get; }
        }

        private static readonly Comparison<Ranked> Order = (left, right) =>
        {
            int compare = left.Tier.CompareTo(value: right.Tier);
            if (compare != 0) return compare;
            compare = right.Stamp.CompareTo(value: left.Stamp);
            if (compare != 0) return compare;
            compare = left.Gaps.CompareTo(value: right.Gaps);
            if (compare != 0) return compare;
            compare = left.Item.IsUnavailable.CompareTo(value: right.Item.IsUnavailable);
            if (compare != 0) return compare;
            compare = left.Item.SortPriority.CompareTo(value: right.Item.SortPriority);
            if (compare != 0) return compare;
            compare = string.Compare(strA: left.Item.FilterText, strB: right.Item.FilterText,
                comparisonType: StringComparison.OrdinalIgnoreCase);
            if (compare != 0) return compare;
            compare = string.CompareOrdinal(strA: left.Item.FilterText, strB: right.Item.FilterText);
            return compare != 0 ? compare : string.CompareOrdinal(strA: left.Item.Label, strB: right.Item.Label);
        };

        /// <summary>The best <paramref name="maxItems"/> matches of <paramref name="prefix"/>, best first.</summary>
        public static List<CodeCompletionItem> Rank(IReadOnlyList<CodeCompletionItem> items, string prefix,
            CodeCompletionRecency recency, int maxItems)
        {
            List<Ranked> ranked = new(capacity: items?.Count ?? 0);
            if (items != null)
                foreach (CodeCompletionItem item in items)
                {
                    int tier = CodeCompletionMatcher.Match(candidate: item.FilterText, query: prefix, gaps: out int gaps);
                    if (tier == CodeCompletionMatcher.NoMatch) continue;
                    ranked.Add(item: new Ranked(item: item, tier: tier, stamp: recency?.StampOf(label: item.Label) ?? 0,
                        gaps: gaps));
                }

            ranked.Sort(comparison: Order);
            int count = Math.Min(val1: ranked.Count, val2: Math.Max(val1: 1, val2: maxItems));
            List<CodeCompletionItem> result = new(capacity: count);
            for (int index = 0; index < count; index++) result.Add(item: ranked[index: index].Item);
            return result;
        }
    }
}
