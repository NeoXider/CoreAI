using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// The body of <c>delegate_task</c>: runs one sub-agent for the session's running plan through an injected
    /// <see cref="IAiTaskResultService"/>, in a fresh conversation with the lead's task, the lead's context
    /// and optional recent world changes, and turns the outcome into a typed <see cref="SubAgentDelegationResult"/>.
    /// <para>
    /// Order of a delegation: refuse what cannot run (no plan, nested call, unknown sub-agent, blank task, busy
    /// task, spent budget) without waiting; reserve one call; wait FIFO for a free slot (the plan's parallelism);
    /// run with a token linked to the plan scope, the lead's tool invocation and the definition's deadline
    /// (an idle window re-armed by every progress report of the run);
    /// record the outcome on the plan; free the slot.
    /// </para>
    /// <para>
    /// Cancellation: when the lead's own invocation token fires, the body rethrows
    /// <see cref="OperationCanceledException"/> (the lead's turn is ending, as for any tool). When only the plan
    /// scope fires (Stop, completion, teardown) the lead receives a typed <c>plan_cancelled</c> result.
    /// </para>
    /// </summary>
    public sealed class SubAgentDelegator
    {
        private const string ClipMarker = "\n...[clipped {0} chars]";

        private readonly OrchestratorSession _session;
        private readonly ISubAgentRegistry _registry;
        private readonly IAiTaskResultService _runner;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;
        private readonly IOrchestrationClock _clock;

        // WHY shared with the session's team: a sub-agent of either style reaching this body by any route is
        // recognised and refused (see SubAgentRunMarker).
        private readonly SubAgentRunMarker _marker;

        internal SubAgentDelegator(
            OrchestratorSession session,
            ISubAgentRegistry registry,
            IAiTaskResultService runner,
            ILlmAsyncMarshaler asyncMarshaler,
            SubAgentRunMarker marker = null,
            IOrchestrationClock clock = null)
        {
            _session = session ?? throw new ArgumentNullException(paramName: nameof(session));
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _runner = runner ?? throw new ArgumentNullException(paramName: nameof(runner));
            // WHY: the portable default delays on Task.Delay, which never fires in a WebGL player; a Unity host
            // passes its frame-driven marshaler so the deadline exists there.
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            _clock = clock ?? asyncMarshaler as IOrchestrationClock ?? new StopwatchOrchestrationClock();
            _marker = marker ?? new SubAgentRunMarker();
        }

        /// <summary>True while the current execution context is inside a sub-agent run of this session.</summary>
        public bool IsInsideSubAgentRun => _marker.IsInside;

        /// <summary>Runs one delegation; see the class summary for its order and cancellation rules.</summary>
        /// <param name="request">What the lead asked for.</param>
        /// <param name="cancellationToken">The lead's tool invocation token.</param>
        public Task<SubAgentDelegationResult> DelegateAsync(
            SubAgentDelegationRequest request,
            CancellationToken cancellationToken = default)
        {
            if (_marker.IsInside)
                return Task.FromResult(result: SubAgentDelegationResult.Refused(
                    code: SubAgentErrorCode.NestedDelegation,
                    message: "A sub-agent cannot delegate: finish this task yourself with the tools you have.",
                    subAgentId: request?.SubAgentId?.Trim()));

            return DelegateCoreAsync(request: request ?? new SubAgentDelegationRequest(),
                cancellationToken: cancellationToken);
        }

        private async Task<SubAgentDelegationResult> DelegateCoreAsync(
            SubAgentDelegationRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string requestedId = request.SubAgentId?.Trim() ?? "";
            OrchestrationPlan plan = _session.ActivePlan;
            SubAgentDelegationResult refusal = RefuseForPlanState(plan: plan, requestedId: requestedId);
            if (refusal != null) return refusal;

            if (string.IsNullOrWhiteSpace(value: request.Task))
                return SubAgentDelegationResult.Refused(code: SubAgentErrorCode.InvalidArguments,
                    message: "'task' is required: describe the one thing the sub-agent should do.",
                    subAgentId: requestedId);

            if (requestedId.Length == 0 ||
                !_registry.TryGet(id: requestedId, definition: out SubAgentDefinition definition))
                return SubAgentDelegationResult.Refused(
                    code: requestedId.Length == 0
                        ? SubAgentErrorCode.InvalidArguments
                        : SubAgentErrorCode.UnknownSubAgent,
                    message: (requestedId.Length == 0
                                 ? "'subagent' is required."
                                 : $"Unknown sub-agent '{requestedId}'.") +
                             " Known sub-agents: " + DescribeKnownIds() + ".",
                    subAgentId: requestedId);

            string context = Clip(text: request.Context, maxChars: _session.Options.MaxContextChars, truncated: out _);
            SubAgentErrorCode begin = plan.TryBeginTask(taskId: request.TaskId, subAgentId: definition.Id,
                taskText: request.Task,
                currentWorld: _session.AdmitWorldHistory(actor: plan.Parent.ActorContext).Lifetime,
                resolvedTaskId: out string taskId, attempt: out int attempt, previous: out PlanTaskContinuation previous);
            if (begin != SubAgentErrorCode.None)
                return SubAgentDelegationResult.Refused(code: begin,
                    message: begin switch
                    {
                        SubAgentErrorCode.TaskClosed => $"Task '{taskId}' is closed. Start a new task for additional work.",
                        SubAgentErrorCode.TaskWorldChanged =>
                            $"Task '{taskId}' belongs to a different world lifetime. Start a new task in this world.",
                        _ => $"Task '{taskId}' already exists. Wait if it is running, or use its task_id to continue it."
                    },
                    subAgentId: definition.Id, taskId: taskId);

            SubAgentErrorCode reserve = plan.Ledger.TryReserveCall();
            if (reserve != SubAgentErrorCode.None)
                return RefuseForBudget(plan: plan, budget: reserve, subAgentId: definition.Id, taskId: taskId);

            CancellationTokenSource waitLink =
                CancellationTokenSource.CreateLinkedTokenSource(token1: plan.Scope.Token, token2: cancellationToken);
            try
            {
                await plan.Gate.WaitAsync(cancellationToken: waitLink.Token);
            }
            catch (OperationCanceledException)
            {
                plan.Ledger.Refund();
                plan.FinishTask(taskId: taskId, state: PlanTaskState.Cancelled,
                    errorCode: SubAgentErrorCode.PlanCancelled, result: "");
                if (cancellationToken.IsCancellationRequested) throw;

                return SubAgentDelegationResult.Refused(code: SubAgentErrorCode.PlanCancelled,
                    message: "The plan was stopped before this task started.", subAgentId: definition.Id,
                    taskId: taskId);
            }
            finally
            {
                waitLink.Dispose();
            }

            try
            {
                if (plan.Ledger.IsTokenBudgetExhausted)
                {
                    plan.Ledger.Refund();
                    return RefuseForBudget(plan: plan, budget: SubAgentErrorCode.TokenBudgetExhausted,
                        subAgentId: definition.Id, taskId: taskId);
                }

                AiTaskRequest subRequest = SubAgentRequestFactory.Create(definition: definition, task: request.Task,
                    context: context,
                    parent: plan.Parent, planId: plan.Id, taskId: taskId, attempt: attempt,
                    delegateToolName: _session.Options.DelegateToolName,
                    guardedToolNames: new[] { _session.Options.DeclareToolName },
                    toolSet: _session.Options.SubAgentToolSet);
                SubAgentWorldHistoryRoutes.Binding historyBinding = plan.Parent.WorldHistory;
                string instruction = subRequest.Hint;
                if (previous?.World?.Retired == true) previous = null;
                if (previous != null)
                    subRequest.Hint += "\n\nContinue this unfinished task using your previous work. Keep what is " +
                                       "already done and verify it before repeating any action.\n" + previous.Transcript +
                                       "\nLast reported remaining work: " + previous.Remaining;
                subRequest.Hint = SubAgentRequestFactory.AppendStartContext(hint: subRequest.Hint,
                    startContext: historyBinding?.GetStartContext(actor: plan.Parent.ActorContext));
                subRequest.ConversationId = plan.ConversationId;
                // WHY the lead's plan tools on the copy too: with SameAsLead the copy sends the lead's tool list byte
                // for byte, so the start the lead's request cached serves the copy; its gate refuses them at call time.
                if (_session.Options.SubAgentToolSet == SubAgentToolSet.SameAsLead)
                    SubAgentRequestFactory.CarryTools(request: subRequest, tools: _session.LeadTools);
                subRequest.Progress = new LlmRequestProgress();
                return await RunAsync(plan: plan, definition: definition, taskId: taskId, subRequest: subRequest,
                    invocationToken: cancellationToken, historyBinding: historyBinding, instruction: instruction,
                    previous: previous);
            }
            finally
            {
                plan.Gate.Release();
            }
        }

        internal string HistoryCutAdvice()
        {
            SubAgentParentContext parent = _session.ActivePlan?.Parent;
            return parent?.WorldHistory?.Provider == null ? null :
                "The receipt may be incomplete. Use world_history with the copy's agent_key to find retained edits.";
        }

        private async Task<SubAgentDelegationResult> RunAsync(
            OrchestrationPlan plan,
            SubAgentDefinition definition,
            string taskId,
            AiTaskRequest subRequest,
            CancellationToken invocationToken,
            SubAgentWorldHistoryRoutes.Binding historyBinding,
            string instruction,
            PlanTaskContinuation previous)
        {
            ISubAgentWorldHistory worldHistory = historyBinding.Provider;
            using CancellationTokenSource deadline = new();
            using CancellationTokenSource run =
                CancellationTokenSource.CreateLinkedTokenSource(plan.Scope.Token, invocationToken, deadline.Token);
            _marker.Enter();

            AgentSessionMember member = worldHistory == null ? null : new AgentSessionMember(
                sessionKey: subRequest.ConversationId, memberPath: subRequest.AgentMemberPath);
            ISubAgentWorldChangeRun receipt = null;
            try { receipt = worldHistory?.TrackRun(member: member, traceId: subRequest.TraceId); }
            catch (Exception) { }
            LlmCompletionResult result = null;
            Exception failure = null;
            int? tokens = null;
            bool missingUsage = false;
            bool dispatched = false;
            SubAgentTokenBudget stepBudget = null;
            SubAgentOutcome answer = default;
            SubAgentTaskJournal journal = new() { ReplayAppliedChanges = _session.Options.ReplayAppliedSubAgentChanges };
            try
            {
                using IDisposable journalScope = ToolCallJournalScope.Enter(journal: journal);
                using IDisposable noCall = ToolCallJournalScope.EnterCall(call: null);
                for (int step = 1; step <= 2; step++)
                {
                    if (step > 1 && (run.IsCancellationRequested || historyBinding.Retired ||
                        _session.Options.MaxSubAgentAutoContinues <= 0 ||
                        _session.Options.MaxNotDoneContinuations <= 0)) break;

                    stepBudget = plan.Ledger.BeginStep();
                    subRequest.SubAgentTokenBudget = stepBudget;
                    int? used = null;
                    try
                    {
                        if (stepBudget != null && !_runner.SupportsSubAgentTokenBudget)
                            throw stepBudget.Reject(message: SubAgentTokenBudget.Unsupported);

                        journal.BeginStep(step: step);
                        // WHY an idle deadline: a delegation that keeps streaming or calling tools is healthy.
                        using SubAgentStepWatchdog watchdog = new(marshaler: _asyncMarshaler, clock: _clock,
                            stallSeconds: definition.Deadline.TotalSeconds, budgetSeconds: 0d, progress: subRequest.Progress,
                            onStall: () => CancelQuietly(source: deadline), onBudget: null);
                        plan.MarkTaskRunning(taskId: taskId, traceId: subRequest.TraceId, runProgress: subRequest.Progress);
                        if (stepBudget == null) dispatched = true;
                        result = await _runner.RunTaskResultAsync(task: subRequest, cancellationToken: run.Token);
                        used = OrchestrationBudgetLedger.ReportedStepTokens(result: result);
                    }
                    finally
                    {
                        plan.Ledger.FinishStep(budget: stepBudget, reported: used);
                        dispatched |= stepBudget?.AttemptedDispatch == true;
                        missingUsage |= stepBudget?.MissingUsage ?? !used.HasValue;
                    }

                    if (used.HasValue)
                        tokens = (int)Math.Min(val1: int.MaxValue, val2: (long)(tokens ?? 0) + used.Value);
                    if (result?.Ok != true && !subRequest.FinishTask.HasSubmission) break;

                    answer = subRequest.FinishTask.ReadOutcome(content: result?.FinalAssistantContent ?? result?.Content);
                    if (answer.Explicit || step == 2 || run.IsCancellationRequested || historyBinding.Retired ||
                        _session.Options.MaxSubAgentAutoContinues <= 0 ||
                        _session.Options.MaxNotDoneContinuations <= 0 ||
                        plan.Ledger.IsTokenBudgetExhausted) break;

                    // WHY the same trace and member: the one delegation's change receipt spans both requests.
                    string unfinished = Clip(text: answer.Remaining, maxChars: definition.MaxResultChars, truncated: out _);
                    string completed = journal.DescribeForContinuation(
                        maxChars: Math.Max(val1: 200, val2: _session.Options.MaxContinuationChars / 2));
                    subRequest = subRequest.Clone();
                    subRequest.Hint += "\n\nYour previous reply did not submit an outcome. It said: " + unfinished +
                                       "\nWork recorded so far: " + completed + "\nDo not repeat work already done. " +
                                       subRequest.FinishTask.Clarification;
                    subRequest.Progress = new LlmRequestProgress();
                }
            }
            catch (OperationCanceledException)
            {
                result = null;
            }
            catch (Exception ex)
            {
                result = null;
                failure = ex;
            }

            if (dispatched)
                plan.Ledger.RecordCompletion(missingUsage: missingUsage);
            else
                plan.Ledger.Refund();
            SubAgentWorldChangeReceipt worldReceipt = null;
            try
            {
                if (!historyBinding.Retired)
                {
                    IReadOnlyList<SubAgentWorldChange> worldChanges = receipt?.GetChanges() ??
                        worldHistory?.GetRunChanges(member: member, traceId: subRequest.TraceId);
                    if (worldChanges != null)
                        worldReceipt = new SubAgentWorldChangeReceipt(changes: worldChanges,
                            omitted: receipt?.ChangesOmitted ?? 0, unavailable: receipt?.CaptureUnavailable == true,
                            world: historyBinding.Lifetime, label: taskId);
                }
            }
            catch (Exception) { }
            finally
            {
                try { receipt?.Dispose(); }
                catch (Exception) { }
            }
            bool retired = historyBinding.Retired;
            if (retired) worldReceipt = null;
            string continuationMessage = previous == null ? "" : $"Continued task {taskId} with its previous work. ";
            if ((result?.Ok == true || subRequest.FinishTask.HasSubmission) && !run.IsCancellationRequested)
            {
                bool done = answer.Done && !retired;
                string report = answer.Done && retired
                    ? "Recheck the task in the current world. The world the sub-agent used was retired."
                    : answer.Done ? answer.Report : answer.Remaining;
                string content = Clip(text: report,
                    maxChars: definition.MaxResultChars,
                    truncated: out bool truncated);
                SubAgentErrorCode error = done ? SubAgentErrorCode.None : SubAgentErrorCode.TaskIncomplete;
                string blocker = retired ? "" : Clip(text: answer.BlockedBy, maxChars: definition.MaxResultChars,
                    truncated: out _);
                string progressReport = !done && !retired
                    ? Clip(text: answer.Report, maxChars: definition.MaxResultChars, truncated: out _)
                    : "";
                string guidance = blocker.Length > 0
                    ? "Explain the blocker and the exact next action or missing requirement to the player. " +
                      "Continue this task only after it is resolved."
                    : "The task is NOT done. Delegate what remains with this task_id, or finish it and " +
                      "record done_by_lead with " + _session.Options.DeclareToolName + ". Do not report unfinished work as finished.";
                string transcript = done || retired ? null : BuildContinuationTranscript(instruction: instruction,
                    report: progressReport.Length > 0 ? progressReport + "\nRemaining work: " + content : content,
                    journal: journal, previous: previous);
                string detail = blocker.Length == 0 ? content : Clip(text: "Blocked by: " + blocker +
                    "\nRemaining work: " + content, maxChars: definition.MaxResultChars, truncated: out _);
                plan.FinishTask(taskId: taskId, state: done ? PlanTaskState.Succeeded : PlanTaskState.Incomplete,
                    errorCode: error,
                    result: content, worldReceipt: worldReceipt, transcript: transcript, resultDetail: detail);
                return new SubAgentDelegationResult
                {
                    Ok = done,
                    ErrorCode = error,
                    Message = done ? continuationMessage.TrimEnd() : continuationMessage + guidance,
                    TaskId = taskId,
                    SubAgentId = definition.Id,
                    Content = done ? content : "",
                    Remaining = done ? "" : content,
                    BlockedBy = blocker,
                    Report = progressReport,
                    Truncated = truncated,
                    TotalTokens = tokens,
                    TraceId = subRequest.TraceId,
                    WorldReceipt = worldReceipt,
                    HistoryWorld = historyBinding.Lifetime
                };
            }

            string failedTranscript = (previous == null && stepBudget?.RefusedDispatch != true) || retired || journal.IsEmpty ? null :
                BuildContinuationTranscript(instruction: instruction, report: "", journal: journal, previous: previous);
            if (invocationToken.IsCancellationRequested)
            {
                plan.FinishTask(taskId: taskId, state: PlanTaskState.Cancelled,
                    errorCode: SubAgentErrorCode.PlanCancelled, result: "", worldReceipt: worldReceipt,
                    transcript: failedTranscript, resultDetail: "The sub-agent was stopped while this task ran.");
                _session.RememberInterruptedReceipt(receipt: worldReceipt);
                throw new OperationCanceledException(token: invocationToken);
            }

            SubAgentErrorCode code;
            PlanTaskState state;
            string message;
            if (plan.Scope.IsCancellationRequested)
            {
                code = SubAgentErrorCode.PlanCancelled;
                state = PlanTaskState.Cancelled;
                message = "The plan was stopped while this task ran.";
            }
            else if (deadline.IsCancellationRequested)
            {
                code = SubAgentErrorCode.DeadlineExceeded;
                state = PlanTaskState.Failed;
                message = $"The sub-agent showed no progress for {definition.Deadline.TotalSeconds:0.#} s.";
            }
            else if (stepBudget?.RefusedDispatch == true)
            {
                code = SubAgentErrorCode.TokenBudgetExhausted;
                state = dispatched ? PlanTaskState.Incomplete : PlanTaskState.Failed;
                message = stepBudget.RefusalReason;
            }
            else
            {
                code = SubAgentErrorCode.SubAgentFailed;
                state = PlanTaskState.Failed;
                message = failure != null
                    ? "The sub-agent run failed: " + failure.GetBaseException().Message
                    : "The sub-agent run failed: " + DescribeFailure(result: result);
            }

            string failureDetail = Clip(text: message, maxChars: definition.MaxResultChars, truncated: out _);
            plan.FinishTask(taskId: taskId, state: state, errorCode: code,
                result: state == PlanTaskState.Incomplete ? failureDetail : "", worldReceipt: worldReceipt,
                transcript: failedTranscript, resultDetail: failureDetail);
            return new SubAgentDelegationResult
            {
                Ok = false,
                ErrorCode = code,
                Message = continuationMessage + message,
                TaskId = taskId,
                SubAgentId = definition.Id,
                ProviderErrorCode = result?.ErrorCode ?? LlmErrorCode.None,
                TotalTokens = tokens,
                TraceId = subRequest.TraceId,
                WorldReceipt = worldReceipt,
                HistoryWorld = historyBinding.Lifetime
            };
        }

        private string BuildContinuationTranscript(string instruction, string report, SubAgentTaskJournal journal,
            PlanTaskContinuation previous)
        {
            int budget = Math.Max(val1: 200, val2: _session.Options.MaxContinuationChars);
            List<string> lines = previous == null
                ? new List<string>()
                : new List<string>(collection: previous.Transcript.Split(separator: '\n'));
            lines.Add(item: "Lead: " + Clip(text: instruction, maxChars: budget / 3, truncated: out _));
            string recorded = journal.DescribeForContinuation(maxChars: budget / 3);
            if (recorded.Length > 0) lines.Add(item: "Recorded tool work:\n" + recorded);
            if (report.Length > 0)
                lines.Add(item: "Worker: " + Clip(text: report, maxChars: budget / 6, truncated: out _));
            return SubAgentTeam.BoundConversation(lines: lines, maxChars: budget);
        }

        private static void CancelQuietly(CancellationTokenSource source)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
                // WHY: a cancellation callback of the run threw; the run is cut either way.
            }
        }

        private SubAgentDelegationResult RefuseForPlanState(OrchestrationPlan plan, string requestedId)
        {
            if (plan == null)
                return SubAgentDelegationResult.Refused(code: SubAgentErrorCode.PlanNotActive,
                    message: "No plan is running in this conversation, so there is nothing to delegate for.",
                    subAgentId: requestedId);

            if (plan.Scope.IsCancellationRequested || plan.State == OrchestrationPlanState.Cancelled)
                return SubAgentDelegationResult.Refused(code: SubAgentErrorCode.PlanCancelled,
                    message: "The plan was stopped; do not start new tasks.", subAgentId: requestedId);

            if (plan.ExhaustedBudget != SubAgentErrorCode.None || plan.State == OrchestrationPlanState.BudgetExhausted)
            {
                SubAgentErrorCode exhausted = plan.ExhaustedBudget == SubAgentErrorCode.None
                    ? SubAgentErrorCode.CallBudgetExhausted
                    : plan.ExhaustedBudget;
                return SubAgentDelegationResult.Refused(code: exhausted,
                    message: DescribeBudget(plan: plan, budget: exhausted), subAgentId: requestedId);
            }

            if (plan.State != OrchestrationPlanState.Running)
                return SubAgentDelegationResult.Refused(code: SubAgentErrorCode.PlanNotActive,
                    message: "The plan has already finished.", subAgentId: requestedId);

            return null;
        }

        private static SubAgentDelegationResult RefuseForBudget(
            OrchestrationPlan plan,
            SubAgentErrorCode budget,
            string subAgentId,
            string taskId)
        {
            plan.MarkBudgetExhausted(budget: budget);
            string detail = DescribeBudget(plan: plan, budget: budget);
            plan.FinishTask(taskId: taskId, state: PlanTaskState.Refused, errorCode: budget, result: "", resultDetail: detail);
            return SubAgentDelegationResult.Refused(code: budget, message: detail,
                subAgentId: subAgentId, taskId: taskId);
        }

        private static string DescribeBudget(OrchestrationPlan plan, SubAgentErrorCode budget)
        {
            OrchestrationBudgetSnapshot spent = plan.Ledger.Snapshot();
            return budget == SubAgentErrorCode.TokenBudgetExhausted
                ? $"The plan's token budget is spent ({spent.TokensUsed} of {spent.MaxTotalTokens}). " +
                  "Report what is done to the player instead of starting new tasks."
                : $"{spent.CallsStarted} of {spent.MaxSubAgentCalls} sub-agent runs of this plan are used. " +
                  "Report what is done to the player instead of starting new tasks.";
        }

        private string DescribeKnownIds()
        {
            IReadOnlyList<SubAgentDefinition> definitions = _registry.Definitions;
            if (definitions.Count == 0) return "none are registered";

            List<string> ids = new(capacity: definitions.Count);
            foreach (SubAgentDefinition definition in definitions) ids.Add(item: definition.Id);

            return string.Join(separator: ", ", values: ids);
        }

        private static string DescribeFailure(LlmCompletionResult result)
        {
            if (result == null) return "no result was returned.";

            string error = string.IsNullOrWhiteSpace(value: result.Error) ? "no error text" : result.Error.Trim();
            return result.ErrorCode == LlmErrorCode.None ? error : result.ErrorCode + ": " + error;
        }


        /// <summary>Clips <paramref name="text"/> to <paramref name="maxChars"/> with a marker; 0 or less keeps it whole.</summary>
        internal static string Clip(string text, int maxChars, out bool truncated)
        {
            string value = text ?? "";
            truncated = false;
            if (maxChars <= 0 || value.Length <= maxChars) return value;

            // WHY the marker is sized for the whole length first: the dropped count it finally prints is never
            // longer than that, so the clipped text stays within maxChars whenever the marker itself fits.
            string widestMarker = string.Format(format: ClipMarker, arg0: value.Length);
            int keep = Math.Max(val1: 0, val2: maxChars - widestMarker.Length);
            truncated = true;
            return value.Substring(startIndex: 0, length: keep) +
                   string.Format(format: ClipMarker, arg0: value.Length - keep);
        }
    }
}
