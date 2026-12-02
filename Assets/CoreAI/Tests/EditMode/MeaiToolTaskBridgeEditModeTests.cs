using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="MeaiToolTaskBridge"/> must let a <c>ConfigureAwait(false)</c> awaiter (MEAI's, inside
    /// its binary) continue inline on the completing call stack even when a derived
    /// <see cref="SynchronizationContext"/> is current. A derived context stands in for Unity's; the
    /// editor's thread pool turns the WebGL hang into an observable hop to another thread.
    /// </summary>
    public sealed class MeaiToolTaskBridgeEditModeTests
    {
        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            // WHY the context is cleared and not merely remembered: the tests below install the exact
            // context each one is about, and one of them blocks on Assert.ThrowsAsync — inheriting the
            // editor's context there is the F12 deadlock shape.
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [Test]
        public void Publish_CompletedBody_ReturnsTheSameTask()
        {
            Task<int> body = Task.FromResult(result: 3);

            Assert.AreSame(expected: body, actual: MeaiToolTaskBridge.Publish(body: body));
        }

        [Test]
        public void Publish_NullBody_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => MeaiToolTaskBridge.Publish<int>(body: null));
        }

        [Test]
        public void Publish_PendingBody_ConfigureAwaitFalseContinuationRunsInlineUnderAHostContext()
        {
            TaskCompletionSource<int> body = new();
            Task<int> surfaced = MeaiToolTaskBridge.Publish(body: body.Task);
            int continuationThread = -1;
            Task observer = ObserveLikeMeai(task: surfaced, id => continuationThread = id);
            HostSynchronizationContext host = new();
            SynchronizationContext.SetSynchronizationContext(syncContext: host);
            int completingThread = Environment.CurrentManagedThreadId;

            body.SetResult(result: 7);

            Assert.IsTrue(condition: observer.IsCompleted,
                message: "the ConfigureAwait(false) continuation must have run inline, before SetResult returned");
            Assert.AreEqual(expected: completingThread, actual: continuationThread,
                message:
                "the continuation hopped to another thread: that is a thread-pool continuation, which never runs in the WebGL player");
            Assert.AreEqual(expected: 7, actual: surfaced.Result);
            Assert.AreSame(expected: host, actual: SynchronizationContext.Current,
                message: "the host context must be restored after publishing");
        }

        /// <summary>
        /// The mechanism the bridge exists for. If a future runtime inlines this continuation, the
        /// bridge has become redundant and this test says so.
        /// </summary>
        [Test]
        public void RawPendingBody_ConfigureAwaitFalseContinuationLeavesTheCompletingThreadUnderAHostContext()
        {
            TaskCompletionSource<int> body = new();
            int continuationThread = -1;
            Task observer = ObserveLikeMeai(task: body.Task, id => continuationThread = id);
            SynchronizationContext.SetSynchronizationContext(syncContext: new HostSynchronizationContext());
            int completingThread = Environment.CurrentManagedThreadId;

            body.SetResult(result: 7);

            Assert.IsTrue(condition: observer.Wait(timeout: TimeSpan.FromSeconds(value: 5)),
                message: "the raw continuation never ran at all");
            Assert.AreNotEqual(expected: completingThread, actual: continuationThread,
                message: "without the bridge the continuation is expected to be queued to the thread pool");
        }

        [Test]
        public void Publish_FaultedBody_SurfacesTheOriginalException()
        {
            TaskCompletionSource<int> body = new();
            Task<int> surfaced = MeaiToolTaskBridge.Publish(body: body.Task);

            body.SetException(exception: new InvalidOperationException(message: "boom"));

            InvalidOperationException ex = Assert.ThrowsAsync<InvalidOperationException>(async () => await surfaced);
            Assert.AreEqual(expected: "boom", actual: ex.Message);
        }

        [Test]
        public void Publish_CanceledBody_SurfacesCancellation()
        {
            TaskCompletionSource<int> body = new();
            Task<int> surfaced = MeaiToolTaskBridge.Publish(body: body.Task);

            body.SetCanceled();

            Assert.IsTrue(condition: surfaced.IsCanceled);
        }

        private static async Task ObserveLikeMeai(Task<int> task, Action<int> onContinued)
        {
            await task.ConfigureAwait(continueOnCapturedContext: false);
            onContinued(obj: Environment.CurrentManagedThreadId);
        }

        private sealed class HostSynchronizationContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
                d(state: state);
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                d(state: state);
            }
        }
    }
}
