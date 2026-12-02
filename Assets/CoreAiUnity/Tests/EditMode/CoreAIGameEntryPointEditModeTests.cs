using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Logging;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class CoreAIGameEntryPointEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            CoreAIAgent.Reset();
            CoreAIGameEntryPoint.ResetInitializationGuardForTests();
            CoreAIGameEntryPoint.AutoBootstrap = false;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAIAgent.Reset();
            CoreAIGameEntryPoint.ResetInitializationGuardForTests();
            CoreAIGameEntryPoint.AutoBootstrap = false;
        }

        [Test]
        public void Start_FirstEntryPoint_InitializesCoreAiFacade()
        {
            TestLogger logger = new();
            StubOrchestrator orchestrator = new();
            AgentMemoryPolicy policy = new();
            StubMemoryStore memoryStore = new();
            CoreAIGameEntryPoint entryPoint = new(logger: logger, orchestrator: orchestrator, policy: policy,
                memoryStore: memoryStore);

            entryPoint.Start();

            Assert.AreSame(expected: orchestrator, actual: CoreAIAgent.Orchestrator);
            Assert.AreSame(expected: policy, actual: CoreAIAgent.Policy);
            Assert.AreSame(expected: memoryStore, actual: CoreAIAgent.MemoryStore);
            Assert.AreEqual(expected: 0, actual: logger.WarnCount);
            entryPoint.Dispose();
        }

        [Test]
        public void Start_SecondEntryPoint_IsSkippedAndDoesNotOverrideFacade()
        {
            TestLogger logger1 = new();
            StubOrchestrator orchestrator1 = new();
            AgentMemoryPolicy policy1 = new();
            StubMemoryStore memoryStore1 = new();
            CoreAIGameEntryPoint first = new(logger: logger1, orchestrator: orchestrator1, policy: policy1,
                memoryStore: memoryStore1);

            TestLogger logger2 = new();
            StubOrchestrator orchestrator2 = new();
            AgentMemoryPolicy policy2 = new();
            StubMemoryStore memoryStore2 = new();
            CoreAIGameEntryPoint second = new(logger: logger2, orchestrator: orchestrator2, policy: policy2,
                memoryStore: memoryStore2);

            first.Start();
            second.Start();

            Assert.AreSame(expected: orchestrator1, actual: CoreAIAgent.Orchestrator);
            Assert.AreSame(expected: policy1, actual: CoreAIAgent.Policy);
            Assert.AreSame(expected: memoryStore1, actual: CoreAIAgent.MemoryStore);
            // Duplicate-start is reported via Debug (not Warn) to keep the console quiet
            // when additive scenes / tests legitimately spin up a second LifetimeScope.
            Assert.AreEqual(expected: 1, actual: logger2.DebugCount,
                message: "Duplicate start should be reported exactly once via Debug.");
            Assert.AreEqual(expected: 0, actual: logger2.WarnCount,
                message: "Duplicate start must not emit a Warning.");

            first.Dispose();
            second.Dispose();
        }

        [Test]
        public void ResetStaticState_ClearsGuard_SoAFreshEntryPointCanReinitialize()
        {
            TestLogger logger1 = new();
            StubOrchestrator orchestrator1 = new();
            CoreAIGameEntryPoint first = new(logger: logger1, orchestrator: orchestrator1,
                policy: new AgentMemoryPolicy(), memoryStore: new StubMemoryStore());
            first.Start();
            Assert.AreSame(expected: orchestrator1, actual: CoreAIAgent.Orchestrator);

            // Simulates the SubsystemRegistration hook (Enter Play Mode without Domain Reload):
            // the stale _isInitialized guard is cleared alongside the facade.
            CoreAIGameEntryPoint.ResetStaticState();
            CoreAIAgent.Reset();

            TestLogger logger2 = new();
            StubOrchestrator orchestrator2 = new();
            CoreAIGameEntryPoint second = new(logger: logger2, orchestrator: orchestrator2,
                policy: new AgentMemoryPolicy(), memoryStore: new StubMemoryStore());
            second.Start();

            Assert.AreSame(expected: orchestrator2, actual: CoreAIAgent.Orchestrator,
                message: "After the guard is reset a new entry point must become owner and re-initialize the facade.");
            Assert.AreEqual(expected: 0, actual: logger2.DebugCount,
                message: "The fresh entry point must initialize as owner, not report a duplicate start.");

            first.Dispose();
            second.Dispose();
        }

        private sealed class TestLogger : ILog
        {
            public int DebugCount { get; private set; }
            public int WarnCount { get; private set; }

            public void Debug(string message, string tag = null)
            {
                DebugCount++;
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                WarnCount++;
            }

            public void Error(string message, string tag = null)
            {
            }
        }

        private sealed class StubOrchestrator : IAiOrchestrationService
        {
            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk { IsDone = true };
                await Task.CompletedTask;
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class StubMemoryStore : IAgentMemoryStore
        {
            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return System.Array.Empty<ChatMessage>();
            }
        }
    }
}
