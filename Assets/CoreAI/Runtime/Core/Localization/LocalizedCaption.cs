using System;

namespace CoreAI.Localization
{
    /// <summary>
    /// Keeps one caption in sync with the active string table for as long as the binding lives.
    /// A host can change the locale or replace <see cref="CoreAiLocalization.Current"/> at runtime;
    /// <see cref="Apply"/> runs on both, and <see cref="Dispose"/> unsubscribes everything.
    /// </summary>
    public sealed class LocalizedCaption : IDisposable
    {
        private readonly string _key;
        private readonly string _fallback;
        private readonly Action<string> _apply;
        private CoreAiLocalization _source;
        private bool _disposed;

        /// <summary>Binds a key to a callback that receives the current text.</summary>
        public LocalizedCaption(string key, string fallback, Action<string> apply)
        {
            _key = key ?? throw new ArgumentNullException(paramName: nameof(key));
            _fallback = fallback;
            _apply = apply ?? throw new ArgumentNullException(paramName: nameof(apply));
            Subscribe(source: CoreAiLocalization.Current);
            CoreAiLocalization.CurrentChanged += OnCurrentChanged;
            Apply();
        }

        /// <summary>The text the active table currently answers for this caption.</summary>
        public string Value => CoreAiLocalization.Current.Get(key: _key, fallback: _fallback);

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _source.LocaleChanged -= OnLocaleChanged;
            CoreAiLocalization.CurrentChanged -= OnCurrentChanged;
        }

        private void Subscribe(CoreAiLocalization source)
        {
            _source = source;
            source.LocaleChanged += OnLocaleChanged;
        }

        private void OnCurrentChanged()
        {
            _source.LocaleChanged -= OnLocaleChanged;
            Subscribe(source: CoreAiLocalization.Current);
            Apply();
        }

        private void OnLocaleChanged()
        {
            Apply();
        }

        private void Apply()
        {
            if (!_disposed) _apply(obj: Value);
        }
    }
}
