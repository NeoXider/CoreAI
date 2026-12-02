using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using CoreAI.Ai;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Request timeout for <see cref="ILlmClient"/> in the portable core. Once <c>timeoutSeconds</c>
    /// elapses (re-read on every call, so a hot settings change takes effect from the next request) it
    /// cancels the LINKED token handed to the inner client.
    /// <para>
    /// <see cref="CompleteAsync"/> bounds the total time of one non-streaming call.
    /// <see cref="CompleteStreamingAsync"/> bounds IDLE time, not the whole turn: a streaming call is the
    /// outer wrapper of an entire tool-using turn (model -> tool calls -> model -> ...), and a fixed total
    /// budget would cut off a healthy long turn as soon as the sum of its steps crossed the timeout. So
    /// every yielded chunk marks progress, and only a genuine stall fires - not one chunk in a full window.
    /// </para>
    /// <para>
    /// <b>What the decorator does and does not guarantee.</b> It cancels the linked token and bounds the
    /// client's wait even when the inner call ignores cancellation. An <see cref="OperationCanceledException"/>
    /// thrown while the caller's token is still alive becomes an <see cref="LlmOperationTimeoutException"/>
    /// (non-streaming) or a terminal chunk with <see cref="LlmErrorCode.Timeout"/> (streaming); a
    /// result/chunk carrying <see cref="LlmErrorCode.Cancelled"/> received after the timer fired is
    /// reissued as a copy with <see cref="LlmErrorCode.Timeout"/> and the timeout text - the instance the
    /// inner client returned is never mutated. An inner client that never observes the token it
    /// was given may keep working in the background: its late failure is observed, and disposing the
    /// iterator waits for the in-flight MoveNext without holding up the caller. Cancellation coming from
    /// the caller itself always passes through unchanged.
    /// </para>
    /// <para>
    /// It lives in <c>CoreAI.Core</c> so headless hosts, tests and non-Unity consumers get the timeout too.
    /// Deadline scheduling is delegated to <see cref="ILlmAsyncMarshaler.DelayAsync"/>: Unity supplies a
    /// PlayerLoop-based delay, which is what makes the decorator work on WebGL; portable hosts stay on the
    /// ordinary managed delay. A fault of the timer itself (the host delay threw something other than our
    /// stop) is NOT a timer expiry: the request is neither cancelled nor reported as a timeout, and the
    /// fault is handed to <c>onDeadlineTimerFault</c>; the deadline for that request stays unenforced.
    /// </para>
    /// </summary>
    public sealed class TimeoutLlmClientDecorator : ILlmClient, ILlmRequestRouteSource
    {
        private const string TimedOutErrorText = "LLM request timed out.";

        private readonly ILlmClient _inner;
        private readonly Func<float> _timeoutSecondsProvider;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;
        private readonly Action<Exception> _onDeadlineTimerFault;

        // One registration per request, reused by every streamed MoveNext. No timer or polling task
        // is allocated for individual chunks.
        private sealed class CancellationSignal : IDisposable
        {
            // WHY no RunContinuationsAsynchronously: that flag defers the continuation to the thread
            // pool, which WebGL does not have — the conversion lint refuses it in WebGL-reachable code,
            // and with the flag the wait would simply never end there. Without it, completing this
            // source resumes the waiter INLINE: either on Task.WhenAny's own internal continuation
            // (WhenAny does not capture a synchronization context) or inside the IdleDeadline timer's
            // call to CancellationTokenSource.Cancel(). That is contained on purpose: the unwind that
            // follows only records an outcome in locals and posts, and every Dispose — including the
            // one for this very token source — happens in RunCompleteWithDeadlineAsync's finally,
            // after the inline resumption has already returned, so no CancellationTokenSource lock is
            // held across it.
            private readonly TaskCompletionSource<bool> _source = new();
            private readonly CancellationTokenRegistration _registration;

            public CancellationSignal(CancellationToken token)
            {
                _registration = token.Register(() => _source.TrySetResult(result: true));
            }

            public Task Task => _source.Task;

            public void Dispose()
            {
                _registration.Dispose();
            }
        }

        // Bounded real-time grace window given to a cooperative operation to finish its own unwind
        // after the deadline fires, before its (possibly partial) result is discarded as a bare
        // timeout. Kept short: it only needs to cover the operation's own cancellation handling, not
        // add a second de-facto deadline.
        private const int GraceWindowMilliseconds = 20;

        private static async Task<T> AwaitOperationAsync<T>(Task<T> operation, CancellationSignal signal,
            CancellationToken token, ILlmAsyncMarshaler asyncMarshaler)
        {
            if (!operation.IsCompleted)
            {
                await Task.WhenAny(operation, signal.Task);
                if (!operation.IsCompleted)
                    // WHY a single bounded wait, not a per-iteration Task.Yield spin loop: a cooperative
                    // inner operation observes the SAME cancellation that just woke `signal` and may
                    // still be mid-unwind. Which of the two token callbacks the runtime invokes first is
                    // an implementation detail (not a documented contract) — .NET commonly invokes them
                    // in reverse registration order, but that is not guaranteed — so a single scheduler
                    // hop is not guaranteed to be enough. A bounded Task.Delay gives it the same genuine
                    // real-time window to finish before its data is discarded, while still giving up
                    // promptly for a backend that never reacts at all — without the cost of a spin loop:
                    // under Unity's PlayerLoop-driven SynchronizationContext, each Task.Yield()
                    // continuation is posted to the NEXT frame, so looping per-check over this window
                    // could cost a whole frame (or more, at low FPS) per iteration.
                    await Task.WhenAny(
                        operation,
                        asyncMarshaler.DelayAsync(milliseconds: GraceWindowMilliseconds,
                            cancellationToken: CancellationToken.None));

                if (!operation.IsCompleted) throw new OperationCanceledException(token: token);
            }

            return await operation;
        }

        private static async Task ObserveOperationAsync(Task operation)
        {
            try
            {
                await operation;
            }
            catch (Exception)
            {
                // The caller has already received the deadline/cancellation outcome. Observing
                // this eventual failure prevents an unobserved background task exception.
            }
        }

        private static async Task DisposeAfterOperationAsync(Task operation,
            IAsyncEnumerator<LlmStreamChunk> enumerator)
        {
            await ObserveOperationAsync(operation: operation);
            try
            {
                await enumerator.DisposeAsync();
            }
            catch (Exception)
            {
                // Cleanup belongs to the abandoned operation and must also be observed.
            }
        }

        /// <summary>
        /// Races one pending <c>MoveNextAsync</c> against the request's cancellation signal without
        /// allocating anything per chunk.
        /// <para>
        /// WHY it exists: the previous per-chunk wait was <c>move.AsTask()</c> + an <c>async</c> helper +
        /// <c>Task.WhenAny(operation, signal)</c>. Per chunk that arrives asynchronously (the normal case on a
        /// real network stream) that is a wrapper <see cref="Task"/>, a state-machine box with its own
        /// <see cref="Task"/>, the <c>params</c> array of <c>WhenAny</c>, the <c>WhenAny</c> promise and a
        /// posted continuation - five or six heap objects for every token a learner reads. This type is one
        /// object per request: it is a reusable <see cref="IValueTaskSource{TResult}"/> that the loop awaits
        /// directly, its move-completion callback is one cached delegate, and the cancellation registration
        /// is taken once. Only the timeout path allocates (the exception it reports).
        /// </para>
        /// <para>
        /// The guarantee is unchanged: the wait ends when the signal fires even if the inner client never
        /// observes its token. A move that completes after the signal won is still consumed exactly once,
        /// on the "late" side: its result is kept for <see cref="TryClaimLateResult"/> (the one-hop bias
        /// that prefers an answer which already exists over reporting a timeout) and
        /// <see cref="AbandonedMoveCompletion"/> lets the enumerator be disposed only after that move has
        /// finished, never overlapping an active <c>MoveNext</c>.
        /// </para>
        /// </summary>
        private sealed class MoveNextRace : IValueTaskSource<bool>, IDisposable
        {
            private const int Idle = 0;
            private const int Racing = 1;
            private const int MoveWon = 2;
            private const int SignalWon = 3;

            private readonly CancellationToken _token;
            private readonly Action _onMoveCompleted;
            private readonly CancellationTokenRegistration _registration;
            private readonly object _lateGate = new();

            // WHY RunContinuationsAsynchronously stays false: the loop awaits this source WITHOUT
            // ConfigureAwait(false), so a host SynchronizationContext is captured at registration and the
            // continuation is posted to it on completion regardless of the flag. Where there is no context
            // the continuation runs inline on the completing stack - exactly what the former inline
            // TaskCompletionSource + WhenAny chain did - instead of being queued to a thread pool the WebGL
            // player does not have.
            private ManualResetValueTaskSourceCore<bool> _core;
            private ValueTaskAwaiter<bool> _pending;
            private int _state;
            private volatile bool _signaled;

            private bool _lateAvailable;
            private bool _lateHasNext;
            private Exception _lateError;
            private TaskCompletionSource<bool> _abandoned;

            public MoveNextRace(CancellationToken token)
            {
                _token = token;
                _onMoveCompleted = OnMoveCompleted;
                _registration = token.Register(callback: OnSignal);
            }

            /// <summary>
            /// Whether a move was left running after the signal won and nobody claimed its outcome yet.
            /// Only <see cref="TryClaimLateResult"/> leaves that state.
            /// </summary>
            public bool HasAbandonedMove => Volatile.Read(location: ref _state) == SignalWon;

            /// <summary>
            /// Completes once an abandoned move has finished (its outcome is observed here, never thrown).
            /// Already completed when there is no abandoned move.
            /// </summary>
            public Task AbandonedMoveCompletion
            {
                get
                {
                    lock (_lateGate)
                    {
                        if (Volatile.Read(location: ref _state) != SignalWon || _lateAvailable)
                            return Task.CompletedTask;

                        _abandoned ??= new TaskCompletionSource<bool>();
                        return _abandoned.Task;
                    }
                }
            }

            /// <summary>Waits for an incomplete move or the signal, whichever comes first.</summary>
            public ValueTask<bool> WaitAsync(ValueTask<bool> move)
            {
                if (Volatile.Read(location: ref _state) != Idle)
                    throw new InvalidOperationException(message: "A MoveNext race is already in flight.");

                // WHY this order: the core is reset and the awaiter stored BEFORE the round opens, so a
                // signal that lands right after the state flip completes a fresh core (a reset after
                // SetException would discard the completion and the wait would never end), and the
                // move callback can read the awaiter the moment it is registered.
                _core.Reset();
                // WHY the callback keeps the scheduling context (no ConfigureAwait(false)): a Task-backed
                // move that completes on a host thread with a derived SynchronizationContext (the Unity
                // main thread) is not inlined by .NET but queued to the thread pool when its awaiter asked
                // for no context - and a WebGL player has no thread pool, so the callback would never run
                // and the stream would hang. With the context the inner posts the callback to the host
                // loop: one small post per chunk, and still no Task, WhenAny or state machine.
                _pending = move.GetAwaiter();
                Volatile.Write(location: ref _state, value: Racing);
                _pending.UnsafeOnCompleted(continuation: _onMoveCompleted);
                if (_signaled) TrySignal();

                return new ValueTask<bool>(source: this, token: _core.Version);
            }

            /// <summary>
            /// Hands over the outcome of a move that finished after the signal won. True at most once per
            /// abandoned move; after a successful claim the race can be used for the next chunk.
            /// </summary>
            public bool TryClaimLateResult(out bool hasNext, out Exception error)
            {
                lock (_lateGate)
                {
                    if (Volatile.Read(location: ref _state) != SignalWon || !_lateAvailable)
                    {
                        hasNext = false;
                        error = null;
                        return false;
                    }

                    hasNext = _lateHasNext;
                    error = _lateError;
                    _lateAvailable = false;
                    _lateHasNext = false;
                    _lateError = null;
                    Volatile.Write(location: ref _state, value: Idle);
                    return true;
                }
            }

            public void Dispose()
            {
                _registration.Dispose();
            }

            bool IValueTaskSource<bool>.GetResult(short token)
            {
                try
                {
                    return _core.GetResult(token: token);
                }
                finally
                {
                    // The signal's round stays SignalWon so the late side can still be claimed or awaited.
                    Interlocked.CompareExchange(location1: ref _state, value: Idle, comparand: MoveWon);
                }
            }

            ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
            {
                return _core.GetStatus(token: token);
            }

            void IValueTaskSource<bool>.OnCompleted(
                Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            {
                _core.OnCompleted(continuation: continuation, state: state, token: token, flags: flags);
            }

            private void OnSignal()
            {
                _signaled = true;
                TrySignal();
            }

            private void TrySignal()
            {
                if (Interlocked.CompareExchange(location1: ref _state, value: SignalWon, comparand: Racing) == Racing)
                    _core.SetException(error: new OperationCanceledException(token: _token));
            }

            private void OnMoveCompleted()
            {
                if (Interlocked.CompareExchange(location1: ref _state, value: MoveWon, comparand: Racing) == Racing)
                {
                    try
                    {
                        _core.SetResult(result: _pending.GetResult());
                    }
                    catch (Exception ex)
                    {
                        _core.SetException(error: ex);
                    }

                    return;
                }

                // The signal won this round: consume the move here so the inner source is released, and
                // keep the outcome for the late side.
                bool hasNext = false;
                Exception error = null;
                try
                {
                    hasNext = _pending.GetResult();
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                TaskCompletionSource<bool> abandoned;
                lock (_lateGate)
                {
                    _lateHasNext = hasNext;
                    _lateError = error;
                    _lateAvailable = true;
                    abandoned = _abandoned;
                }

                abandoned?.TrySetResult(result: true);
            }
        }

        /// <summary>
        /// An idle deadline built on a single watchdog wait. WHY it is done this way: the previous
        /// implementation created a new cancellation source for every chunk, cancelled and disposed the
        /// previous one and started a new wait task, and cancelling the previous task made its waiter
        /// receive an exception - at least one exception thrown and caught plus several allocations per
        /// EVERY token of the stream, which at 30-60 tokens per second under IL2CPP/WebGL is a noticeable
        /// price. Marking progress is now two writes (<see cref="Touch"/>: a timestamp and a counter), with
        /// no allocations and no exceptions. One watchdog task sleeps until the end of the window; on
        /// waking it checks whether there was progress: if there was none the deadline has expired, if
        /// there was it sleeps out the remainder of the window measured from the last mark. That gives
        /// "stream duration / window" waits instead of "one per chunk".
        /// </summary>
        private sealed class IdleDeadline : IDisposable
        {
            private readonly ILlmAsyncMarshaler _asyncMarshaler;
            private readonly CancellationTokenSource _target;
            private readonly Action<Exception> _onTimerFault;
            private readonly LlmRequestProgress _progress;
            private readonly CancellationTokenSource _stop = new();
            private readonly CancellationToken _stopToken;
            private readonly long _windowTicks;
            private long _lastProgressTimestamp;
            private long _progressCount;
            private int _disposed;
            private int _finishedParties;
            private int _elapsed;

            public IdleDeadline(
                ILlmAsyncMarshaler asyncMarshaler,
                CancellationTokenSource target,
                float timeoutSeconds,
                Action<Exception> onTimerFault,
                LlmRequestProgress progress)
            {
                _asyncMarshaler = asyncMarshaler;
                _target = target;
                _onTimerFault = onTimerFault;
                _progress = progress;
                // WHY the token is captured up front: after Dispose, touching _stop.Token throws
                // ObjectDisposedException, and the watchdog may wake up after the disposal.
                _stopToken = _stop.Token;
                double ticks = timeoutSeconds * (double)Stopwatch.Frequency;
                _windowTicks = ticks >= long.MaxValue ? long.MaxValue : Math.Max(val1: 1L, val2: (long)ticks);
                _lastProgressTimestamp = Stopwatch.GetTimestamp();
                _ = WatchAsync();
            }

            /// <summary>Whether the idle window ran out, as opposed to the request finishing or the
            /// caller cancelling. Asked instead of the token source's own state, which a disposed
            /// source can refuse to answer.</summary>
            public bool Elapsed => Volatile.Read(location: ref _elapsed) == 1;

            /// <summary>Mark progress. Allocation-free and exception-free - it runs on every chunk.</summary>
            public void Touch()
            {
                Volatile.Write(location: ref _lastProgressTimestamp, value: Stopwatch.GetTimestamp());
                Interlocked.Increment(location: ref _progressCount);
            }

            private async Task WatchAsync()
            {
                try
                {
                    using CancellationSignal stopped = _progress == null ? null : new CancellationSignal(token: _stopToken);
                    while (!_stopToken.IsCancellationRequested)
                    {
                        LlmRequestProgress.IdleState idle = _progress?.Idle;
                        if (idle?.Suspended == true)
                        {
                            await Task.WhenAny(tasks: new[] { idle.Changed, stopped.Task });
                            continue;
                        }

                        long seen = Volatile.Read(location: ref _progressCount);
                        long revision = idle?.Revision ?? 0;
                        long started = Math.Max(val1: idle?.Timestamp ?? 0,
                            val2: Volatile.Read(location: ref _lastProgressTimestamp));
                        long remainingTicks = _windowTicks - (Stopwatch.GetTimestamp() - started);
                        if (remainingTicks > 0 &&
                            !await WaitForIdleWindowAsync(milliseconds: ToMilliseconds(ticks: remainingTicks),
                                idle: idle, stopped: stopped)) continue;

                        if (_stopToken.IsCancellationRequested) return;

                        long latest = Volatile.Read(location: ref _progressCount);
                        long sinceProgress = Stopwatch.GetTimestamp() -
                                             Math.Max(val1: idle?.Timestamp ?? 0,
                                                 val2: Volatile.Read(location: ref _lastProgressTimestamp));
                        if (latest == seen || sinceProgress >= _windowTicks)
                        {
                            bool expired = _progress == null
                                ? TryExpire(expectedProgress: latest)
                                : _progress.TryExpireIdleDeadline(revision: revision,
                                    expire: () => TryExpire(expectedProgress: latest));
                            if (expired) return;
                        }
                    }
                }
                catch (Exception) when (_stopToken.IsCancellationRequested)
                {
                    // We stopped the watchdog ourselves: the request finished before the deadline. A host
                    // may surface a stopped delay either as cancelled or as faulted (the UniTask-to-Task
                    // bridge), so the filter keys on the fact that we stopped it, not on the exception type.
                }
                catch (Exception ex)
                {
                    // WHY: a timer fault is not a timer expiry. Cancelling the request here would report a
                    // timeout that never happened. The deadline stays unenforced and the fault is handed
                    // outwards.
                    try
                    {
                        _onTimerFault?.Invoke(obj: ex);
                    }
                    catch (Exception)
                    {
                        // The fault handler must not bring down the unobserved watchdog task.
                    }
                }
                finally
                {
                    ReleaseStopSource();
                }

            }

            private async Task<bool> WaitForIdleWindowAsync(int milliseconds, LlmRequestProgress.IdleState idle,
                CancellationSignal stopped)
            {
                if (idle == null)
                {
                    await _asyncMarshaler.DelayAsync(milliseconds: milliseconds, cancellationToken: _stopToken);
                    return true;
                }

                using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(
                    token1: _stopToken, token2: CancellationToken.None);
                Task delay = _asyncMarshaler.DelayAsync(milliseconds: milliseconds, cancellationToken: wait.Token);
                Task completed = await Task.WhenAny(tasks: new[] { delay, idle.Changed, stopped.Task });
                if (ReferenceEquals(objA: completed, objB: delay))
                {
                    await delay;
                    return true;
                }

                wait.Cancel();
                _ = ObserveOperationAsync(operation: delay);
                return false;
            }

            private bool TryExpire(long expectedProgress)
            {
                if (_stopToken.IsCancellationRequested ||
                    Volatile.Read(location: ref _progressCount) != expectedProgress) return false;

                // WHY the flag is set BEFORE Cancel(): without RunContinuationsAsynchronously the
                // waiter resumes inline inside that call, and it asks this flag which cancellation
                // it is unwinding for.
                Volatile.Write(location: ref _elapsed, value: 1);

                try
                {
                    _target.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (AggregateException)
                {
                }

                return true;
            }

            private static int ToMilliseconds(long ticks)
            {
                double milliseconds = ticks * 1000d / Stopwatch.Frequency;
                return milliseconds >= int.MaxValue
                    ? int.MaxValue
                    : Math.Max(val1: 1, val2: (int)Math.Ceiling(a: milliseconds));
            }

            /// <summary>
            /// The stop source is disposed by whichever of the two finishes last - the watchdog or the
            /// owner - so that neither of them touches an already disposed object.
            /// </summary>
            private void ReleaseStopSource()
            {
                if (Interlocked.Increment(location: ref _finishedParties) == 2) _stop.Dispose();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(location1: ref _disposed, value: 1) == 1) return;

                _stop.Cancel();
                ReleaseStopSource();
            }
        }

        /// <param name="inner">The client whose calls are being time-bounded.</param>
        /// <param name="timeoutSecondsProvider">
        /// Returns the request timeout in seconds, re-read on every call. A value &lt;= 0 disables the
        /// timeout (the call passes straight through).
        /// </param>
        /// <param name="asyncMarshaler">The host's delay scheduler; Unity supplies a PlayerLoop implementation.</param>
        /// <param name="onDeadlineTimerFault">
        /// Invoked when the host delay ended in a fault (neither an expiry nor our own stop). The request
        /// is NOT cancelled in that case. By default the fault is reported nowhere - a host that cares
        /// about a broken timer passes its own logger in here.
        /// </param>
        public TimeoutLlmClientDecorator(
            ILlmClient inner,
            Func<float> timeoutSecondsProvider,
            ILlmAsyncMarshaler asyncMarshaler = null,
            Action<Exception> onDeadlineTimerFault = null)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            _timeoutSecondsProvider =
                timeoutSecondsProvider ?? throw new ArgumentNullException(paramName: nameof(timeoutSecondsProvider));
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            _onDeadlineTimerFault = onDeadlineTimerFault;
        }

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            _inner.ResolveRequestSettings(request: request);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => _inner.SupportsNativeToolCalling;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _inner.SupportsSubAgentTokenBudget;

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId)
        {
            return _inner.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId, string routingProfileId)
        {
            return _inner.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId,
                routingProfileId: routingProfileId);
        }

        LlmRoleRouteSnapshot ILlmRequestRouteSource.CaptureRequestRoute(string roleId, string routingProfileId) =>
            (_inner as ILlmRequestRouteSource)?.CaptureRequestRoute(roleId: roleId, routingProfileId: routingProfileId);

        /// <inheritdoc />
        public int? ResolveContextWindowTokensForRole(string agentRoleId, string routingProfileId)
        {
            return _inner.ResolveContextWindowTokensForRole(agentRoleId: agentRoleId,
                routingProfileId: routingProfileId);
        }

        /// <inheritdoc />
        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
            _inner.SetTools(tools: tools);
        }

        /// <inheritdoc />
        // WHY not `async Task<T>` all the way through: the compiler puts an async method's own Task into
        // the Canceled state (not Faulted) when its body throws an OperationCanceledException-derived
        // exception — including LlmOperationTimeoutException. A caller that re-observes an already-completed
        // Canceled task, rather than awaiting it live (e.g. after racing it via Task.WhenAny, as
        // Assert.ThrowsAsync does following an earlier await), is not guaranteed the exact exception
        // instance/type back on every runtime — the deadline can surface as a bare TaskCanceledException,
        // losing the fact that it was specifically a TIMEOUT. TaskCompletionSource.TrySetException has no
        // such special case: it always produces a Faulted task that reliably replays the exact exception.
        public Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            float timeoutSeconds = _timeoutSecondsProvider();
            if (timeoutSeconds <= 0f)
                return _inner.CompleteAsync(request: request, cancellationToken: cancellationToken);

            // WHY the outcome is held in locals and published AFTER the finally instead of using a
            // TaskCompletionSource created with RunContinuationsAsynchronously: that flag needs a thread
            // pool, which WebGL does not have (the conversion lint refuses it in WebGL-reachable code).
            // Publishing last gives the same guarantee for free — the caller's continuation, inline or
            // not, cannot start before deadline/signal/timeoutCts are disposed, so a next request can
            // never overlap the previous request's live IdleDeadline timer.
            TaskCompletionSource<LlmCompletionResult> tcs = new();
            _ = RunCompleteWithDeadlineAsync(request: request, timeoutSeconds: timeoutSeconds,
                cancellationToken: cancellationToken, tcs: tcs);
            return tcs.Task;
        }

        /// <summary>
        /// Whether OUR linked source is the one that fired. Asked in the catch body, never in an
        /// exception filter: on a disposed source this property throws on some runtimes, and a filter
        /// that throws is silently treated as "does not match" — the library timeout then fell
        /// through to the generic cancel branch and the caller got a bare TaskCanceledException.
        /// </summary>
        private static bool WasCancelled(CancellationTokenSource source)
        {
            try
            {
                return source is { IsCancellationRequested: true };
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        private async Task RunCompleteWithDeadlineAsync(
            LlmCompletionRequest request,
            float timeoutSeconds,
            CancellationToken cancellationToken,
            TaskCompletionSource<LlmCompletionResult> tcs)
        {
            // WHY resource creation is INSIDE the try, not in `using` declarations above it: this method
            // runs detached (`_ = RunCompleteWithDeadlineAsync(...)`), so any exception that escapes it
            // becomes an unobserved task exception and `tcs` is never completed — the caller awaiting
            // `tcs.Task` hangs forever. Every path out of this method, including a throw from
            // CreateLinkedTokenSource/CancellationSignal/IdleDeadline construction, or from disposing
            // them afterward in `finally` below, must complete `tcs`.
            CancellationTokenSource timeoutCts = null;
            CancellationSignal signal = null;
            IdleDeadline deadline = null;
            IDisposable progressSubscription = null;
            Task<LlmCompletionResult> operation = null;
            LlmCompletionResult completed = null;
            Exception failure = null;
            bool cancelled = false;
            CancellationToken cancelledWith = default;
            try
            {
                timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                signal = new CancellationSignal(token: timeoutCts.Token);
                deadline = new IdleDeadline(asyncMarshaler: _asyncMarshaler, target: timeoutCts,
                    timeoutSeconds: timeoutSeconds, onTimerFault: _onDeadlineTimerFault, progress: request?.Progress);
                // WHY: a non-streaming call shows no chunks, so without a progress signal its window is a
                // wall-clock one. A request whose owner reports progress (its tools, a sub-agent it waits for)
                // re-arms the window on each report; a request nobody reports for keeps the plain deadline.
                progressSubscription = request?.Progress?.Subscribe(listener: deadline.Touch);

                operation = _inner.CompleteAsync(request: request, cancellationToken: timeoutCts.Token);
                LlmCompletionResult result =
                    await AwaitOperationAsync(operation: operation, signal: signal, token: timeoutCts.Token,
                        asyncMarshaler: _asyncMarshaler);
                // WHY: some inner clients translate a cancelled linked token into a Cancelled result. This
                // decorator is the OUTERMOST layer (the retry/fallback decorators inside have already seen
                // the Cancelled result, and retrying on a token that already fired is useless anyway);
                // only the typing visible to the caller is rewritten, so that a library timeout does not
                // look like a user cancellation. The text is rewritten with the code: a "cancelled" message
                // under a Timeout code reads as if the user had pressed Stop.
                // WHY a copy: the inner client may reuse or cache the instance it returned.
                if (result != null && !result.Ok && result.ErrorCode == LlmErrorCode.Cancelled &&
                    deadline.Elapsed && !cancellationToken.IsCancellationRequested)
                    result = result.WithError(error: TimedOutErrorText, errorCode: LlmErrorCode.Timeout);

                completed = result;
            }
            // WHY one catch that classifies in its body instead of three `when` filters on token state:
            // an exception filter that touches timeoutCts throws ObjectDisposedException on runtimes
            // where a disposed CancellationTokenSource refuses IsCancellationRequested, and a filter that
            // throws is silently treated as "does not match" — the library timeout then fell through to
            // the generic cancel branch and the caller saw a bare TaskCanceledException instead of
            // LlmOperationTimeoutException. The deadline's own flag answers the same question without
            // touching a token at all.
            catch (OperationCanceledException exception)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // A genuine stop by the caller: the status stays Canceled, exactly as before.
                    cancelled = true;
                    cancelledWith = cancellationToken;
                }
                else if (deadline is { Elapsed: true } || WasCancelled(source: timeoutCts))
                {
                    // The timer fired while the caller's token was still alive: this is a library timeout -
                    // Faulted, so that the exception type survives re-observation on any runtime.
                    failure = new LlmOperationTimeoutException();
                }
                else if (exception is LlmOperationTimeoutException)
                {
                    // WHY this branch exists: these decorators nest, and LlmOperationTimeoutException
                    // IS an OperationCanceledException. An inner decorator with a shorter deadline
                    // surfaces exactly that exception here, through _inner.CompleteAsync, while THIS
                    // decorator's own deadline has not elapsed and the caller's token has not fired
                    // either — the two checks above both say no. Without this branch that exception
                    // falls into the generic "inner cancelled for its own reasons" case below and
                    // TrySetCanceled discards it, so the caller sees a bare cancellation instead of
                    // the timeout this file exists to preserve. Faulted, like the branch above, so the
                    // exact type survives re-observation.
                    failure = exception;
                }
                else
                {
                    // Neither the caller's token nor ours fired: the inner client cancelled for its own
                    // reasons. Still a cancellation, not a failure.
                    cancelled = true;
                    cancelledWith = exception.CancellationToken;
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                if (operation != null) _ = ObserveOperationAsync(operation: operation);

                // WHY each dispose is wrapped in its own try/catch instead of left to throw through:
                // this method runs detached (`_ = RunCompleteWithDeadlineAsync(...)`), so an exception
                // escaping `finally` would never reach the completion calls below — it becomes an
                // unobserved task exception and `tcs` is never completed, hanging the caller forever.
                // (A live host-delay callback throwing out of `IdleDeadline.Dispose()`'s `_stop.Cancel()`
                // is exactly this shape.) Each dispose is attempted independently so one throwing does
                // not skip the other two; the first exception seen wins, matching how this file already
                // swallows secondary failures elsewhere (e.g. inside IdleDeadline itself).
                progressSubscription?.Dispose();

                try
                {
                    deadline?.Dispose();
                }
                catch (Exception disposalException)
                {
                    failure ??= disposalException;
                }

                try
                {
                    signal?.Dispose();
                }
                catch (Exception disposalException)
                {
                    failure ??= disposalException;
                }

                try
                {
                    timeoutCts?.Dispose();
                }
                catch (Exception disposalException)
                {
                    failure ??= disposalException;
                }
            }

            // WHY completion happens here, after the try/finally above, instead of as soon as an outcome
            // is known: the caller's continuation on `tcs.Task` — inline or not — must not be able to run
            // before deadline/signal/timeoutCts are disposed, or a next request could overlap this
            // request's still-live IdleDeadline timer. That ordering holds on every path above, including
            // the ones where disposal itself throws, because the throwing dispose is caught above (not
            // left to skip straight past the other two disposals and this completion) before any of the
            // three TrySet* calls below run.
            if (failure != null)
                tcs.TrySetException(exception: failure);
            else if (cancelled)
                tcs.TrySetCanceled(cancellationToken: cancelledWith);
            else
                tcs.TrySetResult(result: completed);
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            float timeoutSeconds = _timeoutSecondsProvider();
            if (timeoutSeconds <= 0f)
            {
                await foreach (LlmStreamChunk chunk in _inner
                                   .CompleteStreamingAsync(request: request, cancellationToken: cancellationToken)
                                   .WithCancellation(cancellationToken: cancellationToken))
                    yield return chunk;

                yield break;
            }

            using CancellationTokenSource timeoutCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using CancellationSignal signal = new(token: timeoutCts.Token);
            using IdleDeadline deadline = new(asyncMarshaler: _asyncMarshaler, target: timeoutCts,
                timeoutSeconds: timeoutSeconds, onTimerFault: _onDeadlineTimerFault, progress: request?.Progress);
            // WHY: the window is re-armed per chunk; a turn that streams nothing while its tools or sub-agents
            // work (a lead waiting for a delegation) is re-armed by its owner's progress reports instead.
            using IDisposable progressSubscription = request?.Progress?.Subscribe(listener: deadline.Touch);
            using MoveNextRace race = new(token: timeoutCts.Token);

            IAsyncEnumerator<LlmStreamChunk> enumerator =
                _inner.CompleteStreamingAsync(request: request, cancellationToken: timeoutCts.Token)
                    .GetAsyncEnumerator(cancellationToken: timeoutCts.Token);
            try
            {
                while (true)
                {
                    LlmStreamChunk current = null;
                    bool hasNext = false;
                    bool timedOut = false;
                    OperationCanceledException lost = null;

                    try
                    {
                        // WHY the fast path: with a buffering transport the next chunk is usually already
                        // in the buffer and MoveNextAsync completes synchronously; awaiting a completed
                        // ValueTask allocates nothing. An incomplete move is raced against the signal by
                        // MoveNextRace, which is one object per request - the former AsTask + async helper
                        // + Task.WhenAny cost five or six heap objects per asynchronously delivered chunk.
                        ValueTask<bool> move = enumerator.MoveNextAsync();
                        hasNext = move.IsCompleted ? await move : await race.WaitAsync(move: move);
                        current = hasNext ? enumerator.Current : null;
                    }
                    catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
                    {
                        lost = ex;
                    }

                    if (lost != null)
                    {
                        // WHY one yield here, and NOT the real-time grace window AwaitOperationAsync uses:
                        // the two paths need different things. There, the operation's result exists only
                        // inside the operation, so the wait has to be long enough for a cooperative inner
                        // client to finish its own unwind. Here, MoveNextRace has ALREADY consumed the
                        // abandoned move and kept its outcome for TryClaimLateResult - nothing is being
                        // waited for except the callback that stores it, which is queued, not timed. One
                        // hop lets that queued callback run; a real-time window would only make a stream
                        // that is genuinely over take 20 ms longer to say so. The hop is host-scheduled (a
                        // yield posts to the host loop) because the thread-pool hop that used to provide
                        // this bias for free is dead in a WebGL player.
                        bool recovered = false;
                        if (race.HasAbandonedMove)
                        {
                            await Task.Yield();
                            if (race.TryClaimLateResult(hasNext: out bool lateHasNext, error: out Exception lateError))
                            {
                                if (lateError == null)
                                {
                                    recovered = true;
                                    hasNext = lateHasNext;
                                    current = hasNext ? enumerator.Current : null;
                                }
                                else if (lateError is OperationCanceledException lateCancel &&
                                         timeoutCts.IsCancellationRequested)
                                {
                                    lost = lateCancel;
                                }
                                else
                                {
                                    ExceptionDispatchInfo.Capture(source: lateError).Throw();
                                }
                            }
                        }

                        if (!recovered)
                        {
                            // A genuine stop by the caller propagates unchanged; a deadline at a live
                            // caller token is the library timeout.
                            if (cancellationToken.IsCancellationRequested)
                                ExceptionDispatchInfo.Capture(source: lost).Throw();

                            timedOut = true;
                        }
                    }

                    if (timedOut)
                    {
                        yield return new LlmStreamChunk
                        {
                            IsDone = true,
                            Error = TimedOutErrorText,
                            ErrorCode = LlmErrorCode.Timeout
                        };
                        yield break;
                    }

                    if (!hasNext) yield break;

                    // An idle budget, not a whole-turn one: every chunk is progress. The mark allocates nothing.
                    deadline.Touch();

                    // WHY: a terminal Cancelled chunk may be the inner client's translation of this
                    // decorator's linked-token timeout - the chunk is kept, only the code is corrected.
                    // WHY copy-on-write: the chunk instance may be cached by the inner client, so the
                    // correction builds a new chunk instead of mutating the one we received.
                    if (current != null && current.IsDone && current.ErrorCode == LlmErrorCode.Cancelled &&
                        timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        current = current.WithError(error: TimedOutErrorText, errorCode: LlmErrorCode.Timeout);

                    yield return current;
                }
            }
            finally
            {
                if (timeoutCts.IsCancellationRequested || race.HasAbandonedMove)
                {
                    // WHY: a move the signal beat may still be running inside the inner client; disposing
                    // the enumerator now would overlap its active MoveNext. The disposal waits for that move
                    // (whose outcome the race has already observed) without holding the caller.
                    _ = DisposeAfterOperationAsync(operation: race.AbandonedMoveCompletion, enumerator: enumerator);
                }
                else
                {
                    Task disposal = enumerator.DisposeAsync().AsTask();
                    if (!disposal.IsCompleted) await Task.WhenAny(disposal, signal.Task);
                    if (disposal.IsCompleted)
                    {
                        await disposal;
                    }
                    else
                    {
                        _ = ObserveOperationAsync(operation: disposal);
                        cancellationToken.ThrowIfCancellationRequested();
                        // A timeout chunk has already been delivered when cancellation won MoveNext;
                        // its cleanup must not replace that outcome with another error.
                    }
                }
            }
        }
    }
}
