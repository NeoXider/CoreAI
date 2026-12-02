using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;

[assembly: RegisterGenericJobType(type: typeof(CoreAI.Threading.BurstRangeJob<CoreAI.Threading.VoxelColumnNoiseKernel>))]

namespace CoreAI.Threading
{
    /// <summary>Runs Unity work through the PlayerLoop and registered native jobs.</summary>
    public sealed class UnityWorkScheduler : IWorkScheduler
    {
        private static readonly WorkContinuationQueue Main = new(reportError: UnityEngine.Debug.LogException);
        private static readonly List<UnityWorkScheduler> Active = new();
        private static readonly List<NativeWork> Exited = new();
        private static readonly List<WorkRequest> ExitedWorkers = new();
        private static SessionLoop _loop;
        private static bool _exiting;
        private readonly SlicedWorkScheduler _sliced = new(clock: Stopwatch.GetTimestamp, continuations: Main);
        private readonly List<NativeWork> _native = new();
        private readonly List<WorkRequest> _workers = new();
        private bool _active;

        /// <summary>The scheduler shared by the Unity host.</summary>
        public static UnityWorkScheduler Default { get; } = new();

        /// <summary>Runs subsequent managed, kernel and job submissions in slices.</summary>
        public bool ForceSliced { get; set; }

        /// <summary>Elapsed work allowed per PlayerLoop pump.</summary>
        public TimeSpan FrameBudget { get; set; } = TimeSpan.FromMilliseconds(value: 4);

        /// <summary>Whether new managed work can use the native pool in this play session.</summary>
        public bool Threaded => WorkThreadPool.Available && !ForceSliced && CanSubmit;

        internal WorkBackend LastBackend { get; private set; }

        internal enum WorkBackend
        {
            Sliced,
            Worker,
            BurstJob
        }

        /// <summary>Runs a managed work item and publishes its result on the Unity main thread.</summary>
        public ValueTask<T> RunAsync<T>(T work, CancellationToken cancellationToken = default) where T : struct, IWorkItem =>
            RunWithBudget(work: work, budget: FrameBudget, cancellationToken: cancellationToken);

        internal ValueTask<T> RunWithBudget<T>(T work, TimeSpan budget, CancellationToken cancellationToken)
            where T : struct, IWorkItem
        {
            CoreAiWork.AssertMainThread();
            WorkRequest<T> request = WorkRequest<T>.Rent(work: work, cancellationToken: cancellationToken, continuations: Main);
            ValueTask<T> result = request.Result;
            request.MaximumBudgetTicks = BudgetTicks(budget: budget);
            SubmitManaged(request: request);
            return result;
        }

        /// <summary>Runs independent ranges and publishes completion on the Unity main thread.</summary>
        public ValueTask ForAsync<T>(int count, int batchSize, T kernel, CancellationToken cancellationToken = default,
            WorkSliceMetrics sliceMetrics = null) where T : struct, IRangeKernel
        {
            CoreAiWork.AssertMainThread();
            if (count > 0 && batchSize > 0 && !cancellationToken.IsCancellationRequested &&
                CanSubmit && CanUseBurst<T>())
            {
                try { Activate(); }
                catch (Exception error) { return new ValueTask(task: Task.FromException(exception: error)); }

                WorkRequest<EmptyWork> completion = WorkRequest<EmptyWork>.Rent(work: default,
                    cancellationToken: cancellationToken, continuations: Main);
                ValueTask operation = completion.VoidResult;
                int slot = _native.Count;
                try { _native.Add(item: default); }
                catch (Exception error)
                {
                    completion.Fail(error: error);
                    completion.Publish();
                    return operation;
                }

                JobHandle handle;
                try { handle = BurstKernel<T>.Schedule(kernel, count, batchSize); }
                catch (Exception error)
                {
                    _native.RemoveAt(index: slot);
                    completion.Fail(error: error);
                    completion.Publish();
                    return operation;
                }

                LastBackend = WorkBackend.BurstJob;
                _native[index: slot] = new NativeWork(handle: handle, request: completion);
                // WHY: Even when dispatch fails, the tracked handle must finish before the caller releases its buffers.
                try { if (!handle.IsCompleted) JobHandle.ScheduleBatchedJobs(); }
                catch (Exception error) { completion.Fail(error: error); }
                return operation;
            }

            bool sliced = !Threaded || BurstKernel<T>.RequiresRegistration;
            WorkRequest<RangeWork<T>> request = WorkRanges.Rent(count: count, batchSize: batchSize, kernel: kernel,
                cancellationToken: cancellationToken, sliceMetrics: sliced ? sliceMetrics : null, continuations: Main);
            ValueTask result = request.VoidResult;
            if (sliced) SubmitSliced(request: request);
            else SubmitManaged(request: request);
            return result;
        }

        /// <summary>Registers a kernel whose closed job has an explicit AOT declaration in the given assembly.</summary>
        public static void RegisterBurstKernel<T>(Assembly declarations) where T : unmanaged, IBurstRangeKernel
        {
            foreach (RegisterGenericJobTypeAttribute attribute in declarations.GetCustomAttributes<RegisterGenericJobTypeAttribute>())
            {
                if (attribute.ConcreteType != typeof(BurstRangeJob<T>)) continue;
                BurstKernel<T>.Schedule = ScheduleBurst;
                return;
            }

            throw new ArgumentException(message: "The closed Burst job needs a RegisterGenericJobType declaration.",
                paramName: nameof(declarations));
        }

        internal bool CanUseBurst<T>() where T : struct, IRangeKernel
        {
            return !ForceSliced && Application.isPlaying && BurstKernel<T>.Schedule != null &&
                   BurstCompiler.IsEnabled && JobsUtility.JobWorkerCount > 0;
        }

        internal static JobHandle ScheduleBurst<T>(T kernel, int count, int batchSize) where T : unmanaged, IBurstRangeKernel
        {
            IJobParallelForExtensions.EarlyJobInit<BurstRangeJob<T>>();
            return new BurstRangeJob<T> { Kernel = kernel, Count = count, BatchSize = batchSize }
                .Schedule(arrayLength: WorkRanges.Count(count: count, batchSize: batchSize), innerloopBatchCount: 1);
        }

        internal static unsafe VoxelColumnNoiseKernel CreateNoiseKernel(NativeArray<int> heights, int width, uint seed) =>
            new(output: (int*)NativeArrayUnsafeUtility.GetUnsafePtr(nativeArray: heights), width: width, seed: seed);

        static UnityWorkScheduler() => RegisterBurstKernel<VoxelColumnNoiseKernel>(declarations: typeof(UnityWorkScheduler).Assembly);

        internal static bool CanSubmit => !_exiting && Application.isPlaying;

        internal static void BeginSession()
        {
            EndSession();
            _exiting = false;
        }

        internal static void EndSession()
        {
            _exiting = true;
            _loop = null;
            while (Active.Count != 0)
            {
                int last = Active.Count - 1;
                UnityWorkScheduler scheduler = Active[index: last];
                Active.RemoveAt(index: last);
                scheduler._active = false;
                Exited.AddRange(collection: scheduler._native);
                scheduler._native.Clear();
                ExitedWorkers.AddRange(collection: scheduler._workers);
                scheduler._workers.Clear();
                scheduler._sliced.CancelPending();
                scheduler._sliced.PublishCompleted(drainContinuations: false);
            }

            DrainExitedSessions();
        }

        internal static void DrainExitedSessions()
        {
            if (CanSubmit) return;
            PublishNative(work: Exited, exiting: true);
            PublishWorkers(work: ExitedWorkers, exiting: true);
            Main.Drain();
        }

        private void SubmitManaged(WorkRequest request)
        {
            if (!Threaded || request.IsReady)
            {
                SubmitSliced(request: request);
                return;
            }

            Activate();
            LastBackend = WorkBackend.Worker;
            _workers.Add(item: request);
            try
            {
                if (!WorkThreadPool.TryQueue(request: request, publishOnWorker: false))
                    request.Fail(error: new InvalidOperationException(message: "The thread pool rejected the work."));
            }
            catch (Exception error)
            {
                request.Fail(error: error);
            }
        }

        private void SubmitSliced(WorkRequest request)
        {
            LastBackend = WorkBackend.Sliced;
            if (!CanSubmit)
            {
                if (!request.IsReady)
                    request.Fail(error: new InvalidOperationException(message: "A running Unity player loop is required."));
                request.Publish();
                return;
            }

            Activate();
            _sliced.Enqueue(request: request);
        }

        private void Activate()
        {
            EnsureLoop();
            if (_active) return;
            Active.Add(item: this);
            _active = true;
        }

        private static void EnsureLoop()
        {
            if (_loop != null) return;
            SessionLoop loop = new();
            PlayerLoopHelper.AddAction(timing: PlayerLoopTiming.Update, action: loop);
            _loop = loop;
        }

        private static double BudgetTicks(TimeSpan budget) =>
            Math.Max(val1: 0d, val2: budget.TotalSeconds * Stopwatch.Frequency);

        private static void PublishNative(List<NativeWork> work, bool exiting)
        {
            for (int index = work.Count - 1; index >= 0; index--)
            {
                NativeWork item = work[index: index];
                if (!item.Handle.IsCompleted) continue;
                work.RemoveAt(index: index);
                try
                {
                    item.Handle.Complete();
                    if (exiting)
                    {
                        if (!item.Request.IsReady) item.Request.Cancel();
                    }
                    else item.Request.Advance();
                }
                catch (Exception error)
                {
                    item.Request.Fail(error: error);
                }

                item.Request.Publish();
            }
        }

        private static void PublishWorkers(List<WorkRequest> work, bool exiting)
        {
            for (int index = work.Count - 1; index >= 0; index--)
            {
                WorkRequest request = work[index: index];
                if (!request.IsReady) continue;
                work.RemoveAt(index: index);
                if (exiting) request.Cancel();
                request.Publish();
            }
        }

        private sealed class SessionLoop : IPlayerLoopItem
        {
            public bool MoveNext()
            {
                if (_loop != this) return false;
                try
                {
                    Tick();
                    return _loop == this;
                }
                catch (Exception error)
                {
                    UnityEngine.Debug.LogException(exception: error);
                    if (_loop != this) return false;
                    _loop = null;
                    if (CanSubmit)
                    {
                        // WHY: UniTask removes a failed runner. Register its replacement before retiring this item.
                        try { EnsureLoop(); }
                        catch (Exception registrationError) { UnityEngine.Debug.LogException(exception: registrationError); }
                    }

                    return false;
                }
            }

            private static void Tick()
            {
                PublishNative(work: Exited, exiting: true);
                PublishWorkers(work: ExitedWorkers, exiting: true);
                for (int index = Active.Count - 1; index >= 0; index--)
                {
                    UnityWorkScheduler scheduler = Active[index: index];
                    PublishNative(work: scheduler._native, exiting: false);
                    PublishWorkers(work: scheduler._workers, exiting: false);
                    scheduler._sliced.PublishCompleted(drainContinuations: false);
                    scheduler._sliced.Pump(budget: scheduler.FrameBudget);
                    if (scheduler._sliced.HasPendingWork || scheduler._native.Count != 0 || scheduler._workers.Count != 0)
                        continue;
                    scheduler._active = false;
                    Active.RemoveAt(index: index);
                }

                Main.Drain();
            }
        }

        private readonly struct NativeWork
        {
            internal readonly JobHandle Handle;
            internal readonly WorkRequest Request;
            internal NativeWork(JobHandle handle, WorkRequest request)
            {
                Handle = handle;
                Request = request;
            }
        }

        private readonly struct EmptyWork : IWorkItem
        {
            public bool Step() => true;
        }

        private static class BurstKernel<T> where T : struct, IRangeKernel
        {
            internal static readonly bool RequiresRegistration = typeof(IBurstRangeKernel).IsAssignableFrom(c: typeof(T));
            internal static Func<T, int, int, JobHandle> Schedule;
        }
    }

    /// <summary>Runs one nonthrowing Core kernel range per Unity job index.</summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct BurstRangeJob<T> : IJobParallelFor where T : unmanaged, IBurstRangeKernel
    {
        [NativeDisableUnsafePtrRestriction]
        internal T Kernel;
        internal int Count;
        internal int BatchSize;

        /// <summary>Executes the range corresponding to this Unity job index.</summary>
        public void Execute(int index)
        {
            int start = index * BatchSize;
            int remaining = Count - start;
            T copy = Kernel;
            copy.Execute(start: start, end: start + (remaining < BatchSize ? remaining : BatchSize));
        }
    }
}
