using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;

namespace CoreAI.Decisions
{
    /// <summary>
    /// Enforces one consumer's <see cref="DecisionBudget"/> around an inner client: a calls-per-second token
    /// bucket, an in-flight cap and a per-call deadline. Over budget the call is refused immediately with
    /// <see cref="LlmErrorCode.ClientLimitExceeded"/>; a missed deadline returns <see cref="LlmErrorCode.Timeout"/>
    /// with <see cref="DecisionErrorReasons.DeadlineExceeded"/> and cancels the inner call.
    /// <para>
    /// The deadline is scheduled through <see cref="IDecisionClock.DelayAsync"/>, never a timer-backed
    /// cancellation, so it fires in a WebGL player. An inner call keeps its in-flight slot until it really
    /// finishes, even after its deadline: a backend that ignores cancellation must not be allowed to pile up
    /// requests behind a count that says it is idle.
    /// </para>
    /// </summary>
    public sealed class BudgetedDecisionClient : IDecisionClient
    {
        private readonly IDecisionClient _inner;
        private readonly Func<DecisionBudget> _budget;
        private readonly IDecisionClock _clock;
        private readonly object _gate = new();
        private double _tokens = double.NaN;
        private double _lastRefill;
        private int _inFlight;

        /// <summary>Creates a decorator with a budget read on every call (so a route change applies at once).</summary>
        public BudgetedDecisionClient(IDecisionClient inner, Func<DecisionBudget> budget, IDecisionClock clock)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            _budget = budget ?? (() => null);
            _clock = clock ?? throw new ArgumentNullException(paramName: nameof(clock));
        }

        /// <summary>Creates a decorator with a fixed budget.</summary>
        public BudgetedDecisionClient(IDecisionClient inner, DecisionBudget budget, IDecisionClock clock)
            : this(inner: inner, () => budget, clock: clock)
        {
        }

        /// <summary>Calls currently holding an in-flight slot.</summary>
        public int InFlight
        {
            get
            {
                lock (_gate)
                {
                    return _inFlight;
                }
            }
        }

        /// <inheritdoc />
        public async Task<DecisionResult> DecideAsync(DecisionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DecisionBudget budget = _budget() ?? DecisionBudget.Unlimited();
            DecisionResult refusal = TryAdmit(budget: budget);
            if (refusal != null) return refusal;

            CancellationTokenSource callCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<DecisionResult> call;
            try
            {
                call = _inner.DecideAsync(request: request, cancellationToken: callCancellation.Token);
            }
            catch (Exception)
            {
                Release(cancellation: callCancellation);
                throw;
            }

            _ = ReleaseWhenFinishedAsync(call: call, cancellation: callCancellation);
            if (budget.DeadlineMilliseconds <= 0) return await call;

            using CancellationTokenSource deadlineCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task deadline = _clock.DelayAsync(milliseconds: budget.DeadlineMilliseconds,
                cancellationToken: deadlineCancellation.Token);
            Task first = await Task.WhenAny(call, deadline);
            if (first == call)
            {
                deadlineCancellation.Cancel();
                _ = ObserveQuietlyAsync(task: deadline);
                return await call;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                TryCancel(cancellation: callCancellation);
                throw new OperationCanceledException(token: cancellationToken);
            }

            if (deadline.Status != TaskStatus.RanToCompletion)
            {
                // WHY: a faulted host delay is not an expired deadline; the call keeps running unbounded rather
                // than being reported as a timeout that never happened.
                _ = ObserveQuietlyAsync(task: deadline);
                return await call;
            }

            TryCancel(cancellation: callCancellation);
            return DecisionResult.Failure(errorCode: LlmErrorCode.Timeout,
                errorReason: DecisionErrorReasons.DeadlineExceeded,
                error: $"The decision call missed its {budget.DeadlineMilliseconds} ms deadline.", backend: "budget");
        }

        private DecisionResult TryAdmit(DecisionBudget budget)
        {
            double now = _clock.NowSeconds;
            lock (_gate)
            {
                if (budget.MaxInFlight > 0 && _inFlight >= budget.MaxInFlight)
                    return DecisionResult.Failure(errorCode: LlmErrorCode.ClientLimitExceeded,
                        errorReason: DecisionErrorReasons.InFlightBudgetExceeded,
                        error:
                        $"The consumer already has {_inFlight} decision call(s) in flight (cap {budget.MaxInFlight}).",
                        backend: "budget");

                double rate = budget.MaxCallsPerSecond;
                if (rate > 0d && !double.IsInfinity(d: rate))
                {
                    double capacity = Math.Max(val1: 1d, val2: rate);
                    if (double.IsNaN(d: _tokens))
                        _tokens = capacity;
                    else
                        _tokens = Math.Min(val1: capacity,
                            val2: _tokens + Math.Max(val1: 0d, val2: now - _lastRefill) * rate);

                    _lastRefill = now;
                    if (_tokens < 1d)
                        return DecisionResult.Failure(errorCode: LlmErrorCode.ClientLimitExceeded,
                            errorReason: DecisionErrorReasons.RateBudgetExceeded,
                            error: $"The consumer's decision budget of {rate} call(s) per second is spent.",
                            backend: "budget");

                    _tokens -= 1d;
                }

                _inFlight++;
                return null;
            }
        }

        private async Task ReleaseWhenFinishedAsync(Task<DecisionResult> call, CancellationTokenSource cancellation)
        {
            try
            {
                await call;
            }
            catch (Exception)
            {
                // WHY: the caller observes the outcome through its own await; this continuation only frees the slot.
            }
            finally
            {
                Release(cancellation: cancellation);
            }
        }

        private void Release(CancellationTokenSource cancellation)
        {
            lock (_gate)
            {
                _inFlight = Math.Max(val1: 0, val2: _inFlight - 1);
            }

            cancellation.Dispose();
        }

        private static void TryCancel(CancellationTokenSource cancellation)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // WHY: the call finished and released its source between the race and this cancel.
            }
        }

        private static async Task ObserveQuietlyAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
                // WHY: a cancelled or faulted deadline delay has no one left to report to.
            }
        }
    }
}
