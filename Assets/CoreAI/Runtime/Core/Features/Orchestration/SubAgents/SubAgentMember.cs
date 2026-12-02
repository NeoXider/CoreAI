using System;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// Lifecycle of a Team-style sub-agent (a member of a conversation's <see cref="SubAgentTeam"/>).
    /// <see cref="Finished"/>, <see cref="Failed"/>, <see cref="Stopped"/> and <see cref="Paused"/> are idle: a
    /// message continues the member with its conversation and, after an interrupted task, with what that task did.
    /// </summary>
    public enum SubAgentMemberState
    {
        /// <summary>Has work (its task or a message) and waits for a free model slot.</summary>
        Queued = 0,

        /// <summary>A turn runs: its steps (model requests and tool calls), including a continuation after a timeout.</summary>
        Working = 1,

        /// <summary>Its last turn answered; it keeps its conversation and waits for a message.</summary>
        Finished = 2,

        /// <summary>Its last turn failed for a reason a retry cannot fix; a message continues it from what it did.</summary>
        Failed = 3,

        /// <summary>Stopped by the lead or by the player's Stop; a message continues it from what it did.</summary>
        Stopped = 4,

        /// <summary>
        /// Its task reached a budget (automatic continuations, task time, tokens) while it still had work; nothing is
        /// lost, and a message continues it from what it did.
        /// </summary>
        Paused = 5,

        /// <summary>The lead explicitly completed the work itself.</summary>
        DoneByLead = 6,

        /// <summary>The lead explicitly abandoned the work.</summary>
        Abandoned = 7
    }

    /// <summary>What one transcript entry of a member records.</summary>
    public enum SubAgentTranscriptKind
    {
        /// <summary>The lead's task (the first turn's input).</summary>
        Task = 0,

        /// <summary>A message the lead sent.</summary>
        Message = 1,

        /// <summary>The member's answer at the end of a turn.</summary>
        Answer = 2,

        /// <summary>Why a turn ended without an answer.</summary>
        Failure = 3,

        /// <summary>One tool step of a running turn, as the host forwarded it.</summary>
        Tool = 4,

        /// <summary>The member was stopped.</summary>
        Stop = 5,

        /// <summary>A step was interrupted and the task continues in a new step by itself.</summary>
        Resume = 6,

        /// <summary>The task paused at a budget with its work kept.</summary>
        Pause = 7,

        /// <summary>A sub-agent this member started reported (finished, failed or paused); nesting only.</summary>
        News = 8
    }

    /// <summary>One immutable entry of a member's transcript.</summary>
    public sealed class SubAgentTranscriptEntry
    {
        internal SubAgentTranscriptEntry(int seq, int turn, SubAgentTranscriptKind kind, string text)
        {
            Seq = seq;
            Turn = turn;
            Kind = kind;
            Text = text ?? "";
        }

        /// <summary>Position in the member's transcript, from 1; a read cursor compares against it.</summary>
        public int Seq { get; }

        /// <summary>The turn the entry belongs to (the turn it starts, for a task or a message).</summary>
        public int Turn { get; }

        /// <summary>What the entry records.</summary>
        public SubAgentTranscriptKind Kind { get; }

        /// <summary>The text.</summary>
        public string Text { get; }

        /// <summary>True for what the member itself produced (answers, failures, tool steps, its stop).</summary>
        public bool IsMemberOutput => Kind != SubAgentTranscriptKind.Task && Kind != SubAgentTranscriptKind.Message &&
                                      Kind != SubAgentTranscriptKind.News;
    }

    /// <summary>An immutable view of one member, for the HUD, the chat and tests.</summary>
    public sealed class SubAgentMemberSnapshot
    {
        internal SubAgentMemberSnapshot(SubAgentMember member, double nowSeconds = 0d)
        {
            Name = member.Name;
            TaskId = member.TaskId;
            TaskStatusLabel = member.TaskStatusLabel;
            SubAgentId = member.Definition.Id;
            Label = member.Label;
            State = member.State;
            Turns = member.Turns;
            PendingMessages = member.Inbox.Count;
            Steps = member.Steps;
            LastAnswer = member.LastAnswer;
            Remaining = member.Remaining;
            BlockedBy = member.BlockedBy;
            LastError = member.LastError;
            TraceId = member.TraceId;
            LatestSeq = member.Transcript.Count == 0 ? 0 : member.Transcript[index: member.Transcript.Count - 1].Seq;
            Step = member.Step;
            AutoContinues = member.AutoContinues;
            MaxAutoContinues = member.MaxAutoContinues;
            IsContinuing = member.Continuing && member.State == SubAgentMemberState.Working;
            ContinueReason = member.ContinueReason;
            ToolCalls = member.Journal.FinishedCalls;
            RunningTool = member.State == SubAgentMemberState.Working ? member.Journal.RunningTool : "";
            Elapsed = member.State == SubAgentMemberState.Working && member.TurnStartedAt > 0d
                ? TimeSpan.FromSeconds(value: Math.Max(val1: 0d, val2: nowSeconds - member.TurnStartedAt))
                : TimeSpan.Zero;
            ParentName = member.ParentMember?.Name ?? "";
            Depth = member.Depth;
            Path = member.Path;
        }

        /// <summary>The sub-agent that started this one; empty when the chat agent did.</summary>
        public string ParentName { get; }

        /// <summary>Levels below the chat agent: 1 for its own sub-agents, 2 for theirs.</summary>
        public int Depth { get; }

        /// <summary>The names from the chat agent's sub-agent down to this one (<c>agent-1/agent-3</c>).</summary>
        public string Path { get; }

        /// <summary>The step of its current (or last) turn, from 1; a step after the first continues after an interruption.</summary>
        public int Step { get; }

        /// <summary>Steps of its current (or last) turn that continued by themselves after an interruption.</summary>
        public int AutoContinues { get; }

        /// <summary>The automatic continuations its current turn may take (<see cref="OrchestratorModeOptions.MaxSubAgentAutoContinues"/>).</summary>
        public int MaxAutoContinues { get; }

        /// <summary>True between an interrupted step and the step that continues it (including the wait before it).</summary>
        public bool IsContinuing { get; }

        /// <summary>
        /// Why its latest step was continued, in the player's words: <c>a timeout</c>, <c>a provider error</c> or
        /// <c>a checkpoint</c>; empty before any continuation.
        /// </summary>
        public string ContinueReason { get; }

        /// <summary>Tool calls its current task finished (all steps).</summary>
        public int ToolCalls { get; }

        /// <summary>The tool whose call runs now; empty when none.</summary>
        public string RunningTool { get; }

        /// <summary>How long its current turn has worked (all steps); zero while it is not working.</summary>
        public TimeSpan Elapsed { get; }

        /// <summary>The name the lead addresses it by (<c>agent-1</c>).</summary>
        public string Name { get; }

        /// <summary>The current task's id within its Team, stable across continuations.</summary>
        public string TaskId { get; }

        internal string TaskStatusLabel { get; }

        /// <summary>Its sub-agent type (<see cref="SubAgentDefinition.Id"/>).</summary>
        public string SubAgentId { get; }

        /// <summary>Short label for the HUD.</summary>
        public string Label { get; }

        /// <summary>Current state.</summary>
        public SubAgentMemberState State { get; }

        /// <summary>Turns started so far.</summary>
        public int Turns { get; }

        /// <summary>Messages waiting for its next turn.</summary>
        public int PendingMessages { get; }

        /// <summary>Tool steps of its current (or last) turn.</summary>
        public int Steps { get; }

        /// <summary>Its last answer (clipped to the definition's result size); empty before the first.</summary>
        public string LastAnswer { get; }

        /// <summary>The unfinished work reported by the member while continuing or paused.</summary>
        public string Remaining { get; }

        /// <summary>The unresolved blocker reported by the worker, or empty.</summary>
        public string BlockedBy { get; }

        /// <summary>Why its last turn failed; empty otherwise.</summary>
        public string LastError { get; }

        /// <summary>Trace id of its current (or last) turn; empty before the first.</summary>
        public string TraceId { get; }

        /// <summary>Sequence number of its newest transcript entry; 0 when empty.</summary>
        public int LatestSeq { get; }

        /// <summary>True when it waits for a message (finished, failed or stopped).</summary>
        public bool IsIdle => State >= SubAgentMemberState.Finished;
    }

    /// <summary>What a message sent with <c>agent_send</c> did.</summary>
    public enum SubAgentDelivery
    {
        /// <summary>Not delivered (the call was refused).</summary>
        None = 0,

        /// <summary>The member was busy: the message waits and starts its next turn when the current one ends.</summary>
        Queued = 1,

        /// <summary>The member was idle: a new turn started with its conversation.</summary>
        Started = 2
    }

    /// <summary>Which control produced a <see cref="SubAgentControlResult"/>.</summary>
    public enum SubAgentControlAction
    {
        /// <summary><c>agent_start</c>.</summary>
        Start = 0,

        /// <summary><c>agent_send</c>.</summary>
        Send = 1,

        /// <summary><c>agent_read</c> with an agent.</summary>
        Read = 2,

        /// <summary><c>agent_read</c> without an agent.</summary>
        List = 3,

        /// <summary><c>agent_stop</c>.</summary>
        Stop = 4
    }

    /// <summary>
    /// The typed outcome of one Team-style control call. <see cref="ToToolResultJson"/> is what the lead reads:
    /// <c>ok</c> first, a refusal as <c>ok:false</c> with <c>error</c> and <c>message</c>, and the fields of the
    /// action that answered.
    /// </summary>
    public sealed class SubAgentControlResult
    {
        /// <summary>True when the control did what was asked.</summary>
        public bool Ok { get; internal set; }

        /// <summary>The control that answered.</summary>
        public SubAgentControlAction Action { get; internal set; }

        /// <summary>Why it was refused; <see cref="SubAgentErrorCode.None"/> when <see cref="Ok"/>.</summary>
        public SubAgentErrorCode ErrorCode { get; internal set; }

        /// <summary>Explanation of a refusal.</summary>
        public string Message { get; internal set; } = "";

        /// <summary>The member's name; empty for a list.</summary>
        public string Agent { get; internal set; } = "";

        /// <summary>The task the control addressed, or the existing task that prevented a new start.</summary>
        public string TaskId { get; internal set; } = "";

        /// <summary>The member's state after the call.</summary>
        public SubAgentMemberState State { get; internal set; }

        /// <summary>The member's state before a stop.</summary>
        public SubAgentMemberState WasState { get; internal set; }

        /// <summary>What a send did.</summary>
        public SubAgentDelivery Delivery { get; internal set; }

        /// <summary>Turns started so far.</summary>
        public int Turns { get; internal set; }

        /// <summary>Messages waiting for its next turn.</summary>
        public int PendingMessages { get; internal set; }

        /// <summary>The member's own output after the read cursor, newest kept within the read size.</summary>
        public string Output { get; internal set; } = "";

        /// <summary>The unresolved blocker of the task that was read.</summary>
        public string BlockedBy { get; internal set; } = "";

        /// <summary>Pass back to a later read to get only newer output.</summary>
        public int Cursor { get; internal set; }

        /// <summary>Characters of older output a read left out.</summary>
        public int Skipped { get; internal set; }

        /// <summary>The last finished answer a stop returns.</summary>
        public string Answer { get; internal set; } = "";

        /// <summary>Tool steps of the turn a stop cancelled.</summary>
        public int Steps { get; internal set; }

        /// <summary>Every member, for a list.</summary>
        public IReadOnlyList<SubAgentMemberSnapshot> Members { get; internal set; } =
            Array.Empty<SubAgentMemberSnapshot>();

        /// <summary>The stable wire name of <paramref name="state"/>.</summary>
        public static string StateWireName(SubAgentMemberState state)
        {
            switch (state)
            {
                case SubAgentMemberState.Queued: return "queued";
                case SubAgentMemberState.Working: return "working";
                case SubAgentMemberState.Finished: return "finished";
                case SubAgentMemberState.Failed: return "failed";
                case SubAgentMemberState.Paused: return "paused";
                case SubAgentMemberState.DoneByLead: return "done_by_lead";
                case SubAgentMemberState.Abandoned: return "abandoned";
                default: return "stopped";
            }
        }

        /// <summary>The JSON tool result, with <paramref name="news"/> (completion notices) appended when any.</summary>
        public string ToToolResultJson(IReadOnlyList<string> news = null)
        {
            JObject json = new() { [propertyName: "ok"] = Ok };
            if (TaskId.Length > 0) json[propertyName: "task_id"] = TaskId;
            if (!Ok)
            {
                json[propertyName: "error"] = SubAgentErrorCodes.ToWireName(code: ErrorCode);
                json[propertyName: "message"] = Message ?? "";
                if (!string.IsNullOrEmpty(value: Agent)) json[propertyName: "agent"] = Agent;
            }
            else
            {
                switch (Action)
                {
                    case SubAgentControlAction.Start:
                        json[propertyName: "agent"] = Agent;
                        json[propertyName: "state"] = StateWireName(state: State);
                        break;
                    case SubAgentControlAction.Send:
                        json[propertyName: "agent"] = Agent;
                        json[propertyName: "delivery"] = Delivery == SubAgentDelivery.Started ? "started" : "queued";
                        json[propertyName: "state"] = StateWireName(state: State);
                        break;
                    case SubAgentControlAction.Read:
                        json[propertyName: "agent"] = Agent;
                        json[propertyName: "state"] = StateWireName(state: State);
                        json[propertyName: "turns"] = Turns;
                        json[propertyName: "pending"] = PendingMessages;
                        json[propertyName: "output"] = Output ?? "";
                        json[propertyName: "cursor"] = Cursor;
                        if (BlockedBy.Length > 0) json[propertyName: "blocked_by"] = BlockedBy;
                        if (Skipped > 0) json[propertyName: "skipped"] = Skipped;

                        break;
                    case SubAgentControlAction.List:
                        JArray agents = new();
                        foreach (SubAgentMemberSnapshot member in Members)
                        {
                            JObject entry = new()
                            {
                                [propertyName: "agent"] = member.Name,
                                [propertyName: "task_id"] = member.TaskId,
                                [propertyName: "type"] = member.SubAgentId,
                                [propertyName: "label"] = member.TaskStatusLabel,
                                [propertyName: "state"] = StateWireName(state: member.State),
                                [propertyName: "turns"] = member.Turns,
                                [propertyName: "pending"] = member.PendingMessages
                            };
                            if (member.BlockedBy.Length > 0) entry[propertyName: "blocked_by"] = member.BlockedBy;
                            agents.Add(item: entry);
                        }

                        json[propertyName: "agents"] = agents;
                        break;
                    case SubAgentControlAction.Stop:
                        json[propertyName: "agent"] = Agent;
                        json[propertyName: "was"] = StateWireName(state: WasState);
                        json[propertyName: "state"] = StateWireName(state: State);
                        json[propertyName: "answer"] = Answer ?? "";
                        json[propertyName: "steps"] = Steps;
                        break;
                }
            }

            if (news != null && news.Count > 0) json[propertyName: "news"] = new JArray(content: news);

            return json.ToString(formatting: Formatting.None);
        }

        internal static SubAgentControlResult Refused(
            SubAgentControlAction action,
            SubAgentErrorCode code,
            string message,
            string agent = "",
            string taskId = "")
        {
            return new SubAgentControlResult
            {
                Ok = false,
                Action = action,
                ErrorCode = code,
                Message = message ?? "",
                Agent = agent ?? "",
                TaskId = taskId ?? ""
            };
        }
    }

    /// <summary>A member's completion, waiting to reach the lead.</summary>
    public sealed class SubAgentNotice
    {
        internal SubAgentNotice(string agent, bool ok, string text, LeadModVerification modVerification = null,
            string taskId = "")
        {
            Agent = agent ?? "";
            TaskId = taskId ?? "";
            Ok = ok;
            Text = text ?? "";
            ModVerification = modVerification;
        }

        /// <summary>The member that settled.</summary>
        public string Agent { get; }

        /// <summary>The settled task's id.</summary>
        public string TaskId { get; }

        /// <summary>True when it finished with an answer; false when it failed.</summary>
        public bool Ok { get; }

        /// <summary>The line the lead reads, including the task id and the worker.</summary>
        public string Text { get; }

        internal LeadModVerification ModVerification { get; }
    }

    /// <summary>
    /// A lead turn a sub-agent's completion asks for while no lead turn runs (a wake turn). The host runs
    /// <see cref="Text"/> as a chat turn of <see cref="RoleId"/> with <see cref="TraceId"/> through its own chat
    /// pipeline; the orchestrator driver recognises the trace and treats the turn as a wake. A host that cannot run
    /// it hands it back with <see cref="OrchestratorChatDriver.ReturnWake"/>.
    /// </summary>
    public sealed class LeadWake
    {
        /// <summary>Stored history role of a lead wake. Display surfaces omit this internal input.</summary>
        public const string HistoryRole = "sub-agent-wake";

        internal LeadWake(string conversationKey, string roleId, string traceId, string text,
            IReadOnlyList<SubAgentNotice> notices)
        {
            ConversationKey = conversationKey ?? "";
            RoleId = roleId ?? "";
            TraceId = traceId ?? "";
            Text = text ?? "";
            Notices = notices ?? Array.Empty<SubAgentNotice>();
        }

        /// <summary>The conversation the wake belongs to.</summary>
        public string ConversationKey { get; }

        /// <summary>The lead's role.</summary>
        public string RoleId { get; }

        /// <summary>Trace id the host must run the turn with.</summary>
        public string TraceId { get; }

        /// <summary>The turn's user message: the notices and what to do with them.</summary>
        public string Text { get; }

        /// <summary>The notices the wake carries.</summary>
        public IReadOnlyList<SubAgentNotice> Notices { get; }
    }

    /// <summary>Mutable state of one member; touched only under its team's lock.</summary>
    internal sealed class SubAgentMember
    {
        public SubAgentMember(string name, SubAgentDefinition definition, string label, SubAgentParentContext parent)
        {
            Name = name;
            Definition = definition;
            Label = label;
            TaskStatusLabel = label;
            Parent = parent;
        }

        public readonly string Name;
        public readonly SubAgentDefinition Definition;
        public readonly string Label;
        public string LabelKey = "";
        public readonly List<SubAgentTranscriptEntry> Transcript = new();
        public readonly List<string> Inbox = new();
        public readonly Queue<OrchestrationBudgetLedger> Reservations = new();
        public readonly SubAgentTaskJournal Journal = new();
        public readonly List<string> News = new();
        public SubAgentParentContext Parent;
        public SubAgentMember ParentMember;
        public int Depth = 1;
        public IReadOnlyList<ILlmTool> Tools;
        public bool TaskOpen;
        public string TaskId = "";
        public string TaskStatusLabel;
        public WorldHistoryLifetime TaskWorld;
        public int Step;
        public int AutoContinues;
        public int NotDoneContinues;
        public bool WaitingForChildOutcome;
        public int MaxAutoContinues;
        public bool Continuing;
        public string ContinueReason = "";
        public double TurnStartedAt;
        public SubAgentMemberState State = SubAgentMemberState.Queued;
        public string PendingTask = "";
        public int Turns;
        public int Steps;
        public string LastAnswer = "";
        public string Remaining = "";
        public string BlockedBy = "";
        public string LastError = "";
        public string TraceId = "";
        public LlmRequestProgress Progress;
        public CancellationTokenSource Activity;
        public CancellationTokenSource TaskJobStop;
        public bool LoopRunning;
        public int NextSeq;

        /// <summary>The names from the chat agent's sub-agent down to this one.</summary>
        public string Path => ParentMember == null ? Name : ParentMember.Path + AgentOwnerId.PathSeparator + Name;

        /// <summary>True when <paramref name="ancestor"/> started this member or one of its parents.</summary>
        public bool IsDescendantOf(SubAgentMember ancestor)
        {
            for (SubAgentMember parent = ParentMember; parent != null; parent = parent.ParentMember)
                if (ReferenceEquals(objA: parent, objB: ancestor))
                    return true;

            return false;
        }

        public void Append(SubAgentTranscriptKind kind, string text, int turn)
        {
            NextSeq++;
            Transcript.Add(item: new SubAgentTranscriptEntry(seq: NextSeq, turn: turn, kind: kind, text: text));
        }
    }
}
