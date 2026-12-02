#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CircuitBreakerLlmClientDecorator"/>: trip-open on consecutive
    /// transient failures, short-circuit while open, half-open probe recovery and re-open, and the rule
    /// that caller-caused failures never trip the breaker. Time is a manual clock so tests are deterministic.
    /// </summary>
    public sealed class CircuitBreakerLlmClientDecoratorEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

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
        }

        [Test]
        public async Task CallerCancelledResult_ReleasesProbeWithoutClaimingBackendRecovery()
        {
            GatedLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);
            Task<LlmCompletionResult> trip = breaker.CompleteAsync(request: Req());
            inner.Pending.Dequeue().SetResult(result: Fail(code: LlmErrorCode.Timeout));
            await trip;
            clock.Advance(ms: 1000);
            using CancellationTokenSource caller = new();
            Task<LlmCompletionResult> probe = breaker.CompleteAsync(request: Req(), cancellationToken: caller.Token);
            caller.Cancel();
            inner.Pending.Dequeue().SetResult(result: Fail(code: LlmErrorCode.Cancelled));
            await probe;
            Assert.AreEqual(expected: "HalfOpen", actual: breaker.StateName);
            Task<LlmCompletionResult> retry = breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: 3, actual: inner.CallCount);
            inner.Pending.Dequeue().SetResult(result: Success());
            await retry;
        }

        [Test]
        public async Task CallerCancelledStreamResult_ReleasesProbeWithoutClaimingBackendRecovery()
        {
            ProgrammableLlmClient inner = new();
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Cancelled) });
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);
            await breaker.CompleteAsync(request: Req());
            clock.Advance(ms: 1000);
            using CancellationTokenSource caller = new();
            IAsyncEnumerator<LlmStreamChunk> iterator =
                breaker.CompleteStreamingAsync(request: Req(), cancellationToken: caller.Token).GetAsyncEnumerator();
            Assert.IsTrue(condition: await iterator.MoveNextAsync());
            caller.Cancel();
            await iterator.DisposeAsync();
            Assert.AreEqual(expected: "HalfOpen", actual: breaker.StateName);
            Assert.IsTrue(condition: (await breaker.CompleteAsync(request: Req())).Ok);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LibraryTimeout_IsBackendFailureEvenThoughItInheritsCancellation(bool streaming)
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);
            if (streaming)
            {
                inner.NextStreamExceptions.Enqueue(item: new LlmOperationTimeoutException());
                List<LlmStreamChunk> chunks = await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));
                Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks[index: 0].ErrorCode);
            }
            else
            {
                inner.NextExceptions.Enqueue(item: new LlmOperationTimeoutException());
                await CaptureExceptionAsync<LlmOperationTimeoutException>(() => breaker.CompleteAsync(request: Req()));
            }

            Assert.AreEqual(expected: "Open", actual: breaker.StateName);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: (await breaker.CompleteAsync(request: Req())).ErrorCode);
        }

        [TestCase(arg1: LlmErrorCode.Timeout, arg2: true)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: true)]
        [TestCase(arg1: LlmErrorCode.Timeout, arg2: false)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: false)]
        public async Task Streaming_TerminalFailureChunk_IsAVerdictOnlyWhileTheCallerListens(LlmErrorCode code,
            bool cancel)
        {
            ProgrammableLlmClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { new LlmStreamChunk { Text = "partial" }, ErrChunk(code: code) });
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                () => 0);
            using CancellationTokenSource caller = new();

            await foreach (LlmStreamChunk chunk in breaker.CompleteStreamingAsync(request: Req(),
                               cancellationToken: caller.Token))
                if (cancel && !string.IsNullOrEmpty(value: chunk.Text))
                    caller.Cancel();

            Assert.AreEqual(expected: cancel ? "Closed" : "Open", actual: breaker.StateName,
                message: cancel
                    ? "A failure chunk that arrived after the caller cancelled is the cancellation, not a backend verdict."
                    : "The same chunk with the caller still listening is a transient failure.");
        }

        [TestCase(arg1: true, arg2: true)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: false)]
        public async Task ThrownFault_IsAVerdictOnlyWhileTheCallerListens(bool typed, bool cancel)
        {
            GatedLlmClient inner = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                () => 0);
            using CancellationTokenSource caller = new();
            Exception fault = typed
                ? new LlmClientException(message: "503", errorCode: LlmErrorCode.BackendUnavailable, httpStatus: 503)
                : new InvalidOperationException(message: "socket disposed");

            Task<LlmCompletionResult> call = breaker.CompleteAsync(request: Req(), cancellationToken: caller.Token);
            if (cancel) caller.Cancel();

            inner.Pending.Dequeue().SetException(exception: fault);
            Exception thrown = await CaptureExceptionAsync<Exception>(() => call);

            Assert.AreSame(expected: fault, actual: thrown,
                message: "The breaker rethrows the fault unchanged either way.");
            Assert.AreEqual(expected: cancel ? "Closed" : "Open", actual: breaker.StateName,
                message: cancel
                    ? "A fault thrown after the caller cancelled is the cancellation, not a backend verdict."
                    : "The same fault with the caller still listening is a transient failure.");
        }

        [TestCase(arg1: true, arg2: true)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: false)]
        public async Task Streaming_ThrownFault_IsAVerdictOnlyWhileTheCallerListens(bool typed, bool cancel)
        {
            Exception fault = typed
                ? new LlmClientException(message: "503", errorCode: LlmErrorCode.BackendUnavailable, httpStatus: 503)
                : new InvalidOperationException(message: "socket disposed");
            CircuitBreakerLlmClientDecorator breaker = new(inner: new ChunkThenThrowLlmClient(fault: fault),
                failureThreshold: 1, openDurationMs: 1000, () => 0);
            using CancellationTokenSource caller = new();
            List<LlmStreamChunk> chunks = new();
            Exception thrown = null;

            try
            {
                await foreach (LlmStreamChunk chunk in breaker.CompleteStreamingAsync(request: Req(),
                                   cancellationToken: caller.Token))
                {
                    chunks.Add(item: chunk);
                    if (cancel) caller.Cancel();
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            if (cancel)
            {
                Assert.AreSame(expected: fault, actual: thrown,
                    message:
                    "After the caller cancelled the fault propagates unchanged - it is the cancellation, not a chunk to classify.");
                Assert.AreEqual(expected: "Closed", actual: breaker.StateName);
            }
            else
            {
                Assert.IsNull(anObject: thrown);
                Assert.AreEqual(expected: typed ? LlmErrorCode.BackendUnavailable : LlmErrorCode.ProviderError,
                    actual: chunks[index: chunks.Count - 1].ErrorCode);
                Assert.AreEqual(expected: "Open", actual: breaker.StateName);
            }
        }

        [Test]
        public async Task Streaming_ErrorWithoutTypedCode_TripsBreaker()
        {
            ProgrammableLlmClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { new LlmStreamChunk { IsDone = true, Error = "backend failed" } });
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                () => 0);
            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task OlderCompletion_CannotCloseOrReleaseAnotherHalfOpenProbe(bool cancelOld)
        {
            GatedLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);
            using CancellationTokenSource oldCaller = new();
            Task<LlmCompletionResult> old = breaker.CompleteAsync(request: Req(), cancellationToken: oldCaller.Token);
            TaskCompletionSource<LlmCompletionResult> oldResult = inner.Pending.Dequeue();
            Task<LlmCompletionResult> trip = breaker.CompleteAsync(request: Req());
            inner.Pending.Dequeue().SetResult(result: Fail(code: LlmErrorCode.Timeout));
            await trip;
            clock.Advance(ms: 1000);
            Task<LlmCompletionResult> probe = breaker.CompleteAsync(request: Req());
            TaskCompletionSource<LlmCompletionResult> probeResult = inner.Pending.Dequeue();

            if (cancelOld)
            {
                oldCaller.Cancel();
                oldResult.SetCanceled();
                try
                {
                    await old;
                }
                catch (OperationCanceledException)
                {
                }
            }
            else
            {
                oldResult.SetResult(result: Success());
                await old;
            }

            Assert.AreEqual(expected: "HalfOpen", actual: breaker.StateName);
            Task<LlmCompletionResult> rejected = breaker.CompleteAsync(request: Req());
            if (inner.Pending.Count > 0)
                // Make an incorrectly admitted call finish too, so the regression fails instead of hanging.
                inner.Pending.Dequeue().SetResult(result: Success());
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: (await rejected).ErrorCode);
            Assert.AreEqual(expected: 3, actual: inner.CallCount);
            probeResult.SetResult(result: Success());
            Assert.IsTrue(condition: (await probe).Ok);
        }

        [Test]
        public async Task OlderFailure_CannotReopenRecoveredCircuit()
        {
            GatedLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);
            Task<LlmCompletionResult> old = breaker.CompleteAsync(request: Req());
            TaskCompletionSource<LlmCompletionResult> oldResult = inner.Pending.Dequeue();
            Task<LlmCompletionResult> trip = breaker.CompleteAsync(request: Req());
            inner.Pending.Dequeue().SetResult(result: Fail(code: LlmErrorCode.Timeout));
            await trip;
            clock.Advance(ms: 1000);
            Task<LlmCompletionResult> probe = breaker.CompleteAsync(request: Req());
            inner.Pending.Dequeue().SetResult(result: Success());
            await probe;
            oldResult.SetResult(result: Fail(code: LlmErrorCode.Timeout));
            await old;
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName);
        }

        [Test]
        public async Task AbandonedProbe_DisposeThrows_DoesNotStrandHalfOpenSlot()
        {
            DisposeFaultLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);
            await breaker.CompleteAsync(request: Req());
            clock.Advance(ms: 1000);
            IAsyncEnumerator<LlmStreamChunk> iterator =
                breaker.CompleteStreamingAsync(request: Req()).GetAsyncEnumerator();
            Assert.IsTrue(condition: await iterator.MoveNextAsync());
            await CaptureExceptionAsync<InvalidOperationException>(async () => await iterator.DisposeAsync());
            Assert.IsTrue(condition: (await breaker.CompleteAsync(request: Req())).Ok);
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName);
        }

        private sealed class DisposeFaultLlmClient : ILlmClient, IAsyncEnumerable<LlmStreamChunk>,
            IAsyncEnumerator<LlmStreamChunk>
        {
            private bool _first = true;
            public LlmStreamChunk Current => new() { Text = "partial" };

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                bool first = _first;
                _first = false;
                return Task.FromResult(result: first ? Fail(code: LlmErrorCode.Timeout) : Success());
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return this;
            }

            public IAsyncEnumerator<LlmStreamChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                return this;
            }

            public ValueTask<bool> MoveNextAsync()
            {
                return new ValueTask<bool>(result: true);
            }

            public ValueTask DisposeAsync()
            {
                return new ValueTask(
                    task: Task.FromException(exception: new InvalidOperationException(message: "dispose failed")));
            }
        }

        [Test]
        public async Task TripsOpen_AfterThresholdConsecutiveTransientFailures_ThenShortCircuits()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 3, openDurationMs: 1000,
                nowMs: clock.NowMs);

            // 3 transient failures trip the breaker.
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.BackendUnavailable));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.ProviderError));

            for (int i = 0; i < 3; i++) await breaker.CompleteAsync(request: Req());

            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message: "3 consecutive transient failures must open the breaker.");
            Assert.AreEqual(expected: 3, actual: inner.CallCount,
                message: "All 3 real calls should have reached the inner client.");

            // While open, the next call is short-circuited without touching the inner client.
            LlmCompletionResult shortCircuited = await breaker.CompleteAsync(request: Req());
            Assert.IsFalse(condition: shortCircuited.Ok);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: shortCircuited.ErrorCode);
            Assert.AreEqual(expected: 3, actual: inner.CallCount,
                message: "An open breaker must NOT invoke the inner client.");
        }

        [Test]
        public async Task HalfOpenProbe_Succeeds_ClosesBreaker()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            await breaker.CompleteAsync(request: Req());
            await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);

            // Still open before the cooldown elapses.
            clock.Advance(ms: 999);
            LlmCompletionResult stillOpen = await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: stillOpen.ErrorCode);
            Assert.AreEqual(expected: 2, actual: inner.CallCount,
                message: "Before cooldown the breaker stays open and short-circuits.");

            // After cooldown, one probe is admitted; it succeeds and closes the breaker.
            clock.Advance(ms: 1);
            inner.NextResults.Enqueue(item: Success());
            LlmCompletionResult probe = await breaker.CompleteAsync(request: Req());
            Assert.IsTrue(condition: probe.Ok,
                message: "The half-open probe should reach the inner client and succeed.");
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "A successful probe closes the breaker.");
            Assert.AreEqual(expected: 3, actual: inner.CallCount);
        }

        [Test]
        public async Task HalfOpenProbe_Fails_ReopensBreaker()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 500,
                nowMs: clock.NowMs);

            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.BackendUnavailable));
            await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);

            clock.Advance(ms: 500);
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.BackendUnavailable)); // probe fails
            await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message: "A failed half-open probe re-opens the breaker.");

            // And it short-circuits again immediately after re-opening.
            int callsBefore = inner.CallCount;
            await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: callsBefore, actual: inner.CallCount,
                message: "Re-opened breaker short-circuits without calling inner.");
        }

        [Test]
        public async Task CallerCausedFailures_DoNotTripBreaker()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            // Auth + invalid-request + context-length are the caller's problem, not backend health.
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.AuthExpired));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.InvalidRequest));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.ContextLengthExceeded));

            for (int i = 0; i < 3; i++) await breaker.CompleteAsync(request: Req());

            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "Caller-caused failures must never trip the breaker (retrying would not help).");
            Assert.AreEqual(expected: 3, actual: inner.CallCount);
        }

        [Test]
        public async Task InterleavedSuccess_ResetsConsecutiveFailureCount()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 3, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            inner.NextResults.Enqueue(item: Success()); // resets the counter
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));

            for (int i = 0; i < 5; i++) await breaker.CompleteAsync(request: Req());

            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message:
                "A success between failures resets the streak, so 2+2 (not 4) must not trip a threshold of 3.");
        }

        [Test]
        public async Task Streaming_ErrorChunk_CountsAsFailure_AndCanTripOpen()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.BackendUnavailable) });
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.BackendUnavailable) });

            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));
            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message: "Two failing streams must trip the breaker.");

            // Open breaker short-circuits the stream with a single terminal error chunk.
            List<LlmStreamChunk> chunks = await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount,
                message: "Open breaker must not start a new inner stream.");
        }

        [Test]
        public async Task HalfOpen_ConcurrentCalls_OnlyOneProbeReachesInner()
        {
            GatedLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            Task<LlmCompletionResult> trip = breaker.CompleteAsync(request: Req());
            inner.Pending.Dequeue().SetResult(result: Fail(code: LlmErrorCode.Timeout));
            await trip;
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);

            clock.Advance(ms: 1000);
            Task<LlmCompletionResult> probe = breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: 2, actual: inner.CallCount,
                message: "The half-open probe must reach the inner client.");

            // While the probe is still in flight, concurrent calls must be short-circuited.
            LlmCompletionResult concurrent = await breaker.CompleteAsync(request: Req());
            Assert.IsFalse(condition: concurrent.Ok);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: concurrent.ErrorCode);
            Assert.AreEqual(expected: 2, actual: inner.CallCount,
                message: "Half-open must admit exactly ONE probe; concurrent calls must NOT burst onto the backend.");

            inner.Pending.Dequeue().SetResult(result: Success());
            LlmCompletionResult probeResult = await probe;
            Assert.IsTrue(condition: probeResult.Ok);
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "A successful probe closes the breaker.");
        }

        [Test]
        public async Task HalfOpen_CancelledProbe_ReleasesProbeSlot_WithoutCountingFailure()
        {
            GatedLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            Task<LlmCompletionResult> trip = breaker.CompleteAsync(request: Req());
            inner.Pending.Dequeue().SetResult(result: Fail(code: LlmErrorCode.Timeout));
            await trip;
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);

            clock.Advance(ms: 1000);
            using CancellationTokenSource caller = new();
            Task<LlmCompletionResult> probe = breaker.CompleteAsync(request: Req(), cancellationToken: caller.Token);
            caller.Cancel();
            inner.Pending.Dequeue().SetCanceled();
            try
            {
                await probe;
                Assert.Fail(message: "A cancelled probe must rethrow the cancellation.");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: "HalfOpen", actual: breaker.StateName,
                message:
                "Cancellation is caller intent: it must neither re-open (failure) nor close (success) the breaker.");

            // The probe slot must be free again: the next call becomes the new probe.
            Task<LlmCompletionResult> retry = breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: 3, actual: inner.CallCount,
                message: "After a cancelled probe the slot must be released so the next call can probe.");
            inner.Pending.Dequeue().SetResult(result: Success());
            Assert.IsTrue(condition: (await retry).Ok);
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName);
        }

        [Test]
        public async Task Streaming_ConsumerAbandonsHealthyStream_NotCountedAsFailure()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            // Abandon several healthy streams mid-way (user pressed stop) — with threshold 2, any
            // misclassification of abandonment as failure would trip the breaker open.
            for (int i = 0; i < 4; i++)
            {
                inner.NextStreams.Enqueue(item: new[]
                {
                    new LlmStreamChunk { Text = "chunk-1" },
                    new LlmStreamChunk { Text = "chunk-2", IsDone = true }
                });
                await foreach (LlmStreamChunk _ in
                               breaker.CompleteStreamingAsync(request: Req()))
                    break; // consumer abandons after the first chunk
            }

            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "Abandoned healthy streams carry no health verdict and must never trip the breaker.");
        }

        [Test]
        public async Task Streaming_HalfOpenProbeAbandoned_ReleasesProbeSlot_ThenNextProbeCloses()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.BackendUnavailable));
            await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);

            clock.Advance(ms: 1000);
            inner.NextStreams.Enqueue(item: new[]
            {
                new LlmStreamChunk { Text = "chunk-1" },
                new LlmStreamChunk { Text = "chunk-2", IsDone = true }
            });
            await foreach (LlmStreamChunk _ in
                           breaker.CompleteStreamingAsync(request: Req()))
                break; // probe abandoned before the stream ends

            Assert.AreEqual(expected: "HalfOpen", actual: breaker.StateName,
                message: "An abandoned probe stream is no verdict: stay half-open, do not re-open or close.");

            // The released probe slot lets the next (drained) stream act as the new probe and close.
            inner.NextStreams.Enqueue(item: new[] { new LlmStreamChunk { Text = "ok", IsDone = true } });
            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "A clean probe stream after the abandoned one must close the breaker.");
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount);
        }

        [Test]
        public async Task Streaming_AbandonedAfterTerminalErrorChunk_StillCountsAsFailure()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            // The error chunk is followed by more chunks the consumer never reads: the failure
            // verdict already exists and must be recorded even though the stream was abandoned.
            inner.NextStreams.Enqueue(item: new[]
            {
                ErrChunk(code: LlmErrorCode.BackendUnavailable),
                new LlmStreamChunk { Text = "never-read", IsDone = true }
            });
            await foreach (LlmStreamChunk c in breaker.CompleteStreamingAsync(request: Req()))
                if (!string.IsNullOrEmpty(value: c.Error))
                    break;

            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message:
                "A terminal error chunk seen before abandonment is a real failure and must trip a threshold of 1.");
        }

        // ---- Caller-side failures arriving as an EXCEPTION (the doc promised: these never open the breaker) ----

        [Test]
        public async Task ThrownAuthFailures_DoNotTripBreaker_AndPropagateUnchanged()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 3, openDurationMs: 1000,
                nowMs: clock.NowMs);

            for (int i = 0; i < 3; i++)
            {
                inner.NextExceptions.Enqueue(item: new LlmClientException(message: "HTTP error 401: expired",
                    errorCode: LlmErrorCode.AuthExpired,
                    httpStatus: 401));
                LlmClientException thrown =
                    await CaptureExceptionAsync<LlmClientException>(() => breaker.CompleteAsync(request: Req()));
                Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: thrown.ErrorCode,
                    message: "The adapter's classification must survive the breaker.");
                Assert.AreEqual(expected: 401, actual: thrown.HttpStatus,
                    message: "The HTTP status must reach the caller.");
            }

            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message:
                "Three 401s in a row are the caller's problem, not backend health: the breaker must stay closed.");
            Assert.AreEqual(expected: 3, actual: inner.CallCount);
        }

        [Test]
        public async Task ThrownPaymentRequired_KeepsItsCodeAndStatus_ForOuterDecorators()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextExceptions.Enqueue(item: new LlmClientException(message: "HTTP error 402: out of credit",
                errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402));
            LlmClientException thrown =
                await CaptureExceptionAsync<LlmClientException>(() => breaker.CompleteAsync(request: Req()));

            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: thrown.ErrorCode,
                message:
                "402 must not be rethrown as ProviderError: outer retry/fallback would read it as transient and keep repeating it.");
            Assert.AreEqual(expected: 402, actual: thrown.HttpStatus);
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "Payment required is not a backend failure, a threshold of 1 must not trip.");
        }

        [Test]
        public async Task ThrownTransientTypedFailure_CountsTowardTripping()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextExceptions.Enqueue(item: new LlmClientException(message: "503",
                errorCode: LlmErrorCode.BackendUnavailable, httpStatus: 503));
            inner.NextExceptions.Enqueue(item: new LlmClientException(message: "timeout",
                errorCode: LlmErrorCode.Timeout));
            await CaptureExceptionAsync<LlmClientException>(() => breaker.CompleteAsync(request: Req()));
            await CaptureExceptionAsync<LlmClientException>(() => breaker.CompleteAsync(request: Req()));

            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message: "Transient failures thrown as exceptions count exactly like the ones returned as results.");
        }

        [Test]
        public async Task ThrownUntypedFailure_CountsAsTransient_AndPropagatesTheOriginalException()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextExceptions.Enqueue(item: new InvalidOperationException(message: "socket reset"));
            InvalidOperationException thrown =
                await CaptureExceptionAsync<InvalidOperationException>(() => breaker.CompleteAsync(request: Req()));

            Assert.AreEqual(expected: "socket reset", actual: thrown.Message,
                message: "The original exception must not be swapped for a wrapper.");
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);
        }

        [Test]
        public async Task HalfOpenProbe_ThrowingCallerCausedFailure_ClosesBreaker_BackendIsReachable()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.BackendUnavailable));
            await breaker.CompleteAsync(request: Req());
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);

            clock.Advance(ms: 1000);
            inner.NextExceptions.Enqueue(item: new LlmClientException(message: "HTTP error 400: bad request",
                errorCode: LlmErrorCode.InvalidRequest, httpStatus: 400));
            await CaptureExceptionAsync<LlmClientException>(() => breaker.CompleteAsync(request: Req()));

            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message:
                "The probe request reached the backend and got an answer that is the caller's fault: the backend is reachable, so the breaker closes.");
        }

        // ---- Streaming ----

        [Test]
        public async Task Streaming_EmptyStream_IsAFailure_NotASuccess()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextStreams.Enqueue(item: Array.Empty<LlmStreamChunk>());
            inner.NextStreams.Enqueue(item: Array.Empty<LlmStreamChunk>());
            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));
            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message:
                "A stream without a single chunk means the backend answered nothing; this used to be recorded as a SUCCESS.");
        }

        [Test]
        public async Task Streaming_EmptyStream_DoesNotResetTheFailureStreak()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 2, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextResults.Enqueue(item: Fail(code: LlmErrorCode.Timeout));
            await breaker.CompleteAsync(request: Req());
            inner.NextStreams.Enqueue(item: Array.Empty<LlmStreamChunk>());
            await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "Open", actual: breaker.StateName,
                message: "An empty stream after a timeout is the second failure in a row, not a reset of the streak.");
        }

        [Test]
        public async Task Streaming_ThrownTypedFailure_KeepsCodeAndStatusInTerminalChunk_AndDoesNotTripOnCallerFault()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextStreamExceptions.Enqueue(item: new LlmClientException(message: "HTTP error 402: out of credit",
                errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402));
            List<LlmStreamChunk> chunks = await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: 402, actual: chunks[index: 0].HttpStatus);
            Assert.AreEqual(expected: "Closed", actual: breaker.StateName,
                message: "A 402 inside a stream is not a backend failure.");
        }

        [Test]
        public async Task Streaming_ThrownTransientFailure_TripsBreaker()
        {
            ProgrammableLlmClient inner = new();
            ManualClock clock = new();
            CircuitBreakerLlmClientDecorator breaker = new(inner: inner, failureThreshold: 1, openDurationMs: 1000,
                nowMs: clock.NowMs);

            inner.NextStreamExceptions.Enqueue(item: new LlmClientException(message: "503",
                errorCode: LlmErrorCode.BackendUnavailable, httpStatus: 503));
            List<LlmStreamChunk> chunks = await Drain(stream: breaker.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: 503, actual: chunks[index: 0].HttpStatus);
            Assert.AreEqual(expected: "Open", actual: breaker.StateName);
        }

        // ---- helpers ----

        private static LlmCompletionRequest Req()
        {
            return new LlmCompletionRequest { AgentRoleId = "Test", UserPayload = "hi" };
        }

        private static async Task<TException> CaptureExceptionAsync<TException>(Func<Task> action)
            where TException : Exception
        {
            // WHY: Unity must keep pumping continuations while a test awaits an expected failure.
            // NUnit's synchronous ThrowsAsync helper cannot pump UnitySynchronizationContext.
            try
            {
                await action();
            }
            catch (TException exception)
            {
                return exception;
            }

            Assert.Fail(message: "Expected exception was not thrown.");
            return null;
        }

        private static LlmCompletionResult Success()
        {
            return new LlmCompletionResult { Ok = true, Content = "ok" };
        }

        private static LlmCompletionResult Fail(LlmErrorCode code)
        {
            return new LlmCompletionResult { Ok = false, Error = code.ToString(), ErrorCode = code };
        }

        private static LlmStreamChunk ErrChunk(LlmErrorCode code)
        {
            return new LlmStreamChunk { IsDone = true, Error = code.ToString(), ErrorCode = code };
        }

        private static async Task<List<LlmStreamChunk>> Drain(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk c in stream) chunks.Add(item: c);

            return chunks;
        }

        private sealed class ManualClock
        {
            private long _ms;

            public long NowMs()
            {
                return _ms;
            }

            public void Advance(long ms)
            {
                _ms += ms;
            }
        }

        /// <summary>
        /// Inner client whose calls stay in flight until the test completes them explicitly —
        /// lets tests hold a half-open probe open while issuing concurrent calls deterministically.
        /// </summary>
        private sealed class GatedLlmClient : ILlmClient
        {
            public readonly Queue<TaskCompletionSource<LlmCompletionResult>> Pending = new();
            public int CallCount;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                CallCount++;
                TaskCompletionSource<LlmCompletionResult> tcs =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                Pending.Enqueue(item: tcs);
                return tcs.Task;
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new LlmStreamChunk { Text = "ok", IsDone = true };
            }
        }

        /// <summary>Streams one visible chunk, then throws the configured fault on the next move.</summary>
        private sealed class ChunkThenThrowLlmClient : ILlmClient
        {
            private readonly Exception _fault;

            public ChunkThenThrowLlmClient(Exception fault)
            {
                _fault = fault;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "streaming only");
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new LlmStreamChunk { Text = "partial" };
                await Task.Yield();
                throw _fault;
            }
        }

        private sealed class ProgrammableLlmClient : ILlmClient
        {
            public readonly Queue<LlmCompletionResult> NextResults = new();
            public readonly Queue<LlmStreamChunk[]> NextStreams = new();
            public readonly Queue<Exception> NextExceptions = new();
            public readonly Queue<Exception> NextStreamExceptions = new();
            public int CallCount;
            public int StreamCallCount;

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                CallCount++;
                await Task.Yield();
                if (NextExceptions.Count > 0) throw NextExceptions.Dequeue();

                return NextResults.Count > 0
                    ? NextResults.Dequeue()
                    : new LlmCompletionResult { Ok = true };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCallCount++;
                await Task.Yield();
                if (NextStreamExceptions.Count > 0) throw NextStreamExceptions.Dequeue();

                LlmStreamChunk[] chunks = NextStreams.Count > 0
                    ? NextStreams.Dequeue()
                    : new[] { new LlmStreamChunk { Text = "ok", IsDone = true } };
                foreach (LlmStreamChunk c in chunks)
                {
                    await Task.Yield();
                    yield return c;
                }
            }
        }
    }
}
#endif
