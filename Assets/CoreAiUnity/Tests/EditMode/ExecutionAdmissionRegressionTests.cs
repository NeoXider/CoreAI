using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Admission snapshots, connection cancellation and bounded streaming backlog contracts.</summary>
    public sealed class ExecutionAdmissionRegressionTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task MemoryScope_RealQueuedInnerKeepsAdmissionPartitionAcrossWaitAndProviderAwait(bool streaming)
        {
            MemoryScenario scenario = new();
            AgentMemoryScope first = Scope(userId: "first");
            AgentMemoryScope second = Scope(userId: "second");
            scenario.Seed(scope: first, text: "first-seed");
            scenario.Seed(scope: second, text: "second-seed");
            scenario.ScopeProvider.Current = first;
            using QueuedAiOrchestrator queue = new(inner: scenario.Core,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scenario.ScopeProvider);
            Task<string> blocker = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = "Other", Hint = "blocker" });
            await EventuallyAsync(() => scenario.Provider.CallCount == 1);
            AiTaskRequest request = new() { RoleId = "Teacher", Hint = "admitted-question", SourceTag = "Chat" };
            Task turn = streaming
                ? DrainAsync(source: queue.RunStreamingAsync(task: request))
                : queue.RunTaskAsync(task: request);
            ActorContext admittedActor = request.ActorContext.Value;
            request.ActorContext = Actor(actorId: "changed-after-admission", sessionId: "changed-connection");
            scenario.ScopeProvider.Current = second;
            scenario.Provider.Finish(index: 0, content: "blocker");
            await EventuallyAsync(() => scenario.Provider.CallCount == 2);
            string promptHistory = "";
            foreach (Microsoft.Extensions.AI.ChatMessage message in scenario.Provider.RequestAt(index: 1).ChatHistory)
                promptHistory += message.Text;
            StringAssert.Contains(expected: "first-seed", actual: promptHistory);
            StringAssert.DoesNotContain(expected: "second-seed", actual: promptHistory);
            scenario.ScopeProvider.Current = Scope(userId: "third");
            scenario.Provider.Finish(index: 1, content: "admitted-answer");
            await turn;
            await blocker;
            Assert.AreEqual(expected: 2, actual: scenario.ScopeProvider.Calls,
                message: "Queue admission must capture each effective scope once; the real inner must preserve it.");
            ChatMessage[] admitted = scenario.History(actor: admittedActor);
            Assert.AreEqual(expected: 3, actual: admitted.Length);
            Assert.AreEqual(expected: "admitted-question", actual: admitted[1].Content);
            Assert.AreEqual(expected: "admitted-answer", actual: admitted[2].Content);
            using (AgentMemoryActorScope.Enter(scope: second))
            {
                Assert.AreEqual(expected: 1, actual: scenario.Memory.GetChatHistory(roleId: "Teacher").Length);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task MemoryScope_CancelledPendingRealInnerRecordsOnlyAdmissionPartition(bool streaming)
        {
            MemoryScenario scenario = new();
            scenario.ScopeProvider.Current = Scope(userId: "first");
            using QueuedAiOrchestrator queue = new(inner: scenario.Core,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scenario.ScopeProvider);
            Task<string> blocker = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = "Other", Hint = "blocker" });
            using CancellationTokenSource cancellation = new();
            AiTaskRequest request = new() { RoleId = "Teacher", Hint = "pending-question", SourceTag = "Chat" };
            Task turn = streaming
                ? DrainAsync(source: queue.RunStreamingAsync(task: request, cancellationToken: cancellation.Token))
                : queue.RunTaskAsync(task: request, cancellationToken: cancellation.Token);
            scenario.ScopeProvider.Current = Scope(userId: "second");
            cancellation.Cancel();
            await EventuallyAsync(() => turn.IsCompleted);
            if (streaming) await turn;
            else Assert.CatchAsync<OperationCanceledException>(async () => await turn);
            ChatMessage[] history = scenario.History(actor: request.ActorContext.Value);
            Assert.AreEqual(expected: 1, actual: history.Length);
            Assert.AreEqual(expected: "pending-question", actual: history[0].Content);
            using (AgentMemoryActorScope.Enter(scope: Scope(userId: "second")))
            {
                Assert.AreEqual(expected: 0, actual: scenario.Memory.GetChatHistory(roleId: "Teacher").Length);
            }

            Assert.AreEqual(expected: 1, actual: scenario.Provider.CallCount);
            scenario.Provider.Finish(index: 0, content: "blocker");
            await blocker;
        }

        [Test]
        public async Task MemoryScope_DirectInterleavedTaskAndStreamKeepSeparateActorsAndRestoreAmbientScope()
        {
            MemoryScenario scenario = new();
            AiTaskRequest first = Request(roleId: "Teacher", hint: "first-question",
                actor: Actor(actorId: "first", sessionId: "first-connection"));
            AiTaskRequest second = Request(roleId: "Teacher", hint: "second-question",
                actor: Actor(actorId: "second", sessionId: "second-connection"));
            AgentMemoryScope outer = Scope(userId: "ambient");
            using (AgentMemoryActorScope.Enter(scope: outer))
            {
                scenario.ScopeProvider.Current = Scope(userId: "first");
                Task<string> firstTurn = scenario.Core.RunTaskAsync(task: first);
                scenario.ScopeProvider.Current = Scope(userId: "second");
                Task<List<LlmStreamChunk>> secondTurn =
                    DrainAsync(source: scenario.Core.RunStreamingAsync(task: second));
                await EventuallyAsync(() => scenario.Provider.CallCount == 2);
                scenario.ScopeProvider.Current = Scope(userId: "third");
                scenario.Provider.Finish(index: 1, content: "second-answer");
                await secondTurn;
                scenario.Provider.Finish(index: 0, content: "first-answer");
                await firstTurn;
                Assert.AreEqual(expected: 2, actual: scenario.ScopeProvider.Calls);
                Assert.AreEqual(expected: "first-question",
                    actual: scenario.History(actor: first.ActorContext.Value)[0].Content);
                Assert.AreEqual(expected: "first-answer",
                    actual: scenario.History(actor: first.ActorContext.Value)[1].Content);
                Assert.AreEqual(expected: "second-question",
                    actual: scenario.History(actor: second.ActorContext.Value)[0].Content);
                Assert.AreEqual(expected: "second-answer",
                    actual: scenario.History(actor: second.ActorContext.Value)[1].Content);
                Assert.AreEqual(expected: 0, actual: scenario.Memory.GetChatHistory(roleId: "Teacher").Length,
                    message: "Direct turns must restore the caller's outer memory context.");
                scenario.Memory.AppendChatMessage(roleId: "Teacher", role: "user", content: "ambient-marker",
                    persistToDisk: false);
            }

            using (AgentMemoryActorScope.Enter(scope: outer))
            {
                Assert.AreEqual(expected: "ambient-marker",
                    actual: scenario.Memory.GetChatHistory(roleId: "Teacher")[0].Content);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task MemoryScope_DirectFrozenEmptyDoesNotFallBackAfterProviderChanges(bool streaming)
        {
            MemoryScenario scenario = new();
            scenario.ScopeProvider.Current = AgentMemoryScope.Empty;
            AiTaskRequest request = new() { RoleId = "Teacher", Hint = "empty-scope-question", SourceTag = "Chat" };
            Task turn = streaming
                ? DrainAsync(source: scenario.Core.RunStreamingAsync(task: request))
                : scenario.Core.RunTaskAsync(task: request);
            await EventuallyAsync(() => scenario.Provider.CallCount == 1);
            scenario.ScopeProvider.Current = Scope(userId: "new-user");
            scenario.Provider.Finish(index: 0, content: "empty-scope-answer");
            await turn;
            Assert.AreEqual(expected: 1, actual: scenario.ScopeProvider.Calls);
            Assert.AreEqual(expected: 2, actual: scenario.History(actor: request.ActorContext.Value).Length);
            using (AgentMemoryActorScope.Enter(scope: Scope(userId: "new-user")))
            {
                Assert.AreEqual(expected: 0, actual: scenario.Memory.GetChatHistory(roleId: "Teacher").Length);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task MemoryScope_DirectFailureOrCancellationRestoresAmbientScope(bool cancellation)
        {
            MemoryScenario scenario = new();
            using CancellationTokenSource token = new();
            using (AgentMemoryActorScope.Enter(scope: Scope(userId: "outer")))
            {
                scenario.ScopeProvider.Current = Scope(userId: "first");
                AiTaskRequest request = new() { RoleId = "Teacher", Hint = "failed-question", SourceTag = "Chat" };
                Task<LlmCompletionResult> turn =
                    scenario.Core.RunTaskResultAsync(task: request, cancellationToken: token.Token);
                await EventuallyAsync(() => scenario.Provider.CallCount == 1);
                scenario.ScopeProvider.Current = Scope(userId: "second");
                if (cancellation) token.Cancel();
                else scenario.Provider.Fail(index: 0);
                if (cancellation) Assert.CatchAsync<OperationCanceledException>(async () => await turn);
                else Assert.IsFalse(condition: (await turn).Ok);
                Assert.AreEqual(expected: "failed-question",
                    actual: scenario.History(actor: request.ActorContext.Value)[0].Content);
                Assert.AreEqual(expected: 0, actual: scenario.Memory.GetChatHistory(roleId: "Teacher").Length);
            }
        }

        [Test]
        public void MemoryScope_NarrowGrantsPreservesFrozenEmptyBindingAndIdentity()
        {
            MutableScopeProvider provider = new() { Current = AgentMemoryScope.Empty };
            ActorContext original = new LocalActorIdentityProvider(actorId: "actor", sessionId: "connection",
                    worldId: "world",
                    grants: ActorGrantSet.Create(grants: new[] { "a", "b" }), memoryScope: AgentMemoryScope.Empty)
                .GetActorContext(roleId: "Teacher");
            ActorContext bound = AgentMemoryActorScope
                .Bind(actorContext: original, scopeProvider: provider, roleId: "Teacher")
                .NarrowGrants(restriction: ActorGrantSet.Create(grants: new[] { "a" }));
            provider.Current = Scope(userId: "changed");
            ActorContext rebound =
                AgentMemoryActorScope.Bind(actorContext: bound, scopeProvider: provider, roleId: "Teacher");
            Assert.IsTrue(condition: rebound.IsTrusted);
            Assert.IsTrue(condition: rebound.HasBoundMemoryScope);
            Assert.AreEqual(expected: original.ActorId, actual: rebound.ActorId);
            Assert.AreEqual(expected: original.SessionId, actual: rebound.SessionId);
            Assert.AreEqual(expected: original.RoleId, actual: rebound.RoleId);
            Assert.AreEqual(expected: original.WorldId, actual: rebound.WorldId);
            Assert.IsTrue(condition: rebound.Grants.Contains(grant: "a"));
            Assert.IsFalse(condition: rebound.Grants.Contains(grant: "b"));
            Assert.AreEqual(expected: "", actual: rebound.MemoryScope.UserId);
            Assert.AreEqual(expected: 1, actual: provider.Calls);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ActorCancellation_UnscopedSameRoleLeavesOtherActorAlive(bool streaming)
        {
            GateOrchestrator inner = new();
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });
            ActorContext firstActor = Actor(actorId: "first", sessionId: "connection-a");
            ActorContext secondActor = Actor(actorId: "second", sessionId: "connection-b");
            AiTaskRequest firstRequest = Request(roleId: "Teacher", hint: "first", actor: firstActor);
            Task first = streaming
                ? DrainAsync(source: queue.RunStreamingAsync(task: firstRequest))
                : queue.RunTaskAsync(task: firstRequest);
            Task<string> second =
                queue.RunTaskAsync(task: Request(roleId: "Teacher", hint: "second", actor: secondActor));
            Task<string> pending =
                queue.RunTaskAsync(task: Request(roleId: "Teacher", hint: "pending", actor: firstActor));
            try
            {
                await EventuallyAsync(() => inner.Gates.Count == 2);
                ((IActorAiTaskCancellation)queue).CancelActorTasks(actorContext: firstActor, roleId: " Teacher ");
                await EventuallyAsync(() => first.IsCompleted && pending.IsCompleted);
                if (streaming)
                {
                    List<LlmStreamChunk> chunks = await (Task<List<LlmStreamChunk>>)first;
                    Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                        actual: chunks[index: chunks.Count - 1].ErrorCode);
                }
                else
                {
                    Assert.CatchAsync<OperationCanceledException>(async () => await first);
                }

                Assert.CatchAsync<OperationCanceledException>(async () => await pending);
                Assert.IsFalse(condition: second.IsCompleted);
                Assert.AreEqual(expected: 1, actual: inner.Unstarted);
                inner.Gates[index: 1].TrySetResult(result: "survived");
                Assert.AreEqual(expected: "survived", actual: await second);
            }
            finally
            {
                foreach (TaskCompletionSource<string> gate in inner.Gates) gate.TrySetResult(result: "released");
            }
        }

        [Test]
        public void ActorCancellation_RequiresTrustedContext()
        {
            using QueuedAiOrchestrator queue = new(inner: new GateOrchestrator(),
                options: new AiOrchestrationQueueOptions());
            Assert.Throws<InvalidOperationException>(() =>
                ((IActorAiTaskCancellation)queue).CancelActorTasks(actorContext: default));
        }

        [TestCase(arg1: 0, arg2: 1024)]
        [TestCase(arg1: 2, arg2: 0)]
        [TestCase(arg1: -1, arg2: 1024)]
        public void StreamBudget_RequiresPositiveLimits(int chunks, int bytes)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new QueuedAiOrchestrator(inner: new GateOrchestrator(),
                options: new AiOrchestrationQueueOptions
                    { MaxBufferedStreamChunks = chunks, MaxBufferedStreamBytes = bytes }));
        }

        [Test]
        public async Task StreamBudget_PausedConsumerStopsUpstreamAndResumesWithoutLoss()
        {
            List<LlmStreamChunk> supplied = new();
            for (int index = 0; index < 8; index++) supplied.Add(item: new LlmStreamChunk { Text = index.ToString() });
            supplied.Add(item: new LlmStreamChunk
            {
                IsDone = true, TotalTokens = 37,
                ExecutedToolCalls = new[]
                {
                    new LlmToolCallTrace(name: "effect", success: true, durationMs: 1, source: "test", detail: "kept")
                }
            });
            BudgetOrchestrator inner = new(chunks: supplied);
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions
                    { MaxBufferedStreamChunks = 2, MaxBufferedStreamBytes = 1024 });
            await using IAsyncEnumerator<LlmStreamChunk> stream =
                queue.RunStreamingAsync(task: new AiTaskRequest()).GetAsyncEnumerator();
            Assert.IsTrue(condition: await stream.MoveNextAsync());
            Assert.AreEqual(expected: "0", actual: stream.Current.Text);
            await EventuallyAsync(() => inner.Produced == 4);
            (int BufferedChunks, long BufferedBytes, bool HasOversizedChunk)[] snapshot =
                queue.GetStreamingBufferSnapshotsForTests();
            Assert.AreEqual(expected: 1, actual: snapshot.Length);
            Assert.AreEqual(expected: 2, actual: snapshot[0].BufferedChunks);
            Assert.LessOrEqual(arg1: snapshot[0].BufferedBytes, arg2: 1024);
            Assert.IsFalse(condition: inner.Finished.Task.IsCompleted);
            string text = stream.Current.Text;
            LlmStreamChunk terminal = null;
            while (await stream.MoveNextAsync())
            {
                text += stream.Current.Text;
                if (stream.Current.IsDone) terminal = stream.Current;
            }

            Assert.AreEqual(expected: "01234567", actual: text);
            Assert.IsNotNull(anObject: terminal);
            Assert.AreEqual(expected: 37, actual: terminal.TotalTokens);
            Assert.AreEqual(expected: "kept", actual: terminal.ExecutedToolCalls[index: 0].Detail);
            await EventuallyAsync(() => inner.Finished.Task.IsCompleted);
        }

        [Test]
        public async Task StreamBudget_BytesPauseWriterBeforeChunkCountLimit()
        {
            QueuedAiOrchestrator.AsyncChunkQueue buffer = new(maxChunks: 8, maxBytes: 256);
            await buffer.WriteAsync(chunk: new LlmStreamChunk { Text = new string(c: 'a', count: 64) },
                cancellationToken: CancellationToken.None);
            Task next = buffer.WriteAsync(chunk: new LlmStreamChunk { Text = "b" },
                cancellationToken: CancellationToken.None).AsTask();
            Assert.IsFalse(condition: next.IsCompleted, message: "Retained bytes must apply even below the chunk cap.");
            Assert.AreEqual(expected: 1, actual: buffer.BufferedCount);
            Assert.LessOrEqual(arg1: buffer.BufferedBytes, arg2: 256);
            Assert.IsTrue(condition: buffer.TryTake(chunk: out LlmStreamChunk first));
            Assert.AreEqual(expected: new string(c: 'a', count: 64), actual: first.Text);
            await next;
            Assert.IsTrue(condition: buffer.TryTake(chunk: out LlmStreamChunk second));
            Assert.AreEqual(expected: "b", actual: second.Text);
            buffer.Complete();
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task StreamBudget_OversizedTerminalWaitsForHandoffAndSurvivesCancellation(bool dispose)
        {
            string detail = new(c: 'x', count: 1024);
            BudgetOrchestrator inner = new(chunks: new[]
            {
                new LlmStreamChunk { Text = "before" },
                new LlmStreamChunk
                {
                    Text = "last", IsDone = true, TotalTokens = 37,
                    ExecutedToolCalls = new[]
                    {
                        new LlmToolCallTrace(name: "effect", success: true, durationMs: 1, source: "test",
                            detail: detail)
                    }
                }
            });
            using CancellationTokenSource cancellation = new();
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxBufferedStreamChunks = 2, MaxBufferedStreamBytes = 512 });
            await using IAsyncEnumerator<LlmStreamChunk> stream =
                queue.RunStreamingAsync(task: new AiTaskRequest(), cancellationToken: cancellation.Token)
                    .GetAsyncEnumerator();
            Assert.IsTrue(condition: await stream.MoveNextAsync());
            Assert.AreEqual(expected: "before", actual: stream.Current.Text);
            await EventuallyAsync(() => queue.GetStreamingBufferSnapshotsForTests()[0].HasOversizedChunk);
            Assert.AreEqual(expected: 2, actual: inner.Produced);
            Assert.IsFalse(condition: inner.Finished.Task.IsCompleted,
                message: "Upstream cannot move past an oversized chunk before handoff.");
            Assert.AreEqual(expected: 0, actual: queue.GetStreamingBufferSnapshotsForTests()[0].BufferedChunks);
            if (dispose) queue.Dispose();
            else cancellation.Cancel();
            await EventuallyAsync(() => inner.Finished.Task.IsCompleted);
            Assert.IsTrue(condition: await stream.MoveNextAsync());
            Assert.IsTrue(condition: stream.Current.IsDone);
            Assert.AreEqual(expected: "last", actual: stream.Current.Text);
            Assert.AreEqual(expected: 37, actual: stream.Current.TotalTokens);
            Assert.AreEqual(expected: detail, actual: stream.Current.ExecutedToolCalls[index: 0].Detail);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: stream.Current.ErrorCode);
            Assert.IsFalse(condition: await stream.MoveNextAsync());
        }

        [Test]
        public async Task StreamBudget_OversizedChunkHandoffPreservesOrderAndAbandonmentReleasesWriter()
        {
            string oversized = new(c: 'x', count: 1024);
            BudgetOrchestrator inner = new(chunks: new[]
            {
                new LlmStreamChunk { Text = "first" }, new LlmStreamChunk { Text = oversized },
                new LlmStreamChunk { IsDone = true, TotalTokens = 37 }
            });
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxBufferedStreamChunks = 2, MaxBufferedStreamBytes = 512 });
            IAsyncEnumerator<LlmStreamChunk> stream =
                queue.RunStreamingAsync(task: new AiTaskRequest()).GetAsyncEnumerator();
            Assert.IsTrue(condition: await stream.MoveNextAsync());
            Assert.AreEqual(expected: "first", actual: stream.Current.Text);
            await EventuallyAsync(() => queue.GetStreamingBufferSnapshotsForTests()[0].HasOversizedChunk);
            Assert.IsTrue(condition: await stream.MoveNextAsync());
            Assert.AreEqual(expected: oversized, actual: stream.Current.Text);
            await stream.DisposeAsync();
            await EventuallyAsync(() => inner.Finished.Task.IsCompleted);
        }

        private static ActorContext Actor(string actorId, string sessionId)
        {
            return new LocalActorIdentityProvider(actorId: actorId, sessionId: sessionId, worldId: "world",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty).GetActorContext(roleId: "Teacher");
        }

        private static AgentMemoryScope Scope(string userId)
        {
            return new AgentMemoryScope(tenantId: "tenant", userId: userId, sessionId: "lesson", topicId: "topic");
        }

        private static AiTaskRequest Request(string roleId, string hint, ActorContext actor)
        {
            return new AiTaskRequest { RoleId = roleId, Hint = hint, SourceTag = "Chat", ActorContext = actor };
        }

        private static async Task<List<LlmStreamChunk>> DrainAsync(IAsyncEnumerable<LlmStreamChunk> source)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in source) chunks.Add(item: chunk);
            return chunks;
        }

        private static async Task EventuallyAsync(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(value: 5);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(millisecondsDelay: 1);
            Assert.IsTrue(condition: condition(),
                message: "The controlled asynchronous operation did not reach its expected state.");
        }

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            public AgentMemoryScope Current;
            public int Calls;

            public AgentMemoryScope GetScope(string roleId)
            {
                Calls++;
                return Current;
            }
        }

        private sealed class MemoryScenario
        {
            public readonly MutableScopeProvider ScopeProvider = new();
            public readonly GatedClient Provider = new();
            public readonly ScopedAgentMemoryStoreDecorator Memory;
            public readonly AiOrchestrator Core;

            public MemoryScenario()
            {
                Memory = new ScopedAgentMemoryStoreDecorator(inner: new InMemoryAgentMemoryStore(),
                    scopeProvider: ScopeProvider);
                AgentMemoryPolicy policy = new();
                policy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 4096, persist: false);
                policy.ConfigureChatHistory(roleId: "Other", enabled: true, tokens: 4096, persist: false);
                Core = new AiOrchestrator(authority: new Authority(), llm: Provider, commandSink: new Sink(),
                    telemetry: new Telemetry(),
                    promptComposer: new AiPromptComposer(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                        userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null),
                    memoryStore: Memory, memoryPolicy: policy, structuredPolicy: null, metrics: null,
                    settings: new CoreAISettingsOptions { EnableStreaming = false },
                    actorIdentityProvider: new LocalActorIdentityProvider(), contextManager: null, traceSink: null,
                    contextBudgetPolicy: null, tokenEstimator: null, compactionCoordinator: null,
                    scopeProvider: ScopeProvider);
            }

            public void Seed(AgentMemoryScope scope, string text)
            {
                using (AgentMemoryActorScope.Enter(scope: scope))
                {
                    Memory.AppendChatMessage(roleId: "Teacher", role: "assistant", content: text, persistToDisk: false);
                }
            }

            public ChatMessage[] History(ActorContext actor)
            {
                using (AgentMemoryActorScope.Enter(actorContext: actor))
                {
                    return Memory.GetChatHistory(roleId: "Teacher");
                }
            }
        }

        private sealed class Authority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class Sink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class Telemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class GatedClient : ILlmClient
        {
            private readonly object _gate = new();
            private readonly List<LlmCompletionRequest> _requests = new();
            private readonly List<TaskCompletionSource<LlmCompletionResult>> _results = new();

            public int CallCount
            {
                get
                {
                    lock (_gate)
                    {
                        return _requests.Count;
                    }
                }
            }

            public LlmCompletionRequest RequestAt(int index)
            {
                lock (_gate)
                {
                    return _requests[index: index];
                }
            }

            public void Finish(int index, string content)
            {
                lock (_gate)
                {
                    _results[index: index]
                        .TrySetResult(result: new LlmCompletionResult { Ok = true, Content = content });
                }
            }

            public void Fail(int index)
            {
                lock (_gate)
                {
                    _results[index: index].TrySetResult(result: new LlmCompletionResult
                        { Ok = false, ErrorCode = LlmErrorCode.ProviderError, Error = "Expected test failure." });
                }
            }

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<LlmCompletionResult> result =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate)
                {
                    _requests.Add(item: request);
                    _results.Add(item: result);
                }

                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => result.TrySetCanceled(cancellationToken: cancellationToken));
                return await result.Task;
            }
        }

        private sealed class GateOrchestrator : IAiOrchestrationService, IUnstartedAiTurnRecorder
        {
            public readonly List<TaskCompletionSource<string>> Gates = new();
            public int Unstarted;

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<string> gate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                Gates.Add(item: gate);
                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => gate.TrySetCanceled(cancellationToken: cancellationToken));
                return await gate.Task;
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                string result = await RunTaskAsync(task: task, cancellationToken: cancellationToken);
                yield return new LlmStreamChunk { Text = result, IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public void RecordUnstartedUserTurn(AiTaskRequest task)
            {
                Unstarted++;
            }
        }

        private sealed class BudgetOrchestrator : IAiOrchestrationService
        {
            private readonly IReadOnlyList<LlmStreamChunk> _chunks;
            public int Produced;

            public readonly TaskCompletionSource<bool> Finished =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public BudgetOrchestrator(IReadOnlyList<LlmStreamChunk> chunks)
            {
                _chunks = chunks;
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: "unused");
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                try
                {
                    foreach (LlmStreamChunk chunk in _chunks)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Interlocked.Increment(location: ref Produced);
                        yield return chunk;
                    }
                }
                finally
                {
                    Finished.TrySetResult(result: true);
                }
            }
        }
    }
}
