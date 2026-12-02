using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace CoreAI.Threading
{
    /// <summary>A host-pumped continuation context for single-threaded work, including Task.Yield.</summary>
    public sealed class WorkContinuationQueue : SynchronizationContext
    {
        private readonly Queue<Continuation> _pending = new();
        private readonly Action<Exception> _reportError;
        private bool _draining;

        /// <summary>Creates a queue with an optional callback error sink.</summary>
        public WorkContinuationQueue(Action<Exception> reportError = null) => _reportError = reportError ?? TraceError;

        private static void TraceError(Exception error) => Trace.TraceError(message: error.ToString());

        internal bool HasPending
        {
            get { lock (_pending) return _pending.Count != 0; }
        }

        /// <summary>Returns this context so copies post to the same owner queue.</summary>
        public override SynchronizationContext CreateCopy() => this;

        /// <summary>Queues a callback for the next owner drain.</summary>
        public override void Post(SendOrPostCallback d, object state)
        {
            lock (_pending) _pending.Enqueue(item: new Continuation(action: null, post: d, state: state));
        }

        internal void Enqueue(Action<object> action, object state)
        {
            lock (_pending) _pending.Enqueue(item: new Continuation(action: action, post: null, state: state));
        }

        /// <summary>Delivers the callbacks already queued. A callback's posts are delivered on the next drain.</summary>
        public void Drain()
        {
            if (_draining) return;
            int count;
            lock (_pending) count = _pending.Count;
            if (count == 0) return;
            _draining = true;
            SynchronizationContext previous = Current;
            SetSynchronizationContext(syncContext: this);
            try
            {
                for (int index = 0; index < count; index++)
                {
                    Continuation callback;
                    lock (_pending) callback = _pending.Dequeue();
                    try
                    {
                        if (callback.Action != null) callback.Action(obj: callback.State);
                        else callback.Post(state: callback.State);
                    }
                    catch (Exception error)
                    {
                        try { _reportError(obj: error); }
                        catch (Exception) { }
                    }
                }
            }
            finally
            {
                SetSynchronizationContext(syncContext: previous);
                _draining = false;
            }
        }

        private readonly struct Continuation
        {
            internal readonly Action<object> Action;
            internal readonly SendOrPostCallback Post;
            internal readonly object State;

            internal Continuation(Action<object> action, SendOrPostCallback post, object state)
            {
                Action = action;
                Post = post;
                State = state;
            }
        }
    }
}
