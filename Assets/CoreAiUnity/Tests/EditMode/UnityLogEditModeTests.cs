using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using CoreAI.Unity.Logging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the <see cref="UnityLog"/> bridge from <see cref="ILog"/> to <see cref="IGameLogger"/>.
    /// </summary>
    [TestFixture]
    public sealed class UnityLogEditModeTests
    {
        #region Log Level Tests

        [Test]
        public void Debug_DelegatesToGameLogger_LogDebug()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Debug(message: "test message", tag: LogTag.Core);

            Assert.AreEqual(expected: 1, actual: logger.Messages.Count);
            Assert.AreEqual(expected: "Debug", actual: logger.Messages[index: 0].Level);
            Assert.AreEqual(expected: "test message", actual: logger.Messages[index: 0].Message);
            Assert.AreEqual(expected: GameLogFeature.Core, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void Info_DelegatesToGameLogger_LogInfo()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "info message", tag: LogTag.Llm);

            Assert.AreEqual(expected: 1, actual: logger.Messages.Count);
            Assert.AreEqual(expected: "Info", actual: logger.Messages[index: 0].Level);
            Assert.AreEqual(expected: "info message", actual: logger.Messages[index: 0].Message);
            Assert.AreEqual(expected: GameLogFeature.Llm, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void Warn_DelegatesToGameLogger_LogWarning()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Warn(message: "warn message", tag: LogTag.Metrics);

            Assert.AreEqual(expected: 1, actual: logger.Messages.Count);
            Assert.AreEqual(expected: "Warning", actual: logger.Messages[index: 0].Level);
            Assert.AreEqual(expected: GameLogFeature.Metrics, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void Error_DelegatesToGameLogger_LogError()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Error(message: "error message", tag: LogTag.Core);

            Assert.AreEqual(expected: 1, actual: logger.Messages.Count);
            Assert.AreEqual(expected: "Error", actual: logger.Messages[index: 0].Level);
        }

        #endregion

        #region Tag Mapping Tests

        [Test]
        public void NullTag_MapsToCore()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Debug(message: "msg", tag: null);

            Assert.AreEqual(expected: GameLogFeature.Core, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void EmptyTag_MapsToCore()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Debug(message: "msg", tag: "");

            Assert.AreEqual(expected: GameLogFeature.Core, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void UnknownTag_MapsToCore()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Debug(message: "msg", tag: "SomeUnknownTag");

            Assert.AreEqual(expected: GameLogFeature.Core, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void LlmTag_MapsToLlm()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "msg", tag: LogTag.Llm);

            Assert.AreEqual(expected: GameLogFeature.Llm, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void MemoryTag_MapsToLlm()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "msg", tag: LogTag.Memory);

            Assert.AreEqual(expected: GameLogFeature.Llm, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void CompositionTag_MapsToComposition()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "msg", tag: LogTag.Composition);

            Assert.AreEqual(expected: GameLogFeature.Composition, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void LuaTag_MapsToMessagePipe()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "msg", tag: LogTag.Lua);

            Assert.AreEqual(expected: GameLogFeature.MessagePipe, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void MessagePipeTag_MapsToMessagePipe()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "msg", tag: LogTag.MessagePipe);

            Assert.AreEqual(expected: GameLogFeature.MessagePipe, actual: logger.Messages[index: 0].Feature);
        }

        [Test]
        public void MetricsTag_MapsToMetrics()
        {
            CapturingGameLogger logger = new();
            UnityLog unityLog = new(logger: logger);

            unityLog.Info(message: "msg", tag: LogTag.Metrics);

            Assert.AreEqual(expected: GameLogFeature.Metrics, actual: logger.Messages[index: 0].Feature);
        }

        #endregion

        #region Test Helpers

        private struct LogEntry
        {
            public string Level;
            public GameLogFeature Feature;
            public string Message;
        }

        private sealed class CapturingGameLogger : IGameLogger
        {
            public readonly List<LogEntry> Messages = new();

            public void LogDebug(GameLogFeature feature, string message, Object context = null)
            {
                Messages.Add(item: new LogEntry { Level = "Debug", Feature = feature, Message = message });
            }

            public void LogInfo(GameLogFeature feature, string message, Object context = null)
            {
                Messages.Add(item: new LogEntry { Level = "Info", Feature = feature, Message = message });
            }

            public void LogWarning(GameLogFeature feature, string message, Object context = null)
            {
                Messages.Add(item: new LogEntry { Level = "Warning", Feature = feature, Message = message });
            }

            public void LogError(GameLogFeature feature, string message, Object context = null)
            {
                Messages.Add(item: new LogEntry { Level = "Error", Feature = feature, Message = message });
            }
        }

        #endregion
    }
}
