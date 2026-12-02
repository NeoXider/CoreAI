using System;
using System.Collections.Generic;
using System.IO;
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
    /// <summary>
    /// Tests the orchestrator streaming path, including the interface default fallback
    /// and transparent chunk forwarding through <see cref="QueuedAiOrchestrator"/>.
    /// </summary>
    public sealed class AiOrchestratorStreamingEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        [Test]
        public async Task CancelDuringLoopSummary_RecordsTheCompletedBatchInHistory()
        {
            using CancellationTokenSource stop = new();
            InMemoryAgentMemoryStore memory = new();
            AiOrchestrator core = CreateFinalityOrchestrator(
                provider: new CompactionStopClient(stop: stop), memory: memory,
                sink: new FinalitySink(), traces: new InMemoryAgentTurnTraceSink());

            await CollectAsync(source: core.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", Hint = "Modify the preview." },
                cancellationToken: stop.Token));

            ChatMessage[] history = memory.GetChatHistory(roleId: "Teacher");
            Assert.AreEqual(expected: "Modify the preview.", actual: history[0].Content);
            Assert.AreEqual(expected: 2, actual: history.Length);
            StringAssert.Contains(expected: "update_preview", actual: history[1].Content);
            StringAssert.Contains(expected: "status=cancelled", actual: history[1].Content);
        }

        private sealed class CompactionStopClient : ILlmClient
        {
            private readonly CancellationTokenSource _stop;

            public CompactionStopClient(CancellationTokenSource stop)
            {
                _stop = stop;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk
                {
                    ExecutedToolCalls = new[]
                    {
                        new LlmToolCallTrace(name: "update_preview", success: true, durationMs: 1, source: "native")
                    }
                };

                await Task.Yield();
                _stop.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TerminalFinality_StopAtDoneAlreadyHasHistoryPublicationAndTrace(bool queued)
        {
            FinalityClient provider = new();
            InMemoryAgentMemoryStore memory = new();
            FinalitySink sink = new();
            InMemoryAgentTurnTraceSink traces = new();
            AiOrchestrator core =
                CreateFinalityOrchestrator(provider: provider, memory: memory, sink: sink, traces: traces);
            using QueuedAiOrchestrator queue =
                queued ? new QueuedAiOrchestrator(inner: core, options: new AiOrchestrationQueueOptions()) : null;
            IAiOrchestrationService service = queued ? (IAiOrchestrationService)queue : core;
            string text = "";
            int terminals = 0;
            await foreach (LlmStreamChunk chunk in service.RunStreamingAsync(task: new AiTaskRequest
                               { RoleId = "Teacher", Hint = "question" }))
            {
                text += chunk.Text;
                if (!chunk.IsDone) continue;
                terminals++;
                Assert.IsTrue(condition: provider.Disposed, message: "Provider cleanup must precede public finality.");
                Assert.AreEqual(expected: 2, actual: memory.GetChatHistory(roleId: "Teacher").Length,
                    message: "Both history records must exist before IsDone.");
                Assert.AreEqual(expected: 1, actual: sink.Publications);
                Assert.AreEqual(expected: 1, actual: traces.Snapshot().Length);
                Assert.AreEqual(expected: AgentTurnStatus.Completed, actual: traces.Snapshot()[0].Status);
                Assert.AreEqual(expected: 37, actual: chunk.TotalTokens);
                Assert.AreEqual(expected: "finality-model", actual: chunk.Model);
                break;
            }

            Assert.AreEqual(expected: 1, actual: terminals);
            Assert.AreEqual(expected: "hello world", actual: text,
                message: "Text carried by the provider terminal must be delivered exactly once.");
        }

        [Test]
        public async Task TaskResult_CallerStopDuringStreamTeardown_IsReportedAsCancelled()
        {
            using CancellationTokenSource caller = new();
            StopOnDisposeClient provider = new(caller: caller);
            AiOrchestrator core = CreateFinalityOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                sink: new FinalitySink(), traces: new InMemoryAgentTurnTraceSink());

            LlmCompletionResult result = null;
            bool threwCancellation = false;
            try
            {
                result = await core.RunTaskResultAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "q" },
                    cancellationToken: caller.Token);
            }
            catch (OperationCanceledException)
            {
                threwCancellation = true;
            }

            Assert.IsTrue(condition: provider.Disposed);
            Assert.IsTrue(condition: threwCancellation || result?.ErrorCode == LlmErrorCode.Cancelled,
                message: "A stop that arrives while the stream is torn down is a cancellation, not a completed turn; " +
                         "got " + (result == null ? "null" : result.Ok + "/" + result.ErrorCode));
        }

        private sealed class StopOnDisposeClient : ILlmClient
        {
            private readonly CancellationTokenSource _caller;
            public bool Disposed;

            public StopOnDisposeClient(CancellationTokenSource caller)
            {
                _caller = caller;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "hello" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                try
                {
                    yield return new LlmStreamChunk { Text = "hello", IsDone = true, Model = "stop-model" };
                }
                finally
                {
                    Disposed = true;
                    _caller.Cancel();
                    throw new OperationCanceledException(token: _caller.Token);
                }
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TerminalFinality_InvalidStructuredReplyHasExactlyOneFailure(bool queued)
        {
            FinalityClient provider = new();
            FinalitySink sink = new();
            InMemoryAgentTurnTraceSink traces = new();
            AiOrchestrator core = CreateFinalityOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                sink: sink, traces: traces,
                policy: new FinalityRejectPolicy());
            using QueuedAiOrchestrator queue =
                queued ? new QueuedAiOrchestrator(inner: core, options: new AiOrchestrationQueueOptions()) : null;
            IAiOrchestrationService service = queued ? (IAiOrchestrationService)queue : core;
            List<LlmStreamChunk> chunks =
                await CollectAsync(
                    source: service.RunStreamingAsync(task: new AiTaskRequest
                        { RoleId = "Teacher", Hint = "question" }));
            List<LlmStreamChunk> terminals = chunks.FindAll(chunk => chunk.IsDone);
            Assert.AreEqual(expected: 1, actual: terminals.Count,
                message: "Validation may not follow a successful public terminal.");
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: terminals[index: 0].ErrorCode);
            Assert.AreEqual(expected: 37, actual: terminals[index: 0].TotalTokens);
            Assert.AreEqual(expected: 0, actual: sink.Publications);
            Assert.AreEqual(expected: 1, actual: traces.Snapshot().Length);
            Assert.AreEqual(expected: AgentTurnStatus.Failed, actual: traces.Snapshot()[0].Status);
        }

        [TestCase(arg1: "Teacher", arg2: "exact")]
        [TestCase(arg1: "TeacherAssistant", arg2: "prefix")]
        [TestCase(arg1: "Other", arg2: "fallback")]
        public void RouteResolver_WhitespacePatternsRetainSpecificity(string roleId, string expected)
        {
            LlmRouteResolver resolver = new(table: new LlmRouteTable
            {
                Profiles = new[]
                {
                    new LlmRouteProfile { ProfileId = "fallback" }, new LlmRouteProfile { ProfileId = "prefix" },
                    new LlmRouteProfile { ProfileId = "exact" }
                },
                Rules = new[]
                {
                    new LlmRouteRule { RolePattern = " * ", ProfileId = "fallback" },
                    new LlmRouteRule { RolePattern = " Teacher* ", ProfileId = "prefix" },
                    new LlmRouteRule { RolePattern = " Teacher ", ProfileId = "exact" }
                }
            });
            Assert.AreEqual(expected: expected, actual: resolver.Resolve(roleId: roleId).Profile.ProfileId);
        }

        private static AiOrchestrator CreateFinalityOrchestrator(
            ILlmClient provider, IAgentMemoryStore memory, FinalitySink sink,
            InMemoryAgentTurnTraceSink traces, IRoleStructuredResponsePolicy policy = null)
        {
            AgentMemoryPolicy memoryPolicy = new();
            memoryPolicy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 4096, persist: false);
            return new AiOrchestrator(authority: new FinalityAuthority(), llm: provider, commandSink: sink,
                telemetry: new FinalityTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                    userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null),
                memoryStore: memory, memoryPolicy: memoryPolicy, structuredPolicy: policy, metrics: null,
                settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "finality-test"), traceSink: traces);
        }

        private sealed class FinalityAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class FinalitySink : IAiGameCommandSink
        {
            public int Publications;

            public void Publish(ApplyAiGameCommand command)
            {
                Publications++;
            }
        }

        private sealed class FinalityTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class FinalityRejectPolicy : IRoleStructuredResponsePolicy
        {
            public bool ShouldValidate(string roleId)
            {
                return true;
            }

            public bool TryValidate(string roleId, string rawContent, out string failureReason)
            {
                failureReason = "invalid structure";
                return false;
            }
        }

        private sealed class FinalityClient : ILlmClient
        {
            public bool Disposed;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "hello world" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                try
                {
                    yield return new LlmStreamChunk { Text = "hello " };
                    yield return new LlmStreamChunk
                        { Text = "world", IsDone = true, TotalTokens = 37, Model = "finality-model" };
                }
                finally
                {
                    Disposed = true;
                }
            }
        }

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread. Under
        /// Unity's SynchronizationContext that task's continuation is posted back to the very thread
        /// the wait is blocking, and the whole EditMode run hangs with no results file.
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
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryPreflight_StreamingWaitsForConfirmationBeforeProviderAndEviction(bool failConfirmation)
        {
            AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario scenario = new();
            scenario.Summary.SaveGate =
                new TaskCompletionSource<bool>(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            scenario.Summary.FailSave = failConfirmation;
            Task<List<LlmStreamChunk>> turn =
                CollectAsync(source: scenario.Orchestrator.RunStreamingAsync(task: scenario.Request));
            try
            {
                await AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario.AwaitEntered(signal: scenario.Summary
                    .SaveEntered.Task);
                Assert.IsFalse(condition: turn.IsCompleted);
                scenario.AssertPreparationInFlight();
            }
            finally
            {
                scenario.Summary.SaveGate.TrySetResult(result: true);
            }

            if (failConfirmation)
            {
                Assert.That(
                    actual: await AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario.CaptureFailure(
                        operation: turn),
                    expression: Is.TypeOf<IOException>());
                scenario.AssertUndispatchedTurnKeptUserIntent();
                Assert.AreEqual(expected: "", actual: scenario.Summary.Stored,
                    message: "An unconfirmed write must leave no half-written summary behind.");
                scenario.Summary.FailSave = false;
                await CollectAsync(source: scenario.Orchestrator.RunStreamingAsync(task: scenario.Request));
                scenario.AssertRetryAfterUndispatchedTurnPublished();
                return;
            }

            await turn;
            scenario.AssertPublishedOnce();
        }

        [Test]
        public async Task SummaryPreflight_StreamingFailedLoadStopsDispatchAndCanRetry()
        {
            AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario scenario = new();
            scenario.Summary.FailLoad = true;
            Assert.That(actual: await AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario.CaptureFailure(
                    operation: CollectAsync(source: scenario.Orchestrator.RunStreamingAsync(task: scenario.Request))),
                expression: Is.TypeOf<IOException>());
            scenario.AssertUndispatchedTurnKeptUserIntent();
            scenario.Summary.FailLoad = false;
            await CollectAsync(source: scenario.Orchestrator.RunStreamingAsync(task: scenario.Request));
            scenario.AssertRetryAfterUndispatchedTurnPublished();
        }

        [Test]
        public async Task SummaryPreflight_StreamingCancellationDuringLoadStillRecordsUserIntent()
        {
            AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario scenario = new();
            scenario.Summary.LoadGate =
                new TaskCompletionSource<bool>(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancellation = new();
            Task<List<LlmStreamChunk>> turn =
                CollectAsync(source: scenario.Orchestrator.RunStreamingAsync(task: scenario.Request,
                    cancellationToken: cancellation.Token));
            await AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario.AwaitEntered(signal: scenario.Summary
                .LoadEntered
                .Task);
            cancellation.Cancel();
            Assert.That(
                actual: await AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario.CaptureFailure(
                    operation: turn),
                expression: Is.InstanceOf<OperationCanceledException>());
            scenario.AssertUndispatchedTurnKeptUserIntent();
        }

        [Test]
        public async Task SummaryPreflight_StreamingProviderFailureAfterConfirmationRetainsUserIntentOnce()
        {
            AiOrchestratorRefactorEditModeTests.SummaryPreflightScenario scenario = new();
            scenario.Provider.Fail = true;
            await CollectAsync(source: scenario.Orchestrator.RunStreamingAsync(task: scenario.Request));
            Assert.AreEqual(expected: 1, actual: scenario.Provider.Calls);
            Assert.AreEqual(expected: 0, actual: scenario.Publications);
            Assert.AreEqual(expected: 1, actual: scenario.Memory.Appends.Count);
            Assert.AreEqual(expected: scenario.Request.Hint, actual: scenario.Memory.Appends[index: 0].Content);
            StringAssert.Contains(expected: scenario.Memory.Original[0].Content, actual: scenario.Summary.Stored);
        }

        /// <summary>
        /// Orchestrator stub that implements only <see cref="IAiOrchestrationService.RunTaskAsync"/>
        /// and relies on the interface default <c>RunStreamingAsync</c> implementation.
        /// Used to verify that the fallback emits text and completion chunks correctly.
        /// </summary>
        private sealed class FallbackOnlyOrchestrator : IAiOrchestrationService
        {
            private readonly string _result;

            public FallbackOnlyOrchestrator(string result)
            {
                _result = result;
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: _result);
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        /// <summary>
        /// Orchestrator stub with an explicit streaming implementation that emits configured delta chunks.
        /// Used to verify that <see cref="QueuedAiOrchestrator"/> forwards queued chunks without buffering.
        /// </summary>
        private sealed class StreamingOrchestrator : IAiOrchestrationService
        {
            private readonly string[] _parts;
            public int StreamCalls { get; private set; }
            public int RunTaskCalls { get; private set; }

            public StreamingOrchestrator(params string[] parts)
            {
                _parts = parts;
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                RunTaskCalls++;
                return Task.FromResult(result: string.Concat(values: _parts));
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCalls++;
                foreach (string part in _parts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new LlmStreamChunk { Text = part };
                    await Task.Yield();
                }

                yield return new LlmStreamChunk { IsDone = true, Text = string.Empty };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class MixedQueueOrchestrator : IAiOrchestrationService
        {
            private readonly object _lock = new();
            public List<string> ExecutionLog { get; } = new();
            public List<TaskCompletionSource<string>> Gates { get; } = new();

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<string> gate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    ExecutionLog.Add(item: "task:" + (task?.Hint ?? ""));
                    Gates.Add(item: gate);
                }

                using CancellationTokenRegistration reg = cancellationToken.Register(() => gate.TrySetCanceled());
                return await gate.Task;
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<string> gate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    ExecutionLog.Add(item: "stream:" + (task?.Hint ?? ""));
                    Gates.Add(item: gate);
                }

                yield return new LlmStreamChunk { Text = "stream-start" };
                using CancellationTokenRegistration reg = cancellationToken.Register(() => gate.TrySetCanceled());
                await gate.Task;
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        [Test]
        public async Task DefaultFallback_EmitsSingleTextChunkThenDone()
        {
            IAiOrchestrationService svc = new FallbackOnlyOrchestrator(result: "full result");

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in svc.RunStreamingAsync(task: new AiTaskRequest()))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 2, actual: chunks.Count, message: "default fallback -> 1 text + 1 terminal");
            Assert.AreEqual(expected: "full result", actual: chunks[index: 0].Text);
            Assert.IsFalse(condition: chunks[index: 0].IsDone);
            Assert.IsTrue(condition: chunks[index: 1].IsDone);
        }

        [Test]
        public async Task DefaultFallback_EmptyResult_EmitsErrorChunk()
        {
            IAiOrchestrationService svc = new FallbackOnlyOrchestrator(result: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in svc.RunStreamingAsync(task: new AiTaskRequest()))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: "empty result", actual: chunks[index: 0].Error);
        }

        [Test]
        public async Task QueuedAiOrchestrator_Streaming_DelegatesRealChunks()
        {
            // If QueuedAiOrchestrator did not override RunStreamingAsync, the default fallback
            // would glue the whole answer into 1 chunk through RunTaskAsync. This test pins the contract.
            StreamingOrchestrator inner = new("Hel", "lo,", " wo", "rld!");
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in queued.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Tester", Hint = "go" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: inner.StreamCalls,
                message: "streaming must be called, not the sync path");
            Assert.AreEqual(expected: 0, actual: inner.RunTaskCalls, message: "RunTaskAsync must not be called");

            // 4 text chunks + 1 terminal
            Assert.AreEqual(expected: 5, actual: chunks.Count);
            Assert.AreEqual(expected: "Hel", actual: chunks[index: 0].Text);
            Assert.AreEqual(expected: "lo,", actual: chunks[index: 1].Text);
            Assert.AreEqual(expected: " wo", actual: chunks[index: 2].Text);
            Assert.AreEqual(expected: "rld!", actual: chunks[index: 3].Text);
            Assert.IsTrue(condition: chunks[index: 4].IsDone);
        }

        private static async Task AssertEventually(
            Func<bool> condition,
            string message,
            int timeoutMs = 5000,
            int pollMs = 20)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(value: timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;

                await Task.Delay(millisecondsDelay: pollMs);
            }

            Assert.IsTrue(condition: condition(), message: message);
        }

        [Test]
        public async Task QueuedAiOrchestrator_Streaming_RespectsMaxConcurrent()
        {
            // Two streams in parallel with MaxConcurrent=1: second stream must wait until first finishes.
            StreamingOrchestrator inner = new("a", "b", "c");
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task<List<LlmStreamChunk>> stream1 = CollectAsync(source: queued.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "T1", Hint = "first" }));
            Task<List<LlmStreamChunk>> stream2 = CollectAsync(source: queued.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "T2", Hint = "second" }));

            await Task.WhenAll(stream1, stream2);

            Assert.AreEqual(expected: 4, actual: stream1.Result.Count, message: "stream1: 3 text chunks + 1 terminal");
            Assert.AreEqual(expected: 4, actual: stream2.Result.Count, message: "stream2: 3 text chunks + 1 terminal");
            Assert.AreEqual(expected: 2, actual: inner.StreamCalls, message: "both streams ran");
        }

        [Test]
        public async Task QueuedAiOrchestrator_StreamingAndTask_UseSharedPriorityQueue()
        {
            MixedQueueOrchestrator inner = new();
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queued.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker", Priority = 0 });
            Task lowTask = queued.RunTaskAsync(task: new AiTaskRequest { Hint = "low-task", Priority = 1 });
            Task<List<LlmStreamChunk>> highStream = CollectAsync(source: queued.RunStreamingAsync(
                task: new AiTaskRequest { Hint = "high-stream", Priority = 10 }));

            await AssertEventually(
                () => inner.ExecutionLog.Count == 1 && inner.ExecutionLog[index: 0] == "task:blocker",
                message: "Only the blocking task should run while MaxConcurrent slots are full.");

            inner.Gates[index: 0].TrySetResult(result: null);

            await AssertEventually(
                () => inner.ExecutionLog.Count >= 2 && inner.ExecutionLog[index: 1] == "stream:high-stream",
                message: "A higher-priority stream should run before a lower-priority non-stream task.");

            inner.Gates[index: 1].TrySetResult(result: null);
            await highStream;

            await AssertEventually(
                () => inner.ExecutionLog.Count >= 3 && inner.ExecutionLog[index: 2] == "task:low-task",
                message: "Lower-priority task should run after the high-priority stream.");

            inner.Gates[index: 2].TrySetResult(result: null);
            await Task.WhenAll(blocker, lowTask);
        }

        [Test]
        public async Task QueuedAiOrchestrator_StreamingCancellationScope_PendingLatestWins()
        {
            MixedQueueOrchestrator inner = new();
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queued.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            Task<List<LlmStreamChunk>> oldStream = CollectAsync(source: queued.RunStreamingAsync(
                task: new AiTaskRequest { Hint = "old-stream", CancellationScope = "npc" }));
            Task<List<LlmStreamChunk>> latestStream = CollectAsync(source: queued.RunStreamingAsync(
                task: new AiTaskRequest { Hint = "latest-stream", CancellationScope = "npc" }));

            await AssertEventually(
                () => oldStream.IsCompleted,
                message: "Older pending stream should complete immediately when superseded.");

            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count, message: "Only blocker should be active.");
            AssertHasCancelledTerminal(chunks: oldStream.Result);

            inner.Gates[index: 0].TrySetResult(result: null);

            await AssertEventually(
                () => inner.ExecutionLog.Count >= 2 && inner.ExecutionLog[index: 1] == "stream:latest-stream",
                message: "After blocker, the latest stream in the same CancellationScope should run.");

            inner.Gates[index: 1].TrySetResult(result: null);
            await latestStream;
            await blocker;
        }

        [Test]
        public async Task QueuedAiOrchestrator_StreamingCancelTasks_CancelsPendingStream()
        {
            MixedQueueOrchestrator inner = new();
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            Task blocker = queued.RunTaskAsync(task: new AiTaskRequest { Hint = "blocker" });
            Task<List<LlmStreamChunk>> pendingStream = CollectAsync(source: queued.RunStreamingAsync(
                task: new AiTaskRequest { Hint = "pending-stream", CancellationScope = "npc" }));

            await AssertEventually(
                () => inner.ExecutionLog.Count == 1,
                message: "Blocker must be running before we cancel the pending stream.");

            queued.CancelTasks(cancellationScope: "npc");
            await AssertEventually(
                () => pendingStream.IsCompleted,
                message: "Pending stream should complete when its scope is cancelled.");

            AssertHasCancelledTerminal(chunks: pendingStream.Result);
            Assert.AreEqual(expected: 1, actual: inner.ExecutionLog.Count,
                message: "Cancelled pending stream must not start later.");

            inner.Gates[index: 0].TrySetResult(result: null);
            await blocker;
        }

        [Test]
        public async Task QueuedAiOrchestrator_Streaming_ExternalCancellation_EmitsCancelledTerminal()
        {
            // A user cancellation (the cancellationToken parameter) during a stream
            // must lead to a terminal chunk with Error="cancelled", not to an
            // unhandled OperationCanceledException in the reader.
            SlowStreamingOrchestrator inner = new();
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });

            using CancellationTokenSource cts = new();
            List<LlmStreamChunk> collected = new();

            // Cancel after 80 ms, when the stream has already started emitting chunks.
            _ = Task.Run(async () =>
            {
                await Task.Delay(millisecondsDelay: 80);
                cts.Cancel();
            });

            await foreach (LlmStreamChunk chunk in queued.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "T", Hint = "first" }, cancellationToken: cts.Token))
            {
                collected.Add(item: chunk);
                if (chunk.IsDone) break;
            }

            // There must be at least one terminal chunk with Error="cancelled".
            bool gotCancelled = false;
            foreach (LlmStreamChunk chunk in collected)
                if (chunk.IsDone && chunk.Error == "cancelled")
                {
                    gotCancelled = true;
                    break;
                }

            Assert.IsTrue(condition: gotCancelled,
                message: $"QueuedAiOrchestrator must emit a terminal chunk with Error=\"cancelled\" on cancellation. " +
                         $"Chunks received: {collected.Count}");
        }

        private static void AssertHasCancelledTerminal(IReadOnlyList<LlmStreamChunk> chunks)
        {
            bool gotCancelled = false;
            foreach (LlmStreamChunk chunk in chunks)
                if (chunk.IsDone && chunk.Error == "cancelled")
                {
                    gotCancelled = true;
                    break;
                }

            Assert.IsTrue(condition: gotCancelled,
                message: "Expected a terminal stream chunk with Error=\"cancelled\".");
        }

        private static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> source)
        {
            List<T> list = new();
            await foreach (T item in source) list.Add(item: item);

            return list;
        }

        /// <summary>
        /// Emits the first chunk immediately, then waits for either cancellation or its own gate.
        /// </summary>
        private sealed class SlowStreamingOrchestrator : IAiOrchestrationService
        {
            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: "sync");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk { Text = "first-chunk" };

                // Simulate a long generation while still reacting to cancellation.
                try
                {
                    await Task.Delay(millisecondsDelay: 10000, cancellationToken: cancellationToken);
                }
                catch (TaskCanceledException)
                {
                    throw new OperationCanceledException(token: cancellationToken);
                }

                yield return new LlmStreamChunk { IsDone = true, Text = string.Empty };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }
    }
}
