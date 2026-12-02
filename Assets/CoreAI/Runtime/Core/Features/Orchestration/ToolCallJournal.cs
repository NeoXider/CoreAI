using System;
using System.Threading;

namespace CoreAI.Ai
{
    /// <summary>One tool call as a <see cref="IToolCallJournal"/> sees it, including observed world changes.</summary>
    public sealed class ToolCallJournalCall
    {
        /// <summary>Creates a call record.</summary>
        /// <param name="traceId">Trace of the request whose tool loop runs the call.</param>
        /// <param name="callId">Provider call id; may be empty.</param>
        /// <param name="toolName">Canonical tool name.</param>
        /// <param name="canonicalArguments">Arguments as key-sorted JSON; empty for none.</param>
        /// <param name="isMutating">True when the tool changes state (<see cref="ILlmTool.IsMutating"/> or a built-in mutating name).</param>
        public ToolCallJournalCall(string traceId, string callId, string toolName, string canonicalArguments,
            bool isMutating)
        {
            TraceId = traceId ?? "";
            CallId = callId ?? "";
            ToolName = toolName ?? "";
            CanonicalArguments = canonicalArguments ?? "";
            IsMutating = isMutating;
        }

        /// <summary>Trace of the request whose tool loop runs the call.</summary>
        public string TraceId { get; }

        /// <summary>Provider call id; may be empty.</summary>
        public string CallId { get; }

        /// <summary>Canonical tool name.</summary>
        public string ToolName { get; }

        /// <summary>Arguments as key-sorted JSON; empty for none.</summary>
        public string CanonicalArguments { get; }

        /// <summary>True when the tool changes state.</summary>
        public bool IsMutating { get; }

        /// <summary>
        /// The call's idempotency key: tool name and canonical arguments. Two calls with the same key ask for the
        /// same change, whichever model request or step issued them.
        /// </summary>
        public string IdempotencyKey => ToolName + "(" + CanonicalArguments + ")";

        private readonly object _effectsGate = new();
        private Func<bool> _effectsAreCurrent;
        private int _observedWorldChange;

        internal bool ObservedWorldChange => Volatile.Read(location: ref _observedWorldChange) != 0;

        internal void RecordWorldChange() => Volatile.Write(location: ref _observedWorldChange, value: 1);

        internal Func<bool> EffectsAreCurrent
        {
            get { lock (_effectsGate) return _effectsAreCurrent; }
        }

        internal void TrackAppliedEffect(Func<bool> isCurrent)
        {
            if (isCurrent == null) return;
            lock (_effectsGate)
            {
                Func<bool> previous = _effectsAreCurrent;
                _effectsAreCurrent = previous == null ? isCurrent : () => previous() && isCurrent();
            }
        }
    }

    /// <summary>
    /// Receives every tool call of the requests that run inside a <see cref="ToolCallJournalScope"/>: the tool policy
    /// reports each call as it starts and ends, and a world layer (for example the mods package's mutation gate)
    /// reports the side effects of the call that is running. A resumable task keeps one journal across its steps,
    /// so it knows exactly which of its calls completed, which never ran and which were interrupted, and it may
    /// answer a repeated change itself instead of applying it twice (<see cref="TryReplay"/>).
    /// <para>
    /// Every member may be called on any thread and must be quick and must not throw; a throw is contained by the
    /// caller and never changes the call.
    /// </para>
    /// </summary>
    public interface IToolCallJournal
    {
        /// <summary>
        /// Called before a mutating call runs. Return true with <paramref name="resultText"/> to answer the call
        /// without running it (its change is already applied); false runs it.
        /// </summary>
        bool TryReplay(ToolCallJournalCall call, out string resultText);

        /// <summary>The call's body is about to run.</summary>
        void CallStarted(ToolCallJournalCall call);

        /// <summary>The call's body returned (or threw) with <paramref name="resultText"/>.</summary>
        void CallFinished(ToolCallJournalCall call, string resultText, bool succeeded);

        /// <summary>
        /// The call's body did not return: its own timeout abandoned it or the request was cancelled while it ran.
        /// Its outcome is unknown unless a side-effect report says otherwise.
        /// </summary>
        void CallInterrupted(ToolCallJournalCall call, string reason);

        /// <summary>A world change of the running call started (<paramref name="source"/> names who reports it).</summary>
        void SideEffectStarted(ToolCallJournalCall call, string source);

        /// <summary>
        /// A world change of the running call ended: <paramref name="completed"/> true when it ran to the end and is
        /// in the world, false when it threw.
        /// </summary>
        void SideEffectFinished(ToolCallJournalCall call, string source, bool completed);
    }

    /// <summary>
    /// The execution-flow scope that connects a resumable task's <see cref="IToolCallJournal"/> to the tool policy and
    /// to the world layer. The task enters it around one of its steps (<see cref="Enter"/>); the tool policy marks
    /// the call whose body runs (<see cref="EnterCall"/>); a world layer reports the side effects of that call
    /// (<see cref="ReportSideEffectStarted"/>, <see cref="ReportSideEffectFinished"/>).
    /// <para>
    /// WHY <see cref="AsyncLocal{T}"/>: it flows from the task's step into the request it starts, into every tool
    /// body that request invokes and into the world change that body makes, through every await, on every platform
    /// including the single-threaded WebGL player; a sibling task or the lead never sees another task's journal.
    /// Outside a scope every member is a no-op, so a request that is not a resumable task pays nothing.
    /// </para>
    /// </summary>
    public static class ToolCallJournalScope
    {
        private static readonly AsyncLocal<IToolCallJournal> CurrentJournal = new();
        private static readonly AsyncLocal<ToolCallJournalCall> RunningCall = new();

        /// <summary>The journal of the current execution flow; null outside a scope.</summary>
        public static IToolCallJournal Current => CurrentJournal.Value;

        internal static bool IsInvocationRetired => CurrentJournal.Value is IToolCallStepLifetime { IsRetired: true };

        internal static IToolCallJournal JournalForBackgroundWork =>
            CurrentJournal.Value is IToolCallStepLifetime step ? step.ActiveJournal : CurrentJournal.Value;

        /// <summary>The call whose body runs in the current execution flow; null when none.</summary>
        public static ToolCallJournalCall CurrentCall => RunningCall.Value;

        /// <summary>
        /// Makes <paramref name="journal"/> the journal of the rest of the calling async method's flow, until the
        /// returned handle is disposed.
        /// </summary>
        public static IDisposable Enter(IToolCallJournal journal)
        {
            IToolCallJournal previous = CurrentJournal.Value;
            CurrentJournal.Value = journal;
            return new Restore(restore: () => CurrentJournal.Value = previous);
        }

        /// <summary>Marks <paramref name="call"/> as the call whose body runs in the rest of the calling flow.</summary>
        public static IDisposable EnterCall(ToolCallJournalCall call)
        {
            ToolCallJournalCall previous = RunningCall.Value;
            RunningCall.Value = call;
            return new Restore(restore: () => RunningCall.Value = previous);
        }

        /// <summary>Reports that a world change of the running call started; nothing outside a scope.</summary>
        public static void ReportSideEffectStarted(string source)
        {
            IToolCallJournal journal = CurrentJournal.Value;
            ToolCallJournalCall call = RunningCall.Value;
            if (journal == null || call == null) return;

            try
            {
                journal.SideEffectStarted(call: call, source: source ?? "");
            }
            catch (Exception)
            {
                // WHY: a journal fault must never fail the world change that reports to it.
            }
        }

        /// <summary>Reports that a world change of the running call ended; nothing outside a scope.</summary>
        public static void ReportSideEffectFinished(string source, bool completed)
        {
            IToolCallJournal journal = CurrentJournal.Value;
            ToolCallJournalCall call = RunningCall.Value;
            if (journal == null || call == null) return;

            try
            {
                journal.SideEffectFinished(call: call, source: source ?? "", completed: completed);
            }
            catch (Exception)
            {
                // WHY: a journal fault must never fail the world change that reports to it.
            }
        }

        /// <summary>Registers a live effect that a host can invalidate when it is undone or replaced.</summary>
        public static void TrackAppliedEffect(Func<bool> isCurrent)
        {
            if (CurrentJournal.Value != null) RunningCall.Value?.TrackAppliedEffect(isCurrent: isCurrent);
        }

        /// <summary>Reports an observed world change of the current call. Successful no-op calls do not report one.</summary>
        public static void ReportWorldChange() => RunningCall.Value?.RecordWorldChange();

        private sealed class Restore : IDisposable
        {
            private Action _restore;

            public Restore(Action restore)
            {
                _restore = restore;
            }

            public void Dispose()
            {
                Interlocked.Exchange(location1: ref _restore, value: null)?.Invoke();
            }
        }
    }

    internal interface IToolCallStepLifetime
    {
        bool IsRetired { get; }
        IToolCallJournal ActiveJournal { get; }
    }
}
