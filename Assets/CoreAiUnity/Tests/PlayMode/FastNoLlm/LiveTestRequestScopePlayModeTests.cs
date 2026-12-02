using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Pins, without a model backend, the machinery the live fixtures rely on to survive a framework timeout:
    /// the <see cref="LiveTestRequestScope"/> budget cap, cancel-and-drain, source disposal, and the
    /// <see cref="InFlightMeter"/> behind the parallel-agents concurrency check. Stub requests are held open on
    /// <see cref="TaskCompletionSource{TResult}"/> gates so every overlap is deterministic.
    /// </summary>
    public sealed class LiveTestRequestScopePlayModeTests
    {
        private const int RoomyTimeoutMs = 60000;
        private const float StubWaitSeconds = 5f;

        private readonly List<TaskCompletionSource<bool>> _gates = new();

        [TearDown]
        public void ReleaseGates()
        {
            // WHY: a failed assertion must not leave a stub request parked on its gate for the rest of the run.
            foreach (TaskCompletionSource<bool> gate in _gates) gate.TrySetResult(result: true);

            _gates.Clear();
        }

        [Test]
        public void Cap_NeverExceedsSecondsLeft_AndIsNeverNegative()
        {
            LiveTestRequestScope roomy = new(frameworkTimeoutMilliseconds: RoomyTimeoutMs);
            float left = roomy.SecondsLeft;
            Assert.That(actual: left, expression: Is.GreaterThan(expected: 0f).And.LessThanOrEqualTo(
                expected: RoomyTimeoutMs / 1000f - LiveTestRequestScope.ReserveSeconds));
            Assert.AreEqual(expected: 1f, actual: roomy.Cap(desiredSeconds: 1f),
                message: "A wait shorter than the budget is left unchanged.");
            float capped = roomy.Cap(desiredSeconds: 100000f);
            Assert.That(actual: capped, expression: Is.GreaterThan(expected: 0f).And.LessThanOrEqualTo(expected: left),
                message: "A wait longer than the budget is clamped to what is left.");

            // WHY: a framework timeout shorter than the reserve leaves no budget at all, the state a slow model
            // load produces; every wait must then collapse to zero rather than go negative.
            LiveTestRequestScope spent = new(frameworkTimeoutMilliseconds: 1000);
            Assert.AreEqual(expected: 0f, actual: spent.SecondsLeft);
            Assert.AreEqual(expected: 0f, actual: spent.Cap(desiredSeconds: 30f));
            Assert.AreEqual(expected: 0f, actual: spent.Cap(desiredSeconds: -5f),
                message: "A negative wait is clamped to zero.");
            Assert.AreEqual(expected: 0f, actual: roomy.Cap(desiredSeconds: -5f),
                message: "A negative wait is clamped to zero even with budget left.");
        }

        [UnityTest]
        public IEnumerator CancelAllAndDrain_CancelsTheSource_AndTheTrackedRequestEnds()
        {
            LiveTestRequestScope scope = new(frameworkTimeoutMilliseconds: RoomyTimeoutMs);
            CancellationTokenSource source = scope.CreateCancellation();
            CancellationToken token = source.Token;
            Task request = scope.Track(task: HonourCancellationAsync(token: token, unwindMilliseconds: 0));
            yield return null;
            Assert.IsFalse(condition: request.IsCompleted, message: "The stub request waits for cancellation.");

            yield return scope.CancelAllAndDrain();

            Assert.IsTrue(condition: token.IsCancellationRequested,
                message: "The drain must cancel every source the scope created.");
            Assert.IsTrue(condition: request.IsCompleted,
                message: "The drain must return only after the tracked request ended.");
            Assert.IsFalse(condition: request.IsFaulted, message: request.Exception?.GetBaseException().Message);
        }

        [UnityTest]
        public IEnumerator CancelAllAndDrain_ReturnsWhenTrackedRequestsFinish_WithoutWaitingTheFullBound()
        {
            const int unwindMilliseconds = 200;
            LiveTestRequestScope scope = new(frameworkTimeoutMilliseconds: RoomyTimeoutMs);
            CancellationTokenSource source = scope.CreateCancellation();
            Task request =
                scope.Track(task: HonourCancellationAsync(token: source.Token, unwindMilliseconds: unwindMilliseconds));
            yield return null;

            float started = Time.realtimeSinceStartup;
            yield return scope.CancelAllAndDrain();
            float elapsed = Time.realtimeSinceStartup - started;

            Assert.IsTrue(condition: request.IsCompleted);
            Assert.That(actual: elapsed,
                expression: Is.GreaterThanOrEqualTo(expected: unwindMilliseconds / 1000f * 0.75f),
                message: "The drain must wait for a request that unwinds on later frames.");
            Assert.That(actual: elapsed, expression: Is.LessThan(expected: LiveTestRequestScope.DrainSeconds - 2f),
                message: "The drain must return as soon as the tracked requests finished, not after its full bound.");
        }

        [UnityTest]
        public IEnumerator CancelAllAndDrain_RequestIgnoringCancellation_StopsAtMaxSecondsAndOnlyWarns()
        {
            const float maxSeconds = 0.3f;
            LiveTestRequestScope scope = new(frameworkTimeoutMilliseconds: RoomyTimeoutMs);
            scope.CreateCancellation();
            TaskCompletionSource<bool> stuck = OpenGate();
            scope.Track(task: stuck.Task);
            LogAssert.Expect(type: LogType.Warning,
                message: new Regex(pattern: @"\[LiveTestRequestScope\].*still running after"));

            float started = Time.realtimeSinceStartup;
            yield return scope.CancelAllAndDrain(maxSeconds: maxSeconds);
            float elapsed = Time.realtimeSinceStartup - started;

            Assert.IsFalse(condition: stuck.Task.IsCompleted,
                message: "The stub ignores cancellation, so it must still be running.");
            Assert.That(actual: elapsed,
                expression: Is.GreaterThanOrEqualTo(expected: maxSeconds).And.LessThan(expected: maxSeconds + 2f),
                message: "The drain must give up at maxSeconds instead of hanging the teardown.");
        }

        [UnityTest]
        public IEnumerator CancelAllAndDrain_DisposesTheSources()
        {
            LiveTestRequestScope scope = new(frameworkTimeoutMilliseconds: RoomyTimeoutMs);
            CancellationTokenSource source = scope.CreateCancellation();
            CancellationToken token = source.Token;

            yield return scope.CancelAllAndDrain();

            Assert.Throws<ObjectDisposedException>(() => { _ = token.WaitHandle; },
                message: "A disposed source throws when its wait handle is requested.");
            Assert.Throws<ObjectDisposedException>(() => source.CancelAfter(millisecondsDelay: 1),
                message: "A disposed source rejects a new cancellation timer.");
        }

        [UnityTest]
        public IEnumerator CancelAll_Twice_IsSafe_AndLeavesTheDrainSafe()
        {
            LiveTestRequestScope scope = new(frameworkTimeoutMilliseconds: RoomyTimeoutMs);
            CancellationTokenSource source = scope.CreateCancellation();
            CancellationToken token = source.Token;
            Task request = scope.Track(task: HonourCancellationAsync(token: token, unwindMilliseconds: 0));

            Assert.DoesNotThrow(code: scope.CancelAll);
            Assert.DoesNotThrow(code: scope.CancelAll);
            Assert.IsTrue(condition: token.IsCancellationRequested);
            Assert.Throws<ObjectDisposedException>(() => { _ = token.WaitHandle; },
                message: "CancelAll disposes the sources it cancelled.");

            yield return scope.CancelAllAndDrain();
            Assert.IsTrue(condition: request.IsCompleted);
        }

        [UnityTest]
        public IEnumerator InFlightMeter_TwoConcurrentCompletions_PeakAtTwo()
        {
            InFlightMeter meter = new();
            TaskCompletionSource<bool> gate = OpenGate();
            InFlightCountingLlmClient first = new(inner: new GatedLlmClient(gate: gate.Task), meter: meter);
            InFlightCountingLlmClient second = new(inner: new GatedLlmClient(gate: gate.Task), meter: meter);

            Task<LlmCompletionResult> a = first.CompleteAsync(request: Request());
            Task<LlmCompletionResult> b = second.CompleteAsync(request: Request());
            Assert.AreEqual(expected: 2, actual: meter.Current,
                message: "Both calls are inside the client boundary while the gate is shut.");

            gate.SetResult(result: true);
            yield return PlayModeTestAwait.WaitTask(task: Task.WhenAll(a, b), timeoutSeconds: StubWaitSeconds,
                operationName: "gated completions");

            Assert.AreEqual(expected: 2, actual: meter.Peak);
            Assert.AreEqual(expected: 0, actual: meter.Current,
                message: "Each call leaves the meter when its completion returns.");
        }

        [UnityTest]
        public IEnumerator InFlightMeter_SequentialCompletions_PeakAtOne()
        {
            InFlightMeter meter = new();
            TaskCompletionSource<bool> firstGate = OpenGate();
            TaskCompletionSource<bool> secondGate = OpenGate();
            InFlightCountingLlmClient first = new(inner: new GatedLlmClient(gate: firstGate.Task), meter: meter);
            InFlightCountingLlmClient second = new(inner: new GatedLlmClient(gate: secondGate.Task), meter: meter);

            Task<LlmCompletionResult> a = first.CompleteAsync(request: Request());
            Assert.AreEqual(expected: 1, actual: meter.Current);
            firstGate.SetResult(result: true);
            yield return PlayModeTestAwait.WaitTask(task: a, timeoutSeconds: StubWaitSeconds,
                operationName: "first completion");
            Assert.AreEqual(expected: 0, actual: meter.Current);

            Task<LlmCompletionResult> b = second.CompleteAsync(request: Request());
            Assert.AreEqual(expected: 1, actual: meter.Current);
            secondGate.SetResult(result: true);
            yield return PlayModeTestAwait.WaitTask(task: b, timeoutSeconds: StubWaitSeconds,
                operationName: "second completion");

            Assert.AreEqual(expected: 1, actual: meter.Peak);
            Assert.AreEqual(expected: 0, actual: meter.Current);
        }

        [UnityTest]
        public IEnumerator InFlightMeter_TwoConcurrentStreams_PeakAtTwo_CountedFromFirstMoveNext()
        {
            InFlightMeter meter = new();
            TaskCompletionSource<bool> gate = OpenGate();
            InFlightCountingLlmClient first = new(inner: new GatedLlmClient(gate: gate.Task), meter: meter);
            InFlightCountingLlmClient second = new(inner: new GatedLlmClient(gate: gate.Task), meter: meter);

            IAsyncEnumerator<LlmStreamChunk> a = first.CompleteStreamingAsync(request: Request()).GetAsyncEnumerator();
            IAsyncEnumerator<LlmStreamChunk> b = second.CompleteStreamingAsync(request: Request()).GetAsyncEnumerator();
            Assert.AreEqual(expected: 0, actual: meter.Current,
                message: "An async iterator runs no code before its first MoveNextAsync.");

            Task<bool> firstChunkA = a.MoveNextAsync().AsTask();
            Task<bool> firstChunkB = b.MoveNextAsync().AsTask();
            Assert.AreEqual(expected: 2, actual: meter.Current,
                message: "Both streams entered the client boundary on their first MoveNextAsync.");

            gate.SetResult(result: true);
            yield return PlayModeTestAwait.WaitTask(task: Task.WhenAll(firstChunkA, firstChunkB),
                timeoutSeconds: StubWaitSeconds,
                operationName: "first stream chunks");
            Assert.IsTrue(condition: firstChunkA.Result && firstChunkB.Result,
                message: "Each stub stream yields one chunk.");
            Assert.AreEqual(expected: 2, actual: meter.Current,
                message: "A stream stays in flight until the inner stream ends.");

            Task<bool> endA = a.MoveNextAsync().AsTask();
            Task<bool> endB = b.MoveNextAsync().AsTask();
            yield return PlayModeTestAwait.WaitTask(task: Task.WhenAll(endA, endB), timeoutSeconds: StubWaitSeconds,
                operationName: "stream ends");
            Assert.IsFalse(condition: endA.Result || endB.Result);
            yield return PlayModeTestAwait.WaitTask(
                task: Task.WhenAll(a.DisposeAsync().AsTask(), b.DisposeAsync().AsTask()),
                timeoutSeconds: StubWaitSeconds, operationName: "stream disposal");

            Assert.AreEqual(expected: 2, actual: meter.Peak);
            Assert.AreEqual(expected: 0, actual: meter.Current);
        }

        [UnityTest]
        public IEnumerator InFlightMeter_SequentialStreams_PeakAtOne_AndDisposeLeavesTheMeter()
        {
            InFlightMeter meter = new();
            TaskCompletionSource<bool> gate = OpenGate();
            gate.SetResult(result: true);
            InFlightCountingLlmClient client = new(inner: new GatedLlmClient(gate: gate.Task), meter: meter);

            IAsyncEnumerator<LlmStreamChunk> a = client.CompleteStreamingAsync(request: Request()).GetAsyncEnumerator();
            Task<bool> firstChunk = a.MoveNextAsync().AsTask();
            yield return PlayModeTestAwait.WaitTask(task: firstChunk, timeoutSeconds: StubWaitSeconds,
                operationName: "first stream chunk");
            Assert.IsTrue(condition: firstChunk.Result);
            Assert.AreEqual(expected: 1, actual: meter.Current);

            // WHY: an abandoned stream is disposed without being read to the end; the meter must still see it leave.
            yield return PlayModeTestAwait.WaitTask(task: a.DisposeAsync().AsTask(), timeoutSeconds: StubWaitSeconds,
                operationName: "abandoned stream");
            Assert.AreEqual(expected: 0, actual: meter.Current);

            IAsyncEnumerator<LlmStreamChunk> b = client.CompleteStreamingAsync(request: Request()).GetAsyncEnumerator();
            Task<bool> secondChunk = b.MoveNextAsync().AsTask();
            yield return PlayModeTestAwait.WaitTask(task: secondChunk, timeoutSeconds: StubWaitSeconds,
                operationName: "second stream chunk");
            Task<bool> secondEnd = b.MoveNextAsync().AsTask();
            yield return PlayModeTestAwait.WaitTask(task: secondEnd, timeoutSeconds: StubWaitSeconds,
                operationName: "second stream end");
            Assert.IsFalse(condition: secondEnd.Result);
            yield return PlayModeTestAwait.WaitTask(task: b.DisposeAsync().AsTask(), timeoutSeconds: StubWaitSeconds,
                operationName: "second stream disposal");

            Assert.AreEqual(expected: 1, actual: meter.Peak);
            Assert.AreEqual(expected: 0, actual: meter.Current);
        }

        private TaskCompletionSource<bool> OpenGate()
        {
            TaskCompletionSource<bool> gate = new();
            _gates.Add(item: gate);
            return gate;
        }

        private static LlmCompletionRequest Request()
        {
            return new LlmCompletionRequest
            {
                AgentRoleId = "InFlightProbe",
                SystemPrompt = "stub",
                UserPayload = "probe"
            };
        }

        /// <summary>Stub request that waits for cancellation, then takes <paramref name="unwindMilliseconds"/> to end.</summary>
        private static async Task HonourCancellationAsync(CancellationToken token, int unwindMilliseconds)
        {
            try
            {
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
            }
            catch (OperationCanceledException)
            {
            }

            if (unwindMilliseconds > 0) await Task.Delay(millisecondsDelay: unwindMilliseconds);
        }

        /// <summary>Stub client whose completion and stream both wait on one gate before answering.</summary>
        private sealed class GatedLlmClient : ILlmClient
        {
            private readonly Task _gate;

            public GatedLlmClient(Task gate)
            {
                _gate = gate;
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                await _gate;
                return new LlmCompletionResult { Ok = true, Content = "done" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await _gate;
                yield return new LlmStreamChunk { Text = "done", IsDone = true };
            }
        }
    }
}
