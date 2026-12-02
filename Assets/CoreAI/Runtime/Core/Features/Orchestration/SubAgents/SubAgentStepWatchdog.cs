using System;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// The two deadlines of one sub-agent step. The stall deadline is an idle window: every progress report of the
    /// step's request (a streamed chunk, a tool call starting or ending, a retry countdown) re-arms it, so a healthy
    /// step is never cut by a wall clock and only a step that shows nothing for the whole window is. The step
    /// budget is a plain time budget; reaching it asks the team to pause the step at its next safe point, which a
    /// healthy step survives as a checkpoint, not a failure.
    /// <para>
    /// WebGL-safe: no timer and no thread. Each deadline is one <see cref="ILlmAsyncMarshaler.DelayAsync"/> wait at a
    /// time (frame-driven in a Unity host); marking progress is two writes. A stalled window is recognised by the
    /// progress counter, not by the clock, so a host delay that ends early or late cannot fake or hide a stall; the
    /// clock only measures how much of the window is left after progress.
    /// </para>
    /// </summary>
    internal sealed class SubAgentStepWatchdog : IDisposable
    {
        private readonly ILlmAsyncMarshaler _marshaler;
        private readonly IOrchestrationClock _clock;
        private readonly double _stallSeconds;
        private readonly Action _onStall;
        private readonly Action _onBudget;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationToken _stopToken;
        private readonly IDisposable _subscription;
        private long _progressCount;
        private long _lastProgressBits;
        private int _disposed;

        /// <param name="marshaler">Host delay source.</param>
        /// <param name="clock">Time source; only used to size the rest of a window after progress.</param>
        /// <param name="stallSeconds">Idle window; 0 or less disables the stall deadline.</param>
        /// <param name="budgetSeconds">Step time budget; 0 or less disables it.</param>
        /// <param name="progress">The step request's progress signal; null leaves only the plain windows.</param>
        /// <param name="onStall">Called once when the idle window passes without progress.</param>
        /// <param name="onBudget">Called once when the step budget is reached.</param>
        public SubAgentStepWatchdog(
            ILlmAsyncMarshaler marshaler,
            IOrchestrationClock clock,
            double stallSeconds,
            double budgetSeconds,
            LlmRequestProgress progress,
            Action onStall,
            Action onBudget)
        {
            _marshaler = marshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            _clock = clock ?? new StopwatchOrchestrationClock();
            _stallSeconds = stallSeconds;
            _onStall = onStall;
            _onBudget = onBudget;
            // WHY captured up front: after Dispose, reading _stop.Token throws, and a wait may end after it.
            _stopToken = _stop.Token;
            StoreLastProgress(seconds: _clock.NowSeconds);
            _subscription = progress?.Subscribe(listener: Touch);
            if (stallSeconds > 0d) _ = WatchStallAsync();
            if (budgetSeconds > 0d) _ = WatchBudgetAsync(budgetSeconds: budgetSeconds);
        }

        /// <summary>How many times progress was marked.</summary>
        public long ProgressCount => Interlocked.Read(location: ref _progressCount);

        /// <summary>Marks progress; allocation-free and exception-free.</summary>
        public void Touch()
        {
            StoreLastProgress(seconds: _clock.NowSeconds);
            Interlocked.Increment(location: ref _progressCount);
        }

        /// <summary>Stops both deadlines; idempotent.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(location1: ref _disposed, value: 1) == 1) return;

            _subscription?.Dispose();
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        internal static int ToMilliseconds(double seconds)
        {
            double milliseconds = Math.Ceiling(a: seconds * 1000d);
            if (double.IsNaN(d: milliseconds)) return 1;

            return milliseconds >= int.MaxValue ? int.MaxValue : Math.Max(val1: 1, val2: (int)milliseconds);
        }

        private async Task WatchStallAsync()
        {
            double remaining = _stallSeconds;
            while (true)
            {
                long seen = ProgressCount;
                if (!await WaitAsync(seconds: remaining)) return;

                if (ProgressCount == seen)
                {
                    Fire(callback: _onStall);
                    return;
                }

                remaining = _stallSeconds - (_clock.NowSeconds - LoadLastProgress());
                if (remaining <= 0d)
                {
                    Fire(callback: _onStall);
                    return;
                }
            }
        }

        private async Task WatchBudgetAsync(double budgetSeconds)
        {
            if (await WaitAsync(seconds: budgetSeconds)) Fire(callback: _onBudget);
        }

        /// <summary>True when the wait ran out; false when the watchdog was stopped or the host delay faulted.</summary>
        private async Task<bool> WaitAsync(double seconds)
        {
            try
            {
                await _marshaler.DelayAsync(milliseconds: ToMilliseconds(seconds: seconds),
                    cancellationToken: _stopToken);
            }
            catch (Exception)
            {
                // WHY any exception: a host may surface a stopped delay as faulted (the UniTask-to-Task bridge), and a
                // delay that faults for another reason is not an expired deadline either; cutting a healthy step on
                // it would be worse than leaving it bounded by its other limits.
                return false;
            }

            return !_stopToken.IsCancellationRequested;
        }

        private void Fire(Action callback)
        {
            if (Volatile.Read(location: ref _disposed) == 1 || callback == null) return;

            try
            {
                callback();
            }
            catch (Exception)
            {
                // WHY: the callback runs on a detached wait; a throw there must not become an unobserved fault.
            }
        }

        private void StoreLastProgress(double seconds)
        {
            Interlocked.Exchange(location1: ref _lastProgressBits, value: BitConverter.DoubleToInt64Bits(value: seconds));
        }

        private double LoadLastProgress()
        {
            return BitConverter.Int64BitsToDouble(value: Interlocked.Read(location: ref _lastProgressBits));
        }
    }
}
