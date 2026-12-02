using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using CoreAI.Mods.Rbx.Instances;
using CoreAI.Mods.WorldPackages;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Mods.Rbx.Binding;
using CoreAI.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.TestTools;

[assembly: RegisterGenericJobType(type: typeof(BurstRangeJob<CoreAI.Tests.PlayMode.CoreAiWorkPlayModeTests.BackendProbe>))]

namespace CoreAI.Tests.PlayMode
{
    public sealed class CoreAiWorkPlayModeTests
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        [UnityTest]
        public IEnumerator ForcedSlicedCheckpointUsesTheAdapterForProofAndCompression()
        {
            return UniTask.ToCoroutine(async () =>
            {
                RbxWorldPackagePayload payload = CreateCheckpointPayload();
                bool previous = CoreAiWork.ForceSliced;
                CoreAiWork.ForceSliced = true;
                try
                {
                    for (int mode = 0; mode < 2; mode++)
                    {
                        bool prove = mode == 0;
                        FileRbxWorldPackageStore store = new(rootDirectory: Application.temporaryCachePath,
                            defersProvenEncodes: prove, encodeFrameBudget: TimeSpan.Zero);
                        UniTask<RbxPreparedAutoSave> pending = store.PrepareAutoAsync(trigger: "checkpoint probe", payload: payload);
                        await UniTask.NextFrame();
                        Assert.That(actual: pending.Status, expression: Is.EqualTo(expected: UniTaskStatus.Pending));
                        RbxPreparedAutoSave prepared = await pending;
                        Assert.That(actual: prepared.Success, expression: Is.True, message: prepared.Error);
                        Assert.That(actual: UnityWorkScheduler.Default.LastBackend,
                            expression: Is.EqualTo(expected: UnityWorkScheduler.WorkBackend.Sliced));
                        Assert.That(actual: prepared.IsEncodeDeferred, expression: Is.EqualTo(expected: prove));
                        if (prove)
                            Assert.That(actual: prepared.PackageBytesUpperBound, expression: Is.Positive);
                        else
                            CollectionAssert.AreEqual(expected: RbxWorldPackageSerializer.WritePackage(payload: payload),
                                actual: prepared.PackageBytes);
                    }
                }
                finally
                {
                    CoreAiWork.ForceSliced = previous;
                }
            });
        }

        [UnityTest]
        public IEnumerator DefaultAdapterEncodeFinishesWhenCheckpointUrgencyIsRequested()
        {
            return UniTask.ToCoroutine(async () =>
            {
                RbxWorldPackagePayload payload = CreateCheckpointPayload();
                byte[] expected = RbxWorldPackageSerializer.WritePackage(payload: payload);
                bool previous = CoreAiWork.ForceSliced;
                try
                {
                    for (int mode = 0; mode < 2; mode++)
                    {
                        bool sliced = mode != 0;
                        CoreAiWork.ForceSliced = sliced;
                        RbxWorldPackageEncodeUrgency urgency = new();
                        using RbxWorldPackageSerializer.IncrementalEncoder encoder =
                            RbxWorldPackageSerializer.IncrementalEncoder.ForPackage(payload: payload,
                                limits: RbxWorldPackageLimits.Format);
                        UniTask pending = RbxWorldPackageEncodeFrames.RunAsync(encoder: encoder,
                            frameBudget: TimeSpan.Zero, waitForNextFrameAsync: null, cancellationToken: default,
                            urgency: urgency, allowBackground: true);
                        Assert.That(actual: UnityWorkScheduler.Default.LastBackend, expression: Is.EqualTo(expected: sliced
                            ? UnityWorkScheduler.WorkBackend.Sliced : UnityWorkScheduler.WorkBackend.Worker));
                        if (sliced) await UniTask.NextFrame();
                        Assert.That(actual: pending.Status, expression: Is.EqualTo(expected: UniTaskStatus.Pending));

                        int frame = Time.frameCount;
                        urgency.Request();
                        Assert.That(actual: pending.Status, expression: Is.EqualTo(expected: UniTaskStatus.Succeeded));
                        Assert.That(actual: Time.frameCount, expression: Is.EqualTo(expected: frame));
                        Assert.That(actual: encoder.FinishesAtOnce, expression: Is.True);
                        await pending;
                        CollectionAssert.AreEqual(expected: expected, actual: encoder.Result);
                    }
                }
                finally
                {
                    CoreAiWork.ForceSliced = previous;
                }
            });
        }

        private static RbxWorldPackagePayload CreateCheckpointPayload()
        {
            InstanceRegistry registry = new(catalog: ClassCatalog.CreateMvp1());
            RbxDataModel game = DataModelBootstrap.CreateGame(registry: registry);
            return new RbxWorldPackagePayload(capturedAtUtc: DateTime.UtcNow,
                settings: new RbxWorldSettings { WorldId = registry.WorldId },
                tree: InstanceTreeSerializer.Capture(root: game), parts: new Dictionary<InstanceId, PartProperties>(),
                cameraCFrame: null, mods: Array.Empty<RbxWorldModSource>());
        }

#endif
        [UnityTest]
        public IEnumerator ManagedWorkRunsOnTheSelectedBackendAndPublishesOnMain()
        {
            return UniTask.ToCoroutine(async () =>
            {
                int main = Thread.CurrentThread.ManagedThreadId;
                bool previous = CoreAiWork.ForceSliced;
                try
                {
                    for (int mode = 0; mode < 2; mode++)
                    {
                        CoreAiWork.ForceSliced = mode != 0;
#if UNITY_WEBGL && !UNITY_EDITOR
                        bool expectWorker = false;
#else
                        bool expectWorker = mode == 0;
#endif
                        int initialFrame = Time.frameCount;
                        CountWork result = await CoreAiWork.RunAsync(work: new CountWork(), budget: TimeSpan.Zero);
                        Assert.That(actual: Thread.CurrentThread.ManagedThreadId, expression: Is.EqualTo(expected: main));
                        Assert.That(actual: result.Sum, expression: Is.EqualTo(expected: 10));
                        Assert.That(actual: CoreAiWork.Threaded, expression: Is.EqualTo(expected: expectWorker));
                        Assert.That(actual: UnityWorkScheduler.Default.LastBackend, expression: Is.EqualTo(
                            expected: expectWorker ? UnityWorkScheduler.WorkBackend.Worker : UnityWorkScheduler.WorkBackend.Sliced));
                        if (expectWorker)
                            Assert.That(actual: result.ThreadId, expression: Is.Not.EqualTo(expected: main));
                        else
                        {
                            Assert.That(actual: result.ThreadId, expression: Is.EqualTo(expected: main));
                            Assert.That(actual: Time.frameCount - initialFrame, expression: Is.GreaterThanOrEqualTo(expected: 3));
                        }
                    }
                }
                finally
                {
                    CoreAiWork.ForceSliced = previous;
                }
            });
        }

        [UnityTest]
        public IEnumerator ThrowingPostedCallbackDoesNotStopTheSessionLoop()
        {
            return UniTask.ToCoroutine(async () =>
            {
                await CoreAiWork.RunAsync(work: new CountWork(), budget: TimeSpan.Zero);
                SynchronizationContext context = SynchronizationContext.Current;
                int callbacks = 0;
                LogAssert.Expect(type: LogType.Exception, message: new Regex(pattern: "Posted work callback failed."));
                context.Post(d: _ => throw new InvalidOperationException(message: "Posted work callback failed."), state: null);
                context.Post(d: _ => callbacks++, state: null);
                CountWork result = await CoreAiWork.RunAsync(work: new CountWork(), budget: TimeSpan.Zero);
                await UniTask.NextFrame();
                Assert.That(actual: callbacks, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: result.Sum, expression: Is.EqualTo(expected: 10));
                LogAssert.NoUnexpectedReceived();
            });
        }

        [UnityTest]
        public IEnumerator ManagedFailuresAndCancellationReturnToTheMainThread()
        {
            return UniTask.ToCoroutine(async () =>
            {
                bool previous = CoreAiWork.ForceSliced;
                try
                {
                    for (int mode = 0; mode < 2; mode++)
                    {
                        CoreAiWork.ForceSliced = mode != 0;
                        InvalidOperationException failure = new(message: "Work failed.");
                        try
                        {
                            await CoreAiWork.RunAsync(work: new StopWork(failure: failure, cancel: null),
                                budget: TimeSpan.Zero);
                            Assert.Fail(message: "The step exception must reach the awaiter.");
                        }
                        catch (InvalidOperationException actual)
                        {
                            Assert.That(actual: actual, expression: Is.SameAs(expected: failure));
                            Assert.That(actual: PlayerLoopHelper.IsMainThread, expression: Is.True);
                        }

                        using CancellationTokenSource cancel = new();
                        try
                        {
                            await CoreAiWork.RunAsync(work: new StopWork(failure: null, cancel: cancel),
                                budget: TimeSpan.Zero, cancellationToken: cancel.Token);
                            Assert.Fail(message: "Cancellation during the final step must reach the awaiter.");
                        }
                        catch (OperationCanceledException actual)
                        {
                            Assert.That(actual: actual.CancellationToken, expression: Is.EqualTo(expected: cancel.Token));
                            Assert.That(actual: PlayerLoopHelper.IsMainThread, expression: Is.True);
                        }
                    }
                }
                finally
                {
                    CoreAiWork.ForceSliced = previous;
                }
            });
        }

        [UnityTest]
        public IEnumerator AdapterPublishesContextFreeCompletionsOnMainThread()
        {
            return UniTask.ToCoroutine(async () =>
            {
                UnityWorkScheduler scheduler = new();
                int owner = Thread.CurrentThread.ManagedThreadId;
                for (int mode = 0; mode < 2; mode++)
                {
                    scheduler.ForceSliced = mode != 0;
                    using CancellationTokenSource cancel = new();
                    SynchronizationContext saved = SynchronizationContext.Current;
                    Task<(int Thread, Exception Error)> success;
                    Task<(int Thread, Exception Error)> failed;
                    Task<(int Thread, Exception Error)> canceled;
                    SynchronizationContext.SetSynchronizationContext(syncContext: null);
                    try
                    {
                        success = Observe(operation: scheduler.RunAsync(work: new CountWork()));
                        failed = Observe(operation: scheduler.RunAsync(
                            work: new StopWork(failure: new InvalidOperationException(message: "Work failed."),
                                cancel: null)));
                        canceled = Observe(operation: scheduler.RunAsync(work: new StopWork(failure: null, cancel: cancel),
                            cancellationToken: cancel.Token));
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(syncContext: saved);
                    }

                    for (int frame = 0; frame < 180 && !(success.IsCompleted && failed.IsCompleted && canceled.IsCompleted);
                         frame++)
                        await UniTask.NextFrame();

                    Assert.That(actual: success.IsCompleted && failed.IsCompleted && canceled.IsCompleted,
                        expression: Is.True);
                    Assert.That(actual: (await success).Thread, expression: Is.EqualTo(expected: owner));
                    (int failureThread, Exception failure) = await failed;
                    (int cancellationThread, Exception cancellation) = await canceled;
                    Assert.That(actual: failureThread, expression: Is.EqualTo(expected: owner));
                    Assert.That(actual: failure, expression: Is.TypeOf<InvalidOperationException>());
                    Assert.That(actual: cancellationThread, expression: Is.EqualTo(expected: owner));
                    Assert.That(actual: cancellation, expression: Is.TypeOf<OperationCanceledException>());
                }
            });
        }

        [UnityTest]
        public IEnumerator SessionExitCancelsSlicedFacadeWorkAndRunsCleanup()
        {
            return UniTask.ToCoroutine(async () =>
            {
                bool previous = CoreAiWork.ForceSliced;
                CoreAiWork.ForceSliced = true;
                int cleaned = 0;
                Action cleanup = () => cleaned++;
                Task<Exception> managed = ObserveCleanup(operation: CoreAiWork.RunAsync(work: new CountWork(),
                    budget: TimeSpan.Zero), cleanup: cleanup);
                try
                {
                    await UniTask.NextFrame();
                    Assert.That(actual: managed.IsCompleted,
                        expression: Is.False);
                    UnityWorkScheduler.EndSession();
                    Assert.That(actual: cleaned, expression: Is.EqualTo(expected: 1));
                    Assert.That(actual: await managed, expression: Is.TypeOf<OperationCanceledException>());
                }
                finally
                {
                    UnityWorkScheduler.BeginSession();
                    CoreAiWork.ForceSliced = previous;
                }

                CountWork restarted = await CoreAiWork.RunAsync(work: new CountWork(), budget: TimeSpan.Zero);
                Assert.That(actual: restarted.Sum, expression: Is.EqualTo(expected: 10));
            });
        }

        [UnityTest]
        public IEnumerator RegisteredProbeExecutesBurstAndForcedSliceUsesManagedCode()
        {
            return UniTask.ToCoroutine(async () =>
            {
                if (!BurstCompiler.IsEnabled || JobsUtility.JobWorkerCount == 0)
                    Assert.Ignore(message: "This test requires Burst and job workers.");

                UnityWorkScheduler.RegisterBurstKernel<BackendProbe>(declarations: typeof(BackendProbe).Assembly);
                UnityWorkScheduler scheduler = new();
                using NativeArray<int> output = new(length: 1, allocator: Allocator.Persistent);
                await scheduler.ForAsync(count: 1, batchSize: 1, kernel: new BackendProbe { Output = output });
                Assert.That(actual: scheduler.LastBackend, expression: Is.EqualTo(expected: UnityWorkScheduler.WorkBackend.BurstJob));
                Assert.That(actual: output[0], expression: Is.EqualTo(expected: 1));

                scheduler.ForceSliced = true;
                WorkSliceMetrics metrics = new();
                await scheduler.ForAsync(count: 1, batchSize: 1, kernel: new BackendProbe { Output = output }, sliceMetrics: metrics);
                Assert.That(actual: scheduler.LastBackend, expression: Is.EqualTo(expected: UnityWorkScheduler.WorkBackend.Sliced));
                Assert.That(actual: metrics.RangeCount, expression: Is.EqualTo(expected: 1));
                Assert.That(actual: output[0], expression: Is.EqualTo(expected: 2));
            });
        }

        private static async Task<Exception> ObserveCleanup<T>(ValueTask<T> operation, Action cleanup)
        {
            try { await operation; return null; }
            catch (Exception error) { return error; }
            finally { cleanup(); }
        }

        public struct BackendProbe : IBurstRangeKernel
        {
            public NativeArray<int> Output;

            public void Execute(int start, int end)
            {
                int backend = 1;
                MarkManaged(backend: ref backend);
                Output[0] = backend;
            }

            [BurstDiscard]
            private static void MarkManaged(ref int backend) => backend = 2;
        }

        private static async Task<(int Thread, Exception Error)> Observe<T>(ValueTask<T> operation)
        {
            Exception error = null;
            try { await operation.ConfigureAwait(continueOnCapturedContext: false); }
            catch (Exception actual) { error = actual; }
            return (Thread.CurrentThread.ManagedThreadId, error);
        }

        private struct CountWork : IWorkItem
        {
            private int _steps;
            public int Sum { get; private set; }
            public int ThreadId { get; private set; }

            public bool Step()
            {
                ThreadId = Thread.CurrentThread.ManagedThreadId;
                Sum += ++_steps;
                return _steps == 4;
            }
        }

        private readonly struct StopWork : IWorkItem
        {
            private readonly InvalidOperationException _failure;
            private readonly CancellationTokenSource _cancel;

            public StopWork(InvalidOperationException failure, CancellationTokenSource cancel)
            {
                _failure = failure;
                _cancel = cancel;
            }

            public bool Step()
            {
                if (_failure != null) throw _failure;
                _cancel.Cancel();
                return true;
            }
        }
    }
}
