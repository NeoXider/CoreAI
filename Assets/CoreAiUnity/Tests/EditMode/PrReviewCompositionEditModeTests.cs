using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Protects manual composition and the public host correlation/compatibility contracts.</summary>
    public sealed class PrReviewCompositionEditModeTests
    {
        private const string Role = "Teacher";

        [TearDown]
        public void TearDown()
        {
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task EXEC001_ManualCore_OmittedScopeProviderRetainsScopedHistory(bool streaming)
        {
            await AssertManualCompositionAsync(streaming: streaming, throughChat: false);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task EXEC001_ManualChat_OmittedScopeProviderRetainsStoreAndCoreScope(bool streaming)
        {
            await AssertManualCompositionAsync(streaming: streaming, throughChat: true);
        }

        private static async Task AssertManualCompositionAsync(bool streaming, bool throughChat)
        {
            MutableScopeProvider scope = new();
            InMemoryAgentMemoryStore backing = new();
            ScopedAgentMemoryStoreDecorator memory = new(inner: backing, scopeProvider: scope);
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: Role, enabled: true, tokens: 4096, persist: false);
            RecordingClient provider = new();
            CoreAISettingsOptions settings = new()
            {
                EnableStreaming = streaming,
                LlmRequestTimeoutSeconds = 0,
                LogToolCalls = false,
                LogToolCallArguments = false,
                LogToolCallResults = false
            };
            AiPromptComposer prompts = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null);
            LocalActorIdentityProvider identity = new();
            // WHY: the core omits the new argument only in the legacy direct-composition case.
            AiOrchestrator core = throughChat
                ? new AiOrchestrator(authority: new Authority(), llm: provider, commandSink: new Sink(),
                    telemetry: new Telemetry(), promptComposer: prompts,
                    memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null,
                    settings: settings, actorIdentityProvider: identity, contextManager: null, traceSink: null,
                    contextBudgetPolicy: null, tokenEstimator: null, compactionCoordinator: null, scopeProvider: scope)
                : new AiOrchestrator(authority: new Authority(), llm: provider, commandSink: new Sink(),
                    telemetry: new Telemetry(), promptComposer: prompts,
                    memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null,
                    settings: settings, actorIdentityProvider: identity);
            CoreAiChatService chat = throughChat
                ? new CoreAiChatService(orchestrator: core, memoryPolicy: policy, settings: settings,
                    memoryStore: memory,
                    logger: GameLoggerUnscopedFallback.Instance, actorIdentityProvider: identity)
                : null;

            for (int actor = 0; actor < 2; actor++)
            {
                string marker = actor == 0 ? "first-scope-secret" : "second-scope-secret";
                string foreign = actor == 0 ? "second-scope-secret" : "first-scope-secret";
                scope.Current = new AgentMemoryScope(tenantId: "tenant", userId: "user-" + actor, sessionId: "session",
                    topicId: "topic");
                memory.AppendChatMessage(roleId: Role, role: "assistant", content: marker, persistToDisk: false);
                AiTaskRequest task = new() { RoleId = Role, Hint = "question-" + actor };
                if (streaming)
                {
                    IAsyncEnumerable<LlmStreamChunk> response = throughChat
                        ? chat.SendMessageStreamingAsync(request: task)
                        : core.RunStreamingAsync(task: task);
                    List<LlmStreamChunk> chunks = new();
                    await foreach (LlmStreamChunk chunk in response) chunks.Add(item: chunk);
                    Assert.IsTrue(condition: chunks.Last().IsDone);
                    Assert.IsTrue(condition: chunks.All(chunk => chunk.ErrorCode == LlmErrorCode.None),
                        message: "A scoped text completion must succeed.");
                }
                else
                {
                    string answer = throughChat
                        ? await chat.SendMessageAsync(request: task)
                        : await core.RunTaskAsync(task: task);
                    Assert.AreEqual(expected: "answer-" + (actor + 1), actual: answer);
                }

                LlmCompletionRequest observed = provider.Requests[index: actor];
                Assert.IsNotNull(anObject: observed.ChatHistory,
                    message: "The selected nonempty store partition must produce a provider history window.");
                string history = string.Join(separator: "\n",
                    values: observed.ChatHistory.Select(message => message.Text));
                StringAssert.Contains(expected: marker, actual: history,
                    message: "The store's selected scope must reach the provider.");
                StringAssert.DoesNotContain(expected: foreign, actual: history,
                    message: "Another selected user cannot enter this prompt.");
                ChatMessage[] persisted = memory.GetChatHistory(roleId: Role);
                Assert.IsTrue(condition: persisted.Any(message => message.Content == "question-" + actor));
                Assert.IsTrue(condition: persisted.Any(message => message.Content == "answer-" + (actor + 1)));
                Assert.IsFalse(condition: persisted.Any(message => message.Content.Contains(value: foreign)));
                Assert.IsEmpty(collection: backing.GetChatHistory(roleId: Role),
                    message: "A nonempty host scope must not write the bare role key.");
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task EXEC001_QueueDiscoversInnerScopeBeforeWaiting(bool emptyAtAdmission)
        {
            MutableScopeProvider scope = new()
                { Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "blocker", topicId: "") };
            ScopedAgentMemoryStoreDecorator memory = new(inner: new InMemoryAgentMemoryStore(), scopeProvider: scope);
            RecordingClient provider = new() { HoldFirstRequest = true };
            LocalActorIdentityProvider identity = new(actorId: LocalActorIdentityProvider.DefaultActorId,
                sessionId: "connection", worldId: "", grants: ActorGrantSet.Create(grants: new[] { "keep", "drop" }),
                memoryScope: AgentMemoryScope.Empty);
            AiOrchestrator core = CreateCore(provider: provider, memory: memory, identity: identity);
            using QueuedAiOrchestrator queue = new(inner: core,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task<string> blocker = null;
            Task<string> queued = null;
            try
            {
                blocker = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = Role, Hint = "blocker" });
                await RequireCompletion(task: provider.FirstRequestStarted.Task);
                AgentMemoryScope admitted = emptyAtAdmission
                    ? AgentMemoryScope.Empty
                    : new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "admitted", topicId: "");
                scope.Current = admitted;
                memory.AppendChatMessage(roleId: Role, role: "assistant", content: "admitted secret",
                    persistToDisk: false);
                ActorContext actor = identity.GetActorContext(roleId: Role)
                    .NarrowGrants(restriction: ActorGrantSet.Create(grants: new[] { "keep" }));
                AiTaskRequest request = new() { RoleId = Role, Hint = "queued question", ActorContext = actor };
                int callsBeforeAdmission = scope.Calls;
                queued = queue.RunTaskAsync(task: request);
                Assert.IsTrue(condition: request.ActorContext.Value.IsTrusted);
                Assert.IsTrue(condition: request.ActorContext.Value.HasBoundMemoryScope);
                Assert.AreEqual(expected: actor.ActorId, actual: request.ActorContext.Value.ActorId);
                Assert.AreEqual(expected: actor.SessionId, actual: request.ActorContext.Value.SessionId);
                Assert.AreEqual(expected: admitted, actual: request.ActorContext.Value.MemoryScope);
                Assert.IsTrue(condition: request.ActorContext.Value.Grants.Contains(grant: "keep"));
                Assert.IsFalse(condition: request.ActorContext.Value.Grants.Contains(grant: "drop"));
                Assert.IsFalse(condition: request.ActorContext.Value.Grants.IsUnrestricted);
                Assert.AreEqual(expected: callsBeforeAdmission + 1, actual: scope.Calls);
                Assert.AreEqual(expected: 1, actual: provider.Requests.Count,
                    message: "The second turn must still be waiting for the first.");

                scope.Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "later", topicId: "");
                provider.ReleaseFirstRequest.TrySetResult(result: true);
                await RequireCompletion(task: blocker);
                await RequireCompletion(task: queued);
                Assert.AreEqual(expected: "answer-2", actual: await queued);
                StringAssert.Contains(expected: "admitted secret",
                    actual: string.Join(separator: "\n",
                        values: provider.Requests[index: 1].ChatHistory.Select(message => message.Text)));
                Assert.AreEqual(expected: callsBeforeAdmission + 1, actual: scope.Calls,
                    message:
                    "The real core must preserve the queue's discovered binding rather than recapture a later provider value.");
                using (AgentMemoryActorScope.Enter(actorContext: request.ActorContext.Value))
                {
                    Assert.IsTrue(condition: memory.GetChatHistory(roleId: Role)
                        .Any(message => message.Content == "queued question"));
                }

                Assert.IsEmpty(collection: memory.GetChatHistory(roleId: Role),
                    message: "A later provider partition must not receive the admitted turn.");
            }
            finally
            {
                provider.ReleaseFirstRequest.TrySetResult(result: true);
                queue.Dispose();
                if (blocker != null) await Capture(task: blocker);
                if (queued != null) await Capture(task: queued);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task EXEC001_ChatWithoutStoreCapturesInnerBeforeDeferredStream(bool emptyAtAdmission)
        {
            MutableScopeProvider scope = new()
            {
                Current = emptyAtAdmission
                    ? AgentMemoryScope.Empty
                    : new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "admitted", topicId: "")
            };
            ScopedAgentMemoryStoreDecorator memory = new(inner: new InMemoryAgentMemoryStore(), scopeProvider: scope);
            memory.AppendChatMessage(roleId: Role, role: "assistant", content: "stream admission secret",
                persistToDisk: false);
            RecordingClient provider = new();
            using QueuedAiOrchestrator queue = new(inner: CreateCore(provider: provider, memory: memory),
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            CoreAiChatService chat = new(orchestrator: queue,
                settings: new CoreAISettingsOptions { LlmRequestTimeoutSeconds = 0 });
            AiTaskRequest request = new() { RoleId = Role, Hint = "deferred question" };
            int callsBeforeAdmission = scope.Calls;
            IAsyncEnumerable<LlmStreamChunk> stream = chat.SendMessageStreamingAsync(request: request);
            Assert.IsTrue(condition: request.ActorContext.Value.HasBoundMemoryScope);
            Assert.AreEqual(expected: scope.Current, actual: request.ActorContext.Value.MemoryScope);
            Assert.AreEqual(expected: callsBeforeAdmission + 1, actual: scope.Calls);
            Assert.IsEmpty(collection: provider.Requests,
                message: "Chat must capture the inner capability before starting enumeration.");

            scope.Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "later", topicId: "");
            Task<List<LlmStreamChunk>> reading = ReadStream(stream: stream);
            await RequireCompletion(task: reading);
            List<LlmStreamChunk> chunks = await reading;
            Assert.IsTrue(condition: chunks.Last().IsDone);
            Assert.IsTrue(condition: chunks.All(chunk => chunk.ErrorCode == LlmErrorCode.None));
            StringAssert.Contains(expected: "stream admission secret",
                actual: string.Join(separator: "\n",
                    values: provider.Requests.Single().ChatHistory.Select(message => message.Text)));
            Assert.AreEqual(expected: callsBeforeAdmission + 1, actual: scope.Calls);
            using (AgentMemoryActorScope.Enter(actorContext: request.ActorContext.Value))
            {
                Assert.IsTrue(condition: memory.GetChatHistory(roleId: Role)
                    .Any(message => message.Content == "deferred question"));
            }

            Assert.IsEmpty(collection: memory.GetChatHistory(roleId: Role));
        }

        [Test]
        public void EXEC001_OpaqueChatStoreSuppressesUnrelatedInnerProvider()
        {
            MutableScopeProvider own = new()
            {
                Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "opaque-store", topicId: "")
            };
            OpaqueMemoryStore memory = new(
                inner: new ScopedAgentMemoryStoreDecorator(inner: new InMemoryAgentMemoryStore(), scopeProvider: own));
            memory.AppendChatMessage(roleId: Role, role: "user", content: "opaque history", persistToDisk: false);
            MutableScopeProvider unrelated = new()
            {
                Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "unrelated-inner",
                    topicId: "")
            };
            AiOrchestrator core = CreateCore(provider: new RecordingClient(),
                memory: new ScopedAgentMemoryStoreDecorator(inner: new InMemoryAgentMemoryStore(),
                    scopeProvider: unrelated));
            CoreAiChatService chat = new(orchestrator: core, memoryStore: memory);
            AiTaskRequest request = chat.CreateTaskRequest(userText: "question", roleId: Role);
            Assert.IsTrue(condition: request.ActorContext.Value.IsTrusted);
            Assert.IsFalse(condition: request.ActorContext.Value.HasBoundMemoryScope,
                message:
                "An opaque supplied store must retain its own legacy resolution rather than the inner core's unrelated scope.");
            Assert.AreEqual(expected: 0, actual: unrelated.Calls);
            Assert.IsTrue(condition: chat.TryGetPersistedChatHistory(roleId: Role, messages: out ChatMessage[] history,
                maxMessages: default));
            Assert.AreEqual(expected: "opaque history", actual: history.Single().Content);
            chat.ClearContext(roleId: Role, clearChatHistory: true, clearLongTermMemory: false);
            Assert.IsEmpty(collection: memory.GetChatHistory(roleId: Role));
            Assert.AreEqual(expected: 0, actual: unrelated.Calls);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task EXEC001_ActorlessUnknownQueuePreservesLegacyMemoryResolution(bool hasAmbientScope)
        {
            MutableScopeProvider provider = new()
            {
                Current = new AgentMemoryScope(tenantId: "tenant", userId: "", sessionId: "legacy-provider",
                    topicId: "")
            };
            ScopedAgentMemoryStoreDecorator
                memory = new(inner: new InMemoryAgentMemoryStore(), scopeProvider: provider);
            ActorlessMemoryOrchestrator inner = new(memory: memory);
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            AgentMemoryScope ambient = new(tenantId: "tenant", userId: "", sessionId: "ambient", topicId: "");
            using (hasAmbientScope ? AgentMemoryActorScope.Enter(scope: ambient) : null)
            {
                Task<string> turn = queue.RunTaskAsync(task: new AiTaskRequest
                    { RoleId = Role, Hint = "legacy question" });
                await RequireCompletion(task: turn);
                Assert.AreEqual(expected: "done", actual: await turn);
                Assert.AreEqual(expected: hasAmbientScope, actual: inner.HasMemoryFrame,
                    message: "An actorless Unknown queue must not install a synthetic bound Empty frame.");
                if (hasAmbientScope) Assert.AreEqual(expected: ambient, actual: inner.MemoryScope);
                Assert.AreEqual(expected: "legacy question",
                    actual: memory.GetChatHistory(roleId: Role).Single().Content);
            }

            Assert.AreEqual(expected: hasAmbientScope ? 0 : 2, actual: provider.Calls,
                message: "Without an ambient scope, both legacy store operations must reach its own provider.");
        }

        [TestCase(arg1: "StopAgent", arg2: true)]
        [TestCase(arg1: "StopAgent", arg2: false)]
        [TestCase(arg1: "ClearContext", arg2: true)]
        [TestCase(arg1: "ClearContext", arg2: false)]
        public void HOST001_LegacyMethodsRemainExactAndDelegateBindable(string name, bool facade)
        {
            Type owner = facade ? typeof(CoreAi) : typeof(CoreAiChatService);
            Type[] parameters = name == "StopAgent"
                ? new[] { typeof(string) }
                : new[] { typeof(string), typeof(bool), typeof(bool) };
            BindingFlags flags = BindingFlags.Public | (facade ? BindingFlags.Static : BindingFlags.Instance);
            MethodInfo method = owner.GetMethod(name: name, bindingAttr: flags, binder: null, types: parameters,
                modifiers: null);
            Assert.IsNotNull(anObject: method,
                message: "Adding optional actor arguments must preserve the old exact method signature.");
            if (facade && name == "ClearContext")
            {
                ParameterInfo[] metadata = method.GetParameters();
                Assert.IsTrue(condition: metadata[1].IsOptional);
                Assert.AreEqual(expected: true, actual: metadata[1].DefaultValue);
                Assert.IsTrue(condition: metadata[2].IsOptional);
                Assert.AreEqual(expected: true, actual: metadata[2].DefaultValue);
            }

            Type delegateType = name == "StopAgent" ? typeof(Action<string>) : typeof(Action<string, bool, bool>);
            CancellationRecorder recorder = new();
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: Role, role: "user", content: "retained", persistToDisk: false);
            CoreAiChatService chat = new(orchestrator: recorder, memoryStore: memory);
            Delegate legacy = facade
                ? Delegate.CreateDelegate(type: delegateType, method: method)
                : Delegate.CreateDelegate(type: delegateType, firstArgument: chat, method: method);
            Assert.IsNotNull(anObject: legacy);
            Delegate compileVisible;
            if (name == "StopAgent")
                compileVisible = facade ? new Action<string>(CoreAi.StopAgent) : new Action<string>(chat.StopAgent);
            else
                compileVisible = facade
                    ? new Action<string, bool, bool>(CoreAi.ClearContext)
                    : new Action<string, bool, bool>(chat.ClearContext);
            Assert.IsNotNull(anObject: compileVisible);
            if (!facade && name == "StopAgent")
            {
                legacy.DynamicInvoke(Role);
                Assert.AreEqual(expected: Role, actual: recorder.CancelledRole);
                Assert.AreEqual(expected: 1, actual: recorder.ActorCancellations);
            }
            else if (!facade)
            {
                legacy.DynamicInvoke(Role, true, false);
                Assert.IsEmpty(collection: memory.GetChatHistory(roleId: Role));
            }
        }

        [Test]
        public void HOST001_LegacyHistoryReflectionSignatureStillReturnsHistory()
        {
            MethodInfo method = typeof(CoreAiChatService).GetMethod(name: "TryGetPersistedChatHistory", types: new[]
            {
                typeof(string), typeof(ChatMessage[]).MakeByRefType(), typeof(int)
            });
            Assert.IsNotNull(anObject: method,
                message: "An out-history consumer must retain its exact three-argument method.");
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: Role, role: "user", content: "saved fact", persistToDisk: false);
            CoreAiChatService chat = new(orchestrator: new CancellationRecorder(), memoryStore: memory);
            ParameterInfo limit = method.GetParameters()[2];
            Assert.AreEqual(expected: "maxMessages", actual: limit.Name);
            Assert.IsTrue(condition: limit.IsOptional);
            Assert.AreEqual(expected: 0, actual: limit.DefaultValue);
            LegacyHistoryReader legacy = chat.TryGetPersistedChatHistory;
            ActorHistoryReader actorAware = chat.TryGetPersistedChatHistory;
            Assert.IsTrue(condition: chat.TryGetPersistedChatHistory(roleId: Role,
                messages: out ChatMessage[] defaultLiteral, maxMessages: default));
            Assert.AreEqual(expected: "saved fact", actual: defaultLiteral.Single().Content);
            Assert.IsTrue(
                condition: chat.TryGetPersistedChatHistory(roleId: Role, messages: out ChatMessage[] optionalLimit));
            Assert.AreEqual(expected: "saved fact", actual: optionalLimit.Single().Content);
            Assert.IsTrue(condition: legacy(roleId: Role, messages: out ChatMessage[] integerLimit, maxMessages: 1));
            Assert.AreEqual(expected: "saved fact", actual: integerLimit.Single().Content);
            ActorContext actor = new LocalActorIdentityProvider().GetActorContext(roleId: Role);
            Assert.IsTrue(condition: actorAware(roleId: Role, messages: out ChatMessage[] actorHistory, maxMessages: 0,
                actorContext: actor));
            Assert.AreEqual(expected: "saved fact", actual: actorHistory.Single().Content);
            object[] arguments = { Role, null, 0 };
            Assert.IsTrue(condition: (bool)method.Invoke(obj: chat, parameters: arguments));
            Assert.AreEqual(expected: "saved fact", actual: ((ChatMessage[])arguments[1]).Single().Content);
        }

        [TestCase(arg: "chat")]
        [TestCase(arg: "component")]
        [TestCase(arg: "orchestrator")]
        public void HOST001_LegacyConstructorAritiesRemainAvailable(string kind)
        {
            Type owner;
            Type[] parameters;
            if (kind == "chat")
            {
                owner = typeof(CoreAiChatService);
                parameters = new[]
                {
                    typeof(IAiOrchestrationService), typeof(AgentMemoryPolicy),
                    typeof(ICoreAISettings), typeof(IAgentMemoryStore), typeof(IGameLogger), typeof(ILlmClient),
                    typeof(Vision.IAgentCameraService), typeof(IActorIdentityProvider)
                };
            }
            else if (kind == "component")
            {
                owner = typeof(CoreAiComponentCommandExecutor);
                parameters = new[] { typeof(IGameLogger) };
            }
            else
            {
                owner = typeof(AiOrchestrator);
                parameters = new[]
                {
                    typeof(IAuthorityHost), typeof(ILlmClient), typeof(IAiGameCommandSink),
                    typeof(ISessionTelemetryProvider), typeof(AiPromptComposer), typeof(IAgentMemoryStore),
                    typeof(AgentMemoryPolicy), typeof(IRoleStructuredResponsePolicy), typeof(IAiOrchestrationMetrics),
                    typeof(ICoreAISettings), typeof(IActorIdentityProvider), typeof(IConversationContextManager),
                    typeof(IAgentTurnTraceSink), typeof(IContextBudgetPolicy), typeof(ITokenEstimator),
                    typeof(IConversationCompactionCoordinator)
                };
            }

            ConstructorInfo legacy = owner.GetConstructor(types: parameters);
            Assert.IsNotNull(anObject: legacy,
                message: "A new optional dependency must not remove an existing exact constructor signature.");
            int optionalStart = kind == "chat" ? 1 : kind == "orchestrator" ? 11 : parameters.Length;
            ParameterInfo[] metadata = legacy.GetParameters();
            for (int index = 0; index < metadata.Length; index++)
            {
                Assert.AreEqual(expected: index >= optionalStart, actual: metadata[index].IsOptional,
                    message: "The legacy constructor's optional suffix must retain its metadata.");
                if (index >= optionalStart) Assert.IsNull(anObject: metadata[index].DefaultValue);
            }

            Type extra = kind == "component"
                ? typeof(CoreAiComponentCommandOptions)
                : typeof(IAgentMemoryScopeProvider);
            ConstructorInfo extended =
                owner.GetConstructor(types: parameters.Concat(second: new[] { extra }).ToArray());
            Assert.IsNotNull(anObject: extended);
            Assert.IsTrue(condition: extended.GetParameters().All(parameter => !parameter.IsOptional),
                message: "Extended constructors require full arity so legacy optional calls have one candidate.");
        }

        [TestCase(arg1: "caller-trace", arg2: "started")]
        [TestCase(arg1: " caller-trace ", arg2: "started")]
        [TestCase(arg1: " caller-trace ", arg2: "completed")]
        [TestCase(arg1: " caller-trace ", arg2: "failed")]
        public async Task HOST002_ProducerForwardedTraceRearmsItsOwnTurn(string trace, string eventKind)
        {
            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            ProgressOrchestrator orchestrator = new();
            CoreAiChatService chat = ProgressChat(orchestrator: orchestrator);
            using CancellationTokenSource caller = new();
            Task<string> turn = chat.SendMessageAsync(request: new AiTaskRequest
                { RoleId = Role, Hint = "active", TraceId = trace }, ct: caller.Token);
            try
            {
                await orchestrator.Started.Task;
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                orchestrator.Publish(eventKind: eventKind);
                Assert.AreEqual(expected: TimeSpan.FromMilliseconds(value: 1500), actual: clock.PendingDeadline);
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 750));
                Assert.IsFalse(condition: orchestrator.Token.IsCancellationRequested,
                    message: "Progress published from the received request must survive the original idle deadline.");
                orchestrator.Finish.TrySetResult(result: "done");
                Assert.AreEqual(expected: "done", actual: await turn);
            }
            finally
            {
                caller.Cancel();
                await Capture(task: turn);
            }
        }

        [TestCase(arg: "actor")]
        [TestCase(arg: "role")]
        [TestCase(arg: "trace")]
        public async Task HOST002_ForeignProgressCannotRearmTheTurn(string mismatch)
        {
            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            ProgressOrchestrator orchestrator = new();
            CoreAiChatService chat = ProgressChat(orchestrator: orchestrator);
            using CancellationTokenSource caller = new();
            Task<string> turn = chat.SendMessageAsync(request: new AiTaskRequest
                { RoleId = Role, Hint = "stalled", TraceId = " caller-trace " }, ct: caller.Token);
            try
            {
                await orchestrator.Started.Task;
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                orchestrator.Publish(eventKind: "started", mismatch: mismatch);
                Assert.AreEqual(expected: TimeSpan.FromSeconds(value: 1), actual: clock.PendingDeadline);
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                Assert.IsTrue(condition: orchestrator.Token.IsCancellationRequested);
                Assert.IsInstanceOf<LlmOperationTimeoutException>(actual: await Capture(task: turn));
                Assert.IsFalse(condition: caller.IsCancellationRequested);
            }
            finally
            {
                caller.Cancel();
                await Capture(task: turn);
            }
        }

        private static CoreAiChatService ProgressChat(ProgressOrchestrator orchestrator)
        {
            return new CoreAiChatService(orchestrator: orchestrator,
                settings: new CoreAISettingsOptions { LlmRequestTimeoutSeconds = 1, EnableStreaming = false },
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "actor-a", sessionId: "connection-a",
                    worldId: "",
                    grants: ActorGrantSet.None, memoryScope: AgentMemoryScope.Empty));
        }

        private static async Task<Exception> Capture(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private delegate bool LegacyHistoryReader(string roleId, out ChatMessage[] messages, int maxMessages);

        private delegate bool ActorHistoryReader(string roleId, out ChatMessage[] messages, int maxMessages,
            ActorContext? actorContext);

        private static AiOrchestrator CreateCore(RecordingClient provider, IAgentMemoryStore memory,
            IActorIdentityProvider identity = null)
        {
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: Role, enabled: true, tokens: 4096, persist: false);
            CoreAISettingsOptions settings = new()
            {
                LlmRequestTimeoutSeconds = 0, LogToolCalls = false,
                LogToolCallArguments = false, LogToolCallResults = false
            };
            return new AiOrchestrator(authority: new Authority(), llm: provider, commandSink: new Sink(),
                telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                    userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: identity ?? new LocalActorIdentityProvider());
        }

        private static async Task RequireCompletion(Task task)
        {
            Task finished = await Task.WhenAny(task, Task.Delay(delay: TimeSpan.FromSeconds(value: 5)));
            Assert.AreSame(expected: task, actual: finished,
                message: "The controlled operation must complete within five seconds.");
            await task;
        }

        private static async Task<List<LlmStreamChunk>> ReadStream(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in stream) chunks.Add(item: chunk);
            return chunks;
        }

        private sealed class OpaqueMemoryStore : IAgentMemoryStore
        {
            private readonly IAgentMemoryStore _inner;

            internal OpaqueMemoryStore(IAgentMemoryStore inner)
            {
                _inner = inner;
            }

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return _inner.TryLoad(roleId: roleId, state: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                _inner.Save(roleId: roleId, state: state);
            }

            public void Clear(string roleId)
            {
                _inner.Clear(roleId: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
                _inner.ClearChatHistory(roleId: roleId);
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                _inner.AppendChatMessage(roleId: roleId, role: role, content: content, persistToDisk: persistToDisk);
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return _inner.GetChatHistory(roleId: roleId, maxMessages: maxMessages);
            }
        }

        private sealed class ActorlessMemoryOrchestrator : IAiOrchestrationService
        {
            private readonly IAgentMemoryStore _memory;
            internal bool HasMemoryFrame;
            internal AgentMemoryScope MemoryScope;

            internal ActorlessMemoryOrchestrator(IAgentMemoryStore memory)
            {
                _memory = memory;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken cancellationToken = default)
            {
                HasMemoryFrame =
                    AgentMemoryScopeExecutionContext.TryGet(scope: out AgentMemoryScope captured, actorId: out _);
                MemoryScope = captured;
                _memory.AppendChatMessage(roleId: request.RoleId, role: "user", content: request.Hint,
                    persistToDisk: false);
                return Task.FromResult(result: "done");
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            internal AgentMemoryScope Current;
            internal int Calls;

            public AgentMemoryScope GetScope(string roleId)
            {
                Calls++;
                return Current;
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

        private sealed class RecordingClient : ILlmClient
        {
            internal readonly List<LlmCompletionRequest> Requests = new();
            internal bool HoldFirstRequest;

            internal readonly TaskCompletionSource<bool> FirstRequestStarted =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            internal readonly TaskCompletionSource<bool> ReleaseFirstRequest =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                int sequence = Requests.Count;
                if (HoldFirstRequest && sequence == 1)
                {
                    using CancellationTokenRegistration registration =
                        cancellationToken.Register(() =>
                            ReleaseFirstRequest.TrySetCanceled(cancellationToken: cancellationToken));
                    FirstRequestStarted.TrySetResult(result: true);
                    await ReleaseFirstRequest.Task;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new LlmCompletionResult { Ok = true, Content = "answer-" + sequence };
            }
        }

        // WHY: CoreAiChatService.StopAgent now cancels the admitted actor's connection scope, so this recorder
        // must implement the scoped seam for the legacy-signature binding assertion to observe the stop.
        private sealed class CancellationRecorder : IAiOrchestrationService, IActorAiTaskCancellation,
            IActorScopedAiTaskCancellation
        {
            internal string CancelledRole;
            internal int ActorCancellations;

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: "done");
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public void CancelActorTasks(ActorContext actorContext, string roleId = null)
            {
                ActorCancellations++;
                CancelledRole = roleId;
            }

            public void CancelActorScope(ActorContext actorContext, string roleId, string cancellationScope)
            {
                ActorCancellations++;
                CancelledRole = roleId;
            }
        }

        private sealed class ProgressOrchestrator : IAiOrchestrationService
        {
            internal readonly TaskCompletionSource<bool> Started = new();
            internal readonly TaskCompletionSource<string> Finish = new();
            internal AiTaskRequest Request;
            internal CancellationToken Token;

            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                Request = request;
                Token = ct;
                using CancellationTokenRegistration registration =
                    ct.Register(() => Finish.TrySetCanceled(cancellationToken: ct));
                Started.TrySetResult(result: true);
                return await Finish.Task;
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            internal void Publish(string eventKind, string mismatch = null)
            {
                LlmToolCallInfo info = new(
                    traceId: mismatch == "trace" ? "foreign-trace" : Request.TraceId,
                    roleId: mismatch == "role" ? "OtherRole" : Request.RoleId,
                    callId: "call", toolName: "tool", argumentsJson: "{}",
                    actorId: mismatch == "actor" ? "other-actor" : Request.ActorContext.Value.ActorId);
                if (eventKind == "started") CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(info: info));
                else if (eventKind == "completed")
                    CoreAi.NotifyToolCallCompleted(evt: new LlmToolCallCompleted(info: info, resultJson: "{}",
                        durationMs: 0));
                else
                    CoreAi.NotifyToolCallFailed(evt: new LlmToolCallFailed(info: info, error: "controlled refusal",
                        durationMs: 0));
            }
        }

        private sealed class VirtualIdleClock
        {
            private readonly List<Deadline> _deadlines = new();
            internal TimeSpan Now { get; private set; }

            internal TimeSpan? PendingDeadline => _deadlines.Where(deadline => deadline.Active)
                .Select(deadline => (TimeSpan?)deadline.Due).OrderBy(due => due).FirstOrDefault();

            internal IDisposable Schedule(Action expire, TimeSpan window)
            {
                Deadline deadline = new(expire: expire, due: Now + window);
                _deadlines.Add(item: deadline);
                return deadline;
            }

            internal void Advance(TimeSpan delta)
            {
                Now += delta;
                foreach (Deadline deadline in _deadlines.Where(item => item.Active && item.Due <= Now).ToArray())
                    deadline.Fire();
            }

            private sealed class Deadline : IDisposable
            {
                private readonly Action _expire;
                internal readonly TimeSpan Due;
                internal bool Active = true;

                internal Deadline(Action expire, TimeSpan due)
                {
                    _expire = expire;
                    Due = due;
                }

                internal void Fire()
                {
                    Active = false;
                    _expire();
                }

                public void Dispose()
                {
                    Active = false;
                }
            }
        }
    }
}
