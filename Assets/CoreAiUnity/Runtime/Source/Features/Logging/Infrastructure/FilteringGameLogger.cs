using UnityEngine;

namespace CoreAI.Infrastructure.Logging
{
    /// <summary>
    /// Game logger that filters entries before writing them to a sink.
    /// </summary>
    public sealed class FilteringGameLogger : IGameLogger
    {
        private readonly IGameLogSink _sink;
        private readonly IGameLogSettings _settings;

        /// <summary>Initializes a new instance of FilteringGameLogger.</summary>
        public FilteringGameLogger(IGameLogSink sink, IGameLogSettings settings)
        {
            _sink = sink;

            // WHY: A logger without settings would throw on every call; falling back to the live
            // runtime filter keeps an unconfigured logger filtering like every other one.
            _settings = settings ?? GameLogFilter.Settings;
        }

        /// <inheritdoc />
        public void LogDebug(GameLogFeature feature, string message, Object context = null)
        {
            if (!_settings.ShouldLog(feature: feature, level: GameLogLevel.Debug)) return;

            _sink.Write(level: GameLogLevel.Debug, message: Format(feature: feature, message: message),
                context: context);
        }

        /// <inheritdoc />
        public void LogInfo(GameLogFeature feature, string message, Object context = null)
        {
            if (!_settings.ShouldLog(feature: feature, level: GameLogLevel.Info)) return;

            _sink.Write(level: GameLogLevel.Info, message: Format(feature: feature, message: message),
                context: context);
        }

        /// <inheritdoc />
        public void LogWarning(GameLogFeature feature, string message, Object context = null)
        {
            if (!_settings.ShouldLog(feature: feature, level: GameLogLevel.Warning)) return;

            _sink.Write(level: GameLogLevel.Warning, message: Format(feature: feature, message: message),
                context: context);
        }

        /// <inheritdoc />
        public void LogError(GameLogFeature feature, string message, Object context = null)
        {
            if (!_settings.ShouldLog(feature: feature, level: GameLogLevel.Error)) return;

            _sink.Write(level: GameLogLevel.Error, message: Format(feature: feature, message: message),
                context: context);
        }

        private string Format(GameLogFeature feature, string message)
        {
            if (_settings is IGameLogFormattingSettings formattingSettings &&
                !formattingSettings.IncludeFeaturePrefix)
                return message;

            return $"[{feature}] {message}";
        }
    }
}
