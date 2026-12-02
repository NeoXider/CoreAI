using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using NUnit.Framework;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    public sealed class MultiplayerSessionIntegrationTests
    {
        private const string Role = "SharedTeacher";

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ChatAdmission_AssignsDistinctTracesBeforeDispatchAndPreservesExplicitTraces(bool streaming)
        {
            InMemoryAgentMemoryStore memory = new();
            CoreAiChatService service = new(orchestrator: new RecordingOrchestrator(memory: memory),
                actorIdentityProvider: Identity(actor: "trace-player", connection: "connection",
                    partition: "campaign"));
            AiTaskRequest first = new() { RoleId = Role, Hint = "first" };
            AiTaskRequest second = new() { RoleId = Role, Hint = "second", TraceId = "   " };
            AiTaskRequest explicitTrace = new() { RoleId = Role, Hint = "third", TraceId = " caller-trace " };
            foreach (AiTaskRequest request in new[] { first, second, explicitTrace })
                if (streaming)
                {
                    IAsyncEnumerable<LlmStreamChunk> stream = service.SendMessageStreamingAsync(request: request);
                    Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: request.TraceId),
                        message: "Streaming admission binds correlation before enumeration.");
                    await foreach (LlmStreamChunk chunk in stream)
                    {
                    }
                }
                else
                {
                    await service.SendMessageAsync(request: request);
                }

            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: first.TraceId));
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: second.TraceId));
            Assert.AreNotEqual(expected: first.TraceId, actual: second.TraceId,
                message: "Separate turns need separate generated traces.");
            Assert.AreEqual(expected: " caller-trace ", actual: explicitTrace.TraceId);
        }

        [Test]
        public async Task ActorStop_CancelsOnlyMatchingConnectionWithSameRoleAndEmptyLogicalScope()
        {
            MutableScopeProvider provider = new();
            InMemoryAgentMemoryStore backing = new();
            ScopedAgentMemoryStoreDecorator memory = new(inner: backing, scopeProvider: provider);
            IActorIdentityProvider identityA =
                Identity(actor: "player-a", connection: "connection-a", partition: "campaign");
            IActorIdentityProvider identityB =
                Identity(actor: "player-b", connection: "connection-b", partition: "campaign");
            BlockingOrchestrator inner = new(memory: memory);
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 }, scopeProvider: provider);
            CoreAiChatService serviceA = new(orchestrator: queue, memoryPolicy: null, settings: null,
                memoryStore: memory, logger: null, llmClient: null, cameraService: null,
                actorIdentityProvider: identityA, scopeProvider: provider);
            CoreAiChatService serviceB = new(orchestrator: queue, memoryPolicy: null, settings: null,
                memoryStore: memory, logger: null, llmClient: null, cameraService: null,
                actorIdentityProvider: identityB, scopeProvider: provider);
            // WHY: a chat request carries its actor's connection session id as the logical cancellation scope
            // (CreateTaskRequest does this in production). A user stop cancels that scope, so the fixture must
            // admit the same shape; an empty logical scope is independent work that a scoped stop leaves running.
            AiTaskRequest requestA = new()
            {
                RoleId = Role, Hint = "a history", CancellationScope = identityA.GetActorContext(roleId: Role).SessionId,
                ActorContext = identityA.GetActorContext(roleId: Role)
            };
            AiTaskRequest requestB = new()
            {
                RoleId = Role, Hint = "b history", CancellationScope = identityB.GetActorContext(roleId: Role).SessionId,
                ActorContext = identityB.GetActorContext(roleId: Role)
            };
            Task<string> first = serviceA.SendMessageAsync(request: requestA);
            Task<string> second = serviceB.SendMessageAsync(request: requestB);
            try
            {
                await RequireCompletion(task: inner.BothStarted.Task);
                serviceA.StopAgent(roleId: Role, actorContext: requestA.ActorContext);
                await RequireCompletion(task: first);
                Assert.IsTrue(condition: first.IsCanceled,
                    message: "Actor A's admitted request must observe connection cancellation.");
                Assert.IsFalse(condition: second.IsCompleted,
                    message: "Another actor using the same role must remain active.");
                Assert.AreEqual(expected: 0, actual: inner.GlobalCancellationCalls);

                serviceA.ClearContext(roleId: Role, clearChatHistory: true, clearLongTermMemory: false,
                    actorContext: requestA.ActorContext);
                Assert.IsFalse(condition: serviceA.TryGetPersistedChatHistory(roleId: Role, messages: out _,
                    maxMessages: 0, actorContext: requestA.ActorContext));
                Assert.IsTrue(condition: serviceB.TryGetPersistedChatHistory(roleId: Role,
                    messages: out ChatMessage[] history,
                    maxMessages: 0, actorContext: requestB.ActorContext));
                Assert.AreEqual(expected: "b history", actual: history[0].Content);

                inner.Release.TrySetResult(result: true);
                Assert.AreEqual(expected: "done", actual: await second);
            }
            finally
            {
                inner.Release.TrySetResult(result: true);
                queue.Dispose();
                await Observe(task: first);
                await Observe(task: second);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task AdmittedChat_BindsProviderOnceIncludingAnEmptySnapshot(bool emptyAtAdmission)
        {
            MutableScopeProvider provider = new()
            {
                Current = emptyAtAdmission
                    ? AgentMemoryScope.Empty
                    : new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "episode-a", topicId: "")
            };
            IActorIdentityProvider identity =
                Identity(actor: "provider-player", connection: "connection", partition: "");
            ScopedAgentMemoryStoreDecorator memory = new(
                inner: new InMemoryAgentMemoryStore(), scopeProvider: provider);
            RecordingOrchestrator inner = new(memory: memory);
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 }, scopeProvider: provider);
            CoreAiChatService service = new(orchestrator: queue, memoryPolicy: null, settings: null,
                memoryStore: memory, logger: null, llmClient: null, cameraService: null,
                actorIdentityProvider: identity, scopeProvider: provider);
            AiTaskRequest request = service.CreateTaskRequest(userText: "frozen history", roleId: Role);
            int callsAtAdmission = provider.Calls;
            provider.Current =
                new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "episode-b", topicId: "");

            Assert.AreEqual(expected: "done", actual: await service.SendMessageAsync(request: request));
            Assert.AreEqual(expected: callsAtAdmission, actual: provider.Calls,
                message: "A bound empty snapshot must not reread mutable provider state.");
            Assert.IsTrue(condition: service.TryGetPersistedChatHistory(roleId: Role,
                messages: out ChatMessage[] admitted,
                maxMessages: 0, actorContext: request.ActorContext));
            Assert.AreEqual(expected: "frozen history", actual: admitted[0].Content);
            Assert.IsFalse(
                condition: service.TryGetPersistedChatHistory(roleId: Role, messages: out _, maxMessages: 0,
                    actorContext: identity.GetActorContext(roleId: Role)),
                message: "A fresh provider-selected partition must not read an earlier admitted partition.");
        }

        [Test]
        public async Task StreamingAdmission_FreezesProviderBeforeTheConsumerStartsEnumeration()
        {
            MutableScopeProvider provider = new()
            {
                Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "episode-a", topicId: "")
            };
            IActorIdentityProvider identity = Identity(actor: "stream-player", connection: "connection", partition: "");
            ScopedAgentMemoryStoreDecorator memory = new(
                inner: new InMemoryAgentMemoryStore(), scopeProvider: provider);
            RecordingOrchestrator inner = new(memory: memory);
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 }, scopeProvider: provider);
            CoreAiChatService service = new(orchestrator: queue, memoryPolicy: null, settings: null,
                memoryStore: memory, logger: null, llmClient: null, cameraService: null,
                actorIdentityProvider: identity, scopeProvider: provider);
            AiTaskRequest request = new()
            {
                RoleId = Role, Hint = "stream history", ActorContext = identity.GetActorContext(roleId: Role)
            };
            IAsyncEnumerable<LlmStreamChunk> stream = service.SendMessageStreamingAsync(request: request);
            int callsAtAdmission = provider.Calls;
            ActorContext admittedActor = request.ActorContext.Value;
            provider.Current =
                new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "episode-b", topicId: "");
            request.ActorContext =
                Identity(actor: "other-player", connection: "other-connection", partition: "episode-b")
                    .GetActorContext(roleId: Role);
            request.Hint = "caller replacement";
            request.TraceId = "caller replacement trace";
            await foreach (LlmStreamChunk chunk in stream)
                Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);

            Assert.AreEqual(expected: callsAtAdmission, actual: provider.Calls);
            Assert.IsTrue(condition: service.TryGetPersistedChatHistory(roleId: Role,
                messages: out ChatMessage[] history,
                maxMessages: 0, actorContext: admittedActor));
            Assert.AreEqual(expected: "stream history", actual: history[0].Content);
            Assert.IsFalse(
                condition: service.TryGetPersistedChatHistory(roleId: Role, messages: out _, maxMessages: 0,
                    actorContext: request.ActorContext),
                message: "Mutating the caller request cannot replace the already admitted actor or payload.");
        }

        [Test]
        public void HistoryHydrationAndClear_UseTheSuppliedActorInsteadOfServiceDefault()
        {
            MutableScopeProvider provider = new();
            ScopedAgentMemoryStoreDecorator memory = new(
                inner: new InMemoryAgentMemoryStore(), scopeProvider: provider);
            IActorIdentityProvider first = Identity(actor: "player-a", connection: "first", partition: "campaign");
            IActorIdentityProvider second = Identity(actor: "player-b", connection: "second", partition: "campaign");
            ActorContext actorA = first.GetActorContext(roleId: Role);
            ActorContext actorB = second.GetActorContext(roleId: Role);
            using (AgentMemoryActorScope.Enter(actorContext: actorA, scopeProvider: provider, roleId: Role))
            {
                memory.AppendChatMessage(roleId: Role, role: "user", content: "a");
            }

            using (AgentMemoryActorScope.Enter(actorContext: actorB, scopeProvider: provider, roleId: Role))
            {
                memory.AppendChatMessage(roleId: Role, role: "user", content: "b");
            }

            CoreAiChatService service = new(orchestrator: new RecordingOrchestrator(memory: memory), memoryPolicy: null,
                settings: null, memoryStore: memory,
                logger: null, llmClient: null, cameraService: null, actorIdentityProvider: first,
                scopeProvider: provider);

            Assert.IsTrue(condition: service.TryGetPersistedChatHistory(roleId: Role,
                messages: out ChatMessage[] visible, maxMessages: 0, actorContext: actorB));
            Assert.AreEqual(expected: "b", actual: visible[0].Content);
            service.ClearContext(roleId: Role, clearChatHistory: true, clearLongTermMemory: false,
                actorContext: actorB);
            Assert.IsFalse(condition: service.TryGetPersistedChatHistory(roleId: Role, messages: out _, maxMessages: 0,
                actorContext: actorB));
            Assert.IsTrue(condition: service.TryGetPersistedChatHistory(roleId: Role,
                messages: out ChatMessage[] retained, maxMessages: 0, actorContext: actorA));
            Assert.AreEqual(expected: "a", actual: retained[0].Content);
        }

        [Test]
        public void ReconnectingActor_RetainsHistoryWhenHostReusesItsDurablePartition()
        {
            MutableScopeProvider provider = new();
            ScopedAgentMemoryStoreDecorator memory = new(
                inner: new InMemoryAgentMemoryStore(), scopeProvider: provider);
            ActorContext first = Identity(actor: "player", connection: "old-connection", partition: "campaign")
                .GetActorContext(roleId: Role);
            ActorContext replacement = Identity(actor: "player", connection: "new-connection", partition: "campaign")
                .GetActorContext(roleId: Role);
            using (AgentMemoryActorScope.Enter(actorContext: first, scopeProvider: provider, roleId: Role))
            {
                memory.AppendChatMessage(roleId: Role, role: "user", content: "retained");
            }

            using (AgentMemoryActorScope.Enter(actorContext: replacement, scopeProvider: provider, roleId: Role))
            {
                Assert.AreEqual(expected: "retained", actual: memory.GetChatHistory(roleId: Role)[0].Content);
            }
        }

        [Test]
        public void ActorKeyedFactory_SharesUntilFinalSessionReleaseAndAcceptsHostReplacement()
        {
            List<FakeChat> created = new();
            using ActorKeyedInGameLlmChatServiceFactory factory = new(() =>
            {
                FakeChat chat = new();
                created.Add(item: chat);
                return chat;
            });
            ActorContext first = Identity(actor: "actor", connection: "connection-a", partition: "campaign")
                .GetActorContext(roleId: Role);
            ActorContext second = Identity(actor: "actor", connection: "connection-b", partition: "campaign")
                .GetActorContext(roleId: Role);
            IInGameLlmChatService shared = factory.Resolve(actorContext: first);
            Assert.AreSame(expected: shared, actual: factory.Resolve(actorContext: second));
            Assert.IsTrue(condition: factory.ReleaseActor(actorContext: first));
            Assert.IsFalse(condition: created[index: 0].Disposed);
            Assert.AreSame(expected: shared, actual: factory.Resolve(actorContext: second));
            Assert.IsFalse(condition: factory.ReleaseActor(actorContext: first),
                message: "Repeated release of one session is idempotent.");
            Assert.IsTrue(condition: factory.ReleaseActor(actorContext: second));
            Assert.IsTrue(condition: created[index: 0].Disposed);

            ContainerBuilder builder = new();
            builder.RegisterInstance<IInGameLlmChatServiceFactory>(instance: factory);
            builder.RegisterCorePortable();
            using IObjectResolver container = builder.Build();
            Assert.AreSame(expected: factory, actual: container.Resolve<IInGameLlmChatServiceFactory>(),
                message: "Host registrations must replace the default actor-keyed ownership policy.");
        }

        private static IActorIdentityProvider Identity(string actor, string connection, string partition)
        {
            AgentMemoryScope scope = string.IsNullOrEmpty(value: partition)
                ? AgentMemoryScope.Empty
                : new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: partition, topicId: "chat");
            return new LocalActorIdentityProvider(actorId: actor, sessionId: connection, worldId: "",
                grants: ActorGrantSet.None, memoryScope: scope);
        }

        private static async Task RequireCompletion(Task task)
        {
            Task winner = await Task.WhenAny(task, Task.Delay(delay: TimeSpan.FromSeconds(value: 5)));
            Assert.AreSame(expected: task, actual: winner,
                message: "The deterministic session fixture did not finish within its hang guard.");
        }

        private static async Task Observe(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            public AgentMemoryScope Current = AgentMemoryScope.Empty;
            public int Calls;

            public AgentMemoryScope GetScope(string roleId)
            {
                Calls++;
                return Current;
            }
        }

        private class RecordingOrchestrator : IAiOrchestrationService, IAiActorContextResolver
        {
            protected readonly IAgentMemoryStore Memory;

            public RecordingOrchestrator(IAgentMemoryStore memory)
            {
                Memory = memory;
            }

            public ActorContext ResolveActorContext(AiTaskRequest request)
            {
                if (request.ActorContext == null)
                    throw new InvalidOperationException(message: "The fixture requires a supplied actor.");
                request.ActorContext.Value.AssertTrusted();
                return request.ActorContext.Value;
            }

            public virtual Task<string> RunTaskAsync(AiTaskRequest request,
                CancellationToken cancellationToken = default)
            {
                using (AgentMemoryActorScope.Enter(actorContext: request.ActorContext.Value))
                {
                    Memory.AppendChatMessage(roleId: request.RoleId, role: "user", content: request.Hint);
                }

                return Task.FromResult(result: "done");
            }

            public int GlobalCancellationCalls { get; private set; }

            public void CancelTasks(string scope)
            {
                GlobalCancellationCalls++;
            }
        }

        private sealed class BlockingOrchestrator : RecordingOrchestrator
        {
            private int _started;

            public TaskCompletionSource<bool> BothStarted { get; } =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Release { get; } =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public BlockingOrchestrator(IAgentMemoryStore memory) : base(memory: memory)
            {
            }

            public override async Task<string> RunTaskAsync(AiTaskRequest request,
                CancellationToken cancellationToken = default)
            {
                await base.RunTaskAsync(request: request, cancellationToken: cancellationToken);
                if (Interlocked.Increment(location: ref _started) == 2) BothStarted.TrySetResult(result: true);
                TaskCompletionSource<bool> interrupted =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() =>
                           interrupted.TrySetCanceled(cancellationToken: cancellationToken)))
                {
                    Task winner = await Task.WhenAny(Release.Task, interrupted.Task);
                    await winner;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return "done";
            }
        }

        private sealed class FakeChat : IInGameLlmChatService, IDisposable
        {
            public bool Disposed;
            public int HistoryPairCount => 0;

            public Task<LlmCompletionResult> SendPlayerMessageAsync(string message,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "done" });
            }

            public void ClearHistory()
            {
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }
    }
}
