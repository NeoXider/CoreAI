using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// The background sub-agents of one conversation in <see cref="OrchestrationStyle.Team"/>: the chat agent starts
    /// them (<see cref="Start"/>), messages or continues them (<see cref="Send"/>), lists and reads them
    /// (<see cref="Read"/>) and stops them (<see cref="Stop"/>), and they outlive the turn that started them. A member
    /// that goes idle on its own leaves a <see cref="SubAgentNotice"/> for the lead (<see cref="TakeNotices"/>).
    /// <para>
    /// A member's turn is one run of <see cref="IAiTaskResultService"/> in a fresh request: its user message is the
    /// task (first turn) or the waiting messages after its earlier conversation as text (a continuation). Messages
    /// that arrive while it works wait in its inbox and start its next turn when the current one ends; only when it
    /// goes idle with an empty inbox does the lead get a notice.
    /// </para>
    /// <para>
    /// Budget: <see cref="BeginInstructionWindow"/> (one player message) opens a window of
    /// <see cref="OrchestratorModeOptions.MaxSubAgentCallsPerPlan"/> runs and the token cap; every turn reserves one
    /// run when it is asked for, so a refusal is immediate, and a stop refunds what never ran.
    /// </para>
    /// <para>
    /// Resumable: a turn is one or more steps (one request each). No wall clock ends a turn that keeps making
    /// progress. A step is cut when its request shows no progress for
    /// <see cref="OrchestratorModeOptions.SubAgentStallTimeoutSeconds"/>, ends at its next safe point when it reaches
    /// its step budget, and may end on a transient provider failure; the task then continues in a new step by itself
    /// (at most <see cref="OrchestratorModeOptions.MaxSubAgentAutoContinues"/> times), told what its
    /// <see cref="SubAgentTaskJournal"/> recorded. A task that reaches a budget pauses with its work kept
    /// (<see cref="SubAgentMemberState.Paused"/>); a failure a retry cannot fix reports what was done and what is left.
    /// </para>
    /// <para>
    /// Nesting (<see cref="OrchestratorModeOptions.MaxSubAgentDepth"/>, 1 by default: the lead may start sub-agents, a
    /// sub-agent may not start its own): a member's controls are bound to it and refuse at the deepest level; the
    /// members it starts report to it (as news in its next turn), are stopped with it and share the window and the
    /// member limit of the conversation.
    /// </para>
    /// <para>
    /// WebGL-safe: no thread, no timer, no blocking wait. A member's turns run in an async loop started by the call
    /// that gave it work; it waits on the team's FIFO <see cref="SubAgentAdmissionGate"/>, and every deadline and wait
    /// is the host's <see cref="ILlmAsyncMarshaler.DelayAsync"/> (frame-driven in the Unity host). Task sources are
    /// created without <c>RunContinuationsAsynchronously</c> and completed outside the lock. Thread-safe.
    /// </para>
    /// </summary>
    public sealed class SubAgentTeam : IDisposable
    {
        /// <summary>Heading of the news block a lead turn gets in its request's cache-safe tail.</summary>
        public const string NewsHeading = "## Sub-agent news";

        private const string WakeHeading = "Sub-agent news (not from the player):";
        private const string WakeInstruction =
            "Take any required next step now. Tell the player what changed or that work is continuing.";

        /// <summary>Transcript entries one member keeps; older tool steps go first.</summary>
        public const int MaxTranscriptEntries = 200;

        private readonly object _lock = new();
        private readonly ISubAgentRegistry _registry;
        private readonly IAiTaskResultService _runner;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;
        private readonly IOrchestrationClock _clock;
        private readonly ILog _log;
        private readonly SubAgentRunMarker _marker;
        private readonly SubAgentWorldHistoryRoutes _worldHistoryRoutes;
        private volatile ISubAgentWorldHistory _worldHistory;
        private readonly SubAgentAdmissionGate _gate;
        private readonly List<SubAgentMember> _members = new();
        private readonly Dictionary<string, int> _counters = new(comparer: StringComparer.OrdinalIgnoreCase);
        private long _nextTaskNumber;
        private readonly List<SubAgentNotice> _notices = new();

        // WHY apart from the notices: a player's Stop must not wake the lead, but its next turn should know what was
        // stopped and what it had done, so these ride only with the notices a lead turn takes.
        private readonly List<SubAgentNotice> _stopNotes = new();
        private readonly List<LeadWaiter> _leadWaiters = new();
        private readonly string[] _guardedToolNames;
        private readonly SynchronizationContext _home;
        private OrchestrationBudgetLedger _ledger;
        private OrchestrationScope _leadScope = new();
        private SubAgentParentContext _leadContext;
        internal LeadModVerification ModVerification { get; private set; } = new();
        private int _leadTurns;
        private bool _wakePending;
        private bool _wakeDeferred;
        private bool _wakeRunning;
        private int _wakes;
        private readonly HashSet<string> _wakeReports = new(comparer: StringComparer.Ordinal);
        private bool _wakeHasProgress;
        private int _stallHintLogged;
        private bool _disposed;

        /// <summary>Creates a team.</summary>
        /// <param name="id">The conversation the team belongs to; part of every member's trace and scope.</param>
        /// <param name="options">Mode options (budgets, limits, tool names).</param>
        /// <param name="registry">The sub-agent types members are started from.</param>
        /// <param name="runner">
        /// Runs one member turn. Compose it BELOW the admission queue (the <see cref="AiOrchestrator"/> itself), as
        /// for <see cref="OrchestratorSession"/>.
        /// </param>
        /// <param name="asyncMarshaler">Host delay for deadlines; a Unity host passes its frame-driven marshaler.</param>
        /// <param name="log">Log for observer and loop failures; null logs nothing.</param>
        /// <param name="clock">
        /// Time of steps and tasks; null uses <paramref name="asyncMarshaler"/> when it is also an
        /// <see cref="IOrchestrationClock"/> (a simulated clock in a test), else <see cref="StopwatchOrchestrationClock"/>.
        /// </param>
        public SubAgentTeam(
            string id,
            OrchestratorModeOptions options,
            ISubAgentRegistry registry,
            IAiTaskResultService runner,
            ILlmAsyncMarshaler asyncMarshaler = null,
            ILog log = null,
            IOrchestrationClock clock = null)
            : this(id: id, options: options, registry: registry, runner: runner,
                worldHistory: null, asyncMarshaler: asyncMarshaler, log: log, clock: clock)
        {
        }

        /// <summary>Creates an orchestrator with an optional world history provider.</summary>
        public SubAgentTeam(
            ISubAgentWorldHistory worldHistory,
            string id,
            OrchestratorModeOptions options,
            ISubAgentRegistry registry,
            IAiTaskResultService runner,
            ILlmAsyncMarshaler asyncMarshaler = null,
            ILog log = null,
            IOrchestrationClock clock = null)
            : this(id: id, options: options, registry: registry, runner: runner, asyncMarshaler: asyncMarshaler,
                log: log, marker: null, clock: clock, worldHistory: worldHistory)
        {
        }

        internal SubAgentTeam(
            string id,
            OrchestratorModeOptions options,
            ISubAgentRegistry registry,
            IAiTaskResultService runner,
            ILlmAsyncMarshaler asyncMarshaler,
            ILog log,
            SubAgentRunMarker marker,
            IOrchestrationClock clock = null,
            ISubAgentWorldHistory worldHistory = null,
            SubAgentWorldHistoryRoutes worldHistoryRoutes = null)
        {
            Id = id?.Trim() ?? "";
            Options = options ?? throw new ArgumentNullException(paramName: nameof(options));
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _runner = runner ?? throw new ArgumentNullException(paramName: nameof(runner));
            // WHY: the portable default delays on Task.Delay, which never fires in a WebGL player; a Unity host
            // passes its frame-driven marshaler so the deadline exists there.
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            _clock = clock ?? asyncMarshaler as IOrchestrationClock ?? new StopwatchOrchestrationClock();
            _log = log ?? NullLog.Instance;
            _marker = marker ?? new SubAgentRunMarker();
            _worldHistory = worldHistory;
            _worldHistoryRoutes = worldHistoryRoutes;
            _gate = new SubAgentAdmissionGate(capacity: () => Options.MaxParallelSubAgents);
            Options.ParallelLimitChanged += _gate.CapacityChanged;
            _ledger = new OrchestrationBudgetLedger(options: options);
            _home = SynchronizationContext.Current;
            _guardedToolNames = new[]
            {
                options.StartToolName, options.SendToolName, options.ReadToolName, options.StopToolName,
                options.DeclareToolName
            };
        }

        /// <summary>The conversation the team belongs to.</summary>
        public string Id { get; }

        /// <summary>Mode options.</summary>
        public OrchestratorModeOptions Options { get; }

        internal ISubAgentWorldHistory WorldHistory
        {
            get => _worldHistory;
            set => _worldHistory = value;
        }

        internal SubAgentWorldHistoryRoutes.Binding AdmitWorldHistory(CoreAI.Authority.ActorContext? actor)
        {
            ISubAgentWorldHistory fallback = _worldHistory;
            return _worldHistoryRoutes?.Bind(actor: actor, fallback: fallback) ??
                   SubAgentWorldHistoryRoutes.Binding.FromFallback(actor: actor, fallback: fallback);
        }

        /// <summary>Raised after every change of a member, the notices or the budget window; never under the lock.</summary>
        public event Action Changed;

        /// <summary>Raised when a member that went idle on its own leaves a notice for the lead.</summary>
        public event Action<SubAgentNotice> NoticeQueued;

        /// <summary>True while the current execution flow is inside a member's (or a delegation's) run.</summary>
        public bool IsInsideMemberRun => _marker.IsInside;

        /// <summary>Spending of the current budget window.</summary>
        public OrchestrationBudgetSnapshot Budget
        {
            get
            {
                lock (_lock)
                {
                    return _ledger.Snapshot();
                }
            }
        }

        /// <summary>Notices waiting for the lead.</summary>
        public int PendingNotices
        {
            get
            {
                lock (_lock)
                {
                    return _notices.Count;
                }
            }
        }

        /// <summary>True while a lead turn of the conversation runs or a wake turn is pending or running.</summary>
        public bool IsLeadBusy
        {
            get
            {
                lock (_lock)
                {
                    return _leadTurns > 0 || _wakePending || _wakeRunning;
                }
            }
        }

        /// <summary>True when notices wait, no lead turn runs and the window still allows a wake turn.</summary>
        public bool IsWakeDue
        {
            get
            {
                lock (_lock)
                {
                    return IsWakeDueLocked();
                }
            }
        }

        /// <summary>Token of the lead turns of this conversation; Stop cancels it (a new one serves the next turn).</summary>
        internal CancellationToken LeadToken
        {
            get
            {
                lock (_lock)
                {
                    return _leadScope.Token;
                }
            }
        }

        internal double StatusClockSeconds => _clock.NowSeconds;

        /// <summary>Every member, in creation order.</summary>
        public IReadOnlyList<SubAgentMemberSnapshot> Snapshot()
        {
            lock (_lock)
            {
                if (_members.Count == 0)
                    // WHY: the HUD asks every frame; a conversation that never delegated allocates nothing.
                    return Array.Empty<SubAgentMemberSnapshot>();

                double now = _clock.NowSeconds;
                List<SubAgentMemberSnapshot> members = new(capacity: _members.Count);
                foreach (SubAgentMember member in _members)
                    members.Add(item: new SubAgentMemberSnapshot(member: member, nowSeconds: now));

                return members.AsReadOnly();
            }
        }

        /// <summary>
        /// The tool calls of member <paramref name="agent"/>'s current (or last) task, oldest first, with how each
        /// ended; empty for an unknown name. This is the record a continued task is told about and that keeps its
        /// world edits from being applied twice.
        /// </summary>
        public IReadOnlyList<SubAgentToolRecord> ToolCalls(string agent)
        {
            SubAgentTaskJournal journal;
            lock (_lock)
            {
                journal = FindLocked(agent: agent)?.Journal;
            }

            return journal == null ? Array.Empty<SubAgentToolRecord>() : journal.Records;
        }

        /// <summary>The transcript of member <paramref name="agent"/>; empty for an unknown name.</summary>
        public IReadOnlyList<SubAgentTranscriptEntry> Transcript(string agent)
        {
            lock (_lock)
            {
                SubAgentMember member = FindLocked(agent: agent);
                return member == null
                    ? Array.Empty<SubAgentTranscriptEntry>()
                    : new List<SubAgentTranscriptEntry>(collection: member.Transcript).AsReadOnly();
            }
        }

        /// <summary>
        /// The lead turn now running: members started or continued from now on run as its actor, with its priority
        /// and traces derived from its trace. The driver sets it when a lead turn begins.
        /// </summary>
        public void SetLeadContext(SubAgentParentContext parent)
        {
            if (parent != null)
            {
                parent.WorldHistory ??= AdmitWorldHistory(actor: parent.ActorContext);
                parent.ModVerification = ModVerification;
            }
            lock (_lock)
            {
                _leadContext = parent;
            }
        }

        /// <summary>Opens a fresh budget window (one player message): runs, tokens and wake turns start from zero.</summary>
        public void BeginInstructionWindow()
        {
            lock (_lock)
            {
                _ledger = new OrchestrationBudgetLedger(options: Options);
                ModVerification = new LeadModVerification();
                _wakes = 0;
                _wakeDeferred = false;
                _wakeReports.Clear();
            }

            RaiseChanged();
        }

        /// <summary>
        /// Starts a member of type <paramref name="subAgentId"/> on <paramref name="task"/> and returns at once with
        /// its name and task id; it never waits for the run.
        /// </summary>
        public SubAgentControlResult Start(string subAgentId, string task, string label = "")
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Start);

            return StartCore(caller: null, subAgentId: subAgentId, task: task, label: label);
        }

        /// <summary>
        /// <see cref="Start"/> on behalf of member <paramref name="caller"/> (nesting, <see cref="OrchestratorModeOptions.MaxSubAgentDepth"/>):
        /// the new member is its child, reports to it and is stopped with it.
        /// </summary>
        internal SubAgentControlResult StartAs(SubAgentMember caller, string subAgentId, string task, string label = "")
        {
            return StartCore(caller: caller, subAgentId: subAgentId, task: task, label: label);
        }

        private SubAgentControlResult StartCore(SubAgentMember caller, string subAgentId, string task, string label)
        {
            const SubAgentControlAction action = SubAgentControlAction.Start;
            if (string.IsNullOrWhiteSpace(value: task))
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.InvalidArguments,
                    message: "'task' is required: the whole job with every fact the sub-agent needs.");

            string id = subAgentId?.Trim() ?? "";
            if (id.Length == 0 || !_registry.TryGet(id: id, definition: out SubAgentDefinition definition))
                return SubAgentControlResult.Refused(action: action,
                    code: id.Length == 0 ? SubAgentErrorCode.InvalidArguments : SubAgentErrorCode.UnknownSubAgent,
                    message: (id.Length == 0 ? "'subagent' is required." : $"There is no sub-agent type '{id}'.") +
                             " Types: " + DescribeTypes() + ".");

            SubAgentParentContext parent = caller?.Parent ?? Volatile.Read(location: ref _leadContext) ?? DefaultParent();
            string trimmedTask = task.Trim();
            string title = string.IsNullOrWhiteSpace(value: label) ? trimmedTask : label;
            string labelKey = SubAgentRequestFactory.NormalizeTaskText(text: title);
            SubAgentMember member;
            SubAgentControlResult result;
            lock (_lock)
            {
                if (_disposed) return RefuseClosed(action: action);

                if (caller != null)
                {
                    SubAgentControlResult refusal = CheckNestingLocked(caller: caller, action: action);
                    if (refusal != null) return refusal;
                }

                parent = caller?.Parent ?? _leadContext ?? parent;
                member = FindUnfinishedStartMatchLocked(caller: caller, labelKey: labelKey,
                    world: parent.WorldHistory?.Lifetime);
                if (member != null)
                    return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.TaskBusy,
                        message: $"Task {member.TaskId} ({member.Name}) with this label is paused in this world. " +
                                 $"Use {Options.SendToolName} with its task_id to continue it.", agent: member.Name,
                        taskId: member.TaskId);

                SubAgentControlResult cap = CheckActiveBudgetLocked(parent: caller, action: action);
                if (cap != null) return cap;

                SubAgentErrorCode reserve = _ledger.TryReserveCall();
                if (reserve != SubAgentErrorCode.None)
                    return SubAgentControlResult.Refused(action: action, code: reserve,
                        message: DescribeBudgetLocked(budget: reserve));

                member = new SubAgentMember(name: NextNameLocked(subAgentId: definition.Id), definition: definition,
                    label: OrchestrationPlan.ClipLine(text: title, maxChars: OrchestrationPlan.MaxTitleChars),
                    parent: parent)
                {
                    TaskId = NextTaskIdLocked(),
                    LabelKey = labelKey,
                    PendingTask = trimmedTask,
                    Activity = new CancellationTokenSource(),
                    LoopRunning = true,
                    ParentMember = caller,
                    Depth = caller == null ? 1 : caller.Depth + 1
                };
                member.Reservations.Enqueue(item: _ledger);
                member.Append(kind: SubAgentTranscriptKind.Task, text: trimmedTask, turn: 1);
                TrimFinishedHistoryLocked();
                _members.Add(item: member);
                result = new SubAgentControlResult
                    { Ok = true, Action = action, Agent = member.Name, TaskId = member.TaskId };
            }

            return DispatchMember(member: member, startLoop: true, result: result);
        }

        private SubAgentMember FindUnfinishedStartMatchLocked(SubAgentMember caller, string labelKey,
            WorldHistoryLifetime world)
        {
            foreach (SubAgentMember member in _members)
            {
                if (member.ParentMember == caller && member.TaskOpen && member.LabelKey == labelKey &&
                    member.State == SubAgentMemberState.Paused && member.TaskWorld?.MatchesWorld(other: world) == true)
                    return member;
            }
            return null;
        }

        /// <summary>
        /// Sends <paramref name="message"/> to member <paramref name="agent"/>: a busy member gets it when its current
        /// turn ends (<see cref="SubAgentDelivery.Queued"/>), an idle one continues its job with its conversation now
        /// (<see cref="SubAgentDelivery.Started"/>).
        /// </summary>
        public SubAgentControlResult Send(string agent, string message)
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Send);

            return SendCore(caller: null, agent: agent, message: message, taskId: null);
        }

        /// <summary>Messages or continues an open task by its id.</summary>
        public SubAgentControlResult SendTask(string taskId, string message)
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Send);

            return SendCore(caller: null, agent: null, message: message, taskId: taskId ?? "");
        }

        /// <summary><see cref="Send"/> from member <paramref name="caller"/> to one of its own sub-agents.</summary>
        internal SubAgentControlResult SendAs(SubAgentMember caller, string agent, string message)
        {
            return SendCore(caller: caller, agent: agent, message: message, taskId: null);
        }

        internal SubAgentControlResult SendTaskAs(SubAgentMember caller, string taskId, string message) =>
            SendCore(caller: caller, agent: null, message: message, taskId: taskId ?? "");

        private SubAgentControlResult SendCore(SubAgentMember caller, string agent, string message, string taskId)
        {
            const SubAgentControlAction action = SubAgentControlAction.Send;
            SubAgentControlResult off = RefuseControlWithoutNesting(caller: caller, action: action);
            if (off != null) return off;

            if (string.IsNullOrWhiteSpace(value: message))
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.InvalidArguments,
                    message: "'message' is required.", agent: agent?.Trim(), taskId: taskId?.Trim());

            SubAgentMember member;
            SubAgentControlResult result;
            bool startLoop;
            lock (_lock)
            {
                if (_disposed) return RefuseClosed(action: action);

                SubAgentControlResult refusal = ResolveTargetLocked(caller: caller, action: action, agent: agent,
                    taskId: taskId, member: out member);
                if (refusal != null) return refusal;
                if (taskId != null && IsClosedTask(member: member))
                    return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.TaskClosed,
                        message: $"Task {member.TaskId} is closed. Start a new task for new work.", agent: member.Name,
                        taskId: member.TaskId);

                result = QueueMessageLocked(caller: caller, member: member, text: message.Trim(), action: action,
                    startLoop: out startLoop);
                if (!result.Ok) return result;
            }

            return DispatchMember(member: member, startLoop: startLoop, result: result);
        }

        private SubAgentControlResult QueueMessageLocked(SubAgentMember caller, SubAgentMember member, string text,
            SubAgentControlAction action, out bool startLoop)
        {
            startLoop = false;
            bool idle = member.State >= SubAgentMemberState.Finished;
            SubAgentParentContext currentParent = caller?.Parent ?? _leadContext;
            SubAgentParentContext nextParent = currentParent ?? member.Parent;
            if (member.TaskOpen || !idle)
            {
                WorldHistoryLifetime originalWorld = member.TaskWorld ?? member.Parent.WorldHistory?.Lifetime;
                CoreAI.Authority.ActorContext? actor = currentParent?.ActorContext ??
                    AgentToolCallerScope.HistoryCaller?.ActorContext ?? nextParent.ActorContext;
                WorldHistoryLifetime currentWorld = AdmitWorldHistory(actor: actor).Lifetime;
                if (originalWorld?.MatchesWorld(other: currentWorld) != true ||
                    !originalWorld.MatchesWorld(other: nextParent.WorldHistory?.Lifetime))
                    return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.TaskWorldChanged,
                        message: $"Task {member.TaskId} belongs to a different world lifetime. Start a new task in this world.",
                        agent: member.Name, taskId: member.TaskId);
            }

            if (idle)
            {
                SubAgentControlResult cap = CheckActiveBudgetLocked(parent: caller, action: action);
                if (cap != null) return cap;
            }

            if (!idle && member.Inbox.Count >= Math.Max(val1: 1, val2: Options.MaxInboxMessages))
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.InboxFull,
                    message: $"{member.Name} already has {member.Inbox.Count} messages waiting; wait for its answer.",
                    agent: member.Name, taskId: member.TaskId);

            // WHY: a queued member's next turn is reserved. Messages to a working member share one extra turn.
            if (idle || (member.State == SubAgentMemberState.Working && member.Inbox.Count == 0))
            {
                SubAgentErrorCode reserve = _ledger.TryReserveCall();
                if (reserve != SubAgentErrorCode.None)
                    return SubAgentControlResult.Refused(action: action, code: reserve,
                        message: DescribeBudgetLocked(budget: reserve), agent: member.Name, taskId: member.TaskId);

                member.Reservations.Enqueue(item: _ledger);
            }

            member.Inbox.Add(item: text);
            member.BlockedBy = "";
            member.Append(kind: SubAgentTranscriptKind.Message, text: text, turn: member.Turns + 1);
            member.Parent = nextParent;
            if (idle)
            {
                if (IsClosedTask(member: member))
                {
                    member.TaskId = NextTaskIdLocked();
                    member.LabelKey = SubAgentRequestFactory.NormalizeTaskText(text: text);
                    member.TaskStatusLabel = OrchestrationPlan.ClipLine(text: text,
                        maxChars: OrchestrationPlan.MaxTitleChars);
                }
                member.State = SubAgentMemberState.Queued;
                member.LastError = "";
                member.Activity = new CancellationTokenSource();
                startLoop = !member.LoopRunning;
                member.LoopRunning = true;
            }

            return new SubAgentControlResult
            {
                Ok = true,
                Action = action,
                Agent = member.Name,
                TaskId = member.TaskId,
                Delivery = idle ? SubAgentDelivery.Started : SubAgentDelivery.Queued
            };
        }

        private SubAgentControlResult DispatchMember(SubAgentMember member, bool startLoop, SubAgentControlResult result)
        {
            RaiseChanged();
            if (startLoop) StartLoop(member: member);

            lock (_lock)
            {
                if (result.TaskId == member.TaskId)
                {
                    result.State = member.State;
                    result.Turns = member.Turns;
                    result.PendingMessages = member.Inbox.Count;
                }
                return result;
            }
        }

        /// <summary>
        /// Without <paramref name="agent"/>: every member and its state. With it: the member's state and its own
        /// output (answers, failures, tool steps) after <paramref name="cursor"/>, newest kept within
        /// <see cref="OrchestratorModeOptions.MaxReadChars"/>. Reading changes nothing.
        /// </summary>
        public SubAgentControlResult Read(string agent = "", int cursor = 0)
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Read);

            return ReadCore(caller: null, agent: agent, cursor: cursor, taskId: null);
        }

        /// <summary>Reads the worker handling a task by its id.</summary>
        public SubAgentControlResult ReadTask(string taskId, int cursor = 0)
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Read);

            return ReadCore(caller: null, agent: null, cursor: cursor, taskId: taskId ?? "");
        }

        /// <summary><see cref="Read"/> from member <paramref name="caller"/>: only its own sub-agents.</summary>
        internal SubAgentControlResult ReadAs(SubAgentMember caller, string agent = "", int cursor = 0)
        {
            return ReadCore(caller: caller, agent: agent, cursor: cursor, taskId: null);
        }

        internal SubAgentControlResult ReadTaskAs(SubAgentMember caller, string taskId, int cursor) =>
            ReadCore(caller: caller, agent: null, cursor: cursor, taskId: taskId ?? "");

        private SubAgentControlResult ReadCore(SubAgentMember caller, string agent, int cursor, string taskId)
        {
            bool list = taskId == null && string.IsNullOrWhiteSpace(value: agent);
            SubAgentControlResult off = RefuseControlWithoutNesting(caller: caller,
                action: list ? SubAgentControlAction.List : SubAgentControlAction.Read);
            if (off != null) return off;

            if (list)
                return new SubAgentControlResult
                {
                    Ok = true,
                    Action = SubAgentControlAction.List,
                    Members = SnapshotOwnedBy(owner: caller)
                };

            lock (_lock)
            {
                SubAgentControlResult refusal = ResolveTargetLocked(caller: caller, action: SubAgentControlAction.Read,
                    agent: agent, taskId: taskId, member: out SubAgentMember member);
                if (refusal != null) return refusal;

                string output = RenderOutputLocked(member: member, cursor: cursor, skipped: out int skipped);
                return new SubAgentControlResult
                {
                    Ok = true,
                    Action = SubAgentControlAction.Read,
                    Agent = member.Name,
                    TaskId = member.TaskId,
                    State = member.State,
                    Turns = member.Turns,
                    PendingMessages = member.Inbox.Count,
                    Output = output,
                    BlockedBy = member.BlockedBy,
                    Skipped = skipped,
                    Cursor = member.NextSeq
                };
            }
        }

        /// <summary>
        /// Stops member <paramref name="agent"/> now without waiting: its running turn is cancelled, its waiting
        /// messages are dropped and their runs refunded. Returns its last answer. An idle member is left as it is and
        /// its final answer returned. The member keeps its conversation; <see cref="Send"/> continues it.
        /// </summary>
        public SubAgentControlResult Stop(string agent) => Stop(agent: agent, reason: "");

        /// <summary>Stops a sub-agent, optionally closing the task as done by the lead or abandoned.</summary>
        public SubAgentControlResult Stop(string agent, string reason)
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Stop);

            return StopCore(caller: null, agent: agent, reason: reason, taskId: null);
        }

        /// <summary>Stops or explicitly closes a task by its id.</summary>
        public SubAgentControlResult StopTask(string taskId, string reason = "")
        {
            if (_marker.IsInside) return RefuseNested(action: SubAgentControlAction.Stop);

            return StopCore(caller: null, agent: null, reason: reason, taskId: taskId ?? "");
        }

        /// <summary><see cref="Stop"/> from member <paramref name="caller"/>: one of its own sub-agents, with theirs.</summary>
        internal SubAgentControlResult StopAs(SubAgentMember caller, string agent, string reason = "")
        {
            return StopCore(caller: caller, agent: agent, reason: reason, taskId: null);
        }

        internal SubAgentControlResult StopTaskAs(SubAgentMember caller, string taskId, string reason) =>
            StopCore(caller: caller, agent: null, reason: reason, taskId: taskId ?? "");

        private SubAgentControlResult StopCore(SubAgentMember caller, string agent, string reason, string taskId)
        {
            const SubAgentControlAction action = SubAgentControlAction.Stop;
            SubAgentControlResult off = RefuseControlWithoutNesting(caller: caller, action: action);
            if (off != null) return off;

            reason = reason?.Trim() ?? "";
            bool resolved = reason == "done_by_lead" || reason == "abandoned";
            if (reason.Length > 0 && !resolved)
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.InvalidArguments,
                    message: "Use reason done_by_lead or abandoned, or leave it blank to stop without closing.");

            SubAgentControlResult result;
            List<CancellationTokenSource> cancel = new();
            lock (_lock)
            {
                SubAgentControlResult refusal = ResolveTargetLocked(caller: caller, action: action, agent: agent,
                    taskId: taskId, member: out SubAgentMember member);
                if (refusal != null) return refusal;

                SubAgentMemberState was = member.State;
                int steps = 0;
                if (was < SubAgentMemberState.Finished || resolved)
                {
                    steps = member.Steps;
                    StopMemberLocked(member: member, cancel: cancel,
                        reason: caller == null ? "stopped by the lead" : "stopped by " + caller.Name);
                }

                StopDescendantsLocked(ancestor: member, cancel: cancel);

                if (resolved)
                {
                    member.State = reason == "done_by_lead" ? SubAgentMemberState.DoneByLead : SubAgentMemberState.Abandoned;
                    member.TaskOpen = false;
                    member.LastError = "";
                    member.Remaining = "";
                    member.BlockedBy = "";
                    member.News.Clear();
                    if (caller == null) _notices.RemoveAll(match: notice => notice.TaskId == member.TaskId);
                    member.Append(kind: SubAgentTranscriptKind.Stop, text: reason, turn: member.Turns);
                }

                result = new SubAgentControlResult
                {
                    Ok = true,
                    Action = action,
                    Agent = member.Name,
                    TaskId = member.TaskId,
                    WasState = was,
                    State = member.State,
                    Turns = member.Turns,
                    Answer = member.LastAnswer,
                    Steps = steps
                };
            }

            foreach (CancellationTokenSource source in cancel) CancelMemberActivity(source: source);
            if (cancel.Count > 0 || resolved) RaiseChanged();

            return result;
        }

        /// <summary>
        /// The player's Stop: stops every member's turn, drops every waiting message and notice, cancels the lead
        /// turns of the conversation (through <see cref="LeadToken"/>) and every turn waiting for a wake to end.
        /// Members keep their conversations. Returns whether anything was stopped.
        /// </summary>
        public bool StopAll()
        {
            return StopAllCore(reason: "stopped by the player");
        }

        /// <summary>Takes the notices waiting for the lead, oldest first.</summary>
        public IReadOnlyList<SubAgentNotice> TakeNotices()
        {
            List<SubAgentNotice> taken;
            lock (_lock)
            {
                if (_notices.Count == 0 && _stopNotes.Count == 0) return Array.Empty<SubAgentNotice>();

                taken = new List<SubAgentNotice>(collection: _stopNotes);
                taken.AddRange(collection: _notices);
                foreach (SubAgentNotice notice in taken) ModVerification.Include(other: notice.ModVerification);
                _stopNotes.Clear();
                _notices.Clear();
                _wakeHasProgress = false;
            }

            RaiseChanged();
            return taken.AsReadOnly();
        }

        /// <summary>
        /// Counts one tool step of the member whose running turn has <paramref name="traceId"/>:
        /// <paramref name="succeeded"/> null is a step that started (it only re-arms the member's idle deadline);
        /// true or false is a finished step, recorded in its transcript. Returns false for an unknown trace.
        /// </summary>
        public bool TryRecordActivity(string traceId, string toolName = "", bool? succeeded = null)
        {
            if (string.IsNullOrWhiteSpace(value: traceId)) return false;

            string trace = traceId.Trim();
            LlmRequestProgress progress = null;
            bool found = false;
            lock (_lock)
            {
                foreach (SubAgentMember member in _members)
                {
                    if (member.State != SubAgentMemberState.Working ||
                        !string.Equals(a: member.TraceId, b: trace, comparisonType: StringComparison.Ordinal))
                        continue;

                    found = true;
                    progress = member.Progress;
                    if (succeeded.HasValue)
                    {
                        member.Steps++;
                        string tool = string.IsNullOrWhiteSpace(value: toolName) ? "tool" : toolName.Trim();
                        AppendBoundedLocked(member: member, kind: SubAgentTranscriptKind.Tool,
                            text: tool + (succeeded.Value ? " ok" : " failed"), turn: member.Turns);
                    }

                    break;
                }
            }

            if (found)
            {
                progress?.Report();
                if (succeeded.HasValue || !string.IsNullOrWhiteSpace(value: toolName)) RaiseChanged();
            }

            return found;
        }

        /// <summary>The news block a lead turn gets: <see cref="NewsHeading"/> and one line per notice; empty for none.</summary>
        public static string FormatNews(IReadOnlyList<SubAgentNotice> notices)
        {
            if (notices == null || notices.Count == 0) return "";

            StringBuilder text = new();
            text.Append(value: NewsHeading).Append(value: '\n');
            text.Append(value: "Your sub-agents reported since your last turn (this is not the player speaking):");
            foreach (SubAgentNotice notice in notices) text.Append(value: "\n- ").Append(value: notice.Text);

            return text.ToString();
        }

        /// <summary>The user message of a wake turn: the notices and what to do with them.</summary>
        public static string FormatWakeText(IReadOnlyList<SubAgentNotice> notices)
        {
            StringBuilder text = new();
            text.Append(value: WakeHeading);
            if (notices != null)
                foreach (SubAgentNotice notice in notices)
                    text.Append(value: "\n- ").Append(value: notice.Text);

            text.Append(value: '\n').Append(value: WakeInstruction);
            return text.ToString();
        }

        /// <summary>Stops everything and refuses further work.</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
            }

            Options.ParallelLimitChanged -= _gate.CapacityChanged;
            StopAllCore(reason: "stopped: the conversation closed");
            lock (_lock)
            {
                _disposed = true;
            }
        }

        internal Task EnterLeadTurnAsync(CancellationToken cancellationToken)
        {
            LeadWaiter waiter;
            lock (_lock)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled(cancellationToken: cancellationToken);

                if (!_wakeRunning)
                {
                    _leadTurns++;
                    return Task.CompletedTask;
                }

                waiter = new LeadWaiter();
                _leadWaiters.Add(item: waiter);
            }

            if (cancellationToken.CanBeCanceled)
                waiter.Registration = cancellationToken.Register(() =>
                    CancelLeadWaiter(waiter: waiter, cancellationToken: cancellationToken));

            return waiter.Source.Task;
        }

        internal void ExitLeadTurn()
        {
            bool due;
            lock (_lock)
            {
                if (_leadTurns > 0) _leadTurns--;

                due = IsWakeDueLocked();
            }

            if (due) RaiseChanged();
        }

        internal bool TryBeginWake(out IReadOnlyList<SubAgentNotice> notices)
        {
            notices = Array.Empty<SubAgentNotice>();
            lock (_lock)
            {
                if (!IsWakeDueLocked()) return false;

                _wakePending = true;
                _wakes++;
                notices = new List<SubAgentNotice>(collection: _notices).AsReadOnly();
                _notices.Clear();
                _wakeHasProgress = false;
            }

            RaiseChanged();
            return true;
        }

        internal void MarkWakeStarted()
        {
            lock (_lock)
            {
                _wakePending = false;
                _wakeRunning = true;
            }
        }

        internal void CancelWake(IReadOnlyList<SubAgentNotice> notices, bool defer = false)
        {
            lock (_lock)
            {
                _wakePending = false;
                _wakeDeferred |= defer;
                if (_wakes > 0) _wakes--;

                if (notices != null && notices.Count > 0)
                {
                    _notices.InsertRange(index: 0, collection: notices);
                    _wakeHasProgress = true;
                }
            }

            RaiseChanged();
        }

        internal void EndWake()
        {
            List<LeadWaiter> released;
            lock (_lock)
            {
                _wakeRunning = false;
                released = new List<LeadWaiter>(collection: _leadWaiters);
                _leadWaiters.Clear();
                _leadTurns += released.Count;
            }

            foreach (LeadWaiter waiter in released)
            {
                waiter.Registration.Dispose();
                if (!waiter.Source.TrySetResult(result: true)) ExitLeadTurn();
            }

            RaiseChanged();
        }

        private bool StopAllCore(string reason)
        {
            List<CancellationTokenSource> cancel = new();
            List<LeadWaiter> waiters;
            OrchestrationScope scope;
            bool any;
            lock (_lock)
            {
                any = _notices.Count > 0 || _wakePending;
                List<SubAgentNotice> stopped = new();
                foreach (SubAgentMember member in _members)
                    if (member.State < SubAgentMemberState.Finished)
                    {
                        if (member.ParentMember == null)
                            stopped.Add(item: new SubAgentNotice(agent: member.Name, ok: false, taskId: member.TaskId,
                                text: $"task {member.TaskId} ({member.Name}): {reason}. " +
                                      "Done so far: " + member.Journal.Summarize() +
                                      $". Its work is kept. Use {Options.SendToolName} with its task_id to continue."));

                        StopMemberLocked(member: member, reason: reason, cancel: cancel);

                        any = true;
                    }

                _notices.Clear();
                _wakeHasProgress = false;
                _stopNotes.Clear();
                if (!_disposed) _stopNotes.AddRange(collection: stopped);
                _wakePending = false;
                waiters = new List<LeadWaiter>(collection: _leadWaiters);
                _leadWaiters.Clear();
                scope = _leadScope;
                _leadScope = new OrchestrationScope();
            }

            // WHY outside the lock: cancellation callbacks run the unwinding member and lead code inline.
            foreach (CancellationTokenSource source in cancel) CancelMemberActivity(source: source);

            scope.Cancel(reason: OrchestrationStopReason.PlayerStop);
            foreach (LeadWaiter waiter in waiters)
            {
                waiter.Registration.Dispose();
                waiter.Source.TrySetCanceled();
            }

            any |= waiters.Count > 0;
            if (any) RaiseChanged();

            return any;
        }

        private void CancelMemberActivity(CancellationTokenSource source)
        {
            try
            {
                source.Cancel();
            }
            catch (AggregateException ex)
            {
                _log.Warn(message: "[SubAgentTeam] A cancellation callback failed: " + ex.GetBaseException().Message,
                    tag: LogTag.Llm);
            }
        }

        private void StopMemberLocked(SubAgentMember member, string reason, List<CancellationTokenSource> cancel)
        {
            member.State = SubAgentMemberState.Stopped;
            member.Inbox.Clear();
            while (member.Reservations.Count > 0) member.Reservations.Dequeue().Refund();

            // WHY: the messages no turn has taken yet are dropped with the inbox; leaving them in the transcript
            // would hand them to the member as part of its conversation on a later continuation.
            for (int i = member.Transcript.Count - 1; i >= 0; i--)
            {
                SubAgentTranscriptEntry entry = member.Transcript[index: i];
                if (entry.Kind == SubAgentTranscriptKind.Message && entry.Turn > member.Turns)
                    member.Transcript.RemoveAt(index: i);
            }

            member.Append(kind: SubAgentTranscriptKind.Stop, text: reason, turn: member.Turns);
            if (member.Activity != null) cancel.Add(item: member.Activity);
            if (member.TaskJobStop != null) cancel.Add(item: member.TaskJobStop);
            member.Activity = null;
            member.TaskJobStop = null;
        }

        private void StartLoop(SubAgentMember member)
        {
            SynchronizationContext home = _home;
            if (home != null && !ReferenceEquals(objA: SynchronizationContext.Current, objB: home))
            {
                // WHY: a tool body can run with the host context cleared (a MEAI continuation completing inline, see
                // MeaiToolTaskBridge). A run started there awaits with no context, and in a WebGL player such a
                // continuation is queued to a thread pool that does not exist. The context the team was created on
                // (the host's main thread) starts it instead; it then resumes there after every await.
                home.Post(state => { _ = RunLoopAsync(member: (SubAgentMember)state); }, state: member);
                return;
            }

            _ = RunLoopAsync(member: member);
        }

        private async Task RunLoopAsync(SubAgentMember member)
        {
            try
            {
                while (true)
                {
                    TurnClaim claim;
                    lock (_lock)
                    {
                        claim = ClaimTurnLocked(member: member);
                    }

                    if (claim == null)
                    {
                        RaiseChanged();
                        return;
                    }

                    bool admitted = false;
                    try
                    {
                        await _gate.WaitAsync(cancellationToken: claim.Activity);
                        admitted = true;
                    }
                    catch (OperationCanceledException)
                    {
                        admitted = false;
                    }

                    TurnOutcome outcome;
                    if (!admitted)
                        outcome = TurnOutcome.StoppedBeforeStart;
                    else
                        try
                        {
                            outcome = await RunTurnAsync(member: member, claim: claim);
                        }
                        finally
                        {
                            _gate.Release();
                        }

                    if (!Settle(member: member, claim: claim, outcome: outcome)) return;
                }
            }
            catch (Exception ex)
            {
                // WHY: a loop failure must end in a state the lead can see and continue from, never in a member
                // that claims to work forever.
                _log.Warn(message: $"[SubAgentTeam] {member.Name} stopped working: {ex.Message}", tag: LogTag.Llm);
                lock (_lock)
                {
                    member.LoopRunning = false;
                    if (member.State < SubAgentMemberState.Finished)
                    {
                        member.State = SubAgentMemberState.Failed;
                        member.LastError = "The sub-agent stopped unexpectedly: " + ex.Message;
                    }
                }

                RaiseChanged();
            }
        }

        private TurnClaim ClaimTurnLocked(SubAgentMember member)
        {
            CancellationTokenSource activity = member.Activity;
            bool hasInput = member.Inbox.Count > 0 || member.News.Count > 0 ||
                            (member.Turns == 0 && member.PendingTask.Length > 0);
            if (_disposed || activity == null || activity.IsCancellationRequested || !hasInput ||
                member.Reservations.Count == 0)
            {
                member.LoopRunning = false;
                if (member.State < SubAgentMemberState.Finished) member.State = SubAgentMemberState.Stopped;

                return null;
            }

            TurnClaim claim = new()
            {
                Activity = activity.Token,
                Ledger = member.Reservations.Dequeue(),
                ModVerification = member.Parent?.ModVerification,
                Turn = member.Turns + 1
            };
            member.State = SubAgentMemberState.Queued;
            return claim;
        }

        /// <summary>
        /// One turn of a member: one or more steps (each one request through the runner). An incomplete answer or
        /// recoverable interruption continues with what the task's journal recorded. Only a DONE answer closes the
        /// task. A stop, failure or pause keeps the journal for a later turn.
        /// </summary>
        private async Task<TurnOutcome> RunTurnAsync(SubAgentMember member, TurnClaim claim)
        {
            lock (_lock)
            {
                if (claim.Activity.IsCancellationRequested || _disposed || member.Activity == null ||
                    member.Activity.Token != claim.Activity) return TurnOutcome.StoppedBeforeStart;

                claim.Task = member.Turns == 0 ? member.PendingTask : "";
                claim.Messages.AddRange(collection: member.Inbox);
                claim.News.AddRange(collection: member.News);
                member.Inbox.Clear();
                member.News.Clear();
                member.State = SubAgentMemberState.Working;

                // WHY: an answered task is closed; a task interrupted by a stop, a failure or a pause stays open, so
                // the turn that continues it (agent_send) still knows what it did and does not apply it again.
                if (!member.TaskOpen)
                {
                    member.Journal.Clear();
                    member.NotDoneContinues = 0;
                    member.TaskWorld = member.Parent.WorldHistory?.Lifetime;
                    member.TaskJobStop = null;
                }

                // WHY: jobs belong to the task across pauses. Model requests keep their separate turn token.
                member.TaskJobStop ??= new CancellationTokenSource();
                claim.JobStop = member.TaskJobStop.Token;
                member.TaskOpen = true;
                member.Turns = claim.Turn;
                member.WaitingForChildOutcome = false;
                member.Steps = 0;
                member.PendingTask = "";
                member.Step = 0;
                member.AutoContinues = 0;
                member.Continuing = false;
                member.ContinueReason = "";
                member.TurnStartedAt = _clock.NowSeconds;
            }

            string startContext = claim.Turn == 1
                ? member.Parent.WorldHistory?.GetStartContext(actor: member.Parent.ActorContext)
                : null;
            int? tokens = null;
            StepInterruption interruption = null;
            bool askedForOutcome = false;
            string incompleteReport = "";
            bool pendingNoProgress = false;
            while (true)
            {
                StepSettings settings = StepSettings.Read(options: Options, definition: member.Definition);
                AiTaskRequest request;
                lock (_lock)
                {
                    if (claim.Activity.IsCancellationRequested || _disposed) return TurnOutcome.Stopped(tokens: tokens);

                    member.Step++;
                    member.Journal.BeginStep(step: member.Journal.CurrentStep + 1);
                    member.Journal.ReplayAppliedChanges = Options.ReplayAppliedSubAgentChanges;
                    string hint = ComposeHintLocked(member: member, claim: claim, interruption: interruption,
                        startContext: member.Step == 1 ? startContext : null);
                    request = SubAgentRequestFactory.Create(definition: member.Definition, task: hint, context: "",
                        parent: member.Parent, planId: Id,
                        taskId: member.Step == 1 ? member.Name : member.Name + ".step" + member.Step,
                        attempt: claim.Turn, delegateToolName: Options.DelegateToolName,
                        guardedToolNames: _guardedToolNames, memberName: member.Name,
                        toolSet: Options.SubAgentToolSet);
                    request.ConversationId = Id;
                    request.ModVerification = claim.ModVerification;
                    request.AgentMemberPath = member.Path.Split(separator: AgentOwnerId.PathSeparator);
                    request.Progress = new LlmRequestProgress();
                    // WHY the step's own cap and not the definition's (12 by default): the tool loop ends a request at
                    // its cap with a summary answer, which here would end a healthy long task after its first calls.
                    request.MaxToolCallRoundtrips = Math.Max(val1: 0, val2: Options.SubAgentMaxToolRoundtripsPerStep);
                    OfferTeamToolsLocked(member: member, request: request);
                    request.ToolJobStopToken = claim.JobStop;
                    member.State = SubAgentMemberState.Working;
                    member.Continuing = false;
                    member.TraceId = request.TraceId;
                    member.Progress = request.Progress;
                }

                SubAgentWorldHistoryRoutes.Binding binding = request.WorldHistory;
                RaiseChanged();
                lock (_lock)
                {
                    if (_disposed || claim.Activity.IsCancellationRequested) return TurnOutcome.Stopped(tokens: tokens);
                    if (binding?.Retired == true)
                        return TurnOutcome.Paused(reason: RetiredWorldReason(member: member), tokens: tokens);
                    if (interruption != null)
                    {
                        string blocked = ResolveTaskBudgetPauseLocked(member: member, claim: claim,
                            settings: settings, interruption: interruption,
                            noProgress: member.AutoContinues - (pendingNoProgress ? 1 : 0));
                        if (blocked.Length > 0) return TurnOutcome.Paused(reason: blocked, tokens: tokens);
                        if (interruption.Kind == StepStopKind.Incomplete) member.NotDoneContinues++;
                    }
                }
                int progressBefore = member.Journal.ProgressCalls;
                int writesBefore = member.Journal.WriteProgressCalls;
                SubAgentTokenBudget stepBudget = claim.Ledger.BeginStep();
                request.SubAgentTokenBudget = stepBudget;
                StepOutcome step = default;
                try
                {
                    if (stepBudget != null && !_runner.SupportsSubAgentTokenBudget)
                        return TurnOutcome.Paused(reason: SubAgentTokenBudget.Unsupported, tokens: tokens);

                    claim.Activity.ThrowIfCancellationRequested();
                    if (stepBudget == null) claim.Dispatched = true;
                    step = await RunStepAsync(member: member, claim: claim, request: request, settings: settings);
                }
                catch (OperationCanceledException) when (claim.Activity.IsCancellationRequested)
                {
                    return TurnOutcome.Stopped(tokens: tokens);
                }
                finally
                {
                    claim.Ledger.FinishStep(budget: stepBudget, reported: step?.Tokens);
                    claim.Dispatched |= stepBudget?.AttemptedDispatch == true;
                    claim.MissingUsage |= stepBudget?.MissingUsage ?? !step.Tokens.HasValue;
                }
                tokens = AddTokens(total: tokens, add: step.Tokens);
                if (claim.Activity.IsCancellationRequested)
                {
                    member.Journal.InterruptRunning(reason: "the sub-agent was stopped");
                    return TurnOutcome.Stopped(tokens: tokens);
                }
                if (stepBudget?.RefusedDispatch == true && (!step.Answered || !step.Outcome.Done))
                    return TurnOutcome.Paused(reason: stepBudget.RefusalReason + " Done so far: " +
                        member.Journal.Summarize() + ".", tokens: tokens);
                interruption = step.Interruption;
                if (step.Answered)
                {
                    if (binding?.Retired == true)
                    {
                        LogRetiredReply(member: member);
                        lock (_lock) return TurnOutcome.Paused(reason: RetiredWorldReason(member: member), tokens: tokens);
                    }
                    SubAgentOutcome answer = step.Outcome;
                    if (answer.Done)
                        return TurnOutcome.Answered(content: answer.Report, tokens: tokens, worldHistory: binding);

                    bool clarify = !answer.Explicit && !askedForOutcome;
                    askedForOutcome |= clarify;
                    int maxChars = Math.Min(val1: member.Definition.MaxResultChars,
                        val2: Math.Max(val1: 200, val2: Options.MaxContinuationChars / 2));
                    string remaining = SubAgentDelegator.Clip(text: answer.Remaining, maxChars: maxChars, truncated: out _);
                    string blocker = SubAgentDelegator.Clip(text: answer.BlockedBy, maxChars: maxChars, truncated: out _);
                    string report = SubAgentDelegator.Clip(text: answer.Report, maxChars: maxChars, truncated: out _);
                    incompleteReport = report;
                    lock (_lock)
                    {
                        member.Remaining = remaining;
                        member.LastError = "not finished: " + remaining;
                    }

                    if (blocker.Length > 0)
                        return TurnOutcome.Paused(reason: "Blocked (" + blocker + "): " + remaining,
                            tokens: tokens, blockedBy: blocker, report: report);

                    interruption = new StepInterruption(kind: StepStopKind.Incomplete, recoverable: true,
                        reason: "Remaining work: " + remaining +
                                (report.Length == 0 ? "" : "\nProgress reported: " + report) +
                                (clarify ? "\n" + request.FinishTask.Clarification : ""),
                        shortReason: "an incomplete reply");
                }

                member.Journal.InterruptRunning(reason: interruption.Reason);
                if (!interruption.Recoverable)
                    return TurnOutcome.Failed(error: DescribeUnrecoverable(member: member, interruption: interruption),
                        tokens: tokens);

                // WHY progress resets the count: only steps in a row that finished no tool call are counted, so a
                // healthy task that is cut or checkpointed many times never runs out of continuations.
                bool incompleteReply = interruption.Kind == StepStopKind.Incomplete;
                bool progressed = incompleteReply
                    ? member.Journal.WriteProgressCalls > writesBefore
                    : member.Journal.ProgressCalls > progressBefore;
                pendingNoProgress = !progressed;
                string pause;
                lock (_lock)
                {
                    if (progressed) member.AutoContinues = 0;

                    pause = ResolveTaskBudgetPauseLocked(member: member, claim: claim,
                        settings: settings, interruption: interruption, noProgress: member.AutoContinues);
                    if (pause.Length == 0)
                    {
                        if (incompleteReply && Options.MaxParallelSubAgents == 1 &&
                            _members.Exists(match: child => child.ParentMember == member &&
                                child.State < SubAgentMemberState.Finished))
                        {
                            member.WaitingForChildOutcome = true;
                            return TurnOutcome.Paused(reason: "stopped without finishing: " + member.Remaining +
                                "; waiting for its sub-agent", tokens: tokens);
                        }
                        if (!progressed) member.AutoContinues++;
                        member.Continuing = true;
                        member.ContinueReason = interruption.ShortReason;
                        member.Append(kind: SubAgentTranscriptKind.Resume,
                            text: "continuing after " + interruption.ShortReason +
                                  (progressed
                                      ? ""
                                      : " (" + member.AutoContinues + "/" + member.MaxAutoContinues +
                                        " without progress)") + ": " + interruption.Reason, turn: claim.Turn);
                    }
                }

                if (pause.Length > 0)
                    return TurnOutcome.Paused(reason: pause + ". Done so far: " + member.Journal.Summarize() + ".",
                        tokens: tokens, report: incompleteReport);

                RaiseChanged();
                // WHY the provider's Retry-After as well: continuing sooner would only meet the same refusal.
                double wait = interruption.Kind == StepStopKind.ProviderFailure
                    ? Math.Max(val1: settings.ContinueDelaySeconds, val2: interruption.RetryAfterSeconds)
                    : 0d;
                if (wait > 0d)
                    try
                    {
                        await _asyncMarshaler.DelayAsync(
                            milliseconds: SubAgentStepWatchdog.ToMilliseconds(seconds: wait),
                            cancellationToken: claim.Activity);
                    }
                    catch (Exception) when (claim.Activity.IsCancellationRequested)
                    {
                        return TurnOutcome.Stopped(tokens: tokens);
                    }
                    catch (Exception)
                    {
                        // WHY: a faulted host delay is not a reason to stop a task that may go on; it goes on now.
                    }
            }
        }

        private async Task<StepOutcome> RunStepAsync(SubAgentMember member, TurnClaim claim, AiTaskRequest request,
            StepSettings settings)
        {
            StepControl control = new(journal: member.Journal);
            CancellationTokenSource run =
                CancellationTokenSource.CreateLinkedTokenSource(token1: claim.Activity, token2: control.Token);
            LlmRequestProgress progress = request.Progress;
            TaskCompletionSource<bool> retired = new();
            using CancellationTokenRegistration stopped = claim.Activity.Register(() =>
            {
                try
                {
                    run.Cancel();
                }
                finally
                {
                    retired.TrySetResult(result: true);
                }
            });
            StepJournal stepJournal = new(journal: member.Journal);
            double lastUsefulCall = _clock.NowSeconds;
            int usefulCalls = member.Journal.ProgressCalls;
            Action<bool> onJournal = finished =>
            {
                progress.Report();
                if (!finished) return;

                int nowUseful = member.Journal.ProgressCalls;
                if (nowUseful != usefulCalls)
                {
                    usefulCalls = nowUseful;
                    lastUsefulCall = _clock.NowSeconds;
                }
                else if (settings.StallSeconds > 0 && _clock.NowSeconds - lastUsefulCall >= settings.StallSeconds)
                {
                    control.Cut(kind: StepStopKind.Stalled);
                    retired.TrySetResult(result: true);
                }

                control.CutIfPausePending();
            };
            member.Journal.Activity += onJournal;
            SubAgentStepWatchdog watchdog = new(marshaler: _asyncMarshaler, clock: _clock,
                stallSeconds: settings.StallSeconds, budgetSeconds: settings.StepBudgetSeconds, progress: progress,
                onStall: () =>
                {
                    HintStallUnderParallelism(member: member, stallSeconds: settings.StallSeconds);
                    control.Cut(kind: StepStopKind.Stalled);
                    retired.TrySetResult(result: true);
                },
                onBudget: control.RequestPause);
            _marker.Enter();
            // WHY both marks: the journal sees every tool call of this step's request, and no running call of the
            // flow that started this loop (a lead's tool body) leaks into the step.
            using IDisposable journalScope = ToolCallJournalScope.Enter(journal: stepJournal);
            using IDisposable noCall = ToolCallJournalScope.EnterCall(call: null);
            using IDisposable ownerScope = AgentOwnerContext.Enter(owner: OwnerOf(member: member));
            LlmCompletionResult result = null;
            Exception failure = null;
            try
            {
                Task<LlmCompletionResult> operation = _runner.RunTaskResultAsync(task: request, cancellationToken: run.Token);
                if (await Task.WhenAny(operation, retired.Task) == operation)
                    result = await operation;
                else
                    _ = ObserveRetiredStepAsync(operation: operation);
            }
            catch (OperationCanceledException)
            {
                result = null;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                stepJournal.Retire();
                watchdog.Dispose();
                member.Journal.Activity -= onJournal;
                run.Dispose();
            }

            int? tokens = OrchestrationBudgetLedger.ReportedStepTokens(result: result);
            if (request.FinishTask.HasSubmission || result?.Ok == true)
                return StepOutcome.Answer(outcome: request.FinishTask.ReadOutcome(
                    content: result?.FinalAssistantContent ?? result?.Content), tokens: tokens);

            return new StepOutcome
            {
                Tokens = tokens,
                Interruption = Classify(control: control, settings: settings, result: result, failure: failure)
            };
        }

        private static async Task ObserveRetiredStepAsync(Task operation)
        {
            try
            {
                await operation;
            }
            catch (Exception)
            {
                // WHY: a retired adapter may fault after its replacement has started.
            }
        }

        private static StepInterruption Classify(StepControl control, StepSettings settings, LlmCompletionResult result,
            Exception failure)
        {
            switch (control.Kind)
            {
                case StepStopKind.Stalled:
                    return new StepInterruption(kind: StepStopKind.Stalled, recoverable: true,
                        reason: "its request showed no progress for " + FormatSeconds(seconds: settings.StallSeconds),
                        shortReason: "a timeout");
                case StepStopKind.BudgetPause:
                    return new StepInterruption(kind: StepStopKind.BudgetPause, recoverable: true,
                        reason: "it reached its step budget of " + FormatSeconds(seconds: settings.StepBudgetSeconds),
                        shortReason: "a checkpoint");
            }

            if (failure != null)
            {
                LlmErrorCode code = failure is LlmClientException typed ? typed.ErrorCode : LlmErrorCode.None;
                string text = failure.GetBaseException().Message;
                return IsTransient(code: code)
                    ? ProviderFailure(code: code, text: code + ": " + text,
                        retryAfterSeconds: (failure as LlmClientException)?.RetryAfterSeconds)
                    : new StepInterruption(kind: StepStopKind.Failure, recoverable: false,
                        reason: "its run failed: " + text, shortReason: "an error");
            }

            if (result == null)
                // WHY recoverable: neither the player nor the team cancelled, so a request timeout inside the
                // pipeline (a decorator's deadline surfaces as a cancellation) ended the step.
                return ProviderFailure(code: LlmErrorCode.Timeout, text: "its request was cancelled by a timeout");

            return IsTransient(code: result.ErrorCode)
                ? ProviderFailure(code: result.ErrorCode, text: DescribeFailure(result: result),
                    retryAfterSeconds: result.RetryAfterSeconds)
                : new StepInterruption(kind: StepStopKind.Failure, recoverable: false,
                    reason: "its run failed: " + DescribeFailure(result: result), shortReason: "an error");
        }

        private static StepInterruption ProviderFailure(LlmErrorCode code, string text, int? retryAfterSeconds = null)
        {
            return new StepInterruption(kind: StepStopKind.ProviderFailure, recoverable: true,
                reason: "its request failed after its retries (" + text + ")",
                shortReason: code == LlmErrorCode.Timeout ? "a timeout" : "a provider error",
                retryAfterSeconds: retryAfterSeconds.HasValue && retryAfterSeconds.Value > 0 ? retryAfterSeconds.Value : 0d);
        }

        /// <summary>
        /// Failures worth another step: the same transient set the retry decorator retries before a stream commits.
        /// After a commit (a tool already ran) the decorator cannot retry, which is exactly where a new step that
        /// knows what ran is the safe retry.
        /// </summary>
        internal static bool IsTransient(LlmErrorCode code)
        {
            return code == LlmErrorCode.ProviderError ||
                   code == LlmErrorCode.BackendUnavailable ||
                   code == LlmErrorCode.RateLimited ||
                   code == LlmErrorCode.Timeout ||
                   code == LlmErrorCode.EmptyResponse;
        }

        private string ResolveTaskBudgetPauseLocked(SubAgentMember member, TurnClaim claim,
            StepSettings settings, StepInterruption interruption, int noProgress)
        {
            double elapsed = _clock.NowSeconds - member.TurnStartedAt;
            int maxAutoContinues = Math.Max(val1: 0, val2: Options.MaxSubAgentAutoContinues);
            int maxNotDone = Math.Max(val1: 0, val2: Options.MaxNotDoneContinuations);
            member.MaxAutoContinues = maxAutoContinues;
            string reason;
            if (_disposed)
                reason = "the conversation closed";
            else if (member.Parent.WorldHistory?.Retired == true)
                return RetiredWorldReason(member: member);
            else if (maxAutoContinues == 0)
                reason = "automatic continuation is off";
            else if (interruption.Kind == StepStopKind.Incomplete && member.NotDoneContinues >= maxNotDone)
                reason = "it reached the automatic incomplete-reply cap (MaxNotDoneContinuations " + maxNotDone + ")";
            else if (noProgress >= maxAutoContinues)
                reason = "it made no progress in " + (noProgress + 1) +
                         " steps in a row (MaxSubAgentAutoContinues " + maxAutoContinues + ")";
            else if (settings.TaskBudgetSeconds > 0d && elapsed >= settings.TaskBudgetSeconds)
                reason = "it reached its task time budget of " + FormatSeconds(seconds: settings.TaskBudgetSeconds);
            else if (claim.Ledger.IsTokenBudgetExhausted)
                reason = "the sub-agent token budget of this player message is spent";
            else
                return "";

            string incomplete = member.Remaining.Length > 0
                ? "stopped without finishing: " + member.Remaining + "; "
                : "";
            if (incomplete.Length == 0 &&
                (maxAutoContinues == 0 || noProgress >= maxAutoContinues))
                incomplete = interruption.Reason + "; ";

            return incomplete + reason;
        }

        private static string RetiredWorldReason(SubAgentMember member)
        {
            if (member.Remaining.Length == 0) member.Remaining = member.Label;
            return "stopped without finishing: " + member.Remaining + "; the world was retired";
        }

        private void LogRetiredReply(SubAgentMember member) =>
            _log.Warn(message: $"[SubAgentTeam] Discarded {member.Name}'s reply from a retired world.", tag: LogTag.Llm);

        private static string DescribeUnrecoverable(SubAgentMember member, StepInterruption interruption)
        {
            return interruption.Reason + ". Done before it stopped: " + member.Journal.Summarize() +
                   ". Not done: the rest of the task; send it a message to continue from there.";
        }

        private static int? AddTokens(int? total, int? add)
        {
            if (!add.HasValue) return total;

            return (int)Math.Min(val1: int.MaxValue, val2: (long)(total ?? 0) + add.Value);
        }

        internal static string FormatSeconds(double seconds)
        {
            return seconds.ToString(format: "0.#", provider: System.Globalization.CultureInfo.InvariantCulture) + " s";
        }

        private bool Settle(SubAgentMember member, TurnClaim claim, TurnOutcome outcome)
        {
            SubAgentNotice notice = null;
            SubAgentMember wakeParent = null;
            bool again;
            lock (_lock)
            {
                if (outcome.Ran && claim.Dispatched)
                    claim.Ledger.RecordCompletion(missingUsage: claim.MissingUsage);
                else
                    claim.Ledger.Refund();

                bool stopped = outcome.WasStopped || claim.Activity.IsCancellationRequested;
                if (outcome.Ok && outcome.WorldHistory?.Retired == true)
                {
                    LogRetiredReply(member: member);
                    outcome = TurnOutcome.Paused(reason: RetiredWorldReason(member: member), tokens: outcome.Tokens);
                }
                member.Continuing = false;
                if (!stopped)
                {
                    member.BlockedBy = outcome.BlockedBy;
                    if (member.BlockedBy.Length > 0)
                        while (member.Reservations.Count > 0) member.Reservations.Dequeue().Refund();
                }
                if (outcome.Ok && !stopped && member.State != SubAgentMemberState.DoneByLead &&
                    member.State != SubAgentMemberState.Abandoned)
                {
                    member.LastAnswer = SubAgentDelegator.Clip(text: outcome.Content,
                        maxChars: member.Definition.MaxResultChars,
                        truncated: out _);
                    member.LastError = "";
                    member.Remaining = "";
                    member.TaskOpen = false;
                    member.Append(kind: SubAgentTranscriptKind.Answer, text: member.LastAnswer, turn: claim.Turn);
                }
                else if (!stopped)
                {
                    member.LastError = outcome.Error;
                    member.Append(
                        kind: outcome.IsPaused ? SubAgentTranscriptKind.Pause : SubAgentTranscriptKind.Failure,
                        text: outcome.Error, turn: claim.Turn);
                }

                if (_disposed)
                {
                    member.LoopRunning = false;
                    again = false;
                }
                else if (stopped)
                {
                    // WHY: a message sent after the stop resumed the member while this cancelled turn unwound.
                    again = member.State == SubAgentMemberState.Queued && member.Inbox.Count > 0 &&
                            member.Activity != null && !member.Activity.IsCancellationRequested;
                    if (!again)
                    {
                        member.LoopRunning = false;
                        if (member.State < SubAgentMemberState.Finished) member.State = SubAgentMemberState.Stopped;
                    }
                }
                else if (member.BlockedBy.Length == 0 && (member.Inbox.Count > 0 ||
                         (member.News.Count > 0 && TryReserveNewsTurnLocked(member: member))))
                {
                    member.State = SubAgentMemberState.Queued;
                    again = true;
                }
                else
                {
                    member.State = outcome.Ok
                        ? SubAgentMemberState.Finished
                        : outcome.IsPaused
                            ? SubAgentMemberState.Paused
                            : SubAgentMemberState.Failed;
                    member.LoopRunning = false;
                    string task = $"task {member.TaskId} ({member.Name})";
                    string reportText = outcome.Ok
                        ? task + ": finished: " + member.LastAnswer
                        : task + ": not finished: " + member.LastError;
                    if (!outcome.Ok)
                    {
                        if (outcome.Content.Length > 0) reportText += " Progress: " + outcome.Content;
                        reportText += outcome.BlockedBy.Length > 0
                            ? " Explain this blocker and the exact next action or missing requirement to the player. " +
                              "Continue only after it is resolved."
                            : " Continue with " + Options.SendToolName + " and task_id " + member.TaskId +
                              ", or finish it and record done_by_lead with " + Options.StopToolName + ".";
                    }
                    notice = new SubAgentNotice(agent: member.Name, ok: outcome.Ok, text: reportText,
                        modVerification: claim.ModVerification, taskId: member.TaskId);
                    if (member.ParentMember == null)
                    {
                        _notices.Add(item: notice);
                        string report = Audit.AuditHash.Compute(input: member.Definition.Id + "\n" +
                            claim.Task + "\n" + string.Join(separator: "\n", values: claim.Messages) + "\n" +
                            (outcome.Ok ? outcome.Content : outcome.Error));
                        if (_wakeReports.Add(item: report) || member.Journal.HasAppliedChanges) _wakeHasProgress = true;
                    }
                    else
                    {
                        // WHY: a child reports to the sub-agent that started it, which reports upward in turn.
                        wakeParent = DeliverNewsLocked(parent: member.ParentMember, text: notice.Text);
                        notice = null;
                    }

                    again = false;
                }
            }

            RaiseChanged();
            if (notice != null) RaiseNoticeQueued(notice: notice);

            if (wakeParent != null) StartLoop(member: wakeParent);

            return again;
        }

        /// <summary>
        /// Queues a child's report for <paramref name="parent"/>: an idle parent takes a turn for it when the budget
        /// window still allows one (returned, so the caller starts its loop outside the lock); a working parent gets
        /// it in a team-tool result or in the turn after its current one; a stopped parent drops it.
        /// </summary>
        private SubAgentMember DeliverNewsLocked(SubAgentMember parent, string text)
        {
            if (_disposed || !_members.Contains(item: parent) || parent.State == SubAgentMemberState.Stopped ||
                parent.State == SubAgentMemberState.DoneByLead || parent.State == SubAgentMemberState.Abandoned)
                return null;

            bool idle = parent.State >= SubAgentMemberState.Finished;
            parent.News.Add(item: text);
            parent.Append(kind: SubAgentTranscriptKind.News, text: text, turn: parent.Turns + 1);
            if (!idle || CheckActiveBudgetLocked(parent: parent.ParentMember, action: SubAgentControlAction.Send) != null ||
                !TryReserveNewsTurnLocked(member: parent)) return null;

            parent.State = SubAgentMemberState.Queued;
            parent.LastError = "";
            if (parent.Activity == null || parent.Activity.IsCancellationRequested)
                parent.Activity = new CancellationTokenSource();

            if (parent.LoopRunning) return null;

            parent.LoopRunning = true;
            return parent;
        }

        /// <summary>A run for the turn that reads waiting news: one already reserved, or a new one from the window.</summary>
        private bool TryReserveNewsTurnLocked(SubAgentMember member)
        {
            if (member.BlockedBy.Length > 0) return false;
            if (member.Reservations.Count > 0) return true;

            bool incomplete = member.Remaining.Length > 0;
            if (member.Parent.WorldHistory?.Retired == true ||
                (incomplete && member.NotDoneContinues >= Math.Max(val1: 0, val2: Options.MaxNotDoneContinuations)) ||
                (member.WaitingForChildOutcome && Options.MaxSubAgentAutoContinues <= 0))
                return false;
            if (_ledger.TryReserveCall() != SubAgentErrorCode.None) return false;

            if (incomplete) member.NotDoneContinues++;
            member.Reservations.Enqueue(item: _ledger);
            return true;
        }

        /// <summary>
        /// The user message of one step. A fresh task gets its task (or its conversation and the new messages); a step
        /// that continues an interrupted task also gets why it continues and the task's journal, so it carries on
        /// instead of starting over and knows which changes are already in the world.
        /// </summary>
        private string ComposeHintLocked(SubAgentMember member, TurnClaim claim, StepInterruption interruption,
            string startContext)
        {
            string turnText = SubAgentRequestFactory.AppendStartContext(
                hint: ComposeTurnTextLocked(member: member, claim: claim), startContext: startContext);
            string journal = member.Journal.IsEmpty
                ? ""
                : member.Journal.DescribeForContinuation(
                    maxChars: Math.Max(val1: 200, val2: Options.MaxContinuationChars / 2));
            if (interruption == null && journal.Length == 0 && member.Remaining.Length == 0) return turnText;

            // WHY the turn text comes first: it is the user message the interrupted step was sent, so a
            // continued step starts with the same bytes and the provider's prompt cache also covers the task,
            // not only the system prompt and tools in front of it. The note about the interruption follows.
            StringBuilder text = new();
            text.Append(value: turnText).Append(value: "\n\n");
            text.Append(value: interruption == null
                ? "Your last turn on this job was interrupted before it finished. Nothing it finished is lost."
                : "You are continuing this job in a new step. Nothing you finished is lost. " +
                  (interruption.Kind == StepStopKind.Incomplete
                      ? interruption.Reason
                      : "The previous step stopped because " + interruption.Reason + "."));
            if (interruption?.Kind != StepStopKind.Incomplete && member.Remaining.Length > 0)
                text.Append(value: "\nLast reported remaining work: ").Append(value: member.Remaining);
            if (journal.Length > 0)
                text.Append(value: "\n\nWhat the earlier steps of this job did (oldest first):\n").Append(value: journal);

            text.Append(value: "\n\nNext step: carry on with the first part of the job that is not done yet. Do not " +
                               "redo anything listed as done; a change that is already in the world is not applied " +
                               "again. Submit the task outcome when you stop.");
            return text.ToString();
        }

        private string ComposeTurnTextLocked(SubAgentMember member, TurnClaim claim)
        {
            StringBuilder text = new();
            if (claim.Turn == 1)
            {
                text.Append(value: claim.Task);
                if (claim.Messages.Count > 0)
                {
                    text.Append(value: text.Length > 0 ? "\n\n" : "").Append(value: "More from the lead:");
                    foreach (string message in claim.Messages) text.Append(value: "\n- ").Append(value: message);
                }

                AppendNews(text: text, news: claim.News);
                return text.ToString();
            }

            List<string> lines = new();
            foreach (SubAgentTranscriptEntry entry in member.Transcript)
            {
                if (entry.Turn >= claim.Turn || entry.Kind == SubAgentTranscriptKind.Tool ||
                    entry.Kind == SubAgentTranscriptKind.Resume) continue;

                lines.Add(item: RenderConversationLine(entry: entry));
            }

            text.Append(value: "You are continuing a job. Your conversation with the lead so far:\n");
            text.Append(value: BoundConversation(lines: lines,
                maxChars: Math.Max(val1: 200, val2: Options.MaxContinuationChars)));
            if (claim.Messages.Count > 0)
            {
                text.Append(value: "\n\nNew message from the lead:");
                foreach (string message in claim.Messages) text.Append(value: '\n').Append(value: message);
            }

            AppendNews(text: text, news: claim.News);
            return text.ToString();
        }

        private static void AppendNews(StringBuilder text, List<string> news)
        {
            if (news == null || news.Count == 0) return;

            text.Append(value: "\n\nYour sub-agents reported (this is not the lead speaking):");
            foreach (string line in news) text.Append(value: "\n- ").Append(value: line);

            text.Append(value: "\nUse their results and finish your job, then answer with a short report.");
        }

        private static string RenderConversationLine(SubAgentTranscriptEntry entry)
        {
            switch (entry.Kind)
            {
                case SubAgentTranscriptKind.Task:
                    return "[lead, task] " + entry.Text;
                case SubAgentTranscriptKind.Message:
                    return "[lead] " + entry.Text;
                case SubAgentTranscriptKind.Answer:
                    return "[you] " + entry.Text;
                case SubAgentTranscriptKind.Failure:
                    return "[your turn failed] " + entry.Text;
                case SubAgentTranscriptKind.Pause:
                    return "[your turn paused] " + entry.Text;
                case SubAgentTranscriptKind.News:
                    return "[your sub-agent reported] " + entry.Text;
                default:
                    return "[" + entry.Text + "]";
            }
        }

        /// <summary>
        /// Keeps the first line (the task) and as many of the newest lines as fit in <paramref name="maxChars"/>,
        /// with a marker where older lines were left out.
        /// </summary>
        internal static string BoundConversation(List<string> lines, int maxChars)
        {
            if (lines.Count == 0) return "";

            string first = SubAgentDelegator.Clip(text: lines[index: 0], maxChars: maxChars / 2, truncated: out _);
            int budget = maxChars - first.Length;
            List<string> newest = new();
            int dropped = 0;
            for (int i = lines.Count - 1; i >= 1; i--)
                if (lines[index: i].Length + 1 <= budget)
                {
                    newest.Insert(index: 0, item: lines[index: i]);
                    budget -= lines[index: i].Length + 1;
                }
                else
                {
                    dropped = i;
                    break;
                }

            StringBuilder text = new(value: first);
            if (dropped > 0)
                text.Append(value: "\n[... ").Append(value: dropped).Append(value: " earlier lines left out ...]");

            foreach (string line in newest) text.Append(value: '\n').Append(value: line);

            return text.ToString();
        }

        private string RenderOutputLocked(SubAgentMember member, int cursor, out int skipped)
        {
            skipped = 0;
            int budget = Math.Max(val1: 100, val2: Options.MaxReadChars);
            List<string> lines = new();
            for (int i = member.Transcript.Count - 1; i >= 0; i--)
            {
                SubAgentTranscriptEntry entry = member.Transcript[index: i];
                if (entry.Seq <= cursor) break;

                if (!entry.IsMemberOutput) continue;

                string line = RenderOutputLine(entry: entry);
                if (skipped == 0 && line.Length + 1 <= budget)
                {
                    lines.Insert(index: 0, item: line);
                    budget -= line.Length + 1;
                }
                else if (skipped == 0 && lines.Count == 0)
                {
                    // WHY the tail: the end of an answer usually says what was done; the reader asked for the newest.
                    string tail = line.Substring(startIndex: line.Length - budget);
                    lines.Insert(index: 0,
                        item: "..." + tail.Substring(startIndex: Math.Min(val1: 3, val2: tail.Length)));
                    skipped += line.Length - budget;
                    budget = 0;
                }
                else
                {
                    skipped += line.Length;
                }
            }

            return string.Join(separator: "\n", values: lines);
        }

        private static string RenderOutputLine(SubAgentTranscriptEntry entry)
        {
            switch (entry.Kind)
            {
                case SubAgentTranscriptKind.Answer:
                    return "[answer] " + entry.Text;
                case SubAgentTranscriptKind.Failure:
                    return "[failed] " + entry.Text;
                case SubAgentTranscriptKind.Pause:
                    return "[paused] " + entry.Text;
                case SubAgentTranscriptKind.Tool:
                    return "[tool] " + entry.Text;
                default:
                    return "[" + entry.Text + "]";
            }
        }

        private void AppendBoundedLocked(SubAgentMember member, SubAgentTranscriptKind kind, string text, int turn)
        {
            member.Append(kind: kind, text: text, turn: turn);
            if (member.Transcript.Count <= MaxTranscriptEntries) return;

            for (int i = 0; i < member.Transcript.Count; i++)
                if (member.Transcript[index: i].Kind == SubAgentTranscriptKind.Tool)
                {
                    member.Transcript.RemoveAt(index: i);
                    return;
                }

            member.Transcript.RemoveAt(index: Math.Min(val1: 1, val2: member.Transcript.Count - 1));
        }

        private void TrimFinishedHistoryLocked()
        {
            for (int i = 0; i < _members.Count && _members.Count >= TeamCap; i++)
            {
                SubAgentMember candidate = _members[index: i];
                if (!candidate.LoopRunning && !candidate.TaskOpen && candidate.State >= SubAgentMemberState.Finished &&
                    !HasChildrenLocked(member: candidate))
                    _members.RemoveAt(index: i--);
            }
        }

        private string NextNameLocked(string subAgentId)
        {
            _counters.TryGetValue(key: subAgentId, value: out int count);
            count++;
            _counters[key: subAgentId] = count;
            return subAgentId + "-" + count;
        }

        private string NextTaskIdLocked() =>
            "t" + (++_nextTaskNumber).ToString(provider: CultureInfo.InvariantCulture);

        /// <summary>The owner id of <paramref name="member"/>: this conversation and its path in the tree.</summary>
        internal AgentOwnerId OwnerOf(SubAgentMember member)
        {
            return new AgentOwnerId(conversationKey: Id, memberPath: member?.Path ?? "");
        }

        /// <summary>Takes the reports of <paramref name="caller"/>'s sub-agents that wait for it (its team-tool results carry them).</summary>
        internal IReadOnlyList<string> TakeNewsFor(SubAgentMember caller)
        {
            if (caller == null)
            {
                IReadOnlyList<SubAgentNotice> notices = TakeNotices();
                List<string> lead = new(capacity: notices.Count);
                foreach (SubAgentNotice notice in notices) lead.Add(item: notice.Text);

                return lead;
            }

            lock (_lock)
            {
                if (caller.News.Count == 0) return Array.Empty<string>();

                List<string> news = new(collection: caller.News);
                caller.News.Clear();
                return news;
            }
        }

        /// <summary>
        /// The Team controls and the position line of one step. With <see cref="SubAgentToolSet.SameAsLead"/> the step
        /// always carries the controls (the lead's tool list, so the request shares the lead's cached start) and the gate
        /// lets them run, refusing themselves past the depth or a quota; with <see cref="SubAgentToolSet.Reduced"/> they
        /// come only while the member may start sub-agents. Either way the tail says where the member stands.
        /// </summary>
        private void OfferTeamToolsLocked(SubAgentMember member, AiTaskRequest request)
        {
            bool canNest = member.Depth < Options.EffectiveMaxSubAgentDepth;
            bool sameAsLead = Options.SubAgentToolSet == SubAgentToolSet.SameAsLead;
            if (!canNest && !sameAsLead)
            {
                AppendTailLocked(request: request, block: PositionLineLocked(member: member));
                return;
            }

            member.Tools ??= new ILlmTool[]
            {
                new AgentStartTool(team: this, registry: _registry, name: Options.StartToolName, caller: member),
                new AgentSendTool(team: this, name: Options.SendToolName, caller: member),
                new AgentReadTool(team: this, name: Options.ReadToolName, caller: member),
                new AgentStopTool(team: this, name: Options.StopToolName, caller: member)
            };
            SubAgentRequestFactory.CarryTools(request: request, tools: member.Tools);
            List<string> teamNames = new(capacity: member.Tools.Count);
            foreach (ILlmTool tool in member.Tools) teamNames.Add(item: tool.Name);

            if (sameAsLead)
            {
                request.ToolCallGate = request.ToolCallGate is SubAgentToolCallGate gate
                    ? gate.Allowing(names: teamNames)
                    : new SubAgentToolCallGate(subAgentId: member.Definition.Id, callable: teamNames);
            }
            else
            {
                List<string> allowed = new(collection: request.AllowedToolNames ?? Array.Empty<string>());
                foreach (string name in teamNames)
                    if (!allowed.Contains(item: name) && (member.Parent.AllowedToolNames == null ||
                        Array.IndexOf(array: member.Parent.AllowedToolNames, value: name) >= 0))
                        allowed.Add(item: name);

                request.AllowedToolNames = allowed.ToArray();
                if (request.ToolCallGate is SubAgentToolCallGate gate)
                    request.ToolCallGate = gate.Allowing(names: allowed);
            }

            if (!canNest)
            {
                AppendTailLocked(request: request, block: PositionLineLocked(member: member));
                return;
            }

            string rules = "## Your sub-agents\nA part of your job that is big on its own you may hand to a sub-agent " +
                           "of your own with " + Options.StartToolName + ", with every fact it needs; it sees nothing " +
                           "of your job. You are told when it reports. Finish your own part meanwhile, then report " +
                           "the whole job. " + (PerParentCap > 0 ? "At most " + PerParentCap + " at a time; " : "") +
                           Options.SendToolName + ", " + Options.ReadToolName + " and " + Options.StopToolName +
                           " work on the ones you started.";
            AppendTailLocked(request: request, block: rules + "\n" + PositionLineLocked(member: member));
        }

        private static void AppendTailLocked(AiTaskRequest request, string block)
        {
            string existing = request.RequestSystemInstructions?.Trim() ?? "";
            request.RequestSystemInstructions = existing.Length == 0 ? block : existing + "\n\n" + block;
        }

        /// <summary>
        /// One line of the step's tail: the member's depth and what it may still start, so it spends no calls on
        /// refusals (about 25 tokens).
        /// </summary>
        private string PositionLineLocked(SubAgentMember member)
        {
            int max = Options.EffectiveMaxSubAgentDepth;
            if (member.Depth >= max)
                return max <= 1
                    ? $"Your position: depth {member.Depth} of {max}; sub-agents of your own are off here, so do the " +
                      "whole task yourself."
                    : $"Your position: depth {member.Depth} of {max}, the deepest level; do the whole task yourself.";

            int mine = CountWorkingChildrenLocked(parent: member);
            string yours = PerParentCap > 0 ? $"{mine} of {PerParentCap} of yours" : $"{mine} of yours";
            return $"Your position: depth {member.Depth} of {max}; you may start sub-agents: {yours} working, " +
                   $"{CountWorkingLocked()} of {TeamCap} in the session.";
        }

        /// <summary>The optional per-parent cap (<see cref="OrchestratorModeOptions.MaxSubAgentsPerSubAgent"/>); 0 is none.</summary>
        private int PerParentCap => Options.MaxSubAgentsPerSubAgent < 0 ? 0 : Options.MaxSubAgentsPerSubAgent;

        /// <summary>The session-wide cap on working sub-agents (<see cref="OrchestratorModeOptions.MaxTeamMembers"/>).</summary>
        private int TeamCap => Math.Max(val1: 1, val2: Options.MaxTeamMembers);

        /// <summary>
        /// Once per team, when a step stalls while other sub-agents work: names the settings that cap parallel requests.
        /// WHY here: an endpoint that answers one request at a time queues the others, and a queued request shows no
        /// progress, so the stall cut is where a host learns that its endpoint needs a cap (there is none by default).
        /// </summary>
        private void HintStallUnderParallelism(SubAgentMember member, double stallSeconds)
        {
            int working = CountWorking();
            if (working < 2 || Interlocked.Exchange(location1: ref _stallHintLogged, value: 1) != 0) return;

            _log.Warn(message: $"[SubAgentTeam] {member.Name}: its request showed no progress for " +
                               $"{FormatSeconds(seconds: stallSeconds)} while {working} sub-agents were working. An " +
                               "endpoint that answers one request at a time (a one-slot local server) queues the " +
                               "others: cap parallel requests (OrchestratorModeOptions.MaxParallelSubAgents, or " +
                               "AiOrchestrationQueueOptions.MaxConcurrent / the settings' 'Concurrent orchestrator " +
                               "runs') or raise SubAgentStallTimeoutSeconds.", tag: LogTag.Llm);
        }

        /// <summary>Sub-agents of this session still at work (queued or working), at every depth.</summary>
        public int CountWorking()
        {
            lock (_lock)
            {
                return CountWorkingLocked();
            }
        }

        private int CountWorkingLocked()
        {
            int working = 0;
            foreach (SubAgentMember member in _members)
                if (member.State < SubAgentMemberState.Finished)
                    working++;

            return working;
        }

        private int CountWorkingChildrenLocked(SubAgentMember parent)
        {
            int children = 0;
            foreach (SubAgentMember member in _members)
                if (ReferenceEquals(objA: member.ParentMember, objB: parent) &&
                    member.State < SubAgentMemberState.Finished)
                    children++;

            return children;
        }

        /// <summary>
        /// The refusal of agent_send, agent_read and agent_stop from a sub-agent that may not have sub-agents of its own.
        /// </summary>
        private SubAgentControlResult RefuseControlWithoutNesting(SubAgentMember caller, SubAgentControlAction action)
        {
            if (caller == null) return null;

            int max = Options.EffectiveMaxSubAgentDepth;
            if (caller.Depth < max) return null;

            return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.NestedDelegation,
                message: max <= 1
                    ? $"Nesting is off here (depth {caller.Depth} of {max}): you have no sub-agents; do this part " +
                      "yourself with your own tools."
                    : $"You are at depth {caller.Depth} of {max}, the deepest level: you have no sub-agents; do this " +
                      "part yourself with your own tools.");
        }

        private SubAgentControlResult CheckNestingLocked(SubAgentMember caller, SubAgentControlAction action)
        {
            int max = Options.EffectiveMaxSubAgentDepth;
            if (caller.Depth >= max)
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.NestedDelegation,
                    message: max <= 1
                        ? $"Nesting is off here (depth {caller.Depth} of {max}): do this part yourself with your own " +
                          "tools."
                        : $"You are at depth {caller.Depth} of {max}, the deepest level: do this part yourself with " +
                          "your own tools.");

            return null;
        }

        private SubAgentControlResult CheckActiveBudgetLocked(SubAgentMember parent, SubAgentControlAction action)
        {
            int working = CountWorkingLocked();
            if (working >= TeamCap)
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.AgentLimitReached,
                    message: $"{working} of {TeamCap} sub-agents are working in this session: wait " +
                             $"for one with {Options.ReadToolName} or do it yourself.");

            int limit = PerParentCap;
            if (parent == null || limit == 0) return null;

            int children = CountWorkingChildrenLocked(parent: parent);
            return children >= limit
                ? SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.AgentLimitReached,
                    message: $"{children} of {limit} of your sub-agents are working: wait for one with " +
                             $"{Options.ReadToolName} or do it yourself.")
                : null;
        }

        private bool HasChildrenLocked(SubAgentMember member)
        {
            foreach (SubAgentMember other in _members)
                if (ReferenceEquals(objA: other.ParentMember, objB: member))
                    return true;

            return false;
        }

        /// <summary>Stops every working descendant of <paramref name="ancestor"/>; their cancellations go to <paramref name="cancel"/>.</summary>
        private void StopDescendantsLocked(SubAgentMember ancestor, List<CancellationTokenSource> cancel)
        {
            foreach (SubAgentMember member in _members)
            {
                if (member.State >= SubAgentMemberState.Finished || !member.IsDescendantOf(ancestor: ancestor)) continue;

                StopMemberLocked(member: member, reason: "stopped with " + ancestor.Name, cancel: cancel);
            }
        }

        /// <summary>The members <paramref name="owner"/> started (the chat agent's own when it is null).</summary>
        private IReadOnlyList<SubAgentMemberSnapshot> SnapshotOwnedBy(SubAgentMember owner)
        {
            lock (_lock)
            {
                double now = _clock.NowSeconds;
                List<SubAgentMemberSnapshot> members = new();
                foreach (SubAgentMember member in _members)
                    if (ReferenceEquals(objA: member.ParentMember, objB: owner))
                        members.Add(item: new SubAgentMemberSnapshot(member: member, nowSeconds: now));

                return members.Count == 0 ? Array.Empty<SubAgentMemberSnapshot>() : members.AsReadOnly();
            }
        }

        private SubAgentControlResult ResolveTargetLocked(SubAgentMember caller, SubAgentControlAction action,
            string agent, string taskId, out SubAgentMember member)
        {
            if (taskId == null)
            {
                member = FindOwnedLocked(agent: agent, owner: caller);
                return member == null ? RefuseUnknownLocked(action: action, agent: agent, owner: caller) : null;
            }

            member = null;
            string key = taskId.Trim();
            if (key.Length == 0)
                return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.InvalidArguments,
                    message: "'task_id' is required. Use the id from the start tool or hand-off news.");

            foreach (SubAgentMember candidate in _members)
                if (ReferenceEquals(objA: candidate.ParentMember, objB: caller) && candidate.TaskId == key)
                {
                    member = candidate;
                    return null;
                }

            return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.UnknownTask,
                message: $"No current task with id '{key}' belongs to you.", taskId: key);
        }

        private static bool IsClosedTask(SubAgentMember member) => member.State is
            SubAgentMemberState.Finished or SubAgentMemberState.DoneByLead or SubAgentMemberState.Abandoned;

        /// <summary>A member <paramref name="owner"/> started, by name or, when only one has it, by type.</summary>
        private SubAgentMember FindOwnedLocked(string agent, SubAgentMember owner)
        {
            string name = agent?.Trim() ?? "";
            if (name.Length == 0) return null;

            SubAgentMember byType = null;
            int ofType = 0;
            foreach (SubAgentMember member in _members)
            {
                if (!ReferenceEquals(objA: member.ParentMember, objB: owner)) continue;

                if (string.Equals(a: member.Name, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return member;

                if (string.Equals(a: member.Definition.Id, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    byType = member;
                    ofType++;
                }
            }

            return ofType == 1 ? byType : null;
        }

        private SubAgentMember FindLocked(string agent)
        {
            string name = agent?.Trim() ?? "";
            if (name.Length == 0) return null;

            SubAgentMember byType = null;
            int ofType = 0;
            foreach (SubAgentMember member in _members)
            {
                if (string.Equals(a: member.Name, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return member;

                if (string.Equals(a: member.Definition.Id, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    byType = member;
                    ofType++;
                }
            }

            // WHY: a small model often writes the type ("builder") for the only member of that type.
            return ofType == 1 ? byType : null;
        }

        private SubAgentControlResult RefuseUnknownLocked(SubAgentControlAction action, string agent,
            SubAgentMember owner)
        {
            List<string> names = new(capacity: _members.Count);
            foreach (SubAgentMember member in _members)
                if (ReferenceEquals(objA: member.ParentMember, objB: owner))
                    names.Add(item: member.Name);

            string known = names.Count == 0
                ? " You have no sub-agents; start one with " + Options.StartToolName + "."
                : " Your sub-agents: " + string.Join(separator: ", ", values: names) + ".";
            string requested = agent?.Trim() ?? "";
            return SubAgentControlResult.Refused(action: action,
                code: requested.Length == 0 ? SubAgentErrorCode.InvalidArguments : SubAgentErrorCode.UnknownAgent,
                message: (requested.Length == 0 ? "'agent' is required." : $"No sub-agent is called '{requested}'.") +
                         known,
                agent: requested);
        }

        private static SubAgentControlResult RefuseNested(SubAgentControlAction action)
        {
            return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.NestedDelegation,
                message: "A sub-agent cannot control sub-agents: finish your task yourself with the tools you have.");
        }

        private static SubAgentControlResult RefuseClosed(SubAgentControlAction action)
        {
            return SubAgentControlResult.Refused(action: action, code: SubAgentErrorCode.PlanNotActive,
                message: "This conversation is closed; no sub-agent can start in it.");
        }

        private string DescribeBudgetLocked(SubAgentErrorCode budget)
        {
            OrchestrationBudgetSnapshot spent = _ledger.Snapshot();
            return budget == SubAgentErrorCode.TokenBudgetExhausted
                ? $"The sub-agent token budget of this player message is spent ({spent.TokensUsed} of " +
                  $"{spent.MaxTotalTokens}). Tell the player what is done; their next message opens a new budget."
                : $"{spent.CallsStarted} of {spent.MaxSubAgentCalls} sub-agent runs of this player message are " +
                  "used. Tell the player what is done; their next message opens a new budget.";
        }

        private string DescribeTypes()
        {
            IReadOnlyList<SubAgentDefinition> definitions = _registry.Definitions;
            if (definitions.Count == 0) return "none are registered";

            List<string> ids = new(capacity: definitions.Count);
            foreach (SubAgentDefinition definition in definitions) ids.Add(item: definition.Id);

            return string.Join(separator: ", ", values: ids);
        }

        private bool IsWakeDueLocked()
        {
            return !_disposed && _wakeHasProgress && _notices.Count > 0 &&
                   _leadTurns == 0 && !_wakePending && !_wakeRunning && !_wakeDeferred &&
                   (Options.MaxWakeTurnsPerInstruction < 0 || _wakes < Options.MaxWakeTurnsPerInstruction);
        }

        private SubAgentParentContext DefaultParent()
        {
            AgentSessionMember caller = AgentToolCallerScope.HistoryCaller;
            return new SubAgentParentContext(leadRoleId: "", leadTraceId: "team." + Id)
            {
                WorldHistory = caller?.WorldHistory ?? AdmitWorldHistory(actor: caller?.ActorContext)
            };
        }

        private void CancelLeadWaiter(LeadWaiter waiter, CancellationToken cancellationToken)
        {
            bool removed;
            lock (_lock)
            {
                removed = _leadWaiters.Remove(item: waiter);
            }

            if (removed) waiter.Source.TrySetCanceled(cancellationToken: cancellationToken);
        }

        private void RaiseChanged()
        {
            Action handlers = Changed;
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action)handler)();
                }
                catch (Exception ex)
                {
                    // WHY: an observer runs inside a member's bookkeeping; its exception must not wedge the loop.
                    _log.Warn(message: $"[SubAgentTeam] status observer failed: {ex.Message}", tag: LogTag.Llm);
                }
        }

        private void RaiseNoticeQueued(SubAgentNotice notice)
        {
            Action<SubAgentNotice> handlers = NoticeQueued;
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action<SubAgentNotice>)handler)(obj: notice);
                }
                catch (Exception ex)
                {
                    _log.Warn(message: $"[SubAgentTeam] notice observer failed: {ex.Message}", tag: LogTag.Llm);
                }
        }

        private static string DescribeFailure(LlmCompletionResult result)
        {
            if (result == null) return "no result was returned.";

            string error = string.IsNullOrWhiteSpace(value: result.Error) ? "no error text" : result.Error.Trim();
            return result.ErrorCode == LlmErrorCode.None ? error : result.ErrorCode + ": " + error;
        }

        private sealed class StepJournal : IToolCallJournal, IToolCallStepLifetime
        {
            private SubAgentTaskJournal _journal;

            public StepJournal(SubAgentTaskJournal journal)
            {
                _journal = journal;
            }

            public IToolCallJournal ActiveJournal => Volatile.Read(location: ref _journal);

            public bool IsRetired => ActiveJournal == null;

            public void Retire() => Interlocked.Exchange(location1: ref _journal, value: null);

            public bool TryReplay(ToolCallJournalCall call, out string resultText)
            {
                resultText = "";
                return Volatile.Read(location: ref _journal)?.TryReplay(call: call, resultText: out resultText) == true;
            }

            public void CallStarted(ToolCallJournalCall call) =>
                Volatile.Read(location: ref _journal)?.CallStarted(call: call);

            public void CallFinished(ToolCallJournalCall call, string resultText, bool succeeded) =>
                Volatile.Read(location: ref _journal)?.CallFinished(call: call, resultText: resultText, succeeded: succeeded);

            public void CallInterrupted(ToolCallJournalCall call, string reason) =>
                Volatile.Read(location: ref _journal)?.CallInterrupted(call: call, reason: reason);

            public void SideEffectStarted(ToolCallJournalCall call, string source) =>
                Volatile.Read(location: ref _journal)?.SideEffectStarted(call: call, source: source);

            public void SideEffectFinished(ToolCallJournalCall call, string source, bool completed) =>
                Volatile.Read(location: ref _journal)?.SideEffectFinished(call: call, source: source, completed: completed);
        }

        private sealed class TurnClaim
        {
            public CancellationToken Activity;
            public CancellationToken JobStop;
            public OrchestrationBudgetLedger Ledger;
            public LeadModVerification ModVerification;
            public bool Dispatched;
            public bool MissingUsage;
            public int Turn;
            public string Task = "";
            public List<string> Messages = new();
            public List<string> News = new();
        }

        private sealed class TurnOutcome
        {
            public static readonly TurnOutcome StoppedBeforeStart = new() { WasStopped = true };

            public bool Ran;
            public bool Ok;
            public bool WasStopped;
            public bool IsPaused;
            public string BlockedBy = "";
            public string Content = "";
            public string Error = "";
            public int? Tokens;
            public SubAgentWorldHistoryRoutes.Binding WorldHistory;

            public static TurnOutcome Answered(string content, int? tokens, SubAgentWorldHistoryRoutes.Binding worldHistory)
            {
                return new TurnOutcome { Ran = true, Ok = true, Content = content ?? "", Tokens = tokens,
                    WorldHistory = worldHistory };
            }

            public static TurnOutcome Stopped(int? tokens)
            {
                return new TurnOutcome { Ran = true, WasStopped = true, Tokens = tokens };
            }

            public static TurnOutcome Failed(string error, int? tokens)
            {
                return new TurnOutcome { Ran = true, Error = error ?? "", Tokens = tokens };
            }

            public static TurnOutcome Paused(string reason, int? tokens, string blockedBy = "", string report = "")
            {
                return new TurnOutcome { Ran = true, IsPaused = true, Error = reason ?? "", Tokens = tokens,
                    BlockedBy = blockedBy, Content = report };
            }
        }

        private enum StepStopKind
        {
            None = 0,
            Stalled = 1,
            BudgetPause = 2,
            ProviderFailure = 3,
            Failure = 4,
            Incomplete = 5
        }

        /// <summary>Why a step ended without an answer, and whether the task may continue in a new step.</summary>
        private sealed class StepInterruption
        {
            public StepInterruption(StepStopKind kind, bool recoverable, string reason, string shortReason,
                double retryAfterSeconds = 0d)
            {
                Kind = kind;
                Recoverable = recoverable;
                Reason = reason ?? "";
                ShortReason = shortReason ?? "";
                RetryAfterSeconds = retryAfterSeconds;
            }

            /// <summary>The provider's Retry-After of a failed step; the continuation waits at least this long.</summary>
            public double RetryAfterSeconds { get; }

            public StepStopKind Kind { get; }

            public bool Recoverable { get; }

            /// <summary>For the model and the lead: <c>its request showed no progress for 180 s</c>.</summary>
            public string Reason { get; }

            /// <summary>For the player's status line: <c>a timeout</c>.</summary>
            public string ShortReason { get; }
        }

        private sealed class StepOutcome
        {
            public bool Answered;
            public SubAgentOutcome Outcome;
            public int? Tokens;
            public StepInterruption Interruption;

            public static StepOutcome Answer(SubAgentOutcome outcome, int? tokens)
            {
                return new StepOutcome { Answered = true, Outcome = outcome, Tokens = tokens };
            }
        }

        /// <summary>The limits of one step, read from the options when it starts (a change applies from the next step).</summary>
        private sealed class StepSettings
        {
            public double StallSeconds;
            public double StepBudgetSeconds;
            public double TaskBudgetSeconds;
            public double ContinueDelaySeconds;

            public static StepSettings Read(OrchestratorModeOptions options, SubAgentDefinition definition)
            {
                float step = options.SubAgentStepTimeBudgetSeconds;
                return new StepSettings
                {
                    StallSeconds = NonNegative(value: options.SubAgentStallTimeoutSeconds),
                    StepBudgetSeconds = float.IsNaN(f: step) || step < 0f
                        ? 0d
                        : step > 0f
                            ? step
                            : definition.Deadline.TotalSeconds,
                    TaskBudgetSeconds = NonNegative(value: options.SubAgentTaskTimeBudgetSeconds),
                    ContinueDelaySeconds = NonNegative(value: options.SubAgentAutoContinueDelaySeconds)
                };
            }

            private static double NonNegative(float value)
            {
                return float.IsNaN(f: value) || value < 0f ? 0d : value;
            }
        }

        /// <summary>
        /// How one step is cut: at once (a stall) or at its next safe point (its budget). The safe point is the moment
        /// a tool call finishes while no other call of the step runs, so every call the step started has a known end
        /// and the next step starts from a journal with nothing in flight. Thread-safe.
        /// </summary>
        private sealed class StepControl
        {
            private readonly CancellationTokenSource _cut = new();
            private readonly SubAgentTaskJournal _journal;
            private int _kind;
            private int _pausePending;

            public StepControl(SubAgentTaskJournal journal)
            {
                _journal = journal;
                Token = _cut.Token;
            }

            public CancellationToken Token { get; }

            public StepStopKind Kind => (StepStopKind)Volatile.Read(location: ref _kind);

            public void Cut(StepStopKind kind)
            {
                if (Interlocked.CompareExchange(location1: ref _kind, value: (int)kind, comparand: 0) != 0) return;

                try
                {
                    _cut.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (AggregateException)
                {
                    // WHY: a cancellation callback of the request threw; the step is cut either way.
                }
            }

            /// <summary>The step budget ran out: cut at the next safe point.</summary>
            public void RequestPause()
            {
                Volatile.Write(location: ref _pausePending, value: 1);
            }

            public void CutIfPausePending()
            {
                if (Volatile.Read(location: ref _pausePending) == 1 && !_journal.HasRunningCall)
                    Cut(kind: StepStopKind.BudgetPause);
            }
        }

        private sealed class LeadWaiter
        {
            public readonly TaskCompletionSource<bool> Source = new(creationOptions: TaskCreationOptions.None);
            public CancellationTokenRegistration Registration;
        }
    }
}
