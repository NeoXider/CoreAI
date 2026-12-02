using System;
using System.Collections.Generic;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.UIElements;

namespace CoreAI.Chat
{
    /// <summary>UI Toolkit controls for a single question batch.</summary>
    internal sealed class CoreAiAskUserCard : VisualElement
    {
        private const string EmptyClass = "coreai-ask-user__empty";
        private const string SelectedClass = "coreai-ask-user__option--selected";
        private readonly IAskUserSession _session;
        private readonly AskUserBatch _batch;
        private readonly QuestionRow[] _rows;
        private readonly Button _dismiss;
        private readonly Label _hint;

        internal CoreAiAskUserCard(IAskUserSession session, AskUserBatch batch)
        {
            _session = session;
            _batch = batch;
            AddToClassList(className: "coreai-ask-user");
            _rows = new QuestionRow[batch.Questions.Count];
            for (int i = 0; i < _rows.Length; i++)
            {
                _rows[i] = new QuestionRow(session: session, batch: batch, index: i);
                Add(child: _rows[i]);
            }

            _hint = MakeLabel(text: "", className: "coreai-ask-user__hint");
            Add(child: _hint);
            _dismiss = new Button(clickEvent: () => session.TryDecline(batch: batch)) { text = "Dismiss" };
            _dismiss.AddToClassList(className: "coreai-ask-user__action");
            Add(child: _dismiss);
            session.Changed += OnChanged;
            session.Closed += OnChanged;
            Refresh();
        }

        private void OnChanged(AskUserBatch batch)
        {
            if (ReferenceEquals(objA: batch, objB: _batch)) RefreshAsync().Forget();
        }

        private async UniTask RefreshAsync()
        {
            await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                cancellationToken: CancellationToken.None);
            Refresh();
        }

        private void Refresh()
        {
            bool open = !_batch.IsClosed;
            foreach (QuestionRow row in _rows) row.Refresh();
            _dismiss.SetEnabled(value: open);
            int next = _batch.FirstUnanswered;
            _hint.text = open && next >= 0
                ? string.IsNullOrEmpty(value: _batch.SubmissionError)
                    ? $"Or type your own answer for {_batch.Questions[next].Header}."
                    : _batch.SubmissionError
                : _batch.Declined ? "Declined" : "";
            _hint.EnableInClassList(className: EmptyClass, enable: _hint.text.Length == 0);
            if (open) return;
            _session.Changed -= OnChanged;
            _session.Closed -= OnChanged;
        }

        private static Label MakeLabel(string text, string className)
        {
            Label label = new(text: text) { enableRichText = false };
            label.AddToClassList(className: className);
            return label;
        }

        private sealed class QuestionRow : VisualElement
        {
            private readonly IAskUserSession _session;
            private readonly AskUserBatch _batch;
            private readonly int _index;
            private readonly AskUserQuestion _question;
            private readonly Button[] _options;
            private readonly HashSet<string> _draft = new(comparer: StringComparer.Ordinal);
            private readonly Label _text;
            private readonly Button _confirm;

            internal QuestionRow(IAskUserSession session, AskUserBatch batch, int index)
            {
                _session = session;
                _batch = batch;
                _index = index;
                _question = batch.Questions[index];
                AddToClassList(className: "coreai-ask-user__question");
                Add(child: MakeLabel(text: _question.Header, className: "coreai-ask-user__header"));
                Add(child: MakeLabel(text: _question.Question, className: "coreai-ask-user__prompt"));
                _options = new Button[_question.Options.Count];
                for (int i = 0; i < _options.Length; i++)
                {
                    AskUserOption option = _question.Options[i];
                    Button button = new(clickEvent: () => Pick(label: option.Label))
                    {
                        text = option.Label,
                        enableRichText = false
                    };
                    button.AddToClassList(className: "coreai-ask-user__option");
                    _options[i] = button;
                    Add(child: button);
                    if (!string.IsNullOrEmpty(value: option.Description))
                    {
                        Label tooltip = CoreAiChatPanel.AddRuntimeTooltip(trigger: button, host: this,
                            canShow: () => button.enabledSelf, className: "coreai-ask-user__tooltip");
                        tooltip.text = option.Description;
                    }
                }

                if (_question.MultiSelect)
                {
                    _confirm = new Button(clickEvent: Confirm) { text = "Confirm choices" };
                    _confirm.AddToClassList(className: "coreai-ask-user__action");
                    Add(child: _confirm);
                }

                _text = MakeLabel(text: "", className: "coreai-ask-user__reply");
                Add(child: _text);
            }

            private void Pick(string label)
            {
                if (!_question.MultiSelect)
                {
                    _session.TrySelect(batch: _batch, questionIndex: _index, labels: new[] { label });
                    return;
                }

                if (!_draft.Add(item: label)) _draft.Remove(item: label);
                Refresh();
            }

            private void Confirm()
            {
                string[] labels = new string[_draft.Count];
                _draft.CopyTo(array: labels);
                _session.TrySelect(batch: _batch, questionIndex: _index, labels: labels);
            }

            internal void Refresh()
            {
                AskUserAnswer answer = _batch.GetAnswer(questionIndex: _index);
                bool enabled = !_batch.IsClosed && answer == null;
                for (int i = 0; i < _options.Length; i++)
                {
                    string label = _question.Options[i].Label;
                    bool selected = enabled && _draft.Contains(item: label);
                    if (answer != null)
                        foreach (string picked in answer.Selected)
                            if (picked == label) selected = true;

                    _options[i].EnableInClassList(className: SelectedClass, enable: selected);
                    _options[i].SetEnabled(value: enabled);
                }

                _confirm?.SetEnabled(value: enabled && _draft.Count > 0);
                _text.text = answer?.Text ?? "";
                _text.EnableInClassList(className: EmptyClass, enable: _text.text.Length == 0);
            }
        }
    }
}
