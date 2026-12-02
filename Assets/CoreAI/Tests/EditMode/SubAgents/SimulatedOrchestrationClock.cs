using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// Simulated time for sub-agent tests: one object that is both the host delay (<see cref="ILlmAsyncMarshaler"/>)
    /// and the clock (<see cref="IOrchestrationClock"/>), so a delay ends exactly when simulated time reaches it and
    /// minutes of a task take no real time. A delay completes inline in <see cref="AdvanceTo"/>, like a frame-pumped
    /// host delay completes on the player loop, never on a timer or a thread-pool thread.
    /// </summary>
    internal sealed class SimulatedOrchestrationClock : ILlmAsyncMarshaler, IOrchestrationClock
    {
        private readonly object _lock = new();
        private readonly List<Pending> _pending = new();
        private double _now = 1000d;
        private long _sequence;

        /// <inheritdoc />
        public double NowSeconds
        {
            get
            {
                lock (_lock)
                {
                    return _now;
                }
            }
        }

        /// <summary>Simulated seconds since the clock was created.</summary>
        public double Elapsed => NowSeconds - 1000d;

        /// <summary>Delays that have not ended yet.</summary>
        public int PendingCount
        {
            get
            {
                lock (_lock)
                {
                    return _pending.Count;
                }
            }
        }

        /// <inheritdoc />
        public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken: cancellationToken);

            Pending pending;
            lock (_lock)
            {
                pending = new Pending(due: _now + Math.Max(val1: 0, val2: milliseconds) / 1000d, sequence: ++_sequence);
                _pending.Add(item: pending);
            }

            if (cancellationToken.CanBeCanceled)
                pending.Registration = cancellationToken.Register(() =>
                {
                    lock (_lock)
                    {
                        _pending.Remove(item: pending);
                    }

                    pending.Source.TrySetCanceled(cancellationToken: cancellationToken);
                });

            return pending.Source.Task;
        }

        /// <inheritdoc />
        public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
        {
            return factory();
        }

        /// <summary>Moves time forward by <paramref name="seconds"/>, ending every delay that falls due on the way.</summary>
        public void Advance(double seconds)
        {
            AdvanceTo(target: NowSeconds + Math.Max(val1: 0d, val2: seconds));
        }

        /// <summary>
        /// Moves time to <paramref name="target"/>; each delay that falls due ends at its own due time, in due order,
        /// and a delay started by what ran meanwhile ends too when it falls due before the target.
        /// </summary>
        public void AdvanceTo(double target)
        {
            while (true)
            {
                Pending next = null;
                lock (_lock)
                {
                    foreach (Pending pending in _pending)
                        if (pending.Due <= target &&
                            (next == null || pending.Due < next.Due ||
                             (pending.Due == next.Due && pending.Sequence < next.Sequence)))
                            next = pending;

                    if (next == null)
                    {
                        if (target > _now) _now = target;
                        return;
                    }

                    _pending.Remove(item: next);
                    if (next.Due > _now) _now = next.Due;
                }

                next.Registration.Dispose();
                next.Source.TrySetResult(result: true);
            }
        }

        /// <summary>
        /// Advances from one due delay to the next until <paramref name="condition"/> holds, at most
        /// <paramref name="maxSeconds"/> of simulated time; between steps it lets continuations that left the
        /// completing call stack (the tool loop's own awaits) settle. Fails the test when the condition never holds.
        /// </summary>
        public async Task RunUntilAsync(Func<bool> condition, double maxSeconds, string because)
        {
            double limit = NowSeconds + maxSeconds;
            while (true)
            {
                await SettleAsync();
                if (condition()) return;

                double next = NextDue();
                if (double.IsNaN(d: next) || next > limit)
                {
                    await SettleAsync();
                    if (condition()) return;

                    Assert.Fail(message: because + " (simulated " + Elapsed.ToString(format: "0.#") + " s, " +
                                         PendingCount + " delays pending)");
                }

                AdvanceTo(target: next);
            }
        }

        private double NextDue()
        {
            lock (_lock)
            {
                double next = double.NaN;
                foreach (Pending pending in _pending)
                    if (double.IsNaN(d: next) || pending.Due < next)
                        next = pending.Due;

                return next;
            }
        }

        private static async Task SettleAsync()
        {
            for (int i = 0; i < 3; i++) await Task.Delay(millisecondsDelay: 1);
        }

        private sealed class Pending
        {
            public Pending(double due, long sequence)
            {
                Due = due;
                Sequence = sequence;
            }

            public readonly double Due;
            public readonly long Sequence;
            public readonly TaskCompletionSource<bool> Source = new(creationOptions: TaskCreationOptions.None);
            public CancellationTokenRegistration Registration;
        }
    }
}
