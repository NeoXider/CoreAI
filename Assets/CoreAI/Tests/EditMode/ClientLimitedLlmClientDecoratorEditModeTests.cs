using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="ClientLimitedLlmClientDecorator"/> from the player's point of view: a local session cap
    /// is not "the account quota is exhausted", and a failed attempt does not eat the limit.
    /// </summary>
    public sealed class ClientLimitedLlmClientDecoratorEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: ConcurrentRequests_CannotSlipPastTheCapTogether is a synchronous
        /// [Test] that ends on Task.Result. Under Unity's SynchronizationContext the decorator's
        /// continuation is posted back to the very thread that Result is blocking, so the whole EditMode
        /// run hangs at this fixture with no results file — the F12 deadlock, reached through a blocking
        /// property instead of a blocking assertion.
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
        public async Task RequestLimit_IsReportedAsLocalClientLimit_NotAccountQuota()
        {
            ScriptedClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            inner.Results.Enqueue(item: new LlmCompletionResult { Ok = true, Content = "one" });
            await limited.CompleteAsync(request: Req(payload: "one"));
            LlmCompletionResult rejected = await limited.CompleteAsync(request: Req(payload: "two"));

            Assert.IsFalse(condition: rejected.Ok);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: rejected.ErrorCode);
            Assert.AreNotEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.QuotaExceeded),
                actual: LlmErrorPresentation.ForErrorCode(errorCode: rejected.ErrorCode),
                message:
                "The player must not read about an exhausted ACCOUNT quota when it was the local counter that ran out.");
            Assert.AreEqual(expected: 1, actual: inner.Calls);
        }

        [Test]
        public async Task PromptLimit_IsReportedAsLocalClientLimit()
        {
            ScriptedClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 0, maxPromptChars: 3);

            LlmCompletionResult rejected = await limited.CompleteAsync(request: Req(payload: "abcd"));

            Assert.IsFalse(condition: rejected.Ok);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: rejected.ErrorCode);
            Assert.AreEqual(expected: 0, actual: inner.Calls);
        }

        [Test]
        public async Task FailedResult_DoesNotConsumeTheSessionSlot()
        {
            ScriptedClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            inner.Results.Enqueue(item: new LlmCompletionResult
            {
                Ok = false, Error = "backend down", ErrorCode = LlmErrorCode.BackendUnavailable
            });
            LlmCompletionResult failed = await limited.CompleteAsync(request: Req(payload: "one"));
            inner.Results.Enqueue(item: new LlmCompletionResult { Ok = true, Content = "answer" });
            LlmCompletionResult retried = await limited.CompleteAsync(request: Req(payload: "one again"));

            Assert.IsFalse(condition: failed.Ok);
            Assert.IsTrue(condition: retried.Ok,
                message: "A backend failure must not have consumed the only session slot.");
            Assert.AreEqual(expected: 2, actual: inner.Calls);
        }

        [Test]
        public async Task ThrownAndCancelledAttempts_DoNotConsumeTheSessionSlot()
        {
            ScriptedClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            inner.Throw =
                new LlmClientException(message: "boom", errorCode: LlmErrorCode.ProviderError, httpStatus: 500);
            Assert.IsInstanceOf<LlmClientException>(
                actual: await CaptureAsync(task: limited.CompleteAsync(request: Req(payload: "one"))));

            inner.Throw = new OperationCanceledException();
            Assert.IsInstanceOf<OperationCanceledException>(
                actual: await CaptureAsync(task: limited.CompleteAsync(request: Req(payload: "two"))));

            inner.Throw = null;
            inner.Results.Enqueue(item: new LlmCompletionResult { Ok = true, Content = "answer" });
            LlmCompletionResult ok = await limited.CompleteAsync(request: Req(payload: "three"));

            Assert.IsTrue(condition: ok.Ok,
                message: "Neither an exception nor a cancellation must have consumed the slot.");
        }

        [Test]
        public async Task Streaming_FailedStream_DoesNotConsumeTheSessionSlot_ButCleanStreamDoes()
        {
            ScriptedClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            inner.Streams.Enqueue(item: new[]
            {
                new LlmStreamChunk { IsDone = true, Error = "down", ErrorCode = LlmErrorCode.BackendUnavailable }
            });
            List<LlmStreamChunk> failed =
                await Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "one")));
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failed[index: 0].ErrorCode);

            inner.Streams.Enqueue(item: new[]
                { new LlmStreamChunk { Text = "hi" }, new LlmStreamChunk { IsDone = true } });
            List<LlmStreamChunk> clean =
                await Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "two")));
            Assert.IsTrue(condition: clean.Exists(c => c.Text == "hi"),
                message: "After a failed stream the slot must be free.");

            List<LlmStreamChunk> rejected =
                await Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "three")));
            Assert.AreEqual(expected: 1, actual: rejected.Count);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: rejected[index: 0].ErrorCode,
                message: "A clean stream does take the slot - the third request hits the local cap.");
            Assert.AreEqual(expected: 2, actual: inner.StreamCalls);
        }

        [Test]
        public async Task Streaming_EmptyStream_DoesNotConsumeTheSessionSlot()
        {
            ScriptedClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            inner.Streams.Enqueue(item: Array.Empty<LlmStreamChunk>());
            await Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "one")));

            inner.Streams.Enqueue(item: new[] { new LlmStreamChunk { Text = "hi", IsDone = true } });
            List<LlmStreamChunk> next =
                await Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "two")));

            Assert.IsTrue(condition: next.Exists(c => c.Text == "hi"),
                message: "A stream without a single chunk is not an answer; the slot is not consumed.");
        }

        [Test]
        public void ConcurrentRequests_CannotSlipPastTheCapTogether()
        {
            ScriptedClient inner = new() { Hold = new TaskCompletionSource<bool>() };
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            inner.Results.Enqueue(item: new LlmCompletionResult { Ok = true, Content = "a" });
            Task<LlmCompletionResult> first = limited.CompleteAsync(request: Req(payload: "one"));
            Task<LlmCompletionResult> second = limited.CompleteAsync(request: Req(payload: "two"));

            Assert.IsTrue(condition: second.IsCompleted,
                message: "The second request must be rejected while the first is in flight.");
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: second.Result.ErrorCode);
            Assert.AreEqual(expected: 1, actual: inner.Calls,
                message:
                "The slot is reserved BEFORE the call, otherwise two callers would slip past the cap together.");

            inner.Hold.SetResult(result: true);
            Assert.IsTrue(condition: first.Result.Ok);
        }

        [TestCase(arg: "text-error")]
        [TestCase(arg: "code-error")]
        [TestCase(arg: "exception")]
        [TestCase(arg: "cancel")]
        [TestCase(arg: "dispose-exception")]
        public async Task FailureAfterPartialAnswer_RefundsExactlyOneSlotAndDisposes(string failure)
        {
            ProbeStream stream = new(outcome: failure);
            ProbeClient inner = new(stream: stream);
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);
            Exception thrown =
                await CaptureAsync(
                    task: Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "partial"))));
            if (failure == "exception") Assert.IsInstanceOf<LlmClientException>(actual: thrown);
            else if (failure == "cancel") Assert.IsInstanceOf<OperationCanceledException>(actual: thrown);
            else if (failure == "dispose-exception") Assert.IsInstanceOf<IOException>(actual: thrown);
            else Assert.IsNull(anObject: thrown);
            Assert.AreEqual(expected: 1, actual: stream.Disposals);

            LlmCompletionResult retry = await limited.CompleteAsync(request: Req(payload: "retry"));
            LlmCompletionResult overLimit = await limited.CompleteAsync(request: Req(payload: "extra"));
            Assert.IsTrue(condition: retry.Ok, message: "A failed partial answer must not exhaust the session limit.");
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: overLimit.ErrorCode,
                message: "Refunding twice would grant an extra successful request.");
            Assert.AreEqual(expected: 1, actual: inner.Completions);
        }

        [Test]
        public async Task ProviderAndCleanupFailures_PreserveAuthFailureAndRefundExactlyOnce()
        {
            LlmClientException authFailure = new(message: "expired", errorCode: LlmErrorCode.AuthExpired);
            IOException cleanupFailure = new(message: "cleanup failed");
            ProbeStream stream = new(outcome: "both") { MoveFailure = authFailure, CleanupFailure = cleanupFailure };
            ProbeClient inner = new(stream: stream);
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            Exception thrown =
                await CaptureAsync(
                    task: Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "partial"))));

            Assert.AreSame(expected: authFailure, actual: thrown);
            Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: ((LlmClientException)thrown).ErrorCode);
            Assert.AreSame(expected: cleanupFailure,
                actual: thrown.Data[key: ClientLimitedLlmClientDecorator.StreamDisposeExceptionDataKey]);
            Assert.AreEqual(expected: 1, actual: stream.Disposals);
            Assert.IsTrue(condition: (await limited.CompleteAsync(request: Req(payload: "retry"))).Ok);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded,
                actual: (await limited.CompleteAsync(request: Req(payload: "extra"))).ErrorCode);
            Assert.AreEqual(expected: 1, actual: inner.Completions);
        }

        [Test]
        public async Task ConsumerAbandonsPartialAnswer_StillConsumesTheSlotAndDisposesOnce()
        {
            ProbeStream stream = new(outcome: "clean");
            ClientLimitedLlmClientDecorator limited = new(inner: new ProbeClient(stream: stream),
                maxRequestsPerSession: 1, maxPromptChars: 0);
            IAsyncEnumerator<LlmStreamChunk> iterator =
                limited.CompleteStreamingAsync(request: Req(payload: "partial")).GetAsyncEnumerator();
            Assert.IsTrue(condition: await iterator.MoveNextAsync());
            Assert.AreEqual(expected: "partial", actual: iterator.Current.Text);
            await iterator.DisposeAsync();
            await iterator.DisposeAsync();
            Assert.AreEqual(expected: 1, actual: stream.Disposals);
            LlmCompletionResult rejected = await limited.CompleteAsync(request: Req(payload: "extra"));
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: rejected.ErrorCode);
        }

        [Test]
        public async Task CallerCancelsBetweenChunks_RefundsWhenConsumerClosesTheStream()
        {
            ProbeStream stream = new(outcome: "clean");
            ClientLimitedLlmClientDecorator limited = new(inner: new ProbeClient(stream: stream),
                maxRequestsPerSession: 1, maxPromptChars: 0);
            using CancellationTokenSource cancellation = new();
            IAsyncEnumerator<LlmStreamChunk> iterator = limited
                .CompleteStreamingAsync(request: Req(payload: "partial"), cancellationToken: cancellation.Token)
                .GetAsyncEnumerator(cancellationToken: cancellation.Token);
            Assert.IsTrue(condition: await iterator.MoveNextAsync());
            cancellation.Cancel();
            await iterator.DisposeAsync();
            Assert.AreEqual(expected: 1, actual: stream.Disposals);
            Assert.IsTrue(condition: (await limited.CompleteAsync(request: Req(payload: "retry"))).Ok);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded,
                actual: (await limited.CompleteAsync(request: Req(payload: "extra"))).ErrorCode);
        }

        [Test]
        public async Task StreamContainingOnlyNulls_DoesNotConsumeTheSlot()
        {
            ProbeStream stream = new(outcome: "nulls");
            ClientLimitedLlmClientDecorator limited = new(inner: new ProbeClient(stream: stream),
                maxRequestsPerSession: 1, maxPromptChars: 0);
            await Drain(stream: limited.CompleteStreamingAsync(request: Req(payload: "empty")));
            Assert.IsTrue(condition: (await limited.CompleteAsync(request: Req(payload: "retry"))).Ok);
            Assert.AreEqual(expected: 1, actual: stream.Disposals);
        }

        private sealed class ProbeClient : ILlmClient
        {
            private readonly ProbeStream _stream;

            public ProbeClient(ProbeStream stream)
            {
                _stream = stream;
            }

            public int Completions { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Completions++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "answer" });
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return _stream;
            }
        }

        private sealed class ProbeStream : IAsyncEnumerable<LlmStreamChunk>, IAsyncEnumerator<LlmStreamChunk>
        {
            private readonly string _outcome;
            private int _moves;

            public ProbeStream(string outcome)
            {
                _outcome = outcome;
            }

            public Exception MoveFailure { get; set; }
            public Exception CleanupFailure { get; set; }
            public int Disposals { get; private set; }
            public LlmStreamChunk Current { get; private set; }

            public IAsyncEnumerator<LlmStreamChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                return this;
            }

            public ValueTask<bool> MoveNextAsync()
            {
                _moves++;
                if (_moves == 1)
                {
                    Current = _outcome == "nulls" ? null : new LlmStreamChunk { Text = "partial" };
                    return new ValueTask<bool>(result: true);
                }

                if (_moves == 2)
                {
                    if (MoveFailure != null)
                        return new ValueTask<bool>(task: Task.FromException<bool>(exception: MoveFailure));
                    if (_outcome == "exception")
                        return new ValueTask<bool>(task: Task.FromException<bool>(
                            exception: new LlmClientException(message: "backend failed",
                                errorCode: LlmErrorCode.ProviderError)));
                    if (_outcome == "cancel")
                        return new ValueTask<bool>(
                            task: Task.FromCanceled<bool>(cancellationToken: new CancellationToken(canceled: true)));
                    if (_outcome == "text-error" || _outcome == "code-error")
                    {
                        Current = _outcome == "text-error"
                            ? new LlmStreamChunk
                                { IsDone = true, Error = "backend failed", ErrorCode = LlmErrorCode.None }
                            : new LlmStreamChunk { IsDone = true, ErrorCode = LlmErrorCode.BackendUnavailable };
                        return new ValueTask<bool>(result: true);
                    }
                }

                return new ValueTask<bool>(result: false);
            }

            public ValueTask DisposeAsync()
            {
                Disposals++;
                if (CleanupFailure != null) return new ValueTask(task: Task.FromException(exception: CleanupFailure));
                return _outcome == "dispose-exception"
                    ? new ValueTask(task: Task.FromException(exception: new IOException(message: "cleanup failed")))
                    : default;
            }
        }

        private static async Task<Exception> CaptureAsync(Task task)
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

        private static LlmCompletionRequest Req(string payload)
        {
            return new LlmCompletionRequest { AgentRoleId = "Test", UserPayload = payload };
        }

        private static async Task<List<LlmStreamChunk>> Drain(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk c in stream) chunks.Add(item: c);

            return chunks;
        }

        private sealed class ScriptedClient : ILlmClient
        {
            public readonly Queue<LlmCompletionResult> Results = new();
            public readonly Queue<LlmStreamChunk[]> Streams = new();
            public Exception Throw;
            public TaskCompletionSource<bool> Hold;
            public int Calls;
            public int StreamCalls;

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                Calls++;
                if (Throw != null) throw Throw;

                if (Hold != null) await Hold.Task.ConfigureAwait(continueOnCapturedContext: false);

                return Results.Count > 0 ? Results.Dequeue() : new LlmCompletionResult { Ok = true, Content = "ok" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCalls++;
                LlmStreamChunk[] chunks = Streams.Count > 0
                    ? Streams.Dequeue()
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
