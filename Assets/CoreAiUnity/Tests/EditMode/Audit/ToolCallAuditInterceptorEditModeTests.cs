#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Audit;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Features.Audit;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using VContainer;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode.Audit
{
    /// <summary>Regression tests for actor identity and refusal detail in tool-call audit entries.</summary>
    public sealed class ToolCallAuditInterceptorEditModeTests
    {
        [Test]
        public async Task FailedToolCall_ProductionTraceKeepsCausingActorWhenCurrentActorDiffers()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();
            RecordingAuditLog auditLog = new();
            ContainerBuilder builder = new();
            builder.RegisterAuditLog();
            builder.RegisterInstance<IActorIdentityProvider>(instance: new LocalActorIdentityProvider(
                actorId: "actor-b",
                sessionId: "session-b",
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty));
            builder.RegisterInstance<IAuditLog>(instance: auditLog);

            using (IObjectResolver container = builder.Build())
            {
                MeaiLlmClient client = new(innerClient: new ToolThenTextChatClient(),
                    logger: GameLoggerUnscopedFallback.Instance,
                    settings: new CoreAISettingsOptions(),
                    supportsNativeToolCalling: true);
                DelegateLlmTool tool = new(
                    name: "spawn",
                    description: "Fails for audit coverage.",
                    action: (Func<string>)(() => "{\"Success\":false,\"Error\":\"quota exhausted\"}"));
                await client.CompleteAsync(request: new LlmCompletionRequest
                {
                    ActorId = "actor-a",
                    AgentRoleId = "builder",
                    TraceId = "trace-a",
                    SystemPrompt = "system",
                    UserPayload = "spawn",
                    Tools = new[] { tool }
                }, cancellationToken: CancellationToken.None);
            }

            Assert.AreEqual(expected: 1, actual: auditLog.Entries.Count);
            Assert.AreEqual(expected: "actor-a", actual: auditLog.Entries[index: 0].Actor);
            Assert.AreEqual(expected: "builder", actual: auditLog.Entries[index: 0].Role);
            Assert.AreNotEqual(expected: "actor-b", actual: auditLog.Entries[index: 0].Actor);
            Assert.AreNotEqual(expected: "builder", actual: auditLog.Entries[index: 0].Actor);
            Assert.AreEqual(expected: "denied", actual: auditLog.Entries[index: 0].PolicyDecision);
        }

        private sealed class ToolThenTextChatClient : MEAI.IChatClient
        {
            private int _callCount;

            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                _callCount++;
                if (_callCount == 1)
                {
                    MEAI.FunctionCallContent call = new(
                        callId: "call-a",
                        name: "spawn",
                        arguments: new Dictionary<string, object?>());
                    MEAI.ChatMessage message = new(
                        role: MEAI.ChatRole.Assistant,
                        contents: new List<MEAI.AIContent> { call });
                    return Task.FromResult(result: new MEAI.ChatResponse(message: message));
                }

                return Task.FromResult(result: new MEAI.ChatResponse(
                    message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "done")));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class RecordingAuditLog : IAuditLog
        {
            public List<AuditEntry> Entries { get; } = new();

            public void Record(AuditEntry entry)
            {
                Entries.Add(item: entry);
            }
        }
    }
}
#endif
