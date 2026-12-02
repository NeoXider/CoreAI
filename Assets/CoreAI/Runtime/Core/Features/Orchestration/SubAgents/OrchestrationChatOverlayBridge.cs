using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using CoreAI.ChatOverlay;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// Shows orchestrator mode in the in-world chat overlay, for every conversation, so the player sees what each
    /// sub-agent is doing whichever chat started it.
    /// <para>
    /// Plan style: the status line carries the plan line of the turn the overlay waits for ("builder: walls 2/5", or
    /// "waiting: ..." while the instruction is queued), and the feed gets one line whenever a sub-agent starts or
    /// finishes a task and when a plan ends.
    /// </para>
    /// <para>
    /// Team style: each task has a row that tracks its current state; the status line shows the busy
    /// sub-agents (<see cref="TeamLine"/>) while the agent's own turn thinks and, between turns, through the
    /// tracker's background detail. When a sub-agent's completion waits and the overlay is free, the bridge runs the
    /// wake turn as an overlay host turn (<see cref="ChatOverlayHostTurnRequest"/>), so the agent's answer streams into
    /// the chat, the status line follows it and <c>/stop</c> stops it.
    /// </para>
    /// <para>
    /// Call <see cref="Tick"/> on the overlay's thread (the Unity host calls it every frame); it only reads
    /// thread-safe snapshots, so changes on other threads show up on the next tick. It also registers the
    /// <c>/orchestrator</c> command that switches the mode on and off and <c>/agents</c>, which lists the sub-agents.
    /// </para>
    /// </summary>
    public sealed class OrchestrationChatOverlayBridge : IDisposable
    {
        /// <summary>Name of the chat command that switches the mode.</summary>
        public const string CommandName = "orchestrator";

        /// <summary>Name of the chat command that lists the sub-agents and their states.</summary>
        public const string AgentsCommandName = "agents";

        /// <summary>Plans remembered for narration; older ones are forgotten.</summary>
        public const int MaxRememberedPlans = 32;

        private const int MaxStatusPreviewChars = 96;
        private readonly OrchestratorChatDriver _driver;
        private readonly AgentStatusTracker _status;
        private readonly Func<string> _activeTraceId;
        private readonly IChatOverlayMessages _messages;
        private readonly IChatOverlayTaskStatus _taskRows;
        private readonly Func<ChatOverlayHostTurnRequest, bool> _startHostTurn;
        private readonly Func<bool> _isTurnActive;
        private readonly Dictionary<string, PlanView> _plans = new(comparer: StringComparer.Ordinal);
        private readonly List<string> _planOrder = new();
        private readonly ConditionalWeakTable<OrchestratorSession, SessionView> _views = new();
        private readonly List<string> _teamLines = new();
        private IReadOnlyList<OrchestratorSession> _teamLineSessions;
        private readonly HashSet<string> _overlayConversations = new(comparer: StringComparer.Ordinal);
        private IDisposable _command;
        private IDisposable _agentsCommand;
        private long _nextTeamRow;

        /// <summary>Creates the bridge; any of the overlay parts may be null (that part is skipped).</summary>
        /// <param name="driver">The chat driver of orchestrator mode.</param>
        /// <param name="status">The overlay's status tracker (<c>ChatOverlayController.Status</c>).</param>
        /// <param name="activeTraceId">The trace of the overlay's running turn (<c>ChatOverlayController.ActiveTraceId</c>).</param>
        /// <param name="messages">The overlay feed.</param>
        public OrchestrationChatOverlayBridge(
            OrchestratorChatDriver driver,
            AgentStatusTracker status,
            Func<string> activeTraceId,
            IChatOverlayMessages messages)
            : this(driver: driver, status: status, activeTraceId: activeTraceId, messages: messages,
                startHostTurn: null, isTurnActive: null)
        {
        }

        /// <summary>Creates the bridge with the overlay's host-turn entry, so it can run wake turns (Team style).</summary>
        /// <param name="driver">The chat driver of orchestrator mode.</param>
        /// <param name="status">The overlay's status tracker (<c>ChatOverlayController.Status</c>).</param>
        /// <param name="activeTraceId">The trace of the overlay's running turn (<c>ChatOverlayController.ActiveTraceId</c>).</param>
        /// <param name="messages">The overlay feed.</param>
        /// <param name="startHostTurn">Starts a host turn (<c>ChatOverlayController.TryStartHostTurn</c>); null runs no wake.</param>
        /// <param name="isTurnActive">Whether the overlay runs a turn (<c>ChatOverlayController.IsTurnActive</c>).</param>
        public OrchestrationChatOverlayBridge(
            OrchestratorChatDriver driver,
            AgentStatusTracker status,
            Func<string> activeTraceId,
            IChatOverlayMessages messages,
            Func<ChatOverlayHostTurnRequest, bool> startHostTurn,
            Func<bool> isTurnActive)
        {
            _driver = driver ?? throw new ArgumentNullException(paramName: nameof(driver));
            _status = status;
            _activeTraceId = activeTraceId;
            _messages = messages;
            _taskRows = messages as IChatOverlayTaskStatus;
            _startHostTurn = startHostTurn;
            _isTurnActive = isTurnActive;
        }

        /// <summary>
        /// The busy Team-style sub-agents of every conversation as one line (<c>agent-1 working (2 steps);
        /// agent-2 started</c>), as of the last <see cref="Tick"/>; empty when none is busy.
        /// </summary>
        public string TeamLine { get; private set; } = "";

        /// <summary>
        /// Updates the status line, posts the feed lines for what changed since the last tick and, when a
        /// sub-agent's completion waits and the overlay is free, starts the wake turn.
        /// </summary>
        public void Tick()
        {
            IReadOnlyList<OrchestratorSession> sessions = _driver.Sessions.Sessions;
            UpdateTeamLine(sessions: sessions);
            UpdateStatusLine();
            if (_messages != null)
                for (int i = 0; i < sessions.Count; i++)
                    TickTranscript(session: sessions[index: i]);
            TryRunWake();
        }

        /// <summary>Posts only this conversation's transcript changes, without running wake turns.</summary>
        public void TickTranscript(OrchestratorSession session)
        {
            if (_messages == null || session == null) return;

            SessionView view = GetView(session: session);
            long revision = session.Revision;
            if (view.TranscriptRevision == revision) return;

            ReadPlan(session: session, view: view);
            RefreshTeam(session: session, view: view);
            Narrate(session: session, status: view.PlanStatus);
            NarrateTeam(view: view);
            view.TranscriptRevision = revision;
        }

        /// <summary>
        /// Registers <c>/orchestrator [on|off|status]</c> (alias <c>/lead</c>) and <c>/agents</c> (alias
        /// <c>/subagents</c>); disposing the bridge removes them.
        /// </summary>
        public void RegisterCommand(IChatCommandRegistry registry)
        {
            if (registry == null || _command != null) return;

            _command = registry.Register(command: new ChatCommand(name: CommandName,
                description: "Switch orchestrator mode: the agent hands big jobs to sub-agents.",
                handler: HandleCommandContext, usage: "[on|off|status]", "lead"));
            _agentsCommand = registry.Register(command: new ChatCommand(name: AgentsCommandName,
                description: "List the sub-agents and what each is doing; 'stop' stops them all, 'stop <name>' one.",
                context => HandleAgentsCommand(argument: context == null ? "" : context.Invocation.ArgumentText),
                usage: "[stop [name]]", "subagents"));
        }

        /// <summary>The reply of the command for <paramref name="argument"/> (also used by other chat surfaces).</summary>
        public ChatCommandResult HandleCommand(string argument)
        {
            string value = argument?.Trim().ToLowerInvariant() ?? "";
            switch (value)
            {
                case "on":
                    _driver.IsActive = true;
                    return ChatCommandResult.Handled(reply: _driver.Style == OrchestrationStyle.Team
                        ? "Orchestrator mode is on: the agent hands big jobs to sub-agents and keeps talking."
                        : "Orchestrator mode is on: a lead agent plans and delegates.");
                case "off":
                    _driver.IsActive = false;
                    return ChatCommandResult.Handled(reply: "Orchestrator mode is off: one agent answers.");
                case "":
                case "status":
                    return ChatCommandResult.Handled(reply: DescribeState());
                default:
                    return ChatCommandResult.Failed(reply: "Use /" + CommandName + " on, off or status.");
            }
        }

        /// <summary>
        /// The reply of <c>/agents</c>: without an argument every sub-agent of every conversation and its state;
        /// <c>stop</c> stops all of them (as Stop does, also between turns, when the chat's own Stop finds no turn);
        /// <c>stop name</c> stops one and shows its last answer.
        /// </summary>
        public ChatCommandResult HandleAgentsCommand(string argument = "")
        {
            string value = argument?.Trim() ?? "";
            if (value.Length == 0)
            {
                List<SubAgentMemberSnapshot> all = new();
                foreach (OrchestratorSession session in _driver.Sessions.Sessions)
                    all.AddRange(collection: session.Team.Snapshot());

                return ChatCommandResult.Handled(reply: OrchestrationStatusText.FormatTeamList(team: all));
            }

            string[] words = value.Split(separator: new[] { ' ' }, count: 2,
                options: StringSplitOptions.RemoveEmptyEntries);
            if (!string.Equals(a: words[0], b: "stop", comparisonType: StringComparison.OrdinalIgnoreCase))
                return ChatCommandResult.Failed(reply: "Use /" + AgentsCommandName + ", /" + AgentsCommandName +
                                                       " stop or /" + AgentsCommandName + " stop <name>.");

            if (words.Length == 1)
            {
                bool stopped = false;
                foreach (OrchestratorSession session in _driver.Sessions.Sessions) stopped |= session.Team.StopAll();

                return ChatCommandResult.Handled(reply: stopped
                    ? "Stopped every sub-agent."
                    : "No sub-agent is working.");
            }

            foreach (OrchestratorSession session in _driver.Sessions.Sessions)
            {
                SubAgentControlResult result = session.Team.Stop(agent: words[1]);
                if (result.Ok)
                {
                    string answer = OrchestrationPlan.ClipLine(text: result.Answer,
                        maxChars: OrchestrationPlan.MaxSummaryChars);
                    return ChatCommandResult.Handled(reply: result.Agent + " " +
                                                            (result.WasState < SubAgentMemberState.Finished
                                                                ? "stopped."
                                                                : "was not working.") +
                                                            (answer.Length > 0 ? " Last answer: " + answer : ""));
                }
            }

            return ChatCommandResult.Failed(reply: "No sub-agent is called '" + words[1].Trim() + "'.");
        }

        /// <summary>Removes the commands and clears the background status the bridge set.</summary>
        public void Dispose()
        {
            _command?.Dispose();
            _command = null;
            _agentsCommand?.Dispose();
            _agentsCommand = null;
            _teamLineSessions = null;
            _status?.SetBackgroundDetail(detail: "");
        }

        private ChatCommandResult HandleCommandContext(ChatCommandContext context)
        {
            return HandleCommand(argument: context == null ? "" : context.Invocation.ArgumentText);
        }

        private string DescribeState()
        {
            string mode = _driver.IsActive ? "on" : "off";
            foreach (OrchestratorSession session in _driver.Sessions.Sessions)
            {
                OrchestrationStatus current = session.Current;
                if (current.Plan != null && current.Plan.State == OrchestrationPlanState.Running)
                    return "Orchestrator mode is " + mode + ". Running: " +
                           OrchestrationStatusText.FormatLine(status: current) +
                           NextSuffix(status: current);
            }

            if (_driver.Style == OrchestrationStyle.Team)
            {
                ChatCommandResult agents = HandleAgentsCommand();
                return "Orchestrator mode is " + mode + ". Sub-agents:\n" + agents.Reply;
            }

            return "Orchestrator mode is " + mode + ". No plan is running.";
        }

        private static string NextSuffix(OrchestrationStatus status)
        {
            string next = OrchestrationStatusText.FormatNextLine(status: status);
            return next.Length == 0 ? "" : "; " + next;
        }

        private SessionView GetView(OrchestratorSession session) =>
            _views.GetValue(key: session, createValueCallback: static _ => new SessionView());

        private static void ReadPlan(OrchestratorSession session, SessionView view)
        {
            if (view.PlanStatus?.Revision == session.Revision) return;

            view.PlanStatus = session.Current;
            view.PlanLine = OrchestrationStatusText.FormatLine(status: view.PlanStatus);
            view.WaitingPlanLine = ("waiting: " + view.PlanLine).Trim();
        }

        private static void RefreshTeam(OrchestratorSession session, SessionView view)
        {
            long revision = session.Revision;
            if (view.TeamRevision == revision && session.Team.StatusClockSeconds < view.NextElapsedChange) return;

            view.Team = session.Team.Snapshot();
            view.TeamRevision = revision;
            view.NextElapsedChange = NextElapsedChange(now: session.Team.StatusClockSeconds, team: view.Team);
            string line = OrchestrationStatusText.FormatTeamLine(team: view.Team);
            if (line != view.TeamLine)
            {
                view.TeamLine = line;
                view.TeamLineChanged = true;
            }
        }

        private static double NextElapsedChange(double now, IReadOnlyList<SubAgentMemberSnapshot> team)
        {
            // WHY: elapsed time advances independently of a session revision.
            double earliest = double.PositiveInfinity;
            for (int i = 0; i < team.Count; i++)
            {
                SubAgentMemberSnapshot member = team[index: i];
                if (member.State != SubAgentMemberState.Working || member.IsContinuing) continue;

                double elapsed = member.Elapsed.TotalSeconds;
                double minimum = OrchestrationStatusText.MinShownElapsed.TotalSeconds;
                double next = elapsed < minimum ? minimum
                    : elapsed < 3600d ? Math.Floor(d: elapsed) + 1d
                    : (Math.Floor(d: elapsed / 60d) + 1d) * 60d;
                earliest = Math.Min(val1: earliest, val2: now + next - elapsed);
            }

            return earliest;
        }

        private void UpdateTeamLine(IReadOnlyList<OrchestratorSession> sessions)
        {
            bool changed = !ReferenceEquals(objA: sessions, objB: _teamLineSessions);
            for (int i = 0; i < sessions.Count; i++)
            {
                OrchestratorSession session = sessions[index: i];
                SessionView view = GetView(session: session);
                RefreshTeam(session: session, view: view);
                changed |= view.TeamLineChanged;
                view.TeamLineChanged = false;
            }

            if (changed)
            {
                _teamLineSessions = sessions;
                _teamLines.Clear();
                for (int i = 0; i < sessions.Count; i++)
                {
                    string line = GetView(session: sessions[index: i]).TeamLine;
                    if (line.Length > 0) _teamLines.Add(item: line);
                }

                TeamLine = string.Join(separator: "; ", values: _teamLines);
            }

            _status?.SetBackgroundDetail(detail: TeamLine);
        }

        private void UpdateStatusLine()
        {
            if (_status == null) return;

            string trace = _activeTraceId?.Invoke() ?? "";
            if (_driver.TryGetPlanSessionForLeadTrace(leadTraceId: trace, session: out OrchestratorSession planSession,
                    waiting: out bool waiting))
            {
                SessionView view = GetView(session: planSession);
                ReadPlan(session: planSession, view: view);
                _status.SetDetail(detail: waiting ? view.WaitingPlanLine : view.PlanLine);
                return;
            }

            if (_driver.TryGetTeamSessionForLeadTrace(leadTraceId: trace, session: out OrchestratorSession session,
                    isWake: out _))
            {
                _overlayConversations.Add(item: session.ConversationId);
                // WHY only while thinking: the agent's own tool calls ("running execute_lua") are its truth; the
                // sub-agents' line fills the time the agent shows nothing else.
                SessionView view = GetView(session: session);
                RefreshTeam(session: session, view: view);
                _status.SetDetail(detail: _status.Kind == AgentStatusKind.Thinking ? view.TeamLine : "");
                return;
            }

            _status.SetDetail(detail: "");
        }

        private void TryRunWake()
        {
            if (_startHostTurn == null || _isTurnActive == null || _isTurnActive()) return;

            foreach (string conversation in _overlayConversations)
            {
                if (!_driver.TryTakeWake(conversationKey: conversation, wake: out LeadWake wake)) continue;

                ChatOverlayHostTurnRequest request = new()
                {
                    Text = wake.Text,
                    RoleId = wake.RoleId,
                    TraceId = wake.TraceId,
                    IsSubAgentWake = true,
                    ShowAnswer = true
                };
                bool started;
                try
                {
                    started = _startHostTurn(arg: request);
                }
                catch (Exception)
                {
                    started = false;
                }

                if (!started) _driver.ReturnWake(wake: wake);

                return;
            }
        }

        private void Narrate(OrchestratorSession session, OrchestrationStatus status)
        {
            OrchestrationPlanSnapshot plan = status.Plan;
            if (plan == null) return;

            PlanView view = Remember(planId: plan.PlanId);

            foreach (PlanTaskSnapshot task in plan.Tasks)
            {
                bool known = view.States.TryGetValue(key: task.Id,
                    value: out (PlanTaskState State, string Title, string Summary, string Result, string Speaker) seen);

                string speaker = Speaker(task: task);
                if (known && seen.State == task.State && (_taskRows == null ||
                    (seen.Title == task.Title && seen.Summary == task.ResultSummary &&
                     seen.Result == task.ResultDetail && seen.Speaker == speaker))) continue;

                string line = _taskRows != null && task.State == PlanTaskState.Waiting
                    ? "waiting: " + task.Title
                    : DescribeTask(task: task, known: _taskRows == null && known);
                string details = _taskRows == null ? line : DescribeTaskDetails(task: task, line: line);
                view.States[key: task.Id] = (task.State, task.Title, task.ResultSummary, task.ResultDetail, speaker);
                if (line.Length == 0) continue;

                if (_taskRows != null) PostTaskRow(key: "plan:" + plan.PlanId + ":" + task.Id,
                    speaker: speaker, details: details, preview: line);
                else _messages.PostMessage(speaker: speaker, text: line);
            }

            // WHY: exhaustion prevents further delegations, but the lead can still explicitly resolve the tasks.
            // The terminal feed row belongs after that lead turn, even though its live status changes earlier.
            if (plan.State != OrchestrationPlanState.Running && session.ActivePlan?.Id != plan.PlanId &&
                view.ReportedState != plan.State)
            {
                view.ReportedState = plan.State;
                _messages.PostSystemMessage(text: "Plan " + OrchestrationStatusText.FormatLine(status: status) + ".");
            }
        }

        private void NarrateTeam(SessionView view)
        {
            foreach (SubAgentMemberSnapshot member in view.Team)
            {
                view.Members.TryGetValue(key: member.Name, value: out MemberView seen);
                string details = _taskRows == null
                    ? DescribeMemberChange(member: member, seen: seen)
                    : DescribeMemberRow(member: member);
                if (_taskRows != null && seen?.TaskId == member.TaskId && seen.Details == details)
                    continue;

                string rowKey = _taskRows == null ? "" : seen?.TaskId == member.TaskId
                    ? seen.RowKey
                    : "team:" + (++_nextTeamRow).ToString(provider: CultureInfo.InvariantCulture);
                view.Members[member.Name] = new MemberView(state: member.State, turns: member.Turns,
                    pending: member.PendingMessages, continuing: member.IsContinuing, remaining: member.Remaining,
                    details: details, taskId: member.TaskId, rowKey: rowKey);
                if (_taskRows == null)
                {
                    if (details.Length > 0) _messages.PostMessage(speaker: member.Name, text: details);
                }
                else
                {
                    PostTaskRow(key: rowKey, speaker: OrchestrationStatusText.DisplayName(member: member), details: details);
                }
            }
        }

        private void PostTaskRow(string key, string speaker, string details, string preview = null)
        {
            _taskRows.UpsertTaskStatus(key: key, speaker: speaker,
                text: OrchestrationPlan.ClipLine(text: preview ?? details, maxChars: MaxStatusPreviewChars),
                details: details);
        }

        private static string DescribeMemberRow(SubAgentMemberSnapshot member)
        {
            switch (member.State)
            {
                case SubAgentMemberState.Queued:
                    return (member.Turns == 0 ? "started: " : "queued: ") + member.TaskStatusLabel;
                case SubAgentMemberState.Working:
                    if (member.Remaining.Length > 0) return "not finished: " + member.Remaining;
                    if (member.IsContinuing) return OrchestrationStatusText.DescribeWork(member: member);
                    return "working on: " + member.TaskStatusLabel;
                case SubAgentMemberState.Finished:
                    return "finished: " + member.LastAnswer;
                case SubAgentMemberState.Failed:
                    if (member.Remaining.Length > 0)
                        return "not finished: " + member.Remaining;
                    return "failed: " + member.LastError;
                case SubAgentMemberState.Paused:
                    return "paused: " + (member.LastError.Length > 0 ? member.LastError : member.Remaining);
                case SubAgentMemberState.DoneByLead:
                    return "done by lead: " + member.TaskStatusLabel;
                case SubAgentMemberState.Abandoned:
                    return "abandoned: " + member.TaskStatusLabel;
                default:
                    return member.Remaining.Length > 0 ? "stopped: " + member.Remaining : "stopped";
            }
        }

        private static string DescribeMemberChange(SubAgentMemberSnapshot member, MemberView seen)
        {
            if (member.State == SubAgentMemberState.Working && member.Remaining.Length > 0 &&
                member.Remaining != seen?.Remaining) return OrchestrationStatusText.DescribeRemaining(member: member);

            if (seen == null) return member.IsIdle ? DescribeIdle(member: member) : "started: " + member.Label;

            bool newTurn = member.Turns != seen.Turns;
            if (member.State == seen.State && !newTurn)
            {
                // WHY one line per continuation: the player sees the job survive a timeout instead of a silent gap.
                if (member.IsContinuing && !seen.Continuing && member.Remaining.Length == 0)
                    return OrchestrationStatusText.DescribeWork(member: member);

                return member.State == SubAgentMemberState.Working && member.PendingMessages > seen.Pending
                    ? "got a message"
                    : "";
            }

            switch (member.State)
            {
                case SubAgentMemberState.Queued:
                    return seen.State >= SubAgentMemberState.Finished ? "continuing: " + member.Label : "";
                case SubAgentMemberState.Working:
                    return "working on: " + member.Label;
                default:
                    return DescribeIdle(member: member);
            }
        }

        private static string DescribeIdle(SubAgentMemberSnapshot member)
        {
            switch (member.State)
            {
                case SubAgentMemberState.Finished:
                    return "finished: " +
                           OrchestrationPlan.ClipLine(text: member.LastAnswer,
                               maxChars: OrchestrationPlan.MaxSummaryChars);
                case SubAgentMemberState.Failed:
                    if (member.Remaining.Length > 0) return OrchestrationStatusText.DescribeRemaining(member: member);
                    return "failed: " + OrchestrationPlan.ClipLine(text: member.LastError,
                        maxChars: OrchestrationPlan.MaxSummaryChars);
                case SubAgentMemberState.Paused:
                    return (member.Remaining.Length > 0 ? "paused: " : "paused, work kept: ") +
                        OrchestrationPlan.ClipLine(text: member.LastError,
                        maxChars: OrchestrationPlan.MaxSummaryChars);
                case SubAgentMemberState.DoneByLead:
                    return "done by lead: " + member.Label;
                case SubAgentMemberState.Abandoned:
                    return "abandoned: " + member.Label;
                default:
                    return member.Remaining.Length > 0 ? OrchestrationStatusText.DescribeRemaining(member: member) : "stopped";
            }
        }

        private static string DescribeTask(PlanTaskSnapshot task, bool known)
        {
            switch (task.State)
            {
                case PlanTaskState.Pending:
                    return known ? "" : "planned: " + task.Title;
                case PlanTaskState.Waiting:
                    return "";
                case PlanTaskState.Running:
                    return "working on: " + task.Title;
                case PlanTaskState.Succeeded:
                    return "done: " + task.Title;
                case PlanTaskState.Incomplete:
                    return "not done: " + task.ResultSummary;
                case PlanTaskState.DoneByLead:
                    return "done by lead: " + task.Title;
                case PlanTaskState.Abandoned:
                    return "abandoned: " + task.Title;
                case PlanTaskState.Cancelled:
                    return "stopped: " + task.Title;
                default:
                    return "failed: " + task.Title;
            }
        }

        private static string Speaker(PlanTaskSnapshot task)
        {
            return string.IsNullOrEmpty(value: task.SubAgentId) ? "lead" : task.SubAgentId;
        }

        private static string DescribeTaskDetails(PlanTaskSnapshot task, string line)
        {
            if (task.ResultDetail.Length == 0) return line;
            if (task.State == PlanTaskState.Incomplete) return "not done: " + task.ResultDetail;
            if (task.State == PlanTaskState.Succeeded) return "done: " + task.ResultDetail;
            if (task.State == PlanTaskState.Cancelled) return "stopped: " + task.ResultDetail;
            if (task.State == PlanTaskState.Failed || task.State == PlanTaskState.Refused)
                return "failed: " + task.ResultDetail;

            return line;
        }

        private PlanView Remember(string planId)
        {
            if (_plans.TryGetValue(key: planId, value: out PlanView view)) return view;

            view = new PlanView();
            _plans.Add(key: planId, value: view);
            _planOrder.Add(item: planId);
            if (_planOrder.Count > MaxRememberedPlans)
            {
                _plans.Remove(key: _planOrder[index: 0]);
                _planOrder.RemoveAt(index: 0);
            }

            return view;
        }

        private sealed class PlanView
        {
            public readonly Dictionary<string, (PlanTaskState State, string Title, string Summary, string Result,
                string Speaker)> States =
                new(comparer: StringComparer.Ordinal);

            public OrchestrationPlanState? ReportedState;
        }

        private sealed class SessionView
        {
            public readonly Dictionary<string, MemberView> Members = new(comparer: StringComparer.Ordinal);
            public long TranscriptRevision = -1;
            public OrchestrationStatus PlanStatus;
            public string PlanLine = "";
            public string WaitingPlanLine = "";
            public long TeamRevision = -1;
            public IReadOnlyList<SubAgentMemberSnapshot> Team = Array.Empty<SubAgentMemberSnapshot>();
            public double NextElapsedChange = double.PositiveInfinity;
            public string TeamLine = "";
            public bool TeamLineChanged;
        }

        private sealed class MemberView
        {
            public MemberView(SubAgentMemberState state, int turns, int pending, bool continuing, string remaining,
                string details, string taskId, string rowKey)
            {
                State = state;
                Turns = turns;
                Pending = pending;
                Continuing = continuing;
                Remaining = remaining;
                Details = details;
                TaskId = taskId;
                RowKey = rowKey;
            }

            public SubAgentMemberState State { get; }

            public int Turns { get; }
            public string Remaining { get; }

            public int Pending { get; }

            public bool Continuing { get; }

            public string Details { get; }

            public string TaskId { get; }

            public string RowKey { get; }
        }
    }
}
