using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Infrastructure.Llm;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Guards <see cref="UnityMainThreadLlmAsyncMarshaler"/> against regressions where MEAI continues
    /// on the CLR thread pool (<c>ConfigureAwait(false)</c>) and tools must bounce back to the player loop.
    /// </summary>
    public sealed class UnityMainThreadLlmAsyncMarshalerPlayModeTests
    {
        /// <summary>
        /// The Unity player-loop main thread ID as registered by UniTask.
        /// In WebGL / Player test runs NUnit setup can execute on the Editor-side
        /// managed thread, while Unity continuations run on the player-loop thread.
        /// </summary>
        private int _unityMainThreadId;

        [SetUp]
        public void SetUp()
        {
            _unityMainThreadId = PlayerLoopHelper.MainThreadId;
        }

        [UnityTest]
        public IEnumerator AfterSwitchToThreadPool_InvokeAsync_RunsDelegateOnUnityMainManagedThread()
        {
            if (Application.isBatchMode)
            {
                Assert.Ignore(
                    message: "WaitForEndOfFrame is not invoked in batchmode; run this test in the Editor Test Runner.");
                yield break;
            }

            // The marshaler uses a volatile mirror of Application.isPlaying updated via
            // Application.onBeforeRender. We need to wait enough frames for both:
            // (a) Application.isPlaying to be true, and
            // (b) the mirror to be primed by onBeforeRender.
            // Without this, the marshaler may inline on the thread pool (stale mirror = 0).
            for (int frame = 0; frame < 5; frame++) yield return null;

            yield return new WaitForEndOfFrame();

            Assert.IsTrue(condition: Application.isPlaying, message: "Test must run in Play Mode");
#if UNITY_EDITOR
            UnityMainThreadLlmAsyncMarshaler.RefreshEditorPlayModeMirrorForCurrentThread();
#endif

            int mainThreadId = _unityMainThreadId;
            TaskCompletionSource<int> tcs = new();

            UniTask.Void(async () =>
            {
                try
                {
                    await UniTask.SwitchToThreadPool();

#if !UNITY_WEBGL
                    Assert.AreNotEqual(mainThreadId, Thread.CurrentThread.ManagedThreadId,
                        "Fixture must leave the synchronous Unity test thread via SwitchToThreadPool.");
#endif

#if UNITY_EDITOR && !UNITY_WEBGL
                    AsyncLocal<string> workerOnly = new() { Value = "worker" };
#endif
                    int inFactory =
                        await UnityMainThreadLlmAsyncMarshaler.Instance.InvokeAsync(
                            () =>
                            {
#if UNITY_EDITOR && !UNITY_WEBGL
                                Assert.IsNull(anObject: workerOnly.Value,
                                    message: "The Editor main-thread post must not restore the worker's execution context.");
#endif
                                return Task.FromResult(result: Thread.CurrentThread.ManagedThreadId);
                            },
                            cancellationToken: CancellationToken.None);

                    Assert.AreEqual(expected: mainThreadId, actual: inFactory,
                        message:
                        $"Marshaler should run delegate on Unity main thread ({mainThreadId}), but ran on {inFactory}.");
                    tcs.TrySetResult(result: inFactory);
                }
                catch (System.Exception ex)
                {
                    tcs.TrySetException(exception: ex);
                }
            });

            // WHY: a timed wait so a marshaling deadlock fails fast with a diagnostic instead of hanging the run.
            // WaitTask asserts on timeout/fault/cancel.
            yield return PlayModeTestAwait.WaitTask(
                task: tcs.Task, timeoutSeconds: 30f,
                operationName: "marshaler bounce delegate back to Unity main thread");
            Assert.AreEqual(expected: mainThreadId, actual: tcs.Task.Result,
                message: $"Final result should match main thread ({mainThreadId}).");
        }
    }
}
