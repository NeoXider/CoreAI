using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;

namespace CoreAI.Unity.Logging
{
    /// <summary>
    /// Unity Log component used by CoreAI.
    /// </summary>
    public sealed class UnityLog : ILog
    {
        private readonly IGameLogger _logger;

        public UnityLog(IGameLogger logger)
        {
            _logger = logger;
        }

        public void Debug(string message, string tag = null)
        {
            _logger.LogDebug(feature: MapTag(tag: tag), message: message);
        }

        public void Info(string message, string tag = null)
        {
            _logger.LogInfo(feature: MapTag(tag: tag), message: message);
        }

        public void Warn(string message, string tag = null)
        {
            _logger.LogWarning(feature: MapTag(tag: tag), message: message);
        }

        public void Error(string message, string tag = null)
        {
            _logger.LogError(feature: MapTag(tag: tag), message: message);
        }

        /// <summary>
        /// Maps a portable log tag to the closest CoreAI logging feature.
        /// </summary>
        private static GameLogFeature MapTag(string tag)
        {
            if (string.IsNullOrEmpty(value: tag)) return GameLogFeature.Core;

            return tag switch
            {
                LogTag.Core => GameLogFeature.Core,
                LogTag.Composition => GameLogFeature.Composition,
                LogTag.MessagePipe => GameLogFeature.MessagePipe,
                LogTag.Llm => GameLogFeature.Llm,
                LogTag.Metrics => GameLogFeature.Metrics,
                LogTag.Lua => GameLogFeature.MessagePipe, // Lua messages pass through the MessagePipe pipeline.
                LogTag.World => GameLogFeature.Core,
                LogTag.Memory => GameLogFeature.Llm, // Memory is routed through LLM tool-calling logs.
                LogTag.Config => GameLogFeature.Core,
                _ => GameLogFeature.Core
            };
        }
    }
}
