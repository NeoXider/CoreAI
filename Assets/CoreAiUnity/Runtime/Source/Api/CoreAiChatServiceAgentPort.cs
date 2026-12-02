using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;

namespace CoreAI
{
    /// <summary>
    /// <see cref="IAgentPort"/> over the scene's <see cref="CoreAiChatService"/>, the service the T overlay and the F2
    /// chat send through: a session turn is a chat turn of the same actor and role (one history, one orchestrator
    /// session, the orchestrator mode's lead turn), a one-off is the same actor with no history in its own scope.
    /// The service is resolved on every call, so <see cref="CoreAi.Invalidate"/> and scene changes are followed.
    /// </summary>
    internal sealed class CoreAiChatServiceAgentPort : IAgentPort
    {
        /// <summary>The zero-setup sentence: what to do when no model is configured.</summary>
        internal const string NoEndpointMessage =
            "No model endpoint is configured: open F2 > AI Settings and choose a model, or set the backend, base URL " +
            "and model on the CoreAISettings asset (or call CoreAi.GetSettings() and configure it from code).";

        private readonly Func<CoreAiChatService> _chat;
        private readonly Func<ICoreAISettings> _settings;

        internal CoreAiChatServiceAgentPort(Func<CoreAiChatService> chat, Func<ICoreAISettings> settings)
        {
            _chat = chat ?? throw new ArgumentNullException(paramName: nameof(chat));
            _settings = settings;
        }

        /// <inheritdoc />
        public string MissingEndpointMessage => HasModel(settings: _settings?.Invoke()) ? "" : NoEndpointMessage;

        /// <inheritdoc />
        public AgentMemoryPolicy Policy => CoreAIAgent.Policy;

        /// <summary>True when <paramref name="settings"/> names a backend other than offline.</summary>
        internal static bool HasModel(ICoreAISettings settings)
        {
            if (settings is CoreAISettingsAsset asset)
                return asset.ExecutionMode != LlmExecutionMode.Offline && asset.BackendType != LlmBackendType.Offline;

            return settings != null;
        }

        /// <inheritdoc />
        public AiTaskRequest CreateSessionRequest(string text, string roleId)
        {
            return _chat().CreateTaskRequest(userText: text, roleId: roleId);
        }

        /// <inheritdoc />
        public AiTaskRequest CreateOneShotRequest(string text, string roleId)
        {
            AiTaskRequest request = _chat().CreateTaskRequest(userText: text, roleId: roleId);
            // WHY its own source and scope: not a chat turn (no lead turn, no borrowed history) and not stopped
            // with the chat's turn, so it runs beside the session.
            request.SourceTag = "Agent.OneShot";
            request.CancellationScope = request.CancellationScope + "/one-shot/" + Guid.NewGuid().ToString(format: "N");
            request.ConversationId = request.CancellationScope;
            request.HistoryMode = AiTaskHistoryMode.None;
            return request;
        }

        /// <inheritdoc />
        public Task<LlmCompletionResult> RunAsync(AiTaskRequest request, CancellationToken cancellationToken)
        {
            return _chat().SendMessageResultAsync(request: request, ct: cancellationToken);
        }

        /// <inheritdoc />
        public IAsyncEnumerable<LlmStreamChunk> StreamAsync(AiTaskRequest request, CancellationToken cancellationToken)
        {
            return _chat().SendMessageStreamingAsync(request: request, ct: cancellationToken);
        }

        /// <inheritdoc />
        public IReadOnlyList<ChatMessage> GetHistory(string roleId)
        {
            return _chat().TryGetPersistedChatHistory(roleId: roleId, messages: out ChatMessage[] messages)
                ? messages
                : Array.Empty<ChatMessage>();
        }

        /// <inheritdoc />
        public void ClearHistory(string roleId)
        {
            _chat().ClearContext(roleId: roleId, clearChatHistory: true, clearLongTermMemory: false);
        }

        /// <inheritdoc />
        public void Stop(string roleId)
        {
            _chat().StopAgent(roleId: roleId);
        }
    }
}
