using System;
using System.Collections.Generic;

namespace CoreAI.Localization
{
    /// <summary>
    /// One locale's strings. A table is a host-filled map from stable keys to text; missing keys fall
    /// back to CoreAI's English table, so a partial translation never removes a label.
    /// </summary>
    public sealed class CoreAiStringTable
    {
        private readonly Dictionary<string, string> _strings;

        /// <summary>Creates a table from a copy of <paramref name="strings"/>.</summary>
        public CoreAiStringTable(string localeId, IDictionary<string, string> strings)
        {
            if (string.IsNullOrWhiteSpace(value: localeId))
                throw new ArgumentException(message: "A locale id is required", paramName: nameof(localeId));

            LocaleId = localeId;
            _strings = strings == null
                ? new Dictionary<string, string>(comparer: StringComparer.Ordinal)
                : new Dictionary<string, string>(dictionary: strings, comparer: StringComparer.Ordinal);
        }

        /// <summary>The locale id this table answers, for example <c>en-us</c> or <c>ru-ru</c>.</summary>
        public string LocaleId { get; }

        /// <summary>Every key this table translates.</summary>
        public IEnumerable<string> Keys => _strings.Keys;

        /// <summary>True when the table holds <paramref name="key"/>.</summary>
        public bool Contains(string key) => key != null && _strings.ContainsKey(key: key);

        /// <summary>Returns the translated text, or null when the table has no such key.</summary>
        public string Get(string key)
        {
            return key != null && _strings.TryGetValue(key: key, value: out string text) ? text : null;
        }
    }
}
