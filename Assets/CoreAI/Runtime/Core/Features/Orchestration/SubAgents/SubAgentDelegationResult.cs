using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>Why a delegation did not produce a sub-agent answer. Each value has a stable wire name.</summary>
    public enum SubAgentErrorCode
    {
        /// <summary>The sub-agent ran and answered.</summary>
        None = 0,

        /// <summary>No plan is running in this session, so there is nothing to delegate for.</summary>
        PlanNotActive = 1,

        /// <summary>The lead named a sub-agent that is not registered.</summary>
        UnknownSubAgent = 2,

        /// <summary>A required argument was missing or blank.</summary>
        InvalidArguments = 3,

        /// <summary>A sub-agent tried to delegate; sub-agents never do.</summary>
        NestedDelegation = 4,

        /// <summary>The plan has started as many sub-agent runs as its budget allows.</summary>
        CallBudgetExhausted = 5,

        /// <summary>The plan has spent its token budget.</summary>
        TokenBudgetExhausted = 6,

        /// <summary>The requested work already has an open task.</summary>
        TaskBusy = 7,

        /// <summary>The plan was stopped (by the player, by completion or by teardown) before or during the run.</summary>
        PlanCancelled = 8,

        /// <summary>The run took longer than its definition's deadline.</summary>
        DeadlineExceeded = 9,

        /// <summary>The sub-agent run failed (provider error, exception, rejected output).</summary>
        SubAgentFailed = 10,

        /// <summary>No sub-agent of the conversation has the name the lead gave (Team style).</summary>
        UnknownAgent = 11,

        /// <summary>The sub-agent already has as many waiting messages as it may hold (Team style).</summary>
        InboxFull = 12,

        /// <summary>The conversation holds as many working sub-agents as it may remember (Team style).</summary>
        AgentLimitReached = 13,

        /// <summary>The sub-agent returned without confirming that the task was done.</summary>
        TaskIncomplete = 14,

        /// <summary>No current task owned by the caller has the supplied id.</summary>
        UnknownTask = 15,

        /// <summary>The task has been completed or explicitly closed.</summary>
        TaskClosed = 16,

        /// <summary>The task belongs to another world lifetime.</summary>
        TaskWorldChanged = 17
    }

    /// <summary>Stable snake_case names of <see cref="SubAgentErrorCode"/>, as the lead reads them in a tool result.</summary>
    public static class SubAgentErrorCodes
    {
        /// <summary>The wire name of <paramref name="code"/>; independent of the enum member names.</summary>
        public static string ToWireName(SubAgentErrorCode code)
        {
            switch (code)
            {
                case SubAgentErrorCode.None: return "none";
                case SubAgentErrorCode.PlanNotActive: return "plan_not_active";
                case SubAgentErrorCode.UnknownSubAgent: return "unknown_subagent";
                case SubAgentErrorCode.InvalidArguments: return "invalid_arguments";
                case SubAgentErrorCode.NestedDelegation: return "nested_delegation_refused";
                case SubAgentErrorCode.CallBudgetExhausted: return "call_budget_exhausted";
                case SubAgentErrorCode.TokenBudgetExhausted: return "token_budget_exhausted";
                case SubAgentErrorCode.TaskBusy: return "task_busy";
                case SubAgentErrorCode.PlanCancelled: return "plan_cancelled";
                case SubAgentErrorCode.DeadlineExceeded: return "deadline_exceeded";
                case SubAgentErrorCode.SubAgentFailed: return "subagent_failed";
                case SubAgentErrorCode.UnknownAgent: return "unknown_agent";
                case SubAgentErrorCode.InboxFull: return "inbox_full";
                case SubAgentErrorCode.AgentLimitReached: return "agent_limit_reached";
                case SubAgentErrorCode.TaskIncomplete: return "task_incomplete";
                case SubAgentErrorCode.UnknownTask: return "unknown_task";
                case SubAgentErrorCode.TaskClosed: return "task_closed";
                case SubAgentErrorCode.TaskWorldChanged: return "task_world_changed";
                default: return "subagent_failed";
            }
        }
    }

    /// <summary>What the lead asked for in one <c>delegate_task</c> call.</summary>
    public sealed class SubAgentDelegationRequest
    {
        /// <summary>Id of the sub-agent to run (<see cref="SubAgentDefinition.Id"/>).</summary>
        public string SubAgentId { get; set; } = "";

        /// <summary>The task, written by the lead; it becomes the whole user message of the sub-agent turn.</summary>
        public string Task { get; set; } = "";

        /// <summary>Optional context the lead chooses to pass along; nothing else of the lead's turn is sent.</summary>
        public string Context { get; set; } = "";

        /// <summary>Optional id of a task the lead declared on the plan; empty creates a new plan task.</summary>
        public string TaskId { get; set; } = "";
    }

    /// <summary>
    /// The typed outcome of one delegation. <see cref="ToToolResultJson"/> is what the lead receives as the
    /// tool result: <c>ok</c> comes first so a size cut further down the pipeline never hides the status, and
    /// a failure carries <c>ok:false</c> plus <c>error</c>, which the tool policy reads as a failed call.
    /// An unfinished reply also carries <c>done:false</c> and <c>remaining</c>.
    /// </summary>
    public sealed class SubAgentDelegationResult
    {
        /// <summary>True when the sub-agent confirmed that it completed the task.</summary>
        public bool Ok { get; internal set; }

        /// <summary>Whether the delegated task is done.</summary>
        public bool Done => Ok;

        /// <summary>Work still needed, when the sub-agent returned without finishing.</summary>
        public string Remaining { get; internal set; } = "";

        /// <summary>What prevents further work, when the worker submitted a blocker.</summary>
        public string BlockedBy { get; internal set; } = "";

        /// <summary>Partial progress reported by an unfinished worker.</summary>
        public string Report { get; internal set; } = "";

        /// <summary>Why the task did not complete; <see cref="SubAgentErrorCode.None"/> when <see cref="Ok"/>.</summary>
        public SubAgentErrorCode ErrorCode { get; internal set; }

        /// <summary>Human-readable explanation for the lead and the logs.</summary>
        public string Message { get; internal set; } = "";

        /// <summary>Plan task the delegation belongs to; empty when it was refused before a task existed.</summary>
        public string TaskId { get; internal set; } = "";

        /// <summary>Sub-agent id as registered (or as the lead wrote it, when unknown).</summary>
        public string SubAgentId { get; internal set; } = "";

        /// <summary>The sub-agent's answer, clipped to <see cref="SubAgentDefinition.MaxResultChars"/>.</summary>
        public string Content { get; internal set; } = "";

        /// <summary>True when <see cref="Content"/> was clipped.</summary>
        public bool Truncated { get; internal set; }

        /// <summary>Provider failure category of a failed run; <see cref="LlmErrorCode.None"/> otherwise.</summary>
        public LlmErrorCode ProviderErrorCode { get; internal set; }

        /// <summary>Tokens the run reported; <c>null</c> when it reported none or never ran.</summary>
        public int? TotalTokens { get; internal set; }

        /// <summary>Trace id of the sub-agent turn; empty when it never ran.</summary>
        public string TraceId { get; internal set; } = "";

        /// <summary>Changes the sub-agent made during this run; null when no history provider is installed.</summary>
        public IReadOnlyList<SubAgentWorldChange> WorldChanges =>
            HistoryWorld?.Retired == true ? null : WorldReceipt?.VisibleChanges;

        /// <summary>The reason the receipt cannot be delivered for this world.</summary>
        public string WorldHistoryNotice => HistoryWorld?.Notice ?? "";

        internal WorldHistoryLifetime HistoryWorld { get; set; }

        internal SubAgentWorldChangeReceipt WorldReceipt { get; set; }

        /// <summary>The JSON tool result handed back to the lead.</summary>
        public string ToToolResultJson()
        {
            JObject json = new() { [propertyName: "ok"] = Ok };
            if (ErrorCode == SubAgentErrorCode.TaskIncomplete) json[propertyName: "done"] = false;
            if (!Ok)
            {
                json[propertyName: "error"] = SubAgentErrorCodes.ToWireName(code: ErrorCode);
            }
            if (!Ok || !string.IsNullOrEmpty(value: Message)) json[propertyName: "message"] = Message ?? "";

            if (!string.IsNullOrEmpty(value: TaskId)) json[propertyName: "task_id"] = TaskId;

            if (!string.IsNullOrEmpty(value: SubAgentId)) json[propertyName: "subagent"] = SubAgentId;

            if (Remaining.Length > 0) json[propertyName: "remaining"] = Remaining;
            if (BlockedBy.Length > 0) json[propertyName: "blocked_by"] = BlockedBy;
            if (Report.Length > 0) json[propertyName: "report"] = Report;

            string historyNotice = WorldHistoryNotice;
            if (historyNotice.Length != 0) json[propertyName: "world_history_notice"] = historyNotice;
            else WorldReceipt?.WriteTo(json: json, failed: !Ok);

            if (Ok) json[propertyName: "result"] = Content ?? "";
            if (Ok || Remaining.Length > 0) json[propertyName: "truncated"] = Truncated;

            return json.ToString(formatting: Formatting.None);
        }

        internal static SubAgentDelegationResult Refused(
            SubAgentErrorCode code,
            string message,
            string subAgentId,
            string taskId = "")
        {
            return new SubAgentDelegationResult
            {
                Ok = false,
                ErrorCode = code,
                Message = message ?? "",
                SubAgentId = subAgentId ?? "",
                TaskId = taskId ?? ""
            };
        }
    }
    internal sealed class SubAgentWorldChangeReceipt : IReadOnlyList<SubAgentWorldChange>
    {
        internal const int MaximumChanges = 32;
        internal const int MaximumRetainedReceipts = 128;
        internal const int MaximumRetainedRows = 512;
        internal const int MaximumRetainedChars = 65_536;
        internal const int MaximumSummaryChars = 140;
        internal const int MaximumLabelChars = 80;
        private const int MaximumStatusChars = 24;
        private const int MaximumOriginChars = 24;
        internal const string EvictionNotice = "This receipt left shared storage. Use world_history with the copy's agent_key.";

        // WHY: Only copied payloads and counters are touched under this lock. Generation checks run outside it.
        private static readonly object RetentionGate = new();
        private static readonly LinkedList<SubAgentWorldChangeReceipt> Retained = new();
        private static int _retainedRows;
        private static int _retainedChars;
        private readonly int _originalCount;
        private readonly long _omitted;
        private Payload _payload;

        internal IReadOnlyList<SubAgentWorldChange> VisibleChanges => this;
        internal WorldHistoryLifetime World { get; }
        internal long Omitted => OmittedFor(payload: ReadPayload());
        internal bool Unavailable { get; }
        internal bool Evicted => _originalCount != 0 && Volatile.Read(location: ref _payload) == null;

        internal SubAgentWorldChangeReceipt(IReadOnlyList<SubAgentWorldChange> changes, long omitted, bool unavailable,
            WorldHistoryLifetime world, string label)
        {
            World = world;
            if (changes is SubAgentWorldHistoryRoutes.Binding.BoundChanges forwarded)
                world.ObserveForwardedGeneration(source: forwarded.Lifetime);

            int available = changes.Count;
            int count = Math.Min(val1: available, val2: MaximumChanges);
            _originalCount = count;
            _omitted = omitted + available - count;
            Unavailable = unavailable;
            if (count == 0 || world.Retired) return;

            string taskLabel = ClipField(text: label, limit: MaximumLabelChars);
            int characters = taskLabel.Length;
            SubAgentWorldChange[] copy = new SubAgentWorldChange[count];
            for (int index = 0; index < count; index++)
            {
                SubAgentWorldChange change = changes[index: index];
                string summary = ClipField(text: change.Summary, limit: MaximumSummaryChars);
                string status = change.Status == null ? null : ClipField(text: change.Status, limit: MaximumStatusChars);
                string origin = change.Origin == null ? null : ClipField(text: change.Origin, limit: MaximumOriginChars);
                copy[index] = new SubAgentWorldChange(id: change.Id, summary: summary, status: status,
                    observedWrites: change.ObservedWrites, expired: change.Expired, origin: origin);
                characters += summary.Length + (status?.Length ?? 0) + (origin?.Length ?? 0);
            }

            lock (RetentionGate)
            {
                while (Retained.Count >= MaximumRetainedReceipts ||
                       _retainedRows + count > MaximumRetainedRows ||
                       _retainedChars + characters > MaximumRetainedChars)
                    Evict(node: Retained.First);

                Volatile.Write(location: ref _payload, value: new Payload(rows: copy, label: taskLabel, characters: characters));
                Retained.AddLast(value: this);
                _retainedRows += count;
                _retainedChars += characters;
            }

            if (world.Retired) ForgetLifetime(lifetime: world);
        }

        internal sealed class Payload
        {
            internal readonly SubAgentWorldChange[] Rows;
            internal readonly string Label;
            internal readonly int Characters;

            internal Payload(SubAgentWorldChange[] rows, string label, int characters)
            {
                Rows = rows;
                Label = label;
                Characters = characters;
            }
        }

        internal Payload ReadPayload() => World.Retired ? null : Volatile.Read(location: ref _payload);

        internal long OmittedFor(Payload payload) => _omitted + (payload == null ? _originalCount : 0);

        public int Count => ReadPayload()?.Rows.Length ?? 0;

        public SubAgentWorldChange this[int index]
        {
            get
            {
                Payload payload = ReadPayload();
                if (World.Retired) throw new InvalidOperationException(message: SubAgentWorldHistoryRoutes.Binding.Replaced);
                if (payload == null && Evicted) throw new InvalidOperationException(message: EvictionNotice);
                if (payload == null) throw new ArgumentOutOfRangeException(paramName: nameof(index));
                return payload.Rows[index];
            }
        }

        public IEnumerator<SubAgentWorldChange> GetEnumerator()
        {
            for (int index = 0; TryRead(index: index, change: out SubAgentWorldChange change); index++)
                yield return change;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private bool TryRead(int index, out SubAgentWorldChange change)
        {
            Payload payload = ReadPayload();
            if (payload == null || index >= payload.Rows.Length)
            {
                change = default;
                return false;
            }
            change = payload.Rows[index];
            return true;
        }

        internal static (int Receipts, int Rows, int Characters) RetainedSize
        {
            get { lock (RetentionGate) return (Retained.Count, _retainedRows, _retainedChars); }
        }

        internal static void ForgetLifetime(WorldHistoryLifetime lifetime) =>
            Forget(matches: token => ReferenceEquals(objA: token, objB: lifetime));

        internal static void ForgetGeneration(object generation) =>
            Forget(matches: bound => bound.OwnsGeneration(generation: generation));

        internal static void ForgetRegistration(SubAgentWorldHistoryRoutes.Registration registration) =>
            Forget(matches: bound => bound.OwnsRegistration(registration: registration));

        private static void Forget(Func<WorldHistoryLifetime, bool> matches)
        {
            lock (RetentionGate)
            {
                LinkedListNode<SubAgentWorldChangeReceipt> node = Retained.First;
                while (node != null)
                {
                    LinkedListNode<SubAgentWorldChangeReceipt> next = node.Next;
                    if (matches(arg: node.Value.World)) Evict(node: node);
                    node = next;
                }
            }
        }

        private static void Evict(LinkedListNode<SubAgentWorldChangeReceipt> node)
        {
            Payload payload = Interlocked.Exchange(location1: ref node.Value._payload, value: null);
            _retainedRows -= payload.Rows.Length;
            _retainedChars -= payload.Characters;
            Retained.Remove(node: node);
        }

        private static string ClipField(string text, int limit)
        {
            if (text != null && text.Length > limit + 1)
            {
                int length = char.IsHighSurrogate(c: text[index: limit]) ? limit : limit + 1;
                text = text.Substring(startIndex: 0, length: length);
            }
            return OrchestrationPlan.ClipLine(text: text, maxChars: limit);
        }

        internal void WriteTo(JObject json, bool failed)
        {
            Payload payload = ReadPayload();
            JArray rows = WriteChanges(changes: payload?.Rows ?? Array.Empty<SubAgentWorldChange>(), expired: out int expired);
            if (World.Retired)
            {
                json[propertyName: "world_history_notice"] = World.Notice;
                return;
            }
            long omitted = OmittedFor(payload: payload);
            json[propertyName: "world_changes"] = rows;
            if (expired > 0) json[propertyName: "world_changes_expired"] = expired;
            if (omitted > 0) json[propertyName: "world_changes_omitted"] = omitted;
            if (Unavailable) json[propertyName: "world_changes_capture_limited"] = true;
            string note = payload == null && Evicted ? EvictionNotice : omitted > 0 || Unavailable
                ? "Some edits are missing from this receipt. Use world_history with the copy's agent_key to find retained edits."
                : null;
            if (failed)
                note = note == null ? "Read world_changes before delegating again." :
                    note + " Read retained changes before delegating again.";
            if (note != null) json[propertyName: "world_changes_note"] = note;
        }

        private static JArray WriteChanges(IReadOnlyList<SubAgentWorldChange> changes, out int expired)
        {
            expired = 0;
            JArray rows = new();
            foreach (SubAgentWorldChange change in changes)
            {
                JObject row = new() { [propertyName: "id"] = change.Id, [propertyName: "summary"] = change.Summary };
                if (change.Status != null) row[propertyName: "status"] = change.Status;
                if (change.Origin != null) row[propertyName: "origin"] = change.Origin;
                if (change.ObservedWrites.HasValue) row[propertyName: "observed_writes"] = change.ObservedWrites.Value;
                if (change.Expired)
                {
                    row[propertyName: "expired"] = true;
                    expired++;
                }
                rows.Add(item: row);
            }
            return rows;
        }

    }

}
