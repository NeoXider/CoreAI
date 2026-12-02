#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using CoreAI.Config;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="RetryingStreamingLlmClientDecorator"/>: retry a stream that fails
    /// BEFORE committing content, never retry after real text/tool output, honour retry exhaustion, leave
    /// non-retryable errors and caller cancellation alone, and share the same live policy with buffered turns.
    /// </summary>
    public sealed class RetryingStreamingLlmClientDecoratorEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY: <see cref="PreCancelledRequest_DoesNotOpenProvider"/> and
        /// <see cref="CancellationDuringTransientFailure_DoesNotReopenProvider"/> below are synchronous
        /// [Test]s that block on Assert.CatchAsync; detaching the context sends the awaited delegate's
        /// continuation to the thread pool instead of back onto this same blocked thread, which would
        /// deadlock.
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
        public async Task PreCommitTransientError_RetriesAndSucceeds()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.BackendUnavailable) });
            inner.NextStreams.Enqueue(item: new[] { Text(t: "hello"), Done() });

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 2, retryDelay: null);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: sut.RetryCount,
                message: "One pre-commit failure must trigger exactly one retry.");
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount, message: "The stream must be re-opened once.");
            Assert.AreEqual(expected: "hello", actual: Concat(chunks: chunks));
            Assert.IsFalse(condition: HasError(chunks: chunks),
                message: "The retried stream succeeded, so no error should surface.");
        }

        [Test]
        public async Task PreCommitRetryBackoff_UsesInjectedHostDelay()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.BackendUnavailable) });
            inner.NextStreams.Enqueue(item: new[] { Text(t: "hello"), Done() });
            RecordingDelayMarshaler marshaler = new();
            RetryingStreamingLlmClientDecorator sut = new(
                inner: inner, maxRetryAttempts: 1, _ => TimeSpan.FromSeconds(value: 2), log: null,
                asyncMarshaler: marshaler);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "hello", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 1, actual: marshaler.DelayCallCount);
            Assert.AreEqual(expected: 2000, actual: marshaler.LastDelayMilliseconds);
        }

        [Test]
        public async Task PreCommitRetry_KeepsOneHeaderSnapshotAndLaterInvocationResamples()
        {
            SnapshotAwareStreamingClient inner = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 1, retryDelay: null);
            LlmCompletionRequest request = Req();

            List<LlmStreamChunk> first = await Drain(stream: sut.CompleteStreamingAsync(request: request));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: first));
            CollectionAssert.AreEqual(expected: new[] { "lesson-a", "lesson-a" }, actual: inner.SeenLessons);
            Assert.AreEqual(expected: 1, actual: inner.ScopeCount);

            inner.CurrentLesson = "lesson-c";
            List<LlmStreamChunk> later = await Drain(stream: sut.CompleteStreamingAsync(request: request));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: later));
            CollectionAssert.AreEqual(expected: new[] { "lesson-a", "lesson-a", "lesson-c" },
                actual: inner.SeenLessons);
            Assert.AreEqual(expected: 2, actual: inner.ScopeCount);
        }

        [Test]
        public async Task EmptyStream_IsTreatedAsTransient_AndRetried()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: Array.Empty<LlmStreamChunk>());
            inner.NextStreams.Enqueue(item: new[] { Text(t: "recovered"), Done() });

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 1, retryDelay: null);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: sut.RetryCount);
            Assert.AreEqual(expected: "recovered", actual: Concat(chunks: chunks));
        }

        [Test]
        public async Task CommittedContent_IsNeverRetried_EvenIfLaterError()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[]
                { Text(t: "partial"), ErrChunk(code: LlmErrorCode.BackendUnavailable) });

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, retryDelay: null);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 0, actual: sut.RetryCount, message: "A committed stream must never be retried.");
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: "partial", actual: Concat(chunks: chunks));
            Assert.IsTrue(condition: HasError(chunks: chunks),
                message: "The post-commit error must propagate unchanged.");
        }

        [Test]
        public async Task ErrorChunkAfterToolExecution_IsNeverRetried_EvenWithRetryableCode()
        {
            StubStreamingClient inner = new();
            LlmStreamChunk failedAfterTool = new()
            {
                IsDone = true,
                Error = "HTTP 503 after the tool already ran",
                ErrorCode = LlmErrorCode.BackendUnavailable,
                ExecutedToolCalls = new[]
                    { new LlmToolCallTrace(name: "spawn_quiz", success: true, durationMs: 2d, source: "native") }
            };
            inner.NextStreams.Enqueue(item: new[] { failedAfterTool });
            inner.NextStreams.Enqueue(item: new[] { Text(t: "second run"), Done() });

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, retryDelay: null);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 0, actual: sut.RetryCount,
                message: "A tool already ran in this turn: re-opening the stream would run it twice.");
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreSame(expected: failedAfterTool, actual: chunks[index: 0],
                message: "The post-tool failure must propagate unchanged.");
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks[index: 0].ErrorCode);
        }

        [Test]
        public async Task RetriesExhausted_SurfacesTerminalError()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 2, retryDelay: null);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 2, actual: sut.RetryCount,
                message: "maxRetryAttempts=2 → three opens total, then give up.");
            Assert.AreEqual(expected: 3, actual: inner.StreamCallCount);
            Assert.IsTrue(condition: chunks.Count >= 1 && chunks[^1].IsDone && HasError(chunks: chunks));
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks[^1].ErrorCode);
        }

        [Test]
        public async Task NonRetryableError_IsNotRetried()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.InvalidRequest) });

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, retryDelay: null);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 0, actual: sut.RetryCount, message: "A caller-caused error must not be retried.");
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: chunks[^1].ErrorCode);
        }

        [Test]
        public async Task CallerCancellation_IsNotRetried_AndPropagates()
        {
            StubStreamingClient inner = new();
            using CancellationTokenSource cts = new();
            cts.Cancel();

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, retryDelay: null);

            bool cancelled = false;
            try
            {
                await Drain(stream: sut.CompleteStreamingAsync(request: Req(), cancellationToken: cts.Token));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(condition: cancelled,
                message: "Caller cancellation must propagate as OperationCanceledException.");
            Assert.AreEqual(expected: 0, actual: sut.RetryCount, message: "Cancellation is never a retry trigger.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task FaultAfterCallerCancel_PropagatesAsTheCancellation_WithTheFaultAttached(bool committed)
        {
            // WHY: a retryable transport fault reported while the caller was cancelling used to be a pre-commit
            // failure to retry (and then a bare OperationCanceledException) or, after commit, a raw provider
            // exception. Either way the layers above disagreed about what happened; the rule is one cancellation.
            using CancellationTokenSource caller = new();
            LlmClientException fault = new(message: "socket disposed", errorCode: LlmErrorCode.BackendUnavailable,
                httpStatus: 503);
            CancelThenThrowStreamingClient inner = new(fault: fault, cancelCaller: caller.Cancel,
                commitFirst: committed);
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, retryDelay: null);

            List<LlmStreamChunk> chunks = new();
            OperationCanceledException thrown = null;
            try
            {
                await foreach (LlmStreamChunk chunk in sut.CompleteStreamingAsync(request: Req(),
                                   cancellationToken: caller.Token))
                    chunks.Add(item: chunk);
            }
            catch (OperationCanceledException ex)
            {
                thrown = ex;
            }

            Assert.IsNotNull(anObject: thrown, message: "A fault after the caller cancelled is the cancellation.");
            Assert.AreSame(expected: fault, actual: thrown.InnerException,
                message: "The fault stays attached for diagnostics and endpoint health.");
            Assert.AreEqual(expected: committed ? "partial" : "", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 0, actual: sut.RetryCount, message: "Nobody is waiting for a retry.");
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
        }

        /// <summary>
        /// Optionally commits one text chunk, then cancels the caller's token and throws the configured fault -
        /// the shape of a transport torn down by the stop.
        /// </summary>
        private sealed class CancelThenThrowStreamingClient : ILlmClient
        {
            private readonly Exception _fault;
            private readonly Action _cancelCaller;
            private readonly bool _commitFirst;
            public int StreamCallCount;

            public CancelThenThrowStreamingClient(Exception fault, Action cancelCaller, bool commitFirst)
            {
                _fault = fault;
                _cancelCaller = cancelCaller;
                _commitFirst = commitFirst;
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
                StreamCallCount++;
                await Task.Yield();
                if (_commitFirst) yield return Text(t: "partial");

                _cancelCaller();
                throw _fault;
            }
        }

        [Test]
        public void PreCancelledRequest_DoesNotOpenProvider()
        {
            StubStreamingClient inner = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();

            // WHY CatchAsync and not ThrowsAsync: ThrowsAsync demands the EXACT type, and a cancelled
            // await legitimately surfaces TaskCanceledException, which derives from
            // OperationCanceledException. What this test is about is that the call was cancelled,
            // not which of the two the runtime happened to pick.
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await Drain(stream: sut.CompleteStreamingAsync(request: Req(), cancellationToken: cancellation.Token)));

            Assert.AreEqual(expected: 0, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [Test]
        public void CancellationDuringTransientFailure_DoesNotReopenProvider()
        {
            using CancellationTokenSource cancellation = new();
            StubStreamingClient inner = new();
            inner.BeforeYield = cancellation.Cancel;
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.BackendUnavailable) });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);

            Assert.CatchAsync<OperationCanceledException>(async () =>
                await Drain(stream: sut.CompleteStreamingAsync(request: Req(), cancellationToken: cancellation.Token)));

            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [Test]
        public async Task SynchronousStreamOpenFailure_IsRetriedBeforeContent()
        {
            OpeningFailureClient inner = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 1);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 2, actual: inner.OpenCount);
            Assert.AreEqual(expected: 1, actual: sut.RetryCount);
        }

        [Test]
        public async Task SynchronousPermanentOpenFailure_PreservesClassificationWithoutRetry()
        {
            OpeningFailureClient inner = new()
            {
                OpeningException = new LlmClientException(message: "Authentication expired.",
                    errorCode: LlmErrorCode.AuthExpired, httpStatus: 401)
            };
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: 401, actual: chunks[index: 0].HttpStatus);
            Assert.AreEqual(expected: 1, actual: inner.OpenCount);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [Test]
        public async Task NonStreamingSuccess_ReturnsWithoutUnnecessaryRetry()
        {
            StubStreamingClient inner = new();
            inner.NextResult = new LlmCompletionResult { Ok = true, Content = "direct" };

            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3, retryDelay: null);

            LlmCompletionResult result = await sut.CompleteAsync(request: Req());

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "direct", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: inner.CompleteCallCount);
        }

        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: 401)]
        [TestCase(arg1: LlmErrorCode.PaymentRequired, arg2: 402)]
        [TestCase(arg1: LlmErrorCode.InvalidRequest, arg2: 400)]
        public async Task DefaultStreamingAdapter_CodeOnlyPermanentFailure_IsNotRetried(LlmErrorCode code, int status)
        {
            CompletionOnlyFailureClient inner = new(code: code, status: status);
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 2);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: inner.CompleteCallCount,
                message: "Optional error text must not override a permanent failure category.");
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
            Assert.AreEqual(expected: code, actual: chunks[index: chunks.Count - 1].ErrorCode);
            Assert.AreEqual(expected: status, actual: chunks[index: chunks.Count - 1].HttpStatus);
        }

        /// <summary>
        /// A failing chunk is defined by "error text OR a non-None code", the same predicate the
        /// orchestrator uses to end a turn. Matching only on the text let a code-only failure ride
        /// through as a benign hint: the provider's category was dropped and the caller was told the
        /// answer was empty instead of rate-limited.
        /// </summary>
        [Test]
        public async Task MidStreamTransientCodeWithoutText_IsRetriedInsteadOfPassedOnAsAHint()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[]
            {
                new LlmStreamChunk { ErrorCode = LlmErrorCode.RateLimited }, Text(t: "after the failure"), Done()
            });
            inner.NextStreams.Enqueue(item: new[] { Text(t: "recovered"), Done() });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 1);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: sut.RetryCount,
                message: "A retryable code is a pre-commit failure even with no message.");
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: "recovered", actual: Concat(chunks: chunks),
                message: "Content produced after a failing chunk must not reach the caller.");
        }

        [Test]
        public async Task MidStreamPermanentCodeWithoutText_EndsTheStreamWithThatCategory()
        {
            StubStreamingClient inner = new();
            LlmStreamChunk refusal = new() { ErrorCode = LlmErrorCode.PaymentRequired, HttpStatus = 402 };
            inner.NextStreams.Enqueue(item: new[] { refusal, Text(t: "after the refusal"), Done() });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 0, actual: sut.RetryCount,
                message: "A permanent refusal answers every replay identically.");
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 1, actual: chunks.Count,
                message: "The refusal is terminal: nothing after it belongs to this turn.");
            Assert.AreSame(expected: refusal, actual: chunks[index: 0],
                message: "The provider's own classification must reach the caller.");
        }

        [Test]
        public async Task PreCommitChunkWithoutErrorOrCode_StaysABenignHintAndTheStreamContinues()
        {
            StubStreamingClient inner = new();
            LlmStreamChunk hint = new() { Model = "gpt-test" };
            inner.NextStreams.Enqueue(item: new[] { hint, Text(t: "answer"), Done() });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreSame(expected: hint, actual: chunks[index: 0],
                message: "A chunk with no error text and no code carries metadata, not a failure.");
            Assert.AreEqual(expected: "answer", actual: Concat(chunks: chunks));
        }

        [Test]
        public async Task NullChunkBeforeVisibleAnswer_DoesNotAbortOrReopenTheStream()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { null, Text(t: "answer"), Done() });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 2);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "answer", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [Test]
        public async Task NullOnlyStreams_UseTheBoundedEmptyResponseRetryPolicy()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new LlmStreamChunk[] { null });
            inner.NextStreams.Enqueue(item: new LlmStreamChunk[] { null, null });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 1);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount,
                message: "Null entries are not committed output and do not bypass the retry limit.");
            Assert.AreEqual(expected: 1, actual: sut.RetryCount);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: chunks[index: chunks.Count - 1].ErrorCode);
        }

        [Test]
        public async Task CodeOnlyTransientFailure_AfterRetryBudgetPreservesMetadata()
        {
            StubStreamingClient inner = new();
            LlmStreamChunk terminal = new()
            {
                IsDone = true, ErrorCode = LlmErrorCode.BackendUnavailable, HttpStatus = 503, RetryAfterSeconds = 7
            };
            inner.NextStreams.Enqueue(item: new[] { terminal });
            inner.NextStreams.Enqueue(item: new[] { terminal });
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 1,
                asyncMarshaler: new RecordingDelayMarshaler());

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreSame(expected: terminal, actual: chunks[index: chunks.Count - 1],
                message: "Retry exhaustion must preserve the provider's original code and metadata.");
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 1, actual: sut.RetryCount);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task CancellationAndDisposalFailure_PreservesCancellationAndDisposesOnce(bool committed)
        {
            OperationCanceledException primary = new(message: "Caller stopped the request.");
            DisposalFailureClient inner = new(committed: committed, primaryFailure: primary);
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);
            Exception observed = null;
            try
            {
                await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            }
            catch (Exception exception)
            {
                observed = exception;
            }

            Assert.AreSame(expected: primary, actual: observed);
            Assert.AreSame(expected: inner.CleanupFailure,
                actual: observed.Data[key: ClientLimitedLlmClientDecorator.StreamDisposeExceptionDataKey]);
            Assert.AreEqual(expected: 1, actual: inner.Opens);
            Assert.AreEqual(expected: 1, actual: inner.Disposals);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task PermanentFailureAndDisposalFailure_PreservesProviderClassification(bool committed)
        {
            LlmClientException primary = new(message: "Authentication expired.", errorCode: LlmErrorCode.AuthExpired,
                httpStatus: 401);
            DisposalFailureClient inner = new(committed: committed, primaryFailure: primary);
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3,
                log: _ => throw new IOException(message: "Diagnostic sink failed."));
            List<LlmStreamChunk> chunks = new();
            Exception observed = null;
            try
            {
                await foreach (LlmStreamChunk chunk in sut.CompleteStreamingAsync(request: Req()))
                    chunks.Add(item: chunk);
            }
            catch (Exception exception)
            {
                observed = exception;
            }

            if (committed)
            {
                Assert.AreSame(expected: primary, actual: observed);
            }
            else
            {
                Assert.IsNull(anObject: observed);
                Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: chunks[index: 0].ErrorCode);
                Assert.AreEqual(expected: 401, actual: chunks[index: 0].HttpStatus);
            }

            Assert.AreSame(expected: inner.CleanupFailure,
                actual: primary.Data[key: ClientLimitedLlmClientDecorator.StreamDisposeExceptionDataKey]);
            Assert.AreEqual(expected: 1, actual: inner.Opens);
            Assert.AreEqual(expected: 1, actual: inner.Disposals);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [TestCase(arg1: false, arg2: LlmErrorCode.AuthExpired, arg3: "Provider refused the request.")]
        [TestCase(arg1: true, arg2: LlmErrorCode.AuthExpired, arg3: "Provider refused the request.")]
        [TestCase(arg1: false, arg2: LlmErrorCode.BackendUnavailable, arg3: "Provider refused the request.")]
        [TestCase(arg1: true, arg2: LlmErrorCode.BackendUnavailable, arg3: "Provider refused the request.")]
        [TestCase(arg1: false, arg2: LlmErrorCode.AuthExpired, arg3: "")]
        [TestCase(arg1: true, arg2: LlmErrorCode.AuthExpired, arg3: "")]
        [TestCase(arg1: false, arg2: LlmErrorCode.BackendUnavailable, arg3: "")]
        [TestCase(arg1: true, arg2: LlmErrorCode.BackendUnavailable, arg3: "")]
        public async Task ErrorChunkAndDisposalFailure_PreservesTerminalError(bool committed, LlmErrorCode errorCode,
            string errorText)
        {
            LlmStreamChunk terminal = new() { Error = errorText, ErrorCode = errorCode, IsDone = true };
            DisposalFailureClient inner = new(committed: committed, primaryFailure: null) { Terminal = terminal };
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 0);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreSame(expected: terminal, actual: chunks[index: chunks.Count - 1]);
            Assert.AreEqual(expected: 1, actual: inner.Opens);
            Assert.AreEqual(expected: 1, actual: inner.Disposals);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }

        [Test]
        public async Task SuccessfulStreamAndDisposalFailure_SurfacesCleanupFailure()
        {
            DisposalFailureClient inner = new(committed: true, primaryFailure: null);
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, maxRetryAttempts: 3);
            Exception observed = null;
            try
            {
                await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            }
            catch (Exception exception)
            {
                observed = exception;
            }

            Assert.AreSame(expected: inner.CleanupFailure, actual: observed);
            Assert.AreEqual(expected: 1, actual: inner.Opens);
            Assert.AreEqual(expected: 1, actual: inner.Disposals);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
        }


        [Test]
        public async Task DefaultPolicy_UsesSixTotalAttemptsAndConfiguredSequence()
        {
            StubStreamingClient inner = new();
            for (int i = 0; i < 6; i++) inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.IsTrue(condition: sut.Settings.Enabled);
            Assert.AreEqual(expected: 6, actual: inner.StreamCallCount);
            Assert.AreEqual(expected: 5, actual: sut.RetryCount);
            CollectionAssert.AreEqual(expected: new[] { 1000, 3000, 7000, 15000, 30000 }, actual: clock.Delays);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks[index: chunks.Count - 1].ErrorCode);
        }

        [Test]
        public async Task RuntimePolicy_OffOnOffAppliesOnNextRequestAndSnapshotsCurrentRequest()
        {
            StubStreamingClient inner = new();
            LlmTransientRetrySettings settings = new()
                { Enabled = false, MaxAttempts = 2, BackoffSeconds = new double[] { 0.4 } };
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, settings: settings, asyncMarshaler: clock);
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);

            settings.Enabled = true;
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            inner.NextStreams.Enqueue(item: new[] { Text(t: "recovered"), Done() });
            inner.BeforeYield = () =>
            {
                settings.Enabled = false;
                settings.MaxAttempts = 1;
                settings.BackoffSeconds = new double[] { 99 };
            };
            List<LlmStreamChunk> recovered = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: "recovered", actual: Concat(chunks: recovered));
            Assert.AreEqual(expected: 3, actual: inner.StreamCallCount);
            CollectionAssert.AreEqual(expected: new[] { 400 }, actual: clock.Delays);

            inner.BeforeYield = null;
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: 4, actual: inner.StreamCallCount);
        }

        [TestCase(arg: 400)]
        [TestCase(arg: 401)]
        [TestCase(arg: 402)]
        [TestCase(arg: 403)]
        [TestCase(arg: 404)]
        [TestCase(arg: 422)]
        public async Task PermanentHttpStatus_NeverRetriesEvenWithTransientCode(int status)
        {
            StubStreamingClient inner = new();
            LlmStreamChunk failure = new()
            {
                IsDone = true, HttpStatus = status, ErrorCode = LlmErrorCode.ProviderError,
                Error = "This region is not supported. Please try again in 1.667s."
            };
            inner.NextStreams.Enqueue(item: new[] { failure });
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.AreSame(expected: failure, actual: chunks[index: 0]);
            Assert.IsEmpty(collection: clock.Delays);
        }

        [TestCase(arg: 408)]
        [TestCase(arg: 429)]
        [TestCase(arg: 500)]
        [TestCase(arg: 503)]
        [TestCase(arg: 529)]
        [TestCase(arg: 599)]
        public async Task TransientHttpStatus_RetriesSameRequest(int status)
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[]
                { new LlmStreamChunk { IsDone = true, HttpStatus = status, Error = "overloaded" } });
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: request));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount);
            Assert.AreSame(expected: request, actual: inner.LastRequest);
            CollectionAssert.AreEqual(expected: new[] { 1000 }, actual: clock.Delays);
        }

        [Test]
        public async Task FractionalBodyHint_PreservesPrecisionAddsMarginAndReportsStatusBeforeWait()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[]
            {
                new LlmStreamChunk
                {
                    ErrorCode = LlmErrorCode.RateLimited,
                    RetryAfterSeconds = 2, Error = "Please try again in 1.667s."
                }
            });
            RecordingDelayMarshaler clock = new();
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();
            string statusAtWait = null;
            clock.BeforeDelay = () => statusAtWait = request.Progress.Status;
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: request));

            Assert.AreEqual(expected: 1917, actual: clock.LastDelayMilliseconds);
            Assert.AreEqual(expected: "Rate limited - retrying in 1.917 s (attempt 2/6)", actual: statusAtWait);
            Assert.IsTrue(condition: chunks[index: 0].GenerationInProgress);
            Assert.IsEmpty(aString: chunks[index: 0].Text);
            Assert.IsEmpty(aString: request.Progress.Status);
            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
        }

        [Test]
        public async Task StopDuringWait_CancelsDelayAndNeverOpensAnotherAttempt()
        {
            using CancellationTokenSource stop = new();
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            WaitingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();
            Exception observed = null;
            Task<List<LlmStreamChunk>> running =
                Drain(stream: sut.CompleteStreamingAsync(request: request, cancellationToken: stop.Token));
            await clock.Started.Task;
            Assert.IsFalse(condition: running.IsCompleted,
                message: "The fake clock must keep the retry waiting until Stop.");
            stop.Cancel();
            try
            {
                await running;
            }
            catch (OperationCanceledException exception)
            {
                observed = exception;
            }

            Assert.IsInstanceOf<OperationCanceledException>(actual: observed);
            Assert.AreEqual(expected: 1, actual: clock.DelayCallCount);
            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.IsEmpty(aString: request.Progress.Status);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RawTransportTimeout_WithRequestObserver_IsRetried(bool sse)
        {
            ScriptedTransport transport = new() { SupportsSseStreaming = sse, TimeoutOnFirst = true };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test", ResponseWaitTimeoutSeconds = 0
            }, transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.ProviderResponseState = new LlmProviderResponseState();

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: request));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 2, actual: transport.Calls);
            CollectionAssert.AreEqual(expected: new[] { 1000 }, actual: clock.Delays);
        }

        [TestCase(arg: 0)]
        [TestCase(arg: 1)]
        [TestCase(arg: 2)]
        [TestCase(arg: 3)]
        public async Task NetworkTlsAndTimeoutFailures_RetryBeforeCommit(int kind)
        {
            OpeningFailureClient inner = new()
            {
                OpeningException = kind == 0
                    ? new System.Net.Http.HttpRequestException(message: "Network disconnected.")
                    : kind == 1
                        ? new System.Security.Authentication.AuthenticationException(
                            message: "TLS connection interrupted.")
                        : kind == 2
                            ? new TimeoutException(message: "Transport timed out.")
                            : new LlmOperationTimeoutException()
            };
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 2, actual: inner.OpenCount);
            CollectionAssert.AreEqual(expected: new[] { 1000 }, actual: clock.Delays);
        }

        /// <summary>
        /// A backoff longer than the heartbeat is waited in slices with a progress report between them, so an idle
        /// window that watches the request (a sub-agent step's stall timeout) does not mistake a long Retry-After for a
        /// stall; a short backoff stays one wait.
        /// </summary>
        [Test]
        public async Task LongBackoff_IsWaitedInSlices_AndReportsProgressBetweenThem()
        {
            StubStreamingClient inner = new();
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            sut.Settings.MaxAttempts = 2;
            sut.Settings.BackoffSeconds = new double[] { 70 };
            inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            inner.NextStreams.Enqueue(item: new[] { Text(t: "ok") });
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: request));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
            CollectionAssert.AreEqual(expected: new[] { 30000, 30000, 10000 }, actual: clock.Delays);
            Assert.GreaterOrEqual(arg1: request.Progress.Reports, arg2: 3L,
                message: "The retry status and one heartbeat between each pair of slices.");
        }

        [Test]
        public async Task RuntimeAttemptAndBackoffChanges_ApplyToTheNextRequest()
        {
            StubStreamingClient inner = new();
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            sut.Settings.MaxAttempts = 2;
            sut.Settings.BackoffSeconds = new double[] { 0.125 };
            for (int i = 0; i < 2; i++) inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: 2, actual: inner.StreamCallCount);
            CollectionAssert.AreEqual(expected: new[] { 125 }, actual: clock.Delays);

            sut.Settings.MaxAttempts = 3;
            sut.Settings.BackoffSeconds = new double[] { 0.5 };
            for (int i = 0; i < 3; i++) inner.NextStreams.Enqueue(item: new[] { ErrChunk(code: LlmErrorCode.Timeout) });
            await Drain(stream: sut.CompleteStreamingAsync(request: Req()));
            Assert.AreEqual(expected: 5, actual: inner.StreamCallCount);
            CollectionAssert.AreEqual(expected: new[] { 125, 500, 500 }, actual: clock.Delays);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RawPersistentTransient_ExactlySixSendsWithoutHiddenFallback(bool sse)
        {
            ScriptedTransport transport = new() { SupportsSseStreaming = sse, PersistFailure = true };
            using MeaiOpenAiChatClient raw =
                new(settings: new OpenAiHttpOptions { ApiBaseUrl = "https://test.invalid/v1", Model = "test" },
                    transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 6, actual: transport.Calls);
            Assert.AreEqual(expected: 5, actual: sut.RetryCount);
            Assert.AreEqual(expected: 429, actual: chunks[index: chunks.Count - 1].HttpStatus);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: chunks[index: chunks.Count - 1].ErrorCode);
        }

        [TestCase(arg: 400)]
        [TestCase(arg: 401)]
        [TestCase(arg: 403)]
        public async Task RawPermanentStatus_OnlyOneSend(int status)
        {
            ScriptedTransport transport = new() { FailureStatus = status, PersistFailure = true };
            using MeaiOpenAiChatClient raw =
                new(settings: new OpenAiHttpOptions { ApiBaseUrl = "https://test.invalid/v1", Model = "test" },
                    transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: transport.Calls);
            Assert.AreEqual(expected: status, actual: chunks[index: chunks.Count - 1].HttpStatus);
            Assert.IsEmpty(collection: clock.Delays);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RawClient_DecoratedTransientHasOneOwnerAndStandaloneKeepsItsRetry(bool sse)
        {
            ScriptedTransport transport = new() { SupportsSseStreaming = sse };
            using MeaiOpenAiChatClient raw = new(
                settings: new OpenAiHttpOptions { ApiBaseUrl = "https://test.invalid/v1", Model = "test" },
                transport: transport, supportsNativeToolCalling: false, asyncMarshaler: new RecordingDelayMarshaler());
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);

            List<LlmStreamChunk> chunks = await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: "ok", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 2, actual: transport.Calls);
            Assert.AreEqual(expected: 1, actual: sut.RetryCount,
                message: "The raw client must not consume the transient before the decorator sees it.");
            Assert.AreEqual(expected: 1917, actual: clock.LastDelayMilliseconds,
                message: "The raw body hint must not round to an integer.");

            transport.Calls = 0;
            await foreach (MEAI.ChatResponseUpdate update in raw.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
            {
            }

            Assert.AreEqual(expected: 2, actual: transport.Calls,
                message: "Standalone raw calls keep their original retry.");
            Assert.AreEqual(expected: 1, actual: sut.RetryCount,
                message: "Execution-local suppression must not leak into standalone calls.");
        }

        [TestCase(arg1: "1.667", arg2: 1917)]
        [TestCase(arg1: "4", arg2: 4250)]
        public async Task RawRetryAfterHeader_TakesPrecedenceOverBody(string header, int expectedMilliseconds)
        {
            ScriptedTransport transport = new() { RetryAfter = header };
            using MeaiOpenAiChatClient raw =
                new(settings: new OpenAiHttpOptions { ApiBaseUrl = "https://test.invalid/v1", Model = "test" },
                    transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);

            await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: expectedMilliseconds, actual: clock.LastDelayMilliseconds);
            Assert.AreEqual(expected: 2, actual: transport.Calls);
        }

        [Test]
        public async Task ReasoningAlreadyDisplayed_IsNotReplayed()
        {
            StubStreamingClient inner = new();
            inner.NextStreams.Enqueue(item: new[]
                { new LlmStreamChunk { ReasoningText = "thinking" }, ErrChunk(code: LlmErrorCode.Timeout) });
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            await Drain(stream: sut.CompleteStreamingAsync(request: Req()));

            Assert.AreEqual(expected: 1, actual: inner.StreamCallCount);
            Assert.IsEmpty(collection: clock.Delays);
        }

        [Test]
        public async Task BufferedDefaultPolicy_UsesSixTotalAttemptsAndSameBackoff()
        {
            ScriptedCompletionClient inner = new();
            LlmCompletionResult failure = new() { ErrorCode = LlmErrorCode.BackendUnavailable, HttpStatus = 503 };
            for (int i = 0; i < 6; i++) inner.Outcomes.Enqueue(item: failure);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();

            LlmCompletionResult result = await sut.CompleteAsync(request: request);

            Assert.AreSame(expected: failure, actual: result,
                message: "Exhaustion must retain provider diagnostics and traces.");
            Assert.AreEqual(expected: 6, actual: inner.Requests.Count);
            foreach (LlmCompletionRequest seen in inner.Requests) Assert.AreSame(expected: request, actual: seen);
            Assert.AreEqual(expected: 5, actual: sut.RetryCount);
            CollectionAssert.AreEqual(expected: new[] { 1000, 3000, 7000, 15000, 30000 }, actual: clock.Delays);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task BufferedRuntimePolicy_OffOnOffAndSnapshot_WinsOverLoggingBudget(bool loggingOutside)
        {
            ScriptedCompletionClient inner = new();
            LlmTransientRetrySettings settings = new()
                { Enabled = false, MaxAttempts = 2, BackoffSeconds = new double[] { 0.4 } };
            RecordingDelayMarshaler clock = new();
            RecordingDelayMarshaler loggingClock = new();
            RetryingStreamingLlmClientDecorator owner = new(
                inner: loggingOutside
                    ? inner
                    : new LoggingLlmClientDecorator(inner: inner, logger: NullLog.Instance, maxHttpRetryAttempts: 10,
                        asyncMarshaler: loggingClock),
                settings: settings, asyncMarshaler: clock);
            ILlmClient sut = loggingOutside
                ? new LoggingLlmClientDecorator(inner: owner, logger: NullLog.Instance, maxHttpRetryAttempts: 10,
                    asyncMarshaler: loggingClock)
                : owner;
            LlmCompletionResult failure = new() { ErrorCode = LlmErrorCode.Timeout };
            inner.Outcomes.Enqueue(item: failure);

            Assert.AreSame(expected: failure, actual: await sut.CompleteAsync(request: Req()));
            Assert.AreEqual(expected: 1, actual: inner.Requests.Count);

            settings.Enabled = true;
            inner.Outcomes.Enqueue(item: failure);
            inner.Outcomes.Enqueue(item: new LlmCompletionResult { Ok = true, Content = "recovered" });
            inner.BeforeCall = () =>
            {
                settings.Enabled = false;
                settings.MaxAttempts = 1;
                settings.BackoffSeconds = new double[] { 99 };
            };
            Assert.AreEqual(expected: "recovered", actual: (await sut.CompleteAsync(request: Req())).Content);
            Assert.AreEqual(expected: 3, actual: inner.Requests.Count);
            CollectionAssert.AreEqual(expected: new[] { 400 }, actual: clock.Delays);

            inner.BeforeCall = null;
            inner.Outcomes.Enqueue(item: failure);
            Assert.AreSame(expected: failure, actual: await sut.CompleteAsync(request: Req()));
            Assert.AreEqual(expected: 4, actual: inner.Requests.Count);
            Assert.IsEmpty(collection: loggingClock.Delays,
                message: "Logging must never add attempts to the live owner's budget, including while disabled.");
        }

        [TestCase(arg: 400)]
        [TestCase(arg: 401)]
        [TestCase(arg: 403)]
        [TestCase(arg: 404)]
        [TestCase(arg: 422)]
        public async Task BufferedPermanentHttpStatus_NeverRetriesReturnedOrThrownFailure(int status)
        {
            RecordingDelayMarshaler clock = new();
            ScriptedCompletionClient inner = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            LlmCompletionResult failure = new()
            {
                ErrorCode = LlmErrorCode.ProviderError, HttpStatus = status,
                Error = "This region is not supported. Please try again in 1.667s."
            };
            inner.Outcomes.Enqueue(item: failure);
            Assert.AreSame(expected: failure, actual: await sut.CompleteAsync(request: Req()));
            LlmClientException thrown = new(message: failure.Error, errorCode: failure.ErrorCode, httpStatus: status);
            inner.Outcomes.Enqueue(item: thrown);
            Exception observed = null;
            try
            {
                await sut.CompleteAsync(request: Req());
            }
            catch (Exception exception)
            {
                observed = exception;
            }

            Assert.AreSame(expected: thrown, actual: observed);
            Assert.AreEqual(expected: 2, actual: inner.Requests.Count,
                message: "Each invocation must make only one attempt.");
            Assert.IsEmpty(collection: clock.Delays);
        }

        [TestCase(arg1: true, arg2: "native")]
        [TestCase(arg1: false, arg2: "native")]
        [TestCase(arg1: true, arg2: "text")]
        [TestCase(arg1: false, arg2: "text")]
        public async Task BufferedFailureAfterToolInvocation_PreservesPartialTurnWithoutReplay(bool success,
            string source)
        {
            ScriptedCompletionClient inner = new();
            LlmCompletionResult failure = new()
            {
                ErrorCode = LlmErrorCode.RateLimited, HttpStatus = 429, Content = "partial buffered turn",
                ExecutedToolCalls = new[]
                {
                    new LlmToolCallTrace(name: "mutate_world", success: success, durationMs: 2, source: source,
                        detail: "World was changed.")
                }
            };
            inner.Outcomes.Enqueue(item: failure);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: inner, asyncMarshaler: clock);
            LoggingLlmClientDecorator sut = new(inner: owner, logger: NullLog.Instance, maxHttpRetryAttempts: 10,
                asyncMarshaler: clock);

            LlmCompletionResult result = await sut.CompleteAsync(request: Req());

            Assert.AreSame(expected: failure, actual: result);
            Assert.AreEqual(expected: "World was changed.", actual: result.ExecutedToolCalls[index: 0].Detail);
            Assert.AreEqual(expected: 1, actual: inner.Requests.Count,
                message: "A failed tool may already have mutated state too.");
            Assert.IsEmpty(collection: clock.Delays);
        }

        [TestCase(arg1: LlmTimeoutKind.None, arg2: true, arg3: false)]
        [TestCase(arg1: LlmTimeoutKind.TotalDeadline, arg2: true, arg3: false)]
        [TestCase(arg1: LlmTimeoutKind.TotalDeadline, arg2: false, arg3: false)]
        [TestCase(arg1: LlmTimeoutKind.ResponseWait, arg2: true, arg3: false)]
        [TestCase(arg1: LlmTimeoutKind.Transport, arg2: true, arg3: false)]
        [TestCase(arg1: LlmTimeoutKind.ResponseWait, arg2: false, arg3: true)]
        [TestCase(arg1: LlmTimeoutKind.Transport, arg2: false, arg3: true)]
        public async Task BufferedTimeoutObserver_TotalOrExplicitSuppressionStopsButPerAttemptTimeoutRetries(
            LlmTimeoutKind kind, bool suppressed, bool expectedRetry)
        {
            ScriptedCompletionClient inner = new();
            LlmCompletionRequest request = Req();
            request.ProviderResponseState = new LlmProviderResponseState();
            inner.BeforeCall = () =>
            {
                request.ProviderResponseState.RecordTimeout(kind: kind);
                if (suppressed) request.ProviderResponseState.SuppressRetries();
            };
            LlmCompletionResult failure = new() { ErrorCode = LlmErrorCode.Timeout };
            inner.Outcomes.Enqueue(item: failure);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            LlmCompletionResult result = await sut.CompleteAsync(request: request);

            Assert.AreEqual(expected: expectedRetry, actual: result.Ok);
            Assert.AreEqual(expected: expectedRetry ? 2 : 1, actual: inner.Requests.Count);
            Assert.AreEqual(expected: expectedRetry ? 1 : 0, actual: clock.DelayCallCount);
        }

        [Test]
        public async Task BufferedThrownTotalTimeout_WithoutObserverStillNeverRetries()
        {
            ScriptedCompletionClient inner = new();
            LlmClientException timeout = new(message: "Total deadline expired.", errorCode: LlmErrorCode.Timeout,
                timeoutKind: LlmTimeoutKind.TotalDeadline);
            inner.Outcomes.Enqueue(item: timeout);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            Exception observed = null;
            try
            {
                await sut.CompleteAsync(request: Req());
            }
            catch (Exception exception)
            {
                observed = exception;
            }

            Assert.AreSame(expected: timeout, actual: observed);
            Assert.AreEqual(expected: 1, actual: inner.Requests.Count);
            Assert.IsEmpty(collection: clock.Delays);
        }

        [Test]
        public async Task BufferedMixedThrownAndReturnedTransientFailures_ShareOneBudgetAndKeepFractionalHints()
        {
            ScriptedCompletionClient inner = new();
            LlmCompletionResult failure = new()
            {
                ErrorCode = LlmErrorCode.RateLimited, RetryAfterSeconds = 2,
                Error = "Please try again in 1.667s."
            };
            inner.Outcomes.Enqueue(item: new LlmClientException(message: "HTTP 503",
                errorCode: LlmErrorCode.BackendUnavailable, httpStatus: 503));
            inner.Outcomes.Enqueue(item: failure);
            inner.Outcomes.Enqueue(item: failure);
            RecordingDelayMarshaler clock = new();
            LlmTransientRetrySettings settings = new() { MaxAttempts = 3 };
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, settings: settings, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();
            List<string> statuses = new();
            using IDisposable subscription =
                request.Progress.Subscribe(() => statuses.Add(item: request.Progress.Status));

            Assert.AreSame(expected: failure, actual: await sut.CompleteAsync(request: request));

            Assert.AreEqual(expected: 3, actual: inner.Requests.Count);
            CollectionAssert.AreEqual(expected: new[] { 1000, 1917 }, actual: clock.Delays);
            CollectionAssert.Contains(collection: statuses, actual: "Rate limited - retrying in 1.917 s (attempt 3/3)");
            Assert.IsEmpty(aString: request.Progress.Status);
        }

        [TestCase(arg1: 2, arg2: 1917)]
        [TestCase(arg1: 4, arg2: 4250)]
        public async Task BufferedResultBodyHint_KeepsPrecisionWithoutOverridingDistinctRetryAfter(int reportedSeconds,
            int expectedMilliseconds)
        {
            ScriptedCompletionClient inner = new();
            inner.Outcomes.Enqueue(item: new LlmCompletionResult
            {
                ErrorCode = LlmErrorCode.RateLimited, RetryAfterSeconds = reportedSeconds,
                Error = "Rate limited.", ProviderErrorBody = "Please try again in 1.667s."
            });
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);

            Assert.IsTrue(condition: (await sut.CompleteAsync(request: Req())).Ok);
            Assert.AreEqual(expected: expectedMilliseconds, actual: clock.LastDelayMilliseconds);
        }

        [Test]
        public async Task BufferedRuntimeAttemptAndBackoffChanges_ApplyToNextRequest()
        {
            ScriptedCompletionClient inner = new();
            LlmCompletionResult failure = new() { ErrorCode = LlmErrorCode.Timeout };
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            sut.Settings.MaxAttempts = 2;
            sut.Settings.BackoffSeconds = new double[] { 0.125 };
            for (int i = 0; i < 2; i++) inner.Outcomes.Enqueue(item: failure);
            Assert.AreSame(expected: failure, actual: await sut.CompleteAsync(request: Req()));
            Assert.AreEqual(expected: 2, actual: inner.Requests.Count);

            sut.Settings.MaxAttempts = 3;
            sut.Settings.BackoffSeconds = new double[] { 0.5 };
            for (int i = 0; i < 3; i++) inner.Outcomes.Enqueue(item: failure);
            Assert.AreSame(expected: failure, actual: await sut.CompleteAsync(request: Req()));

            Assert.AreEqual(expected: 5, actual: inner.Requests.Count);
            CollectionAssert.AreEqual(expected: new[] { 125, 500, 500 }, actual: clock.Delays);
        }

        [Test]
        public async Task BufferedStopDuringWait_CancelsDelayAndDoesNotCallAgain()
        {
            using CancellationTokenSource stop = new();
            ScriptedCompletionClient inner = new();
            inner.Outcomes.Enqueue(item: new LlmCompletionResult { ErrorCode = LlmErrorCode.Timeout });
            WaitingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: inner, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();
            Task<LlmCompletionResult> running = sut.CompleteAsync(request: request, cancellationToken: stop.Token);
            await clock.Started.Task;
            Assert.IsFalse(condition: running.IsCompleted);
            stop.Cancel();
            Exception observed = null;
            try
            {
                await running;
            }
            catch (OperationCanceledException exception)
            {
                observed = exception;
            }

            Assert.IsInstanceOf<OperationCanceledException>(actual: observed);
            Assert.AreEqual(expected: 1, actual: inner.Requests.Count);
            Assert.IsEmpty(aString: request.Progress.Status);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task BufferedRawPersistentTransient_HasSixSendsAndNoLoggingOrRawRetryMultiplier(
            bool loggingOutside)
        {
            ScriptedTransport transport = new() { PersistFailure = true };
            RecordingDelayMarshaler rawClock = new();
            using MeaiOpenAiChatClient raw = new(
                settings: new OpenAiHttpOptions { ApiBaseUrl = "https://test.invalid/v1", Model = "test" },
                transport: transport, supportsNativeToolCalling: false, asyncMarshaler: rawClock);
            RecordingDelayMarshaler retryClock = new();
            RecordingDelayMarshaler loggingClock = new();
            RawStreamingClient adapter = new(raw: raw);
            RetryingStreamingLlmClientDecorator owner = new(
                inner: loggingOutside
                    ? adapter
                    : new LoggingLlmClientDecorator(inner: adapter, logger: NullLog.Instance, maxHttpRetryAttempts: 10,
                        asyncMarshaler: loggingClock),
                asyncMarshaler: retryClock);
            ILlmClient sut = loggingOutside
                ? new LoggingLlmClientDecorator(inner: owner, logger: NullLog.Instance, maxHttpRetryAttempts: 10,
                    asyncMarshaler: loggingClock)
                : owner;
            LlmClientException observed = null;
            try
            {
                await sut.CompleteAsync(request: Req());
            }
            catch (LlmClientException exception)
            {
                observed = exception;
            }

            Assert.IsNotNull(anObject: observed);
            Assert.AreEqual(expected: 429, actual: observed.HttpStatus);
            Assert.AreEqual(expected: 6, actual: transport.Calls);
            CollectionAssert.AreEqual(expected: new[] { 1917, 1917, 1917, 1917, 1917 }, actual: retryClock.Delays);
            Assert.IsEmpty(collection: rawClock.Delays);
            Assert.IsEmpty(collection: loggingClock.Delays);

            transport.PersistFailure = false;
            transport.Calls = 0;
            await raw.GetResponseAsync(chatMessages: new[]
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "standalone") });
            Assert.AreEqual(expected: 2, actual: transport.Calls,
                message: "Raw standalone completions must retain their original retry.");
            Assert.AreEqual(expected: 1, actual: rawClock.DelayCallCount);
        }

        [TestCase(arg1: null, arg2: 1917)]
        [TestCase(arg1: "1.667", arg2: 1917)]
        [TestCase(arg1: "4", arg2: 4250)]
        public async Task BufferedRawHints_HonorHeaderBeforeBodyAndKeepPrecision(string retryAfter,
            int expectedMilliseconds)
        {
            ScriptedTransport transport = new() { RetryAfter = retryAfter };
            using MeaiOpenAiChatClient raw =
                new(settings: new OpenAiHttpOptions { ApiBaseUrl = "https://test.invalid/v1", Model = "test" },
                    transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);

            Assert.AreEqual(expected: "ok", actual: (await sut.CompleteAsync(request: Req())).Content);
            Assert.AreEqual(expected: 2, actual: transport.Calls);
            Assert.AreEqual(expected: expectedMilliseconds, actual: clock.LastDelayMilliseconds);
        }

        [Test]
        public async Task BufferedRawTransportTimeout_WithObserverRetriesAndKeepsObserverReusable()
        {
            ScriptedTransport transport = new() { TimeoutOnFirst = true };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test", ResponseWaitTimeoutSeconds = 0
            }, transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator sut = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.ProviderResponseState = new LlmProviderResponseState();

            Assert.AreEqual(expected: "ok", actual: (await sut.CompleteAsync(request: request)).Content);
            Assert.AreEqual(expected: 2, actual: transport.Calls);
            Assert.IsFalse(condition: request.ProviderResponseState.RetrySuppressed);
            CollectionAssert.AreEqual(expected: new[] { 1000 }, actual: clock.Delays);
        }

        [TestCase(arg1: false, arg2: 429, arg3: true)]
        [TestCase(arg1: true, arg2: 429, arg3: true)]
        [TestCase(arg1: true, arg2: 429, arg3: false)]
        [TestCase(arg1: false, arg2: 503, arg3: true)]
        [TestCase(arg1: true, arg2: 503, arg3: true)]
        [TestCase(arg1: true, arg2: 503, arg3: false)]
        public async Task ProviderFollowUpAfterTool_RetriesOnlyThatRequestAndPreservesCommittedTurn(bool streaming,
            int status, bool sse)
        {
            ToolLoopTransport transport = new() { FailureStatus = status, SupportsSseStreaming = sse };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test"
            }, transport: transport);
            NativeToolLoopClient loop = new(raw: raw);
            RecordingDelayMarshaler clock = new();
            LlmTransientRetrySettings settings = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: loop, settings: settings, asyncMarshaler: clock);
            loop.OnInvoke = () =>
            {
                settings.Enabled = false;
                settings.MaxAttempts = 1;
                settings.BackoffSeconds = new double[] { 99 };
            };
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();
            request.ProviderResponseState = new LlmProviderResponseState();
            List<string> statuses = new();
            using IDisposable subscription =
                request.Progress.Subscribe(() => statuses.Add(item: request.Progress.Status));

            if (streaming)
            {
                List<LlmStreamChunk> chunks = await Drain(stream: owner.CompleteStreamingAsync(request: request));
                Assert.AreEqual(expected: "before.done.", actual: Concat(chunks: chunks),
                    message: "Previously visible assistant text must not be replayed.");
                Assert.IsFalse(condition: HasError(chunks: chunks));
            }
            else
            {
                LlmCompletionResult result = await owner.CompleteAsync(request: request);
                Assert.IsTrue(condition: result.Ok);
                Assert.AreEqual(expected: "done.", actual: result.Content);
                Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
            }

            Assert.AreEqual(expected: 1, actual: loop.InvocationCount);
            Assert.AreEqual(expected: 1, actual: loop.CallCount,
                message: "The outer decorator must not restart the tool loop.");
            Assert.AreEqual(expected: 3, actual: transport.Bodies.Count);
            Assert.AreEqual(expected: transport.Bodies[index: 1], actual: transport.Bodies[index: 2],
                message: "Retry exactly the follow-up body, including the original tool result.");
            StringAssert.Contains(expected: "world_changed", actual: transport.Bodies[index: 2]);
            CollectionAssert.AreEqual(expected: new[] { 1917 }, actual: clock.Delays);
            Assert.AreEqual(expected: 1, actual: owner.RetryCount);
            Assert.IsTrue(condition: statuses.Any(value => value.Contains(value: "retrying in 1.917 s (attempt 2/6)")));
            Assert.IsEmpty(aString: request.Progress.Status);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ExhaustedProviderFollowUpAfterTool_UsesSixAttemptsNotSquaredBudget(bool streaming)
        {
            ToolLoopTransport transport = new() { Failures = int.MaxValue };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test"
            }, transport: transport);
            NativeToolLoopClient loop = new(raw: raw);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: loop, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.ProviderResponseState = new LlmProviderResponseState();
            if (streaming)
            {
                List<LlmStreamChunk> chunks = new();
                LlmClientException observed = null;
                try
                {
                    await foreach (LlmStreamChunk chunk in owner.CompleteStreamingAsync(request: request))
                        chunks.Add(item: chunk);
                }
                catch (LlmClientException exception)
                {
                    observed = exception;
                }

                Assert.IsNotNull(anObject: observed);
                Assert.AreEqual(expected: 429, actual: observed.HttpStatus);
                Assert.AreEqual(expected: "before.", actual: Concat(chunks: chunks));
            }
            else
            {
                LlmCompletionResult result = await owner.CompleteAsync(request: request);
                Assert.IsFalse(condition: result.Ok);
                Assert.AreEqual(expected: 429, actual: result.HttpStatus);
                Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count,
                    message: "Retain evidence that the original tool turn mutated the world.");
            }

            Assert.AreEqual(expected: 1, actual: loop.InvocationCount);
            Assert.AreEqual(expected: 1, actual: loop.CallCount);
            Assert.AreEqual(expected: 7, actual: transport.Bodies.Count,
                message: "One successful tool reply plus exactly six follow-up HTTP attempts.");
            Assert.AreEqual(expected: 5, actual: clock.DelayCallCount);
            Assert.AreEqual(expected: 5, actual: owner.RetryCount);
            foreach (string body in transport.Bodies.Skip(count: 1))
                Assert.AreEqual(expected: transport.Bodies[index: 1], actual: body);
        }

        [TestCase(arg1: false, arg2: 400)]
        [TestCase(arg1: true, arg2: 400)]
        [TestCase(arg1: false, arg2: 401)]
        [TestCase(arg1: true, arg2: 401)]
        [TestCase(arg1: false, arg2: 403)]
        [TestCase(arg1: true, arg2: 403)]
        public async Task PermanentProviderFollowUpAfterTool_IsTerminalWithoutReplayingTheTurn(bool streaming,
            int status)
        {
            ToolLoopTransport transport = new() { FailureStatus = status, Failures = int.MaxValue };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test"
            }, transport: transport);
            NativeToolLoopClient loop = new(raw: raw);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: loop, asyncMarshaler: clock);
            if (streaming)
            {
                List<LlmStreamChunk> chunks = new();
                LlmClientException observed = null;
                try
                {
                    await foreach (LlmStreamChunk chunk in owner.CompleteStreamingAsync(request: Req()))
                        chunks.Add(item: chunk);
                }
                catch (LlmClientException exception)
                {
                    observed = exception;
                }

                Assert.AreEqual(expected: status, actual: observed?.HttpStatus);
                Assert.AreEqual(expected: "before.", actual: Concat(chunks: chunks));
            }
            else
            {
                LlmCompletionResult result = await owner.CompleteAsync(request: Req());
                Assert.IsFalse(condition: result.Ok);
                Assert.AreEqual(expected: status, actual: result.HttpStatus);
                Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
            }

            Assert.AreEqual(expected: 1, actual: loop.InvocationCount);
            Assert.AreEqual(expected: 1, actual: loop.CallCount);
            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count);
            Assert.AreEqual(expected: 0, actual: owner.RetryCount);
            Assert.IsEmpty(collection: clock.Delays);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task StopDuringProviderFollowUpRetryWait_CancelsWithoutReplayingCommittedTool(bool streaming)
        {
            ToolLoopTransport transport = new();
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test"
            }, transport: transport);
            NativeToolLoopClient loop = new(raw: raw);
            WaitingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: loop, asyncMarshaler: clock);
            LlmCompletionRequest request = Req();
            request.Progress = new LlmRequestProgress();
            using CancellationTokenSource stop = new();
            Task running = streaming
                ? Drain(stream: owner.CompleteStreamingAsync(request: request, cancellationToken: stop.Token))
                : owner.CompleteAsync(request: request, cancellationToken: stop.Token);
            await clock.Started.Task;
            Assert.IsFalse(condition: running.IsCompleted);
            StringAssert.Contains(expected: "retrying in 1.917 s", actual: request.Progress.Status);
            stop.Cancel();
            OperationCanceledException observed = null;
            try
            {
                await running;
            }
            catch (OperationCanceledException exception)
            {
                observed = exception;
            }

            Assert.IsNotNull(anObject: observed);
            Assert.AreEqual(expected: 1, actual: loop.InvocationCount);
            Assert.AreEqual(expected: 1, actual: loop.CallCount);
            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count);
            Assert.IsEmpty(aString: request.Progress.Status);
        }

        [Test]
        public async Task OwnedRawStream_AfterVisibleDeltaNeverReopensTruncatedHttpResponse()
        {
            ScriptedTransport transport = new()
            {
                FirstSseBody = "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n"
            };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = "test"
            }, transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);
            List<LlmStreamChunk> chunks = new();
            LlmClientException observed = null;
            try
            {
                await foreach (LlmStreamChunk chunk in owner.CompleteStreamingAsync(request: Req()))
                    chunks.Add(item: chunk);
            }
            catch (LlmClientException exception)
            {
                observed = exception;
            }

            Assert.IsNotNull(anObject: observed);
            Assert.AreEqual(expected: "partial", actual: Concat(chunks: chunks));
            Assert.AreEqual(expected: 1, actual: transport.Calls);
            Assert.AreEqual(expected: 0, actual: owner.RetryCount);
            Assert.IsEmpty(collection: clock.Delays);
        }

        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: true)]
        public async Task OwnedProviderParameter400_RepairsOnceAndKeepsAdjustmentAcrossTransientRetry(bool streaming,
            bool secondParameterRejected)
        {
            ParameterRepairTransport transport = new() { SecondParameterRejected = secondParameterRejected };
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = Guid.NewGuid().ToString(format: "N"),
                ExtraBodyJson = "{\"top_p\":0.5}"
            }, transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: new RawStreamingClient(raw: raw),
                asyncMarshaler: clock);
            Exception observed = null;
            LlmStreamChunk terminal = null;
            string text = null;
            try
            {
                if (streaming)
                {
                    List<LlmStreamChunk> chunks = await Drain(stream: owner.CompleteStreamingAsync(request: Req()));
                    text = Concat(chunks: chunks);
                    terminal = chunks.LastOrDefault(chunk => chunk.ErrorCode != LlmErrorCode.None);
                }
                else
                {
                    text = (await owner.CompleteAsync(request: Req())).Content;
                }
            }
            catch (LlmClientException exception)
            {
                observed = exception;
            }

            Assert.IsNotNull(anObject: JObject.Parse(json: transport.Bodies[index: 0])[propertyName: "temperature"]);
            Assert.IsNull(anObject: JObject.Parse(json: transport.Bodies[index: 1])[propertyName: "temperature"]);
            if (secondParameterRejected)
            {
                Assert.IsTrue(condition: observed != null || terminal?.HttpStatus == 400);
                Assert.AreEqual(expected: 2, actual: transport.Bodies.Count,
                    message: "Compatibility repair is allowed once, never for every rejected parameter.");
                Assert.IsEmpty(collection: clock.Delays);
            }
            else
            {
                Assert.IsNull(anObject: observed);
                Assert.AreEqual(expected: "ok", actual: text);
                Assert.AreEqual(expected: 3, actual: transport.Bodies.Count);
                Assert.IsNull(anObject: JObject.Parse(json: transport.Bodies[index: 2])[propertyName: "temperature"]);
                Assert.AreEqual(expected: transport.Bodies[index: 1], actual: transport.Bodies[index: 2]);
                CollectionAssert.AreEqual(expected: new[] { 1000 }, actual: clock.Delays);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task OwnedProviderParameterRepair_ConsumesTotalHttpAttemptBudget(bool streaming)
        {
            ParameterRepairTransport transport = new();
            using MeaiOpenAiChatClient raw = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://test.invalid/v1", Model = Guid.NewGuid().ToString(format: "N")
            }, transport: transport);
            RecordingDelayMarshaler clock = new();
            RetryingStreamingLlmClientDecorator owner = new(inner: new RawStreamingClient(raw: raw),
                settings: new LlmTransientRetrySettings { MaxAttempts = 2 }, asyncMarshaler: clock);
            LlmClientException observed = null;
            LlmStreamChunk terminal = null;
            try
            {
                if (streaming)
                    terminal =
                        (await Drain(stream: owner.CompleteStreamingAsync(request: Req()))).LastOrDefault(chunk =>
                            chunk.ErrorCode != LlmErrorCode.None);
                else await owner.CompleteAsync(request: Req());
            }
            catch (LlmClientException exception)
            {
                observed = exception;
            }

            Assert.AreEqual(expected: 503, actual: observed?.HttpStatus ?? terminal?.HttpStatus);
            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count,
                message: "Parameter repair must not create a hidden extra transient attempt.");
            Assert.IsEmpty(collection: clock.Delays);
        }

        private sealed class ParameterRepairTransport : IOpenAiHttpTransport
        {
            public readonly List<string> Bodies = new();
            public bool SecondParameterRejected;
            public string DebugLabel => "parameter repair retry boundary";
            public bool SupportsSseStreaming => true;

            private int Status =>
                Bodies.Count == 1 ? 400 : Bodies.Count == 2 ? SecondParameterRejected ? 400 : 503 : 200;

            private string ErrorBody => Bodies.Count == 1
                ? "{\"error\":{\"param\":\"temperature\",\"code\":\"unsupported_parameter\",\"message\":\"Unsupported parameter temperature\"}}"
                : "{\"error\":{\"param\":\"top_p\",\"code\":\"unsupported_parameter\",\"message\":\"Unsupported parameter top_p\"}}";

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Bodies.Add(item: request.JsonBody);
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = Status,
                    BodyText = Status == 200
                        ? "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}"
                        : ErrorBody
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Bodies.Add(item: request.JsonBody);
                OpenAiHttpSseOpenResult result = new() { StatusCode = Status, ErrorBodyText = ErrorBody };
                if (Status == 200)
                    result.WithRawStream(stream: new MemoryStream(buffer: System.Text.Encoding.UTF8.GetBytes(
                        s: "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")));
                return Task.FromResult(result: result);
            }
        }

        private sealed class NativeToolLoopClient : ILlmClient
        {
            private readonly SmartToolCallingChatClient _buffered;
            private readonly MEAI.FunctionInvokingChatClient _streaming;
            private readonly MEAI.AIFunction _tool;
            public int InvocationCount;
            public int CallCount;
            public Action OnInvoke;

            public NativeToolLoopClient(MeaiOpenAiChatClient raw)
            {
                Func<string> mutate = () =>
                {
                    InvocationCount++;
                    OnInvoke?.Invoke();
                    return "world_changed";
                };
                _tool = MEAI.AIFunctionFactory.Create(method: mutate, name: "mutate_world",
                    description: "Mutates the test world.");
                _buffered = new SmartToolCallingChatClient(innerClient: raw, logger: NullLog.Instance,
                    settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                    tools: Array.Empty<ILlmTool>(), roleId: "Test", maxConsecutiveErrors: 3);
                _streaming = new MEAI.FunctionInvokingChatClient(innerClient: raw);
            }

            private MEAI.ChatOptions Options(LlmCompletionRequest request)
            {
                return new MEAI.ChatOptions
                {
                    Tools = new List<MEAI.AITool> { _tool },
                    AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    {
                        [key: LlmProviderResponseState.MetadataKey] = request.ProviderResponseState
                    }
                };
            }

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CallCount++;
                try
                {
                    MEAI.ChatResponse response = await _buffered.GetResponseAsync(
                        chatMessages: new[]
                            { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: request.UserPayload) },
                        options: Options(request: request),
                        cancellationToken: cancellationToken);
                    return new LlmCompletionResult
                        { Ok = true, Content = response.Text, ExecutedToolCalls = _buffered.LastExecutedToolCalls };
                }
                catch (LlmClientException exception)
                {
                    return new LlmCompletionResult
                    {
                        Error = exception.Message, ErrorCode = exception.ErrorCode,
                        HttpStatus = exception.HttpStatus, RetryAfterSeconds = exception.RetryAfterSeconds,
                        ExecutedToolCalls = _buffered.LastExecutedToolCalls
                    };
                }
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                CallCount++;
                await foreach (MEAI.ChatResponseUpdate update in _streaming.GetStreamingResponseAsync(
                                   messages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: request.UserPayload) },
                                   options: Options(request: request), cancellationToken: cancellationToken))
                    yield return new LlmStreamChunk
                    {
                        Text = update.Text,
                        ExecutedToolCalls = InvocationCount > 0
                            ? new[]
                            {
                                new LlmToolCallTrace(name: "mutate_world", success: true, durationMs: 0,
                                    source: "native", detail: "world_changed")
                            }
                            : Array.Empty<LlmToolCallTrace>()
                    };
                yield return Done();
            }
        }

        private sealed class ToolLoopTransport : IOpenAiHttpTransport
        {
            public readonly List<string> Bodies = new();
            public int FailureStatus = 429;
            public int Failures = 1;
            public string DebugLabel => "native tool loop retry integration";
            public bool SupportsSseStreaming { get; set; } = true;

            private const string ToolReply =
                "{\"id\":\"reply_tool\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"before.\",\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"mutate_world\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}";

            private const string FinalReply =
                "{\"id\":\"reply_final\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"done.\"},\"finish_reason\":\"stop\"}]}";

            private const string FailureBody = "{\"error\":{\"message\":\"Please try again in 1.667s.\"}}";

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Bodies.Add(item: request.JsonBody);
                bool failed = Bodies.Count > 1 && Bodies.Count - 1 <= Failures;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = failed ? FailureStatus : 200,
                    BodyText = failed ? FailureBody : Bodies.Count == 1 ? ToolReply : FinalReply
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Bodies.Add(item: request.JsonBody);
                bool failed = Bodies.Count > 1 && Bodies.Count - 1 <= Failures;
                OpenAiHttpSseOpenResult result = new()
                    { StatusCode = failed ? FailureStatus : 200, ErrorBodyText = FailureBody };
                if (!failed)
                {
                    JObject reply = JObject.Parse(json: Bodies.Count == 1 ? ToolReply : FinalReply);
                    JObject choice = (JObject)reply[propertyName: "choices"][key: 0];
                    choice[propertyName: "delta"] = choice[propertyName: "message"];
                    choice.Remove(propertyName: "message");
                    JArray calls = choice[propertyName: "delta"][key: "tool_calls"] as JArray;
                    if (calls != null) calls[index: 0][key: "index"] = 0;
                    result.WithRawStream(stream: new MemoryStream(buffer: System.Text.Encoding.UTF8.GetBytes(
                        s: "data: " + reply.ToString(formatting: Newtonsoft.Json.Formatting.None) +
                           "\n\ndata: [DONE]\n\n")));
                }

                return Task.FromResult(result: result);
            }
        }

        private sealed class ScriptedCompletionClient : ILlmClient
        {
            public readonly Queue<object> Outcomes = new();
            public readonly List<LlmCompletionRequest> Requests = new();
            public Action BeforeCall;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Requests.Add(item: request);
                BeforeCall?.Invoke();
                object outcome = Outcomes.Count > 0
                    ? Outcomes.Dequeue()
                    : new LlmCompletionResult { Ok = true, Content = "ok" };
                return outcome is Exception exception
                    ? Task.FromException<LlmCompletionResult>(exception: exception)
                    : Task.FromResult(result: (LlmCompletionResult)outcome);
            }
        }

        private sealed class RawStreamingClient : ILlmClient
        {
            private readonly MeaiOpenAiChatClient _raw;

            public RawStreamingClient(MeaiOpenAiChatClient raw)
            {
                _raw = raw;
            }

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                MEAI.ChatOptions options = new()
                {
                    AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    {
                        [key: LlmProviderResponseState.MetadataKey] = request.ProviderResponseState
                    }
                };
                MEAI.ChatResponse response = await _raw.GetResponseAsync(
                    chatMessages: new[]
                        { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: request.UserPayload) },
                    options: options,
                    cancellationToken: cancellationToken);
                return new LlmCompletionResult { Ok = true, Content = response.Text };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                MEAI.ChatOptions options = new()
                {
                    AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    {
                        [key: LlmProviderResponseState.MetadataKey] = request.ProviderResponseState
                    }
                };
                await foreach (MEAI.ChatResponseUpdate update in _raw.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: request.UserPayload) },
                                   options: options,
                                   cancellationToken: cancellationToken))
                    yield return new LlmStreamChunk { Text = update.Text };
                yield return Done();
            }
        }

        private sealed class ScriptedTransport : IOpenAiHttpTransport
        {
            public int Calls;
            public string RetryAfter;
            public int FailureStatus = 429;
            public bool PersistFailure;
            public bool TimeoutOnFirst;
            public string FirstSseBody;
            public string DebugLabel => "fake retry transport";
            public bool SupportsSseStreaming { get; set; } = true;

            private IReadOnlyDictionary<string, IEnumerable<string>> Headers => RetryAfter == null
                ? new Dictionary<string, IEnumerable<string>>()
                : new Dictionary<string, IEnumerable<string>> { [key: "Retry-After"] = new[] { RetryAfter } };

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                if (Calls == 1 && TimeoutOnFirst)
                    return Task.FromException<OpenAiHttpPostResult>(exception: new OperationCanceledException());
                bool failed = Calls == 1 || PersistFailure;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = failed ? FailureStatus : 200,
                    BodyText = failed
                        ? "{\"error\":{\"message\":\"Please try again in 1.667s.\"}}"
                        : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}",
                    ResponseHeaders = Headers
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                if (Calls == 1 && TimeoutOnFirst)
                    return Task.FromException<OpenAiHttpSseOpenResult>(exception: new OperationCanceledException());
                if (Calls == 1 && FirstSseBody != null)
                    return Task.FromResult(result: new OpenAiHttpSseOpenResult { StatusCode = 200 }
                        .WithRawStream(
                            stream: new MemoryStream(buffer: System.Text.Encoding.UTF8.GetBytes(s: FirstSseBody))));
                bool failed = Calls == 1 || PersistFailure;
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = failed ? FailureStatus : 200,
                    ErrorBodyText = "{\"error\":{\"message\":\"Please try again in 1.667s.\"}}",
                    ResponseHeaders = Headers
                };
                if (!failed)
                    result.WithRawStream(stream: new MemoryStream(buffer: System.Text.Encoding.UTF8.GetBytes(
                        s: "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")));
                return Task.FromResult(result: result);
            }
        }

        private static LlmCompletionRequest Req()
        {
            return new LlmCompletionRequest { AgentRoleId = "Test", UserPayload = "hi" };
        }

        private static LlmStreamChunk Text(string t)
        {
            return new LlmStreamChunk { Text = t };
        }

        private static LlmStreamChunk Done()
        {
            return new LlmStreamChunk { IsDone = true };
        }

        private static LlmStreamChunk ErrChunk(LlmErrorCode code)
        {
            return new LlmStreamChunk { IsDone = true, Error = code.ToString(), ErrorCode = code };
        }

        private static string Concat(IEnumerable<LlmStreamChunk> chunks)
        {
            System.Text.StringBuilder sb = new();
            foreach (LlmStreamChunk c in chunks) sb.Append(value: c.Text);

            return sb.ToString();
        }

        private static bool HasError(IEnumerable<LlmStreamChunk> chunks)
        {
            foreach (LlmStreamChunk c in chunks)
                if (!string.IsNullOrEmpty(value: c.Error))
                    return true;

            return false;
        }

        private static async Task<List<LlmStreamChunk>> Drain(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk c in stream) chunks.Add(item: c);

            return chunks;
        }

        private sealed class CompletionOnlyFailureClient : ILlmClient
        {
            private readonly LlmErrorCode _code;
            private readonly int _status;
            public int CompleteCallCount;

            public CompletionOnlyFailureClient(LlmErrorCode code, int status)
            {
                _code = code;
                _status = status;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                return Task.FromResult(result: new LlmCompletionResult
                    { Ok = false, ErrorCode = _code, HttpStatus = _status });
            }
        }

        private sealed class DisposalFailureClient : ILlmClient, IAsyncEnumerable<LlmStreamChunk>,
            IAsyncEnumerator<LlmStreamChunk>
        {
            private readonly bool _committed;
            private readonly Exception _primaryFailure;
            private int _moves;
            public readonly IOException CleanupFailure = new(message: "Stream disposal failed.");
            public int Opens;
            public int Disposals;
            public LlmStreamChunk Terminal;
            public LlmStreamChunk Current { get; private set; }

            public DisposalFailureClient(bool committed, Exception primaryFailure)
            {
                _committed = committed;
                _primaryFailure = primaryFailure;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Opens++;
                return this;
            }

            public IAsyncEnumerator<LlmStreamChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                return this;
            }

            public ValueTask<bool> MoveNextAsync()
            {
                int move = _moves++;
                if (_committed && move == 0)
                {
                    Current = Text(t: "partial");
                    return new ValueTask<bool>(result: true);
                }

                if (_primaryFailure != null)
                    return new ValueTask<bool>(task: Task.FromException<bool>(exception: _primaryFailure));
                Current = Terminal;
                return new ValueTask<bool>(result: Terminal != null && move == (_committed ? 1 : 0));
            }

            public ValueTask DisposeAsync()
            {
                Disposals++;
                return new ValueTask(task: Task.FromException(exception: CleanupFailure));
            }
        }

        private sealed class WaitingDelayMarshaler : ILlmAsyncMarshaler
        {
            public readonly TaskCompletionSource<bool>
                Started = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public int DelayCallCount;

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public async Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                DelayCallCount++;
                TaskCompletionSource<bool> pending =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken: cancellationToken));
                Started.TrySetResult(result: true);
                await pending.Task;
            }
        }

        private sealed class RecordingDelayMarshaler : ILlmAsyncMarshaler
        {
            public int DelayCallCount;
            public int LastDelayMilliseconds;
            public readonly List<int> Delays = new();
            public Action BeforeDelay;

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DelayCallCount++;
                LastDelayMilliseconds = milliseconds;
                Delays.Add(item: milliseconds);
                BeforeDelay?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }
        }

        private sealed class StubStreamingClient : ILlmClient
        {
            public readonly Queue<LlmStreamChunk[]> NextStreams = new();
            public LlmCompletionResult NextResult = new() { Ok = true };
            public int StreamCallCount;
            public int CompleteCallCount;
            public Action BeforeYield;
            public LlmCompletionRequest LastRequest;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                return Task.FromResult(result: NextResult);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCallCount++;
                LastRequest = request;
                LlmStreamChunk[] chunks = NextStreams.Count > 0
                    ? NextStreams.Dequeue()
                    : new[] { new LlmStreamChunk { Text = "ok", IsDone = true } };

                foreach (LlmStreamChunk c in chunks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Yield();
                    BeforeYield?.Invoke();
                    yield return c;
                }
            }
        }

        private sealed class OpeningFailureClient : ILlmClient
        {
            public int OpenCount;

            public Exception OpeningException =
                new InvalidOperationException(message: "Temporary stream initialization failure.");

            private readonly StubStreamingClient _inner = new();

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return _inner.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                OpenCount++;
                if (OpenCount == 1) throw OpeningException;

                return _inner.CompleteStreamingAsync(request: request, cancellationToken: cancellationToken);
            }
        }

        private sealed class SnapshotAwareStreamingClient : ILlmClient, ILlmRequestHeaderScope
        {
            private string _activeLesson;
            private int _depth;
            private int _streamCalls;

            public string CurrentLesson { get; set; } = "lesson-a";

            public int ScopeCount { get; private set; }

            public List<string> SeenLessons { get; } = new();

            public IDisposable BeginRequestHeaders(LlmCompletionRequest request)
            {
                string previous = _activeLesson;
                if (_depth == 0)
                {
                    _activeLesson = CurrentLesson;
                    ScopeCount++;
                }

                _depth++;
                return new HeaderScope(owner: this, previous: previous);
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                using (BeginRequestHeaders(request: request))
                {
                    SeenLessons.Add(item: _activeLesson);
                    _streamCalls++;
                    await Task.Yield();
                    if (_streamCalls == 1)
                    {
                        CurrentLesson = "lesson-b";
                        yield return ErrChunk(code: LlmErrorCode.BackendUnavailable);
                        yield break;
                    }

                    yield return Text(t: "ok");
                    yield return Done();
                }
            }

            private sealed class HeaderScope : IDisposable
            {
                private readonly SnapshotAwareStreamingClient _owner;
                private readonly string _previous;

                public HeaderScope(SnapshotAwareStreamingClient owner, string previous)
                {
                    _owner = owner;
                    _previous = previous;
                }

                public void Dispose()
                {
                    _owner._depth--;
                    _owner._activeLesson = _previous;
                }
            }
        }
    }
}
#endif
