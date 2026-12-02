using System;
using System.Collections.Generic;

namespace CoreAI.RuntimeUi
{
    /// <summary>A selector of a rule, as stored in the lookup index.</summary>
    public readonly struct UssSelectorEntry
    {
        internal UssSelectorEntry(UssRule rule, UssComplexSelector selector)
        {
            Rule = rule;
            Selector = selector;
        }

        /// <summary>The rule the selector belongs to.</summary>
        public UssRule Rule { get; }

        /// <summary>The selector.</summary>
        public UssComplexSelector Selector { get; }
    }

    /// <summary>
    /// A parsed USS style sheet of the supported subset, with every dropped rule, selector and
    /// declaration reported in <see cref="Diagnostics"/>. Rules are indexed by their subject's name,
    /// first class or type so matching an element only tests plausible rules.
    /// </summary>
    public sealed class UssStyleSheet
    {
        /// <summary>A sheet with no rules.</summary>
        public static readonly UssStyleSheet Empty = new(rules: Array.Empty<UssRule>(),
            diagnostics: Array.Empty<RuntimeUiDiagnostic>());

        private readonly Dictionary<string, List<UssSelectorEntry>> _byName = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, List<UssSelectorEntry>> _byType = new(comparer: StringComparer.Ordinal);
        private readonly List<KeyValuePair<string, List<UssSelectorEntry>>> _byClass = new();
        private readonly List<UssSelectorEntry> _universal = new();
        private readonly List<UssCompoundSelector> _stateCompounds = new();
        private readonly List<bool> _stateCompoundIsSubject = new();

        internal UssStyleSheet(UssRule[] rules, RuntimeUiDiagnostic[] diagnostics)
        {
            Rules = rules;
            Diagnostics = diagnostics;
            Dictionary<string, List<UssSelectorEntry>> classBuckets = new(comparer: StringComparer.Ordinal);
            for (int r = 0; r < rules.Length; r++)
            {
                UssRule rule = rules[r];
                for (int s = 0; s < rule.Selectors.Count; s++)
                {
                    UssComplexSelector selector = rule.Selectors[index: s];
                    UssSelectorEntry entry = new(rule: rule, selector: selector);
                    UssCompoundSelector subject = selector.Subject;
                    if (subject.Name != null)
                        Bucket(buckets: _byName, key: subject.Name).Add(item: entry);
                    else if (subject.Classes.Length > 0)
                        Bucket(buckets: classBuckets, key: subject.Classes[0]).Add(item: entry);
                    else if (subject.TypeName != null)
                        Bucket(buckets: _byType, key: subject.TypeName).Add(item: entry);
                    else
                        _universal.Add(item: entry);

                    for (int c = 0; c < selector.Compounds.Length; c++)
                        if (selector.Compounds[c].HasDynamicState)
                        {
                            _stateCompounds.Add(item: selector.Compounds[c]);
                            _stateCompoundIsSubject.Add(item: c == selector.Compounds.Length - 1);
                        }
                }
            }

            foreach (KeyValuePair<string, List<UssSelectorEntry>> pair in classBuckets) _byClass.Add(item: pair);
        }

        /// <summary>The rules that survived parsing, in source order.</summary>
        public IReadOnlyList<UssRule> Rules { get; }

        /// <summary>Reports produced while parsing.</summary>
        public IReadOnlyList<RuntimeUiDiagnostic> Diagnostics { get; }

        /// <summary>Compounds that test an interaction state; elements matching one need state tracking.</summary>
        public IReadOnlyList<UssCompoundSelector> StateCompounds => _stateCompounds;

        /// <summary>Parses USS text. Never throws; problems are in <see cref="Diagnostics"/>.</summary>
        public static UssStyleSheet Parse(string text, RuntimeUiParseLimits limits = null)
        {
            return UssParser.Parse(text: text, limits: limits);
        }

        /// <summary>Appends the selectors that could match <paramref name="element"/> (subject bucket hits).</summary>
        public void CollectCandidates(IUssElement element, List<UssSelectorEntry> output)
        {
            string name = element.Name;
            if (!string.IsNullOrEmpty(value: name) &&
                _byName.TryGetValue(key: name, value: out List<UssSelectorEntry> named))
                output.AddRange(collection: named);

            for (int i = 0; i < _byClass.Count; i++)
                if (element.HasClass(className: _byClass[index: i].Key))
                    output.AddRange(collection: _byClass[index: i].Value);

            string typeName = element.TypeName;
            if (typeName != null && _byType.TryGetValue(key: typeName, value: out List<UssSelectorEntry> typed))
                output.AddRange(collection: typed);

            output.AddRange(collection: _universal);
        }

        /// <summary>The interaction states <paramref name="element"/> can be tested for by this sheet.</summary>
        public UssPseudoState TrackedStatesFor(IUssElement element)
        {
            return TrackedStatesFor(element: element, affectsDescendants: out _);
        }

        /// <summary>
        /// The interaction states <paramref name="element"/> can be tested for by this sheet, and whether a
        /// state change can restyle its descendants (the state is tested on an ancestor compound, as in
        /// <c>.slot:hover &gt; .icon</c>) rather than only the element itself.
        /// </summary>
        public UssPseudoState TrackedStatesFor(IUssElement element, out bool affectsDescendants)
        {
            UssPseudoState states = UssPseudoState.None;
            affectsDescendants = false;
            for (int i = 0; i < _stateCompounds.Count; i++)
            {
                UssCompoundSelector compound = _stateCompounds[index: i];
                if (compound.MatchesIgnoringState(element: element))
                {
                    states |= compound.Required | compound.Forbidden;
                    affectsDescendants |= !_stateCompoundIsSubject[index: i];
                }
            }

            return states & ~UssPseudoState.Root;
        }

        private static List<UssSelectorEntry> Bucket(Dictionary<string, List<UssSelectorEntry>> buckets, string key)
        {
            if (!buckets.TryGetValue(key: key, value: out List<UssSelectorEntry> list))
            {
                list = new List<UssSelectorEntry>();
                buckets[key: key] = list;
            }

            return list;
        }
    }
}
