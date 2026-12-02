using System;
using System.Collections.Generic;
using System.Globalization;

namespace CoreAI.Ai
{
    /// <summary>
    /// What a model id says once read by <see cref="LlmModelListArranger.Parse"/>: a router's vendor prefix, the family
    /// and tier, the version and an optional snapshot (a date or a revision). <see cref="Parsed"/> is false for an id of
    /// no known family or shape, <see cref="Specialized"/> true for a model that is not a chat model.
    /// </summary>
    public readonly struct LlmModelIdParts
    {
        public LlmModelIdParts(string id, string vendor, string family, string tier, int major, int minor,
            string snapshot, bool parsed, bool specialized)
        {
            Id = id ?? "";
            Vendor = vendor ?? "";
            Family = family ?? "";
            Tier = tier ?? "";
            Major = major;
            Minor = minor;
            Snapshot = snapshot ?? "";
            Parsed = parsed;
            Specialized = specialized;
        }

        /// <summary>The id as listed.</summary>
        public string Id { get; }

        /// <summary>A router's vendor prefix in lower case (<c>openai</c> of <c>openai/gpt-6-luna</c>); empty without one.</summary>
        public string Vendor { get; }

        /// <summary>The family from <see cref="LlmModelRanking.FamilyOrder"/>; empty when unparsed.</summary>
        public string Family { get; }

        /// <summary>The rest of the name, such as <c>sol</c>, <c>sonnet</c> or <c>o-mini</c>; empty for a bare version.</summary>
        public string Tier { get; }

        /// <summary>The major version; -1 when unparsed.</summary>
        public int Major { get; }

        /// <summary>The minor version; -1 when the id names none (<c>gpt-6-luna</c> reads as 6.0).</summary>
        public int Minor { get; }

        /// <summary>A dated or numbered snapshot (<c>20241022</c>, <c>001</c>); empty for the alias itself.</summary>
        public string Snapshot { get; }

        /// <summary>True when the family, a version and every part of the name were read.</summary>
        public bool Parsed { get; }

        /// <summary>True for a model that is not a chat model (<see cref="LlmModelRanking.SpecializedPrefixes"/>).</summary>
        public bool Specialized { get; }
    }

    /// <summary>A model list in display order: every id, and the ids shown while superseded ones are hidden.</summary>
    public sealed class LlmModelList
    {
        /// <summary>An empty list.</summary>
        public static readonly LlmModelList Empty = new(all: Array.Empty<string>(), visible: Array.Empty<string>());

        public LlmModelList(IReadOnlyList<string> all, IReadOnlyList<string> visible)
        {
            All = all ?? Array.Empty<string>();
            Visible = visible ?? All;
        }

        /// <summary>Every distinct id, in display order.</summary>
        public IReadOnlyList<string> All { get; }

        /// <summary>The ids shown by default, in display order: <see cref="All"/> without the superseded ones.</summary>
        public IReadOnlyList<string> Visible { get; }

        /// <summary>How many ids <see cref="Visible"/> leaves out (the N of "Show older models (N)").</summary>
        public int HiddenCount => All.Count - Visible.Count;
    }

    /// <summary>Arranges the model ids a server reports for a picker; replace it through <see cref="LlmModelLists.Arranger"/>.</summary>
    public interface ILlmModelListArranger
    {
        /// <summary>
        /// The distinct, non-empty ids of <paramref name="models"/> in display order. <paramref name="selectedModel"/>
        /// (the endpoint's current or saved model) is always among the visible ids when it is listed.
        /// </summary>
        LlmModelList Arrange(IEnumerable<string> models, string selectedModel = "");
    }

    /// <summary>
    /// The default arrangement. Chat models whose id it reads come first, grouped by router vendor and by family in
    /// <see cref="LlmModelRanking.FamilyOrder"/>, newest version first, then by tier rank
    /// (<see cref="LlmModelRanking.TierOrder"/>), then by name, an alias before its snapshots. Ids it cannot read
    /// follow alphabetically (in the server's order when it reads none, as a local server's file names), then models
    /// that are not chat models, alphabetically. With <see cref="HideSuperseded"/> on, an older version of the same
    /// vendor, family and tier, and a snapshot of a listed alias (or an older snapshot), are left out of
    /// <see cref="LlmModelList.Visible"/>; unread ids and special-purpose models never are. No provider is named in
    /// code: families, tiers and special-purpose prefixes are <see cref="Ranking"/> data.
    /// </summary>
    public sealed class LlmModelListArranger : ILlmModelListArranger
    {
        private LlmModelRanking _ranking;

        public LlmModelListArranger(LlmModelRanking ranking = null, bool hideSuperseded = true)
        {
            _ranking = ranking ?? LlmModelRanking.Default;
            HideSuperseded = hideSuperseded;
        }

        /// <summary>The ranking data; settable at runtime, read on every <see cref="Arrange"/>. Null restores the default.</summary>
        public LlmModelRanking Ranking
        {
            get => _ranking;
            set => _ranking = value ?? LlmModelRanking.Default;
        }

        /// <summary>Whether superseded ids are left out of <see cref="LlmModelList.Visible"/>; on by default, read on every call.</summary>
        public bool HideSuperseded { get; set; }

        /// <inheritdoc />
        public LlmModelList Arrange(IEnumerable<string> models, string selectedModel = "")
        {
            LlmModelRanking ranking = _ranking;
            List<LlmModelIdParts> parsed = new();
            List<string> unread = new();
            List<string> special = new();
            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            foreach (string model in models ?? Array.Empty<string>())
            {
                string id = model?.Trim();
                if (string.IsNullOrEmpty(value: id) || !seen.Add(item: id)) continue;

                LlmModelIdParts parts = Parse(id: id, ranking: ranking);
                if (parts.Specialized) special.Add(item: id);
                else if (parts.Parsed) parsed.Add(item: parts);
                else unread.Add(item: id);
            }

            Dictionary<string, int> vendorRank = new(comparer: StringComparer.Ordinal);
            foreach (LlmModelIdParts parts in parsed)
            {
                int family = FamilyIndex(family: parts.Family, ranking: ranking);
                if (!vendorRank.TryGetValue(key: parts.Vendor, value: out int best) || family < best)
                    vendorRank[key: parts.Vendor] = family;
            }

            parsed.Sort((left, right) => Compare(left: left, right: right, vendorRank: vendorRank, ranking: ranking));
            // WHY the server's order when nothing parses: a local server lists file names the user chose and ordered.
            if (parsed.Count > 0) unread.Sort(comparison: ByName);
            special.Sort(comparison: ByName);

            string selected = (selectedModel ?? "").Trim();
            HashSet<string> hidden = HideSuperseded
                ? Superseded(parsed: parsed, selected: selected)
                : new HashSet<string>(comparer: StringComparer.Ordinal);
            List<string> all = new(capacity: seen.Count);
            List<string> visible = new(capacity: seen.Count);
            foreach (LlmModelIdParts parts in parsed)
            {
                all.Add(item: parts.Id);
                if (!hidden.Contains(item: parts.Id)) visible.Add(item: parts.Id);
            }

            all.AddRange(collection: unread);
            all.AddRange(collection: special);
            visible.AddRange(collection: unread);
            visible.AddRange(collection: special);
            return new LlmModelList(all: all.AsReadOnly(), visible: visible.AsReadOnly());
        }

        /// <summary>Reads <paramref name="id"/> with <see cref="Ranking"/>.</summary>
        public LlmModelIdParts Parse(string id)
        {
            return Parse(id: id, ranking: _ranking);
        }

        private static LlmModelIdParts Parse(string id, LlmModelRanking ranking)
        {
            string text = (id ?? "").Trim();
            int slash = text.LastIndexOf(value: '/');
            string vendor = slash >= 0 ? text.Substring(startIndex: 0, length: slash).ToLowerInvariant() : "";
            string name = (slash >= 0 ? text.Substring(startIndex: slash + 1) : text).ToLowerInvariant();
            foreach (string prefix in ranking.SpecializedPrefixes)
                if (StartsWithWord(name: name, prefix: prefix))
                    return new LlmModelIdParts(id: text, vendor: vendor, family: "", tier: "", major: -1, minor: -1,
                        snapshot: "", parsed: false, specialized: true);

            LlmModelIdParts unread = new(id: text, vendor: vendor, family: "", tier: "", major: -1, minor: -1,
                snapshot: "", parsed: false, specialized: false);
            // WHY the tag joins the tier: a router's ":free" or a local ":8b" is another offering, not a snapshot.
            int colon = name.IndexOf(value: ':');
            string tag = colon >= 0 ? name.Substring(startIndex: colon + 1) : "";
            string[] tokens = (colon >= 0 ? name.Substring(startIndex: 0, length: colon) : name)
                .Split(separator: new[] { '-' });
            if (!TryReadFamily(token: tokens[0], ranking: ranking, family: out string family, rest: out string rest))
                return unread;

            int major = -1;
            int minor = -1;
            string snapshot = "";
            List<string> tier = new();
            bool afterVersion = false;
            if (rest.Length > 0)
            {
                if (!TryReadVersion(token: rest, major: out major, minor: out minor, suffix: out string suffix))
                    return unread;
                if (suffix.Length > 0) tier.Add(item: suffix);
                afterVersion = true;
            }

            for (int index = 1; index < tokens.Length; index++)
            {
                string token = tokens[index];
                bool wasAfterVersion = afterVersion;
                afterVersion = false;
                if (token.Length == 0) return unread;

                if (IsDate(token: token))
                {
                    snapshot = token;
                    continue;
                }

                if (index + 2 < tokens.Length && token.Length == 4 && tokens[index + 1].Length == 2 &&
                    tokens[index + 2].Length == 2 && IsDate(token: token + tokens[index + 1] + tokens[index + 2]))
                {
                    snapshot = token + tokens[index + 1] + tokens[index + 2];
                    index += 2;
                    continue;
                }

                if (token == "latest") continue;

                if (major < 0 && TryReadVersion(token: token, major: out major, minor: out minor,
                        suffix: out string suffix))
                {
                    if (suffix.Length > 0) tier.Add(item: suffix);
                    afterVersion = true;
                    continue;
                }

                if (wasAfterVersion && minor < 0 && token.Length <= 2 && IsDigits(text: token))
                {
                    minor = int.Parse(s: token, provider: CultureInfo.InvariantCulture);
                    continue;
                }

                if (major >= 0 && snapshot.Length == 0 && (token.Length == 3 || token.Length == 4) &&
                    IsDigits(text: token))
                {
                    snapshot = token;
                    continue;
                }

                if (IsLetters(text: token) || IsSize(token: token))
                {
                    tier.Add(item: token);
                    continue;
                }

                return unread;
            }

            if (major < 0) return unread;

            string tierName = string.Join(separator: "-", values: tier);
            if (tag.Length > 0) tierName += ":" + tag;
            return new LlmModelIdParts(id: text, vendor: vendor, family: family, tier: tierName, major: major,
                minor: minor, snapshot: snapshot, parsed: true, specialized: false);
        }

        private static int Compare(LlmModelIdParts left, LlmModelIdParts right, Dictionary<string, int> vendorRank,
            LlmModelRanking ranking)
        {
            int order = vendorRank[key: left.Vendor].CompareTo(value: vendorRank[key: right.Vendor]);
            if (order == 0) order = string.CompareOrdinal(strA: left.Vendor, strB: right.Vendor);
            if (order == 0)
                order = FamilyIndex(family: left.Family, ranking: ranking)
                    .CompareTo(value: FamilyIndex(family: right.Family, ranking: ranking));
            if (order == 0) order = right.Major.CompareTo(value: left.Major);
            if (order == 0)
                order = Math.Max(val1: right.Minor, val2: 0).CompareTo(value: Math.Max(val1: left.Minor, val2: 0));
            if (order == 0)
                order = TierRank(tier: left.Tier, ranking: ranking)
                    .CompareTo(value: TierRank(tier: right.Tier, ranking: ranking));
            if (order == 0) order = string.CompareOrdinal(strA: left.Tier, strB: right.Tier);
            if (order == 0)
                order = (left.Snapshot.Length == 0 ? 0 : 1).CompareTo(value: right.Snapshot.Length == 0 ? 0 : 1);
            if (order == 0) order = string.CompareOrdinal(strA: right.Snapshot, strB: left.Snapshot);
            return order != 0 ? order : ByName(left: left.Id, right: right.Id);
        }

        /// <summary>
        /// The superseded ids of a sorted list: per vendor, family and tier the newest version stays, with its alias, or
        /// its newest snapshot when no alias is listed. The selected id always stays.
        /// </summary>
        private static HashSet<string> Superseded(List<LlmModelIdParts> parsed, string selected)
        {
            HashSet<string> hidden = new(comparer: StringComparer.Ordinal);
            Dictionary<string, LlmModelIdParts> kept = new(comparer: StringComparer.Ordinal);
            foreach (LlmModelIdParts parts in parsed)
            {
                // WHY the first one per key is kept: the sort puts the newest version first, its alias before its
                // snapshots and the newest snapshot first.
                string key = parts.Vendor + "\n" + parts.Family + "\n" + parts.Tier;
                if (!kept.ContainsKey(key: key))
                {
                    kept[key: key] = parts;
                    continue;
                }

                if (!string.Equals(a: parts.Id, b: selected, comparisonType: StringComparison.OrdinalIgnoreCase))
                    hidden.Add(item: parts.Id);
            }

            return hidden;
        }

        private static bool TryReadFamily(string token, LlmModelRanking ranking, out string family, out string rest)
        {
            family = "";
            rest = "";
            foreach (string candidate in ranking.FamilyOrder)
            {
                if (candidate.Length <= family.Length || !token.StartsWith(value: candidate,
                        comparisonType: StringComparison.Ordinal)) continue;

                string after = token.Substring(startIndex: candidate.Length);
                if (after.Length > 0 && !char.IsDigit(c: after[index: 0])) continue;

                family = candidate;
                rest = after;
            }

            return family.Length > 0;
        }

        /// <summary><c>6</c>, <c>6.2</c>, <c>2.5</c>, or <c>4o</c> (version 4, the letters join the tier).</summary>
        private static bool TryReadVersion(string token, out int major, out int minor, out string suffix)
        {
            major = -1;
            minor = -1;
            suffix = "";
            int index = 0;
            while (index < token.Length && char.IsDigit(c: token[index: index])) index++;
            if (index == 0 || index > 3) return false;

            int majorEnd = index;
            int minorValue = -1;
            if (index < token.Length && token[index: index] == '.')
            {
                int start = ++index;
                while (index < token.Length && char.IsDigit(c: token[index: index])) index++;
                if (index == start || index - start > 3) return false;

                minorValue = int.Parse(s: token.Substring(startIndex: start, length: index - start),
                    provider: CultureInfo.InvariantCulture);
            }

            string letters = token.Substring(startIndex: index);
            if (letters.Length > 2 || (letters.Length > 0 && !IsLetters(text: letters))) return false;

            major = int.Parse(s: token.Substring(startIndex: 0, length: majorEnd), provider: CultureInfo.InvariantCulture);
            minor = minorValue;
            suffix = letters;
            return true;
        }

        private static int FamilyIndex(string family, LlmModelRanking ranking)
        {
            for (int index = 0; index < ranking.FamilyOrder.Count; index++)
                if (string.Equals(a: ranking.FamilyOrder[index: index], b: family,
                        comparisonType: StringComparison.Ordinal))
                    return index;

            return int.MaxValue;
        }

        /// <summary>The best rank of the tier's words in <see cref="LlmModelRanking.TierOrder"/>; unranked tiers come last.</summary>
        private static int TierRank(string tier, LlmModelRanking ranking)
        {
            int best = int.MaxValue;
            foreach (string word in tier.Split(separator: new[] { '-', ':' }))
                for (int index = 0; index < ranking.TierOrder.Count && index < best; index++)
                    if (string.Equals(a: ranking.TierOrder[index: index], b: word,
                            comparisonType: StringComparison.Ordinal))
                        best = index;

            return best;
        }

        private static int ByName(string left, string right)
        {
            int byName = StringComparer.OrdinalIgnoreCase.Compare(x: left, y: right);
            return byName != 0 ? byName : StringComparer.Ordinal.Compare(x: left, y: right);
        }

        internal static bool StartsWithWord(string name, string prefix)
        {
            if (!name.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal)) return false;

            if (name.Length == prefix.Length) return true;

            char next = name[index: prefix.Length];
            return next == '-' || next == '.' || next == '_' || next == ':' || char.IsDigit(c: next);
        }

        private static bool IsDate(string token)
        {
            return token.Length == 8 && IsDigits(text: token) &&
                   DateTime.TryParseExact(s: token, format: "yyyyMMdd", provider: CultureInfo.InvariantCulture,
                       style: DateTimeStyles.None, result: out _);
        }

        /// <summary>A parameter count such as <c>8b</c>, <c>70b</c>, <c>1.5b</c> or <c>a3b</c>: part of the variant.</summary>
        private static bool IsSize(string token)
        {
            int start = token.Length > 0 && token[index: 0] == 'a' ? 1 : 0;
            if (token.Length - start < 2) return false;

            char unit = token[index: token.Length - 1];
            if (unit != 'b' && unit != 'm' && unit != 'k') return false;

            string number = token.Substring(startIndex: start, length: token.Length - start - 1);
            return number.Length > 0 && char.IsDigit(c: number[index: 0]) &&
                   double.TryParse(s: number, style: NumberStyles.AllowDecimalPoint,
                       provider: CultureInfo.InvariantCulture, result: out _);
        }

        private static bool IsDigits(string text)
        {
            foreach (char character in text)
                if (character < '0' || character > '9')
                    return false;

            return text.Length > 0;
        }

        private static bool IsLetters(string text)
        {
            foreach (char character in text)
                if (character < 'a' || character > 'z')
                    return false;

            return text.Length > 0;
        }
    }

    /// <summary>
    /// The arranger every Hub model picker uses (the AI Settings page and the endpoint tabs), and the one a host reads
    /// for its own pickers; replace it, or change its settings, at runtime: the next list follows.
    /// </summary>
    public static class LlmModelLists
    {
        private static ILlmModelListArranger _arranger = new LlmModelListArranger();

        /// <summary>The shared arranger; null restores a default <see cref="LlmModelListArranger"/>.</summary>
        public static ILlmModelListArranger Arranger
        {
            get => _arranger;
            set => _arranger = value ?? new LlmModelListArranger();
        }
    }
}
