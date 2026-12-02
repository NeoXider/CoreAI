using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace CoreAI.Threading
{
    /// <summary>One bounded step over detached data. Return true when the resulting state is ready.</summary>
    public interface IWorkItem
    {
        bool Step();
    }

    /// <summary>Independent ranges of detached data. Concurrent ranges must write disjoint outputs.</summary>
    public interface IRangeKernel
    {
        void Execute(int start, int end);
    }

    /// <summary>
    /// A kernel that can run in Burst. Execute must be nonthrowing, including in players. Report
    /// domain failures through output data so every backend exposes the same result.
    /// </summary>
    public interface IBurstRangeKernel : IRangeKernel { }

    /// <summary>Main-thread time spent running a single sliced operation.</summary>
    public sealed class WorkSliceMetrics
    {
        private static readonly Stack<WorkSliceMetrics> Pool = new();
        private long _ticks;

        /// <summary>Total elapsed time executing the operation's sliced ranges.</summary>
        public double Milliseconds => _ticks * 1000d / Stopwatch.Frequency;

        /// <summary>Number of ranges measured.</summary>
        public int RangeCount { get; private set; }

        internal void Add(long ticks)
        {
            _ticks += ticks;
            RangeCount++;
        }

        internal static WorkSliceMetrics Rent()
        {
            lock (Pool) return Pool.Count == 0 ? new WorkSliceMetrics() : Pool.Pop();
        }

        internal void Return()
        {
            _ticks = 0;
            RangeCount = 0;
            lock (Pool) Pool.Push(item: this);
        }
    }

    /// <summary>
    /// Schedules detached pure data. Capture Unity objects, Lua state and live Rbx instances on their
    /// owning thread. Await each result once. Cancellation and work faults arrive through the awaitable.
    /// </summary>
    public interface IWorkScheduler
    {
        ValueTask<T> RunAsync<T>(T work, CancellationToken cancellationToken = default) where T : struct, IWorkItem;

        ValueTask ForAsync<T>(int count, int batchSize, T kernel, CancellationToken cancellationToken = default,
            WorkSliceMetrics sliceMetrics = null) where T : struct, IRangeKernel;
    }

    /// <summary>Default scheduler for plain .NET hosts with managed threads.</summary>
    public sealed class ThreadPoolWorkScheduler : IWorkScheduler
    {
        /// <summary>The shared thread-pool scheduler.</summary>
        public static ThreadPoolWorkScheduler Default { get; } = new();

        /// <summary>Runs a managed work item to completion on the .NET thread pool.</summary>
        public ValueTask<T> RunAsync<T>(T work, CancellationToken cancellationToken = default) where T : struct, IWorkItem
        {
            WorkRequest<T> request = WorkRequest<T>.Rent(work: work, cancellationToken: cancellationToken);
            ValueTask<T> result = request.Result;
            Dispatch(request: request);
            return result;
        }

        /// <summary>Processes independent ranges on the .NET thread pool.</summary>
        public ValueTask ForAsync<T>(int count, int batchSize, T kernel, CancellationToken cancellationToken = default,
            WorkSliceMetrics sliceMetrics = null) where T : struct, IRangeKernel
        {
            WorkRequest<RangeWork<T>> request = WorkRanges.Rent(count: count, batchSize: batchSize, kernel: kernel,
                cancellationToken: cancellationToken);
            ValueTask result = request.VoidResult;
            Dispatch(request: request);
            return result;
        }

        private static void Dispatch(WorkRequest request)
        {
            if (!request.IsReady)
            {
#if !UNITY_WEBGL && !UNITY_5_3_OR_NEWER
                if (WorkThreadPool.TryQueue(request: request, publishOnWorker: true)) return;
                request.Fail(error: new InvalidOperationException(message: "The thread pool rejected the work."));
#else
                request.Fail(error: new PlatformNotSupportedException(message: "The plain pool scheduler requires a threaded .NET host outside Unity."));
#endif
            }

            request.Publish();
        }
    }

    internal static class WorkThreadPool
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        private static readonly WaitCallback Execute = state => ((WorkRequest)state).ExecuteOnWorker(publish: false);
        private static readonly WaitCallback ExecuteAndPublish = state => ((WorkRequest)state).ExecuteOnWorker(publish: true);
        internal const bool Available = true;
#else
        internal const bool Available = false;
#endif

        internal static bool TryQueue(WorkRequest request, bool publishOnWorker)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            return ThreadPool.UnsafeQueueUserWorkItem(callBack: publishOnWorker ? ExecuteAndPublish : Execute, state: request);
#else
            return false;
#endif
        }
    }

    /// <summary>
    /// A scheduler for a single-threaded host. Call PublishCompleted at the next tick and then Pump.
    /// Result continuations run during publication, outside the compute budget.
    /// </summary>
    public sealed class SlicedWorkScheduler : IWorkScheduler
    {
        private static readonly Func<long> DefaultClock = Stopwatch.GetTimestamp;
        private readonly Queue<WorkRequest> _pending = new();
        private readonly Queue<WorkRequest> _completed = new();
        private readonly Func<long> _clock;
        private readonly WorkContinuationQueue _continuations;
        private bool _pumping;
        private bool _publishing;

        /// <summary>Uses a monotonic clock for the host's frame budget.</summary>
        public SlicedWorkScheduler() : this(clock: DefaultClock) { }

        internal SlicedWorkScheduler(Func<long> clock, WorkContinuationQueue continuations = null)
        {
            _clock = clock;
            _continuations = continuations ?? new WorkContinuationQueue();
        }

        /// <summary>Whether the host still owes work or result publication.</summary>
        public bool HasPendingWork => _pending.Count != 0 || _completed.Count != 0 || _continuations.HasPending;

        /// <summary>Queues a managed work item to advance during host pumps.</summary>
        public ValueTask<T> RunAsync<T>(T work, CancellationToken cancellationToken = default) where T : struct, IWorkItem
        {
            WorkRequest<T> request = WorkRequest<T>.Rent(work: work, cancellationToken: cancellationToken, continuations: _continuations);
            ValueTask<T> result = request.Result;
            Enqueue(request: request);
            return result;
        }

        /// <summary>Queues independent ranges to advance during host pumps.</summary>
        public ValueTask ForAsync<T>(int count, int batchSize, T kernel, CancellationToken cancellationToken = default,
            WorkSliceMetrics sliceMetrics = null) where T : struct, IRangeKernel
        {
            WorkRequest<RangeWork<T>> request = WorkRanges.Rent(count: count, batchSize: batchSize, kernel: kernel,
                cancellationToken: cancellationToken, sliceMetrics: sliceMetrics, continuations: _continuations);
            ValueTask result = request.VoidResult;
            Enqueue(request: request);
            return result;
        }

        /// <summary>
        /// Steps the queue in round-robin order, checking the shared budget between steps. A zero
        /// budget runs one step. This method never publishes results.
        /// </summary>
        public void Pump(TimeSpan budget)
        {
            if (_pumping || _publishing || _pending.Count == 0) return;
            _pumping = true;
            try
            {
                long start = _clock();
                long previous = start;
                long longest = 0;
                double ticks = Math.Max(val1: 0d, val2: budget.TotalSeconds * Stopwatch.Frequency);
                do
                {
                    WorkRequest request = _pending.Dequeue();
                    ticks = Math.Min(val1: ticks, val2: request.MaximumBudgetTicks);
                    request.Advance();
                    if (request.IsReady) _completed.Enqueue(item: request);
                    else _pending.Enqueue(item: request);
                    if (_pending.Count == 0) break;

                    long now = _clock();
                    longest = Math.Max(val1: longest, val2: now - previous);
                    previous = now;
                    if (now - start >= ticks || longest > ticks - (now - start)) break;
                } while (true);
            }
            finally
            {
                _pumping = false;
            }
        }

        /// <summary>Publishes completed results on the calling thread without capturing a scheduler context.</summary>
        public void PublishCompleted() => PublishCompleted(drainContinuations: true);

        internal void PublishCompleted(bool drainContinuations)
        {
            if (_pumping || _publishing) return;
            _publishing = true;
            try
            {
                int count = _completed.Count;
                for (int i = 0; i < count && _completed.Count != 0; i++) _completed.Dequeue().Publish();
            }
            finally
            {
                _publishing = false;
            }

            if (drainContinuations) _continuations.Drain();
        }

        internal void CancelPending()
        {
            foreach (WorkRequest completed in _completed) completed.Cancel();
            while (_pending.Count != 0)
            {
                WorkRequest request = _pending.Dequeue();
                request.Cancel();
                _completed.Enqueue(item: request);
            }
        }

        internal void Enqueue(WorkRequest request)
        {
            if (request.IsReady) _completed.Enqueue(item: request);
            else _pending.Enqueue(item: request);
        }
    }

    internal abstract class WorkRequest
    {
        private int _ready;
        protected CancellationToken Token;
        protected Exception Error;
        internal double MaximumBudgetTicks;
        internal bool IsReady => Volatile.Read(location: ref _ready) != 0;

        protected void Begin(CancellationToken cancellationToken)
        {
            _ready = 0;
            Token = cancellationToken;
            Error = null;
            MaximumBudgetTicks = double.MaxValue;
            if (Token.IsCancellationRequested) Fail(error: new OperationCanceledException(token: Token));
        }

        internal void Cancel() => Fail(error: new OperationCanceledException(token: new CancellationToken(canceled: true)));

        internal void Fail(Exception error)
        {
            Error = error;
            Volatile.Write(location: ref _ready, value: 1);
        }

        internal bool Advance()
        {
            if (IsReady) return true;
            try
            {
                Token.ThrowIfCancellationRequested();
                if (!Step()) return false;
                Token.ThrowIfCancellationRequested();
                Volatile.Write(location: ref _ready, value: 1);
            }
            catch (Exception exception)
            {
                Fail(error: exception);
            }

            return true;
        }

        internal void ExecuteOnWorker(bool publish)
        {
            while (!Advance()) { }
            if (publish) Publish();
        }

        protected abstract bool Step();

        internal abstract void Publish();
    }

    internal sealed class WorkRequest<T> : WorkRequest, IValueTaskSource<T>, IValueTaskSource where T : struct, IWorkItem
    {
        private static readonly object PoolSync = new();
        private static WorkRequest<T> _pool;
        private WorkRequest<T> _next;
        private ManualResetValueTaskSourceCore<T> _completion;
        private T _work;
        private int _recycle;
        private WorkContinuationQueue _continuations;
        private Action<object> _continuation;
        private object _continuationState;
        private bool _registered;
        private int _published;

        internal ValueTask<T> Result => new(source: this, token: _completion.Version);
        internal ValueTask VoidResult => new(source: this, token: _completion.Version);

        internal static WorkRequest<T> Rent(T work, CancellationToken cancellationToken, WorkContinuationQueue continuations = null)
        {
            WorkRequest<T> request;
            lock (PoolSync)
            {
                request = _pool;
                if (request != null) _pool = request._next;
            }

            request ??= new WorkRequest<T>();
            request._next = null;
            request._work = work;
            request._continuations = continuations;
            request.Begin(cancellationToken: cancellationToken);
            return request;
        }

        protected override bool Step() => _work.Step();

        internal void InitializeWork(T work) => _work = work;

        internal override void Publish()
        {
            try
            {
                if (_continuations == null)
                {
                    if (Error == null) _completion.SetResult(result: _work);
                    else _completion.SetException(error: Error);
                    return;
                }

                lock (this)
                {
                    // WHY: The hosted source never registers with the CLR continuation scheduler, even after publication.
                    Volatile.Write(location: ref _published, value: 1);
                    if (_continuation != null) _continuations.Enqueue(action: _continuation, state: _continuationState);
                }
            }
            finally
            {
                RecycleWhenBothDone();
            }
        }

        public T GetResult(short token)
        {
            if (GetStatus(token: token) == ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException(message: "Work must complete before reading its result.");
            try
            {
                if (_continuations == null) return _completion.GetResult(token: token);
                if (Error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(source: Error);
                return _work;
            }
            finally
            {
                RecycleWhenBothDone();
            }
        }

        void IValueTaskSource.GetResult(short token) => GetResult(token: token);

        public ValueTaskSourceStatus GetStatus(short token)
        {
            ValidateToken(token: token);
            if (_continuations == null) return _completion.GetStatus(token: token);
            if (Volatile.Read(location: ref _published) == 0) return ValueTaskSourceStatus.Pending;
            if (Error == null) return ValueTaskSourceStatus.Succeeded;
            return Error is OperationCanceledException ? ValueTaskSourceStatus.Canceled : ValueTaskSourceStatus.Faulted;
        }

        public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (_continuations == null)
            {
                _completion.OnCompleted(continuation: continuation, state: state, token: token, flags: flags);
                return;
            }

            lock (this)
            {
                ValidateToken(token: token);
                if (_registered) throw new InvalidOperationException(message: "Work accepts one continuation.");
                _registered = true;
                if (_published != 0) _continuations.Enqueue(action: continuation, state: state);
                else
                {
                    _continuation = continuation;
                    _continuationState = state;
                }
            }
        }

        private void ValidateToken(short token)
        {
            if (token != _completion.Version)
                throw new InvalidOperationException(message: "The work result has already been consumed.");
        }

        private void RecycleWhenBothDone()
        {
            // WHY: A continuation can consume the result before the publisher has returned from SetResult.
            if (Interlocked.Increment(location: ref _recycle) != 2) return;
            _work = default;
            Token = default;
            Error = null;
            _continuations = null;
            _continuation = null;
            _continuationState = null;
            _registered = false;
            _published = 0;
            _completion.Reset();
            _recycle = 0;
            lock (PoolSync)
            {
                _next = _pool;
                _pool = this;
            }
        }
    }

    internal struct RangeWork<T> : IWorkItem where T : struct, IRangeKernel
    {
        internal int Count;
        internal int BatchSize;
        internal T Kernel;
        internal WorkSliceMetrics Metrics;
        private int _start;

        public bool Step()
        {
            if (_start == Count) return true;
            int end = _start + Math.Min(val1: BatchSize, val2: Count - _start);
            T copy = Kernel;
            if (Metrics == null) copy.Execute(start: _start, end: end);
            else
            {
                long start = Stopwatch.GetTimestamp();
                try { copy.Execute(start: _start, end: end); }
                finally { Metrics.Add(ticks: Stopwatch.GetTimestamp() - start); }
            }

            _start = end;
            return _start == Count;
        }
    }

    internal static class WorkRanges
    {
        internal static WorkRequest<RangeWork<T>> Rent<T>(int count, int batchSize, T kernel,
            CancellationToken cancellationToken, WorkSliceMetrics sliceMetrics = null, WorkContinuationQueue continuations = null)
            where T : struct, IRangeKernel
        {
            WorkRequest<RangeWork<T>> request = WorkRequest<RangeWork<T>>.Rent(
                work: new RangeWork<T> { Count = count, BatchSize = batchSize, Kernel = kernel, Metrics = sliceMetrics },
                cancellationToken: cancellationToken, continuations: continuations);
            if (!request.IsReady && (count < 0 || batchSize <= 0))
                request.Fail(error: new ArgumentOutOfRangeException(paramName: count < 0 ? nameof(count) : nameof(batchSize)));
            return request;
        }

        internal static int Count(int count, int batchSize) => count == 0 ? 0 : (count - 1) / batchSize + 1;
    }
}
