using System;
using System.Collections.Generic;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Localization;
using CoreAI.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;
using CoreAI.RuntimeUi;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// Default UI Toolkit view of the in-world chat: a feed of fading lines, a one-line input and the agent status
    /// line, bottom-left over the running game. The tree is built in code once; <see cref="Attach"/> puts it into
    /// a host element and binds the input callbacks, <see cref="Detach"/> unbinds them first, so a host rebuild
    /// never stacks handlers. While the input is closed nothing in the overlay takes the pointer.
    /// </summary>
    public sealed class CoreAiChatOverlayView : IChatOverlayView, IChatOverlayQuestionView
    {
        /// <summary>Class of the overlay root.</summary>
        public const string RootClassName = "coreai-chat-overlay";

        /// <summary>Added to the root while the input is open.</summary>
        public const string OpenClassName = "coreai-chat-overlay--open";

        /// <summary>Class of the column that holds feed, input and status.</summary>
        public const string ColumnClassName = "coreai-chat-overlay__column";

        /// <summary>Class of the feed scroll view.</summary>
        public const string FeedClassName = "coreai-chat-overlay__feed";

        /// <summary>Class of one feed line.</summary>
        public const string LineClassName = "coreai-chat-overlay__line";

        /// <summary>Added to a line while it is faded out.</summary>
        public const string LineFadedClassName = "coreai-chat-overlay__line--faded";

        /// <summary>Class of a line's speaker label.</summary>
        public const string SpeakerClassName = "coreai-chat-overlay__speaker";

        /// <summary>Class of a line's text label.</summary>
        public const string TextClassName = "coreai-chat-overlay__text";

        /// <summary>Class of the input field.</summary>
        public const string InputClassName = "coreai-chat-overlay__input";

        /// <summary>Class of the status line.</summary>
        public const string StatusClassName = "coreai-chat-overlay__status";

        private const string TaskStatusClassName = "coreai-chat-overlay__line--task-status";
        private const string TaskStatusExpandedClassName = "coreai-chat-overlay__line--task-status-expanded";
        private static readonly Color PanelBackground = new(r: 0f, g: 0f, b: 0f, a: 0.45f);
        private static readonly Color InputBackground = new(r: 0f, g: 0f, b: 0f, a: 0.7f);
        private static readonly Color InputBorder = new(r: 1f, g: 1f, b: 1f, a: 0.35f);
        private static readonly Color InputSelection = new(r: 1f, g: 1f, b: 1f, a: 0.3f);

        private readonly CoreAiChatOverlaySettings _settings;
        private readonly ChatOverlayOptions _options;
        private readonly VisualElement _root;
        private readonly VisualElement _column;
        private readonly ScrollView _feed;
        private readonly TextField _input;
        private readonly Button _touchOpen;
        private LocalizedCaption _touchCaption;
        private readonly VisualElement _touchLaunchers;
        private CoreAiWebGlTextInput _webText;
        private readonly Label _status;
        private readonly ScrollView _questionHost;
        private AskUserBatch _shownQuestions;
        private readonly Dictionary<long, LineElements> _lines = new();
        private VisualElement _host;
        private bool _callbacksBound;
        private bool _inputOpen;
        private bool _stickToBottom = true;
        private bool _scrollScheduled;
        private KeyCode _suppressKey = KeyCode.None;
        private char _suppressCharacter;
        private bool _suppressNextCharacter;
        private int _suppressUntilFrame = -1;
        private int _lastSubmitFrame = -1;

        /// <summary>Builds the overlay tree; nothing is shown until <see cref="Attach"/>.</summary>
        public CoreAiChatOverlayView(CoreAiChatOverlaySettings settings = null, ChatOverlayOptions options = null,
            IAskUserSession questions = null)
        {
            _settings = settings ?? new CoreAiChatOverlaySettings();
            _options = options ?? _settings.ResolveOptions();
            Questions = questions ?? new AskUserSession();

            _root = new VisualElement { name = "coreai-chat-overlay", pickingMode = PickingMode.Ignore };
            _root.AddToClassList(className: RootClassName);
            _column = new VisualElement { name = "coreai-chat-overlay-column", pickingMode = PickingMode.Ignore };
            _column.AddToClassList(className: ColumnClassName);
            _feed = new ScrollView(scrollViewMode: ScrollViewMode.Vertical)
                { name = "coreai-chat-overlay-feed", focusable = false };
            _feed.AddToClassList(className: FeedClassName);
            _feed.verticalScrollerVisibility = ScrollerVisibility.Hidden;
            _feed.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            _input = new TextField { name = "coreai-chat-overlay-input", multiline = false };
            _input.AddToClassList(className: InputClassName);
            _input.maxLength = Math.Max(val1: 1, val2: _options.MaxInputLength);
            _input.selectAllOnFocus = false;
            _input.selectAllOnMouseUp = false;
            _input.textEdition.placeholder = _options.WithPrefix(template: _options.InputPlaceholder);
            _status = new Label
                { name = "coreai-chat-overlay-status", pickingMode = PickingMode.Ignore, enableRichText = false };
            _status.AddToClassList(className: StatusClassName);

            _column.Add(child: _feed);
            _questionHost = new ScrollView(scrollViewMode: ScrollViewMode.Vertical);
            _questionHost.AddToClassList(className: "coreai-chat-overlay__questions");
            _questionHost.AddToClassList(className: "coreai-chat-overlay__questions--empty");
            _column.Add(child: _questionHost);
            _column.Add(child: _input);
            _column.Add(child: _status);
            _root.Add(child: _column);
            if (CoreAiMobileUi.TouchAvailable)
            {
                _touchLaunchers = new VisualElement { pickingMode = PickingMode.Ignore };
                _touchLaunchers.AddToClassList(className: "coreai-mobile-launchers");
                _touchOpen = new Button(clickEvent: OnTouchOpen)
                {
                    text = CoreAiLocalization.Current.Get(key: CoreAiStringKeys.HubPageChat, fallback: "Chat"),
                    focusable = false
                };
                _touchOpen.AddToClassList(className: "coreai-mobile-launcher");
                _touchOpen.AddToClassList(className: "coreai-mobile-launcher--chat");
                _touchLaunchers.Add(child: _touchOpen);
                _root.Add(child: _touchLaunchers);
                BindTouchCaption();
                _root.AddToClassList(className: "coreai-mobile-chat");
                CoreAiMobileUi.AttachStyles(root: _root);
            }
            StyleSheet statusStyle = Resources.Load<StyleSheet>(path: "CoreAI/UI/CoreAiChatOverlay");
            if (statusStyle != null) _root.styleSheets.Add(styleSheet: statusStyle);
            if (_settings.StyleSheet != null) _root.styleSheets.Add(styleSheet: _settings.StyleSheet);

            if (_settings.UseDefaultStyle) ApplyDefaultStyle();

            _input.style.display = DisplayStyle.None;
            _status.style.display = DisplayStyle.None;
            SetFeedInteractive(interactive: false);
            Questions.Opened += OnQuestionsChanged;
            Questions.Closed += OnQuestionsChanged;
        }

        /// <inheritdoc />
        public IAskUserSession Questions { get; }

        private void OnQuestionsChanged(AskUserBatch batch) => RefreshQuestionsAsync().Forget();

        private async UniTask RefreshQuestionsAsync()
        {
            await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                cancellationToken: CancellationToken.None);
            AskUserBatch current = Questions.Current;
            if (ReferenceEquals(objA: _shownQuestions, objB: current)) return;

            _shownQuestions = current;
            _input.maxLength = current == null ? Math.Max(val1: 1, val2: _options.MaxInputLength) : -1;
            _questionHost.Clear();
            _questionHost.EnableInClassList(className: "coreai-chat-overlay__questions--empty", enable: current == null);
            if (current != null) _questionHost.Add(child: new CoreAiAskUserCard(session: Questions, batch: current));
        }

        /// <inheritdoc />
        public event Action<string> Submitted;

        /// <inheritdoc />
        public event Action CloseRequested;

        /// <inheritdoc />
        public event Action InputFocusMoved;

        public event Action OpenRequested;

        private void OnTouchOpen()
        {
            if (_inputOpen) CloseRequested?.Invoke();
            else OpenRequested?.Invoke();
        }

        /// <summary>The overlay root element (attached or not).</summary>
        public VisualElement Root => _root;

        /// <summary>The element the overlay is attached to; null when detached.</summary>
        public VisualElement Host => _host;

        /// <summary>The input field.</summary>
        public TextField Input => _input;

        /// <summary>The status line.</summary>
        public Label StatusLabel => _status;

        /// <summary>The feed scroll view.</summary>
        public ScrollView Feed => _feed;

        /// <summary>True while the input is shown.</summary>
        public bool IsInputOpen => _inputOpen;

        /// <summary>Number of lines currently rendered.</summary>
        public int LineCount => _lines.Count;

        /// <summary>Puts the overlay into <paramref name="host"/> and binds its callbacks; re-attaching moves it.</summary>
        public void Attach(VisualElement host)
        {
            if (host == null) throw new ArgumentNullException(paramName: nameof(host));

            if (ReferenceEquals(objA: _host, objB: host) && _root.parent == host) return;

            Detach();
            if (_touchOpen != null && _touchCaption == null) BindTouchCaption();
            _host = host;
            host.Add(child: _root);
            BindCallbacks();
            CoreAiMobileUi.RegisterTouchSurface(element: _touchOpen);
            if (_inputOpen) FocusInputAtEnd();

            ScheduleScrollToBottom();
        }

        /// <summary>Unbinds the callbacks and removes the overlay from its host.</summary>
        public void Detach()
        {
            _touchCaption?.Dispose();
            _touchCaption = null;
            CoreAiMobileUi.UnregisterTouchSurface(element: _touchOpen);
            UnbindCallbacks();
            _root.RemoveFromHierarchy();
            _host = null;
            _scrollScheduled = false;
        }

        private void BindTouchCaption()
        {
            _touchCaption = new LocalizedCaption(key: CoreAiStringKeys.HubPageChat, fallback: "Chat",
                apply: text =>
                {
                    if (!_inputOpen) _touchOpen.text = text;
                });
        }

        /// <summary>
        /// Swallows the keystroke that opened the input (its key code and its character) until the frame after
        /// <paramref name="frame"/>, so the opening key never lands in the field. The character is swallowed
        /// whatever the keyboard layout made of it.
        /// </summary>
        public void SuppressOpeningKey(KeyCode key, int frame)
        {
            _suppressKey = key;
            _suppressCharacter = ChatOverlayHotkeys.CharacterFor(key: key);
            _suppressNextCharacter = _suppressCharacter != '\0';
            _suppressUntilFrame = frame + 1;
        }

        /// <inheritdoc />
        public void SetInputOpen(bool open, string prefill)
        {
            _inputOpen = open;
            _root.EnableInClassList(className: OpenClassName, enable: open);
            if (_touchOpen != null) _touchOpen.text = open ? "Close chat" : _touchCaption?.Value ?? "Chat";
            if (open)
            {
                _input.style.display = DisplayStyle.Flex;
                _input.SetValueWithoutNotify(newValue: prefill ?? "");
                SetFeedInteractive(interactive: true);
                FocusInputAtEnd();
            }
            else
            {
                _input.SetValueWithoutNotify(newValue: "");
                _input.Blur();
                _input.style.display = DisplayStyle.None;
                SetFeedInteractive(interactive: false);
                _stickToBottom = true;
            }

            ScheduleScrollToBottom();
        }

        /// <inheritdoc />
        public void AddLine(ChatFeedLine line)
        {
            if (line == null || _lines.ContainsKey(key: line.Id)) return;

            VisualElement row = new() { pickingMode = PickingMode.Ignore };
            row.AddToClassList(className: LineClassName);
            row.AddToClassList(className: LineClassName + "--" + KindName(kind: line.Kind));
            Label speaker = new() { pickingMode = PickingMode.Ignore, enableRichText = false };
            speaker.AddToClassList(className: SpeakerClassName);
            TextElement text;
            if (line.TaskStatusDetails != null)
            {
                row.AddToClassList(className: TaskStatusClassName);
                text = new Button
                {
                    pickingMode = _inputOpen ? PickingMode.Position : PickingMode.Ignore,
                    focusable = _inputOpen,
                    enableRichText = false
                };
            }
            else
            {
                text = new Label { pickingMode = PickingMode.Ignore, enableRichText = false };
            }
            text.AddToClassList(className: TextClassName);
            row.Add(child: speaker);
            row.Add(child: text);
            if (_settings.UseDefaultStyle) StyleLine(row: row, speaker: speaker, text: text, kind: line.Kind);

            LineElements elements = new(row: row, speaker: speaker, text: text);
            if (text is Button toggle)
            {
                toggle.clicked += () =>
                {
                    if (!_inputOpen) return;

                    row.ToggleInClassList(className: TaskStatusExpandedClassName);
                    Render(line: line, elements: elements);
                };
            }
            _lines[key: line.Id] = elements;
            _feed.Add(child: row);
            Render(line: line, elements: elements);
            ScheduleScrollToBottom();
        }

        /// <inheritdoc />
        public void UpdateLine(ChatFeedLine line)
        {
            if (line != null && _lines.TryGetValue(key: line.Id, value: out LineElements elements))
            {
                Render(line: line, elements: elements);
                ScheduleScrollToBottom();
            }
        }

        /// <inheritdoc />
        public void RemoveLine(ChatFeedLine line)
        {
            if (line != null && _lines.TryGetValue(key: line.Id, value: out LineElements elements))
            {
                elements.Row.RemoveFromHierarchy();
                _lines.Remove(key: line.Id);
            }
        }

        /// <inheritdoc />
        public void SetLineVisible(ChatFeedLine line, bool visible)
        {
            if (line == null || !_lines.TryGetValue(key: line.Id, value: out LineElements elements)) return;

            elements.Row.EnableInClassList(className: LineFadedClassName, enable: !visible);
            if (_settings.UseDefaultStyle) elements.Row.style.opacity = visible ? 1f : 0f;
        }

        /// <inheritdoc />
        public void SetStatus(AgentStatusKind kind, string text)
        {
            bool show = !string.IsNullOrEmpty(value: text);
            _status.text = (text ?? "").Replace(oldValue: "\r\n", newValue: "\n")
                .Replace(oldChar: '\r', newChar: '\n').Replace(oldValue: "\n", newValue: "; ");
            _status.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            foreach (AgentStatusKind value in StatusKinds)
                _status.EnableInClassList(className: StatusClassName + "--" + KindName(kind: value),
                    enable: show && value == kind);
        }

        /// <summary>True when the line with <paramref name="lineId"/> is rendered and not faded.</summary>
        public bool IsLineShown(long lineId)
        {
            return _lines.TryGetValue(key: lineId, value: out LineElements elements) &&
                   !elements.Row.ClassListContains(cls: LineFadedClassName);
        }

        /// <summary>The rendered text of the line with <paramref name="lineId"/>; null when it is not rendered.</summary>
        public string GetLineText(long lineId)
        {
            return _lines.TryGetValue(key: lineId, value: out LineElements elements) ? elements.Text.text : null;
        }

        /// <summary>
        /// The key handling of the input field without the event: swallows the opening keystroke, turns Escape
        /// into <see cref="CloseRequested"/> and Enter into <see cref="Submitted"/>. Returns true when the key was
        /// consumed. <paramref name="frame"/> is the frame the key arrived in.
        /// </summary>
        internal bool HandleInputKey(KeyCode keyCode, char character, int frame)
        {
            if (!_inputOpen) return false;

            if (frame <= _suppressUntilFrame && MatchesSuppressed(keyCode: keyCode, character: character)) return true;

            if ((_settings.CloseKey != KeyCode.None && keyCode == _settings.CloseKey) || keyCode == KeyCode.Escape ||
                character == 27)
            {
                CloseRequested?.Invoke();
                return true;
            }

            if (keyCode == KeyCode.Return || keyCode == KeyCode.KeypadEnter || character == '\n' || character == '\r')
            {
                if (frame == _lastSubmitFrame) return true;

                _lastSubmitFrame = frame;
                string text = _input.value ?? "";
                Submitted?.Invoke(obj: text);
                if (_inputOpen && string.IsNullOrEmpty(value: Questions.Current?.SubmissionError))
                    _input.SetValueWithoutNotify(newValue: "");

                return true;
            }

            return false;
        }

        /// <summary>Re-focuses the input when it lost focus to nothing, or closes it when another field took focus.</summary>
        internal void HandleInputFocusLost(bool focusMovedElsewhere)
        {
            if (!_inputOpen) return;

            if (focusMovedElsewhere)
            {
                InputFocusMoved?.Invoke();
                return;
            }

            if (_input.panel != null) _input.schedule.Execute(updateEvent: FocusInputAtEnd);
        }

        private static readonly AgentStatusKind[] StatusKinds =
        {
            AgentStatusKind.Idle,
            AgentStatusKind.Thinking,
            AgentStatusKind.Answering,
            AgentStatusKind.RunningTool,
            AgentStatusKind.Retrying,
            AgentStatusKind.ComposingTool
        };

        private void BindCallbacks()
        {
            if (_callbacksBound) return;

            _callbacksBound = true;
            _input.RegisterCallback<KeyDownEvent>(callback: OnInputKeyDown, useTrickleDown: TrickleDown.TrickleDown);
            _input.RegisterCallback<FocusOutEvent>(callback: OnInputFocusOut);
            _root.RegisterCallback<GeometryChangedEvent>(callback: OnOverlayGeometryChanged);
            _webText = CoreAiWebGlTextInput.Attach(root: _root,
                submit: () => HandleInputKey(keyCode: KeyCode.Return, character: '\0', frame: Time.frameCount),
                cancel: () => HandleInputKey(keyCode: KeyCode.Escape, character: '\0', frame: Time.frameCount));
            _feed.RegisterCallback<WheelEvent>(callback: OnFeedWheel);
            _feed.contentContainer.RegisterCallback<GeometryChangedEvent>(callback: OnFeedContentGeometryChanged);
        }

        private void UnbindCallbacks()
        {
            if (!_callbacksBound) return;

            _callbacksBound = false;
            _input.UnregisterCallback<KeyDownEvent>(callback: OnInputKeyDown, useTrickleDown: TrickleDown.TrickleDown);
            _input.UnregisterCallback<FocusOutEvent>(callback: OnInputFocusOut);
            _root.UnregisterCallback<GeometryChangedEvent>(callback: OnOverlayGeometryChanged);
            _webText?.Dispose();
            _webText = null;
            _feed.UnregisterCallback<WheelEvent>(callback: OnFeedWheel);
            _feed.contentContainer.UnregisterCallback<GeometryChangedEvent>(callback: OnFeedContentGeometryChanged);
        }

        private void OnInputKeyDown(KeyDownEvent evt)
        {
            if (HandleInputKey(keyCode: evt.keyCode, character: evt.character, frame: Time.frameCount))
            {
                evt.StopImmediatePropagation();
                VisualElement target = evt.target as VisualElement ?? _input;
                target.focusController?.IgnoreEvent(evt: evt);
            }
        }

        private void OnInputFocusOut(FocusOutEvent evt)
        {
            if (evt.relatedTarget is VisualElement target && _questionHost.Contains(child: target)) return;
            HandleInputFocusLost(focusMovedElsewhere: evt.relatedTarget != null);
        }

        private void OnOverlayGeometryChanged(GeometryChangedEvent evt)
        {
            if (_touchLaunchers == null) return;
            CoreAiMobileUi.ApplySafeArea(element: _touchLaunchers);
            Rect area = Screen.safeArea;
            float scaleX = evt.newRect.width / Mathf.Max(a: 1, b: Screen.width);
            float scaleY = evt.newRect.height / Mathf.Max(a: 1, b: Screen.height);
            _column.style.left = area.xMin * scaleX + _settings.Margin;
            _column.style.bottom = area.yMin * scaleY + _settings.Margin;
            _column.style.right = (Screen.width - area.xMax) * scaleX + _settings.Margin;
            _column.style.width = StyleKeyword.Auto;
            _column.style.maxWidth = StyleKeyword.None;
            _feed.style.maxHeight = evt.newRect.height * 0.38f;
        }

        private void OnFeedWheel(WheelEvent evt)
        {
            if (!_inputOpen || _feed.panel == null) return;

            _feed.schedule.Execute(updateEvent: UpdateStickToBottom);
        }

        private void OnFeedContentGeometryChanged(GeometryChangedEvent evt)
        {
            if (_stickToBottom) ScheduleScrollToBottom();
        }

        private void UpdateStickToBottom()
        {
            Scroller scroller = _feed.verticalScroller;
            _stickToBottom = scroller == null || scroller.value >= scroller.highValue - 1f;
        }

        private void ScheduleScrollToBottom()
        {
            if (!_stickToBottom || _scrollScheduled || _feed.panel == null) return;

            _scrollScheduled = true;
            _feed.schedule.Execute(updateEvent: ScrollToBottomNow);
        }

        private void ScrollToBottomNow()
        {
            _scrollScheduled = false;
            Scroller scroller = _feed.verticalScroller;
            if (scroller != null && _stickToBottom) scroller.value = scroller.highValue;
        }

        private void FocusInputAtEnd()
        {
            if (!_inputOpen) return;

            _input.Focus();
            int length = (_input.value ?? "").Length;
            _input.SelectRange(cursorIndex: length, selectionIndex: length);
            if (_input.panel != null && _input.focusController?.focusedElement != _input)
                // WHY: a field that was display:none a moment ago cannot take focus until the next layout pass.
                _input.schedule.Execute(() =>
                {
                    if (_inputOpen)
                    {
                        _input.Focus();
                        int end = (_input.value ?? "").Length;
                        _input.SelectRange(cursorIndex: end, selectionIndex: end);
                    }
                });
        }

        private void SetFeedInteractive(bool interactive)
        {
            PickingMode mode = interactive ? PickingMode.Position : PickingMode.Ignore;
            foreach (LineElements elements in _lines.Values)
                if (elements.Text is Button toggle)
                {
                    toggle.pickingMode = mode;
                    toggle.focusable = interactive;
                }
            _feed.pickingMode = mode;
            _feed.contentViewport.pickingMode = mode;
            _feed.contentContainer.pickingMode = mode;
        }

        private bool MatchesSuppressed(KeyCode keyCode, char character)
        {
            if (keyCode != KeyCode.None && keyCode == _suppressKey)
            {
                if (character != '\0') _suppressNextCharacter = false;

                return true;
            }

            if (character == '\0' || _suppressCharacter == '\0') return false;

            // WHY: the opening key types what the active keyboard layout maps it to (T is a Cyrillic letter on a
            // Russian layout, the slash key a full stop), so its character cannot be recognised by value: the first
            // character after the opening is the key's own, whichever it is.
            if (_suppressNextCharacter)
            {
                _suppressNextCharacter = false;
                return true;
            }

            char typed = character == '\r' ? '\n' : char.ToLowerInvariant(c: character);
            return typed == char.ToLowerInvariant(c: _suppressCharacter);
        }

        private static void Render(ChatFeedLine line, LineElements elements)
        {
            bool hasSpeaker = !string.IsNullOrEmpty(value: line.Speaker);
            elements.Speaker.text = hasSpeaker ? line.Speaker + ":" : "";
            elements.Speaker.style.display = hasSpeaker ? DisplayStyle.Flex : DisplayStyle.None;
            if (elements.Text is Button)
            {
                bool expanded = elements.Row.ClassListContains(cls: TaskStatusExpandedClassName);
                elements.Text.text = expanded
                    ? "\u25BE " + line.TaskStatusDetails
                    : "\u25B8 " + DisplayText(line: line);
            }
            else
            {
                elements.Text.text = DisplayText(line: line);
            }
        }

        /// <summary>
        /// The text a feed line shows. Answers and NPC/system lines come from models that write Markdown, and the feed
        /// is plain text, so their markers are stripped (<see cref="ChatMarkdownText.ToPlainText"/>); the player's own
        /// words, command replies and errors are shown verbatim.
        /// </summary>
        internal static string DisplayText(ChatFeedLine line)
        {
            return line.Kind == ChatFeedLineKind.Assistant || line.Kind == ChatFeedLineKind.System
                ? ChatMarkdownText.ToPlainText(markdown: line.Text)
                : line.Text;
        }

        private static string KindName(ChatFeedLineKind kind)
        {
            switch (kind)
            {
                case ChatFeedLineKind.Player:
                    return "player";
                case ChatFeedLineKind.Assistant:
                    return "assistant";
                case ChatFeedLineKind.Command:
                    return "command";
                case ChatFeedLineKind.Error:
                    return "error";
                default:
                    return "system";
            }
        }

        private static string KindName(AgentStatusKind kind)
        {
            switch (kind)
            {
                case AgentStatusKind.Thinking:
                    return "thinking";
                case AgentStatusKind.Answering:
                    return "answering";
                case AgentStatusKind.RunningTool:
                    return "tool";
                case AgentStatusKind.Retrying:
                    return "retrying";
                case AgentStatusKind.ComposingTool:
                    return "composing";
                default:
                    return "idle";
            }
        }

        private static Color ColorFor(ChatFeedLineKind kind)
        {
            switch (kind)
            {
                case ChatFeedLineKind.Player:
                    return new Color(r: 1f, g: 1f, b: 1f, a: 1f);
                case ChatFeedLineKind.Assistant:
                    return new Color(r: 0.62f, g: 0.9f, b: 1f, a: 1f);
                case ChatFeedLineKind.Command:
                    return new Color(r: 0.66f, g: 1f, b: 0.62f, a: 1f);
                case ChatFeedLineKind.Error:
                    return new Color(r: 1f, g: 0.55f, b: 0.5f, a: 1f);
                default:
                    return new Color(r: 1f, g: 0.92f, b: 0.55f, a: 1f);
            }
        }

        private void ApplyDefaultStyle()
        {
            float margin = Mathf.Max(a: 0f, b: _settings.Margin);
            _root.style.position = Position.Absolute;
            _root.style.left = 0f;
            _root.style.right = 0f;
            _root.style.top = 0f;
            _root.style.bottom = 0f;

            _column.style.position = Position.Absolute;
            _column.style.left = margin;
            _column.style.bottom = margin;
            _column.style.width = Mathf.Max(a: 120f, b: _settings.Width);
            _column.style.maxWidth = Length.Percent(value: 90f);
            _column.style.flexDirection = FlexDirection.Column;
            _column.style.justifyContent = Justify.FlexEnd;

            _feed.style.maxHeight = Mathf.Max(a: 40f, b: _settings.FeedMaxHeight);
            _feed.style.flexShrink = 1f;
            _feed.style.marginBottom = 4f;

            _input.style.marginLeft = 0f;
            _input.style.marginRight = 0f;
            _input.style.marginTop = 2f;
            _input.style.marginBottom = 2f;
            _input.style.fontSize = _settings.FontSize;
            _input.style.color = Color.white;
            // WHY: the theme's caret is dark and cannot be seen on the dark field, so the player did not see where
            // they were typing.
            _input.textSelection.cursorColor = Color.white;
            _input.textSelection.selectionColor = InputSelection;
            VisualElement inputBox = _input.Q(className: TextField.inputUssClassName);
            if (inputBox != null)
            {
                inputBox.style.backgroundColor = InputBackground;
                inputBox.style.color = Color.white;
                inputBox.style.borderTopColor = InputBorder;
                inputBox.style.borderBottomColor = InputBorder;
                inputBox.style.borderLeftColor = InputBorder;
                inputBox.style.borderRightColor = InputBorder;
                inputBox.style.borderTopWidth = 1f;
                inputBox.style.borderBottomWidth = 1f;
                inputBox.style.borderLeftWidth = 1f;
                inputBox.style.borderRightWidth = 1f;
                inputBox.style.paddingLeft = 6f;
                inputBox.style.paddingRight = 6f;
                inputBox.style.paddingTop = 4f;
                inputBox.style.paddingBottom = 4f;
            }

            _status.style.fontSize = Mathf.Max(a: 8f, b: _settings.FontSize - 2f);
            _status.style.color = new Color(r: 0.85f, g: 0.85f, b: 0.85f, a: 1f);
            _status.style.backgroundColor = PanelBackground;
            _status.style.paddingLeft = 6f;
            _status.style.paddingRight = 6f;
            _status.style.paddingTop = 2f;
            _status.style.paddingBottom = 2f;
            _status.style.alignSelf = Align.FlexStart;
            _status.style.unityFontStyleAndWeight = FontStyle.Italic;
        }

        private void StyleLine(VisualElement row, Label speaker, TextElement text, ChatFeedLineKind kind)
        {
            float duration = Mathf.Max(a: 0f, b: _settings.FadeDurationSeconds);
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.FlexStart;
            row.style.backgroundColor = PanelBackground;
            row.style.paddingLeft = 6f;
            row.style.paddingRight = 6f;
            row.style.paddingTop = 2f;
            row.style.paddingBottom = 2f;
            row.style.marginBottom = 1f;
            row.style.transitionProperty = new List<StylePropertyName> { new(name: "opacity") };
            row.style.transitionDuration = new List<TimeValue> { new(value: duration, unit: TimeUnit.Second) };

            Color color = ColorFor(kind: kind);
            speaker.style.color = color;
            speaker.style.fontSize = _settings.FontSize;
            speaker.style.unityFontStyleAndWeight = FontStyle.Bold;
            speaker.style.marginRight = 6f;
            speaker.style.flexShrink = 0f;
            speaker.style.paddingLeft = 0f;
            speaker.style.paddingRight = 0f;

            text.style.color = kind == ChatFeedLineKind.Player ? Color.white : color;
            text.style.fontSize = _settings.FontSize;
            if (!row.ClassListContains(cls: TaskStatusClassName)) text.style.whiteSpace = WhiteSpace.Normal;
            text.style.flexShrink = 1f;
            text.style.flexGrow = 1f;
            text.style.paddingLeft = 0f;
            text.style.paddingRight = 0f;
        }

        private sealed class LineElements
        {
            public LineElements(VisualElement row, Label speaker, TextElement text)
            {
                Row = row;
                Speaker = speaker;
                Text = text;
            }

            public VisualElement Row { get; }

            public Label Speaker { get; }

            public TextElement Text { get; }
        }
    }
}
