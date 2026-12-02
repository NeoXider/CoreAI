using System;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using MessagePipe;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Unity-side implementation of <see cref="IToolCallEventPublisher"/>
    /// that delegates to <see cref="GlobalMessagePipe"/> for tool-call lifecycle events.
    /// </summary>
    public sealed class MessagePipeToolCallEventPublisher : IToolCallEventPublisher
    {
        public static readonly MessagePipeToolCallEventPublisher Instance = new();

        public void PublishStarted(LlmToolCallInfo info)
        {
            LlmToolCallStarted evt = new(info: info);
            CoreAi.NotifyToolCallStarted(evt: evt);

            if (!GlobalMessagePipe.IsInitialized) return;

            try
            {
                GlobalMessagePipe.GetPublisher<LlmToolCallStarted>()
                    .Publish(message: evt);
            }
            catch (Exception ex)
            {
                GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[MessagePipeToolCallEventPublisher] PublishStarted failed: {ex}");
            }
        }

        public void PublishCompleted(LlmToolCallInfo info, string resultJson, double durationMs)
        {
            LlmToolCallCompleted evt = new(info: info, resultJson: resultJson, durationMs: durationMs);
            CoreAi.NotifyToolCallCompleted(evt: evt);

            if (!GlobalMessagePipe.IsInitialized) return;

            try
            {
                GlobalMessagePipe.GetPublisher<LlmToolCallCompleted>()
                    .Publish(message: evt);
            }
            catch (Exception ex)
            {
                GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[MessagePipeToolCallEventPublisher] PublishCompleted failed: {ex}");
            }
        }

        public void PublishFailed(LlmToolCallInfo info, string error, double durationMs)
        {
            LlmToolCallFailed evt = new(info: info, error: error, durationMs: durationMs);
            CoreAi.NotifyToolCallFailed(evt: evt);

            if (!GlobalMessagePipe.IsInitialized) return;

            try
            {
                GlobalMessagePipe.GetPublisher<LlmToolCallFailed>()
                    .Publish(message: evt);
            }
            catch (Exception ex)
            {
                GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[MessagePipeToolCallEventPublisher] PublishFailed failed: {ex}");
            }
        }
    }
}
