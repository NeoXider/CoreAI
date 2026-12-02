using System;
using System.Collections.Generic;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>Lifecycle of a plan. Every state other than <see cref="Running"/> is terminal.</summary>
    public enum OrchestrationPlanState
    {
        /// <summary>The lead is working; delegations are accepted.</summary>
        Running = 0,

        /// <summary>The lead finished.</summary>
        Completed = 1,

        /// <summary>The lead turn failed.</summary>
        Failed = 2,

        /// <summary>The plan was stopped.</summary>
        Cancelled = 3,

        /// <summary>A budget ran out; no further delegation is accepted and the lead reports what it has.</summary>
        BudgetExhausted = 4,

        /// <summary>The lead ended its turn with delegated work still outstanding.</summary>
        Incomplete = 5
    }

    /// <summary>Lifecycle of one plan task.</summary>
    public enum PlanTaskState
    {
        /// <summary>Declared by the lead, not delegated yet.</summary>
        Pending = 0,

        /// <summary>Delegated and waiting for a free slot.</summary>
        Waiting = 1,

        /// <summary>A sub-agent is working on it.</summary>
        Running = 2,

        /// <summary>The sub-agent confirmed completion.</summary>
        Succeeded = 3,

        /// <summary>The sub-agent failed or ran out of time.</summary>
        Failed = 4,

        /// <summary>Stopped before it finished.</summary>
        Cancelled = 5,

        /// <summary>Refused before it started (budget, busy task).</summary>
        Refused = 6,

        /// <summary>The sub-agent returned with work still outstanding.</summary>
        Incomplete = 7,

        /// <summary>The lead explicitly completed this task itself.</summary>
        DoneByLead = 8,

        /// <summary>The lead explicitly abandoned this task.</summary>
        Abandoned = 9
    }

    /// <summary>An immutable view of one plan task, for the HUD.</summary>
    public sealed class PlanTaskSnapshot
    {
        private readonly WorldHistoryLifetime _world;
        private readonly SubAgentWorldChangeReceipt _receipt;

        internal PlanTaskSnapshot(PlanTask task, WorldHistoryLifetime world)
        {
            Id = task.Id;
            Title = task.Title;
            SubAgentId = task.SubAgentId;
            State = task.State;
            Attempts = task.Attempts;
            TraceId = task.TraceId;
            Steps = task.Steps;
            ResultSummary = task.ResultSummary;
            ResultDetail = task.ResultDetail;
            Remaining = task.Remaining;
            ErrorCode = task.ErrorCode;
            _receipt = task.WorldReceipt;
            _world = _receipt?.World ?? world;
        }

        /// <summary>Plan-local task id (<c>t1</c>, <c>t2</c>, ...).</summary>
        public string Id { get; }

        /// <summary>Short title for the HUD.</summary>
        public string Title { get; }

        /// <summary>Sub-agent the task was (or will be) handed to.</summary>
        public string SubAgentId { get; }

        /// <summary>Current state.</summary>
        public PlanTaskState State { get; }

        /// <summary>How many runs the task has started.</summary>
        public int Attempts { get; }

        /// <summary>Trace id of the latest run; empty before the first run.</summary>
        public string TraceId { get; }

        /// <summary>Tool activity recorded for the latest run (see <see cref="OrchestrationPlan.TryRecordActivity"/>).</summary>
        public int Steps { get; }

        /// <summary>First line of the latest answer, clipped for the HUD.</summary>
        public string ResultSummary { get; }

        /// <summary>The retained result, including subsequent lines, for the expanded task row.</summary>
        public string ResultDetail { get; }

        internal string Remaining { get; }

        /// <summary>Why the latest run did not answer; <see cref="SubAgentErrorCode.None"/> otherwise.</summary>
        public SubAgentErrorCode ErrorCode { get; }

        /// <summary>Latest run's receipt, including a run interrupted before it answered.</summary>
        public IReadOnlyList<SubAgentWorldChange> WorldChanges =>
            _world?.Retired == true ? null : _receipt?.VisibleChanges;

        /// <summary>The reason history is unavailable for this task.</summary>
        public string WorldHistoryNotice => _world?.Retired == true ? _world.Notice :
            _receipt?.Evicted == true ? SubAgentWorldChangeReceipt.EvictionNotice : "";

        /// <summary>Changes that exceeded the latest run's receipt limit.</summary>
        public long WorldChangesOmitted => _world?.Retired == true ? 0 : _receipt?.Omitted ?? 0;

        /// <summary>True when some edits could not be tracked for the receipt.</summary>
        public bool WorldChangesCaptureLimited => _world?.Retired != true && _receipt?.Unavailable == true;

        /// <summary>True when the task is finished in any way (answered, failed, stopped, refused).</summary>
        public bool IsTerminal => State >= PlanTaskState.Succeeded;
    }

    /// <summary>An immutable view of a plan, for the HUD and for tests.</summary>
    public sealed class OrchestrationPlanSnapshot
    {
        private readonly WorldHistoryLifetime _world;
        internal OrchestrationPlanSnapshot(
            OrchestrationPlan plan,
            OrchestrationPlanState state,
            OrchestrationStopReason stopReason,
            SubAgentErrorCode exhaustedBudget,
            IReadOnlyList<PlanTaskSnapshot> tasks,
            OrchestrationBudgetSnapshot budget)
        {
            PlanId = plan.Id;
            ConversationId = plan.ConversationId;
            Goal = plan.Goal;
            LeadTraceId = plan.Parent.LeadTraceId;
            _world = plan.Parent.WorldHistory?.Lifetime;
            State = state;
            StopReason = stopReason;
            ExhaustedBudget = exhaustedBudget;
            Tasks = tasks;
            Budget = budget;
            int completed = 0;
            int running = 0;
            foreach (PlanTaskSnapshot task in tasks)
                if (task.State == PlanTaskState.Succeeded || task.State == PlanTaskState.DoneByLead)
                    completed++;
                else if (task.State == PlanTaskState.Running || task.State == PlanTaskState.Waiting) running++;

            CompletedTasks = completed;
            ActiveTasks = running;
        }

        /// <summary>Plan id.</summary>
        public string PlanId { get; }

        /// <summary>Conversation the plan belongs to.</summary>
        public string ConversationId { get; }

        /// <summary>The player's instruction that started the plan; never sent to a sub-agent.</summary>
        public string Goal { get; }

        /// <summary>Trace id of the lead turn.</summary>
        public string LeadTraceId { get; }

        /// <summary>Plan state.</summary>
        public OrchestrationPlanState State { get; }

        /// <summary>Why the plan's scope was cancelled; <see cref="OrchestrationStopReason.None"/> while live.</summary>
        public OrchestrationStopReason StopReason { get; }

        /// <summary>The budget that ran out, when <see cref="State"/> is <see cref="OrchestrationPlanState.BudgetExhausted"/>.</summary>
        public SubAgentErrorCode ExhaustedBudget { get; }

        /// <summary>Tasks in declaration order.</summary>
        public IReadOnlyList<PlanTaskSnapshot> Tasks { get; }

        /// <summary>Spending so far.</summary>
        public OrchestrationBudgetSnapshot Budget { get; }

        /// <summary>Tasks that succeeded.</summary>
        public int CompletedTasks { get; }

        /// <summary>Tasks waiting for a slot or running.</summary>
        public int ActiveTasks { get; }

        /// <summary>All tasks the plan knows of.</summary>
        public int TotalTasks => Tasks.Count;

        /// <summary>The reason history is unavailable for this plan.</summary>
        public string WorldHistoryNotice => _world?.Notice ?? "";
    }

    /// <summary>Mutable state of one task; touched only under the owning plan's lock.</summary>
    internal sealed class PlanTask
    {
        public string Id;
        public string Title;
        public string LabelKey;
        public string SubAgentId;
        public PlanTaskState State;
        public int Attempts;
        public string TraceId = "";
        public int Steps;
        public LlmRequestProgress RunProgress;
        public string ResultSummary = "";
        public string ResultDetail = "";
        public string Remaining = "";
        public PlanTaskContinuation Continuation;
        internal SubAgentWorldChangeReceipt WorldReceipt;
        public SubAgentErrorCode ErrorCode;
    }

    internal sealed class PlanTaskContinuation
    {
        internal PlanTaskContinuation(PlanTask task, string remaining, string transcript, WorldHistoryLifetime world)
        {
            TaskId = task.Id;
            Title = task.Title;
            LabelKey = task.LabelKey;
            Remaining = remaining;
            ResultDetail = task.ResultDetail;
            Transcript = transcript;
            World = world;
        }

        internal readonly string TaskId;
        internal readonly string Title;
        internal readonly string LabelKey;
        internal readonly string Remaining;
        internal readonly string ResultDetail;
        internal readonly string Transcript;
        internal readonly WorldHistoryLifetime World;

        internal bool CanCarryTo(WorldHistoryLifetime world) => World?.MatchesWorld(other: world) == true;

        internal bool MatchesLabel(string key, WorldHistoryLifetime world) =>
            !string.IsNullOrEmpty(value: key) && key == LabelKey && CanCarryTo(world: world);
    }

    /// <summary>
    /// One plan: the player's goal, the tasks the lead declared or delegated, their states and the plan's
    /// budget, scope and concurrency gate. The HUD reads <see cref="Snapshot"/>; the delegator drives the
    /// task transitions. Thread-safe.
    /// </summary>
    public sealed class OrchestrationPlan
    {
        /// <summary>
        /// Longest task title the HUD preview shows; a longer one ends in "...". The model and the continuation keep
        /// the whole task text.
        /// </summary>
        public const int MaxTitleChars = 80;

        /// <summary>
        /// Longest result summary the HUD preview shows; a longer one ends in "...". The whole result stays in
        /// <see cref="PlanTaskSnapshot.ResultDetail"/> and in the continuation.
        /// </summary>
        public const int MaxSummaryChars = 160;

        /// <summary>Former cap of a lead-chosen task id; ids are kept whole, so nothing reads this.</summary>
        [Obsolete(message: "A lead-chosen task id is kept whole (trimmed only); nothing reads this cap.")]
        public const int MaxTaskIdChars = 64;

        private readonly object _lock = new();
        private readonly List<PlanTask> _tasks = new();
        private readonly List<PlanTaskContinuation> _previousContinuations;
        private readonly Action _onChanged;
        private OrchestrationPlanState _state = OrchestrationPlanState.Running;
        private SubAgentErrorCode _exhaustedBudget;
        private int _nextTaskOrdinal;

        internal OrchestrationPlan(
            string id,
            string conversationId,
            string goal,
            SubAgentParentContext parent,
            OrchestratorModeOptions options,
            Action onChanged,
            List<PlanTaskContinuation> previousContinuations = null)
        {
            Id = string.IsNullOrWhiteSpace(value: id) ? Guid.NewGuid().ToString(format: "N") : id.Trim();
            ConversationId = conversationId ?? "";
            Goal = goal ?? "";
            Parent = parent ?? throw new ArgumentNullException(paramName: nameof(parent));
            Ledger = new OrchestrationBudgetLedger(options: options);
            Gate = new SubAgentAdmissionGate(capacity: () => options.MaxParallelSubAgents);
            Scope = new OrchestrationScope();
            _previousContinuations = previousContinuations ?? new List<PlanTaskContinuation>();
            _onChanged = onChanged;
        }

        /// <summary>Plan id.</summary>
        public string Id { get; }

        /// <summary>
        /// Reported on every change of the plan (a task declared, started, stepped or finished). The lead turn
        /// carries it as its request progress, so its idle deadline re-arms while sub-agents work.
        /// </summary>
        public LlmRequestProgress Progress { get; } = new();

        /// <summary>Conversation the plan belongs to.</summary>
        public string ConversationId { get; }

        /// <summary>The player's instruction that started the plan.</summary>
        public string Goal { get; }

        /// <summary>What the plan inherits from the lead turn.</summary>
        public SubAgentParentContext Parent { get; }

        /// <summary>The cancellation root of the plan; link the lead turn's token to <see cref="OrchestrationScope.Token"/>.</summary>
        public OrchestrationScope Scope { get; }

        /// <summary>Budget the plan was started with.</summary>
        public OrchestrationBudget Budget => Ledger.Budget;

        /// <summary>Current state.</summary>
        public OrchestrationPlanState State
        {
            get
            {
                lock (_lock)
                {
                    return _state;
                }
            }
        }

        internal OrchestrationBudgetLedger Ledger { get; }

        internal SubAgentAdmissionGate Gate { get; }

        /// <summary>
        /// Declares a task up front so the HUD can show the whole plan ("walls 2/5") before anything runs.
        /// Returns the task id the lead later passes as <c>task_id</c>.
        /// </summary>
        public string DeclareTask(string title, string subAgentId = "")
        {
            string id;
            lock (_lock)
            {
                id = NextTaskIdLocked();
                _tasks.Add(item: new PlanTask
                {
                    Id = id,
                    Title = ClipLine(text: title, maxChars: MaxTitleChars),
                    LabelKey = SubAgentRequestFactory.NormalizeTaskText(text: title),
                    SubAgentId = subAgentId?.Trim() ?? "",
                    State = PlanTaskState.Pending
                });
            }

            NotifyChanged();
            return id;
        }

        /// <summary>
        /// Counts one step of tool activity for the task whose latest run has <paramref name="traceId"/>
        /// (a host forwards the sub-agent's tool-call events here). Returns false for an unknown trace.
        /// </summary>
        public bool TryRecordActivity(string traceId)
        {
            if (string.IsNullOrWhiteSpace(value: traceId)) return false;

            string trimmed = traceId.Trim();
            bool recorded = false;
            LlmRequestProgress runProgress = null;
            lock (_lock)
            {
                foreach (PlanTask task in _tasks)
                    if (task.State == PlanTaskState.Running &&
                        string.Equals(a: task.TraceId, b: trimmed, comparisonType: StringComparison.Ordinal))
                    {
                        task.Steps++;
                        runProgress = task.RunProgress;
                        recorded = true;
                        break;
                    }
            }

            if (recorded)
            {
                // WHY both signals: the sub-agent's own deadline is re-armed by its tool activity, and the lead
                // waiting for it is re-armed by every plan change (NotifyChanged reports Progress).
                runProgress?.Report();
                NotifyChanged();
            }

            return recorded;
        }

        /// <summary>An immutable view of the plan now.</summary>
        public OrchestrationPlanSnapshot Snapshot()
        {
            OrchestrationPlanState state;
            SubAgentErrorCode exhausted;
            List<PlanTaskSnapshot> tasks;
            lock (_lock)
            {
                state = _state;
                exhausted = _exhaustedBudget;
                tasks = new List<PlanTaskSnapshot>(capacity: _tasks.Count);
                foreach (PlanTask task in _tasks) tasks.Add(item: new PlanTaskSnapshot(task: task, world: Parent.WorldHistory?.Lifetime));
            }

            return new OrchestrationPlanSnapshot(plan: this, state: state, stopReason: Scope.StopReason,
                exhaustedBudget: exhausted, tasks: tasks.AsReadOnly(),
                budget: Ledger.Snapshot());
        }

        /// <summary>
        /// Finds the declared task <paramref name="taskId"/> or creates a new one, and marks it waiting for a
        /// slot. Refuses a task that is already waiting or running.
        /// </summary>
        internal SubAgentErrorCode TryBeginTask(
            string taskId,
            string subAgentId,
            string taskText,
            WorldHistoryLifetime currentWorld,
            out string resolvedTaskId,
            out int attempt,
            out PlanTaskContinuation previous)
        {
            resolvedTaskId = "";
            attempt = 0;
            previous = null;
            string key = SubAgentRequestFactory.NormalizeTaskText(text: taskText);
            WorldHistoryLifetime world = Parent.WorldHistory?.Lifetime;
            lock (_lock)
            {
                PlanTask task = null;
                // WHY: an id is an identifier, not a preview; cutting it (by length or at a line break) made two
                // WHY: ids with one prefix the same task and reported back an id the lead never chose.
                string id = (taskId ?? "").Trim();
                if (id.Length > 0) task = FindLocked(taskId: id);
                if (task?.State is PlanTaskState.Waiting or PlanTaskState.Running)
                {
                    resolvedTaskId = task.Id;
                    return SubAgentErrorCode.TaskBusy;
                }

                if (task?.State is PlanTaskState.Succeeded or PlanTaskState.DoneByLead or PlanTaskState.Abandoned)
                {
                    resolvedTaskId = task.Id;
                    return SubAgentErrorCode.TaskClosed;
                }

                bool firstAttempt = task == null || task.Attempts == 0;
                int retryIndex = firstAttempt && id.Length > 0
                    ? _previousContinuations.FindIndex(match: candidate => candidate.TaskId == id)
                    : -1;
                PlanTaskContinuation continuation = retryIndex >= 0
                    ? _previousContinuations[index: retryIndex] : task?.Continuation;
                if (continuation != null && (!continuation.CanCarryTo(world: world) ||
                                             !continuation.CanCarryTo(world: currentWorld)))
                {
                    resolvedTaskId = id;
                    return SubAgentErrorCode.TaskWorldChanged;
                }

                if (firstAttempt && retryIndex < 0)
                {
                    string labelKey = task?.LabelKey ?? key;
                    PlanTaskContinuation conflict = _tasks.Find(match: candidate =>
                        candidate.Continuation?.MatchesLabel(key: labelKey, world: world) == true)?.Continuation ??
                        _previousContinuations.Find(match: candidate => candidate.MatchesLabel(key: labelKey, world: world));
                    if (conflict != null)
                    {
                        resolvedTaskId = conflict.TaskId;
                        return SubAgentErrorCode.TaskBusy;
                    }
                }

                if (task == null)
                {
                    task = new PlanTask
                    {
                        Id = id.Length == 0 ? NextTaskIdLocked() : id,
                        Title = ClipLine(text: taskText, maxChars: MaxTitleChars),
                        LabelKey = key
                    };
                    _tasks.Add(item: task);
                }
                if (retryIndex >= 0)
                {
                    PlanTaskContinuation retry = _previousContinuations[index: retryIndex];
                    _previousContinuations.RemoveAt(index: retryIndex);
                    task.Continuation = retry;
                    task.Title = retry.Title;
                    task.LabelKey = retry.LabelKey;
                    task.Remaining = ClipLine(text: retry.Remaining, maxChars: MaxSummaryChars);
                    task.ResultSummary = task.Remaining;
                    task.ResultDetail = retry.ResultDetail;
                }

                if (task.Continuation?.CanCarryTo(world: world) == true) previous = task.Continuation;
                task.SubAgentId = subAgentId ?? "";
                task.State = PlanTaskState.Waiting;
                task.Attempts++;
                task.Steps = 0;
                task.WorldReceipt = null;
                task.ErrorCode = SubAgentErrorCode.None;
                resolvedTaskId = task.Id;
                attempt = task.Attempts;
            }

            NotifyChanged();
            return SubAgentErrorCode.None;
        }

        internal List<PlanTaskContinuation> KeepContinuations()
        {
            lock (_lock)
            {
                List<PlanTaskContinuation> retained = _previousContinuations.FindAll(match: item => item.World?.Retired != true);
                foreach (PlanTask task in _tasks)
                    if (task.Continuation != null && task.Continuation.World?.Retired != true)
                        retained.Add(item: task.Continuation);
                return retained;
            }
        }

        internal void MarkTaskRunning(string taskId, string traceId, LlmRequestProgress runProgress = null)
        {
            lock (_lock)
            {
                PlanTask task = FindLocked(taskId: taskId);
                if (task == null) return;

                task.State = PlanTaskState.Running;
                task.TraceId = traceId ?? "";
                task.RunProgress = runProgress;
            }

            NotifyChanged();
        }

        internal void FinishTask(string taskId, PlanTaskState state, SubAgentErrorCode errorCode, string result,
            SubAgentWorldChangeReceipt worldReceipt = null, string transcript = null, string resultDetail = null)
        {
            lock (_lock)
            {
                PlanTask task = FindLocked(taskId: taskId);
                if (task == null) return;

                // WHY: the delegator already bounds the returned text by the worker's result limit.
                if (state == PlanTaskState.Succeeded || state == PlanTaskState.Incomplete ||
                    task.Remaining.Length == 0)
                    task.ResultDetail = resultDetail ?? result ?? "";
                if (state == PlanTaskState.Succeeded)
                {
                    task.Remaining = "";
                    task.Continuation = null;
                }
                if (state == PlanTaskState.Incomplete)
                    task.Remaining = ClipLine(text: result, maxChars: MaxSummaryChars);
                if (transcript != null)
                    task.Continuation = new PlanTaskContinuation(task: task,
                        remaining: state == PlanTaskState.Incomplete ? result : task.Continuation?.Remaining ?? "",
                        transcript: transcript, world: Parent.WorldHistory?.Lifetime);
                task.State = task.Remaining.Length > 0 ? PlanTaskState.Incomplete : state;
                task.ErrorCode = task.State == PlanTaskState.Incomplete ? SubAgentErrorCode.TaskIncomplete : errorCode;
                task.WorldReceipt = worldReceipt;
                task.ResultSummary = task.State == PlanTaskState.Incomplete ? task.Remaining : state == PlanTaskState.Succeeded
                    ? ClipLine(text: result, maxChars: MaxSummaryChars)
                    : "";
                if (task.State == PlanTaskState.Incomplete && _state == OrchestrationPlanState.Completed)
                    _state = OrchestrationPlanState.Incomplete;
            }

            NotifyChanged();
        }

        internal bool ResolveTask(string taskId, PlanTaskState resolution)
        {
            lock (_lock)
            {
                PlanTask task = FindLocked(taskId: taskId);
                if (task?.State is PlanTaskState.Waiting or PlanTaskState.Running)
                    return false;

                WorldHistoryLifetime world = Parent.WorldHistory?.Lifetime;
                int retainedIndex = _previousContinuations.FindIndex(match: candidate =>
                    candidate.TaskId == taskId && candidate.CanCarryTo(world: world));
                if (task == null)
                {
                    if (retainedIndex < 0) return false;

                    PlanTaskContinuation retained = _previousContinuations[index: retainedIndex];
                    task = new PlanTask { Id = retained.TaskId, Title = retained.Title, LabelKey = retained.LabelKey };
                    _tasks.Add(item: task);
                }

                if (retainedIndex >= 0) _previousContinuations.RemoveAt(index: retainedIndex);
                task.State = resolution;
                task.ErrorCode = SubAgentErrorCode.None;
                task.Remaining = "";
                task.Continuation = null;
                task.ResultSummary = "";
                task.ResultDetail = "";
                // WHY: the lead can still resolve the work. The exhausted budget remains closed to delegations.
                if (_state == OrchestrationPlanState.BudgetExhausted) _state = OrchestrationPlanState.Running;
            }

            NotifyChanged();
            return true;
        }

        /// <summary>Records that <paramref name="budget"/> ran out; the plan accepts no further delegation.</summary>
        internal void MarkBudgetExhausted(SubAgentErrorCode budget)
        {
            bool changed = false;
            lock (_lock)
            {
                if (_state == OrchestrationPlanState.Running)
                {
                    _state = OrchestrationPlanState.BudgetExhausted;
                    _exhaustedBudget = budget;
                    changed = true;
                }
            }

            if (changed) NotifyChanged();
        }

        /// <summary>The budget that ran out, or <see cref="SubAgentErrorCode.None"/>.</summary>
        internal SubAgentErrorCode ExhaustedBudget
        {
            get
            {
                lock (_lock)
                {
                    return _exhaustedBudget;
                }
            }
        }

        /// <summary>
        /// Moves the plan to a terminal state. A plan already terminal keeps its first terminal state, except
        /// that <see cref="OrchestrationPlanState.Cancelled"/> overrides a budget stop, since the player's Stop
        /// is the more recent fact. Returns whether the state changed.
        /// </summary>
        internal bool TryFinish(OrchestrationPlanState state)
        {
            if (state == OrchestrationPlanState.Running) return false;

            bool changed = false;
            lock (_lock)
            {
                bool budgetStop = _state == OrchestrationPlanState.BudgetExhausted;
                if (_state == OrchestrationPlanState.Running ||
                    (budgetStop && state == OrchestrationPlanState.Cancelled))
                {
                    _state = state == OrchestrationPlanState.Completed &&
                             _tasks.Exists(match: task => task.Remaining.Length > 0 || task.State == PlanTaskState.Abandoned)
                        ? OrchestrationPlanState.Incomplete
                        : state;
                    changed = true;
                }

                if (state == OrchestrationPlanState.Cancelled)
                    foreach (PlanTask task in _tasks)
                        if (task.State == PlanTaskState.Pending)
                        {
                            task.State = PlanTaskState.Cancelled;
                            changed = true;
                        }
            }

            if (changed) NotifyChanged();

            return changed;
        }

        private PlanTask FindLocked(string taskId)
        {
            foreach (PlanTask task in _tasks)
                if (string.Equals(a: task.Id, b: taskId, comparisonType: StringComparison.Ordinal))
                    return task;

            return null;
        }

        private string NextTaskIdLocked()
        {
            string id;
            do
            {
                _nextTaskOrdinal++;
                id = "t" + _nextTaskOrdinal;
            } while (FindLocked(taskId: id) != null ||
                     _previousContinuations.Exists(match: candidate => candidate.TaskId == id));

            return id;
        }

        private void NotifyChanged()
        {
            Progress.Report();
            _onChanged?.Invoke();
        }

        internal static string ClipLine(string text, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(value: text)) return "";

            string trimmed = text.Trim();
            int newline = trimmed.IndexOfAny(anyOf: new[] { '\r', '\n' });
            string line = newline >= 0 ? trimmed.Substring(startIndex: 0, length: newline).TrimEnd() : trimmed;
            if (line.Length <= maxChars) return line;

            return line.Substring(startIndex: 0, length: Math.Max(val1: 1, val2: maxChars - 3)).TrimEnd() + "...";
        }
    }
}
