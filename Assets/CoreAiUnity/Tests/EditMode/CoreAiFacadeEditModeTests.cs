using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using NUnit.Framework;
using CoreAI;
using UnityEngine;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the static <see cref="CoreAi"/> facade when no
    /// <c>CoreAILifetimeScope</c> is present in the scene.
    /// </summary>
    public sealed class CoreAiFacadeEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;
        private readonly List<CoreAISettingsAsset> _ownedSettings = new();

        /// <summary>
        /// WHY this fixture detaches: it asserts through Assert.ThrowsAsync/CatchAsync, which BLOCK
        /// the calling thread until the awaited delegate finishes — being inside an async test does
        /// not change that. Under Unity's SynchronizationContext the delegate's continuation is
        /// posted back to that same blocked thread, and the editor deadlocks with no results file.
        /// </summary>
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
            try
            {
                foreach (CoreAISettingsAsset settings in _ownedSettings)
                    UnityEngine.Object.DestroyImmediate(obj: settings);
            }
            finally
            {
                _ownedSettings.Clear();
            }
        }

        private CoreAISettingsAsset CreateSettings()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _ownedSettings.Add(item: settings);
            settings.ConfigureOffline();
            return settings;
        }

        [SetUp]
        public void ResetFacade()
        {
            CoreAi.Invalidate();
        }

        [Test]
        public void IsReady_WithoutLifetimeScope_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAi.IsReady,
                message: "Without a CoreAILifetimeScope in the scene the facade must not report itself ready");
        }

        [Test]
        public void IsReady_ConcurrentWithResolverMutation_DoesNotThrowOrDeadlock()
        {
            // IsReady mutates shared resolver state via TryResolve; it must take SyncRoot like every
            // other resolver entry point so it cannot race a concurrent SetResolver and corrupt the
            // cached fields. A stub resolver keeps TryResolve off the Unity-main-thread scene lookup.
            CoreAi.SetResolver(() => new TestStubOrchestrator());

            Exception captured = null;
            Task[] workers = new Task[8];
            for (int i = 0; i < workers.Length; i++)
            {
                bool mutator = i % 2 == 0;
                workers[i] = Task.Run(() =>
                {
                    try
                    {
                        for (int n = 0; n < 500; n++)
                            if (mutator)
                                CoreAi.SetResolver(() => new TestStubOrchestrator());
                            else
                                _ = CoreAi.IsReady;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(location1: ref captured, value: ex, comparand: null);
                    }
                });
            }

            Assert.IsTrue(condition: Task.WaitAll(tasks: workers, timeout: TimeSpan.FromSeconds(value: 10)),
                message: "Concurrent IsReady/SetResolver workers should finish without deadlocking.");
            Assert.IsNull(anObject: captured,
                message: $"IsReady must acquire SyncRoot so it is thread-safe: {captured}");
        }

        [Test]
        public void Invalidate_DoesNotThrow_WhenCalledMultipleTimes()
        {
            Assert.DoesNotThrow(() => CoreAi.Invalidate());
            Assert.DoesNotThrow(() => CoreAi.Invalidate());
            Assert.DoesNotThrow(() => CoreAi.Invalidate());
        }

        [Test]
        public void GetSettings_WithoutLifetimeScope_ReturnsNull()
        {
            ICoreAISettings settings = CoreAi.GetSettings();
            Assert.IsNull(anObject: settings,
                message:
                "Without a scope GetSettings returns null (the caller is expected to use CoreAISettings.Instance itself)");
        }

        [Test]
        public void GetChatService_WithoutLifetimeScope_ThrowsInvalidOperation()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => CoreAi.GetChatService());
            StringAssert.Contains(expected: "CoreAILifetimeScope", actual: ex.Message,
                message: "The exception must point at where to look for the problem");
        }

        [Test]
        public void TryGetChatService_WithoutLifetimeScope_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAi.TryGetChatService(chatService: out _),
                message: "Without a scope TryGet does not throw and returns false");
        }

        [Test]
        public void GetOrchestrator_WithoutLifetimeScope_ThrowsInvalidOperation()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => CoreAi.GetOrchestrator());
            StringAssert.Contains(expected: "IAiOrchestrationService", actual: ex.Message,
                message: "The exception must explain that no orchestrator is registered");
        }

        [Test]
        public void TryGetOrchestrator_WithoutLifetimeScope_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAi.TryGetOrchestrator(orchestrator: out _));
        }

        [Test]
        public void SetResolver_OverridesOrchestratorResolution_ForTesting()
        {
            TestStubOrchestrator resolverOrchestrator = new();
            CoreAi.SetResolver(() => resolverOrchestrator);

            IAiOrchestrationService resolved = CoreAi.GetOrchestrator();

            Assert.AreSame(expected: resolverOrchestrator, actual: resolved);
            Assert.IsTrue(condition: CoreAi.IsReady);
            Assert.IsNull(anObject: CoreAi.GetSettings());
            Assert.IsTrue(condition: CoreAi.TryGetOrchestrator(orchestrator: out IAiOrchestrationService second));
            Assert.AreSame(expected: resolverOrchestrator, actual: second);
            Assert.AreSame(expected: resolverOrchestrator, actual: CoreAi.GetOrchestrator());
        }

        [Test]
        public async Task OrchestrateAsync_ProductionComposition_UsesActorDurableKeyAndSessionCancellation()
        {
            const string RoleId = "ActorWiringRegression";
            LocalActorIdentityProvider actorIdentityProvider = new(
                actorId: "facade-actor",
                sessionId: "facade-session",
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);
            RecordingMemoryStore backingStore = new();
            FixedMemoryScopeProvider legacyScopeProvider = new();
            ScopedAgentMemoryStoreDecorator memoryStore = new(inner: backingStore, scopeProvider: legacyScopeProvider);
            BlockingFirstLlmClient llmClient = new();
            CoreAISettingsAsset settings = CreateSettings();
            CoreAISettingsAsset otherSettings = CreateSettings();

            ContainerBuilder builder = new();
            builder.RegisterInstance<IActorIdentityProvider>(instance: actorIdentityProvider);
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();
            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);
            builder.RegisterAgentPrompts(manifest: null);
            builder.RegisterInstance<ILlmClient>(instance: llmClient);
            builder.RegisterInstance<IAiOrchestrationMetrics>(instance: new NullAiOrchestrationMetrics());
            builder.RegisterInstance(instance: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            builder.RegisterInstance<IAuthorityHost>(instance: new SoloAuthorityHost());
            builder.RegisterInstance<IAgentMemoryScopeProvider>(instance: legacyScopeProvider);
            builder.RegisterInstance<IAgentMemoryStore>(instance: memoryStore);
            builder.RegisterCorePortable(
                suppressDefaultConversationSummaryStore: false,
                suppressDefaultAgentMemoryStore: true);

            LocalActorIdentityProvider otherActorIdentityProvider = new(
                actorId: "facade-actor-2", sessionId: "facade-session-2", worldId: "", grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);
            SequentialLlmClient otherLlmClient = new();
            ContainerBuilder otherBuilder = new();
            otherBuilder.RegisterInstance<IActorIdentityProvider>(instance: otherActorIdentityProvider);
            otherBuilder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            otherBuilder.RegisterCore();
            otherBuilder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: otherSettings);
            otherBuilder.RegisterAgentPrompts(manifest: null);
            otherBuilder.RegisterInstance<ILlmClient>(instance: otherLlmClient);
            otherBuilder.RegisterInstance<IAiOrchestrationMetrics>(instance: new NullAiOrchestrationMetrics());
            otherBuilder.RegisterInstance(instance: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            otherBuilder.RegisterInstance<IAuthorityHost>(instance: new SoloAuthorityHost());
            otherBuilder.RegisterInstance<IAgentMemoryScopeProvider>(instance: legacyScopeProvider);
            otherBuilder.RegisterInstance<IAgentMemoryStore>(instance: memoryStore);
            otherBuilder.RegisterCorePortable(
                suppressDefaultConversationSummaryStore: false,
                suppressDefaultAgentMemoryStore: true);

            try
            {
                using IObjectResolver container = builder.Build();
                using IObjectResolver otherContainer = otherBuilder.Build();
                // WHY: a request for a role nothing defines fails loudly after the runtime-policy sprint. This
                // fixture's custom role must be registered in both compositions; a prompt provider alone is not
                // enough, and the wiring under test (durable key + actor cancellation) is unchanged by doing so.
                container.Resolve<AgentMemoryPolicy>().ConfigureRole(roleId: RoleId);
                otherContainer.Resolve<AgentMemoryPolicy>().ConfigureRole(roleId: RoleId);
                IAiOrchestrationService orchestrator = container.Resolve<IAiOrchestrationService>();
                IAiOrchestrationService otherOrchestrator = otherContainer.Resolve<IAiOrchestrationService>();
                CoreAi.SetResolver(() => orchestrator);

                AiTaskRequest firstRequest = new()
                {
                    RoleId = RoleId,
                    Hint = "first",
                    CancellationScope = "legacy-first"
                };
                Task<string> first = CoreAi.OrchestrateAsync(task: firstRequest);

                Task firstStarted = llmClient.FirstCallStarted.Task;
                Task startWinner = await Task.WhenAny(firstStarted, Task.Delay(delay: TimeSpan.FromSeconds(value: 5)));
                Assert.AreSame(expected: firstStarted, actual: startWinner,
                    message: "The first production request did not reach the LLM.");
                await firstStarted;

                // WHY: Distinct logical scopes remain independent; the host explicitly stops its actor session.
                CoreAi.StopAgent(roleId: RoleId, actorContext: firstRequest.ActorContext);

                AiTaskRequest secondRequest = new()
                {
                    RoleId = RoleId,
                    Hint = "second",
                    CancellationScope = "legacy-second"
                };
                Task<string> second = CoreAi.OrchestrateAsync(task: secondRequest);
                Task secondWinner = await Task.WhenAny(second, Task.Delay(delay: TimeSpan.FromSeconds(value: 5)));

                Assert.AreSame(expected: second, actual: secondWinner,
                    message: "A new logical scope must run after the host explicitly stops the actor session.");
                Assert.AreEqual(expected: "ok", actual: await second);
                // WHY: TaskCanceledException derives from OperationCanceledException, and
                // ThrowsAsync matches the exact type — CatchAsync accepts either.
                Assert.CatchAsync<OperationCanceledException>(async () => { await first; });

                ActorContext expectedActor = actorIdentityProvider.GetActorContext(roleId: RoleId);
                // WHY: AgentMemoryScopeKey.Resolve(ActorContext, roleId) does not replicate the
                // host-scope-provider fallback the real in-turn path uses, so it cannot predict this
                // key independently - assert the property it stands for directly instead: one single
                // key was used, and it is actor-derived, not the bare RoleId legacy key.
                Assert.AreEqual(expected: 1, actual: backingStore.SeenKeys.Length,
                    message: "Both requests of the same actor/session must resolve to one durable memory key.");
                string firstActorKey = backingStore.SeenKeys[0];
                StringAssert.IsMatch(pattern: "^actor-v1-[0-9a-f]{64}$", actual: firstActorKey,
                    message: "The scoped production memory store must receive the ActorId-derived durable key.");
                Assert.AreEqual(expected: expectedActor.ActorId, actual: firstRequest.ActorContext?.ActorId);
                Assert.AreEqual(expected: expectedActor.SessionId, actual: firstRequest.ActorContext?.SessionId);
                Assert.AreEqual(expected: expectedActor.ActorId, actual: secondRequest.ActorContext?.ActorId);
                Assert.AreEqual(expected: expectedActor.SessionId, actual: secondRequest.ActorContext?.SessionId);

                // WHY (F14): a key matching "^actor-v1-[0-9a-f]{64}$" alone proves nothing - any SHA-256 of
                // anything satisfies it. Run a second, different actor through the SAME long-lived
                // memoryStore/backingStore and assert its key differs from the first actor's: this is the
                // value assertion that would have caught F1 (an ActorId-agnostic pin merging two actors'
                // memory onto one key).
                CoreAi.SetResolver(() => otherOrchestrator);
                AiTaskRequest otherActorRequest = new()
                {
                    RoleId = RoleId,
                    Hint = "other-actor"
                };
                Assert.AreEqual(expected: "reply-1", actual: await CoreAi.OrchestrateAsync(task: otherActorRequest));

                Assert.AreEqual(expected: 2, actual: backingStore.SeenKeys.Length,
                    message: "A different actor must resolve to its own durable memory key.");
                Assert.IsFalse(
                    condition: string.Equals(a: backingStore.SeenKeys[0], b: backingStore.SeenKeys[1],
                        comparisonType: StringComparison.Ordinal),
                    message: "Two different actors must never collide on the same durable memory key.");
            }
            finally
            {
                CoreAi.Invalidate();
            }
        }

        [Test]
        public async Task OrchestrateAsync_ProductionComposition_ReconnectResumesOneDurableMemoryWithoutFork()
        {
            const string RoleId = "ReconnectMemoryRegression";
            // WHY: a genuine reconnect resumes the SAME lesson - the host looks tenant/user/topic up from
            // durable per-actor state, it does not re-roll them per socket. Only the low-level connection
            // id (ActorContext.SessionId, "used only for cancellation" - not part of AgentMemoryScope, so
            // not part of the durable key) changes between connections. Fixing this at the source (a stable
            // AgentMemoryScope across reconnects) is what keeps the actor on one durable key - no
            // process-wide pin in ScopedAgentMemoryStoreDecorator required, and no such pin can distinguish
            // this from a genuine tenant/topic change (see AgentMemoryActorScopeKeyEditModeTests'
            // OneLongLivedDecorator tests for the fork case).
            AgentMemoryScope stableLessonScope = new(tenantId: "school-tenant", userId: "learner-1",
                sessionId: "lesson-7", topicId: "unit-3");
            ReconnectingIdentityProvider identityProvider = new(
                actorId: "durable-reconnect-actor",
                sessionId: "session-before",
                memoryScope: stableLessonScope);
            RecordingMemoryStore backingStore = new();
            FixedMemoryScopeProvider legacyScopeProvider = new();
            ScopedAgentMemoryStoreDecorator memoryStore = new(
                inner: backingStore, scopeProvider: legacyScopeProvider);
            SequentialLlmClient llmClient = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<IActorIdentityProvider>(instance: identityProvider);
            builder.RegisterInstance<ICoreAISettings>(instance: new ProductionTestSettings());
            builder.RegisterInstance<ILlmClient>(instance: llmClient);
            builder.RegisterInstance<IAuthorityHost>(instance: new SoloAuthorityHost());
            builder.RegisterInstance<IAiGameCommandSink>(instance: new NoopCommandSink());
            builder.RegisterInstance<IAgentSystemPromptProvider>(instance: new StubPromptProvider());
            builder.RegisterInstance<IAgentUserPromptTemplateProvider>(
                instance: new NoAgentUserPromptTemplateProvider());
            builder.RegisterInstance<IAiOrchestrationMetrics>(instance: new NullAiOrchestrationMetrics());
            builder.RegisterInstance(instance: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            builder.RegisterInstance<IAgentMemoryScopeProvider>(instance: legacyScopeProvider);
            builder.RegisterInstance<IAgentMemoryStore>(instance: memoryStore);
            builder.RegisterCorePortable(
                suppressDefaultConversationSummaryStore: false,
                suppressDefaultAgentMemoryStore: true);

            using IObjectResolver container = builder.Build();
            IAiOrchestrationService orchestrator = container.Resolve<IAiOrchestrationService>();
            CoreAi.SetResolver(() => orchestrator);
            try
            {
                AiTaskRequest firstRequest = new()
                {
                    RoleId = RoleId,
                    Hint = "first-turn"
                };
                Assert.AreEqual(expected: "reply-1", actual: await CoreAi.OrchestrateAsync(task: firstRequest));
                ActorContext firstActor = firstRequest.ActorContext.Value;

                identityProvider.Reconnect(sessionId: "session-after", memoryScope: stableLessonScope);

                AiTaskRequest secondRequest = new()
                {
                    RoleId = RoleId,
                    Hint = "second-turn"
                };
                Assert.AreEqual(expected: "reply-2", actual: await CoreAi.OrchestrateAsync(task: secondRequest));
                ActorContext secondActor = secondRequest.ActorContext.Value;

                Assert.AreEqual(expected: firstActor.ActorId, actual: secondActor.ActorId);
                Assert.AreNotEqual(expected: firstActor.SessionId, actual: secondActor.SessionId);
                Assert.AreEqual(expected: firstActor.MemoryScope.TenantId, actual: secondActor.MemoryScope.TenantId);
                Assert.AreEqual(expected: firstActor.MemoryScope.UserId, actual: secondActor.MemoryScope.UserId);
                Assert.AreEqual(expected: firstActor.MemoryScope.TopicId, actual: secondActor.MemoryScope.TopicId);
                // WHY: the low-level connection SessionId differs (a genuine reconnect), but the durable
                // key must come out identical because it is derived from ActorId + AgentMemoryScope only -
                // never from ActorContext.SessionId. Proves the real production behavior directly: exactly
                // one durable key was ever written to, with no pin anywhere in the memory decorator.
                Assert.AreEqual(expected: 1, actual: backingStore.SeenKeys.Length,
                    message: "A reconnect that resumes the same AgentMemoryScope must never fork a durable actor " +
                             "into a second memory key.");
                string durableKey = backingStore.SeenKeys[0];
                StringAssert.IsMatch(pattern: "^actor-v1-[0-9a-f]{64}$", actual: durableKey);

                ChatMessage[] history = backingStore.GetChatHistory(roleId: durableKey);
                Assert.AreEqual(expected: 4, actual: history.Length);
                StringAssert.Contains(expected: "first-turn", actual: history[0].Content);
                Assert.AreEqual(expected: "reply-1", actual: history[1].Content);
                StringAssert.Contains(expected: "second-turn", actual: history[2].Content);
                Assert.AreEqual(expected: "reply-2", actual: history[3].Content);
            }
            finally
            {
                CoreAi.Invalidate();
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void StopAgent_UsesActorCancellationAcrossFacadeAndInjectedChatService(bool throughChatService)
        {
            RoleCancellationOrchestrator orchestrator = new();
            if (throughChatService)
            {
                Chat.CoreAiChatService service = new(orchestrator: orchestrator,
                    actorIdentityProvider: orchestrator.IdentityProvider);
                service.StopAgent(roleId: "Teacher");
            }
            else
            {
                CoreAi.SetResolver(() => orchestrator);
                try
                {
                    CoreAi.StopAgent(roleId: "Teacher");
                }
                finally
                {
                    CoreAi.Invalidate();
                }
            }

            Assert.AreEqual(expected: "Teacher", actual: orchestrator.StoppedRole);
            Assert.AreEqual(expected: "facade-stop-actor", actual: orchestrator.StoppedActor.ActorId);
            Assert.AreEqual(expected: "facade-stop-session", actual: orchestrator.StoppedActor.SessionId);
            if (throughChatService)
                Assert.AreEqual(expected: "facade-stop-session", actual: orchestrator.ScopedCancellation,
                    message: "The chat service stops only the actor's connection scope.");
            Assert.IsNull(anObject: orchestrator.StoppedScope,
                message: "Actor stop must not use global scope cancellation.");
            Assert.IsNull(anObject: orchestrator.GloballyStoppedRole,
                message: "Actor stop must not use global role cancellation.");
        }

        // WHY: the facade stops through IActorAiTaskCancellation, while the chat service stops the actor's
        // connection scope through IActorScopedAiTaskCancellation after the orchestration-policy sprint. The
        // fake records both seams so the same actor/role assertion covers both public entry points.
        private sealed class RoleCancellationOrchestrator : IAiOrchestrationService, IRoleAiTaskCancellation,
            IActorAiTaskCancellation, IActorScopedAiTaskCancellation, IAiActorContextResolver
        {
            public string StoppedRole;
            public string StoppedScope;
            public string ScopedCancellation;
            public string GloballyStoppedRole;
            public ActorContext StoppedActor;

            public IActorIdentityProvider IdentityProvider { get; } = new LocalActorIdentityProvider(
                actorId: "facade-stop-actor", sessionId: "facade-stop-session", worldId: "", grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: "");
            }

            public void CancelRoleTasks(string roleId)
            {
                GloballyStoppedRole = roleId;
            }

            public void CancelActorTasks(ActorContext actorContext, string roleId = null)
            {
                StoppedRole = roleId;
                StoppedActor = actorContext;
            }

            public void CancelActorScope(ActorContext actorContext, string roleId, string cancellationScope)
            {
                StoppedRole = roleId;
                StoppedActor = actorContext;
                ScopedCancellation = cancellationScope;
            }

            public ActorContext ResolveActorContext(AiTaskRequest request)
            {
                request.ActorContext ??= IdentityProvider.GetActorContext(roleId: request.RoleId);
                return request.ActorContext.Value;
            }

            public void CancelTasks(string cancellationScope)
            {
                StoppedScope = cancellationScope;
            }
        }

        private sealed class TestStubOrchestrator : IAiOrchestrationService
        {
            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk { IsDone = true };
                await Task.CompletedTask;
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class BlockingFirstLlmClient : ILlmClient
        {
            private int _callCount;

            public TaskCompletionSource<bool> FirstCallStarted { get; } =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                int call = Interlocked.Increment(location: ref _callCount);
                if (call == 1)
                {
                    FirstCallStarted.TrySetResult(result: true);
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                }

                return new LlmCompletionResult { Ok = true, Content = "ok" };
            }
        }

        private sealed class SequentialLlmClient : ILlmClient
        {
            private int _callCount;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                int call = Interlocked.Increment(location: ref _callCount);
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = $"reply-{call}"
                });
            }
        }

        private sealed class RecordingMemoryStore : IAgentMemoryStore
        {
            private readonly ConcurrentDictionary<string, byte> _seenKeys = new(comparer: StringComparer.Ordinal);
            private readonly InMemoryAgentMemoryStore _inner = new();

            public string[] SeenKeys => new List<string>(collection: _seenKeys.Keys).ToArray();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                Record(roleId: roleId);
                return _inner.TryLoad(roleId: roleId, state: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                Record(roleId: roleId);
                _inner.Save(roleId: roleId, state: state);
            }

            public void Clear(string roleId)
            {
                Record(roleId: roleId);
                _inner.Clear(roleId: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
                Record(roleId: roleId);
                _inner.ClearChatHistory(roleId: roleId);
            }

            public void AppendChatMessage(
                string roleId,
                string role,
                string content,
                bool persistToDisk = true)
            {
                Record(roleId: roleId);
                _inner.AppendChatMessage(roleId: roleId, role: role, content: content, persistToDisk: persistToDisk);
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                Record(roleId: roleId);
                return _inner.GetChatHistory(roleId: roleId, maxMessages: maxMessages);
            }

            private void Record(string roleId)
            {
                _seenKeys.TryAdd(key: roleId ?? "", value: 0);
            }
        }

        private sealed class ReconnectingIdentityProvider : IActorIdentityProvider
        {
            private readonly string _actorId;
            private LocalActorIdentityProvider _current;

            public ReconnectingIdentityProvider(
                string actorId,
                string sessionId,
                AgentMemoryScope memoryScope)
            {
                _actorId = actorId;
                Reconnect(sessionId: sessionId, memoryScope: memoryScope);
            }

            public ActorContext GetActorContext(string roleId)
            {
                return _current.GetActorContext(roleId: roleId);
            }

            public void Reconnect(string sessionId, AgentMemoryScope memoryScope)
            {
                _current = new LocalActorIdentityProvider(
                    actorId: _actorId,
                    sessionId: sessionId,
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: memoryScope);
            }
        }

        private sealed class StubPromptProvider : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "system";
                return true;
            }
        }

        private sealed class NoopCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class ProductionTestSettings : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 0;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 5f;
            public int MaxLlmRequestRetries => 0;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 8192;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0f;
            public int MaxToolCallRetries => 0;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => false;
        }

        private sealed class FixedMemoryScopeProvider : IAgentMemoryScopeProvider
        {
            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "legacy-tenant", userId: "legacy-user",
                    sessionId: "legacy-session", topicId: "");
            }
        }
    }
}
