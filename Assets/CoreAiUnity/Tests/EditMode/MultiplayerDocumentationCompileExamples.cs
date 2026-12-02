using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Compiles the legacy chat example published in the multiplayer integration guide.</summary>
    public static class LegacyChatExample
    {
        public static Task<LlmCompletionResult> SendLegacyChatAsync(
            IInGameLlmChatServiceFactory chatFactory,
            ActorContext admittedActor,
            string message,
            bool clearHistory,
            CancellationToken connectionCancellationToken)
        {
            connectionCancellationToken.ThrowIfCancellationRequested();
            IInGameLlmChatService service = chatFactory.Resolve(actorContext: admittedActor);
            if (clearHistory) service.ClearHistory();

            return service.SendPlayerMessageAsync(message: message, cancellationToken: connectionCancellationToken);
        }
    }

    /// <summary>Compiles the actor-aware chat example published in the multiplayer integration guide.</summary>
    public static class ActorOrchestrationChatExample
    {
        public static async Task<(string Answer, ChatMessage[] History)> SendOrchestratedChatAsync(
            CoreAiChatService chat,
            ActorContext admittedActor,
            IAgentMemoryScopeProvider hostPartitions,
            string roleId,
            string message,
            bool clearChatHistory,
            bool clearLongTermMemory,
            CancellationToken connectionCancellationToken)
        {
            connectionCancellationToken.ThrowIfCancellationRequested();
            if (hostPartitions == null) throw new ArgumentNullException(paramName: nameof(hostPartitions));

            ActorContext boundActor = AgentMemoryActorScope.Bind(actorContext: admittedActor,
                scopeProvider: hostPartitions, roleId: roleId);
            if (clearChatHistory || clearLongTermMemory)
                chat.ClearContext(roleId: roleId, clearChatHistory: clearChatHistory,
                    clearLongTermMemory: clearLongTermMemory, actorContext: boundActor);

            AiTaskRequest request = new()
            {
                RoleId = roleId,
                Hint = message,
                ActorContext = boundActor,
                TraceId = Guid.NewGuid().ToString(format: "N"),
                CancellationScope = "puzzle-view"
            };

            using (CancellationTokenRegistration stopRegistration =
                   connectionCancellationToken.Register(() => chat.StopAgent(roleId: roleId, actorContext: boundActor)))
            {
                string answer = await chat.SendMessageAsync(request: request, ct: connectionCancellationToken);
                chat.TryGetPersistedChatHistory(roleId: roleId, messages: out ChatMessage[] history, maxMessages: 40,
                    actorContext: boundActor);
                return (answer, history);
            }
        }
    }
}
