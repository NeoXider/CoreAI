#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Regression tests for correctness bugs in the orchestration/resilience layer: the queue pump
    /// deadlocking against a concurrent cancellation callback, a foreign-token cancellation being retried
    /// as a provider fault, a leaked circuit-breaker half-open probe slot, and the null-request asymmetry
    /// between the streaming and non-streaming orchestrator entry points.
    /// </summary>
    public sealed class OrchestrationResilienceEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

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

        private const int RaceRounds = 200;
        private const int RaceBatch = 32;

        [Test]
        public void QueuedOrchestrator_CancelRacingThePump_DoesNotDeadlock()
        {
            Task scenario = Task.Run(action: RunCancelPumpRace);

            Assert.IsTrue(
                condition: scenario.Wait(timeout: TimeSpan.FromSeconds(value: 30)),
                message: "QueuedAiOrchestrator deadlocked: the pump waited for a cancellation callback " +
                         "while holding the lock that callback needs.");

            scenario.GetAwaiter().GetResult();
        }

        [Test]
        public async Task RetryingStreamingDecorator_ForeignTokenCancellation_PropagatesWithoutRetry()
        {
            ForeignCancelStreamingClient inner = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);

            bool cancelled = false;
            try
            {
                await DrainAsync(client: sut);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(
                condition: cancelled,
                message: "A cancellation carried by a non-caller token must propagate, not become a retryable " +
                         "provider error.");
            Assert.AreEqual(expected: 1, actual: inner.StreamOpens,
                message: "A cancelled stream must never be re-opened.");
        }

        [Test]
        public async Task RetryingStreamingDecorator_PaymentRequired_FailsOnTheFirstAttemptWithoutWaiting()
        {
            ReplayableStreamingClient inner = new(
                failure: new LlmClientException(message: "HTTP error 402: out of credit",
                    errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402));
            List<int> scheduledBackoffs = new();
            RetryingStreamingLlmClientDecorator sut = new(
                inner: inner,
                maxRetryAttempts: 3,
                attempt =>
                {
                    scheduledBackoffs.Add(item: attempt);
                    return TimeSpan.FromSeconds(value: 5);
                });

            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(
                expected: 1, actual: inner.StreamOpens,
                message: "HTTP 402 answers every replay identically, so the stream must be opened exactly once.");
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
            CollectionAssert.IsEmpty(
                collection: scheduledBackoffs,
                message: "A permanent failure must not schedule any backoff wait - that wait is the delay the " +
                         "player actually sits through.");
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(
                expected: LlmErrorCode.PaymentRequired, actual: chunks[index: 0].ErrorCode,
                message:
                "The adapter's classification must survive the decorator instead of collapsing to ProviderError.");
            Assert.AreEqual(expected: 402, actual: chunks[index: 0].HttpStatus,
                message: "The HTTP status must reach the caller.");
            StringAssert.Contains(expected: "402", actual: chunks[index: 0].Error);
        }

        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: 503)]
        [TestCase(arg1: LlmErrorCode.RateLimited, arg2: 429)]
        [TestCase(arg1: LlmErrorCode.Timeout, arg2: 408)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: 0)]
        public async Task RetryingStreamingDecorator_TransientFailure_KeepsRetryingAndRecovers(
            LlmErrorCode code, int httpStatus)
        {
            ReplayableStreamingClient inner = new(
                failure: new LlmClientException(message: "transient backend fault", errorCode: code,
                    httpStatus: httpStatus == 0 ? null : httpStatus),
                failingOpens: 2);
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, _ => TimeSpan.Zero);

            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(
                expected: 3, actual: inner.StreamOpens,
                message: $"{code} is transient: tightening the permanent-failure rule must not cost it its retries.");
            Assert.AreEqual(expected: 2, actual: sut.RetryCount);
            Assert.IsTrue(condition: chunks.Exists(c => c.Text == "recovered"));
        }

        [Test]
        public async Task RetryingStreamingDecorator_PaymentRequiredErrorChunk_IsForwardedWithoutRetry()
        {
            TerminalErrorChunkClient inner = new(terminal: new LlmStreamChunk
            {
                IsDone = true,
                Error = "HTTP error 402: out of credit",
                ErrorCode = LlmErrorCode.PaymentRequired,
                HttpStatus = 402
            });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, _ => TimeSpan.Zero);

            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(expected: 1, actual: inner.StreamOpens,
                message: "A permanent error chunk must not re-open the stream.");
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: 402, actual: chunks[index: 0].HttpStatus);
        }

        [Test]
        public async Task CircuitBreaker_HalfOpenProbeThrowingSynchronously_ReleasesTheProbeSlot()
        {
            ProbeStreamingClient inner = new();
            long nowMs = 0;
            CircuitBreakerLlmClientDecorator sut = new(inner: inner, failureThreshold: 1, openDurationMs: 10,
                () => nowMs);

            inner.Mode = ProbeMode.TransientError;
            await DrainAsync(client: sut);
            Assert.AreEqual(expected: "Open", actual: sut.StateName);

            nowMs = 100;
            inner.Mode = ProbeMode.ThrowBeforeEnumerating;
            try
            {
                await DrainAsync(client: sut);
                Assert.Fail(message: "The half-open probe was expected to throw.");
            }
            catch (InvalidOperationException)
            {
            }

            inner.Mode = ProbeMode.Success;
            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(
                expected: "Closed", actual: sut.StateName,
                message: "The failed probe leaked its slot, so the breaker rejects every later call forever.");
            Assert.IsTrue(condition: chunks.Exists(c => c.Text == "ok"));
        }

        [Test]
        public async Task AiOrchestrator_RunTaskAsync_NullTask_MatchesStreamingTwin()
        {
            AiOrchestrator sut = new(
                authority: new SoloAuthorityHost(), llm: null, commandSink: null, telemetry: null, promptComposer: null,
                memoryStore: null, memoryPolicy: null, structuredPolicy: null, metrics: null,
                settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "orchestration-resilience-test"));

            string result = await sut.RunTaskAsync(task: null);
            Assert.IsNull(anObject: result);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in sut.RunStreamingAsync(task: null)) chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
        }

        private static void RunCancelPumpRace()
        {
            using QueuedAiOrchestrator queue = new(
                inner: new ImmediateOrchestrator(),
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2, MaxPending = 512 });

            for (int round = 0; round < RaceRounds; round++)
            {
                List<Task> started = new(capacity: RaceBatch);
                List<CancellationTokenSource> sources = new(capacity: RaceBatch);

                for (int i = 0; i < RaceBatch; i++)
                {
                    CancellationTokenSource cts = new();
                    sources.Add(item: cts);

                    // The cancellation callback races the pump that is starting this very work item.
                    Task canceller = Task.Run(() => cts.Cancel());
                    started.Add(item: canceller);
                    started.Add(item: Swallow(task: queue.RunTaskAsync(task: new AiTaskRequest(),
                        cancellationToken: cts.Token)));
                }

                Task.WaitAll(tasks: started.ToArray(), timeout: TimeSpan.FromSeconds(value: 20));

                foreach (CancellationTokenSource cts in sources) cts.Dispose();
            }
        }

        private static async Task Swallow(Task<string> task)
        {
            try
            {
                await task.ConfigureAwait(continueOnCapturedContext: false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
        }

        private static async Task<List<LlmStreamChunk>> DrainAsync(ILlmClient client)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest()))
                chunks.Add(item: chunk);

            return chunks;
        }

        private sealed class ImmediateOrchestrator : IAiOrchestrationService
        {
            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: "done");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new LlmStreamChunk { IsDone = true, Text = "done" };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class ForeignCancelStreamingClient : ILlmClient
        {
            public int StreamOpens;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                await Task.Yield();

                // Stands in for the timeout decorator's linked CTS / a per-read idle timer: cancellation
                // carried by a token the caller never sees.
                using (CancellationTokenSource foreign = new())
                {
                    foreign.Cancel();
                    foreign.Token.ThrowIfCancellationRequested();
                }

                yield return new LlmStreamChunk { IsDone = true, Text = "never reached" };
            }
        }

        /// <summary>
        /// Throws the supplied transport failure on its first <paramref name="failingOpens" /> stream
        /// opens, then streams a normal answer. <see cref="StreamOpens" /> is the observable retry count.
        /// </summary>
        private sealed class ReplayableStreamingClient : ILlmClient
        {
            private readonly Exception _failure;
            private readonly int _failingOpens;

            public ReplayableStreamingClient(Exception failure, int failingOpens = int.MaxValue)
            {
                _failure = failure;
                _failingOpens = failingOpens;
            }

            public int StreamOpens { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                bool shouldFail = StreamOpens <= _failingOpens;
                await Task.Yield();
                if (shouldFail) throw _failure;

                yield return new LlmStreamChunk { Text = "recovered" };
                yield return new LlmStreamChunk { IsDone = true, Text = "" };
            }
        }

        private sealed class TerminalErrorChunkClient : ILlmClient
        {
            private readonly LlmStreamChunk _terminal;

            public TerminalErrorChunkClient(LlmStreamChunk terminal)
            {
                _terminal = terminal;
            }

            public int StreamOpens { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = _terminal.Error });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                await Task.Yield();
                yield return _terminal;
            }
        }

        private enum ProbeMode
        {
            Success,
            TransientError,
            ThrowBeforeEnumerating
        }

        private sealed class ProbeStreamingClient : ILlmClient
        {
            public ProbeMode Mode = ProbeMode.Success;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                if (Mode == ProbeMode.ThrowBeforeEnumerating)
                    throw new InvalidOperationException(message: "connection refused");

                return Iterate(mode: Mode);
            }

            private static async IAsyncEnumerable<LlmStreamChunk> Iterate(ProbeMode mode)
            {
                await Task.Yield();
                if (mode == ProbeMode.TransientError)
                {
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = "backend exploded",
                        ErrorCode = LlmErrorCode.ProviderError
                    };
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "ok" };
                yield return new LlmStreamChunk { IsDone = true, Text = "" };
            }
        }
    }
}
#endif
