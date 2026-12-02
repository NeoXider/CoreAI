using System;
using System.Collections.Generic;
using System.Globalization;

namespace CoreAI.Localization
{
    /// <summary>
    /// Host-fillable string tables for CoreAI's own UI text. English is built in; a host registers
    /// another locale at runtime, selects it with <see cref="SetActiveLocale"/>, and can change either
    /// locale id while the game runs. A key missing from the active table falls back to English.
    /// </summary>
    /// <remarks>
    /// WHY a replaceable instance and a shared default: a game may compose its own localizer through
    /// its installer and pass it to the blocks it uses, while a simple host can fill
    /// <see cref="Current"/> without building a container. No block in CoreAI names a particular game
    /// or a particular set of translations.
    /// </remarks>
    public sealed class CoreAiLocalization
    {
        /// <summary>The locale CoreAI ships with and falls back to.</summary>
        public const string DefaultLocaleId = "en-us";

        private static CoreAiLocalization _current = new();

        private readonly Dictionary<string, CoreAiStringTable> _tables =
            new(comparer: StringComparer.OrdinalIgnoreCase);

        private readonly CoreAiStringTable _english;

        /// <summary>Raised when <see cref="Current"/> is replaced, so live caption bindings can follow it.</summary>
        public static event Action CurrentChanged;

        /// <summary>The shared localizer; a host may replace it with its own instance.</summary>
        public static CoreAiLocalization Current
        {
            get => _current;
            set
            {
                CoreAiLocalization replacement = value ?? throw new ArgumentNullException(paramName: nameof(value));
                if (ReferenceEquals(objA: _current, objB: replacement)) return;
                _current = replacement;
                CurrentChanged?.Invoke();
            }
        }

        /// <summary>Creates a localizer with CoreAI's English defaults.</summary>
        public CoreAiLocalization()
        {
            _english = new CoreAiStringTable(localeId: DefaultLocaleId, strings: EnglishDefaults.Build());
            _tables.Add(key: DefaultLocaleId, value: _english);
            ActiveLocaleId = DefaultLocaleId;
            RobloxLocaleId = DefaultLocaleId;
            SystemLocaleId = DefaultLocaleId;
        }

        /// <summary>Raised after the active locale or either locale id changes.</summary>
        public event Action LocaleChanged;

        /// <summary>The locale whose table answers <see cref="Get"/> and <see cref="Format"/>.</summary>
        public string ActiveLocaleId { get; private set; }

        /// <summary>The locale id scripts read as <c>LocalizationService.RobloxLocaleId</c>.</summary>
        public string RobloxLocaleId { get; private set; }

        /// <summary>The locale id scripts read as <c>LocalizationService.SystemLocaleId</c>.</summary>
        public string SystemLocaleId { get; private set; }

        /// <summary>CoreAI's built-in English strings.</summary>
        public CoreAiStringTable English => _english;

        /// <summary>Registers or replaces a locale's strings at runtime.</summary>
        public void RegisterLocale(string localeId, IDictionary<string, string> strings)
        {
            if (string.IsNullOrWhiteSpace(value: localeId))
                throw new ArgumentException(message: "A locale id is required", paramName: nameof(localeId));
            if (strings == null) throw new ArgumentNullException(paramName: nameof(strings));

            _tables[localeId] = new CoreAiStringTable(localeId: localeId, strings: strings);
            LocaleChanged?.Invoke();
        }

        /// <summary>Sets the table used for lookups; an unknown locale still works and falls back to English.</summary>
        public void SetActiveLocale(string localeId)
        {
            if (string.IsNullOrWhiteSpace(value: localeId))
                throw new ArgumentException(message: "A locale id is required", paramName: nameof(localeId));
            if (string.Equals(a: localeId, b: ActiveLocaleId, comparisonType: StringComparison.OrdinalIgnoreCase)) return;

            ActiveLocaleId = localeId;
            LocaleChanged?.Invoke();
        }

        /// <summary>
        /// Sets the locale id exposed to scripts and, when a table for it is registered, selects it as
        /// the active locale too. This is the one-call path a host normally uses.
        /// </summary>
        public void SetRobloxLocaleId(string localeId)
        {
            if (string.IsNullOrWhiteSpace(value: localeId))
                throw new ArgumentException(message: "A locale id is required", paramName: nameof(localeId));

            RobloxLocaleId = localeId;
            if (_tables.ContainsKey(key: localeId) ||
                string.Equals(a: localeId, b: DefaultLocaleId, comparisonType: StringComparison.OrdinalIgnoreCase))
                ActiveLocaleId = localeId;
            LocaleChanged?.Invoke();
        }

        /// <summary>Sets the system locale id exposed to scripts without changing the active table.</summary>
        public void SetSystemLocaleId(string localeId)
        {
            if (string.IsNullOrWhiteSpace(value: localeId))
                throw new ArgumentException(message: "A locale id is required", paramName: nameof(localeId));
            if (string.Equals(a: localeId, b: SystemLocaleId, comparisonType: StringComparison.OrdinalIgnoreCase)) return;

            SystemLocaleId = localeId;
            LocaleChanged?.Invoke();
        }

        /// <summary>
        /// Returns the active locale's text, then English, then <paramref name="fallback"/>, then the key.
        /// </summary>
        public string Get(string key, string fallback = null)
        {
            if (string.IsNullOrEmpty(value: key)) return fallback ?? "";

            if (_tables.TryGetValue(key: ActiveLocaleId, value: out CoreAiStringTable active))
            {
                string translated = active.Get(key: key);
                if (translated != null) return translated;
            }

            string english = _english.Get(key: key);
            return english ?? fallback ?? key;
        }

        /// <summary>Formats a localised string with invariant numeric formatting.</summary>
        public string Format(string key, string fallback, params object[] arguments)
        {
            return string.Format(provider: CultureInfo.InvariantCulture, format: Get(key: key, fallback: fallback),
                args: arguments ?? Array.Empty<object>());
        }
    }
}
