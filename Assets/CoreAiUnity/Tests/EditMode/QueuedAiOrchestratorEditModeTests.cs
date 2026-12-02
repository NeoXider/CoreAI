using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Session;
using CoreAI.Messaging;
using NUnit.Framework;
#if UNITY_5_3_OR_NEWER
// WHY gated: this fixture is also compiled by tools/portable/Tests, an engine-free project with no
// Unity assemblies at all. An ungated Unity using here fails that build outright, and the portable
// gate is the one that runs without an editor.
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.TestTools;
#endif

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="QueuedAiOrchestrator"/> queue priority,
    /// cancellation scopes, and maximum concurrency.
    /// </summary>
    public sealed class QueuedAiOrchestratorEditModeTests
    {
        private SynchronizationContext _previousContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [Test]
        public void ContextFreeQueueSignalsDoNotNeedAPoolToResumeTheReaderOrWriter()
        {
            SynchronizationContext previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            try
            {
                int thread = Environment.CurrentManagedThreadId;
                TypedResultOrchestrator inner = new(result: null) { Pending = new TaskCompletionSource<LlmCompletionResult>() };
                using QueuedAiOrchestrator orchestrator = new(inner: inner, options: new AiOrchestrationQueueOptions());
                Task<LlmCompletionResult> result = orchestrator.RunTaskResultAsync(task: new AiTaskRequest
                    { RoleId = "Agent", Hint = "wait for the typed response" });
                int resultOn = 0;
                result.GetAwaiter().OnCompleted(() => resultOn = Environment.CurrentManagedThreadId);
                inner.Pending.SetResult(result: new LlmCompletionResult { Ok = true, Content = "ready" });
                Assert.AreEqual(expected: thread, actual: resultOn);
                Assert.IsTrue(condition: result.IsCompletedSuccessfully);

                QueuedAiOrchestrator.AsyncChunkQueue queue = new(maxChunks: 1, maxBytes: 1024);
                int readOn = 0;
                ValueTask<bool> ready = queue.WaitForSignalAsync();
                ready.GetAwaiter().OnCompleted(() => readOn = Environment.CurrentManagedThreadId);
                _ = queue.WriteAsync(chunk: new LlmStreamChunk { Text = "first" }, cancellationToken: CancellationToken.None);
                Assert.AreEqual(expected: thread, actual: readOn);
                Assert.IsTrue(condition: ready.GetAwaiter().GetResult());

                int writerOn = 0;
                ValueTask second = queue.WriteAsync(chunk: new LlmStreamChunk { Text = "second" },
                    cancellationToken: CancellationToken.None);
                second.GetAwaiter().OnCompleted(() => writerOn = Environment.CurrentManagedThreadId);
                Assert.IsTrue(condition: queue.TryTake(chunk: out LlmStreamChunk first));
                Assert.AreEqual(expected: "first", actual: first.Text);
                Assert.AreEqual(expected: thread, actual: writerOn);
                Assert.IsTrue(condition: queue.TryTake(chunk: out LlmStreamChunk last));
                Assert.AreEqual(expected: "second", actual: last.Text);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: previous);
            }
        }
#endif

        [Test]
        public async Task ActorScopeCancellationKeepsTheParallelIndependentAsk()
        {
            TaskCompletionSource<LlmCompletionResult> answer = new();
            TypedResultOrchestrator inner = new(result: null)
            {
                RunTyped = async (request, token) =>
                {
                    if (request.Hint == "chat")
                        await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                    else
                    {
                        using CancellationTokenRegistration stopped = token.Register(() =>
                            answer.TrySetCanceled(cancellationToken: token));
                        return await answer.Task;
                    }

                    return new LlmCompletionResult();
                }
            };
            using QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            ActorContext actor = CreateActorContext(actorId: "player", sessionId: "chat");
            Task<LlmCompletionResult> session = queue.RunTaskResultAsync(task: new AiTaskRequest
                { RoleId = "Agent", Hint = "chat", ActorContext = actor, CancellationScope = actor.SessionId });
            Task<LlmCompletionResult> independent = queue.RunTaskResultAsync(task: new AiTaskRequest
                { RoleId = "Agent", Hint = "one-off", ActorContext = actor, CancellationScope = "chat/one-shot/1" });

            ((IActorScopedAiTaskCancellation)queue).CancelActorScope(actorContext: actor, roleId: "Agent",
                cancellationScope: actor.SessionId);
            answer.TrySetResult(result: new LlmCompletionResult { Ok = true, Content = "one-off reply" });
            try { await session; }
            catch (OperationCanceledException) { }

            Assert.IsTrue(condition: session.IsCanceled);
            Assert.AreEqual(expected: "one-off reply", actual: (await independent).Content);
        }

        [Test]
        public async Task ActorLogicalScope_IndependentViewsRetainLogicalCancellation()
        {
            RecordingOrchestrator inner = new();
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });
            ActorContext actor = CreateActorContext(actorId: "logical-actor", sessionId: "logical-session");
            Task<string> first = queue.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", Hint = "first", ActorContext = actor, CancellationScope = "view-one" });
            Task<string> second = queue.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", Hint = "second", ActorContext = actor, CancellationScope = "view-two" });
            try
            {
                await WaitUntilAsync(() => inner.Gates.Count == 2,
                    message: "Independent logical views must both enter the provider.");
                Assert.IsFalse(condition: first.IsCompleted,
                    message: "A different logical scope must not supersede the first turn.");
                queue.CancelTasks(cancellationScope: "view-one", roleId: "Teacher");
                await WaitUntilAsync(() => first.IsCompleted,
                    message: "Logical cancellation must select actor-aware work.");
                await CaptureExceptionAsync<OperationCanceledException>(() => first);
                Assert.IsFalse(condition: second.IsCompleted,
                    message: "Another logical view of the same connection must survive.");
                inner.Gates[index: 1].TrySetResult(result: "second");
                Assert.AreEqual(expected: "second", actual: await second);
            }
            finally
            {
                foreach (TaskCompletionSource<string> gate in inner.Gates) gate.TrySetResult(result: "released");
            }
        }

        [Test]
        public async Task CancellationCallbackFault_DisposeStillSettlesPendingTaskAndStream()
        {
            ThrowingCancellationOrchestrator inner = new() { IgnoreCancellation = true };
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task<string> active = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "active" });
            Task<string> pending = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "pending" });
            Task<List<LlmStreamChunk>> pendingStream =
                DrainAsync(stream: queue.RunStreamingAsync(task: new AiTaskRequest { Hint = "stream" }));
            try
            {
                Assert.DoesNotThrow(() => queue.Dispose(),
                    message: "Callback faults must not skip mandatory disposal cleanup.");
                await WaitUntilAsync(() => pending.IsCompleted && pendingStream.IsCompleted,
                    message: "Disposal must settle pending work even if the active client ignores cancellation.");
                await CaptureExceptionAsync<ObjectDisposedException>(() => pending);
                Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                    actual: (await pendingStream)[index: 0].ErrorCode);
                Assert.AreEqual(expected: 1, actual: inner.Starts);
                Assert.DoesNotThrow(() => queue.Dispose());
            }
            finally
            {
                inner.Gate.TrySetResult(result: "released");
                await active;
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task CancellationCallbackFault_ReplacementOrRoleStopStillPumps(bool roleStop)
        {
            ThrowingCancellationOrchestrator inner = new();
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task<string> active = queue.RunTaskAsync(task: new AiTaskRequest
                { Hint = "active", RoleId = "Teacher", CancellationScope = "view" });
            Task<string> next = null;
            try
            {
                if (roleStop)
                {
                    next = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "next", RoleId = "Other" });
                    Assert.DoesNotThrow(() => queue.CancelRoleTasks(roleId: "Teacher"));
                }
                else
                {
                    Assert.DoesNotThrow(() => next = queue.RunTaskAsync(task: new AiTaskRequest
                        { Hint = "next", RoleId = "Teacher", CancellationScope = "view" }));
                }

                await WaitUntilAsync(() => next != null && next.IsCompleted,
                    message: "A callback fault may not strand the replacement or another role.");
                Assert.AreEqual(expected: "next", actual: await next);
                await CaptureExceptionAsync<OperationCanceledException>(() => active);
                Assert.AreEqual(expected: 2, actual: inner.Starts);
            }
            finally
            {
                inner.Gate.TrySetResult(result: "released");
            }
        }

        private sealed class ThrowingCancellationOrchestrator : IAiOrchestrationService
        {
            public readonly TaskCompletionSource<string> Gate =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public bool IgnoreCancellation;
            public int Starts;

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Starts++;
                if (task.Hint != "active") return task.Hint;
                using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                {
                    if (!IgnoreCancellation) Gate.TrySetCanceled(cancellationToken: cancellationToken);
                    throw new InvalidOperationException(message: "Cancellation callback failed.");
                });
                return await Gate.Task;
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                string text = await RunTaskAsync(task: task, cancellationToken: cancellationToken);
                yield return new LlmStreamChunk { IsDone = true, Text = text };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TypedTask_RealOrchestratorFailureRetainsPartialToolsAndUsage(bool thrownFailure)
        {
            ReceiptLlmClient provider = new() { ThrowFailure = thrownFailure };
            AiOrchestrator core = BuildReceiptOrchestrator(provider: provider);
            using QueuedAiOrchestrator queue = new(inner: core, options: new AiOrchestrationQueueOptions());
            LlmCompletionResult result = await queue.RunTaskResultAsync(task: new AiTaskRequest
                { RoleId = "Teacher", Hint = "help", SourceTag = "Chat" });
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: result.ErrorCode);
            Assert.AreEqual(expected: "partial", actual: result.Content);
            Assert.AreEqual(expected: "receipt-model", actual: result.Model);
            Assert.AreEqual(expected: 429, actual: result.HttpStatus);
            Assert.AreEqual(expected: 9, actual: result.RetryAfterSeconds);
            Assert.AreEqual(expected: 37, actual: result.TotalTokens);
            Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
            Assert.AreEqual(expected: 1, actual: provider.Calls, message: "An accepted tool turn must not replay.");
        }

        [TestCase(arg1: false, arg2: "provider rejected")]
        [TestCase(arg1: true, arg2: "provider rejected")]
        [TestCase(arg1: false, arg2: "")]
        [TestCase(arg1: true, arg2: "")]
        public async Task TypedTask_ContextOverflowAfterToolExecutionNeverReplays(bool uiStream, string errorMessage)
        {
            ReceiptLlmClient provider = new()
                { ErrorCode = LlmErrorCode.ContextLengthExceeded, Text = "", ErrorMessage = errorMessage };
            AiOrchestrator core = BuildReceiptOrchestrator(provider: provider);
            AiTaskRequest request = new() { RoleId = "Teacher", Hint = "help", SourceTag = "Chat" };
            if (uiStream)
            {
                LlmStreamChunk terminal = null;
                await foreach (LlmStreamChunk chunk in core.RunStreamingAsync(task: request))
                    if (chunk.IsDone)
                        terminal = chunk;
                Assert.IsNotNull(anObject: terminal);
                Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded, actual: terminal.ErrorCode);
                Assert.AreEqual(expected: 1, actual: terminal.ExecutedToolCalls.Count);
                Assert.AreEqual(expected: 37, actual: terminal.TotalTokens);
            }
            else
            {
                LlmCompletionResult result = await core.RunTaskResultAsync(task: request);
                Assert.IsFalse(condition: result.Ok);
                Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded, actual: result.ErrorCode);
                Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
            }

            Assert.AreEqual(expected: 1, actual: provider.Calls,
                message: "A provider's error must not re-execute its completed tool.");
            Assert.AreEqual(expected: 0, actual: provider.Sink.Publications,
                message: "A typed failure must not publish a successful command.");
        }

        [Test]
        public async Task TypedTask_SummaryPreflightFailureDoesNotEnterProviderAndKeepsUserIntent()
        {
            AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario scenario = new();
            scenario.Summary.FailSave = true;
            // WHY the expectation is declared: a summary that will not save IS an error, and the
            // orchestrator is right to log one - a host that never heard about it would keep sending
            // turns into a memory that is quietly not persisting. Unity fails a test on any
            // undeclared LogError, so the error this test ARRANGES has to be named. Naming it beats
            // silencing the fixture wholesale, which would swallow unrelated errors too.
#if UNITY_5_3_OR_NEWER
            LogAssert.Expect(type: LogType.Error, message: new Regex(pattern: "Summary confirmation failed"));
#endif
            LlmCompletionResult result = await scenario.Orchestrator.RunTaskResultAsync(task: scenario.Request);
            Assert.IsFalse(condition: result.Ok);
            scenario.AssertUndispatchedTurnKeptUserIntent();
            scenario.Summary.FailSave = false;
            Assert.IsTrue(condition: (await scenario.Orchestrator.RunTaskResultAsync(task: scenario.Request)).Ok);
            scenario.AssertRetryAfterUndispatchedTurnPublished();
        }

        /// <summary>Registers the game roles these tests send: an empty definition is a role with the defaults.</summary>
        private static AgentMemoryPolicy WithTestRoles(AgentMemoryPolicy policy)
        {
            foreach (string roleId in new[] { "Teacher" })
                if (!policy.IsRoleConfigured(roleId: roleId))
                    policy.ApplyRoleDefinition(definition: new RoleDefinition(id: roleId));

            return policy;
        }

        private static AiOrchestrator BuildReceiptOrchestrator(ReceiptLlmClient provider)
        {
            return new AiOrchestrator(
                authority: new ReceiptAuthority(), llm: provider, commandSink: provider.Sink,
                telemetry: new ReceiptTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                    userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null),
                memoryStore: null, memoryPolicy: WithTestRoles(policy: new AgentMemoryPolicy()), structuredPolicy: null,
                metrics: null, settings: new CoreAISettingsOptions { EnableStreaming = true },
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "typed-receipt-test"));
        }

        private sealed class ReceiptAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class ReceiptSink : IAiGameCommandSink
        {
            public int Publications;

            public void Publish(ApplyAiGameCommand command)
            {
                Publications++;
            }
        }

        private sealed class ReceiptTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class ReceiptLlmClient : ILlmClient
        {
            public bool ThrowFailure;
            public readonly ReceiptSink Sink = new();
            public string ErrorMessage = "provider rejected";
            public string Text = "partial";
            public LlmErrorCode ErrorCode = LlmErrorCode.RateLimited;
            public int Calls;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken token = default)
            {
                throw new InvalidOperationException(
                    message: "The configured streaming provider must run exactly once.");
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken token = default)
            {
                Calls++;
                yield return new LlmStreamChunk
                {
                    Text = Text, Model = "receipt-model", TotalTokens = 37,
                    ExecutedToolCalls = new[]
                        { new LlmToolCallTrace(name: "lesson_tool", success: true, durationMs: 1, source: "test") }
                };
                if (ThrowFailure)
                    throw new LlmClientException(message: "provider rejected", errorCode: ErrorCode, httpStatus: 429,
                        retryAfterSeconds: 9);
                yield return new LlmStreamChunk
                {
                    IsDone = true, Error = ErrorMessage, ErrorCode = ErrorCode,
                    HttpStatus = 429, RetryAfterSeconds = 9
                };
                await Task.CompletedTask;
            }
        }

        [Test]
        public async Task TypedTask_FailurePreservesMetadataWithoutExecutingLegacyPath()
        {
            LlmCompletionResult failure = new()
            {
                Ok = false, Content = "partial output", Error = "rate limited",
                ErrorCode = LlmErrorCode.RateLimited, HttpStatus = 429, RetryAfterSeconds = 3,
                Model = "test-model", TotalTokens = 17, CacheReadTokens = 8
            };
            TypedResultOrchestrator inner = new(result: failure);
            using QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            LlmCompletionResult result = await queue.RunTaskResultAsync(task: new AiTaskRequest { Hint = "typed" });
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: result.ErrorCode);
            Assert.AreEqual(expected: 429, actual: result.HttpStatus);
            Assert.AreEqual(expected: 3, actual: result.RetryAfterSeconds);
            Assert.AreEqual(expected: "partial output", actual: result.Content);
            Assert.AreEqual(expected: 17, actual: result.TotalTokens);
            Assert.AreEqual(expected: 8, actual: result.CacheReadTokens);
            Assert.AreEqual(expected: 1, actual: inner.TypedCalls);
            Assert.AreEqual(expected: 0, actual: inner.LegacyCalls);
        }

        [Test]
        public void TypedTask_LegacyDecoratorCannotAdvertiseOrInventSuccess()
        {
            using QueuedAiOrchestrator inner = new(inner: new RecordingOrchestrator(),
                options: new AiOrchestrationQueueOptions());
            using QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            Assert.IsFalse(condition: ((IAiTaskResultService)queue).SupportsTaskResults);
            Assert.Throws<NotSupportedException>(() => queue.RunTaskResultAsync(task: new AiTaskRequest()));
        }

        [Test]
        public async Task TypedTask_LibraryTimeoutRemainsFaultAndReleasesQueue()
        {
            TypedResultOrchestrator inner = new(result: new LlmCompletionResult { Ok = true, Content = "next" });
            inner.Failure = new LlmOperationTimeoutException();
            using QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            Task<LlmCompletionResult> first = queue.RunTaskResultAsync(task: new AiTaskRequest());
            try
            {
                await first;
                Assert.Fail(message: "A timed out execution must fail.");
            }
            catch (LlmOperationTimeoutException)
            {
            }

            Assert.IsTrue(condition: first.IsFaulted, message: "A library timeout is not caller cancellation.");
            inner.Failure = null;
            Assert.IsTrue(condition: (await queue.RunTaskResultAsync(task: new AiTaskRequest())).Ok);
        }

        [Test]
        public async Task TypedTask_PreCancelledNeverExecutesProvider()
        {
            TypedResultOrchestrator inner = new(result: new LlmCompletionResult { Ok = true, Content = "unexpected" });
            using QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            Task<LlmCompletionResult> turn =
                queue.RunTaskResultAsync(task: new AiTaskRequest(), cancellationToken: cancellation.Token);
            try
            {
                await turn;
                Assert.Fail(message: "Cancellation must not be converted into a completion.");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.IsTrue(condition: turn.IsCanceled);
            Assert.AreEqual(expected: 0, actual: inner.TypedCalls);
            Assert.AreEqual(expected: 0, actual: inner.LegacyCalls);
        }

        private sealed class TypedResultOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            private readonly LlmCompletionResult _result;
            public int TypedCalls;
            public int LegacyCalls;
            public Exception Failure;
            public TaskCompletionSource<LlmCompletionResult> Pending { get; set; }
            public Func<AiTaskRequest, CancellationToken, Task<LlmCompletionResult>> RunTyped { get; set; }

            public TypedResultOrchestrator(LlmCompletionResult result)
            {
                _result = result;
            }

            public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                TypedCalls++;
                return Failure == null
                    ? RunTyped?.Invoke(arg1: task, arg2: cancellationToken) ?? Pending?.Task ?? Task.FromResult(result: _result)
                    : Task.FromException<LlmCompletionResult>(exception: Failure);
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                LegacyCalls++;
                return Task.FromResult(result: "legacy text is not a receipt");
            }

            public void CancelTasks(string scope)
            {
            }
        }

        #region Helpers

        /// <summary>
        /// Stub orchestrator that records execution order and waits on externally
        /// controlled gates before completing each task.
        /// </summary>
        private sealed class RecordingOrchestrator : IAiOrchestrationService, IUnstartedAiTurnRecorder
        {
            private readonly object _lock = new();
            public List<string> ExecutionLog { get; } = new();
            public List<TaskCompletionSource<string>> Gates { get; } = new();
            public List<(string RoleId, string Hint)> UnstartedTurns { get; } = new();
            public bool ThrowWhenRecordingUnstartedTurn { get; set; }

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                string hint = task?.Hint ?? "";

                TaskCompletionSource<string> gate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    ExecutionLog.Add(item: hint);
                    Gates.Add(item: gate);
                }

                // Wait until the test "opens the gate" or the CancellationToken fires
                using CancellationTokenRegistration reg = cancellationToken.Register(() =>
                {
                    try
                    {
                        gate.TrySetCanceled(cancellationToken: cancellationToken);
                    }
                    catch
                    {
                        gate.TrySetCanceled();
                    }
                });
                return await gate.Task;
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            void IUnstartedAiTurnRecorder.RecordUnstartedUserTurn(AiTaskRequest task)
            {
                if (ThrowWhenRecordingUnstartedTurn)
                    throw new InvalidOperationException(message: "history store failed");

                lock (_lock)
                {
                    UnstartedTurns.Add(item: (task?.RoleId, task?.Hint));
                }
            }
        }

        /// <summary>
        /// Stub orchestrator that completes immediately for priority-order tests.
        /// </summary>
        private sealed class ImmediateRecordingOrchestrator : IAiOrchestrationService
        {
            private readonly object _lock = new();
            public List<string> ExecutionLog { get; } = new();

            /// <summary>Delay before completion so the queue can accumulate pending items.</summary>
            public TaskCompletionSource<string> StartGate { get; } = new();

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                // Wait for the start signal (only the first time, or every time - depends on the test)
                await StartGate.Task;

                cancellationToken.ThrowIfCancellationRequested();

                lock (_lock)
                {
                    ExecutionLog.Add(item: task?.Hint ?? "");
                }

                return null;
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class ScriptedAdmissionOrchestrator : IAiOrchestrationService
        {
            private readonly object _lock = new();
            private readonly List<string> _started = new();
            private readonly List<TaskCompletionSource<string>> _gates = new();
            private int _cancelledCount;
            private int _completedCount;

            public int StartedCount
            {
                get
                {
                    lock (_lock)
                    {
                        return _started.Count;
                    }
                }
            }

            public int CancelledCount
            {
                get
                {
                    lock (_lock)
                    {
                        return _cancelledCount;
                    }
                }
            }

            public int CompletedCount
            {
                get
                {
                    lock (_lock)
                    {
                        return _completedCount;
                    }
                }
            }

            public async Task<string> RunTaskAsync(
                AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<string> gate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    _started.Add(item: task?.Hint ?? "");
                    _gates.Add(item: gate);
                }

                using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                {
                    lock (_lock)
                    {
                        _cancelledCount++;
                    }

                    gate.TrySetCanceled(cancellationToken: cancellationToken);
                });
                return await gate.Task;
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public string[] StartedSnapshot()
            {
                lock (_lock)
                {
                    return _started.ToArray();
                }
            }

            public void CompleteNext()
            {
                TaskCompletionSource<string> gate;
                lock (_lock)
                {
                    if (_completedCount >= _gates.Count)
                        throw new InvalidOperationException(
                            message: "No started scripted request is waiting for completion.");

                    gate = _gates[index: _completedCount];
                    _completedCount++;
                }

                gate.TrySetResult(result: "ok");
            }
        }

        /// <summary>Releases every provider call in a wave from one shared completion signal.</summary>
        private sealed class ConcurrentWaveAdmissionOrchestrator : IAiOrchestrationService
        {
            private readonly object _lock = new();
            private readonly List<string> _started = new();

            private TaskCompletionSource<string> _waveGate =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private int _completedCount;
            private int _currentWaveCount;
            private int _inFlight;
            private int _maxInFlight;

            public int StartedCount
            {
                get
                {
                    lock (_lock)
                    {
                        return _started.Count;
                    }
                }
            }

            public int CompletedCount
            {
                get
                {
                    lock (_lock)
                    {
                        return _completedCount;
                    }
                }
            }

            public int MaxInFlight
            {
                get
                {
                    lock (_lock)
                    {
                        return _maxInFlight;
                    }
                }
            }

            public async Task<string> RunTaskAsync(
                AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<string> waveGate;
                lock (_lock)
                {
                    _started.Add(item: task?.Hint ?? "");
                    _currentWaveCount++;
                    _inFlight++;
                    _maxInFlight = Math.Max(val1: _maxInFlight, val2: _inFlight);
                    waveGate = _waveGate;
                }

                try
                {
                    return await waveGate.Task;
                }
                finally
                {
                    lock (_lock)
                    {
                        _completedCount++;
                        _inFlight--;
                    }
                }
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public int ReleaseStartedWave()
            {
                TaskCompletionSource<string> waveGate;
                int waveCount;
                lock (_lock)
                {
                    if (_currentWaveCount == 0)
                        throw new InvalidOperationException(message: "No concurrent admission wave is waiting.");

                    waveGate = _waveGate;
                    waveCount = _currentWaveCount;
                    _currentWaveCount = 0;
                    _waveGate = new TaskCompletionSource<string>(
                        creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                }

                waveGate.TrySetResult(result: "ok");
                return waveCount;
            }

            public string[] StartedSnapshot()
            {
                lock (_lock)
                {
                    return _started.ToArray();
                }
            }
        }

        /// <summary>
        /// An inner orchestrator that fails with a given exception, either immediately or (with
        /// <see cref="WaitForCancellation"/>) only after its token has been cancelled.
        /// </summary>
        private sealed class FaultingOrchestrator : IAiOrchestrationService
        {
            private readonly Func<Exception> _failure;

            public FaultingOrchestrator(Func<Exception> failure)
            {
                _failure = failure;
            }

            public bool WaitForCancellation { get; set; }

            public bool Started { get; private set; }

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Started = true;
                await Task.Yield();
                await WaitIfRequestedAsync(cancellationToken: cancellationToken);
                throw _failure();
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Started = true;
                await Task.Yield();
                await WaitIfRequestedAsync(cancellationToken: cancellationToken);
                throw _failure();
#pragma warning disable CS0162
                yield break;
#pragma warning restore CS0162
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            private async Task WaitIfRequestedAsync(CancellationToken cancellationToken)
            {
                if (!WaitForCancellation) return;

                // WHY: wait for the cancellation WITHOUT throwing OperationCanceledException: what is under test is
                // how the queue classifies exactly the exception the inner layer throws on top of the cancellation.
                TaskCompletionSource<bool> cancelled =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => cancelled.TrySetResult(result: true));
                await cancelled.Task;
            }
        }

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            public string UserId { get; set; } = "";

            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "school", userId: UserId, sessionId: "lesson", topicId: "");
            }
        }

        private sealed class ScopedPersistenceOrchestrator : IAiOrchestrationService, IUnstartedAiTurnRecorder
        {
            private readonly object _lock = new();
            private readonly IAgentMemoryStore _memory;

            public ScopedPersistenceOrchestrator(IAgentMemoryScopeProvider scopeProvider)
            {
                _memory = new ScopedAgentMemoryStoreDecorator(inner: new InMemoryAgentMemoryStore(),
                    scopeProvider: scopeProvider);
            }

            public List<TaskCompletionSource<string>> Gates { get; } = new();

            public async Task<string> RunTaskAsync(
                AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                _memory.AppendChatMessage(roleId: task.RoleId, role: "user", content: "started:" + task.Hint,
                    persistToDisk: false);
                TaskCompletionSource<string> gate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    Gates.Add(item: gate);
                }

                using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                    gate.TrySetCanceled(cancellationToken: cancellationToken));
                return await gate.Task;
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public ChatMessage[] GetHistory(string roleId)
            {
                return _memory.GetChatHistory(roleId: roleId);
            }

            public ChatMessage[] GetHistory(ActorContext actorContext, string roleId)
            {
                using (AgentMemoryActorScope.Enter(actorContext: actorContext))
                {
                    return _memory.GetChatHistory(roleId: roleId);
                }
            }

            void IUnstartedAiTurnRecorder.RecordUnstartedUserTurn(AiTaskRequest task)
            {
                _memory.AppendChatMessage(roleId: task.RoleId, role: "user", content: "unstarted:" + task.Hint,
                    persistToDisk: false);
            }
        }

        #endregion

        // ──────────────────────────────────────────────────────────
        // Test 1: priority - a task with a high Priority runs earlier
        // ──────────────────────────────────────────────────────────

        [Test]
        public async Task Priority_HigherPriorityTask_ExecutesFirst()
        {
            // Arrange: MaxConcurrent = 1 so the queue builds up
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            // The first task takes the only slot
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker", Priority = 0 });

            // While the blocker runs, add 3 tasks with different priorities
            Task low = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "low", Priority = 1 });
            Task high = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "high", Priority = 10 });
            Task mid = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "mid", Priority = 5 });

            // Wait for the observable queue state instead of assuming a loaded Unity Editor
            // schedules the worker continuation inside an arbitrary 50 ms window.
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Only blocker should start while the remaining work is queued.");

            // Act: finish the blocker so the queue starts pumping
            Assert.AreEqual(expected: 1, actual: inner.Gates.Count,
                message: "Only the blocker should have started running");
            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count >= 2,
                message: "After blocker the highest-priority task must start.");

            // high (priority=10) must run next
            Assert.GreaterOrEqual(arg1: inner.Gates.Count, arg2: 2,
                message: "The next task must start after the blocker");
            Assert.AreEqual(expected: "high", actual: inner.ExecutionLog[index: 1],
                message: "The highest-priority task must go next");

            // Finish high, so mid must be next
            inner.Gates[index: 1].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count >= 3,
                message: "After high-priority work the middle-priority task must start.");

            Assert.GreaterOrEqual(arg1: inner.Gates.Count, arg2: 3);
            Assert.AreEqual(expected: "mid", actual: inner.ExecutionLog[index: 2],
                message: "Medium priority after high");

            // Finish mid, then low
            inner.Gates[index: 2].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count >= 4,
                message: "After middle-priority work the low-priority task must start.");

            Assert.AreEqual(expected: 4, actual: inner.ExecutionLog.Count);
            Assert.AreEqual(expected: "low", actual: inner.ExecutionLog[index: 3], message: "Low priority last");

            // Cleanup
            inner.Gates[index: 3].TrySetResult(result: null);
            await Task.WhenAll(blocker, low, high, mid);
        }

        [Test]
        public async Task Priority_EqualPriority_ExecutesFifo()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker", Priority = 0 });
            Task first = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "first", Priority = 5 });
            Task second = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "second", Priority = 5 });
            Task third = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "third", Priority = 5 });

            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Only blocker should start while equal-priority work is queued.");
            Assert.AreEqual(expected: "blocker", actual: inner.ExecutionLog[index: 0]);

            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count >= 2,
                message: "First equal-priority task must start after blocker.");
            Assert.AreEqual(expected: "first", actual: inner.ExecutionLog[index: 1]);

            inner.Gates[index: 1].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count >= 3,
                message: "Second equal-priority task must start after first.");
            Assert.AreEqual(expected: "second", actual: inner.ExecutionLog[index: 2]);

            inner.Gates[index: 2].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count >= 4,
                message: "Third equal-priority task must start after second.");
            Assert.AreEqual(expected: "third", actual: inner.ExecutionLog[index: 3]);

            inner.Gates[index: 3].TrySetResult(result: null);
            await Task.WhenAll(blocker, first, second, third);
        }

        // ──────────────────────────────────────────────────────────
        // Test 2: CancellationScope - a new task with the same scope cancels the previous one
        // ──────────────────────────────────────────────────────────

        [Test]
        public async Task CancellationScope_SameScope_CancelsPreviousTask()
        {
            // Arrange: MaxConcurrent = 2 so both tasks start
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });

            // The first task with scope "crafting"
            Task first = queue.RunTaskAsync(task: new AiTaskRequest
            {
                Hint = "first",
                CancellationScope = "crafting"
            });

            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Only blocker should be active before the latest scoped task is released.");
            Assert.AreEqual(expected: 1, actual: inner.Gates.Count, message: "The first task must start");

            // The second task with the same scope must cancel the first one
            Task second = queue.RunTaskAsync(task: new AiTaskRequest
            {
                Hint = "second",
                CancellationScope = "crafting"
            });

            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "Second same-scope turn must start when a concurrent slot is available.");
            Assert.AreEqual(expected: 2, actual: inner.Gates.Count,
                message: "The second task must start as well (MaxConcurrent=2)");

            await WaitUntilAsync(() => first.IsCanceled,
                message: "The previous same-scope turn must observe cancellation.");

            Assert.IsTrue(condition: first.IsCanceled,
                message:
                "Previous active task with the same CancellationScope must be cancelled, not merely completed.");

            // Cleanup: finish the second one
            inner.Gates[index: 1].TrySetResult(result: null);
            await second;
        }

        [Test]
        public async Task ProductionAdmission_SameRoleActors_IsolateMemoryAndCancellation()
        {
            AgentMemoryScope sharedLegacyScope = new(tenantId: "school", userId: "shared-user",
                sessionId: "shared-session", topicId: "");
            ActorContext studentAContext = new LocalActorIdentityProvider(
                    actorId: "student-a",
                    sessionId: "connection-a",
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: sharedLegacyScope)
                .GetActorContext(roleId: "Teacher");
            ActorContext studentBContext = new LocalActorIdentityProvider(
                    actorId: "student-b",
                    sessionId: "connection-b",
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: sharedLegacyScope)
                .GetActorContext(roleId: "Teacher");
            DefaultAgentMemoryScopeProvider scopeProvider = new();
            ScopedPersistenceOrchestrator inner = new(scopeProvider: scopeProvider);
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 },
                scopeProvider: scopeProvider);

            Task<string> studentA = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "student-a",
                ActorContext = studentAContext,
                CancellationScope = studentAContext.SessionId
            });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Student A turn must enter the production queue path.");

            Task<string> studentB = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "student-b",
                ActorContext = studentBContext,
                CancellationScope = studentBContext.SessionId
            });
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "Student B turn must start without cancelling student A's session.");

            Assert.AreEqual(expected: 2, actual: inner.Gates.Count);
            Assert.IsFalse(condition: studentA.IsCanceled,
                message: "The same role from another actor must not cancel an active turn.");
            CollectionAssert.AreEqual(
                expected: new[] { "started:student-a" },
                actual: Array.ConvertAll(
                    array: inner.GetHistory(actorContext: studentAContext, roleId: "Teacher"),
                    message => message.Content));
            CollectionAssert.AreEqual(
                expected: new[] { "started:student-b" },
                actual: Array.ConvertAll(
                    array: inner.GetHistory(actorContext: studentBContext, roleId: "Teacher"),
                    message => message.Content));

            ((IScopedAiTaskCancellation)queue).CancelTasks(cancellationScope: studentBContext.SessionId,
                roleId: "Teacher");
            Task cancelled = await Task.WhenAny(studentB, Task.Delay(millisecondsDelay: 2000));
            Assert.AreSame(expected: studentB, actual: cancelled,
                message: "Scoped cancellation must reach the active inner turn promptly.");
            Assert.IsTrue(condition: studentB.IsCanceled,
                message: "Session cancellation must stop only student B's Teacher turn.");
            Assert.IsFalse(condition: studentA.IsCompleted,
                message: "Cancelling student B must leave student A's concurrent Teacher turn running.");

            inner.Gates[index: 0].TrySetResult(result: "student-a-complete");
            Assert.AreEqual(expected: "student-a-complete", actual: await studentA);
            queue.Dispose();
        }

        /// <summary>
        /// WHY the scope is varied one field at a time: a named actor's durable memory key is
        /// (actor, tenant, user, session, topic, role), so what survives a reconnect is the SCOPE the
        /// host declares, not the transport connection. An earlier version of this test reconnected
        /// under a different tenant AND user and still expected one shared history — that only passed
        /// because the store pinned the first scope it saw for an actor, which merged two tenants into
        /// one file. The pin is gone, and every field of the key is now pinned separately: change any
        /// one of them and the histories must part.
        /// </summary>
        [TestCase("school", "student-memory", "lesson-session", "topic-1", true)]
        [TestCase("other-school", "student-memory", "lesson-session", "topic-1", false)]
        [TestCase("school", "other-student", "lesson-session", "topic-1", false)]
        [TestCase("school", "student-memory", "other-lesson-session", "topic-1", false)]
        [TestCase("school", "student-memory", "lesson-session", "topic-2", false)]
        public async Task ProductionAdmission_ReconnectResumesMemoryOnlyWithinTheSameDurableScope(
            string tenantId,
            string userId,
            string memorySessionId,
            string topicId,
            bool sharesHistory)
        {
            AgentMemoryScope durableScope = new(tenantId: "school", userId: "student-memory",
                sessionId: "lesson-session", topicId: "topic-1");
            ActorContext firstConnection = new LocalActorIdentityProvider(
                    actorId: "durable-student",
                    sessionId: "connection-1",
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: durableScope)
                .GetActorContext(roleId: "Teacher");
            ActorContext secondConnection = new LocalActorIdentityProvider(
                    actorId: "durable-student",
                    sessionId: "connection-2",
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: new AgentMemoryScope(tenantId: tenantId, userId: userId, sessionId: memorySessionId,
                        topicId: topicId))
                .GetActorContext(roleId: "Teacher");
            ActorContext otherTenant = new LocalActorIdentityProvider(
                    actorId: "durable-student",
                    sessionId: "connection-3",
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: new AgentMemoryScope(tenantId: "other-school", userId: "learner-1",
                        sessionId: "term-1", topicId: "topic-1"))
                .GetActorContext(roleId: "Teacher");
            DefaultAgentMemoryScopeProvider scopeProvider = new();
            ScopedPersistenceOrchestrator inner = new(scopeProvider: scopeProvider);
            using QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scopeProvider);

            Task<string> first = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "first-connection",
                ActorContext = firstConnection,
                CancellationScope = firstConnection.SessionId
            });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "First connection must start.");
            inner.Gates[index: 0].TrySetResult(result: "first-complete");
            await first;

            Task<string> second = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "second-connection",
                ActorContext = secondConnection,
                CancellationScope = secondConnection.SessionId
            });
            await WaitUntilAsync(() => inner.Gates.Count == 2, message: "Reconnected actor must start.");

            string[] firstHistory = sharesHistory
                ? new[] { "started:first-connection", "started:second-connection" }
                : new[] { "started:first-connection" };
            string[] secondHistory = sharesHistory
                ? firstHistory
                : new[] { "started:second-connection" };
            CollectionAssert.AreEqual(
                expected: firstHistory,
                actual: Array.ConvertAll(
                    array: inner.GetHistory(actorContext: firstConnection, roleId: "Teacher"),
                    message => message.Content));
            CollectionAssert.AreEqual(
                expected: secondHistory,
                actual: Array.ConvertAll(
                    array: inner.GetHistory(actorContext: secondConnection, roleId: "Teacher"),
                    message => message.Content));
            CollectionAssert.IsEmpty(
                collection: inner.GetHistory(actorContext: otherTenant, roleId: "Teacher"),
                message: "The same actor id under a different tenant must not read that tenant's history.");

            inner.Gates[index: 1].TrySetResult(result: "second-complete");
            await second;
        }

        [Test]
        public async Task ProductionAdmission_DefaultLocalActorPreservesRoleMemory()
        {
            ActorContext localActor = new LocalActorIdentityProvider().GetActorContext(roleId: "Teacher");
            DefaultAgentMemoryScopeProvider scopeProvider = new();
            ScopedPersistenceOrchestrator inner = new(scopeProvider: scopeProvider);
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scopeProvider);

            Task<string> task = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "local",
                ActorContext = localActor,
                CancellationScope = localActor.SessionId
            });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Local actor turn must start.");

            CollectionAssert.AreEqual(
                expected: new[] { "started:local" },
                actual: Array.ConvertAll(array: inner.GetHistory(roleId: "Teacher"), message => message.Content));

            inner.Gates[index: 0].TrySetResult(result: "local-complete");
            await task;
            queue.Dispose();
        }

        [Test]
        public async Task ProductionAdmission_TwentyActorsFortyRequests_UsesBoundedFairRounds()
        {
            const int actorCount = 20;
            const int requestsPerActor = 2;
            const int blockerCount = 2;
            ScriptedAdmissionOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2, MaxPending = 64 });
            List<Task> tasks = new();

            for (int blockerIndex = 0; blockerIndex < blockerCount; blockerIndex++)
            {
                string actorId = "blocker-" + blockerIndex;
                ActorContext actorContext = CreateActorContext(actorId: actorId, sessionId: actorId + "-session");
                tasks.Add(item: queue.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    Hint = actorId,
                    ActorContext = actorContext,
                    CancellationScope = actorContext.SessionId
                }));
            }

            await WaitUntilAsync(() => inner.StartedCount == blockerCount,
                message: "Both scripted blockers must occupy the configured provider slots.");

            for (int actorIndex = 0; actorIndex < actorCount; actorIndex++)
            {
                string actorId = "actor-" + actorIndex.ToString(format: "D2");
                for (int requestIndex = 0; requestIndex < requestsPerActor; requestIndex++)
                {
                    string sessionId = actorId + "-session-" + requestIndex;
                    ActorContext actorContext = CreateActorContext(actorId: actorId, sessionId: sessionId);
                    tasks.Add(item: queue.RunTaskAsync(task: new AiTaskRequest
                    {
                        RoleId = "Teacher",
                        Hint = actorId,
                        ActorContext = actorContext,
                        CancellationScope = "Teacher"
                    }));
                }
            }

            await CompleteAllScriptedAsync(inner: inner, expectedCount: blockerCount + actorCount * requestsPerActor);
            await Task.WhenAll(tasks: tasks);

            Assert.AreEqual(expected: 0, actual: inner.CancelledCount,
                message: "Actor-aware admission must not cancel another actor sharing the same role.");
            Assert.AreEqual(expected: 65L, actual: queue.MaximumActorBypasses,
                message: "The configured starvation bound must remain visible and measurable.");

            string[] started = inner.StartedSnapshot();
            Dictionary<string, int> lastStartByActor = new(comparer: StringComparer.Ordinal);
            // WHY: Least-last-dispatch order serves each of the other 20 - 1 actors once before this actor.
            for (int subjectIndex = 0; subjectIndex < actorCount * requestsPerActor; subjectIndex++)
            {
                string actorId = started[blockerCount + subjectIndex];
                if (lastStartByActor.TryGetValue(key: actorId, value: out int lastStart))
                    Assert.LessOrEqual(arg1: subjectIndex - lastStart - 1, arg2: actorCount - 1,
                        message: "A waiting actor exceeded the measurable per-round bypass bound.");
                else
                    Assert.LessOrEqual(arg1: subjectIndex, arg2: actorCount - 1,
                        message: "An actor's first request was starved beyond one fair round.");

                lastStartByActor[key: actorId] = subjectIndex;
            }

            for (int round = 0; round < requestsPerActor; round++)
            {
                HashSet<string> actorsInRound = new(comparer: StringComparer.Ordinal);
                int roundStart = blockerCount + round * actorCount;
                for (int offset = 0; offset < actorCount; offset++)
                    Assert.IsTrue(condition: actorsInRound.Add(item: started[roundStart + offset]),
                        message: "An actor was served twice before every waiting actor received its turn.");

                Assert.AreEqual(expected: actorCount, actual: actorsInRound.Count);
            }

            queue.Dispose();
        }

        [Test]
        public async Task ProductionAdmission_ConcurrentTurnover_ClaimsRemainCompleteAndFair()
        {
            const int actorCount = 100;
            const int requestsPerActor = 2;
            const int maxConcurrent = 16;
            const int blockerCount = maxConcurrent;
            const int actorRequestCount = actorCount * requestsPerActor;
            const int expectedTotal = blockerCount + actorRequestCount;
            ConcurrentWaveAdmissionOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions
                {
                    MaxConcurrent = maxConcurrent,
                    MaxPending = actorRequestCount
                });
            queue.EnableAdmissionClaimTrackingForTests();
            List<Task> tasks = new();
            HashSet<string> expectedRequestIds = new(comparer: StringComparer.Ordinal);
            HashSet<string> expectedActorIds = new(comparer: StringComparer.Ordinal);

            for (int blockerIndex = 0; blockerIndex < blockerCount; blockerIndex++)
            {
                string requestId = "blocker-" + blockerIndex.ToString(format: "D2");
                ActorContext actorContext = CreateActorContext(actorId: requestId, sessionId: requestId + "-session");
                expectedRequestIds.Add(item: requestId);
                tasks.Add(item: queue.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    Hint = requestId,
                    ActorContext = actorContext,
                    CancellationScope = actorContext.SessionId
                }));
            }

            await WaitUntilAsync(
                () => inner.StartedCount == blockerCount,
                message: "All blockers must occupy provider slots before the actor backlog is offered.");

            for (int actorIndex = 0; actorIndex < actorCount; actorIndex++)
            {
                string actorId = "actor-" + actorIndex.ToString(format: "D3");
                expectedActorIds.Add(item: actorId);
                for (int requestIndex = 0; requestIndex < requestsPerActor; requestIndex++)
                {
                    string requestId = actorId + "-request-" + requestIndex.ToString(format: "D2");
                    ActorContext actorContext = CreateActorContext(actorId: actorId, sessionId: requestId + "-session");
                    expectedRequestIds.Add(item: requestId);
                    tasks.Add(item: queue.RunTaskAsync(task: new AiTaskRequest
                    {
                        RoleId = "Teacher",
                        Hint = requestId,
                        ActorContext = actorContext,
                        CancellationScope = actorContext.SessionId
                    }));
                }
            }

            int fullWaveCount = 0;
            while (inner.CompletedCount < expectedTotal)
            {
                int startedBeforeWave = inner.StartedCount;
                int waveSize = inner.ReleaseStartedWave();
                Assert.LessOrEqual(arg1: waveSize, arg2: maxConcurrent,
                    message: "A completion wave exceeded the configured provider concurrency.");
                if (waveSize == maxConcurrent) fullWaveCount++;

                int expectedStarted = Math.Min(val1: expectedTotal, val2: startedBeforeWave + waveSize);
                await WaitUntilAsync(
                    () => inner.CompletedCount >= startedBeforeWave &&
                          inner.StartedCount >= expectedStarted,
                    message: "Concurrent completion did not refill every available provider slot.");
                Assert.AreEqual(expected: startedBeforeWave, actual: inner.CompletedCount,
                    message: "A replacement wave completed before its shared gate was released.");
                Assert.AreEqual(expected: expectedStarted, actual: inner.StartedCount,
                    message: "Concurrent admission started an unexpected number of requests.");
            }

            await Task.WhenAll(tasks: tasks);
            Assert.GreaterOrEqual(arg1: fullWaveCount, arg2: 2,
                message: "The scenario must release multiple full provider waves concurrently.");
            Assert.AreEqual(expected: maxConcurrent, actual: inner.MaxInFlight,
                message: "The measured scenario must occupy every configured provider slot.");

            string[] started = inner.StartedSnapshot();
            Assert.AreEqual(expected: expectedTotal, actual: started.Length,
                message: "Concurrent admission lost or duplicated a provider start.");
            HashSet<string> seenRequestIds = new(comparer: StringComparer.Ordinal);
            foreach (string requestId in started)
            {
                Assert.IsTrue(condition: expectedRequestIds.Contains(item: requestId),
                    message: "Concurrent admission started an unknown request.");
                Assert.IsTrue(condition: seenRequestIds.Add(item: requestId),
                    message: "Concurrent admission started one request more than once.");
            }

            CollectionAssert.AreEquivalent(expected: expectedRequestIds, actual: seenRequestIds,
                message: "Concurrent admission did not start every queued request exactly once.");

            (long ClaimOrdinal, string ActorId)[] claims =
                queue.GetAdmissionClaimSnapshotForTests();
            Assert.AreEqual(expected: expectedTotal, actual: claims.Length,
                message: "The authoritative admission trace must contain exactly one claim per request.");
            for (int claimIndex = 0; claimIndex < claims.Length; claimIndex++)
                Assert.AreEqual(expected: claimIndex + 1L, actual: claims[claimIndex].ClaimOrdinal,
                    message: "Admission claim ordinals must be gap-free and strictly monotonic.");

            Dictionary<string, int> lastClaimByActor = new(comparer: StringComparer.Ordinal);
            for (int subjectIndex = 0; subjectIndex < actorRequestCount; subjectIndex++)
            {
                string actorId = claims[blockerCount + subjectIndex].ActorId;
                Assert.IsTrue(condition: expectedActorIds.Contains(item: actorId),
                    message: "The actor claim trace contained an unexpected actor.");
                if (lastClaimByActor.TryGetValue(key: actorId, value: out int lastClaim))
                {
                    int bypasses = subjectIndex - lastClaim - 1;
                    Assert.LessOrEqual(arg1: (long)bypasses, arg2: queue.MaximumActorBypasses,
                        message: "An actor exceeded the configured production bypass bound.");
                    Assert.LessOrEqual(arg1: bypasses, arg2: actorCount - 1,
                        message: "An actor exceeded one fair round in authoritative claim order.");
                }
                else
                {
                    Assert.LessOrEqual(arg1: (long)subjectIndex, arg2: queue.MaximumActorBypasses,
                        message: "An actor's first claim exceeded the configured production bypass bound.");
                    Assert.LessOrEqual(arg1: subjectIndex, arg2: actorCount - 1,
                        message: "An actor's first claim was delayed beyond one fair round.");
                }

                lastClaimByActor[key: actorId] = subjectIndex;
            }

            Assert.AreEqual(expected: actorCount, actual: lastClaimByActor.Count,
                message: "Every actor must appear in the authoritative claim trace.");
            for (int round = 0; round < requestsPerActor; round++)
            {
                HashSet<string> actorsInRound = new(comparer: StringComparer.Ordinal);
                int roundStart = blockerCount + round * actorCount;
                for (int offset = 0; offset < actorCount; offset++)
                    Assert.IsTrue(condition: actorsInRound.Add(item: claims[roundStart + offset].ActorId),
                        message: "An actor was claimed twice before all waiting actors received a claim.");

                CollectionAssert.AreEquivalent(expected: expectedActorIds, actual: actorsInRound,
                    message: "Each claim round must contain every waiting actor exactly once.");
            }

            queue.Dispose();
        }

        [Test]
        public async Task ProductionAdmission_LargeBacklog_DoesNotDelayAnotherActorsFirstRequest()
        {
            const int backlogCount = 8;
            ScriptedAdmissionOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1, MaxPending = 16 });
            ActorContext busyActor = CreateActorContext(actorId: "busy-actor", sessionId: "busy-session");
            ActorContext secondActor = CreateActorContext(actorId: "second-actor", sessionId: "second-session");
            List<Task> tasks = new()
            {
                queue.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    Hint = "busy-active",
                    ActorContext = busyActor
                })
            };

            await WaitUntilAsync(() => inner.StartedCount == 1,
                message: "The busy actor must occupy the provider slot before its backlog is offered.");

            for (int requestIndex = 0; requestIndex < backlogCount; requestIndex++)
                tasks.Add(item: queue.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    Hint = "busy-backlog-" + requestIndex,
                    ActorContext = busyActor
                }));

            tasks.Add(item: queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "second-first",
                ActorContext = secondActor
            }));

            inner.CompleteNext();
            await WaitUntilAsync(() => inner.StartedCount == 2,
                message: "A pending request must start after the active scripted request completes.");
            Assert.AreEqual(expected: "second-first", actual: inner.StartedSnapshot()[1],
                message: "A newly waiting actor must be admitted before the already-served actor's backlog.");

            await CompleteAllScriptedAsync(inner: inner, expectedCount: backlogCount + 2);
            await Task.WhenAll(tasks: tasks);
            queue.Dispose();
        }

        [TestCase(arg1: false, arg2: false, arg3: true)]
        [TestCase(arg1: true, arg2: false, arg3: true)]
        [TestCase(arg1: false, arg2: true, arg3: true)]
        [TestCase(arg1: true, arg2: true, arg3: true)]
        [TestCase(arg1: false, arg2: false, arg3: false)]
        [TestCase(arg1: true, arg2: false, arg3: false)]
        [TestCase(arg1: false, arg2: true, arg3: false)]
        [TestCase(arg1: true, arg2: true, arg3: false)]
        public async Task CancelRoleTasks_CancelsAllRunningAndQueuedRoleTurnsAcrossScopes(
            bool withActorContext, bool streaming, bool withScope)
        {
            RecordingOrchestrator inner = new();
            using QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 3 });
            AiTaskRequest first =
                CreateRoleStopRequest(withActorContext: withActorContext, hint: "first", scope: "first-scope");
            AiTaskRequest second = CreateRoleStopRequest(withActorContext: withActorContext, hint: "second",
                scope: "second-scope");
            AiTaskRequest pending = CreateRoleStopRequest(withActorContext: withActorContext, hint: "pending",
                scope: "pending-scope");
            AiTaskRequest survivorRequest = CreateRoleStopRequest(
                withActorContext: withActorContext, hint: "survivor",
                scope: withActorContext ? "first-scope" : "survivor-scope");
            survivorRequest.RoleId = "OtherRole";
            if (!withScope)
            {
                first.CancellationScope = "";
                second.CancellationScope = " ";
                pending.CancellationScope = null;
                survivorRequest.CancellationScope = "";
            }

            List<Task> cancelled = new();
            List<Task<List<LlmStreamChunk>>> streams = new();

            foreach (AiTaskRequest request in new[] { first, second })
                if (streaming)
                    streams.Add(item: DrainAsync(stream: queue.RunStreamingAsync(task: request)));
                else
                    cancelled.Add(item: queue.RunTaskAsync(task: request));

            Task<string> survivor = queue.RunTaskAsync(task: survivorRequest);
            await WaitUntilAsync(() => inner.Gates.Count == 3,
                message: "All provider slots must be occupied before queuing.");
            if (streaming)
                streams.Add(item: DrainAsync(stream: queue.RunStreamingAsync(task: pending)));
            else
                cancelled.Add(item: queue.RunTaskAsync(task: pending));

            ((IRoleAiTaskCancellation)queue).CancelRoleTasks(roleId: " Teacher ");

            foreach (Task task in cancelled)
            {
                await WaitUntilAsync(() => task.IsCompleted,
                    message: "Role stop must finish both running and queued tasks.");
                await CaptureExceptionAsync<OperationCanceledException>(() => task);
                Assert.IsTrue(condition: task.IsCanceled);
            }

            foreach (Task<List<LlmStreamChunk>> task in streams)
            {
                await WaitUntilAsync(() => task.IsCompleted,
                    message: "Role stop must finish both running and queued streams.");
                List<LlmStreamChunk> chunks = await task;
                Assert.AreEqual(expected: 1, actual: chunks.Count);
                Assert.IsTrue(condition: chunks[index: 0].IsDone);
                Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: chunks[index: 0].ErrorCode);
            }

            Assert.IsFalse(condition: survivor.IsCompleted,
                message: "Stopping a role must leave a different role running.");
            CollectionAssert.DoesNotContain(collection: inner.ExecutionLog, actual: "pending");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "pending");
            inner.Gates[index: 2].TrySetResult(result: "survived");
            Assert.AreEqual(expected: "survived", actual: await survivor);
        }

        private static AiTaskRequest CreateRoleStopRequest(bool withActorContext, string hint, string scope)
        {
            ActorContext? actorContext =
                withActorContext ? CreateActorContext(actorId: "actor-" + scope, sessionId: "session-" + scope) : null;
            return new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = hint,
                SourceTag = "Chat",
                ActorContext = actorContext,
                CancellationScope = actorContext.HasValue ? actorContext.Value.SessionId : scope
            };
        }

        [Test]
        public async Task CancelTasks_CustomScopeDifferentFromRole_CancelsOnlyCurrentStudent()
        {
            RecordingOrchestrator inner = new();
            MutableScopeProvider scopeProvider = new();
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 },
                scopeProvider: scopeProvider);

            scopeProvider.UserId = "student-a";
            Task<string> studentA = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "student-a",
                CancellationScope = "lesson-panel"
            });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Student A turn must start before switching the learner scope.");

            scopeProvider.UserId = "student-b";
            Task<string> studentB = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "student-b",
                CancellationScope = "lesson-panel"
            });
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "Student B turn must start without cancelling student A.");

            queue.CancelTasks(cancellationScope: "lesson-panel");

            Task cancelled = await Task.WhenAny(studentB, Task.Delay(millisecondsDelay: 2000));
            Assert.AreSame(expected: studentB, actual: cancelled,
                message:
                "The legacy one-argument API must find a custom scope when RoleId differs from CancellationScope.");
            Assert.IsTrue(condition: studentB.IsCanceled);
            Assert.IsFalse(condition: studentA.IsCompleted,
                message: "One-argument cancellation must remain isolated to the current learner scope.");

            inner.Gates[index: 0].TrySetResult(result: "student-a-complete");
            Assert.AreEqual(expected: "student-a-complete", actual: await studentA);
            queue.Dispose();
        }

        [Test]
        public async Task ScopeSnapshot_PendingTaskRunsAndPersistsUnderEnqueueTimeStudent()
        {
            MutableScopeProvider scopeProvider = new() { UserId = "blocker-student" };
            ScopedPersistenceOrchestrator inner = new(scopeProvider: scopeProvider);
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scopeProvider);

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            scopeProvider.UserId = "student-a";
            Task studentA = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "student-a" });
            scopeProvider.UserId = "student-b";
            inner.Gates[index: 0].TrySetResult(result: "blocker-complete");
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "The pending student A task must start after the blocker.");

            scopeProvider.UserId = "student-a";
            CollectionAssert.AreEqual(
                expected: new[] { "started:student-a" },
                actual: Array.ConvertAll(array: inner.GetHistory(roleId: "Teacher"), message => message.Content));
            scopeProvider.UserId = "student-b";
            Assert.IsEmpty(collection: inner.GetHistory(roleId: "Teacher"),
                message: "Switching the host identity before Pump must not move student A history into student B.");

            inner.Gates[index: 1].TrySetResult(result: "student-a-complete");
            await Task.WhenAll(blocker, studentA);
            queue.Dispose();
        }

        [Test]
        public async Task ScopeSnapshot_PendingCancellationRecordsOnlyEnqueueTimeStudent()
        {
            MutableScopeProvider scopeProvider = new() { UserId = "blocker-student" };
            ScopedPersistenceOrchestrator inner = new(scopeProvider: scopeProvider);
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scopeProvider);
            using CancellationTokenSource cancellation = new();

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            scopeProvider.UserId = "student-a";
            Task studentA = queue.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", Hint = "cancelled-a" },
                cancellationToken: cancellation.Token);
            scopeProvider.UserId = "student-b";
            cancellation.Cancel();
            await CaptureExceptionAsync<OperationCanceledException>(() => studentA);

            scopeProvider.UserId = "student-a";
            CollectionAssert.AreEqual(
                expected: new[] { "unstarted:cancelled-a" },
                actual: Array.ConvertAll(array: inner.GetHistory(roleId: "Teacher"), message => message.Content));
            scopeProvider.UserId = "student-b";
            Assert.IsEmpty(collection: inner.GetHistory(roleId: "Teacher"),
                message: "Pending cancellation must not persist student A's raw turn under student B.");

            inner.Gates[index: 0].TrySetResult(result: "blocker-complete");
            await blocker;
            queue.Dispose();
        }

        [Test]
        public async Task ScopeSnapshot_PendingStreamRunsAndPersistsUnderEnqueueTimeStudent()
        {
            MutableScopeProvider scopeProvider = new() { UserId = "blocker-student" };
            ScopedPersistenceOrchestrator inner = new(scopeProvider: scopeProvider);
            QueuedAiOrchestrator queue = new(
                inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 },
                scopeProvider: scopeProvider);

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            scopeProvider.UserId = "student-a";
            IAsyncEnumerator<LlmStreamChunk> stream = queue.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", Hint = "stream-a" }).GetAsyncEnumerator();
            ValueTask<bool> firstChunk = stream.MoveNextAsync();
            scopeProvider.UserId = "student-b";
            inner.Gates[index: 0].TrySetResult(result: "blocker-complete");
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "The pending student A stream must enter the inner orchestrator.");

            scopeProvider.UserId = "student-a";
            CollectionAssert.AreEqual(
                expected: new[] { "started:stream-a" },
                actual: Array.ConvertAll(array: inner.GetHistory(roleId: "Teacher"), message => message.Content));
            scopeProvider.UserId = "student-b";
            Assert.IsEmpty(collection: inner.GetHistory(roleId: "Teacher"));

            inner.Gates[index: 1].TrySetResult(result: "stream-complete");
            Assert.IsTrue(condition: await firstChunk);
            while (await stream.MoveNextAsync())
            {
            }

            await stream.DisposeAsync();
            await blocker;
            queue.Dispose();
        }

        [Test]
        public async Task CancellationScope_PendingSameScope_LatestTaskWinsBeforeStart()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            Task oldPending = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "old",
                CancellationScope = "npc"
            });
            Task latest = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "latest", CancellationScope = "npc" });

            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Only blocker should be active while the latest scoped task is pending.");

            Assert.AreEqual(expected: 1, actual: inner.Gates.Count, message: "Only blocker should be active.");
            Assert.IsTrue(condition: oldPending.IsCanceled,
                message: "Older pending task with the same CancellationScope should be cancelled immediately.");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "old");

            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "Latest scoped task must start after blocker finishes.");

            Assert.AreEqual(expected: 2, actual: inner.Gates.Count,
                message: "Latest task should start after blocker finishes.");
            Assert.AreEqual(expected: "latest", actual: inner.ExecutionLog[index: 1]);

            inner.Gates[index: 1].TrySetResult(result: null);
            await Task.WhenAll(blocker, latest);
        }

        [Test]
        public async Task CancellationScope_PendingStreamReplacedByLatestTask_RecordsRawStreamTurnOnce()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            IAsyncEnumerator<LlmStreamChunk> oldStream = queue.RunStreamingAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "old stream",
                CancellationScope = "npc"
            }).GetAsyncEnumerator();
            ValueTask<bool> oldMoveNext = oldStream.MoveNextAsync();

            Task latest = queue.RunTaskAsync(task: new AiTaskRequest
            {
                Hint = "latest",
                CancellationScope = "npc"
            });

            Assert.IsTrue(condition: await oldMoveNext);
            Assert.IsTrue(condition: oldStream.Current.IsDone);
            Assert.AreEqual(expected: "cancelled", actual: oldStream.Current.Error);
            Assert.IsFalse(condition: await oldStream.MoveNextAsync());
            await oldStream.DisposeAsync();
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "old stream");

            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 2, message: "Latest task must start after blocker.");
            inner.Gates[index: 1].TrySetResult(result: null);
            await Task.WhenAll(blocker, latest);
        }

        [Test]
        public async Task ExternalCancellation_PendingTask_CancelsBeforeStart()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            using CancellationTokenSource cts = new();

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            Task pending = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "pending"
            }, cancellationToken: cts.Token);

            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Blocker must occupy the queue slot before pending cancellation.");
            cts.Cancel();
            await WaitUntilAsync(() => pending.IsCanceled,
                message: "Pending task must observe external cancellation promptly.");

            Assert.IsTrue(condition: pending.IsCanceled,
                message: "Pending task should observe external cancellation without waiting for a free slot.");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "pending");

            inner.Gates[index: 0].TrySetResult(result: null);
            await blocker;

            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count,
                message: "Cancelled pending task must not start later.");
        }

        [Test]
        public async Task ExternalCancellation_PreCancelledTask_RecordsRawTurnBeforeReturningCancellation()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            using CancellationTokenSource cts = new();
            cts.Cancel();

            Task turn = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "raw pre-cancelled question"
            }, cancellationToken: cts.Token);

            await CaptureExceptionAsync<OperationCanceledException>(() => turn);
            Assert.IsEmpty(collection: inner.ExecutionLog,
                message: "A pre-cancelled item must never enter the inner orchestrator.");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher",
                expectedHint: "raw pre-cancelled question");
        }

        [Test]
        public async Task ExternalCancellation_PreCancelledStream_RecordsRawTurnBeforeTerminalChunk()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            using CancellationTokenSource cts = new();
            cts.Cancel();

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in queue.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = "Teacher",
                               SourceTag = "Chat",
                               Hint = "raw pre-cancelled stream"
                           }, cancellationToken: cts.Token))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: "cancelled", actual: chunks[index: 0].Error);
            Assert.IsEmpty(collection: inner.ExecutionLog);
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher",
                expectedHint: "raw pre-cancelled stream");
        }

        [Test]
        public async Task ExternalCancellation_PendingStream_RecordsBeforeInnerStarts()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            using CancellationTokenSource cts = new();
            IAsyncEnumerator<LlmStreamChunk> enumerator = queue.RunStreamingAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "pending stream raw"
            }, cancellationToken: cts.Token).GetAsyncEnumerator();
            ValueTask<bool> moveNext = enumerator.MoveNextAsync();

            cts.Cancel();

            Assert.IsTrue(condition: await moveNext);
            Assert.IsTrue(condition: enumerator.Current.IsDone);
            Assert.AreEqual(expected: "cancelled", actual: enumerator.Current.Error);
            Assert.IsFalse(condition: await enumerator.MoveNextAsync());
            await enumerator.DisposeAsync();
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "pending stream raw");
            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count,
                message: "Cancelled pending stream must not enter inner.");

            inner.Gates[index: 0].TrySetResult(result: null);
            await blocker;
        }

        [Test]
        public async Task ExternalCancellation_TaskClaimedBeforeInner_RecordsExactlyOnceWithoutStartingInner()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            using CancellationTokenSource cts = new();
            Task claimed = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "claimed task raw"
            }, cancellationToken: cts.Token);

            using ManualResetEventSlim callbackEntered = new(initialState: false);
            using ManualResetEventSlim releaseCancellation = new(initialState: false);
            using CancellationTokenRegistration holdCancellation = cts.Token.Register(() =>
            {
                callbackEntered.Set();
                releaseCancellation.Wait();
            });
            Task cancellation = Task.Run(() => cts.Cancel());

            try
            {
                Assert.IsTrue(condition: callbackEntered.Wait(timeout: TimeSpan.FromSeconds(value: 5)),
                    message: "The test cancellation callback must hold cancellation before the queue callback runs.");
                inner.Gates[index: 0].TrySetResult(result: null);
                await WaitUntilAsync(
                    () => GetPendingCount(queue: queue, fieldName: "_pending") == 0,
                    message: "Pump must claim the item while the earlier cancellation callback is still held.");
                Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count,
                    message:
                    "Claimed cancellation must be resolved by the queue without entering the inner orchestrator.");
            }
            finally
            {
                releaseCancellation.Set();
            }

            await cancellation;
            await CaptureExceptionAsync<OperationCanceledException>(() => claimed);
            await blocker;
            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count,
                message: "A claimed-but-not-started cancelled item must not enter the inner orchestrator.");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "claimed task raw");
        }

        [Test]
        public async Task ExternalCancellation_StreamClaimedBeforeInner_RecordsExactlyOnceWithoutStartingInner()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            using CancellationTokenSource cts = new();
            IAsyncEnumerator<LlmStreamChunk> enumerator = queue.RunStreamingAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "claimed stream raw"
            }, cancellationToken: cts.Token).GetAsyncEnumerator();
            ValueTask<bool> moveNext = enumerator.MoveNextAsync();

            using ManualResetEventSlim callbackEntered = new(initialState: false);
            using ManualResetEventSlim releaseCancellation = new(initialState: false);
            using CancellationTokenRegistration holdCancellation = cts.Token.Register(() =>
            {
                callbackEntered.Set();
                releaseCancellation.Wait();
            });
            Task cancellation = Task.Run(() => cts.Cancel());

            try
            {
                Assert.IsTrue(condition: callbackEntered.Wait(timeout: TimeSpan.FromSeconds(value: 5)));
                inner.Gates[index: 0].TrySetResult(result: null);
                await WaitUntilAsync(
                    () => GetPendingCount(queue: queue, fieldName: "_streamPending") == 0,
                    message: "Pump must claim the stream while the earlier cancellation callback is still held.");
                Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count,
                    message: "Claimed stream cancellation must be resolved without entering the inner orchestrator.");
            }
            finally
            {
                releaseCancellation.Set();
            }

            await cancellation;
            Assert.IsTrue(condition: await moveNext);
            Assert.IsTrue(condition: enumerator.Current.IsDone);
            Assert.AreEqual(expected: "cancelled", actual: enumerator.Current.Error);
            Assert.IsFalse(condition: await enumerator.MoveNextAsync());
            await enumerator.DisposeAsync();
            await blocker;
            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count);
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "claimed stream raw");
        }

        // ──────────────────────────────────────────────────────────
        // Test 3: MaxConcurrent - no more than N tasks at a time
        // ──────────────────────────────────────────────────────────

        [Test]
        public async Task MaxConcurrent_LimitsParallelExecution()
        {
            // Arrange: MaxConcurrent = 2
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });

            // Start 4 tasks
            Task t1 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t1" });
            Task t2 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t2" });
            Task t3 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t3" });
            Task t4 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t4" });

            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "Exactly two tasks must start at MaxConcurrent=2.");

            // Assert: only 2 tasks may start running
            Assert.AreEqual(expected: 2, actual: inner.Gates.Count,
                message: "MaxConcurrent=2: only 2 tasks may start running at the same time");
            Assert.AreEqual(expected: "t1", actual: inner.ExecutionLog[index: 0]);
            Assert.AreEqual(expected: "t2", actual: inner.ExecutionLog[index: 1]);

            // Finish the first one, so the third must start
            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 3,
                message: "Third task must start when the first slot is released.");

            Assert.AreEqual(expected: 3, actual: inner.Gates.Count,
                message: "The third task must start once the first one has finished");
            Assert.AreEqual(expected: "t3", actual: inner.ExecutionLog[index: 2]);

            // Finish the second one, so the fourth must start
            inner.Gates[index: 1].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 4,
                message: "Fourth task must start when the second slot is released.");

            Assert.AreEqual(expected: 4, actual: inner.Gates.Count,
                message: "The fourth task must start once the second one has finished");
            Assert.AreEqual(expected: "t4", actual: inner.ExecutionLog[index: 3]);

            // Cleanup
            inner.Gates[index: 2].TrySetResult(result: null);
            inner.Gates[index: 3].TrySetResult(result: null);
            await Task.WhenAll(t1, t2, t3, t4);
        }

        [Test]
        public async Task MaxConcurrent_HasNoLimitByDefault_AnOptionalLimitOfOneSerializes_AndChangesAtRuntime()
        {
            RecordingOrchestrator inner = new();
            AiOrchestrationQueueOptions options = new();
            using QueuedAiOrchestrator queue = new(inner: inner, options: options);
            Assert.AreEqual(expected: 0, actual: queue.MaxConcurrent, message: "no default limit");

            List<Task> running = new();
            for (int i = 0; i < 6; i++) running.Add(item: queue.RunTaskAsync(task: new AiTaskRequest { Hint = "a" + i }));
            await WaitUntilAsync(() => inner.Gates.Count == 6, message: "all six run together by default");

            options.MaxConcurrent = 1;
            for (int i = 0; i < 2; i++) running.Add(item: queue.RunTaskAsync(task: new AiTaskRequest { Hint = "b" + i }));
            foreach (TaskCompletionSource<string> gate in inner.Gates.ToArray()) gate.TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 7, message: "limit 1 at runtime: one of the two starts");
            await Task.Yield();
            Assert.AreEqual(expected: 7, actual: inner.Gates.Count, message: "limit 1: the other waits");

            options.MaxConcurrent = 0;
            running.Add(item: queue.RunTaskAsync(task: new AiTaskRequest { Hint = "c" }));
            await WaitUntilAsync(() => inner.Gates.Count == 9,
                message: "no limit again: the waiting task and the new one start beside the running one");

            foreach (TaskCompletionSource<string> gate in inner.Gates.ToArray()) gate.TrySetResult(result: null);
            await Task.WhenAll(tasks: running);
        }

        // ──────────────────────────────────────────────────────────
        // Test 4: CancelTasks - cancels the running tasks of the given scope and drops that scope from the queue
        // ──────────────────────────────────────────────────────────

        [Test]
        public async Task CancelTasks_SpecificScope_CancelsActiveTask()
        {
            // Arrange: MaxConcurrent = 1
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            // Task 1 (active)
            Task t1 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t1", CancellationScope = "NPC1" });

            // Task 2 (pending, a different scope)
            Task t2 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t2", CancellationScope = "NPC2" });

            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Only NPC1 should be active before scoped cancellation.");

            // Assert: only t1 started
            Assert.AreEqual(expected: 1, actual: inner.Gates.Count);

            // Act: cancel every task for NPC1
            queue.CancelTasks(cancellationScope: "NPC1");
            using (CancellationTokenSource wait = new(delay: TimeSpan.FromSeconds(value: 10)))
            {
                while (!t1.IsCompleted && !wait.IsCancellationRequested) await Task.Yield();
            }

            Assert.IsTrue(condition: t1.IsCompleted,
                message: $"t1 must complete after CancelTasks (status={t1.Status}).");
            // t1 must be cancelled (IsCanceled)
            Assert.IsTrue(condition: t1.IsCanceled,
                message:
                $"t1 (active) must be cancelled (status={t1.Status}, fault={(t1.IsFaulted ? t1.Exception?.GetBaseException().Message : null)}).");

            // t2 (NPC2) must have started running, because a slot became free.
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "NPC2 must start after cancelling active NPC1.");
            Assert.AreEqual(expected: 2, actual: inner.Gates.Count,
                message: "t2 (NPC2) must start once NPC1 has been cancelled");
            Assert.AreEqual(expected: "t2", actual: inner.ExecutionLog[index: 1]);

            // Cleanup
            inner.Gates[index: 1].TrySetResult(result: null);
            await Task.WhenAll(t2);
        }

        [Test]
        public async Task CancelTasks_SpecificScope_CancelsPendingTask()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            Task cancelled = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "cancelled",
                CancellationScope = "NPC1"
            });
            Task survivor =
                queue.RunTaskAsync(task: new AiTaskRequest { Hint = "survivor", CancellationScope = "NPC2" });

            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Only blocker should be active before cancelling pending NPC1.");
            Assert.AreEqual(expected: 1, actual: inner.Gates.Count, message: "Only blocker should be active.");

            queue.CancelTasks(cancellationScope: "NPC1");
            await WaitUntilAsync(() => cancelled.IsCanceled,
                message: "Pending NPC1 task must observe scoped cancellation.");

            Assert.IsTrue(condition: cancelled.IsCanceled,
                message: "Pending NPC1 task should be cancelled without starting.");
            Assert.AreEqual(expected: 1, actual: inner.Gates.Count, message: "Cancelled pending task must not start.");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "cancelled");

            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 2,
                message: "Different-scope survivor must start after blocker finishes.");

            Assert.AreEqual(expected: 2, actual: inner.Gates.Count,
                message: "Different scope task should start after blocker finishes.");
            Assert.AreEqual(expected: "survivor", actual: inner.ExecutionLog[index: 1]);

            inner.Gates[index: 1].TrySetResult(result: null);
            await Task.WhenAll(blocker, survivor);
        }

        [Test]
        public async Task CancelTasks_SpecificScope_CancelsPendingStreamAndRecordsRawTurnOnce()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");

            IAsyncEnumerator<LlmStreamChunk> cancelledStream = queue.RunStreamingAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "cancel stream by scope",
                CancellationScope = "NPC1"
            }).GetAsyncEnumerator();
            ValueTask<bool> moveNext = cancelledStream.MoveNextAsync();

            queue.CancelTasks(cancellationScope: "NPC1");

            Assert.IsTrue(condition: await moveNext);
            Assert.IsTrue(condition: cancelledStream.Current.IsDone);
            Assert.AreEqual(expected: "cancelled", actual: cancelledStream.Current.Error);
            Assert.IsFalse(condition: await cancelledStream.MoveNextAsync());
            await cancelledStream.DisposeAsync();
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "cancel stream by scope");
            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count);

            inner.Gates[index: 0].TrySetResult(result: null);
            await blocker;
        }
        // ──────────────────────────────────────────────────────────
        // v1.5.4: IDisposable (ARCH-5)
        // ──────────────────────────────────────────────────────────

        [Test]
        public void Dispose_CleansUpScopeTokens()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            // Enqueue a scoped task to create a CTS in _scopeTokens
            _ = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "scoped", CancellationScope = "test" });

            // Should not throw
            queue.Dispose();
        }

        [Test]
        public void Dispose_IsSafeToCallTwice()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            queue.Dispose();
            Assert.DoesNotThrow(() => queue.Dispose(), message: "Double dispose must not throw.");
        }

        [Test]
        public async Task CancelTasks_AfterDispose_DoesNotThrow()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });

            Task t = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "t", CancellationScope = "s" });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Scoped task must start before disposal exercises active-token teardown.");

            // Simulate ReleaseScopeToken disposing the CTS before CancelTasks runs
            queue.Dispose();
            Assert.DoesNotThrow(() => queue.CancelTasks(cancellationScope: "s"),
                message: "CancelTasks after Dispose must not throw ObjectDisposedException.");

            // Cleanup
            if (inner.Gates.Count > 0) inner.Gates[index: 0].TrySetResult(result: null);

            try
            {
                await t;
            }
            catch
            {
                /* expected cancellation */
            }
        }

        // ──────────────────────────────────────────────────────────
        // F-10: bounded pending queue (MaxPending) and full Dispose contract
        // ──────────────────────────────────────────────────────────

        private static ActorContext CreateActorContext(string actorId, string sessionId)
        {
            return new LocalActorIdentityProvider(
                    actorId: actorId,
                    sessionId: sessionId,
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: AgentMemoryScope.Empty)
                .GetActorContext(roleId: "Teacher");
        }

        private static async Task CompleteAllScriptedAsync(
            ScriptedAdmissionOrchestrator inner,
            int expectedCount)
        {
            while (inner.CompletedCount < expectedCount)
            {
                await WaitUntilAsync(
                    () => inner.StartedCount > inner.CompletedCount,
                    message: "The fair queue did not start the next scripted request.");
                int startedBeforeCompletion = inner.StartedCount;
                inner.CompleteNext();
                if (startedBeforeCompletion < expectedCount)
                    // WHY: Claims are locked but starts are not; one replacement at a time preserves admission order.
                    await WaitUntilAsync(
                        () => inner.StartedCount > startedBeforeCompletion,
                        message: "The fair queue did not replace the completed scripted request.");
            }
        }

        private static async Task WaitUntilAsync(
            Func<bool> condition,
            string message,
            int timeoutMs = 5000,
            int pollMs = 10)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(value: timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;

                await Task.Delay(millisecondsDelay: pollMs);
            }

            Assert.Fail(message: message);
        }

        private static int GetPendingCount(QueuedAiOrchestrator queue, string fieldName)
        {
            FieldInfo field = typeof(QueuedAiOrchestrator).GetField(
                name: fieldName,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field,
                message: $"Queue field '{fieldName}' must exist for the race regression.");
            return ((ICollection)field.GetValue(obj: queue)).Count;
        }

        private static void AssertSingleUnstartedTurn(
            RecordingOrchestrator inner,
            string expectedRoleId,
            string expectedHint)
        {
            Assert.AreEqual(expected: 1, actual: inner.UnstartedTurns.Count,
                message: "One queue item may transfer its unstarted history ownership only once.");
            Assert.AreEqual(expected: expectedRoleId, actual: inner.UnstartedTurns[index: 0].RoleId);
            Assert.AreEqual(expected: expectedHint, actual: inner.UnstartedTurns[index: 0].Hint,
                message: "Queue lifecycle persistence must receive the raw Hint, not a composed prompt.");
        }

        [Test]
        public async Task MaxPending_Exceeded_TaskEnqueue_FailsFastWithStructuredError()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1, MaxPending = 2 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Blocker should occupy the only concurrent slot.");

            // Fill the 2-item pending cap.
            Task p1 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "p1" });
            Task p2 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "p2" });

            // A third pending request must be rejected immediately instead of growing the queue further.
            ActorContext overflowActor = CreateActorContext(actorId: "overflow-actor", sessionId: "overflow-session");
            Task overflow = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "overflow",
                ActorContext = overflowActor,
                CancellationScope = overflowActor.SessionId
            });

            AiOrchestrationQueueFullException caught = null;
            try
            {
                await overflow;
            }
            catch (AiOrchestrationQueueFullException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "Enqueuing beyond MaxPending must fail fast with AiOrchestrationQueueFullException.");
            Assert.AreEqual(expected: "overflow-actor", actual: caught.ActorId);
            Assert.AreEqual(expected: 2, actual: caught.MaxPending);
            Assert.That(actual: caught.Message, expression: Does.Contain(expected: "overflow-actor"));
            Assert.That(actual: caught.Message, expression: Does.Contain(expected: "MaxPending=2"));
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "overflow");

            // Cleanup: release blocker and both accepted pending tasks so nothing is left running.
            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 2, message: "p1 or p2 should start after blocker.");
            inner.Gates[index: 1].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 3, message: "The other of p1/p2 should start.");
            inner.Gates[index: 2].TrySetResult(result: null);

            await Task.WhenAll(blocker, p1, p2);
        }

        [Test]
        public async Task MaxPending_Exceeded_StreamingEnqueue_EmitsTerminalErrorChunk()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1, MaxPending = 1 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Blocker should occupy the only concurrent slot.");

            // Fills the single pending slot.
            Task p1 = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "p1" });

            ActorContext overflowActor =
                CreateActorContext(actorId: "stream-overflow-actor", sessionId: "stream-overflow-session");
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in queue.RunStreamingAsync(
                               task: new AiTaskRequest
                               {
                                   RoleId = "Teacher",
                                   SourceTag = "Chat",
                                   Hint = "overflow-stream",
                                   ActorContext = overflowActor,
                                   CancellationScope = overflowActor.SessionId
                               }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count,
                message: "A streaming request rejected by admission control gets exactly one terminal chunk.");
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks[index: 0].ErrorCode);
            // WHY: the chunk text is shown in the chat bubble as-is. The internal actorId and MaxPending are for the
            // log, not for the learner.
            Assert.IsNotEmpty(aString: chunks[index: 0].Error);
            Assert.That(actual: chunks[index: 0].Error, expression: Does.Not.Contain(expected: "MaxPending"));
            Assert.That(actual: chunks[index: 0].Error,
                expression: Does.Not.Contain(expected: "stream-overflow-actor"));
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "overflow-stream");

            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 2, message: "p1 should start once blocker finishes.");
            inner.Gates[index: 1].TrySetResult(result: null);

            await Task.WhenAll(blocker, p1);
        }

        // ──────────────────────────────────────────────────────────
        // Classifying inner-layer failures: a timeout is not a cancellation, and foreign wording never reaches the chat
        // ──────────────────────────────────────────────────────────

        /// <summary>
        /// Defect: LlmOperationTimeoutException derives from OperationCanceledException, and the queue collapsed it
        /// into TrySetCanceled(). The caller got a bare TaskCanceledException, and presentation told the child "the
        /// request was stopped", as if they had interrupted the teacher's answer themselves.
        /// </summary>
        [Test]
        public async Task LibraryTimeout_RunTaskAsync_SurfacesAsTimeout_NotAsUserStop()
        {
            FaultingOrchestrator inner = new(() => new LlmOperationTimeoutException());
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());

            Task<string> turn = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "slow teacher" });

            await CaptureExceptionAsync<LlmOperationTimeoutException>(() => turn);
            Assert.IsTrue(condition: turn.IsFaulted,
                message: "A library timeout is a fault with a typed exception, not a cancellation.");
            Assert.IsFalse(condition: turn.IsCanceled);
            queue.Dispose();
        }

        [Test]
        public async Task LibraryTimeout_RunStreamingAsync_EmitsTimeoutChunk_NotCancellation()
        {
            FaultingOrchestrator inner = new(() => new LlmOperationTimeoutException());
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());

            List<LlmStreamChunk> chunks = await DrainAsync(
                stream: queue.RunStreamingAsync(task: new AiTaskRequest { Hint = "slow stream" }));

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks[index: 0].ErrorCode,
                message:
                "The queue must keep the timeout typed; Cancelled would tell the learner they stopped the answer.");
            queue.Dispose();
        }

        /// <summary>
        /// Defect: "a cancellation" meant any exception with an OperationCanceledException somewhere in its
        /// InnerException chain. A transport error with a nested TaskCanceledException, while the token was still
        /// alive, turned into "the learner stopped the answer".
        /// </summary>
        [Test]
        public async Task TransportFaultWrappingCancellation_WithLiveToken_IsAFault_NotCancellation()
        {
            FaultingOrchestrator inner = new(() =>
                new InvalidOperationException(message: "socket closed", innerException: new TaskCanceledException()));
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());

            Task<string> turn = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "flaky transport" });

            InvalidOperationException thrown = await CaptureExceptionAsync<InvalidOperationException>(() => turn);
            Assert.AreEqual(expected: "socket closed", actual: thrown.Message);
            Assert.IsFalse(condition: turn.IsCanceled,
                message: "Nobody asked to stop this turn, so it must not read as a cancellation.");
            queue.Dispose();
        }

        [Test]
        public async Task CallerCancellation_WithFaultWrappingCancellation_StaysCancellation()
        {
            FaultingOrchestrator inner =
                new(() => new InvalidOperationException(message: "torn down",
                    innerException: new TaskCanceledException()))
                {
                    WaitForCancellation = true
                };
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            using CancellationTokenSource cts = new();

            Task<string> turn = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "stopped by learner" },
                cancellationToken: cts.Token);
            await WaitUntilAsync(() => inner.Started,
                message: "The inner turn must start before the learner stops it.");
            cts.Cancel();

            await CaptureExceptionAsync<OperationCanceledException>(() => turn);
            Assert.IsTrue(condition: turn.IsCanceled,
                message:
                "The learner stopped the turn: whatever the inner layer threw on top of that is still a cancellation.");
            queue.Dispose();
        }

        [Test]
        public async Task LibraryTimeoutRacingCallerCancellation_StaysCancellation()
        {
            FaultingOrchestrator inner = new(() => new LlmOperationTimeoutException())
            {
                WaitForCancellation = true
            };
            QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());
            using CancellationTokenSource cts = new();

            Task<string> turn = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "stopped then timed out" },
                cancellationToken: cts.Token);
            await WaitUntilAsync(() => inner.Started,
                message: "The inner turn must start before the learner stops it.");
            cts.Cancel();

            await CaptureExceptionAsync<OperationCanceledException>(() => turn);
            Assert.IsTrue(condition: turn.IsCanceled,
                message: "A cancelled token wins the race against the library timer.");
            queue.Dispose();
        }

        /// <summary>
        /// Defect: a stream producer failure went into the chat as Error = ex.Message with ErrorCode = None. The
        /// consumer picks the banner by the code, and None belongs to no category at all, so the child saw the text
        /// of an internal exception as the teacher's reply.
        /// </summary>
        [Test]
        public async Task StreamProducerFault_CarriesTypedCode_AndKeepsInternalMessageOutOfChat()
        {
            const string internalDetail = "actor 'student-42' state pointer is null";
            Logging.ILog savedLog = Logging.Log.Instance;
            Logging.Log.Instance = Logging.NullLog.Instance;
            try
            {
                FaultingOrchestrator inner = new(() => new InvalidOperationException(message: internalDetail));
                QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());

                List<LlmStreamChunk> chunks = await DrainAsync(
                    stream: queue.RunStreamingAsync(task: new AiTaskRequest { Hint = "broken producer" }));

                Assert.AreEqual(expected: 1, actual: chunks.Count);
                Assert.IsTrue(condition: chunks[index: 0].IsDone);
                Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: chunks[index: 0].ErrorCode,
                    message:
                    "None is not an availability failure for consumers; the chunk must carry a real category.");
                Assert.IsNotEmpty(aString: chunks[index: 0].Error);
                StringAssert.DoesNotContain(expected: "student-42", actual: chunks[index: 0].Error,
                    message: "Internal identifiers belong in the log, not in the learner's chat bubble.");
                queue.Dispose();
            }
            finally
            {
                Logging.Log.Instance = savedLog;
            }
        }

        [Test]
        public async Task StreamProducerLlmFault_KeepsAdapterClassification()
        {
            Logging.ILog savedLog = Logging.Log.Instance;
            Logging.Log.Instance = Logging.NullLog.Instance;
            try
            {
                FaultingOrchestrator inner = new(() =>
                    new LlmClientException(message: "HTTP error 429: slow down", errorCode: LlmErrorCode.RateLimited,
                        httpStatus: 429, retryAfterSeconds: 7));
                QueuedAiOrchestrator queue = new(inner: inner, options: new AiOrchestrationQueueOptions());

                List<LlmStreamChunk> chunks = await DrainAsync(
                    stream: queue.RunStreamingAsync(task: new AiTaskRequest { Hint = "rate limited" }));

                Assert.AreEqual(expected: 1, actual: chunks.Count);
                Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: chunks[index: 0].ErrorCode);
                Assert.AreEqual(expected: 429, actual: chunks[index: 0].HttpStatus);
                Assert.AreEqual(expected: 7, actual: chunks[index: 0].RetryAfterSeconds);
                // WHY: the adapter's Message is a string for the log ("HTTP error 429: ..."); what goes into the chat
                // bubble is a phrase for the player, without the transport prefix.
                Assert.IsNotEmpty(aString: chunks[index: 0].Error);
                Assert.That(actual: chunks[index: 0].Error, expression: Does.Not.StartWith(expected: "HTTP error"));
                queue.Dispose();
            }
            finally
            {
                Logging.Log.Instance = savedLog;
            }
        }

        private static async Task<List<LlmStreamChunk>> DrainAsync(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in stream) chunks.Add(item: chunk);

            return chunks;
        }

        [Test]
        public async Task MaxPending_UnstartedPersistenceFailure_DoesNotReplaceQueueFullException()
        {
            RecordingOrchestrator inner = new() { ThrowWhenRecordingUnstartedTurn = true };
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1, MaxPending = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");
            Task pending = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "pending" });

            Task overflow = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "overflow with broken history"
            });

            AiOrchestrationQueueFullException thrown =
                await CaptureExceptionAsync<AiOrchestrationQueueFullException>(() => overflow);
            Assert.AreEqual(expected: typeof(AiOrchestrationQueueFullException), actual: thrown.GetType(),
                message: "History persistence failure must not replace the admission-control outcome.");

            inner.Gates[index: 0].TrySetResult(result: null);
            await WaitUntilAsync(() => inner.Gates.Count == 2, message: "Pending task must start after blocker.");
            inner.Gates[index: 1].TrySetResult(result: null);
            await Task.WhenAll(blocker, pending);
        }

        [Test]
        public async Task Dispose_CompletesPendingTask_InsteadOfHangingForever()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Blocker should occupy the only concurrent slot.");

            Task pending = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "pending"
            });

            queue.Dispose();

            ObjectDisposedException caught = null;
            try
            {
                await pending;
            }
            catch (ObjectDisposedException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message:
                "A still-pending (never started) task must resolve instead of awaiting forever once disposed.");
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "pending");

            // Cleanup: the in-flight blocker is cancelled via Dispose()'s lifetime CTS.
            inner.Gates[index: 0].TrySetResult(result: null);
            try
            {
                await blocker;
            }
            catch (OperationCanceledException)
            {
                /* expected: Dispose() cancels in-flight work via the lifetime CTS */
            }
        }

        [Test]
        public async Task Dispose_CompletesPendingStream_WithTerminalChunk_InsteadOfHangingForever()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1,
                message: "Blocker should occupy the only concurrent slot.");

            IAsyncEnumerator<LlmStreamChunk> enumerator = queue.RunStreamingAsync(
                task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    SourceTag = "Chat",
                    Hint = "pending-stream"
                }).GetAsyncEnumerator();

            // An async-iterator's MoveNextAsync runs synchronously up to its first real suspension point.
            // Enqueue(work) is plain synchronous code, so by the time this call returns an incomplete
            // ValueTask (suspended inside the empty/not-yet-completed AsyncChunkQueue read), the streaming
            // request is deterministically already sitting in the pending list - no arbitrary delay needed.
            ValueTask<bool> moveNextTask = enumerator.MoveNextAsync();

            queue.Dispose();

            bool hasNext = await moveNextTask;
            Assert.IsTrue(condition: hasNext,
                message: "Dispose() must deliver a terminal chunk instead of completing the stream empty.");
            LlmStreamChunk chunk = enumerator.Current;
            Assert.IsTrue(condition: chunk.IsDone);
            Assert.IsNotEmpty(aString: chunk.Error);

            Assert.IsFalse(condition: await enumerator.MoveNextAsync(),
                message: "No further chunks after the terminal one.");
            await enumerator.DisposeAsync();
            AssertSingleUnstartedTurn(inner: inner, expectedRoleId: "Teacher", expectedHint: "pending-stream");

            inner.Gates[index: 0].TrySetResult(result: null);
            try
            {
                await blocker;
            }
            catch (OperationCanceledException)
            {
                /* expected: Dispose() cancels in-flight work via the lifetime CTS */
            }
        }

        [Test]
        public async Task Dispose_UnstartedPersistenceFailure_DoesNotReplacePendingObjectDisposedException()
        {
            RecordingOrchestrator inner = new() { ThrowWhenRecordingUnstartedTurn = true };
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            Task blocker = queue.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            await WaitUntilAsync(() => inner.Gates.Count == 1, message: "Blocker must occupy the queue slot.");
            Task pending = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "disposed with broken history"
            });

            queue.Dispose();

            ObjectDisposedException thrown = await CaptureExceptionAsync<ObjectDisposedException>(() => pending);
            Assert.AreEqual(expected: typeof(ObjectDisposedException), actual: thrown.GetType(),
                message: "History persistence failure must not replace queue disposal.");
            try
            {
                await blocker;
            }
            catch (OperationCanceledException)
            {
                /* expected: Dispose cancels active work */
            }
        }

        [Test]
        public void RunTaskAsync_AfterDispose_ThrowsObjectDisposedException()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            queue.Dispose();

            Assert.Throws<ObjectDisposedException>(() =>
                queue.RunTaskAsync(task: new AiTaskRequest { Hint = "after-dispose" }));
        }

        [Test]
        public async Task RunStreamingAsync_AfterDispose_ThrowsObjectDisposedException()
        {
            RecordingOrchestrator inner = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });
            queue.Dispose();

            ObjectDisposedException caught = null;
            try
            {
                await foreach (LlmStreamChunk _ in queue.RunStreamingAsync(
                                   task: new AiTaskRequest { Hint = "after-dispose" }))
                {
                }
            }
            catch (ObjectDisposedException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "RunStreamingAsync must throw ObjectDisposedException after Dispose().");
        }

        private static async Task<TException> CaptureExceptionAsync<TException>(Func<Task> action)
            where TException : Exception
        {
            try
            {
                await action();
            }
            catch (TException ex)
            {
                return ex;
            }

            Assert.Fail(message: $"Expected {typeof(TException).Name}, but the operation completed successfully.");
            return null;
        }
    }
}
