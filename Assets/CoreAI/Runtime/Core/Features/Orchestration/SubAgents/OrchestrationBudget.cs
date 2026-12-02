using System;
using System.Threading;
using System.Threading.Tasks;
#if COREAI_LLM
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CoreAI.Infrastructure.Llm;
using MEAI = Microsoft.Extensions.AI;
#endif

namespace CoreAI.Ai.SubAgents
{
    /// <summary>What one plan may spend: sub-agent runs, reported tokens and concurrent runs.</summary>
    public sealed class OrchestrationBudget
    {
        /// <summary>Creates a validated budget.</summary>
        /// <param name="maxSubAgentCalls">Most sub-agent runs the plan may start; <c>0</c> means no cap.</param>
        /// <param name="maxTotalTokens">Admission cap for sub-agent tokens; <c>0</c> means no cap.</param>
        /// <param name="maxParallelSubAgents">Most runs at the same time; <c>0</c> means no cap.</param>
        public OrchestrationBudget(int maxSubAgentCalls, int maxTotalTokens, int maxParallelSubAgents)
        {
            if (maxSubAgentCalls < 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(maxSubAgentCalls),
                    message: "Use 0 for no call cap.");

            if (maxTotalTokens < 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(maxTotalTokens),
                    message: "Use 0 for no token cap.");

            if (maxParallelSubAgents < 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(maxParallelSubAgents),
                    message: "Use 0 for no parallelism cap.");

            MaxSubAgentCalls = maxSubAgentCalls;
            MaxTotalTokens = maxTotalTokens;
            MaxParallelSubAgents = maxParallelSubAgents;
        }

        /// <summary>Most sub-agent runs the plan may start; <c>0</c> means no cap.</summary>
        public int MaxSubAgentCalls { get; }

        /// <summary>Admission cap for sub-agent tokens; <c>0</c> means no cap.</summary>
        public int MaxTotalTokens { get; }

        /// <summary>Most runs at the same time; <c>0</c> means no cap.</summary>
        public int MaxParallelSubAgents { get; }
    }

    /// <summary>A point-in-time view of what a plan has spent, for the HUD and for tests.</summary>
    public readonly struct OrchestrationBudgetSnapshot
    {
        /// <summary>Creates a snapshot.</summary>
        public OrchestrationBudgetSnapshot(
            int maxSubAgentCalls,
            int maxTotalTokens,
            int maxParallelSubAgents,
            int callsStarted,
            int callsCompleted,
            long tokensUsed,
            int callsWithoutUsage)
        {
            MaxSubAgentCalls = maxSubAgentCalls;
            MaxTotalTokens = maxTotalTokens;
            MaxParallelSubAgents = maxParallelSubAgents;
            CallsStarted = callsStarted;
            CallsCompleted = callsCompleted;
            TokensUsed = tokensUsed;
            CallsWithoutUsage = callsWithoutUsage;
        }

        /// <summary>Most sub-agent runs the plan may start.</summary>
        public int MaxSubAgentCalls { get; }

        /// <summary>Token cap; <c>0</c> means no cap.</summary>
        public int MaxTotalTokens { get; }

        /// <summary>Most runs at the same time.</summary>
        public int MaxParallelSubAgents { get; }

        /// <summary>Runs reserved so far, including the ones waiting for a slot and the ones running.</summary>
        public int CallsStarted { get; }

        /// <summary>Runs that have finished, whatever the outcome.</summary>
        public int CallsCompleted { get; }

        /// <summary>Tokens the provider reported for finished steps, including steps of runs still in progress.</summary>
        public long TokensUsed { get; }

        /// <summary>Finished runs with at least one step lacking reported usage.</summary>
        public int CallsWithoutUsage { get; }
    }

    /// <summary>
    /// Thread-safe spending record of one plan. A call is reserved before it waits for a slot, so a
    /// delegation past the call budget is refused at once instead of after a wait; a reservation that never
    /// starts (cancelled while waiting, refused at admission) is refunded.
    /// </summary>
    internal sealed class OrchestrationBudgetLedger
    {
        private readonly object _gate = new();
        private int _callsStarted;
        private int _callsCompleted;
        private long _tokensUsed;
        private long _unreportedTokens;
        private long _reservedTokens;
        private int _unboundedSteps;
        private bool _providerOverran;
        private int _callsWithoutUsage;
        private TaskCompletionSource<bool> _stepSettled;

        private readonly OrchestratorModeOptions _options;
        private readonly OrchestrationBudget _fixedBudget;

        internal OrchestrationBudgetLedger(OrchestrationBudget budget)
        {
            _fixedBudget = budget ?? throw new ArgumentNullException(paramName: nameof(budget));
        }

        internal OrchestrationBudgetLedger(OrchestratorModeOptions options)
        {
            _options = options ?? throw new ArgumentNullException(paramName: nameof(options));
        }

        internal OrchestrationBudget Budget => _options?.CreateBudget() ?? _fixedBudget;

        private int TokenLimit => _options?.MaxTokensPerPlan ?? _fixedBudget.MaxTotalTokens;

        internal static int? ReportedStepTokens(LlmCompletionResult result)
        {
            if (result == null) return null;

            long components = (long)Math.Max(val1: 0, val2: result.PromptTokens ?? 0) +
                              Math.Max(val1: 0, val2: result.CompletionTokens ?? 0);
            long reported = Math.Max(val1: result.TotalTokens ?? 0, val2: components);
            // WHY: some adapters materialize unspecified usage as zeros.
            return reported > 0 ? (int)Math.Min(val1: int.MaxValue, val2: reported) : (int?)null;
        }

        /// <summary>Reserves one call, or names the budget that refuses it.</summary>
        internal SubAgentErrorCode TryReserveCall()
        {
            lock (_gate)
            {
                OrchestrationBudget budget = Budget;
                if (IsTokenBudgetExhaustedLocked(limit: budget.MaxTotalTokens)) return SubAgentErrorCode.TokenBudgetExhausted;

                if (budget.MaxSubAgentCalls > 0 && _callsStarted >= budget.MaxSubAgentCalls)
                    return SubAgentErrorCode.CallBudgetExhausted;

                _callsStarted++;
                return SubAgentErrorCode.None;
            }
        }

        /// <summary>Gives back a reservation whose run never started.</summary>
        internal void Refund()
        {
            lock (_gate)
            {
                if (_callsStarted > 0) _callsStarted--;
            }
        }

        /// <summary>True when settled usage leaves no tokens.</summary>
        internal bool IsTokenBudgetExhausted
        {
            get
            {
                lock (_gate)
                {
                    return IsTokenBudgetExhaustedLocked(limit: TokenLimit);
                }
            }
        }

        internal SubAgentTokenBudget BeginStep()
        {
            lock (_gate)
            {
                if (TokenLimit > 0) return new SubAgentTokenBudget(ledger: this);
                _unboundedSteps++;
                return null;
            }
        }

        internal void FinishStep(SubAgentTokenBudget budget, int? reported)
        {
            if (budget != null) return;

            TaskCompletionSource<bool> settled;
            lock (_gate)
            {
                _unboundedSteps--;
                _tokensUsed += reported ?? 0;
                settled = _stepSettled;
                _stepSettled = null;
            }

            settled?.TrySetResult(result: true);
        }

        internal async ValueTask<long> ReserveProviderRequestAsync(long estimate, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task<bool> settled;
                lock (_gate)
                {
                    int limit = Math.Max(val1: 0, val2: TokenLimit);
                    long remaining = limit - _tokensUsed - _unreportedTokens;
                    if (limit > 0 && (_providerOverran || estimate > remaining)) return 0;
                    if (limit == 0 || _unboundedSteps == 0 && estimate <= remaining - _reservedTokens)
                    {
                        _reservedTokens += estimate;
                        return estimate;
                    }

                    _stepSettled ??= new TaskCompletionSource<bool>();
                    settled = _stepSettled.Task;
                }

                await WaitForSettlementAsync(settled: settled, cancellationToken: cancellationToken);
            }
        }

        private static async Task WaitForSettlementAsync(Task settled, CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                await settled;
                return;
            }

            TaskCompletionSource<bool> stopped = new();
            using CancellationTokenRegistration registration = cancellationToken.Register(callback: static state =>
                ((TaskCompletionSource<bool>)state).TrySetResult(result: true), state: stopped);
            await Task.WhenAny(settled, stopped.Task);
        }

        /// <summary>Records one finished run, which may have taken several steps.</summary>
        internal void RecordCompletion(bool missingUsage)
        {
            lock (_gate)
            {
                _callsCompleted++;
                if (missingUsage) _callsWithoutUsage++;
            }
        }

        internal void SettleProviderRequest(long reserved, long? reported)
        {
            TaskCompletionSource<bool> settled;
            lock (_gate)
            {
                _reservedTokens -= reserved;
                if (reported.HasValue)
                {
                    _tokensUsed = reported.Value > long.MaxValue - _tokensUsed ? long.MaxValue : _tokensUsed + reported.Value;
                    _providerOverran |= reported.Value > reserved;
                }
                else
                    _unreportedTokens += reserved;

                settled = _stepSettled;
                _stepSettled = null;
            }

            settled?.TrySetResult(result: true);
        }

        internal OrchestrationBudgetSnapshot Snapshot()
        {
            lock (_gate)
            {
                OrchestrationBudget budget = Budget;
                return new OrchestrationBudgetSnapshot(
                    maxSubAgentCalls: budget.MaxSubAgentCalls,
                    maxTotalTokens: budget.MaxTotalTokens,
                    maxParallelSubAgents: budget.MaxParallelSubAgents,
                    callsStarted: _callsStarted,
                    callsCompleted: _callsCompleted,
                    tokensUsed: _tokensUsed,
                    callsWithoutUsage: _callsWithoutUsage);
            }
        }

        private bool IsTokenBudgetExhaustedLocked(int limit)
        {
            return limit > 0 && (_providerOverran || _tokensUsed >= limit - _unreportedTokens);
        }

    }

    /// <summary>Shared token admission for the provider requests made in one sub-agent step.</summary>
    public sealed class SubAgentTokenBudget
    {
        internal const string Refused = "The shared sub-agent token budget cannot cover this model request.";
        internal const string Unsupported = "This adapter cannot enforce the shared sub-agent token budget.";
        internal const string Unlimited = "A finite model output limit is required under the shared sub-agent token budget.";
        private readonly OrchestrationBudgetLedger _ledger;
        private int _refused;
        private int _reserved;
        private int _missingUsage;

        internal SubAgentTokenBudget(OrchestrationBudgetLedger ledger)
        {
            _ledger = ledger;
        }

        internal bool RefusedDispatch => Volatile.Read(location: ref _refused) != 0;
        internal bool AttemptedDispatch => Volatile.Read(location: ref _reserved) != 0;
        internal string RefusalReason { get; private set; }
        internal bool MissingUsage => Volatile.Read(location: ref _missingUsage) != 0;

        /// <summary>Reserves the prompt estimate and finite wire output cap before one provider dispatch.</summary>
        public async ValueTask<long> ReserveAsync(int promptEstimate, int? maxOutputTokens,
            CancellationToken cancellationToken = default)
        {
            if (maxOutputTokens is not > 0) throw Reject(message: Unlimited);
            long estimate = Math.Max(val1: 0, val2: promptEstimate) + (long)maxOutputTokens.Value;
            long reserved = await _ledger.ReserveProviderRequestAsync(estimate: estimate, cancellationToken: cancellationToken);
            if (reserved == 0) throw Reject(message: Refused);
            Volatile.Write(location: ref _reserved, value: 1);
            return reserved;
        }

        /// <summary>Settles exactly once for a reservation. Unknown usage keeps the full reserved charge.</summary>
        public void Settle(long reservation, long? reportedUsage)
        {
            if (reservation <= 0) throw new ArgumentOutOfRangeException(paramName: nameof(reservation));
            if (reportedUsage < 0) reportedUsage = null;
            if (reportedUsage is null) Interlocked.Exchange(location1: ref _missingUsage, value: 1);
            _ledger.SettleProviderRequest(reserved: reservation, reported: reportedUsage);
        }

        internal LlmClientException Reject(string message)
        {
            RefusalReason = message;
            Interlocked.Exchange(location1: ref _refused, value: 1);
            return new LlmClientException(message: message, errorCode: LlmErrorCode.ClientLimitExceeded);
        }
    }

#if COREAI_LLM
    internal sealed class SubAgentProviderBudget : IDisposable
    {
        internal const string MetadataKey = "coreai.sub_agent_token_budget";
        private const int PoolCapacity = 16;
        private static readonly Stack<SubAgentProviderBudget> Pool = new(capacity: PoolCapacity);
        private SubAgentTokenBudget _budget;
        private long _reservation;
        private long? _total;
        private long? _input;
        private long? _output;

        internal static SubAgentProviderBudget For(MEAI.ChatOptions options)
        {
            if (options?.AdditionalProperties?.TryGetValue(key: MetadataKey, value: out object value) != true ||
                value is not SubAgentTokenBudget budget) return null;

            SubAgentProviderBudget tracker;
            lock (Pool) tracker = Pool.Count > 0 ? Pool.Pop() : new SubAgentProviderBudget();
            tracker._budget = budget;
            return tracker;
        }

        internal async ValueTask ReserveAsync(int promptEstimate, int? outputCap, CancellationToken cancellationToken)
        {
            FinishAttempt();
            _reservation = await _budget.ReserveAsync(promptEstimate: promptEstimate, maxOutputTokens: outputCap,
                cancellationToken: cancellationToken);
        }

        internal void Observe(MEAI.UsageDetails usage)
        {
            if (usage == null) return;
            if (usage.TotalTokenCount > (_total ?? -1)) _total = usage.TotalTokenCount;
            if (usage.InputTokenCount > (_input ?? -1)) _input = usage.InputTokenCount;
            if (usage.OutputTokenCount > (_output ?? -1)) _output = usage.OutputTokenCount;
        }

        internal void Observe(MEAI.ChatResponseUpdate update)
        {
            foreach (MEAI.AIContent part in update.Contents)
                if (part is MEAI.UsageContent usage) Observe(usage: usage.Details);
        }

        internal void FinishAttempt()
        {
            if (_reservation == 0) return;
            long? components = _input.HasValue && _output.HasValue ? _input.Value + _output.Value : (long?)null;
            long reported = Math.Max(val1: _total ?? 0, val2: components ?? 0);
            _budget.Settle(reservation: _reservation, reportedUsage: reported > 0 ? reported : (long?)null);
            _reservation = 0;
            _total = _input = _output = null;
        }

        public void Dispose()
        {
            FinishAttempt();
            _budget = null;
            lock (Pool)
                if (Pool.Count < PoolCapacity) Pool.Push(item: this);
        }
    }

    /// <summary>Budget boundary for MEAI leaves without a lower-level HTTP retry loop.</summary>
    internal sealed class SubAgentBudgetedChatClient : MEAI.DelegatingChatClient
    {
        private static readonly ITokenEstimator Estimator = new PromptUpperEstimate();

        internal SubAgentBudgetedChatClient(MEAI.IChatClient innerClient) : base(innerClient: innerClient) { }

        public override async Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
            MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
        {
            using SubAgentProviderBudget budget = SubAgentProviderBudget.For(options: options);
            if (budget == null)
                return await base.GetResponseAsync(messages: messages, options: options, cancellationToken: cancellationToken);

            List<MEAI.ChatMessage> prompt = messages as List<MEAI.ChatMessage> ?? messages.ToList();
            await budget.ReserveAsync(promptEstimate: Estimate(messages: prompt, options: options),
                outputCap: options.MaxOutputTokens, cancellationToken: cancellationToken);
            MEAI.ChatResponse response = await base.GetResponseAsync(messages: prompt, options: options,
                cancellationToken: cancellationToken);
            budget.Observe(usage: response.Usage);
            return response;
        }

        public override async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using SubAgentProviderBudget budget = SubAgentProviderBudget.For(options: options);
            if (budget != null)
            {
                List<MEAI.ChatMessage> prompt = messages as List<MEAI.ChatMessage> ?? messages.ToList();
                await budget.ReserveAsync(promptEstimate: Estimate(messages: prompt, options: options),
                    outputCap: options.MaxOutputTokens, cancellationToken: cancellationToken);
                messages = prompt;
            }

            await foreach (MEAI.ChatResponseUpdate update in base.GetStreamingResponseAsync(messages: messages,
                               options: options, cancellationToken: cancellationToken))
            {
                budget?.Observe(update: update);
                yield return update;
            }
        }

        internal static int Estimate(List<MEAI.ChatMessage> messages, MEAI.ChatOptions options)
        {
            return ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options, estimator: Estimator);
        }

        private sealed class PromptUpperEstimate : ITokenEstimator
        {
            public int EstimateText(string text) => text == null ? 0 : Encoding.UTF8.GetByteCount(s: text);
        }
    }
#endif
}
