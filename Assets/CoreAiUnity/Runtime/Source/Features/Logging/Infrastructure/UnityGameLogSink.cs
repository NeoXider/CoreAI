using UnityEngine;

namespace CoreAI.Infrastructure.Logging
{
    /// <summary>
    /// Writes game log events to the Unity console.
    /// </summary>
    public sealed class UnityGameLogSink : IGameLogSink
    {
        private const string Prefix = "[CoreAI] ";
        private readonly IGameLogSettings _settings;

        /// <summary>Initializes a sink with optional formatting settings.</summary>
        public UnityGameLogSink(IGameLogSettings settings = null)
        {
            _settings = settings;
        }

        /// <inheritdoc />
        public void Write(GameLogLevel level, string message, Object context = null)
        {
            switch (level)
            {
                case GameLogLevel.Debug:
                case GameLogLevel.Info:
                    if (context != null)
                        Debug.Log(message: Format(message: message), context: context);
                    else
                        Debug.Log(message: Format(message: message));

                    break;
                case GameLogLevel.Warning:
                    if (context != null)
                        Debug.LogWarning(message: Format(message: message), context: context);
                    else
                        Debug.LogWarning(message: Format(message: message));

                    break;
                case GameLogLevel.Error:
                    if (context != null)
                        Debug.LogError(message: Format(message: message), context: context);
                    else
                        Debug.LogError(message: Format(message: message));

                    break;
            }
        }

        private string Format(string message)
        {
            if (_settings is IGameLogFormattingSettings formattingSettings &&
                !formattingSettings.IncludeCoreAiPrefix)
                return message;

            return Prefix + message;
        }
    }
}
