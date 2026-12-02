using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Defect: <c>IAgentMemoryStore.ClearChatHistory</c> wiped only the history, while the rolled-up summary
    /// lived in a separate store and survived the reset. Both context managers hand the stored summary to EVERY
    /// turn, before any compaction at all, so after a "reset the history" at the start of a new mission the
    /// learner got a teacher who still carried the previous lesson in mind in every reply. Here "reset the
    /// history" means reset the history: the tail, and everything that was rolled up out of it.
    /// </summary>
    [TestFixture]
    public sealed class ChatHistoryResetClearsSummaryEditModeTests
    {
        private const string Role = "Teacher";

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            public string UserId { get; set; } = "";

            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "", userId: UserId, sessionId: "", topicId: "");
            }
        }

        private sealed class TestAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class TestLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "Hello" });
            }
        }

        private sealed class TestSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class TestTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        private sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private sealed class TestSettings : ICoreAISettings
        {
            public float Temperature => 0.7f;
            public int ContextWindowTokens => 8192;
            public int MaxLlmRequestRetries => 1;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxToolCallRetries => 1;
            public bool AllowDuplicateToolCalls => false;
            public string UniversalSystemPromptPrefix => "";
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public int MaxLuaRepairRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => false;
            public bool EnableConversationHistorySummarization => true;
        }

        private static (ScopedAgentMemoryStoreDecorator memory, IConversationSummaryStore summaries) MakeScopedStores(
            IAgentMemoryScopeProvider provider)
        {
            IConversationSummaryStore summaries =
                new ScopedConversationSummaryStoreDecorator(inner: new InMemoryConversationSummaryStore(),
                    scopeProvider: provider);
            ScopedAgentMemoryStoreDecorator memory =
                new(inner: new InMemoryAgentMemoryStore(), scopeProvider: provider, conversationSummaries: summaries);
            return (memory, summaries);
        }

        [Test]
        public void ClearChatHistory_DropsTheSummaryOfTheErasedTurns_OnlyForThatScope()
        {
            MutableScopeProvider provider = new();
            (ScopedAgentMemoryStoreDecorator memory, IConversationSummaryStore summaries) =
                MakeScopedStores(provider: provider);

            provider.UserId = "student-a";
            memory.AppendChatMessage(roleId: Role, role: "user", content: "lesson-a turn", persistToDisk: false);
            summaries.SaveSummary(roleId: Role, summary: "lesson-a summary");

            provider.UserId = "student-b";
            memory.AppendChatMessage(roleId: Role, role: "user", content: "lesson-b turn", persistToDisk: false);
            summaries.SaveSummary(roleId: Role, summary: "lesson-b summary");

            provider.UserId = "student-a";
            memory.ClearChatHistory(roleId: Role);

            Assert.IsEmpty(collection: memory.GetChatHistory(roleId: Role));
            Assert.AreEqual(expected: "", actual: summaries.LoadSummary(roleId: Role),
                message: "The summary was folded from the erased turns; it must go with them.");

            provider.UserId = "student-b";
            Assert.AreEqual(expected: 1, actual: memory.GetChatHistory(roleId: Role).Length);
            Assert.AreEqual(expected: "lesson-b summary", actual: summaries.LoadSummary(roleId: Role),
                message: "Another learner's summary under the same role must be untouched.");
        }

        [Test]
        public void Clear_LongTermMemory_LeavesHistoryAndSummaryAlone()
        {
            (ScopedAgentMemoryStoreDecorator memory, IConversationSummaryStore summaries) =
                MakeScopedStores(provider: new DefaultAgentMemoryScopeProvider());
            memory.Save(roleId: Role, state: new AgentMemoryState { Memory = "learner profile" });
            memory.AppendChatMessage(roleId: Role, role: "user", content: "turn", persistToDisk: false);
            summaries.SaveSummary(roleId: Role, summary: "summary");

            memory.Clear(roleId: Role);

            // WHY: Clear() is the long-term MEMORY reset (learner profile); the conversation and its
            // summary are a different lifetime and must survive it - the mirror of ClearChatHistory.
            Assert.IsFalse(condition: memory.TryLoad(roleId: Role, state: out _));
            Assert.AreEqual(expected: 1, actual: memory.GetChatHistory(roleId: Role).Length);
            Assert.AreEqual(expected: "summary", actual: summaries.LoadSummary(roleId: Role));
        }

        /// <summary>
        /// End-to-end host scenario: the previous lesson was rolled up into a summary; the new mission
        /// calls <c>memoryStore.ClearChatHistory</c> and knows nothing about the summary store. Not one line of
        /// the previous recap may reach the prompt of the first turn of the new lesson.
        /// </summary>
        [Test]
        public async Task RunTaskAsync_AfterClearChatHistory_NextTurnCarriesNoLineOfThePreviousLesson()
        {
            (ScopedAgentMemoryStoreDecorator memory, IConversationSummaryStore summaries) =
                MakeScopedStores(provider: new DefaultAgentMemoryScopeProvider());
            for (int i = 0; i < 10; i++)
                memory.AppendChatMessage(
                    roleId: Role,
                    role: i % 2 == 0 ? "user" : "assistant",
                    content: $"old-lesson-{i}-".PadRight(totalWidth: 1000, paddingChar: 'x'),
                    persistToDisk: true);

            AgentMemoryPolicy policy = new();
            // WHY: A 4096-token role window over ten 1000-char turns reaches the compaction threshold on the first
            // run, so the turn's own model writes a summary (which ends with the last user request verbatim).
            policy.ConfigureChatHistory(roleId: Role, enabled: true, tokens: 4096, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new();
            TestLlmClient llm = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                // WHY: The anonymous local actor with an empty scope resolves to the bare role key, the
                // same key the host uses OUTSIDE a turn - so seeding, the turn and the reset all hit one file.
                actorIdentityProvider: new LocalActorIdentityProvider(),
                contextManager: new CheckpointConversationContextManager(summaryStore: summaries));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = Role, Hint = "продолжаем" });

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Assert.IsTrue(condition: llm.LastRequest.ChatHistory.Any(m =>
                    (m.Text ?? "").Contains(value: ConversationSummaryPromptProjection.Header) &&
                    (m.Text ?? "").Contains(value: "old-lesson-8")),
                message: "Precondition: the first lesson was compacted into a summary.");
            Assert.IsNotEmpty(aString: summaries.LoadSummary(roleId: Role),
                message: "Precondition: the summary was persisted.");

            memory.ClearChatHistory(roleId: Role);
            memory.AppendChatMessage(roleId: Role, role: "user", content: "new-lesson-hello", persistToDisk: true);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = Role, Hint = "новый урок" });

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Assert.IsFalse(condition: llm.LastRequest.ChatHistory.Any(m =>
                    (m.Text ?? "").Contains(value: ConversationSummaryPromptProjection.Header)),
                message: "After a history reset the next turn must carry no summary block at all.");
            Assert.IsFalse(
                condition: llm.LastRequest.ChatHistory.Any(m => (m.Text ?? "").Contains(value: "old-lesson")),
                message: "Not a single line of the previous lesson may reach the model.");
            Assert.IsTrue(
                condition: llm.LastRequest.ChatHistory.Any(m => (m.Text ?? "").Contains(value: "new-lesson-hello")));
            Assert.AreEqual(expected: "", actual: summaries.LoadSummary(roleId: Role));
        }
    }
}
