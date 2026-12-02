using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>How one tool call of a sub-agent's task ended, as its <see cref="SubAgentTaskJournal"/> knows it.</summary>
    public enum SubAgentToolOutcome
    {
        /// <summary>Its body runs now.</summary>
        Running = 0,

        /// <summary>Its body returned a successful result.</summary>
        Succeeded = 1,

        /// <summary>Its body returned a failure or threw.</summary>
        Failed = 2,

        /// <summary>Its body did not return: its own timeout abandoned it or its step was cut while it ran.</summary>
        Interrupted = 3,

        /// <summary>A repeat of a change an earlier step already applied; answered from the journal, not run.</summary>
        Replayed = 4
    }

    /// <summary>What the world layer reported about one call's world change.</summary>
    public enum SubAgentSideEffect
    {
        /// <summary>No report: the call made no gated world change, or no world layer reports.</summary>
        None = 0,

        /// <summary>A world change started and has not ended.</summary>
        Started = 1,

        /// <summary>A world change ran to the end and is in the world.</summary>
        Applied = 2,

        /// <summary>A world change threw before it ended.</summary>
        Failed = 3
    }

    /// <summary>An immutable view of one tool call of a sub-agent's task.</summary>
    public sealed class SubAgentToolRecord
    {
        internal SubAgentToolRecord(int step, string toolName, string arguments, SubAgentToolOutcome outcome,
            SubAgentSideEffect sideEffect, string result, bool isMutating, bool isApplied)
        {
            Step = step;
            ToolName = toolName ?? "";
            Arguments = arguments ?? "";
            Outcome = outcome;
            SideEffect = sideEffect;
            Result = result ?? "";
            IsMutating = isMutating;
            IsApplied = isApplied;
        }

        /// <summary>The step of the task that issued the call, from 1.</summary>
        public int Step { get; }

        /// <summary>The tool.</summary>
        public string ToolName { get; }

        /// <summary>Its arguments (canonical JSON, clipped).</summary>
        public string Arguments { get; }

        /// <summary>How it ended.</summary>
        public SubAgentToolOutcome Outcome { get; }

        /// <summary>What the world layer reported about its world change.</summary>
        public SubAgentSideEffect SideEffect { get; }

        /// <summary>Its result (clipped), or why it was interrupted.</summary>
        public string Result { get; }

        /// <summary>True for a call that changes state.</summary>
        public bool IsMutating { get; }

        /// <summary>True when the recorded change still holds at the time of this snapshot.</summary>
        public bool IsApplied { get; }
    }

    /// <summary>
    /// The journal of one sub-agent task: every tool call its steps made, how each ended and what the world layer
    /// reported about its change. It survives the steps of the task (a step cut by a stall, a budget pause or a
    /// transient failure, or a Stop), so the next step is told exactly what is done, and a repeat of an applied
    /// change is answered from here instead of being applied twice (<see cref="TryReplay"/>). A task that answers
    /// closes the journal; the next task starts a new one. Thread-safe.
    /// </summary>
    public sealed class SubAgentTaskJournal : IToolCallJournal
    {
        /// <summary>
        /// Records one journal keeps in full; past it the oldest finished one after the first
        /// <see cref="PinnedHeadRecords"/> goes, its count and (for an applied change) its replay answer are kept.
        /// </summary>
        public const int MaxRecords = 64;

        /// <summary>
        /// The task's first records, never dropped: a long task's later steps still read how the job began.
        /// </summary>
        public const int PinnedHeadRecords = 8;

        /// <summary>Former receipt limit. An open task now keeps all applied change receipts.</summary>
        [Obsolete(message: "Applied change receipts are retained for the lifetime of the open task.")]
        public const int MaxRememberedChanges = 4096;

        /// <summary>
        /// Characters of a read-only call's result a record keeps, and of any result the continuation recap shows. A
        /// world-changing call keeps its whole result (within <see cref="RetainedChangeResultChars"/>), because a
        /// replay hands that result back in place of the call. A shortened preview names how many characters it left
        /// out and how to get them.
        /// </summary>
        public const int MaxResultChars = 240;

        /// <summary>
        /// Characters of a read-only call's arguments the recap shows, and of the argument preview a receipt of a
        /// dropped change keeps; a shortened preview names the rest. A world-changing call's arguments are shown whole
        /// while its line fits the recap (they are the key a repeat is replayed by).
        /// </summary>
        public const int MaxArgumentChars = 160;

        /// <summary>Default of <see cref="RetainedChangeResultChars"/>: about 2 MB of UTF-16 text per task.</summary>
        public const int DefaultRetainedChangeResultChars = 1_000_000;

        /// <summary>Shortest recap line budget; a longer recap gives each line a third of its characters.</summary>
        public const int MinRecapLineChars = 160;

        /// <summary>Text that replaces the evicted part of a retained change result.</summary>
        public const string EvictedNote =
            " [the rest of this earlier result was evicted from the task journal to bound memory; inspect the world " +
            "for its current state]";

        private readonly object _gate = new();
        private readonly List<Entry> _entries = new();
        private readonly Dictionary<string, RememberedChange> _remembered = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, string> _observations = new(comparer: StringComparer.Ordinal);
        private int _progressCalls;
        private int _writeProgressCalls;
        private int _step;
        private int _dropped;
        private readonly Queue<RetainedResult> _retainedWhole = new();
        private int _wholeCount;
        private long _retainedChars;
        private readonly Queue<(string Key, long Sequence)> _receiptOrder = new();
        private long _receiptSequence;
        private int _retainedBudget = DefaultRetainedChangeResultChars;

        /// <summary>Raised after a call started (<c>false</c>) or ended (<c>true</c>); never under the journal's lock.</summary>
        internal event Action<bool> Activity;

        /// <summary>Whether a repeat of an applied change is answered from the journal; read on every call.</summary>
        public bool ReplayAppliedChanges { get; set; } = true;

        /// <summary>
        /// Characters of retained text the journal may hold for one task: whole change results kept for replay, the
        /// arguments of its live records (at most <see cref="MaxRecords"/>) and the bounded previews of receipts of
        /// dropped changes; 0 or less removes the bound. Changeable at runtime: past the bound the oldest whole results
        /// keep a preview and <see cref="EvictedNote"/>, so a replay says honestly what it no longer has; when no whole
        /// result is left the oldest receipts go, and a repeat of such an old change is no longer answered from the
        /// journal. A receipt keeps only a hash of its arguments, a <see cref="MaxArgumentChars"/> preview and its
        /// result, never the call itself.
        /// </summary>
        public int RetainedChangeResultChars
        {
            get
            {
                lock (_gate)
                {
                    return _retainedBudget;
                }
            }
            set
            {
                lock (_gate)
                {
                    _retainedBudget = value;
                    EvictOverBudgetLocked();
                }
            }
        }

        /// <summary>Characters of retained text held now, as counted for <see cref="RetainedChangeResultChars"/>.</summary>
        public long RetainedChangeResultCharsInUse
        {
            get
            {
                lock (_gate)
                {
                    return _retainedChars;
                }
            }
        }

        /// <summary>The step whose calls are recorded now, from 1; 0 before the first.</summary>
        public int CurrentStep
        {
            get
            {
                lock (_gate)
                {
                    return _step;
                }
            }
        }

        /// <summary>The calls recorded so far, oldest first.</summary>
        public IReadOnlyList<SubAgentToolRecord> Records
        {
            get
            {
                lock (_gate)
                {
                    List<SubAgentToolRecord> records = new(capacity: _entries.Count);
                    foreach (Entry entry in _entries) records.Add(item: entry.ToRecord());

                    return records.AsReadOnly();
                }
            }
        }

        /// <summary>Calls that ended (succeeded or failed), replays included.</summary>
        public int FinishedCalls
        {
            get
            {
                lock (_gate)
                {
                    int count = _dropped;
                    foreach (Entry entry in _entries)
                        if (entry.Outcome != SubAgentToolOutcome.Running &&
                            entry.Outcome != SubAgentToolOutcome.Interrupted)
                            count++;

                    return count;
                }
            }
        }

        internal int ProgressCalls
        {
            get
            {
                lock (_gate) return _progressCalls;
            }
        }

        internal int WriteProgressCalls
        {
            get
            {
                lock (_gate) return _writeProgressCalls;
            }
        }

        internal bool HasAppliedChanges
        {
            get
            {
                lock (_gate)
                {
                    foreach (Entry entry in _entries)
                        if (entry.IsApplied) return true;
                    foreach (RememberedChange change in _remembered.Values)
                        if (change.IsCurrent) return true;
                    return false;
                }
            }
        }

        /// <summary>The tool whose call runs now; empty when none.</summary>
        public string RunningTool
        {
            get
            {
                lock (_gate)
                {
                    for (int i = _entries.Count - 1; i >= 0; i--)
                        if (_entries[index: i].Outcome == SubAgentToolOutcome.Running)
                            return _entries[index: i].Call.ToolName;

                    return "";
                }
            }
        }

        /// <summary>True while a call's body runs.</summary>
        public bool HasRunningCall => RunningTool.Length > 0;

        /// <summary>True when nothing was recorded.</summary>
        public bool IsEmpty
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count == 0 && _dropped == 0;
                }
            }
        }

        /// <summary>Starts recording the calls of step <paramref name="step"/>.</summary>
        public void BeginStep(int step)
        {
            lock (_gate)
            {
                _step = Math.Max(val1: 1, val2: step);
            }
        }

        /// <summary>
        /// Marks every call whose body still runs as interrupted with <paramref name="reason"/>: the step that issued it
        /// ended. Returns how many it marked.
        /// </summary>
        public int InterruptRunning(string reason)
        {
            int marked = 0;
            lock (_gate)
            {
                foreach (Entry entry in _entries)
                    if (entry.Outcome == SubAgentToolOutcome.Running)
                    {
                        entry.Outcome = SubAgentToolOutcome.Interrupted;
                        SetResultLocked(entry: entry, text: Clip(text: reason, maxChars: MaxResultChars), length: -1,
                            whole: false);
                        marked++;
                    }
            }

            return marked;
        }

        /// <summary>Forgets every record (a new task starts).</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
                _remembered.Clear();
                _retainedWhole.Clear();
                _wholeCount = 0;
                _retainedChars = 0;
                _receiptOrder.Clear();
                _observations.Clear();
                _progressCalls = 0;
                _writeProgressCalls = 0;
                _dropped = 0;
                _step = 0;
            }
        }

        /// <inheritdoc />
        public bool TryReplay(ToolCallJournalCall call, out string resultText)
        {
            resultText = "";
            if (call == null || !call.IsMutating || !ReplayAppliedChanges) return false;

            Entry applied = null;
            lock (_gate)
            {
                // WHY: compare the parts, not IdempotencyKey: that property concatenates the whole arguments.
                foreach (Entry entry in _entries)
                    if (entry.Step < _step && entry.IsApplied &&
                        string.Equals(a: entry.Call.ToolName, b: call.ToolName, comparisonType: StringComparison.Ordinal) &&
                        string.Equals(a: entry.Call.CanonicalArguments, b: call.CanonicalArguments,
                            comparisonType: StringComparison.Ordinal))
                        applied = entry;

                RetainedResult earlier;
                if (applied != null)
                {
                    earlier = applied.Held;
                    resultText = DescribeReplay(toolName: applied.Call.ToolName, step: applied.Step,
                        result: ForReplay(held: earlier), succeeded: applied.Outcome != SubAgentToolOutcome.Failed);
                }
                else if (_remembered.TryGetValue(key: Audit.AuditHash.Compute(input: call.IdempotencyKey), value: out RememberedChange kept) &&
                         kept.Step < _step && kept.IsCurrent)
                {
                    earlier = kept.Held;
                    resultText = DescribeReplay(toolName: call.ToolName, step: kept.Step, result: ForReplay(held: earlier),
                        succeeded: kept.Succeeded);
                }
                else
                {
                    return false;
                }

                Entry replayed = AddLocked(entry: new Entry(step: _step, call: call)
                {
                    Outcome = SubAgentToolOutcome.Replayed
                });
                SetResultLocked(entry: replayed, text: earlier.Text, length: earlier.Length, whole: false);
            }

            RaiseActivity(finished: true);
            return true;
        }

        /// <inheritdoc />
        public void CallStarted(ToolCallJournalCall call)
        {
            if (call == null) return;

            lock (_gate)
            {
                AddLocked(entry: new Entry(step: Math.Max(val1: 1, val2: _step), call: call));
            }

            RaiseActivity(finished: false);
        }

        /// <inheritdoc />
        public void CallFinished(ToolCallJournalCall call, string resultText, bool succeeded)
        {
            if (call == null) return;

            lock (_gate)
            {
                Entry entry = FindLocked(call: call) ?? AddLocked(entry: new Entry(step: Math.Max(val1: 1, val2: _step),
                    call: call));
                entry.Outcome = succeeded ? SubAgentToolOutcome.Succeeded : SubAgentToolOutcome.Failed;
                // WHY: a change keeps its whole result because TryReplay returns it as earlier_result instead of
                // WHY: running the call again; the retained budget bounds the memory all of them take.
                string trimmed = (resultText ?? "").Trim();
                SetResultLocked(entry: entry, text: trimmed, length: trimmed.Length, whole: call.IsMutating);
                bool wrote = string.Equals(a: call.ToolName, b: "execute_lua", comparisonType: StringComparison.Ordinal)
                    ? call.ObservedWorldChange
                    : call.IsMutating && (succeeded || entry.IsApplied);
                if (wrote || (succeeded && IsNewInformationLocked(call: call, text: resultText)))
                    _progressCalls++;
                if (wrote)
                    _writeProgressCalls++;
            }

            RaiseActivity(finished: true);
        }

        /// <inheritdoc />
        public void CallInterrupted(ToolCallJournalCall call, string reason)
        {
            if (call == null) return;

            lock (_gate)
            {
                Entry entry = FindLocked(call: call);
                if (entry == null || entry.Outcome != SubAgentToolOutcome.Running) return;

                entry.Outcome = SubAgentToolOutcome.Interrupted;
                SetResultLocked(entry: entry, text: Clip(text: reason, maxChars: MaxResultChars), length: -1,
                            whole: false);
            }

            RaiseActivity(finished: true);
        }

        /// <inheritdoc />
        public void SideEffectStarted(ToolCallJournalCall call, string source)
        {
            lock (_gate)
            {
                Entry entry = FindLocked(call: call);
                if (entry != null && entry.SideEffect == SubAgentSideEffect.None)
                    entry.SideEffect = SubAgentSideEffect.Started;
            }
        }

        /// <inheritdoc />
        public void SideEffectFinished(ToolCallJournalCall call, string source, bool completed)
        {
            lock (_gate)
            {
                Entry entry = FindLocked(call: call);
                if (entry == null) return;

                // WHY applied wins: one call may make several gated changes; once one is in the world the call
                // is not "nothing happened" any more, whatever a later one did.
                if (completed)
                    entry.SideEffect = SubAgentSideEffect.Applied;
                else if (entry.SideEffect != SubAgentSideEffect.Applied) entry.SideEffect = SubAgentSideEffect.Failed;
            }
        }

        /// <summary>
        /// The lines a continuation step reads: what the earlier steps of the task did, newest kept within
        /// <paramref name="maxChars"/>, each with what the model may and may not do about it. Empty when nothing was
        /// recorded.
        /// </summary>
        public string DescribeForContinuation(int maxChars)
        {
            List<RecapItem> items = new();
            int dropped;
            int invalidated = 0;
            bool replay = ReplayAppliedChanges;
            lock (_gate)
            {
                // WHY: only references and flags are taken under the lock; the lines, and any copy of a long
                // WHY: argument or result, are built after it.
                foreach (RememberedChange change in _remembered.Values)
                    if (!change.IsCurrent) invalidated++;
                dropped = _dropped;
                int number = _dropped;
                foreach (Entry entry in _entries)
                {
                    number++;
                    if (entry.Outcome == SubAgentToolOutcome.Replayed) continue;

                    items.Add(item: new RecapItem(number: number, entry: entry, replayable: replay));
                }
            }

            int budget = Math.Max(val1: 200, val2: maxChars);
            int lineCap = Math.Max(val1: MinRecapLineChars, val2: budget / 3 - 1);
            List<string> lines = new(capacity: items.Count);
            foreach (RecapItem item in items) lines.Add(item: DescribeRecapLine(item: item, lineCap: lineCap));
            if (lines.Count == 0 && dropped == 0) return "";

            // WHY: the head as well as the newest: a long task's later steps must still read how the job began, not
            // WHY: only its last few calls; a third of the budget keeps the first calls, the rest the newest. Every
            // WHY: line is cut to lineCap first, so one long call never pushes the earlier ones out.
            List<string> head = new();
            int headBudget = budget / 3;
            for (int i = 0; i < lines.Count && i < PinnedHeadRecords; i++)
            {
                if (i == 0 && lines[index: 0].Length + 1 > headBudget)
                    // WHY: the task's first call is never dropped; at a tiny budget it is cut to fit instead.
                    lines[index: 0] = lines[index: 0].Substring(startIndex: 0,
                        length: Math.Max(val1: 0, val2: headBudget - 2)) + "…";
                if (lines[index: i].Length + 1 > headBudget) break;

                head.Add(item: lines[index: i]);
                headBudget -= lines[index: i].Length + 1;
            }

            budget -= budget / 3 - headBudget;
            List<string> tail = new();
            for (int i = lines.Count - 1; i >= head.Count; i--)
            {
                if (lines[index: i].Length + 1 > budget) break;

                tail.Insert(index: 0, item: lines[index: i]);
                budget -= lines[index: i].Length + 1;
            }

            int between = lines.Count - head.Count - tail.Count + dropped;
            StringBuilder text = new();
            if (invalidated > 0)
                text.Append(value: "[").Append(value: invalidated)
                    .Append(value: " earlier changes were undone or the world was replaced. Inspect before repeating.]\n");
            if (head.Count > 0) text.Append(value: string.Join(separator: "\n", values: head)).Append(value: '\n');
            if (between > 0)
                text.Append(value: "[").Append(value: between)
                    .Append(value: head.Count > 0 ? " calls in between are not listed]\n" : " earlier calls are not listed]\n");

            text.Append(value: string.Join(separator: "\n", values: tail));
            return text.ToString().TrimEnd();
        }

        /// <summary>A one-line summary for a report to the lead: <c>4 tool calls done (3 world changes)</c>.</summary>
        public string Summarize()
        {
            int done = 0;
            int changes = 0;
            int interrupted = 0;
            lock (_gate)
            {
                done = _dropped;
                foreach (RememberedChange change in _remembered.Values)
                    if (change.IsCurrent) changes++;
                foreach (Entry entry in _entries)
                {
                    if (entry.Outcome == SubAgentToolOutcome.Succeeded) done++;
                    if (entry.Outcome == SubAgentToolOutcome.Interrupted) interrupted++;
                    if (entry.IsApplied) changes++;
                }
            }

            if (done == 0 && interrupted == 0) return "no tool call finished";

            string text = done + (done == 1 ? " tool call done" : " tool calls done");
            if (changes > 0) text += " (" + changes + (changes == 1 ? " world change)" : " world changes)");
            if (interrupted > 0) text += ", " + interrupted + " interrupted";

            return text;
        }

        internal static string Clip(string text, int maxChars)
        {
            string value = (text ?? "").Trim();
            if (value.Length <= maxChars) return value;

            return value.Substring(startIndex: 0, length: Math.Max(val1: 0, val2: maxChars - 3)) + "...";
        }

        /// <summary>
        /// One recap line within <paramref name="lineCap"/> characters: the arguments of a change whole when they fit,
        /// else a preview naming what it left out; the result as a preview whose note says how to get the rest.
        /// </summary>
        private static string DescribeRecapLine(RecapItem item, int lineCap)
        {
            int resultCap = Math.Min(val1: MaxResultChars, val2: Math.Max(val1: 40, val2: lineCap / 3));
            string prefix = item.Number + ". " + item.ToolName;
            string step = " (step " + item.Step + ")";
            string status = RecapStatus(item: item, resultCap: resultCap, argumentsWhole: true);
            int allowance = ArgumentAllowance(lineCap: lineCap, prefix: prefix, step: step, status: status);
            if (item.Arguments.Length > allowance)
            {
                // WHY: the replay hint needs the exact arguments; once they are cut the hint is not offered.
                status = RecapStatus(item: item, resultCap: resultCap, argumentsWhole: false);
                allowance = ArgumentAllowance(lineCap: lineCap, prefix: prefix, step: step, status: status);
            }

            string arguments = item.Arguments.Length == 0
                ? ""
                : " " + Bounded(text: item.Arguments, length: item.Arguments.Length,
                    maxChars: item.IsMutating ? allowance : Math.Min(val1: MaxArgumentChars, val2: allowance),
                    note: "");
            return prefix + arguments + step + status;
        }

        private static int ArgumentAllowance(int lineCap, string prefix, string step, string status)
        {
            return Math.Max(val1: 40, val2: lineCap - prefix.Length - step.Length - status.Length - 1);
        }

        private static string RecapStatus(RecapItem item, int resultCap, bool argumentsWhole)
        {
            if (item.WasApplied && !item.IsApplied)
                return " no longer applied (undone or world replaced); inspect before repeating.";

            switch (item.Outcome)
            {
                case SubAgentToolOutcome.Succeeded:
                    return (item.IsMutating ? " done, its change is in the world: " : " done: ") +
                           RecapResult(item: item, resultCap: resultCap, argumentsWhole: argumentsWhole);
                case SubAgentToolOutcome.Failed:
                    return " failed: " + RecapResult(item: item, resultCap: resultCap, argumentsWhole: argumentsWhole);
                default:
                    return " was interrupted (" + item.Result + "); " + DescribeInterruption(item: item);
            }
        }

        private static string RecapResult(RecapItem item, int resultCap, bool argumentsWhole)
        {
            string hint = !item.IsMutating
                ? "; repeat this read-only call for the whole answer"
                : item.Replayable && argumentsWhole
                    ? "; repeat this exact call to read the whole earlier result, it is not applied again"
                    : "";
            return item.Evicted
                ? Bounded(text: item.Result, length: Math.Max(val1: item.ResultLength, val2: item.Result.Length + 1),
                    maxChars: resultCap, note: "; evicted from the task journal, inspect the world")
                : Bounded(text: item.Result, length: item.ResultLength, maxChars: resultCap, note: hint);
        }

        /// <summary>
        /// The head of <paramref name="text"/> (whose original length is <paramref name="length"/>) and a note with the
        /// characters left out, together within <paramref name="maxChars"/> (the note counts inside it); copies only
        /// the head.
        /// </summary>
        private static string Bounded(string text, int length, int maxChars, string note)
        {
            string value = text ?? "";
            int original = Math.Max(val1: length, val2: value.Length);
            if (original <= maxChars && value.Length == original) return value;

            string extra = note ?? "";
            int noteLength = 12 + original.ToString(provider: System.Globalization.CultureInfo.InvariantCulture).Length +
                             extra.Length;
            int keep = Math.Min(val1: Math.Max(val1: 0, val2: maxChars - noteLength), val2: value.Length);
            if (keep > 0 && char.IsHighSurrogate(c: value[index: keep - 1])) keep--;
            return value.Substring(startIndex: 0, length: keep) + "...[+" + (original - keep) + " chars" + extra + "]";
        }

        /// <summary>The earlier result a replay hands back: whole when retained, else its head and why it is cut.</summary>
        private static string ForReplay(RetainedResult held)
        {
            if (held.Whole || held.Text.Length >= held.Length) return held.Text;

            return held.Evicted
                ? held.Text + EvictedNote
                : held.Text + "...[+" + (held.Length - held.Text.Length) + " chars]";
        }

        private void SetResultLocked(Entry entry, string text, int length, bool whole)
        {
            RetainedResult held = entry.Held;
            if (held.Whole)
            {
                held.Whole = false;
                _wholeCount--;
            }

            string value = text ?? "";
            held.Length = length < 0 ? value.Length : length;
            held.Evicted = false;
            if (!whole)
            {
                // WHY: a result nobody replays keeps only its head; the original length names what it left out.
                SetTextLocked(held: held,
                    text: value.Length <= MaxResultChars ? value : value.Substring(startIndex: 0, length: MaxResultChars));
                return;
            }

            held.Whole = true;
            _wholeCount++;
            SetTextLocked(held: held, text: value);
            _retainedWhole.Enqueue(item: held);
            EvictOverBudgetLocked();
        }

        // WHY: a whole result and everything a receipt holds are counted; the head of a live record's cut result is
        // WHY: not, because MaxRecords already bounds it (64 x 240 characters) while receipts have no count limit.
        private void SetTextLocked(RetainedResult held, string text)
        {
            held.Text = text ?? "";
            RecountLocked(held: held);
        }

        private void RecountLocked(RetainedResult held)
        {
            _retainedChars -= held.CountedChars;
            held.CountedChars = held.Whole || held.Receipt ? held.Text.Length : 0;
            _retainedChars += held.CountedChars;
        }

        private void ReleaseLocked(RetainedResult held)
        {
            if (held == null) return;

            if (held.Whole)
            {
                held.Whole = false;
                _wholeCount--;
            }

            held.Receipt = false;
            SetTextLocked(held: held, text: "");
        }

        private void EvictOverBudgetLocked()
        {
            if (_retainedBudget > 0)
            {
                while (_retainedChars > _retainedBudget && _retainedWhole.Count > 0)
                {
                    RetainedResult oldest = _retainedWhole.Dequeue();
                    if (!oldest.Whole) continue;

                    CutLocked(held: oldest, evicted: true);
                }

                // WHY: with no whole result left, the oldest receipts go: a receipt is bounded, but their number is
                // WHY: not, and the budget is a hard cap on what one task's journal holds.
                while (_retainedChars > _retainedBudget && _receiptOrder.Count > 0)
                {
                    (string key, long sequence) = _receiptOrder.Dequeue();
                    if (!_remembered.TryGetValue(key: key, value: out RememberedChange oldest) ||
                        oldest.Sequence != sequence) continue;

                    _remembered.Remove(key: key);
                    ForgetReceiptLocked(key: key, receipt: oldest);
                }
            }

            CompactQueueLocked();
        }

        private void ForgetReceiptLocked(string key, RememberedChange receipt)
        {
            _retainedChars -= key.Length + receipt.ArgumentPreview.Length;
            ReleaseLocked(held: receipt.Held);
        }

        private void CutLocked(RetainedResult held, bool evicted)
        {
            if (held == null || !held.Whole) return;

            _wholeCount--;
            held.Whole = false;
            held.Evicted = evicted && held.Text.Length > MaxResultChars;
            SetTextLocked(held: held,
                text: held.Text.Length > MaxResultChars ? held.Text.Substring(startIndex: 0, length: MaxResultChars) : held.Text);
        }

        // WHY: released results stay in the queue until they are dequeued; past twice the live count (plus slack) the
        // WHY: queue is rebuilt, so dropped failures and replaced receipts never accumulate there.
        private void CompactQueueLocked()
        {
            if (_retainedWhole.Count <= 2 * _wholeCount + MaxRecords) return;

            int count = _retainedWhole.Count;
            for (int i = 0; i < count; i++)
            {
                RetainedResult held = _retainedWhole.Dequeue();
                if (held.Whole) _retainedWhole.Enqueue(item: held);
            }

            if (_receiptOrder.Count <= 2 * _remembered.Count + MaxRecords) return;

            count = _receiptOrder.Count;
            for (int i = 0; i < count; i++)
            {
                (string key, long sequence) = _receiptOrder.Dequeue();
                if (_remembered.TryGetValue(key: key, value: out RememberedChange receipt) && receipt.Sequence == sequence)
                    _receiptOrder.Enqueue(item: (key, sequence));
            }
        }

        private static string DescribeInterruption(RecapItem item)
        {
            switch (item.SideEffect)
            {
                case SubAgentSideEffect.Applied:
                    return "its change IS in the world, only its result was lost: do not repeat it.";
                case SubAgentSideEffect.Started:
                    return "its change was being applied when it stopped: check the world before you repeat it.";
                case SubAgentSideEffect.Failed:
                    return "its change failed and nothing was applied: repeat it if it is still needed.";
                default:
                    return item.IsMutating
                        ? "no world change was reported for it: check the world before you repeat it."
                        : "run it again if you still need its answer.";
            }
        }

        private static string DescribeReplay(string toolName, int step, string result, bool succeeded)
        {
            return JsonConvert.SerializeObject(value: new JObject
            {
                [propertyName: "ok"] = succeeded,
                [propertyName: "application_status"] = succeeded ? "applied" : "partial",
                [propertyName: "replayed"] = true,
                [propertyName: "tool"] = toolName,
                [propertyName: "message"] =
                    succeeded
                        ? "This exact change was already applied in step " + step + " of this task and was NOT " +
                          "applied again. Continue with the next part of the job."
                        : "This call left changes in step " + step + " and was not repeated. Inspect the earlier result.",
                [propertyName: "earlier_result"] = result
            }, formatting: Formatting.None);
        }

        private bool IsNewInformationLocked(ToolCallJournalCall call, string text)
        {
            string arguments = call.CanonicalArguments;
            if (call.ToolName == JobsLlmTool.ToolName)
            {
                try
                {
                    JObject result = JObject.Parse(json: text ?? "");
                    result.Remove(propertyName: "jobs");
                    result.Remove(propertyName: "progress");
                    result.Remove(propertyName: "news");
                    arguments = result.Value<string>(key: "job") ?? "";
                    text = result.ToString(formatting: Formatting.None);
                }
                catch (JsonException)
                {
                    return false;
                }
            }

            string key = Audit.AuditHash.Compute(input: call.ToolName + "(" + arguments + ")");
            string value = Audit.AuditHash.Compute(input: text);
            if (_observations.TryGetValue(key: key, value: out string previous) && previous == value) return false;
            _observations[key: key] = value;
            return true;
        }

        private Entry FindLocked(ToolCallJournalCall call)
        {
            if (call == null) return null;

            for (int i = _entries.Count - 1; i >= 0; i--)
                if (ReferenceEquals(objA: _entries[index: i].Call, objB: call))
                    return _entries[index: i];

            return null;
        }

        private Entry AddLocked(Entry entry)
        {
            _entries.Add(item: entry);
            _retainedChars += entry.ArgumentChars;
            if (_entries.Count > MaxRecords)
                for (int i = Math.Min(val1: PinnedHeadRecords, val2: _entries.Count - 1); i < _entries.Count; i++)
                    if (_entries[index: i].Outcome != SubAgentToolOutcome.Running)
                    {
                        Entry gone = _entries[index: i];
                        _entries.RemoveAt(index: i);
                        _retainedChars -= gone.ArgumentChars;
                        if (gone.WasApplied) RememberLocked(entry: gone);
                        else ReleaseLocked(held: gone.Held);
                        _dropped++;
                        break;
                    }

            EvictOverBudgetLocked();
            return entry;
        }

        /// <summary>
        /// Keeps the replay answer of an applied change whose full record is dropped: the result (whole while the
        /// budget allows), a hash key and a bounded argument preview. The call and its arguments are not kept.
        /// </summary>
        private void RememberLocked(Entry entry)
        {
            string key = Audit.AuditHash.Compute(input: entry.Call.IdempotencyKey);
            if (_remembered.TryGetValue(key: key, value: out RememberedChange replaced))
            {
                _remembered.Remove(key: key);
                if (ReferenceEquals(objA: replaced.Held, objB: entry.Held))
                    _retainedChars -= key.Length + replaced.ArgumentPreview.Length;
                else
                    ForgetReceiptLocked(key: key, receipt: replaced);
            }

            string arguments = entry.Call.CanonicalArguments ?? "";
            string preview = Bounded(text: arguments, length: arguments.Length, maxChars: MaxArgumentChars, note: "");
            _retainedChars += key.Length + preview.Length;
            entry.Held.Receipt = true;
            RecountLocked(held: entry.Held);
            long sequence = ++_receiptSequence;
            _remembered[key: key] = new RememberedChange(step: entry.Step, argumentPreview: preview, held: entry.Held,
                isCurrent: entry.Call.EffectsAreCurrent, succeeded: entry.Outcome != SubAgentToolOutcome.Failed,
                sequence: sequence);
            _receiptOrder.Enqueue(item: (key, sequence));
        }

        private readonly struct RememberedChange
        {
            public RememberedChange(int step, string argumentPreview, RetainedResult held, Func<bool> isCurrent,
                bool succeeded, long sequence)
            {
                Step = step;
                ArgumentPreview = argumentPreview ?? "";
                Held = held;
                _isCurrent = isCurrent;
                Succeeded = succeeded;
                Sequence = sequence;
            }

            public long Sequence { get; }

            private readonly Func<bool> _isCurrent;
            public int Step { get; }
            public string ArgumentPreview { get; }
            public RetainedResult Held { get; }
            public bool Succeeded { get; }
            public bool IsCurrent => _isCurrent?.Invoke() ?? true;
        }

        /// <summary>A result the journal keeps: whole (counted in the budget) or its head with the original length.</summary>
        private sealed class RetainedResult
        {
            public string Text = "";
            public int Length;
            public bool Whole;
            public bool Evicted;
            public bool Receipt;
            public int CountedChars;
        }

        /// <summary>What one recap line needs, read under the lock; the line itself is built after it.</summary>
        private readonly struct RecapItem
        {
            public RecapItem(int number, Entry entry, bool replayable)
            {
                Number = number;
                ToolName = entry.Call.ToolName ?? "";
                Arguments = entry.Call.CanonicalArguments ?? "";
                IsMutating = entry.Call.IsMutating;
                Step = entry.Step;
                Outcome = entry.Outcome;
                SideEffect = entry.SideEffect;
                WasApplied = entry.WasApplied;
                IsApplied = entry.IsApplied;
                Result = entry.Held.Text;
                ResultLength = entry.Held.Length;
                Evicted = entry.Held.Evicted;
                Replayable = replayable && IsApplied;
            }

            public int Number { get; }
            public string ToolName { get; }
            public string Arguments { get; }
            public bool IsMutating { get; }
            public int Step { get; }
            public SubAgentToolOutcome Outcome { get; }
            public SubAgentSideEffect SideEffect { get; }
            public bool WasApplied { get; }
            public bool IsApplied { get; }
            public string Result { get; }
            public int ResultLength { get; }
            public bool Evicted { get; }
            public bool Replayable { get; }
        }

        private void RaiseActivity(bool finished)
        {
            Action<bool> handlers = Activity;
            if (handlers == null) return;

            try
            {
                handlers(obj: finished);
            }
            catch (Exception)
            {
                // WHY: the journal is called from inside the tool policy; a listener fault must not fail the call.
            }
        }

        private sealed class Entry
        {
            public Entry(int step, ToolCallJournalCall call)
            {
                Step = step;
                Call = call;
            }

            public readonly int Step;
            public readonly ToolCallJournalCall Call;
            public SubAgentToolOutcome Outcome = SubAgentToolOutcome.Running;
            public SubAgentSideEffect SideEffect;
            public readonly RetainedResult Held = new();

            public int ArgumentChars => Call.CanonicalArguments?.Length ?? 0;

            public bool WasApplied => Call.IsMutating && (Outcome == SubAgentToolOutcome.Succeeded ||
                                                          SideEffect == SubAgentSideEffect.Applied);

            public bool IsApplied => WasApplied && (Call.EffectsAreCurrent?.Invoke() ?? true);

            public SubAgentToolRecord ToRecord()
            {
                return new SubAgentToolRecord(step: Step, toolName: Call.ToolName,
                    arguments: Clip(text: Call.CanonicalArguments, maxChars: MaxArgumentChars), outcome: Outcome,
                    sideEffect: SideEffect, result: Held.Whole ? Held.Text : ForReplay(held: Held),
                    isMutating: Call.IsMutating, isApplied: IsApplied);
            }
        }
    }
}
