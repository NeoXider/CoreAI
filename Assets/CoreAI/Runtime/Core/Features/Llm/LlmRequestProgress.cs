using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// A per-request "still working" signal. Whoever can see a request make progress that produces no streamed
    /// text (a tool call of the request's own turn, a sub-agent the request is waiting for) calls
    /// <see cref="Report"/>; an idle deadline subscribed to it re-arms instead of cutting a busy request off at
    /// the wall-clock window. A request nobody reports for keeps its plain deadline, so a silent request still
    /// times out exactly as before.
    /// <para>
    /// <see cref="Report"/> is allocation-free and never throws: it runs inside tool bookkeeping and plan state
    /// changes. Listeners are called synchronously on the reporting thread and must be cheap; a throwing
    /// listener is ignored so it cannot break the reporter. Thread-safe.
    /// </para>
    /// </summary>
    public sealed class LlmRequestProgress
    {
        private static readonly Action[] NoListeners = Array.Empty<Action>();

        private readonly object _gate = new();
        private readonly object _idleGate = new();
        private Action[] _listeners = NoListeners;
        private long _reports;
        private string _status = "";
        private int _idleSuspensions;
        private IdleState _idleState = new(revision: 0, suspended: false, timestamp: 0);

        /// <summary>How many times progress was reported.</summary>
        public long Reports => Interlocked.Read(location: ref _reports);

        /// <summary>Ephemeral request status, such as a retry countdown. Never conversation content.</summary>
        public string Status => Volatile.Read(location: ref _status);

        /// <summary>Whether this turn is waiting for player input.</summary>
        public bool IsIdleDeadlineSuspended => Idle.Suspended;

        /// <summary>Pauses the idle window until the returned handle is disposed.</summary>
        public IDisposable SuspendIdleDeadline()
        {
            ChangeIdleSuspensions(delta: 1);
            return new IdleSuspension(owner: this);
        }

        internal IdleState Idle => Volatile.Read(location: ref _idleState);
        internal long IdleRevision => Idle.Revision;

        /// <summary>Commits an idle expiry only while the timer's suspension state is current.</summary>
        internal bool TryExpireIdleDeadline(long revision, Func<bool> expire)
        {
            lock (_idleGate)
                return !_idleState.Suspended && _idleState.Revision == revision && expire();
        }

        private void ChangeIdleSuspensions(int delta)
        {
            IdleState previous;
            lock (_idleGate)
            {
                _idleSuspensions += delta;
                bool suspended = _idleSuspensions > 0;
                previous = _idleState;
                if (previous.Suspended == suspended) return;
                Volatile.Write(location: ref _idleState,
                    value: new IdleState(revision: previous.Revision + 1, suspended: suspended,
                        timestamp: Stopwatch.GetTimestamp()));
            }
            Report();
            previous.SignalChange();
        }

        /// <summary>A suspension boundary and the signal that invalidates timers based on it.</summary>
        internal sealed class IdleState
        {
            private readonly TaskCompletionSource<bool> _changed = new();

            internal IdleState(long revision, bool suspended, long timestamp)
            {
                Revision = revision;
                Suspended = suspended;
                Timestamp = timestamp;
            }

            internal long Revision { get; }
            internal bool Suspended { get; }
            internal long Timestamp { get; }
            internal Task Changed => _changed.Task;
            internal void SignalChange() => _changed.TrySetResult(result: true);
        }

        /// <summary>Updates the ephemeral status and notifies existing progress subscribers.</summary>
        public void ReportStatus(string status)
        {
            Volatile.Write(location: ref _status, value: status ?? "");
            Report();
        }

        /// <summary>Reports progress to every current listener.</summary>
        public void Report()
        {
            Interlocked.Increment(location: ref _reports);
            Action[] listeners = Volatile.Read(location: ref _listeners);
            for (int i = 0; i < listeners.Length; i++)
                try
                {
                    listeners[i]();
                }
                catch (Exception)
                {
                    // WHY: a deadline that failed to re-arm must not fail the tool call or plan change reporting it.
                }
        }

        /// <summary>Adds <paramref name="listener"/> until the returned handle is disposed.</summary>
        public IDisposable Subscribe(Action listener)
        {
            if (listener == null) throw new ArgumentNullException(paramName: nameof(listener));

            lock (_gate)
            {
                Action[] next = new Action[_listeners.Length + 1];
                Array.Copy(sourceArray: _listeners, destinationArray: next, length: _listeners.Length);
                next[next.Length - 1] = listener;
                Volatile.Write(location: ref _listeners, value: next);
            }

            return new Subscription(owner: this, listener: listener);
        }

        private void Unsubscribe(Action listener)
        {
            lock (_gate)
            {
                int index = Array.IndexOf(array: _listeners, value: listener);
                if (index < 0) return;

                if (_listeners.Length == 1)
                {
                    Volatile.Write(location: ref _listeners, value: NoListeners);
                    return;
                }

                Action[] next = new Action[_listeners.Length - 1];
                Array.Copy(sourceArray: _listeners, sourceIndex: 0, destinationArray: next, destinationIndex: 0,
                    length: index);
                Array.Copy(sourceArray: _listeners, sourceIndex: index + 1, destinationArray: next,
                    destinationIndex: index, length: _listeners.Length - index - 1);
                Volatile.Write(location: ref _listeners, value: next);
            }
        }

        private sealed class Subscription : IDisposable
        {
            private LlmRequestProgress _owner;
            private readonly Action _listener;

            public Subscription(LlmRequestProgress owner, Action listener)
            {
                _owner = owner;
                _listener = listener;
            }

            public void Dispose()
            {
                Interlocked.Exchange(location1: ref _owner, value: null)?.Unsubscribe(listener: _listener);
            }
        }

        private sealed class IdleSuspension : IDisposable
        {
            private LlmRequestProgress _owner;

            public IdleSuspension(LlmRequestProgress owner) => _owner = owner;

            public void Dispose()
            {
                LlmRequestProgress owner = Interlocked.Exchange(location1: ref _owner, value: null);
                if (owner == null) return;
                owner.ChangeIdleSuspensions(delta: -1);
            }
        }
    }
}
