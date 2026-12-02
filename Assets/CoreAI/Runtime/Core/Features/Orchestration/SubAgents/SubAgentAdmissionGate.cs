using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// First-in, first-out async gate that bounds how many sub-agents of one plan run at once.
    /// <para>
    /// WebGL-safe by construction: no thread, no timer, no blocking wait. A waiter is a plain task source
    /// created without <c>RunContinuationsAsynchronously</c> (that flag hands continuations to a thread pool a
    /// WebGL player does not have), and every waiter is completed after the lock is released, because its
    /// continuation runs inline on the completing call and may come straight back into this gate.
    /// </para>
    /// </summary>
    internal sealed class SubAgentAdmissionGate
    {
        private readonly object _lock = new();
        private readonly LinkedList<Waiter> _waiters = new();
        private readonly Func<int> _capacity;
        private int _active;

        /// <summary>A gate of a fixed <paramref name="capacity"/>; 0 or less is no cap.</summary>
        internal SubAgentAdmissionGate(int capacity) : this(capacity: () => capacity)
        {
        }

        /// <summary>A gate whose capacity is read at every admission (0 or less is no cap), so it changes at runtime.</summary>
        internal SubAgentAdmissionGate(Func<int> capacity)
        {
            _capacity = capacity ?? (() => 0);
        }

        private bool HasRoomLocked()
        {
            int capacity = _capacity();
            return capacity <= 0 || _active < capacity;
        }

        /// <summary>Runs holding a slot now.</summary>
        internal int Active
        {
            get
            {
                lock (_lock)
                {
                    return _active;
                }
            }
        }

        /// <summary>Delegations waiting for a slot now.</summary>
        internal int Waiting
        {
            get
            {
                lock (_lock)
                {
                    return _waiters.Count;
                }
            }
        }

        /// <summary>
        /// Completes when a slot is held by the caller, who must call <see cref="Release"/> exactly once
        /// afterwards. Cancelled when <paramref name="cancellationToken"/> fires while still waiting.
        /// </summary>
        internal Task WaitAsync(CancellationToken cancellationToken)
        {
            Waiter waiter;
            lock (_lock)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled(cancellationToken: cancellationToken);

                if (_waiters.Count == 0 && HasRoomLocked())
                {
                    _active++;
                    return Task.CompletedTask;
                }

                waiter = new Waiter();
                waiter.Node = _waiters.AddLast(value: waiter);
            }

            return AwaitAdmissionAsync(waiter: waiter, cancellationToken: cancellationToken);
        }

        private async Task AwaitAdmissionAsync(Waiter waiter, CancellationToken cancellationToken)
        {
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                CancelWaiter(waiter: waiter, cancellationToken: cancellationToken));
            await waiter.Source.Task;
        }

        /// <summary>Gives the caller's slot to the next waiter, or frees it.</summary>
        internal void Release()
        {
            AdmitWaiting(releaseSlot: true);
        }

        internal void CapacityChanged()
        {
            AdmitWaiting(releaseSlot: false);
        }

        private void AdmitWaiting(bool releaseSlot)
        {
            List<Waiter> admitted = null;
            lock (_lock)
            {
                if (releaseSlot && _active > 0) _active--;

                // WHY a loop: a capacity raised at runtime admits every waiter that now fits, not only one.
                while (_waiters.First != null && HasRoomLocked())
                {
                    Waiter next = _waiters.First.Value;
                    _waiters.RemoveFirst();
                    next.Node = null;
                    _active++;
                    (admitted ??= new List<Waiter>()).Add(item: next);
                }
            }

            if (admitted == null) return;

            foreach (Waiter next in admitted) next.Source.TrySetResult(result: true);
        }

        private void CancelWaiter(Waiter waiter, CancellationToken cancellationToken)
        {
            bool removed = false;
            lock (_lock)
            {
                if (waiter.Node != null)
                {
                    _waiters.Remove(node: waiter.Node);
                    waiter.Node = null;
                    removed = true;
                }
            }

            if (removed) waiter.Source.TrySetCanceled(cancellationToken: cancellationToken);
        }

        private sealed class Waiter
        {
            public readonly TaskCompletionSource<bool> Source = new(creationOptions: TaskCreationOptions.None);
            public LinkedListNode<Waiter> Node;
        }
    }
}
