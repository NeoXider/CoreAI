using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>The question channel for one player chat surface.</summary>
    public interface IAskUserSession
    {
        /// <summary>Whether to include the tool on new turns.</summary>
        bool Enabled { get; set; }

        /// <summary>The batch waiting for the player, if any.</summary>
        AskUserBatch Current { get; }

        /// <summary>Reports a new batch before its updates or terminal events.</summary>
        event Action<AskUserBatch> Opened;

        /// <summary>Reports progress or rejected input while the batch is open.</summary>
        event Action<AskUserBatch> Changed;

        /// <summary>Reports that all questions in the batch were answered.</summary>
        event Action<AskUserBatch> Answered;

        /// <summary>Reports that the batch was declined or the turn was cancelled.</summary>
        event Action<AskUserBatch> Cancelled;

        /// <summary>Reports completion, dismissal or turn cancellation.</summary>
        event Action<AskUserBatch> Closed;

        /// <summary>Opens a batch and waits for its result.</summary>
        Task<string> AskAsync(AskUserBatch batch, LlmRequestProgress progress, CancellationToken cancellationToken);

        /// <summary>Submits one or more of the question's option labels.</summary>
        bool TrySelect(AskUserBatch batch, int questionIndex, IReadOnlyList<string> labels);

        /// <summary>Answers the first unanswered question in the given batch.</summary>
        bool TrySubmitText(AskUserBatch batch, string text);

        /// <summary>Dismisses the remainder of the given batch.</summary>
        bool TryDecline(AskUserBatch batch);
    }

    /// <summary>An option displayed to the player.</summary>
    public sealed class AskUserOption
    {
        internal AskUserOption(string label, string description)
        {
            Label = label;
            Description = description;
        }

        public string Label { get; }
        public string Description { get; }
    }

    /// <summary>A player decision with either listed choices or a free-text answer.</summary>
    public sealed class AskUserQuestion
    {
        internal AskUserQuestion(string header, string question, AskUserOption[] options, bool multiSelect)
        {
            Header = header;
            Question = question;
            Options = Array.AsReadOnly(array: options);
            MultiSelect = multiSelect;
        }

        public string Header { get; }
        public string Question { get; }
        public IReadOnlyList<AskUserOption> Options { get; }
        public bool MultiSelect { get; }
    }

    /// <summary>A recorded selection or free-text answer.</summary>
    public sealed class AskUserAnswer
    {
        internal AskUserAnswer(string[] selected, string text)
        {
            Selected = Array.AsReadOnly(array: selected);
            Text = text;
        }

        public IReadOnlyList<string> Selected { get; }
        public string Text { get; }
    }

    /// <summary>A single tool call and its answers, in display order.</summary>
    public sealed class AskUserBatch
    {
        private readonly AskUserAnswer[] _answers;
        private readonly LlmToolResultBudget _budget;
        private static readonly AskUserAnswer MinimumAnswer = new(selected: Array.Empty<string>(), text: ".");
        private int _closed;
        private int _declined;
        private string _submissionError = "";

        internal AskUserBatch(AskUserQuestion[] questions, LlmToolResultBudget budget = null)
        {
            Questions = Array.AsReadOnly(array: questions);
            _answers = new AskUserAnswer[questions.Length];
            _budget = budget;
        }

        public string Id { get; } = Guid.NewGuid().ToString(format: "N");
        public IReadOnlyList<AskUserQuestion> Questions { get; }
        public bool IsClosed => Volatile.Read(location: ref _closed) != 0;
        public bool Declined => Volatile.Read(location: ref _declined) != 0;
        public string SubmissionError => Volatile.Read(location: ref _submissionError);
        public AskUserAnswer GetAnswer(int questionIndex) => Volatile.Read(location: ref _answers[questionIndex]);

        /// <summary>The next question to receive typed text, or -1 when every question is answered.</summary>
        public int FirstUnanswered
        {
            get
            {
                for (int i = 0; i < _answers.Length; i++)
                    if (GetAnswer(questionIndex: i) == null) return i;
                return -1;
            }
        }

        internal void Record(int index, AskUserAnswer answer)
        {
            SetSubmissionError(error: "");
            Volatile.Write(location: ref _answers[index], value: answer);
        }

        internal void SetSubmissionError(string error) =>
            Volatile.Write(location: ref _submissionError, value: error);

        internal void Close(bool declined)
        {
            Volatile.Write(location: ref _declined, value: declined ? 1 : 0);
            Volatile.Write(location: ref _closed, value: 1);
        }

        internal bool FitsConversation => _budget == null ||
            (_budget.Fits(text: BuildResult(declined: true)) &&
             _budget.Fits(text: BuildResult(declined: false, reserveUnanswered: true)));

        internal bool FitsAnswer(int index, AskUserAnswer answer)
        {
            if (_budget == null) return true;
            if (!_budget.Fits(text: BuildResult(declined: false, candidateIndex: index, candidate: answer,
                    reserveUnanswered: true)))
                return false;

            for (int i = 0; i < _answers.Length; i++)
                if (i != index && _answers[i] == null)
                    return _budget.Fits(text: BuildResult(declined: true, candidateIndex: index, candidate: answer));
            return true;
        }

        internal string Result() => BuildResult(declined: Declined);

        private string BuildResult(bool declined, int candidateIndex = -1, AskUserAnswer candidate = null,
            bool reserveUnanswered = false)
        {
            JArray answers = new();
            for (int i = 0; i < Questions.Count; i++)
            {
                AskUserAnswer answer = i == candidateIndex ? candidate : GetAnswer(questionIndex: i);
                if (reserveUnanswered) answer ??= MinimumAnswer;
                if (answer == null) continue;
                JArray selected = new();
                foreach (string label in answer.Selected) selected.Add(item: label);
                answers.Add(item: new JObject
                {
                    ["header"] = Questions[i].Header,
                    ["selected"] = selected,
                    ["text"] = answer.Text
                });
            }

            JObject result = new() { ["answers"] = answers };
            if (declined) result["declined"] = true;
            return result.ToString(formatting: Newtonsoft.Json.Formatting.None);
        }
    }

    /// <summary>The default question channel. Each chat instance owns its own session.</summary>
    public sealed class AskUserSession : IAskUserSession
    {
        /// <summary>Maximum UTF-16 length of a trimmed free-text answer.</summary>
        public const int MaxTextLength = 2000;

        private readonly object _gate = new();
        private readonly Queue<Action> _notifications = new();
        private Pending _pending;
        private bool _dispatching;

        public bool Enabled { get; set; } = true;
        public AskUserBatch Current => Volatile.Read(location: ref _pending)?.Batch;
        public event Action<AskUserBatch> Opened;
        public event Action<AskUserBatch> Changed;
        public event Action<AskUserBatch> Answered;
        public event Action<AskUserBatch> Cancelled;
        public event Action<AskUserBatch> Closed;

        public async Task<string> AskAsync(AskUserBatch batch, LlmRequestProgress progress,
            CancellationToken cancellationToken)
        {
            if (batch == null) throw new ArgumentNullException(paramName: nameof(batch));
            cancellationToken.ThrowIfCancellationRequested();
            Pending pending = new(batch: batch, cancellationToken: cancellationToken);
            using CancellationTokenRegistration registration = cancellationToken.Register(
                callback: () => Cancel(pending: pending));
            using IDisposable pause = progress?.SuspendIdleDeadline();
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_pending != null) return "Error: ask_user already has questions awaiting an answer.";
                Volatile.Write(location: ref _pending, value: pending);
                EnqueueLocked(listeners: Opened, batch: batch);
            }

            Dispatch();
            return await pending.Completion.Task;
        }

        public bool TrySelect(AskUserBatch batch, int questionIndex, IReadOnlyList<string> labels)
        {
            if (batch == null || labels == null || labels.Count == 0 ||
                questionIndex < 0 || questionIndex >= batch.Questions.Count) return false;

            AskUserQuestion question = batch.Questions[questionIndex];
            if (labels.Count > question.Options.Count || (!question.MultiSelect && labels.Count != 1)) return false;

            string[] selected = new string[labels.Count];
            int count = 0;
            foreach (AskUserOption option in question.Options)
                for (int i = 0; i < labels.Count; i++)
                    if (string.Equals(a: labels[i], b: option.Label, comparisonType: StringComparison.Ordinal))
                    {
                        selected[count++] = option.Label;
                        break;
                    }

            return count == labels.Count &&
                   Record(batch: batch, index: questionIndex, answer: new AskUserAnswer(selected: selected, text: null));
        }

        public bool TrySubmitText(AskUserBatch batch, string text)
        {
            if (batch == null || string.IsNullOrWhiteSpace(value: text)) return false;

            string trimmed = text.Trim();
            if (trimmed.Length > MaxTextLength)
            {
                lock (_gate)
                {
                    if (!CanAcceptLocked(batch: batch)) return false;
                    batch.SetSubmissionError(error: $"Answer must be {MaxTextLength} characters or fewer.");
                    EnqueueLocked(listeners: Changed, batch: batch);
                }

                Dispatch();
                return false;
            }

            return Record(batch: batch, index: -1,
                answer: new AskUserAnswer(selected: Array.Empty<string>(), text: trimmed));
        }

        public bool TryDecline(AskUserBatch batch)
        {
            lock (_gate)
            {
                if (!CanAcceptLocked(batch: batch)) return false;
                CloseLocked(pending: _pending, declined: true, cancelled: false);
            }

            Dispatch();
            return true;
        }

        private bool Record(AskUserBatch batch, int index, AskUserAnswer answer)
        {
            bool accepted;
            lock (_gate)
            {
                if (!CanAcceptLocked(batch: batch)) return false;
                if (index < 0) index = batch.FirstUnanswered;
                if (index < 0 || batch.GetAnswer(questionIndex: index) != null) return false;

                accepted = batch.FitsAnswer(index: index, answer: answer);
                if (accepted)
                    batch.Record(index: index, answer: answer);
                else
                    batch.SetSubmissionError(error: "Answer is too long for this conversation, please shorten it");

                if (accepted && batch.FirstUnanswered < 0)
                    CloseLocked(pending: _pending, declined: false, cancelled: false);
                else
                    EnqueueLocked(listeners: Changed, batch: batch);
            }

            Dispatch();
            return accepted;
        }

        private bool CanAcceptLocked(AskUserBatch batch) =>
            _pending != null && ReferenceEquals(objA: _pending.Batch, objB: batch) &&
            !_pending.CancellationToken.IsCancellationRequested;

        private void Cancel(Pending pending)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(objA: _pending, objB: pending)) return;
                CloseLocked(pending: pending, declined: false, cancelled: true);
            }

            Dispatch();
        }

        private void CloseLocked(Pending pending, bool declined, bool cancelled)
        {
            AskUserBatch batch = pending.Batch;
            batch.Close(declined: declined);
            Volatile.Write(location: ref _pending, value: null);
            EnqueueLocked(listeners: cancelled || declined ? Cancelled : Answered, batch: batch);
            EnqueueLocked(listeners: Closed, batch: batch);
            _notifications.Enqueue(item: () =>
            {
                if (cancelled) pending.Completion.TrySetCanceled(cancellationToken: pending.CancellationToken);
                else pending.Completion.TrySetResult(result: batch.Result());
            });
        }

        private void EnqueueLocked(Action<AskUserBatch> listeners, AskUserBatch batch)
        {
            if (listeners != null)
                _notifications.Enqueue(item: () => Notify(listeners: listeners, batch: batch));
        }

        /// <summary>Drains events in transition order without invoking observers under the state lock.</summary>
        private void Dispatch()
        {
            lock (_gate)
            {
                if (_dispatching) return;
                _dispatching = true;
            }

            while (true)
            {
                Action notification;
                lock (_gate)
                {
                    if (_notifications.Count == 0)
                    {
                        _dispatching = false;
                        return;
                    }

                    notification = _notifications.Dequeue();
                }

                notification();
            }
        }

        private static void Notify(Action<AskUserBatch> listeners, AskUserBatch batch)
        {
            if (listeners == null) return;
            foreach (Action<AskUserBatch> listener in listeners.GetInvocationList())
                try
                {
                    listener(obj: batch);
                }
                catch (Exception)
                {
                    // WHY: A failing view must not keep the turn suspended after an answer or dismissal.
                }
        }

        private sealed class Pending
        {
            public Pending(AskUserBatch batch, CancellationToken cancellationToken)
            {
                Batch = batch;
                CancellationToken = cancellationToken;
            }
            public AskUserBatch Batch { get; }
            public CancellationToken CancellationToken { get; }
            public TaskCompletionSource<string> Completion { get; } = new();
        }
    }
}
