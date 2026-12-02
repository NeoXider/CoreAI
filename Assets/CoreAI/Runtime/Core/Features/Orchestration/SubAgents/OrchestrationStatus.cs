using System;
using System.Collections.Generic;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// The one status source a HUD line, the in-world chat and a completion notification read, so they can
    /// never disagree. <see cref="Changed"/> is raised on the thread that changed the state: a Unity host
    /// marshals to the main thread before touching UI (on WebGL that is already the only thread).
    /// </summary>
    public interface IOrchestrationStatusSource
    {
        /// <summary>The status now.</summary>
        OrchestrationStatus Current { get; }

        /// <summary>Raised after every change with the new status.</summary>
        event Action<OrchestrationStatus> Changed;
    }

    /// <summary>
    /// An immutable status of one orchestrator session: the plan, the queue, the Team-style sub-agents and a
    /// revision counter.
    /// </summary>
    public sealed class OrchestrationStatus
    {
        internal OrchestrationStatus(
            string conversationId,
            long revision,
            OrchestrationPlanSnapshot plan,
            IReadOnlyList<QueuedInstructionSnapshot> queue,
            IReadOnlyList<SubAgentMemberSnapshot> team = null)
        {
            ConversationId = conversationId ?? "";
            Revision = revision;
            Plan = plan;
            Queue = queue ?? Array.Empty<QueuedInstructionSnapshot>();
            Team = team ?? Array.Empty<SubAgentMemberSnapshot>();
        }

        /// <summary>The conversation's Team-style sub-agents, in creation order.</summary>
        public IReadOnlyList<SubAgentMemberSnapshot> Team { get; }

        /// <summary>True while a Team-style sub-agent is queued or working.</summary>
        public bool HasActiveMembers
        {
            get
            {
                foreach (SubAgentMemberSnapshot member in Team)
                    if (!member.IsIdle)
                        return true;

                return false;
            }
        }

        /// <summary>Conversation the session belongs to.</summary>
        public string ConversationId { get; }

        /// <summary>Grows by one with every change, so a view can skip a stale update.</summary>
        public long Revision { get; }

        /// <summary>The running plan, else the last finished one, else <c>null</c>.</summary>
        public OrchestrationPlanSnapshot Plan { get; }

        /// <summary>The reason history is unavailable for this plan.</summary>
        public string WorldHistoryNotice => Plan?.WorldHistoryNotice ?? "";

        /// <summary>Queued player instructions, front first.</summary>
        public IReadOnlyList<QueuedInstructionSnapshot> Queue { get; }

        /// <summary>True while a plan is running.</summary>
        public bool IsRunning => Plan != null && Plan.State == OrchestrationPlanState.Running;
    }

    /// <summary>
    /// Plain-text renderings of an <see cref="OrchestrationStatus"/> for a HUD line or a chat line. Pure
    /// functions; a game that wants other wording formats the snapshot itself.
    /// </summary>
    public static class OrchestrationStatusText
    {
        /// <summary>
        /// One line for the HUD: <c>builder: walls 2/5</c> while a task runs, <c>planning 0/0</c> before the
        /// first delegation, <c>done 5/5</c>, <c>stopped 2/5</c>, <c>failed 2/5</c> or
        /// <c>budget exhausted (calls) 3/5</c> afterwards; empty when there is no plan.
        /// </summary>
        public static string FormatLine(OrchestrationStatus status)
        {
            OrchestrationPlanSnapshot plan = status?.Plan;
            if (plan == null) return "";

            string progress = plan.CompletedTasks + "/" + plan.TotalTasks;
            switch (plan.State)
            {
                case OrchestrationPlanState.Completed:
                    return "done " + progress;
                case OrchestrationPlanState.Incomplete:
                    return "not done " + progress;
                case OrchestrationPlanState.Cancelled:
                    return "stopped " + progress;
                case OrchestrationPlanState.Failed:
                    return "failed " + progress;
                case OrchestrationPlanState.BudgetExhausted:
                    return "budget exhausted (" + DescribeBudget(budget: plan.ExhaustedBudget) + ") " + progress;
            }

            PlanTaskSnapshot active = FindActive(plan: plan);
            if (active == null) return (HasIncompleteTask(plan: plan) ? "not done " : "planning ") + progress;

            string who = string.IsNullOrEmpty(value: active.SubAgentId) ? "" : active.SubAgentId + ": ";
            return who + active.Title + " " + progress;
        }

        /// <summary><c>next: build a tower</c> for the queue head, or empty when nothing is queued.</summary>
        public static string FormatNextLine(OrchestrationStatus status)
        {
            if (status == null || status.Queue.Count == 0) return "";

            string next = OrchestrationPlan.ClipLine(text: status.Queue[index: 0].Text,
                maxChars: OrchestrationPlan.MaxTitleChars);
            return status.Queue.Count == 1
                ? "next: " + next
                : "next: " + next + " (+" + (status.Queue.Count - 1) + ")";
        }

        /// <summary>Elapsed time below this is not shown on the status line (it would only flicker).</summary>
        public static readonly TimeSpan MinShownElapsed = TimeSpan.FromSeconds(value: 10);

        /// <summary>
        /// One status line for the Team-style sub-agents that are busy: <c>agent-1 working: step 2, 5 tool calls,
        /// 4m 10s, running execute_lua; agent-2 continuing after a timeout (2/5); agent-3 started</c>. It also
        /// shows paused members that reported remaining work. A nested sub-agent names its parent once.
        /// </summary>
        public static string FormatTeamLine(IReadOnlyList<SubAgentMemberSnapshot> team)
        {
            if (team == null || team.Count == 0) return "";

            List<string> parts = new();
            foreach (SubAgentMemberSnapshot member in team)
                if (member.State == SubAgentMemberState.Working)
                    parts.Add(item: DisplayName(member: member) + " " + DescribeWork(member: member));
                else if (member.State == SubAgentMemberState.Queued)
                    parts.Add(item: DisplayName(member: member) + (member.Turns == 0 ? " started" : " queued"));
                else if (member.State == SubAgentMemberState.Paused && member.Remaining.Length > 0)
                    parts.Add(item: DisplayName(member: member) + " paused: " +
                        OrchestrationPlan.ClipLine(text: member.LastError, maxChars: OrchestrationPlan.MaxSummaryChars));
                else if (member.Remaining.Length > 0)
                    parts.Add(item: DisplayName(member: member) + " " + DescribeRemaining(member: member));
                else if (member.State == SubAgentMemberState.DoneByLead || member.State == SubAgentMemberState.Abandoned)
                    parts.Add(item: DisplayName(member: member) + " " + DescribeMember(member: member));

            return string.Join(separator: "; ", values: parts);
        }

        /// <summary>The member's name, with its parent when a sub-agent started it.</summary>
        public static string DisplayName(SubAgentMemberSnapshot member)
        {
            if (member == null) return "";

            return string.IsNullOrEmpty(value: member.ParentName)
                ? member.Name
                : member.Name + " (for " + member.ParentName + ")";
        }

        /// <summary>
        /// What a working member does, for the status line: <c>working: step 2, 5 tool calls, 4m 10s, running
        /// execute_lua</c>, <c>continuing after a timeout</c> (with <c>(2/5 without progress)</c> once steps in a row made
        /// none), or <c>working</c> when there is nothing to add yet.
        /// </summary>
        public static string DescribeWork(SubAgentMemberSnapshot member)
        {
            if (member == null) return "";

            if (member.IsContinuing)
                return (member.Remaining.Length > 0
                           ? DescribeRemaining(member: member)
                           : "continuing after " +
                             (member.ContinueReason.Length > 0 ? member.ContinueReason : "a timeout")) +
                       (member.AutoContinues > 0
                           ? " (" + member.AutoContinues + "/" + member.MaxAutoContinues + " without progress)"
                           : "");

            List<string> details = new();
            if (member.Step > 1) details.Add(item: "step " + member.Step);

            int calls = Math.Max(val1: member.ToolCalls, val2: member.Steps);
            if (calls > 0) details.Add(item: calls + (calls == 1 ? " tool call" : " tool calls"));

            if (member.Elapsed >= MinShownElapsed) details.Add(item: FormatElapsed(elapsed: member.Elapsed));

            if (member.RunningTool.Length > 0) details.Add(item: "running " + member.RunningTool);

            string work = details.Count == 0 ? "working" : "working: " + string.Join(separator: ", ", values: details);
            return member.Remaining.Length == 0 ? work : DescribeRemaining(member: member) + " (" + work + ")";
        }

        internal static string DescribeRemaining(SubAgentMemberSnapshot member) =>
            "not finished: " + OrchestrationPlan.ClipLine(text: member.Remaining,
                maxChars: OrchestrationPlan.MaxSummaryChars);

        /// <summary><c>45s</c>, <c>4m 10s</c> or <c>1h 02m</c>.</summary>
        public static string FormatElapsed(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

            if (elapsed.TotalHours >= 1d) return (int)elapsed.TotalHours + "h " + elapsed.Minutes.ToString(format: "00") + "m";

            if (elapsed.TotalMinutes >= 1d) return (int)elapsed.TotalMinutes + "m " + elapsed.Seconds + "s";

            return (int)elapsed.TotalSeconds + "s";
        }

        /// <summary>
        /// One line per Team-style sub-agent for a chat reply: <c>agent-1 (agent): working on Build a tower</c>,
        /// <c>finished, waits for a message: ...</c>; "No sub-agents." when there are none.
        /// </summary>
        public static string FormatTeamList(IReadOnlyList<SubAgentMemberSnapshot> team)
        {
            if (team == null || team.Count == 0) return "No sub-agents.";

            List<string> lines = new(capacity: team.Count);
            foreach (SubAgentMemberSnapshot member in team)
                lines.Add(item: new string(c: ' ', count: 2 * Math.Max(val1: 0, val2: member.Depth - 1)) +
                                member.Name + " (" + member.SubAgentId +
                                (string.IsNullOrEmpty(value: member.ParentName) ? "" : ", for " + member.ParentName) +
                                "): " + DescribeMember(member: member));

            return string.Join(separator: "\n", values: lines);
        }

        /// <summary>What <paramref name="member"/> is doing, in the player's words.</summary>
        public static string DescribeMember(SubAgentMemberSnapshot member)
        {
            if (member == null) return "";

            switch (member.State)
            {
                case SubAgentMemberState.Queued:
                    return (member.Turns == 0 ? "started, waiting for its turn: " : "queued: ") + member.Label;
                case SubAgentMemberState.Working:
                {
                    const string detailed = "working: ";
                    string work = DescribeWork(member: member);
                    string pending = member.PendingMessages > 0
                        ? " (" + member.PendingMessages + " message" + (member.PendingMessages == 1 ? "" : "s") +
                          " waiting)"
                        : "";
                    if (member.IsContinuing || member.Remaining.Length > 0)
                        return work + " on " + member.Label + pending;

                    string details = work.StartsWith(value: detailed, comparisonType: StringComparison.Ordinal)
                        ? " (" + work.Substring(startIndex: detailed.Length) + ")"
                        : "";
                    return "working on " + member.Label + details + pending;
                }
                case SubAgentMemberState.Finished:
                    return "finished, waits for a message: " +
                           OrchestrationPlan.ClipLine(text: member.LastAnswer,
                               maxChars: OrchestrationPlan.MaxSummaryChars);
                case SubAgentMemberState.Failed:
                    if (member.Remaining.Length > 0) return DescribeRemaining(member: member);
                    return "failed, waits for a message: " +
                           OrchestrationPlan.ClipLine(text: member.LastError,
                               maxChars: OrchestrationPlan.MaxSummaryChars);
                case SubAgentMemberState.Paused:
                    return "paused with its work kept, waits for a message: " +
                           OrchestrationPlan.ClipLine(text: member.LastError,
                               maxChars: OrchestrationPlan.MaxSummaryChars);
                case SubAgentMemberState.DoneByLead:
                    return "done by lead: " + member.Label;
                case SubAgentMemberState.Abandoned:
                    return "abandoned: " + member.Label;
                default:
                    return member.Remaining.Length > 0
                        ? DescribeRemaining(member: member)
                        : "stopped, waits for a message: " + member.Label;
            }
        }

        private static PlanTaskSnapshot FindActive(OrchestrationPlanSnapshot plan)
        {
            PlanTaskSnapshot waiting = null;
            foreach (PlanTaskSnapshot task in plan.Tasks)
            {
                if (task.State == PlanTaskState.Running) return task;

                if (waiting == null && task.State == PlanTaskState.Waiting) waiting = task;
            }

            return waiting;
        }

        private static bool HasIncompleteTask(OrchestrationPlanSnapshot plan)
        {
            foreach (PlanTaskSnapshot task in plan.Tasks)
                if (task.State == PlanTaskState.Incomplete) return true;

            return false;
        }

        private static string DescribeBudget(SubAgentErrorCode budget)
        {
            return budget == SubAgentErrorCode.TokenBudgetExhausted ? "tokens" : "calls";
        }
    }
}
