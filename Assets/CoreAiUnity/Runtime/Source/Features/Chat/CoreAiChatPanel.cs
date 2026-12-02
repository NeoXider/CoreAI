using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.ChatMarkdown;
using CoreAI.ChatOverlay;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Localization;
using CoreAI.PanelFonts;
using CoreAI.RuntimeUi;
using CoreAI.Threading;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Chat
{
    /// <summary>
    /// Where the chat scrolls when a NEW assistant message appears.
    /// <para>
    /// <see cref="Bottom"/> — classic chat: every message and every streamed chunk pins the view to the
    /// bottom, so a long answer is read from its END. <see cref="AssistantMessageStart"/> — the
    /// ChatGPT/DeepSeek pattern: the first assistant row of a turn is pinned with its TOP at the top of
    /// the viewport and the view does not follow the streamed tail. <see cref="KeepPosition"/> — the
    /// view is never moved for assistant content at all: whatever the reader is looking at stays under
    /// their eyes and new messages simply grow below, exactly like a channel feed. User messages and
    /// history restore keep scrolling to the bottom in every mode — that scroll is the reader's own
    /// action, not an interruption.
    /// </para>
    /// <para>
    /// <see cref="KeepPosition"/> exists because even a top-pinned new answer is an interruption when
    /// the reader deliberately scrolled UP: a learner re-reading the theory above a quiz was dragged
    /// down by every message the teacher wrote and had to scroll back by hand.
    /// </para>
    /// <para>
    /// <see cref="KeepPosition"/> is the default (7.50.0). It pairs with the built-in "jump to latest"
    /// button and unread badge (<see cref="CoreAiChatScrollToLatest"/>): an answer that lands below the
    /// edge of the viewport is announced by the badge instead of moving the feed - the messenger pattern.
    /// </para>
    /// </summary>
    public enum ChatScrollAnchor
    {
        Bottom = 0,
        AssistantMessageStart = 1,
        KeepPosition = 2,

        /// <summary>
        /// The feed follows new content WHILE the reader stands at the bottom, and stops the moment they move
        /// up. It was the recommended policy before 7.50.0, when <see cref="KeepPosition"/> had no jump-to-latest
        /// button and an answer below the edge looked as if it had never arrived; with the button and the
        /// unread badge that problem is gone and <see cref="KeepPosition"/> is the default.
        /// </summary>
        FollowIfAtBottom = 3
    }

    /// <summary>
    /// UI Toolkit chat panel that sends player text through <see cref="CoreAiChatService"/>,
    /// renders streamed or buffered assistant responses, and exposes overridable hooks for
    /// request construction, message formatting, tool-call display, and error text.
    /// </summary>
    /// <remarks>
    /// Override <see cref="OnMessageSending"/>, <see cref="OnResponseReceived"/>,
    /// <see cref="CreateMessageBubble"/>, <see cref="FormatResponseText"/>,
    /// <see cref="FormatToolExecutedForChat"/>, <see cref="ResolveTimeoutMessage"/>, or
    /// <see cref="ResolveCancelledMessage"/> to customize behaviour without replacing the whole panel.
    /// </remarks>
    public class CoreAiChatPanel : MonoBehaviour
    {
        private const string MobileClassName = "coreai-mobile";
        private const string FullscreenLayoutClassName = "coreai-chat-fullscreen";
        private const string CollapsedClassName = "coreai-collapsed";
        private const string CollapsedPrefsKey = "CoreAI.Chat.Collapsed";
        private const string SendButtonStopClassName = "coreai-chat-send-button-stop";
        private const string StopButtonElementName = "coreai-chat-stop";
        private const string StopButtonClassName = "coreai-chat-stop-button";
        private const string TypingDotsElementName = "coreai-typing-dots";
        private const string TypingDotsClassName = "coreai-typing-dots";
        private const string TypingDotsPulseClassName = "coreai-typing-dots--pulse";
        private const string TypingDotClassName = "coreai-typing-dot";
        private const string TypingDotsStyleSheetResourcePath = "CoreAI/UI/CoreAiChatTypingDots";
        private const int TypingDotCount = 3;

        /// <summary>
        /// Period of the single class flip that drives the typing dots. Must not be SHORTER than the USS
        /// <c>transition-duration</c> plus the last dot's <c>transition-delay</c>, otherwise the flip
        /// reverses a wave that is still travelling and the third dot never arrives. Equality is the
        /// intended tuning: the wave lands exactly as it turns around.
        /// <para>
        /// The two halves of that invariant live in different files, so
        /// <c>CoreAiChatPanelRenderPathsEditModeTests.TypingDotsPulseInterval_CoversTheStyleSheetWave</c>
        /// parses <c>CoreAiChatTypingDots.uss</c> and fails when either side drifts.
        /// </para>
        /// </summary>
        private const int TypingDotsPulseIntervalMilliseconds = 700;

        [Header(header: "Config")]
        [Tooltip(tooltip: "Chat configuration asset (Assets -> Create -> CoreAI -> Chat Config).")]
        [SerializeField]
        protected CoreAiChatConfig config;

        private static readonly CoreAiChatOptions DefaultOptions = CoreAiChatOptions.CreateDefault();
        private ICoreAiChatOptions _runtimeOptions;
        private PanelRenderer _panelRenderer;

        /// <summary>
        /// When embedded, the panel renders into a caller-supplied VisualElement instead of its own
        /// UIDocument/PanelRenderer. The chat UXML is cloned into that host once the host's panel is
        /// ready, then the panel binds to it exactly like the UIDocument path.
        /// </summary>
        private bool _embeddedHostMode;

        private VisualElement _embeddedHost;
        private VisualTreeAsset _embeddedChatTemplate;
        private StyleSheet _embeddedStyleSheet;
        private bool _embeddedTreeBuilt;

        /// <summary>
        /// The chat tree cloned into <see cref="_embeddedHost"/>. Kept across a disable/enable cycle so
        /// re-enabling rebinds the existing tree instead of stacking a second clone under the host.
        /// </summary>
        private VisualElement _embeddedChatRoot;

        /// <summary>Project game logger (shared fallback when no scoped logger is available).</summary>
        protected static IGameLogger Logger => GameLoggerUnscopedFallback.Instance;

        [Header(header: "Custom USS (optional)")]
        [Tooltip(
            tooltip: "Optional stylesheet layered on top of the default theme. Leave empty to use the standard style.")]
        [SerializeField]
        protected StyleSheet customStyleSheet;

        [Header(header: "UI Templates (optional)")]
        [Tooltip(
            tooltip:
            "Optional message bubble template. If empty, CoreAiChatPanel creates the default bubble element in code.")]
        [SerializeField]
        protected VisualTreeAsset messageBubbleTemplate;

        /// <summary>The visual root the panel is bound to, on both the UIDocument and PanelRenderer paths.</summary>
        internal VisualElement UiRoot => Root;

        protected VisualElement Root;
        protected VisualElement ChatContainer;
        protected ScrollView MessageScroll;

        private IDisposable _wheelFollow;
        protected TextField InputField;
        private CoreAiWebGlTextInput _webText;
        protected Button SendButton;

        /// <summary>
        /// Stops the running turn; shown only while one runs (and Stop Generation is on), next to
        /// <see cref="SendButton"/>, which stays a send control so the player can write while the model works. Bound
        /// from the UXML element <c>coreai-chat-stop</c>, or created beside the send button when a custom UXML has none.
        /// </summary>
        protected Button StopButton;

        protected Button ClearButton;
        protected Button CollapseButton;
        protected Button FabButton;
        protected VisualElement TypingIndicator;
        protected VisualElement TypingAvatar;
        protected Label TypingLabel;
        protected Label HeaderTitle;
        protected VisualElement HeaderIcon;
        private Label _longRequestHint;
        private Label _usageLine;
        private Label _retryStatusLine;
        private ICoreAiUsageTracker _usageTrackerOverride;
        private ICoreAiUsageTracker _subscribedUsageTracker;
        private CoreAiChatUsageOptions _usageDisplayOverride;
        private readonly CoreAiChatUsageOptions _defaultUsageDisplay = new();
        private int _usageDirty = 1;
        private bool _lastUsageVisible;
        private bool _lastCostVisible;
        private bool _lastContextVisible;
        private int _lastContextWindow;
        private string _lastCurrencySymbol;
        private LlmRequestProgress _activeUiProgress;
        private IAskUserSession _activeAskUserSession;
        private AskUserBatch _shownAskUserBatch;
        private int _questionDismissedFrame = -1;

        /// <summary>The question channel for new player turns. Replace it or disable it before the next turn.</summary>
        public IAskUserSession Questions { get; set; } = new AskUserSession();

        /// <summary>Dismisses the current question and lets its agent turn continue.</summary>
        public bool TryDismissQuestion()
        {
            IAskUserSession session = _activeAskUserSession;
            if (session?.TryDecline(batch: session.Current) != true) return false;
            _questionDismissedFrame = Time.frameCount;
            return true;
        }

        private void OnAskUserOpened(AskUserBatch batch) => ShowAskUserAsync(batch: batch).Forget();

        private async UniTask ShowAskUserAsync(AskUserBatch batch)
        {
            await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                cancellationToken: CancellationToken.None);
            IAskUserSession session = _activeAskUserSession;
            if (MessageScroll == null || !ReferenceEquals(objA: session?.Current, objB: batch) ||
                ReferenceEquals(objA: _shownAskUserBatch, objB: batch)) return;

            _shownAskUserBatch = batch;
            MessageScroll.Add(child: new CoreAiAskUserCard(session: session, batch: batch));
            ScrollToBottom();
        }

        private void BindAskUserSession(IAskUserSession session)
        {
            if (_activeAskUserSession != null) _activeAskUserSession.Opened -= OnAskUserOpened;
            _activeAskUserSession = session;
            _shownAskUserBatch = null;
            if (session != null) session.Opened += OnAskUserOpened;
        }
        private string _activeUiEndpoint;

        /// <summary>Measured usage service for this panel; null uses the chat service or framework default.</summary>
        public ICoreAiUsageTracker UsageTracker
        {
            get => _usageTrackerOverride ?? _chatService?.UsageTracker ?? CoreAiApiUsage.Tracker;
            set
            {
                _usageTrackerOverride = value;
                Interlocked.Exchange(location1: ref _usageDirty, value: 1);
            }
        }

        /// <summary>Live usage visibility, cost visibility and symbol; null uses the service defaults.</summary>
        public CoreAiChatUsageOptions UsageDisplayOptions
        {
            get => _usageDisplayOverride ?? _chatService?.UsageDisplayOptions ?? _defaultUsageDisplay;
            set
            {
                _usageDisplayOverride = value;
                Interlocked.Exchange(location1: ref _usageDirty, value: 1);
            }
        }

        private float _longRequestHintArmedSince = float.NaN;

        /// <summary>
        /// Second already rendered into the long-request hint; <c>-1</c> means the hint is not shown.
        /// <para>
        /// WHY the field: the hint text was rebuilt in <c>Update()</c> EVERY frame - a string Replace,
        /// an <c>int.ToString()</c> and a UI Toolkit text re-layout - although it changes once per
        /// second. At 60 fps that is 120 strings a second of garbage for one visible change.
        /// </para>
        /// </summary>
        private int _longRequestHintShownSeconds = -1;

        private const float LongRequestHintMinSeconds = 3f;
        private const string DefaultStreamingToolProgressHint = "Processing...";

        /// <summary>Whether the chat panel is currently collapsed into the FAB.</summary>
        public bool IsCollapsed { get; private set; }

        private Label _streamingLabel;
        private bool _isStreaming;

        /// <summary>
        /// True once the streaming bubble's rendered text hit <see cref="MaxAssistantRenderChars"/>;
        /// later chunks still reach the full-response accumulator but are no longer rendered.
        /// </summary>
        private bool _streamingRenderCapReached;

        private bool _isSending; // WHY: prevents Shift+Enter sending while AI is busy

        /// <summary>
        /// The running turn's inbox: a line the player sends while it runs goes here and reaches the model at the
        /// turn's next step (<see cref="LlmTurnInbox"/>). Null between turns.
        /// </summary>
        private LlmTurnInbox _activeInbox;

        /// <summary>
        /// Lines sent while the panel was still busy but the turn no longer took lines (it was already ending); they
        /// start a turn of their own when it is over.
        /// </summary>
        private readonly List<string> _lateLines = new();

        private bool _stopRequestedByUser;
        private bool _isStopping;
        private bool _isClearing;

        private bool _lastPublishedBusy;

        /// <summary>
        /// True only while this component owns an enabled Unity lifecycle. Set before any OnEnable work and
        /// cleared before any OnDisable cancellation/busy callback so reentrant submits cannot cross trees.
        /// </summary>
        private bool _lifecycleActive;

        /// <summary>
        /// Set once by <see cref="OnDestroy"/>. Unlike <see cref="_lifecycleActive"/> it never comes back: a stop or
        /// abandon that arrives afterwards has nothing left to cancel and must not arm a new root source that
        /// nobody would dispose.
        /// </summary>
        private bool _destroyed;

        /// <summary>
        /// Monotonic counter incremented when turn/lifecycle ownership changes: start, Stop/abandon, or
        /// panel disable. Turn code captures the value at start and compares it before mutating shared
        /// UI/busy state, so a superseded turn that is still unwinding (e.g. after an agent switch or an
        /// immediate disable/enable cycle) can never write into the newer turn's bubbles.
        /// </summary>
        private int _currentTurnGeneration;

        /// <summary>
        /// When an assistant turn streams prose, then a tool round runs, then more prose arrives,
        /// the post-tool prose must land in a NEW bubble (claude/cursor behaviour). This flag marks
        /// that the in-flight streaming bubble was sealed at a tool-round boundary; the next visible
        /// prose chunk opens a fresh bubble instead of appending to the old (now-resolved) one.
        /// </summary>
        private bool _streamingBubbleSealed;

        /// <summary>
        /// Prose bubbles opened during the current turn, in order. A turn is split into several bubbles
        /// when tool rounds run between prose (see <see cref="_streamingBubbleSealed"/>), and only this
        /// class knows where those boundaries are: <see cref="OnResponseReceived"/> receives the whole
        /// turn CONCATENATED, with nothing to say which part landed in which bubble.
        /// <para>
        /// Without this list a host that post-processes bubbles (markdown rendering, syntax highlighting,
        /// per-bubble actions) has to rediscover them from the visual tree by CSS class and text
        /// matching — brittle guesswork that silently breaks exactly when a turn is split. A shipping
        /// host hit that: the whole response was re-rendered into the LAST bubble, so the prose before
        /// the tool call was shown twice and the sealed bubble stayed unrendered.
        /// </para>
        /// </summary>
        private readonly List<Label> _turnStreamingBubbles = new();

        /// <summary>
        /// Prose bubbles of the current (or last completed) turn, in the order they were opened. A turn
        /// split by tool rounds has more than one, and each holds only its own segment of the answer.
        /// Valid from the first streamed chunk until the next turn starts, so it can be read from
        /// <see cref="OnResponseReceived"/> and from work scheduled shortly after it.
        /// </summary>
        protected IReadOnlyList<Label> TurnStreamingBubbles => _turnStreamingBubbles;

        private ICoreAiChatBubbleRenderer _bubbleRenderer;
        private bool _bubbleRendererChosen;

        /// <summary>
        /// What assistant bubbles show. Null keeps plain labels. Unless a host sets it, the panel takes
        /// <see cref="CoreAiChatMarkdownBubbles.CreateDefaultFor"/> on its first message: Markdown when the optional
        /// renderer package is installed, plain labels otherwise or when this type overrides
        /// <see cref="CreateMessageBubble"/>. User bubbles and tool-call lines always stay plain.
        /// </summary>
        public ICoreAiChatBubbleRenderer BubbleRenderer
        {
            get
            {
                if (!_bubbleRendererChosen)
                {
                    _bubbleRendererChosen = true;
                    _bubbleRenderer = CoreAiChatMarkdownBubbles.CreateDefaultFor(panel: this);
                }

                return _bubbleRenderer;
            }
            set
            {
                _bubbleRenderer = value;
                _bubbleRendererChosen = true;
            }
        }

        /// <summary>Tracks the in-flight tool round so ToolRoundStarted can carry the last tool name.</summary>
        private string _lastToolNameInTurn;

        /// <summary>1-based iteration index inside the current turn.</summary>
        private int _toolRoundIterationInTurn;

        /// <summary>
        /// Stream-gap diagnostic: if the orchestrator goes silent for more than this many seconds
        /// between chunks, log one Info line so the host can tell "model slow" from "UI lost a chunk".
        /// </summary>
        private const double StreamGapWarnSeconds = 5.0;

        /// <summary>Runtime overrides for hotkeys. <c>null</c> = follow <see cref="config"/> (or built-in defaults if config is null).</summary>
        private bool? _runtimeOverrideOpenChatShortcutEnabled;

        private KeyCode? _runtimeOverrideOpenChatHotkey;
        private bool? _runtimeOverrideEscapeChatShortcuts;
        private bool? _runtimeOverrideChatRequiresVisibleCursor;

        /// <summary>Tracks the previous frame's cursor-gated input-allowed state so <see cref="Update"/>
        /// can detect the allowed → blocked transition and release keyboard focus exactly once.</summary>
        private bool? _wasChatInputAllowed;

        private readonly ThinkBlockStreamFilter _thinkFilter = new(allowOrphanClose: false);
        private bool _streamingStartedVisible;
        private bool _nonStreamAssistantOutputStarted;

        /// <summary>
        /// Prevents duplicate deferred scroll jobs; nested <c>schedule.Execute</c> calls can
        /// destabilize ScrollView layout and leave the scrollbar at an old position.
        /// </summary>
        private bool _streamingScrollScheduled;

        /// <summary>
        /// At most one pending <see cref="ScrollToBottom"/> chain per burst of appended messages, so a
        /// flood of <see cref="AddMessage"/> calls does not stack five scheduler jobs per message.
        /// </summary>
        private bool _scrollToBottomScheduled;

        // WHY: the row the current turn is anchored to (first assistant row, or the latest revealed card),
        // and how — pinned by its top or revealed with the minimal scroll. Reset at turn start and on
        // every user message so the next answer anchors again. Only used when ScrollAnchor is not Bottom.
        private VisualElement _turnAnchorRow;
        private TurnAnchorMode _turnAnchorMode;

        private enum TurnAnchorMode
        {
            Start,
            Reveal
        }

        private IVisualElementScheduledItem _typingAnimation;
        private VisualElement _typingDots;

        /// <summary>
        /// Typing-row state kept OUTSIDE the visual tree, so a <c>PanelRenderer</c> rebuild mid-turn can
        /// be restored by <see cref="ApplyPanelStateToTree"/> instead of silently dropping the indicator.
        /// </summary>
        private bool _typingIndicatorVisible;

        private bool _typingToolProgressHintActive;

        protected CoreAiChatService _chatService;
        private IActorIdentityProvider _actorIdentityProvider;

        public virtual CoreAiChatService ChatService
        {
            get => _chatService;
            set
            {
                if (_chatService == null && value != null && MessageScroll != null &&
                    (GetMessageScrollChildCount() == 0 || (GetMessageScrollChildCount() == 1 &&
                        MessageScroll.contentContainer[0].ClassListContains(cls: "coreai-chat-line--greeting"))))
                {
                    MessageScroll.Clear();
                    _visibleTranscript = null;
                }
                _chatService = value;
                RefreshAgentDropdown();
                if (isActiveAndEnabled && Root != null)
                {
                    HydrateStartupMessagesFromStore();
                    TryRegisterToolCallChatDisplay();
                }
            }
        }

        /// <summary>Receives the actor identity provider owned by host composition.</summary>
        internal void SetActorIdentityProvider(IActorIdentityProvider actorIdentityProvider)
        {
            _actorIdentityProvider = actorIdentityProvider ??
                                     throw new ArgumentNullException(paramName: nameof(actorIdentityProvider));
        }

        private CancellationTokenSource _cts;
        private CancellationTokenSource _activeRequestCts;
        private CancellationTokenSource _compactCommandCts;
        private ActorContext? _activeRequestActor;
        private string _activeRequestTraceId = "";

        /// <summary>On user message sent event.</summary>
        public event Action<string> OnUserMessageSent;

        /// <summary>
        /// Raised when text the user typed was longer than <see cref="ICoreAiChatOptions.MaxMessageLength"/> and
        /// was cut before sending. Arguments: the typed length (after trimming) and the limit. Raised after the
        /// warning is logged and before <see cref="OnMessageSending"/>, so a host can tell the user their message
        /// was shortened. Host-submitted text (<see cref="SubmitMessageFromExternalAsync"/>,
        /// <see cref="SubmitMessageFromExternalResultAsync"/>) is never cut and never raises this.
        /// </summary>
        public event Action<int, int> OnMessageTruncated;

        /// <summary>On ai response completed event.</summary>
        public event Action<string> OnAiResponseCompleted;

        /// <summary>
        /// Raised when the chat panel enters or leaves a busy state.
        /// </summary>
        public event Action<bool> BusyStateChanged;

        /// <summary>
        /// Raised when int.
        /// </summary>
        public event Action<int, string> ToolRoundStarted;

        /// <summary>Is busy.</summary>
        public bool IsBusy => _isSending || _isStreaming || _isStopping || _isClearing;

        /// <summary>
        /// Current turn generation.
        /// </summary>
        public int CurrentTurnGeneration => _currentTurnGeneration;

        private CoreAi.ToolExecutedHandler? _toolExecutedChatHandler;

        private ICoreAiChatOptions Options => _runtimeOptions ?? (config != null ? config : DefaultOptions);
        private ICoreAiChatTextOptions TextOptions => Options as ICoreAiChatTextOptions ?? DefaultOptions;

        private bool IsWorldSpacePanelRenderer()
        {
            return _panelRenderer != null &&
                   _panelRenderer.panelSettings != null &&
                   _panelRenderer.panelSettings.renderMode == PanelRenderMode.WorldSpace;
        }

        private bool IsElementReadyForStyle(VisualElement element)
        {
            if (element == null || element.panel == null) return false;

            return Root == null || Root.panel == null || element.panel == Root.panel;
        }

        public void SetRuntimeOptions(ICoreAiChatOptions options)
        {
            string previousRole = ActiveRoleId;
            _runtimeOptions = options;
            if (!_hasPlayerRoleOverride) _activeRoleId = null;
            string role = ActiveRoleId;
            _roleChoices = null;
            RefreshAgentDropdown();

            if (!string.Equals(a: previousRole, b: role, comparisonType: StringComparison.Ordinal))
            {
                if (IsRequestInProgress) StopActiveGeneration(outgoingRoleId: previousRole);
                EnsureCameraToolForActiveRole();
                RefreshApiProfileControls();
            }

            if (isActiveAndEnabled && Root != null)
            {
                ApplyConfig();
                HydrateStartupMessagesFromStore();
                ApplyShortcutTooltips();
            }
        }

        public void ClearRuntimeOptions()
        {
            SetRuntimeOptions(options: null);
        }

        protected virtual void Awake()
        {
            _cts = new CancellationTokenSource();
            ConfigureWebGlKeyboardInput();
        }

        /// <summary>
        /// Releases global WebGL keyboard capture so browser input fields and the chat panel receive text.
        /// </summary>
        private static void ConfigureWebGlKeyboardInput()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            WebGLInput.captureAllKeyboardInput = false;
#endif
        }

        /// <summary>
        /// Polls keyboard shortcuts, updates long-request feedback, and reapplies responsive layout.
        /// </summary>
        protected virtual void Update()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (WebGLInput.captureAllKeyboardInput)
            {
                WebGLInput.captureAllKeyboardInput = false;
            }
#endif
            TickChatInputCursorGating();
            PollChatToggleShortcuts();
            TickLongRequestHint();
            RefreshUsageLine();
            RefreshRetryStatus();
        }

        private void MarkUsageDirty()
        {
            Interlocked.Exchange(location1: ref _usageDirty, value: 1);
        }

        private void RefreshUsageLine()
        {
            try
            {
                RefreshUsageLineCore();
            }
            catch (Exception)
            {
                // WHY: An optional telemetry source must never replace a chat result or interrupt turn cleanup.
                if (_usageLine != null)
                {
                    _usageLine.text = "";
                    _usageLine.style.display = DisplayStyle.None;
                }
            }
        }

        private void RefreshUsageLineCore()
        {
            if (_usageLine == null) return;
            ICoreAiUsageTracker tracker = UsageTracker;
            if (!ReferenceEquals(objA: tracker, objB: _subscribedUsageTracker))
            {
                if (_subscribedUsageTracker != null) _subscribedUsageTracker.Changed -= MarkUsageDirty;
                _subscribedUsageTracker = tracker;
                if (tracker != null) tracker.Changed += MarkUsageDirty;
                MarkUsageDirty();
            }

            CoreAiChatUsageOptions options = UsageDisplayOptions;
            bool changed = _lastUsageVisible != options.ShowUsage || _lastCostVisible != options.ShowCost ||
                           _lastContextVisible != options.ShowContextUsage ||
                           _lastContextWindow != options.ContextWindowTokens ||
                           !string.Equals(a: _lastCurrencySymbol, b: options.CurrencySymbol,
                               comparisonType: StringComparison.Ordinal);
            if (Interlocked.Exchange(location1: ref _usageDirty, value: 0) == 0 && !changed) return;
            _lastUsageVisible = options.ShowUsage;
            _lastCostVisible = options.ShowCost;
            _lastContextVisible = options.ShowContextUsage;
            _lastContextWindow = options.ContextWindowTokens;
            _lastCurrencySymbol = options.CurrencySymbol;
            if (CoreAiApiUsage.UsesDeviceUsageStore(tracker: tracker)) CoreAiApiUsage.Flush();
            string text = CoreAiChatUsageFormatter.Format(snapshot: tracker?.GetSnapshot(), options: options);
            _usageLine.text = text;
            _usageLine.style.display = text.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void RefreshRetryStatus()
        {
            if (_retryStatusLine == null) return;
            string status = _activeUiProgress?.Status ?? "";
            if (status.Length > 0 && !string.IsNullOrEmpty(value: _activeUiEndpoint))
                status = _activeUiEndpoint + " - " + status;
            if (_retryStatusLine.text == status) return;
            _retryStatusLine.text = status;
            _retryStatusLine.style.display = status.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private Label ResolveOrCreateStatusLine(string name, bool compact = false)
        {
            Label line = Root.Q<Label>(name: name);
            if (line != null)
            {
                line.EnableInClassList(className: "coreai-chat-compact-status", enable: compact);
                return line;
            }

            line = new Label { name = name, pickingMode = PickingMode.Ignore, focusable = false };
            line.EnableInClassList(className: "coreai-chat-compact-status", enable: compact);
            line.style.fontSize = 12;
            line.style.color = new Color(r: 0.77f, g: 0.86f, b: 0.91f, a: 0.8f);
            if (!compact) line.style.whiteSpace = WhiteSpace.Normal;
            line.style.flexShrink = 0;
            line.style.paddingLeft = 12;
            line.style.paddingRight = 12;
            line.style.paddingBottom = 4;
            line.style.display = DisplayStyle.None;
            VisualElement parent = ChatContainer ?? Root;
            VisualElement inputRow = InputField?.parent;
            if (inputRow?.parent == parent) parent.Insert(index: parent.IndexOf(element: inputRow), element: line);
            else parent.Add(child: line);
            return line;
        }

        protected virtual void OnEnable()
        {
            CoreAiBackend.LocalModelDiscoveryChanged -= ClearLocalModelRecovery;
            CoreAiBackend.LocalModelDiscoveryChanged += ClearLocalModelRecovery;
            _lifecycleActive = true;

            if (_embeddedHostMode)
            {
                InitializeEmbeddedHost();
                return;
            }

            _panelRenderer = GetComponent<PanelRenderer>();
            if (_panelRenderer != null)
            {
                CoreAiPanelFonts.ApplyTo(panel: _panelRenderer.panelSettings);
                CoreAiPanelBlending.ApplyTo(panel: _panelRenderer.panelSettings);
                _panelRenderer.RegisterUIReloadCallback(callback: OnPanelRendererUiReloaded);
                return;
            }

            UIDocument uiDoc = GetComponent<UIDocument>();
            if (uiDoc == null)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] PanelRenderer or UIDocument component not found on this GameObject!");
                return;
            }

            CoreAiPanelFonts.ApplyTo(panel: uiDoc.panelSettings);
            CoreAiPanelBlending.ApplyTo(panel: uiDoc.panelSettings);
            InitializeUiRoot(rootElement: uiDoc.rootVisualElement);
        }

        private void OnPanelRendererUiReloaded(PanelRenderer renderer, VisualElement rootElement)
        {
            InitializeUiRoot(rootElement: rootElement);
        }

        private void InitializeUiRoot(VisualElement rootElement)
        {
            if (rootElement == null)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] UI root is not ready.");
                return;
            }

            UnbindUiCallbacks(ignoreReleasedElements: true);
            StopTypingAnimation();
            ResetUiReferences();

            Root = rootElement;
            ApplyFixedWorldSpaceSize(rootElement: Root);
            if (customStyleSheet != null) Root.styleSheets.Add(styleSheet: customStyleSheet);

            BindUI();
            InitService();
            ApplyConfig();
            HydrateStartupMessagesFromStore();
            TryRegisterToolCallChatDisplay();
        }

        /// <summary>
        /// Creates a chat panel that renders into a caller-supplied <see cref="VisualElement"/> instead of
        /// a <see cref="UIDocument"/>/<c>PanelRenderer</c>, so the whole chat can be embedded inside another
        /// UI Toolkit surface (e.g. a CoreAI Hub tab). The panel lives on a dedicated hidden
        /// <see cref="GameObject"/>; destroy it via <see cref="UnityEngine.Object.Destroy(UnityEngine.Object)"/>
        /// on <see cref="Component.gameObject"/> when the host element goes away.
        /// </summary>
        /// <param name="host">Container the chat UI is instantiated into. Must be non-null.</param>
        /// <param name="chatTemplate">
        /// Chat UXML (e.g. <c>CoreAiChat.uxml</c>) cloned into <paramref name="host"/>. When null the panel
        /// binds directly to <paramref name="host"/>, which only works if it already contains the chat tree.
        /// </param>
        /// <param name="chatStyleSheet">Optional stylesheet added to the cloned chat root.</param>
        /// <param name="chatConfig">Optional chat configuration asset.</param>
        /// <param name="gameObjectName">Name for the backing GameObject.</param>
        /// <param name="runtimeOptions">Options available on the embedded panel's first bind.</param>
        public static CoreAiChatPanel CreateEmbedded(
            VisualElement host,
            VisualTreeAsset chatTemplate,
            StyleSheet chatStyleSheet = null,
            CoreAiChatConfig chatConfig = null,
            string gameObjectName = "CoreAiChatPanel (Embedded)",
            ICoreAiChatOptions runtimeOptions = null)
        {
            if (host == null) throw new ArgumentNullException(paramName: nameof(host));

            GameObject go = new(name: gameObjectName);
            go.SetActive(value: false); // WHY: configure the panel before OnEnable runs
            CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
            panel._embeddedHostMode = true;
            panel._embeddedHost = host;
            panel._embeddedChatTemplate = chatTemplate;
            panel._embeddedStyleSheet = chatStyleSheet;
            panel._runtimeOptions = runtimeOptions;
            if (chatConfig != null) panel.config = chatConfig;

            go.SetActive(value: true); // WHY: triggers Awake + OnEnable -> InitializeEmbeddedHost
            return panel;
        }

        private void InitializeEmbeddedHost()
        {
            if (_embeddedHost == null)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] Embedded host mode requested without a host element.");
                return;
            }

            // WHY: the chat tree must be attached to a live panel before styles/layout apply, mirroring
            // the UIDocument path where rootVisualElement is already panel-attached in OnEnable.
            _embeddedHost.RegisterCallback<AttachToPanelEvent>(callback: OnEmbeddedHostAttached);
            _embeddedHost.RegisterCallback<DetachFromPanelEvent>(callback: OnEmbeddedHostDetached);
            if (_embeddedHost.panel != null) BuildEmbeddedChatTree();
        }

        private void OnEmbeddedHostAttached(AttachToPanelEvent evt)
        {
            BuildEmbeddedChatTree();
        }

        private void OnEmbeddedHostDetached(DetachFromPanelEvent evt)
        {
            // WHY: a detached host sends no FocusOut or PointerLeave; a Hub tab switch or a closed Hub otherwise left
            // this panel reported as typing or hovered, and the game behind kept its input captured.
            ClearUiFocus();
        }

        private void BuildEmbeddedChatTree()
        {
            if (_embeddedTreeBuilt || _embeddedHost == null || _embeddedHost.panel == null) return;

            _embeddedTreeBuilt = true;

            // WHY: OnDisable drops the UI references but leaves the already-inserted tree parented to the
            // host, so a re-enable must rebind that tree. Cloning a second one would stack two chats.
            VisualElement chatRoot = _embeddedChatRoot;
            if (chatRoot == null || (chatRoot != _embeddedHost && chatRoot.parent != _embeddedHost))
            {
                if (_embeddedChatTemplate != null)
                {
                    chatRoot = _embeddedChatTemplate.CloneTree();
                    chatRoot.style.flexGrow = 1f;
                    _embeddedHost.Add(child: chatRoot);
                    NeutralizeFloatingContainer(chatRoot: chatRoot);
                }
                else
                {
                    chatRoot = _embeddedHost;
                }

                _embeddedChatRoot = chatRoot;
            }

            if (_embeddedStyleSheet != null && !chatRoot.styleSheets.Contains(styleSheet: _embeddedStyleSheet))
                chatRoot.styleSheets.Add(styleSheet: _embeddedStyleSheet);

            InitializeUiRoot(rootElement: chatRoot);
        }

        /// <summary>
        /// The standalone chat container (<c>coreai-chat-root</c> / <c>.coreai-chat-container</c>) is a
        /// floating panel: <c>position: absolute</c>, a fixed 650×910, anchored bottom-right. Embedded in a
        /// host that clips overflow (e.g. a Hub tab), that fixed height overflows and the top of the panel —
        /// the header with the clear / collapse / agent controls — is clipped away. In embedded mode we
        /// override those styles so the container flows inside and fills the host instead of floating.
        /// </summary>
        private static void NeutralizeFloatingContainer(VisualElement chatRoot)
        {
            if (chatRoot == null) return;

            chatRoot.style.flexGrow = 1f;
            chatRoot.style.width = Length.Percent(value: 100);
            chatRoot.style.height = Length.Percent(value: 100);

            VisualElement container = chatRoot.Q(className: "coreai-chat-container");
            if (container == null) return;

            // WHY: .coreai-chat-embedded strips the floating border/radius, but the container's fixed 650×910
            // and bottom-right anchoring resist USS/inline overrides on this Unity version, so pin it absolute
            // top-left and drive its exact pixel size from the wrapper's resolved geometry to avoid left-clip.
            container.AddToClassList(className: "coreai-chat-embedded");

            // WHY: re-assert position AND size on every layout pass. Doing it inside the GeometryChanged callback
            // (post-layout) makes it stick where a one-shot pre-layout set was being clobbered back to the
            // container's floating right/bottom:24 anchor (it resolved to a −24 offset on all sides).
            void Sync()
            {
                container.style.position = Position.Absolute;
                container.style.left = 0f;
                container.style.top = 0f;
                container.style.right = 0f;
                container.style.bottom = 0f;

                float w = chatRoot.resolvedStyle.width;
                float h = chatRoot.resolvedStyle.height;
                if (w > 1f) container.style.width = w;

                if (h > 1f) container.style.height = h;
            }

            chatRoot.RegisterCallback<GeometryChangedEvent>(_ => Sync());
            Sync();
        }

        private void ApplyFixedWorldSpaceSize(VisualElement rootElement)
        {
            if (_panelRenderer == null ||
                rootElement == null ||
                rootElement.panel == null ||
                _panelRenderer.panelSettings == null ||
                _panelRenderer.panelSettings.renderMode != PanelRenderMode.WorldSpace ||
                _panelRenderer.worldSpaceSizeMode != WorldSpaceSizeMode.Fixed)
                return;

            Vector2 size = _panelRenderer.worldSpaceSize;
            if (size.x <= 0f || size.y <= 0f) return;

            rootElement.style.width = size.x;
            rootElement.style.height = size.y;
            rootElement.style.minWidth = size.x;
            rootElement.style.minHeight = size.y;
            rootElement.style.maxWidth = size.x;
            rootElement.style.maxHeight = size.y;
            rootElement.style.flexGrow = 0;
            rootElement.style.flexShrink = 0;
        }

        protected virtual void Start()
        {
            if (_embeddedHostMode)
            {
                // WHY: a Hub tab always shows the expanded chat; the FAB/collapse affordance and the
                // persisted collapsed pref are meaningless inside an embedded surface.
                SetCollapsed(collapsed: false, persist: false);
                return;
            }

            bool defaultCollapsed = IsMobileScreen();
            bool collapsed = PlayerPrefs.GetInt(key: CollapsedPrefsKey, defaultValue: defaultCollapsed ? 1 : 0) == 1;
            SetCollapsed(collapsed: collapsed, persist: false);
        }

        protected virtual void OnDisable()
        {
            CoreAiBackend.LocalModelDiscoveryChanged -= ClearLocalModelRecovery;
            ClearLocalModelRecovery();
            ClearUiFocus();
            // WHY: BusyStateChanged(false) is raised later by teardown and handlers may submit reentrantly.
            // Publish lifecycle ownership first so that submit is rejected before it can reach a provider.
            _lifecycleActive = false;
            // WHY: the single decision point for "should the turn be aborted". The generation used to move
            // on ANY disable while the flag was checked only when cancelling the request - so a host that
            // had turned cancellation off still lost the answer: the very first chunk saw itself as stale,
            // left the enumeration, the service closed the orchestrator's iterator early, and the
            // orchestrator's finally wrote only the student's own line into history. With false the turn
            // stays the owner of the generation, the request and the busy flags: nobody interrupted it, so
            // it is obliged to run to the end and be recorded - see CancelsActiveRequestOnDisable.
            if (CancelsActiveRequestOnDisable)
            {
                bool invalidatedActiveTurn = InvalidateTurnOwnershipOnDisable();
                CancelActiveRequestOnDisable();
                if (invalidatedActiveTurn)
                    // WHY: the stale turn is no longer allowed to clear these flags in its own finally. Reset
                    // them here, under lifecycle ownership, so an immediate OnEnable can start a successor.
                    ResetBusyStateWithoutCancellation();
            }

            if (_embeddedHost != null)
            {
                _embeddedHost.UnregisterCallback<AttachToPanelEvent>(callback: OnEmbeddedHostAttached);
                _embeddedHost.UnregisterCallback<DetachFromPanelEvent>(callback: OnEmbeddedHostDetached);
            }

            if (_panelRenderer != null) _panelRenderer.UnregisterUIReloadCallback(callback: OnPanelRendererUiReloaded);

            TryUnregisterToolCallChatDisplay();
            UnbindUiCallbacks(ignoreReleasedElements: true);
            StopTypingAnimation();
            ResetUiReferences();

            // WHY: ResetUiReferences() nulls Root/SendButton/…, so the tree must be re-bound on the next
            // OnEnable. Leaving the flag set made BuildEmbeddedChatTree() return early, InitializeUiRoot()
            // never ran again and the embedded chat rendered but answered nothing.
            _embeddedTreeBuilt = false;
        }

        /// <summary>
        /// Transfers turn ownership away from the lifecycle being disabled before the panel drops its UI tree.
        /// Only for panels that cancel on disable (<see cref="CancelsActiveRequestOnDisable"/>): a host that
        /// keeps the turn alive must leave the generation alone, or the turn sees itself as stale on the
        /// next chunk and abandons the stream before the reply reaches history.
        /// </summary>
        private bool InvalidateTurnOwnershipOnDisable()
        {
            bool hasActiveTurn = IsRequestInProgress || IsCancellationSourceActive(source: _activeRequestCts);
            // WHY: cancellation is cooperative and its continuation may run after an immediate OnEnable.
            // Move generation on EVERY disable, even if stop already cleared the visible busy flags/CTS,
            // so every continuation born in the old lifecycle sees itself as stale against a rebound tree.
            Interlocked.Increment(location: ref _currentTurnGeneration);
            return hasActiveTurn;
        }

        /// <summary>
        /// Whether the active request is cancelled when the panel is disabled.
        /// <para>
        /// The package default is <c>true</c>: the panel is gone, so there is nobody left to show the answer
        /// to. The turn becomes stale (the generation moves on), the request is cancelled, and the busy
        /// flags are reset right here.
        /// </para>
        /// <para>
        /// But on a host where the chat is part of a lesson, disabling the panel only means "the person
        /// stepped out of focus" (in the host that is Esc). The teacher's turn must not be cut off over
        /// that: the person on the other side interrupted nothing, yet on their return they were shown
        /// "nothing was answered". A host whose history lives outside the panel overrides this property to
        /// <c>false</c> and gets a turn played through to the end: <see cref="OnDisable"/> touches neither
        /// the generation nor the request nor the busy flags - the turn stays the current one, runs to the
        /// end of the stream (the answer reaches the orchestrator's history and the role's feed cache),
        /// calls <see cref="OnResponseReceived"/> and clears busy itself in its own <c>finally</c>. While it
        /// runs the panel is busy: no new message will be sent, and the teacher will not be interrupted.
        /// </para>
        /// <para>
        /// The UI tree is released on disable regardless (<see cref="ResetUiReferences"/>): after that the
        /// turn has nowhere to draw, and it does not draw. Once the tree is bound again (re-enable, a
        /// <c>PanelRenderer</c> reload), the answer segment being streamed at that moment opens a bubble in
        /// the new tree in full - from the start of the segment, not from its tail. Segments already shown
        /// before the disable (up to a tool boundary) are not carried over into the new tree: the next
        /// hydration from the store brings them back.
        /// </para>
        /// </summary>
        protected virtual bool CancelsActiveRequestOnDisable => true;

        /// <summary>
        /// Cancels the in-flight request when the panel component is disabled, so a hidden/disabled
        /// standalone panel never keeps a zombie streaming turn alive. The Hub collapse path is
        /// unaffected: collapsing only toggles a USS class and never disables the panel GameObject,
        /// so generation intentionally keeps running while the Hub is collapsed. Hosts that own the
        /// transcript outside the panel opt out via <see cref="CancelsActiveRequestOnDisable"/>; the
        /// single decision point is <see cref="OnDisable"/>, this method assumes the opt-out was checked.
        /// </summary>
        private void CancelActiveRequestOnDisable()
        {
            CancellationTokenSource active = _activeRequestCts;
            if (!IsCancellationSourceActive(source: active)) return;

            try
            {
                active.Cancel();
            }
            catch (Exception ex)
            {
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] OnDisable: active request cancel failed: {ex.Message}");
            }
        }

        protected virtual void OnDestroy()
        {
            foreach (LocalizedCaption caption in _captions) caption.Dispose();
            _captions.Clear();
            ClearUiFocus();
            _lifecycleActive = false;
            _destroyed = true;
            DetachRoutingUi();
            _roleTranscripts.Clear();
            // WHY cancel-only for the request source: the turn that created it may still be unwinding (a scene
            // change destroys the panel mid-turn), and it reads that source in its catch/finally. Disposing it here
            // turned an ordinary cancellation into ObjectDisposedException, logged as a provider error. The turn's
            // own finally is the single owner that disposes it. The root source is not read by a running turn after
            // it started (its token was linked at the start), so it is cancelled, disposed and forgotten here.
            CancellationTokenSource active = _activeRequestCts;
            if (IsCancellationSourceActive(source: active))
                try
                {
                    active.Cancel();
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] OnDestroy: active request cancel failed: {ex.Message}");
                }

            CancellationTokenSource root = _cts;
            _cts = null;
            if (root != null)
            {
                try
                {
                    root.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                root.Dispose();
            }
        }

        private readonly List<LocalizedCaption> _captions = new();
        private Button _examplesButton;
        private DropdownField _agentDropdown;
        private Label _roleTooltip;
        private Button _apiProfileToggle;
        private Label _apiProfileTooltip;
        private string _activeRoleId;
        private bool _hasPlayerRoleOverride;
        private IPlayerChatRoleStore _loadedPlayerRoleStore;

        /// <summary>Host override for storing the player's role. Null uses the endpoint registry adapter.</summary>
        public IPlayerChatRoleStore PlayerRoleStore { get; set; }

        private IPlayerChatRoleStore EffectivePlayerRoleStore => PlayerRoleStore ?? _chatService?.PlayerRoleStore ??
            (_routingUiController ?? _chatService?.RoutingController) as IPlayerChatRoleStore;
        private bool _agentSwitchingEnabled;
        private bool _apiSwitchingEnabled;
        private bool _examplesEnabled;
        private bool _apiSelectorExpanded;
        private ICoreAiRoutingUiController _routingUiController;
        private Func<VisualElement> _endpointPopupBounds;
        private Action _openModelSettings;
        private IReadOnlyList<string> _roleChoices;
        private IVisualElementScheduledItem _refreshRoles;
        private OrchestratorChatDriver _transcriptDriver;
        private OrchestrationChatOverlayBridge _orchestrationTranscript;
        private readonly Dictionary<(string Role, string Actor, string World, AgentMemoryScope Scope),
            List<VisualElement>> _roleTranscripts = new();
        private (string Role, string Actor, string World, AgentMemoryScope Scope)? _visibleTranscript;
        private object _transcriptRevision = new();

        /// <summary>The role currently driving the chat — the runtime-switched role when agent switching is
        /// active, otherwise the configured role. Used for history hydration, tool-call display, and stop/clear
        /// so switching agents re-targets the whole panel, not just outgoing requests.</summary>
        private string ActiveRoleId => _activeRoleId ?? Options?.RoleId ?? BuiltInAgentRoleIds.Agent;

        /// <summary>
        /// Enables the agent/role dropdown at runtime (e.g. from a demo controller). Safe to call before or
        /// after the UI is built; the dropdown appears once the chat header exists.
        /// </summary>
        public void EnableAgentSwitching()
        {
            _agentSwitchingEnabled = true;
            RefreshAgentDropdown();
        }

        /// <summary>
        /// Enables the compact "≡" example-prompts menu at runtime (e.g. from a demo controller). Off by
        /// default so the base chat ships without demo-flavoured example prompts; safe to call before or
        /// after the UI is built.
        /// </summary>
        public void EnableExamplePrompts()
        {
            _examplesEnabled = true;
            TryBuildExamplesButton();
        }

        /// <summary>
        /// Enables the optional API profile control. The selector stays collapsed until the user opens it.
        /// </summary>
        public void EnableApiSwitching(bool expanded = false)
        {
            if (_destroyed) return;
            _apiSwitchingEnabled = true;
            CoreAiRoutingUi.ControllerChanged -= HandleRoutingControllerChanged;
            CoreAiRoutingUi.ControllerChanged += HandleRoutingControllerChanged;
            AttachRoutingController(controller: CoreAiRoutingUi.Controller);
            TryBuildApiProfileControls();
            if (expanded && !_apiSelectorExpanded) ToggleApiProfileSelector();
            else if (!expanded && _apiSelectorExpanded) CloseEndpointPopup();
        }

        /// <summary>Sets the window that bounds the endpoint menu and the host's Model navigation action.</summary>
        public void ConfigureEndpointPopup(Func<VisualElement> bounds, Action openModelSettings)
        {
            CloseEndpointPopup();
            _endpointPopupBounds = bounds;
            _openModelSettings = openModelSettings;
        }

        /// <summary>Releases routing subscriptions before the owner destroys the panel.</summary>
        public void DetachRoutingUi()
        {
            CloseEndpointPopup();
            _apiSwitchingEnabled = false;
            CoreAiRoutingUi.ControllerChanged -= HandleRoutingControllerChanged;
            AttachRoutingController(controller: null);
        }

        /// <summary>Whether the optional API profile selector is currently expanded.</summary>
        public bool IsApiSelectorExpanded => _apiSelectorExpanded;

        /// <summary>Selected routing profile id for the active agent role.</summary>
        public string SelectedRoutingProfileId => ResolveSelectedProfileId();

        private void TryBuildApiProfileControls()
        {
            if (!_apiSwitchingEnabled || _apiProfileToggle != null || HeaderTitle == null) return;

            VisualElement header = HeaderTitle.parent;
            if (header == null) return;

            header.AddToClassList(className: "coreai-chat-header--with-api");
            int insertIndex = _agentDropdown != null
                ? header.IndexOf(element: _agentDropdown) + 1
                : header.IndexOf(element: HeaderTitle) + 1;

            _apiProfileToggle = new Button(clickEvent: ToggleApiProfileSelector)
            {
                text = CoreAiLocalization.Current.Get(key: CoreAiStringKeys.ChatPanelApi, fallback: "API")
            };
            _apiProfileToggle.AddToClassList(className: "coreai-chat-api-toggle");
            _apiProfileTooltip = AddRuntimeTooltip(trigger: _apiProfileToggle, host: header.parent ?? header,
                canShow: () => !_apiSelectorExpanded);
            _captions.Add(item: new LocalizedCaption(key: CoreAiStringKeys.ChatPanelApi, fallback: "API",
                apply: _ => RefreshApiProfileControls()));
            header.Insert(index: insertIndex, element: _apiProfileToggle);
            RefreshApiProfileControls();
        }

        internal static Label AddRuntimeTooltip(VisualElement trigger, VisualElement host, Func<bool> canShow,
            string className = "coreai-chat-api-tooltip")
        {
            Label tooltip = new() { pickingMode = PickingMode.Ignore, enableRichText = false };
            tooltip.AddToClassList(className: className);
            string visibleClass = className + "--visible";
            void SetTooltipVisible(bool visible) => tooltip.EnableInClassList(className: visibleClass,
                enable: visible && canShow());
            trigger.RegisterCallback<PointerEnterEvent>(_ => SetTooltipVisible(visible: true));
            trigger.RegisterCallback<PointerLeaveEvent>(_ => SetTooltipVisible(visible: false));
            trigger.RegisterCallback<FocusInEvent>(_ => SetTooltipVisible(visible: true));
            trigger.RegisterCallback<FocusOutEvent>(_ => SetTooltipVisible(visible: false));
            host.Add(child: tooltip);
            return tooltip;
        }

        private VisualElement EndpointPopupBounds() =>
            _endpointPopupBounds?.Invoke() ?? ChatContainer ?? HeaderTitle?.parent?.parent ?? HeaderTitle?.parent;

        private bool CloseEndpointPopup()
        {
            return _apiSelectorExpanded && CoreAiPopupMenu.CloseWithin(bounds: EndpointPopupBounds());
        }

        private void ToggleApiProfileSelector()
        {
            if (_apiProfileToggle == null || CloseEndpointPopup()) return;
            IReadOnlyList<LlmEndpointSnapshot> endpoints = _routingUiController?.GetEndpoints() ?? Array.Empty<LlmEndpointSnapshot>();
            IReadOnlyList<LlmRuntimeProfile> profiles = _routingUiController?.GetProfiles() ?? Array.Empty<LlmRuntimeProfile>();
            List<CoreAiPopupMenu.Item> rows = new();
            string role = ActiveRoleId;
            string roleProfile = _routingUiController?.GetRoleProfileOverride(roleId: role) ?? "";
            string sharedProfile = _routingUiController is ICoreAiPlayerEndpointUiController
                ? _routingUiController.GetRoleProfileOverride(roleId: "*") ?? "" : "";
            bool hasRoleOverride = roleProfile != sharedProfile &&
                                   profiles.Any(predicate: profile => profile?.ProfileId == roleProfile);
            bool hasSharedRoute = profiles.Any(predicate: profile => profile?.ProfileId == sharedProfile);
            string routedEndpoint = (_routingUiController as ICoreAiPlayerEndpointUiController)
                ?.ResolveChatEndpointId(roleId: role);
            bool hasRoutedEndpoint = !string.IsNullOrEmpty(value: routedEndpoint) &&
                                     endpoints.Any(predicate: snapshot => snapshot?.Descriptor?.EndpointId == routedEndpoint);
            bool usesSharedEndpoint = !hasRoleOverride &&
                                      profiles.Any(predicate: profile => profile?.ProfileId == sharedProfile &&
                                          profile.EndpointId == routedEndpoint);
            if (_routingUiController != null)
                rows.Add(item: new CoreAiPopupMenu.Item(label: "Automatic", status: "For " + role,
                    select: () => ApplyEndpointChoice(select: () => _routingUiController.AssignProfileToRole(roleId: role,
                        profileId: "")), selected: !hasRoutedEndpoint && !hasRoleOverride && !hasSharedRoute));

            if (_routingUiController is ICoreAiPlayerEndpointUiController player)
            {
                rows.Add(item: new CoreAiPopupMenu.Item(label: "Automatic for chats",
                    select: () => ApplyEndpointChoice(select: () => player.SelectPlayerEndpoint(endpointId: ""))));
                foreach (LlmEndpointSnapshot snapshot in endpoints)
                {
                    LlmEndpointDescriptor endpoint = snapshot?.Descriptor;
                    if (endpoint == null) continue;
                    string id = endpoint.EndpointId;
                    string name = DescribeEndpointChoice(endpoint: endpoint);
                    if (endpoints.Any(predicate: other => other?.Descriptor is LlmEndpointDescriptor duplicate &&
                        duplicate.EndpointId != id && DescribeEndpointChoice(endpoint: duplicate) == name))
                        name = id + " · " + name;
                    string status = EndpointStateLabel(state: snapshot.State);
                    rows.Add(item: new CoreAiPopupMenu.Item(label: "Use for chats: " + name, select: () => ApplyEndpointChoice(
                        select: () => player.SelectPlayerEndpoint(endpointId: id)),
                        selected: usesSharedEndpoint && id == routedEndpoint,
                        status: status));
                    rows.Add(item: new CoreAiPopupMenu.Item(label: "Use for " + role + ": " + name, select: () => ApplyEndpointChoice(
                        select: () => player.SelectRoleEndpoint(roleId: role, endpointId: id)),
                        selected: !usesSharedEndpoint && id == routedEndpoint,
                        status: status));
                }
            }
            else if (_routingUiController != null)
            {
                foreach (LlmRuntimeProfile profile in profiles)
                {
                    if (profile == null || string.IsNullOrEmpty(value: profile.ProfileId)) continue;
                    string id = profile.ProfileId;
                    string name = DescribeRoutedProfile(profileId: id, profiles: profiles, endpoints: endpoints) ?? "Endpoint";
                    if (profiles.Any(predicate: p => p != null && p.ProfileId != id &&
                        DescribeRoutedProfile(profileId: p.ProfileId, profiles: profiles, endpoints: endpoints) == name))
                        name = id + " · " + name;
                    rows.Add(item: new CoreAiPopupMenu.Item(label: name, select: () => ApplyEndpointChoice(
                        select: () => _routingUiController.AssignProfileToRole(roleId: role, profileId: id)),
                        selected: id == roleProfile));
                }
            }

            rows.Add(item: new CoreAiPopupMenu.Item(label: "AI Settings > Model", select: OpenModelSettings));
            _apiSelectorExpanded = true;
            RefreshApiProfileControls();
            CoreAiPopupMenu.Show(anchor: _apiProfileToggle, bounds: EndpointPopupBounds(), items: rows, minimumWidth: 260,
                closed: () =>
                {
                    _apiSelectorExpanded = false;
                    RefreshApiProfileControls();
                });
        }

        private static string DescribeEndpointChoice(LlmEndpointDescriptor endpoint) =>
            string.IsNullOrWhiteSpace(value: endpoint.DisplayName)
                ? LlmEndpointDescriptor.DeriveDisplayName(baseUrl: endpoint.BaseUrl, model: endpoint.Model)
                : endpoint.DisplayName;

        private void OpenModelSettings()
        {
            if (_openModelSettings != null) _openModelSettings();
            else LlmSetupNavigation.Request(failureId: Guid.NewGuid().ToString(format: "N"), reason: "Choose an endpoint and model.");
        }

        private void ApplyEndpointChoice(Func<CoreAiRoutingUiResult> select)
        {
            CoreAiRoutingUiResult result = select();
            if (!string.IsNullOrWhiteSpace(value: result.Message))
                AddMessage(text: result.Message, isUser: false);
            RefreshApiProfileControls();
        }

        private void HandleRoutingControllerChanged()
        {
            if (!_apiSwitchingEnabled || _destroyed) return;
            CloseEndpointPopup();
            AttachRoutingController(controller: CoreAiRoutingUi.Controller);
            RefreshApiProfileControls();
        }

        private void AttachRoutingController(ICoreAiRoutingUiController controller)
        {
            if (ReferenceEquals(objA: _routingUiController, objB: controller)) return;

            if (_routingUiController != null) _routingUiController.Changed -= RefreshApiProfileControls;

            _routingUiController = controller;
            if (_routingUiController != null) _routingUiController.Changed += RefreshApiProfileControls;
        }

        private void RefreshApiProfileControls()
        {
            if (_apiProfileToggle == null) return;

            IReadOnlyList<LlmRuntimeProfile> profiles = _routingUiController?.GetProfiles();
            IReadOnlyList<LlmEndpointSnapshot> endpoints = _routingUiController?.GetEndpoints();
            string selectedId = _routingUiController?.GetProfileForRole(roleId: ActiveRoleId) ?? "";
            string routedId = _routingUiController is ICoreAiPlayerEndpointUiController playerEndpoints
                ? playerEndpoints.ResolveChatEndpointId(roleId: ActiveRoleId)
                : !string.IsNullOrEmpty(value: selectedId) ? selectedId : _routingUiController?.GetProfileForRole(roleId: "*") ?? "";
            _apiProfileToggle.text = DescribeEffectiveEndpoint(endpointId: routedId, profiles: profiles,
                endpoints: endpoints, defaultProfileId: _routingUiController?.GetProfileForRole(roleId: "*"));
            _apiProfileToggle.EnableInClassList(className: "coreai-chat-api-toggle-active", enable: _apiSelectorExpanded);
            _apiProfileTooltip.text = _apiProfileToggle.text;
            if (_apiSelectorExpanded) _apiProfileTooltip.RemoveFromClassList(className: "coreai-chat-api-tooltip--visible");
        }

        internal static string DescribeEffectiveEndpoint(string endpointId, IReadOnlyList<LlmRuntimeProfile> profiles,
            IReadOnlyList<LlmEndpointSnapshot> endpoints, string defaultProfileId = "")
        {
            foreach (LlmEndpointSnapshot entry in endpoints ?? Array.Empty<LlmEndpointSnapshot>())
                if (entry?.Descriptor?.EndpointId == endpointId)
                    return !string.IsNullOrEmpty(value: entry.Descriptor.DisplayName) ? entry.Descriptor.DisplayName :
                        LlmEndpointDescriptor.DeriveDisplayName(baseUrl: entry.Descriptor.BaseUrl, model: entry.Descriptor.Model);
            string name = DescribeRoutedProfile(profileId: endpointId, profiles: profiles, endpoints: endpoints);
            if (name != null) return name;
            if (!string.IsNullOrWhiteSpace(value: defaultProfileId))
            {
                string fallback = DescribeRoutedProfile(profileId: defaultProfileId, profiles: profiles, endpoints: endpoints);
                if (fallback != null) return fallback;
            }
            return (profiles?.Count ?? 0) == 0 && (endpoints?.Count ?? 0) == 0 ? "host default" : "saved choice unavailable";
        }

        /// <summary>
        /// The name the API button shows for <paramref name="profileId"/>: the profile's or its endpoint's name (or the
        /// name derived from the endpoint's host and model), or "host default" when no route is set.
        /// </summary>
        internal static string DescribeRoutedProfile(string profileId, IReadOnlyList<LlmRuntimeProfile> profiles,
            IReadOnlyList<LlmEndpointSnapshot> endpoints)
        {
            string id = (profileId ?? "").Trim();
            if (id.Length == 0) return "host default";

            string endpointId = id;
            if (profiles != null)
                foreach (LlmRuntimeProfile profile in profiles)
                    if (profile != null && string.Equals(a: profile.ProfileId, b: id, comparisonType: StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrWhiteSpace(value: profile.DisplayName)) return profile.DisplayName.Trim();
                        if (!string.IsNullOrWhiteSpace(value: profile.EndpointId)) endpointId = profile.EndpointId;
                    }

            if (endpoints != null)
                foreach (LlmEndpointSnapshot snapshot in endpoints)
                {
                    LlmEndpointDescriptor endpoint = snapshot?.Descriptor;
                    if (endpoint == null ||
                        !string.Equals(a: endpoint.EndpointId, b: endpointId, comparisonType: StringComparison.Ordinal))
                        continue;

                    return string.IsNullOrWhiteSpace(value: endpoint.DisplayName)
                        ? LlmEndpointDescriptor.DeriveDisplayName(baseUrl: endpoint.BaseUrl, model: endpoint.Model)
                        : endpoint.DisplayName.Trim();
                }

            return null;
        }

        private string ResolveSelectedProfileId()
        {
            string id = _routingUiController?.GetProfileForRole(roleId: ActiveRoleId) ?? "";
            foreach (LlmRuntimeProfile profile in _routingUiController?.GetProfiles() ?? Array.Empty<LlmRuntimeProfile>())
                if (profile?.ProfileId == id) return id;
            return "";
        }

        private static string EndpointStateLabel(LlmEndpointLifecycleState state) => state switch
        {
            LlmEndpointLifecycleState.Ready => "Ready",
            LlmEndpointLifecycleState.Failed => "Failed",
            LlmEndpointLifecycleState.Inactive => "Inactive",
            _ => "Checking"
        };

        private IReadOnlyList<string> OfferedRoles => _chatService?.PlayerChatRoles ?? AgentMemoryPolicy.DefaultPlayerChatRoles;

        private void RefreshAgentDropdown()
        {
            if (HeaderTitle?.parent == null) return;
            if (!_agentSwitchingEnabled && !Options.AllowAgentSwitching)
            {
                _agentDropdown?.RemoveFromHierarchy();
                _roleTooltip?.RemoveFromHierarchy();
                _agentDropdown = null;
                _roleTooltip = null;
                _roleChoices = null;
                return;
            }
            IReadOnlyList<string> roles = OfferedRoles;
            if (ReferenceEquals(objA: _roleChoices, objB: roles)) return;
            _roleChoices = roles;
            string previous = ActiveRoleId;
            if (_hasPlayerRoleOverride && _chatService != null &&
                _chatService.ResolveChatRole(roleId: previous, notice: out _, playerSelection: true) != previous)
            {
                if (IsRequestInProgress) StopActiveGeneration(outgoingRoleId: previous);
                HydrateStartupMessagesFromStore();
                RefreshApiProfileControls();
            }

            if (roles.Count < 2)
            {
                _agentDropdown?.RemoveFromHierarchy();
                _roleTooltip?.RemoveFromHierarchy();
                _agentDropdown = null;
                _roleTooltip = null;
                return;
            }

            if (_agentDropdown == null)
            {
                _agentDropdown = new DropdownField();
                _agentDropdown.AddToClassList(className: "coreai-chat-agent-dropdown");
                _agentDropdown.RegisterValueChangedCallback(callback: OnAgentDropdownChanged);
                _agentDropdown.RegisterCallback<PointerDownEvent>(callback: CoreAiPopupMenu.BeginDropdown, useTrickleDown: TrickleDown.TrickleDown);
                _agentDropdown.RegisterCallback<PointerUpEvent>(evt => CoreAiPopupMenu.OpenDropdown(evt: evt, bounds: EndpointPopupBounds()),
                    useTrickleDown: TrickleDown.TrickleDown);
                _agentDropdown.RegisterCallback<NavigationSubmitEvent>(evt => CoreAiPopupMenu.OpenDropdown(evt: evt, bounds: EndpointPopupBounds()),
                    useTrickleDown: TrickleDown.TrickleDown);
                _agentDropdown.RegisterCallback<GeometryChangedEvent>(_ => FitRoleValue());
                VisualElement header = HeaderTitle.parent;
                header.Insert(index: header.IndexOf(element: HeaderTitle) + 1, element: _agentDropdown);
                _roleTooltip = AddRuntimeTooltip(trigger: _agentDropdown, host: header.parent ?? header,
                    canShow: () => !string.IsNullOrEmpty(value: _agentDropdown?.tooltip));
                _roleTooltip.name = "coreai-chat-full-role";
            }

            _agentDropdown.choices = new List<string>(collection: roles);
            _agentDropdown.SetValueWithoutNotify(newValue: ActiveRoleId);
            FitRoleValue();
        }

        private void FitRoleValue()
        {
            TextElement text = _agentDropdown?.Q<TextElement>(className: "unity-base-popup-field__text");
            if (text?.panel == null) return;
            _agentDropdown.tooltip = _agentDropdown.value;
            if (_roleTooltip != null) _roleTooltip.text = _agentDropdown.value;
            float width = text.MeasureTextSize(textToMeasure: _agentDropdown.value, width: 0,
                widthMode: VisualElement.MeasureMode.Undefined, height: 0,
                heightMode: VisualElement.MeasureMode.Undefined).x;
            if (!float.IsNaN(f: width)) _agentDropdown.style.width = Mathf.Ceil(f: width) + 38;
        }

        private void OnAgentDropdownChanged(ChangeEvent<string> evt)
        {
            if (_chatService == null ||
                _chatService.ResolveChatRole(roleId: evt.newValue, notice: out _, playerSelection: true) != evt.newValue) return;

            string previousRole = ActiveRoleId;
            _activeRoleId = evt.newValue;
            _hasPlayerRoleOverride = true;
            _loadedPlayerRoleStore = EffectivePlayerRoleStore;

            EnsureCameraToolForActiveRole();

            // WHY: re-target the panel to the newly selected role. Stop any in-flight turn for the
            // *previous* role so its late streaming output does not bleed into the newly selected
            // role's transcript, then reload this role's chat history.
            if (isActiveAndEnabled)
            {
                if (previousRole != ActiveRoleId) StopActiveGeneration(outgoingRoleId: previousRole);
                HydrateStartupMessagesFromStore();
            }

            RefreshApiProfileControls();
            string saveError = EffectivePlayerRoleStore?.SavePlayerChatRole(roleId: evt.newValue);
            if (!string.IsNullOrWhiteSpace(value: saveError)) AppendSessionNotice(text: saveError);
        }

        protected virtual void BindUI()
        {
            ChatContainer = ResolveChatContainer(root: Root);
            MessageScroll = Root.Q<ScrollView>(name: "coreai-chat-scroll");
            _wheelFollow?.Dispose();
            _wheelFollow = MessageScroll != null ? CoreAiWheelScroll.Follow(root: MessageScroll) : null;
            InputField = Root.Q<TextField>(name: "coreai-chat-input");
            BindUiFocusReporting();
            SendButton = Root.Q<Button>(name: "coreai-chat-send");
            ClearButton = Root.Q<Button>(name: "coreai-chat-clear");
            CollapseButton = Root.Q<Button>(name: "coreai-chat-collapse");
            FabButton = Root.Q<Button>(name: "coreai-chat-fab");
            TypingIndicator = Root.Q<VisualElement>(name: "coreai-typing-indicator");
            TypingAvatar = Root.Q<VisualElement>(name: "coreai-typing-avatar");
            TypingLabel = Root.Q<Label>(name: "coreai-typing-label");
            _typingDots = ResolveOrCreateTypingDots();
            HeaderTitle = Root.Q<Label>(name: "coreai-chat-header-title");
            HeaderIcon = Root.Q<VisualElement>(name: "coreai-chat-header-icon");
            _longRequestHint = Root.Q<Label>(name: "coreai-long-request-hint");
            _usageLine = ResolveOrCreateStatusLine(name: "coreai-chat-usage");
            _retryStatusLine = ResolveOrCreateStatusLine(name: "coreai-chat-retry-status", compact: true);
            MarkUsageDirty();
            RefreshUsageLine();
            RefreshRetryStatus();

            RefreshAgentDropdown();
            _refreshRoles = Root.schedule.Execute(updateEvent: RefreshChatSessionUi).Every(intervalMs: 250);
            TryBuildApiProfileControls();

            if (_longRequestHint != null) _longRequestHint.focusable = false;

            if (SendButton != null)
            {
                SendButton.RegisterCallback<ClickEvent>(callback: OnSendClicked);
                SendButton.focusable = false;
            }

            StopButton = ResolveOrCreateStopButton();
            if (StopButton != null)
            {
                StopButton.RegisterCallback<ClickEvent>(callback: OnStopClicked);
                StopButton.focusable = false;
            }

            if (ClearButton != null)
            {
                ClearButton.RegisterCallback<ClickEvent>(callback: OnClearClicked);
                ClearButton.focusable = false;
            }

            if (CollapseButton != null)
            {
                CollapseButton.RegisterCallback<ClickEvent>(callback: OnCollapseClicked);
                CollapseButton.focusable = false;
            }

            if (FabButton != null)
            {
                FabButton.RegisterCallback<ClickEvent>(callback: OnFabClicked);
                FabButton.focusable = false;
            }

            if (InputField != null)
                InputField.RegisterCallback<KeyDownEvent>(callback: OnInputKeyDown,
                    useTrickleDown: TrickleDown.TrickleDown);
            if (Root != null) _webText = CoreAiWebGlTextInput.Attach(root: Root);

            TryBuildExamplesButton();

            Root?.RegisterCallback<KeyDownEvent>(callback: OnRootKeyDown, useTrickleDown: TrickleDown.TrickleDown);

            if (MessageScroll != null) MessageScroll.focusable = false;

            if (HeaderTitle != null) HeaderTitle.focusable = false;

            if (HeaderIcon != null) HeaderIcon.focusable = false;

            BindFeedScrollTracking();
            ApplyPanelStateToTree();
            ApplyShortcutTooltips();
        }

        /// <summary>
        /// Pushes every piece of panel state that lives in the visual tree - USS classes and inline
        /// display - onto the elements <see cref="BindUI"/> just resolved.
        /// <para>
        /// The tree is not permanent. <c>PanelRenderer</c> rebuilds it (<c>RegisterUIReloadCallback</c>),
        /// and each rebuild runs <see cref="ResetUiReferences"/> + <see cref="BindUI"/> against brand-new
        /// elements that carry only what the UXML declares. Everything the panel had toggled since the
        /// last build was therefore dropped on the floor: most visibly the collapsed class, so
        /// <see cref="IsCollapsed"/> kept reporting "collapsed" while a fully expanded, history-filled
        /// chat was on screen - and whether it happened at all depended on whether the rebuild landed
        /// before or after <see cref="SetCollapsed"/>.
        /// </para>
        /// <para>
        /// Every state setter and the end of <see cref="BindUI"/> funnel through this one method, so a
        /// third path that applies state without re-applying it after a rebuild cannot appear.
        /// </para>
        /// </summary>
        protected void ApplyPanelStateToTree()
        {
            ChatContainer?.EnableInClassList(className: CollapsedClassName, enable: IsCollapsed);

            if (FabButton != null && IsElementReadyForStyle(element: FabButton))
                FabButton.style.display = IsCollapsed ? DisplayStyle.Flex : DisplayStyle.None;

            // WHY: a rebuild in the middle of a turn must not erase the "assistant is answering"
            // affordance - the request keeps running, so the indicator has to come back with the tree.
            if (_typingIndicatorVisible)
            {
                ShowTypingIndicator();
                if (_typingToolProgressHintActive) ApplyStreamingToolProgressTypingHint();
            }
            else
            {
                HideTypingIndicator();
            }

            ApplyClearButtonVisibility();
            UpdateSendButtonVisualState();
        }

        /// <summary>
        /// Adds a compact "Examples" menu button to the input row. Clicking it opens a UITK dropdown of the
        /// built-in <see cref="CoreAiChatExamples"/>; picking one INSERTS its text into the chat input (it is
        /// not auto-sent — the player presses send). Kept small so it does not clutter the default layout.
        /// </summary>
        private void TryBuildExamplesButton()
        {
            // WHY: opt-in (EnableExamplePrompts) so the base/production chat has no example menu — the
            // built-in examples are demo content and should only surface in the demo scenes.
            if (!_examplesEnabled || _examplesButton != null || InputField == null) return;

            VisualElement inputContainer = InputField.parent;
            if (inputContainer == null || CoreAiChatExamples.All.Count == 0) return;

            _examplesButton = new Button(clickEvent: ShowExamplesMenu)
            {
                // WHY: "≡" reads as a compact menu affordance and is a common glyph in the default font;
                // plain text so no image asset is required.
                text = "≡",
                tooltip = "Insert an example prompt"
            };
            _examplesButton.AddToClassList(className: "coreai-chat-examples-button");
            _examplesButton.focusable = false;
            inputContainer.Insert(index: 0, element: _examplesButton);
        }

        private void ShowExamplesMenu()
        {
            if (_examplesButton == null) return;

            List<CoreAiPopupMenu.Item> items = new();
            foreach (CoreAiChatExample example in CoreAiChatExamples.All)
            {
                items.Add(item: new CoreAiPopupMenu.Item(label: example.Title,
                    select: () => InsertExampleIntoInput(example: example)));
            }

            CoreAiPopupMenu.Show(anchor: _examplesButton, bounds: EndpointPopupBounds(), items: items);
        }

        /// <summary>
        /// Puts the example text into the input field without sending it, then focuses the input so the
        /// player can review or edit before pressing send.
        /// </summary>
        private void InsertExampleIntoInput(CoreAiChatExample example)
        {
            if (InputField == null || string.IsNullOrEmpty(value: example.Message)) return;

            InputField.value = example.Message;
            InputField.schedule.Execute(updateEvent: FocusInputField);
        }

        private static VisualElement ResolveChatContainer(VisualElement root)
        {
            if (root == null) return null;

            return root.name == "coreai-chat-root"
                ? root
                : root.Q<VisualElement>(name: "coreai-chat-root");
        }

        /// <summary>
        /// The UXML's stop button, or one made next to the send button for a custom UXML that predates it; null when
        /// there is no send button to stand beside.
        /// </summary>
        private Button ResolveOrCreateStopButton()
        {
            Button stop = Root?.Q<Button>(name: StopButtonElementName);
            if (stop != null || SendButton?.parent == null) return stop;

            stop = new Button { name = StopButtonElementName };
            stop.AddToClassList(className: "coreai-chat-send-button");
            stop.AddToClassList(className: SendButtonStopClassName);
            stop.AddToClassList(className: StopButtonClassName);
            stop.style.display = DisplayStyle.None;
            VisualElement row = SendButton.parent;
            row.Insert(index: row.IndexOf(element: SendButton), element: stop);
            return stop;
        }

        private void OnStopClicked(ClickEvent evt)
        {
            MarkInputEventHandled(evt: evt);
            try
            {
                if (Options.EnableStopGeneration) StopActiveGeneration();
            }
            catch (Exception ex)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] Stop button handler failed: {ex}");
                ResetBusyStateWithoutCancellation();
            }
        }

        private void UnbindUiCallbacks(bool ignoreReleasedElements)
        {
            _webText?.Dispose();
            _webText = null;
            TryUnregisterCallback<ClickEvent>(element: SendButton, callback: OnSendClicked,
                ignoreReleasedElements: ignoreReleasedElements);
            TryUnregisterCallback<ClickEvent>(element: StopButton, callback: OnStopClicked,
                ignoreReleasedElements: ignoreReleasedElements);
            TryUnregisterCallback<ClickEvent>(element: ClearButton, callback: OnClearClicked,
                ignoreReleasedElements: ignoreReleasedElements);
            TryUnregisterCallback<ClickEvent>(element: CollapseButton, callback: OnCollapseClicked,
                ignoreReleasedElements: ignoreReleasedElements);
            TryUnregisterCallback<ClickEvent>(element: FabButton, callback: OnFabClicked,
                ignoreReleasedElements: ignoreReleasedElements);
            TryUnregisterCallback<KeyDownEvent>(element: InputField, callback: OnInputKeyDown,
                ignoreReleasedElements: ignoreReleasedElements,
                useTrickleDown: TrickleDown.TrickleDown);
            TryUnregisterCallback<KeyDownEvent>(element: Root, callback: OnRootKeyDown,
                ignoreReleasedElements: ignoreReleasedElements, useTrickleDown: TrickleDown.TrickleDown);
            UnbindFeedScrollTracking(ignoreReleasedElements: ignoreReleasedElements);
        }

        private static void TryUnregisterCallback<TEventType>(
            VisualElement element,
            EventCallback<TEventType> callback,
            bool ignoreReleasedElements,
            TrickleDown useTrickleDown = TrickleDown.NoTrickleDown)
            where TEventType : EventBase<TEventType>, new()
        {
            if (element == null) return;

            try
            {
                element.UnregisterCallback(callback: callback, useTrickleDown: useTrickleDown);
            }
            catch (InvalidOperationException) when (ignoreReleasedElements)
            {
            }
        }

        private void ResetUiReferences()
        {
            ParkVisibleTranscript(resumingStream: IsRequestInProgress);
            if (_subscribedUsageTracker != null) _subscribedUsageTracker.Changed -= MarkUsageDirty;
            _subscribedUsageTracker = null;
            _usageLine = null;
            _retryStatusLine = null;
            // WHY: the dot animation belongs to the tree being dropped; leaving it running would keep
            // flipping a class on detached elements until the scheduler collected them.
            StopTypingAnimation();
            // WHY: embedded trees remain parented across OnDisable. Release before losing the reference so
            // host queries cannot keep seeing a dead stream as active until the next UI bind.
            ReleaseActiveStreamingBubble();
            Root = null;
            ChatContainer = null;
            _wheelFollow?.Dispose();
            _wheelFollow = null;
            MessageScroll = null;
            InputField = null;
            SendButton = null;
            StopButton = null;
            ClearButton = null;
            CollapseButton = null;
            FabButton = null;
            TypingIndicator = null;
            TypingAvatar = null;
            TypingLabel = null;
            _typingDots = null;
            HeaderTitle = null;
            HeaderIcon = null;
            _examplesButton = null;
            _agentDropdown = null;
            _roleTooltip?.RemoveFromHierarchy();
            _roleTooltip = null;
            _roleChoices = null;
            _refreshRoles?.Pause();
            _refreshRoles = null;
            CloseEndpointPopup();
            _apiProfileToggle = null;
            _apiProfileTooltip = null;
            _longRequestHint = null;
            // WHY: those bubbles belonged to the old visual tree; keeping them would hand a host
            // detached elements to post-process.
            _turnStreamingBubbles.Clear();
            // WHY: pending scheduler jobs do NOT die here — they keep firing on the old visual tree until
            // Unity detaches it, which is why every one of them is queued through
            // ScheduleOnMessageScroll and re-checks these fields before touching them. Clearing the flags
            // is only about the next bind: a stuck flag would block every scroll after a UI rebuild.
            _scrollToBottomScheduled = false;
            _streamingScrollScheduled = false;
            _pendingBottomSnapsCancelled = false;
            _readerReleasedAnchor = false;
            _turnAnchorRow = null;
            for (int i = 0; i < _recentProgrammaticScrollValues.Length; i++)
                _recentProgrammaticScrollValues[i] = float.NaN;
        }

        /// <summary>Relabels the live header, for a host that switches its string table at runtime.</summary>
        public void SetHeaderTitleText(string text)
        {
            if (HeaderTitle != null) HeaderTitle.text = text;
        }

        protected virtual void ApplyConfig()
        {
            ICoreAiChatOptions options = Options;

            if (HeaderTitle != null) HeaderTitle.text = options.HeaderTitle;

            if (HeaderIcon != null && config?.AiAvatarIcon != null && IsElementReadyForStyle(element: HeaderIcon))
                HeaderIcon.style.backgroundImage = Background.FromSprite(s: config.AiAvatarIcon);

            if (TypingAvatar != null && config?.AiAvatarIcon != null && IsElementReadyForStyle(element: TypingAvatar))
                TypingAvatar.style.backgroundImage = Background.FromSprite(s: config.AiAvatarIcon);

            if (ChatContainer != null) ApplyResponsiveSize(container: ChatContainer);

            ApplyStaticControlTexts();
            ApplyClearButtonVisibility();
            ApplyShortcutTooltips();
        }

        private void ApplyStaticControlTexts()
        {
            ICoreAiChatTextOptions textOptions = TextOptions;

            if (ClearButton != null)
            {
                ClearButton.text = TextOrDefault(text: textOptions.ClearButtonText,
                    fallback: CoreAiChatOptions.DefaultClearButtonText);
                ClearButton.tooltip =
                    TextOrDefault(text: textOptions.ClearButtonTooltip,
                        fallback: CoreAiChatOptions.DefaultClearButtonTooltip);
            }

            if (CollapseButton != null)
                CollapseButton.text =
                    TextOrDefault(text: textOptions.CollapseButtonText,
                        fallback: CoreAiChatOptions.DefaultCollapseButtonText);

            UpdateSendButtonVisualState();
        }

        private void ApplyClearButtonVisibility()
        {
            if (ClearButton == null) return;

            if (!IsElementReadyForStyle(element: ClearButton)) return;

            ClearButton.style.display = Options.ShowClearButton ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>
        /// Refreshes button tooltips and FAB glyphs from the effective hotkey settings.
        /// </summary>
        private void ApplyShortcutTooltips()
        {
            if (FabButton != null)
                FabButton.tooltip = IsOpenChatKeyboardShortcutEnabled()
                    ? FormatTemplate(
                        template: TextOptions.OpenChatWithHotkeyTooltipFormat,
                        fallback: CoreAiChatOptions.DefaultOpenChatWithHotkeyTooltipFormat,
                        token: "{hotkey}",
                        value: FormatHotkeyForTooltip(key: ResolvedOpenChatHotkey()))
                    : TextOrDefault(text: TextOptions.OpenChatTooltip,
                        fallback: CoreAiChatOptions.DefaultOpenChatTooltip);

            if (CollapseButton != null)
                CollapseButton.tooltip = IsEscapeChatShortcutEnabled()
                    ? TextOrDefault(text: TextOptions.CollapseButtonWithEscTooltip,
                        fallback: CoreAiChatOptions.DefaultCollapseButtonWithEscTooltip)
                    : TextOrDefault(text: TextOptions.CollapseButtonTooltip,
                        fallback: CoreAiChatOptions.DefaultCollapseButtonTooltip);

            Label fabIcon = Root?.Q<Label>(name: "coreai-chat-fab-icon");
            if (fabIcon != null)
                fabIcon.text = IsOpenChatKeyboardShortcutEnabled()
                    ? FormatHotkeyFabGlyph(key: ResolvedOpenChatHotkey())
                    : TextOrDefault(text: TextOptions.FabFallbackText,
                        fallback: CoreAiChatOptions.DefaultFabFallbackText);
        }

        private static string TextOrDefault(string text, string fallback)
        {
            return text ?? fallback;
        }

        private static string FormatTemplate(string template, string fallback, string token, string value)
        {
            return TextOrDefault(text: template, fallback: fallback)
                .Replace(oldValue: token, newValue: value ?? string.Empty);
        }

        private bool IsOpenChatKeyboardShortcutEnabled()
        {
            if (_runtimeOverrideOpenChatShortcutEnabled.HasValue) return _runtimeOverrideOpenChatShortcutEnabled.Value;

            return Options.EnableOpenChatKeyboardShortcut;
        }

        private bool IsEscapeChatShortcutEnabled()
        {
            if (_runtimeOverrideEscapeChatShortcuts.HasValue) return _runtimeOverrideEscapeChatShortcuts.Value;

            return Options.EnableEscapeChatShortcuts;
        }

        private bool IsChatRequiresVisibleCursorEnabled()
        {
            if (_runtimeOverrideChatRequiresVisibleCursor.HasValue)
                return _runtimeOverrideChatRequiresVisibleCursor.Value;

            return Options.ChatRequiresVisibleCursor;
        }

        /// <summary>
        /// True while a CoreAI text field other than this panel's own input has focus (the in-world chat overlay,
        /// a Hub page): the panel's polled open and Escape keys then belong to that field. Pure for EditMode tests.
        /// </summary>
        internal static bool IsAnotherSurfaceTyping(bool anySurfaceHasTextFocus, bool ownInputHasFocus)
        {
            return anySurfaceHasTextFocus && !ownInputHasFocus;
        }

        /// <summary>
        /// Whether chat hotkeys (open + Escape) should react right now, given cursor visibility gating.
        /// Pure so EditMode tests can cover every lock-mode/visibility combination without a live cursor.
        /// </summary>
        internal static bool IsChatInputAllowed(bool requiresVisibleCursor, bool cursorVisible, CursorLockMode lockMode)
        {
            return !requiresVisibleCursor || (cursorVisible && lockMode != CursorLockMode.Locked);
        }

        private bool IsChatInputAllowedNow()
        {
            return IsChatInputAllowed(
                requiresVisibleCursor: IsChatRequiresVisibleCursorEnabled(), cursorVisible: UnityEngine.Cursor.visible,
                lockMode: UnityEngine.Cursor.lockState);
        }

        /// <summary>
        /// Detects the allowed → blocked cursor-gating transition (cursor just got locked/hidden) and
        /// releases chat keyboard focus so movement keys never type into the chat input. Does not
        /// auto-refocus on the reverse transition — the player has to click/press the open hotkey again.
        /// </summary>
        private void TickChatInputCursorGating()
        {
            bool allowedNow = IsChatInputAllowedNow();
            if (_wasChatInputAllowed == true && !allowedNow) ReleaseChatKeyboardFocus();

            _wasChatInputAllowed = allowedNow;
        }

        private KeyCode ResolvedOpenChatHotkey()
        {
            if (_runtimeOverrideOpenChatHotkey.HasValue) return _runtimeOverrideOpenChatHotkey.Value;

            return config != null ? config.OpenChatHotkey : KeyCode.C;
        }

        private static string FormatHotkeyForTooltip(KeyCode key)
        {
            if (key >= KeyCode.A && key <= KeyCode.Z) return ((char)('A' + (key - KeyCode.A))).ToString();

            return key.ToString();
        }

        private static string FormatHotkeyFabGlyph(KeyCode key)
        {
            if (key >= KeyCode.A && key <= KeyCode.Z) return ((char)('A' + (key - KeyCode.A))).ToString();

            return key == KeyCode.None ? "..." : key.ToString().Length <= 3 ? key.ToString() : "...";
        }

        /// <summary>
        /// Applies desktop, mobile, or fullscreen sizing constraints to the chat container.
        /// </summary>
        private void ApplyResponsiveSize(VisualElement container)
        {
            if (!IsElementReadyForStyle(element: container) || IsWorldSpacePanelRenderer()) return;

            ICoreAiChatOptions options = Options;
            float configuredWidth = options.ChatWidth;
            float configuredHeight = options.ChatHeight;

            float screenWidth = Mathf.Max(a: 1f, b: Screen.width);
            float screenHeight = Mathf.Max(a: 1f, b: Screen.height);

            const float margin = 12f;
            float maxWidth = Mathf.Max(a: 280f, b: screenWidth - margin * 2f);
            float maxHeight = Mathf.Max(a: 320f, b: screenHeight - margin * 2f);

            bool useStretchLayout = options.UseFullscreenChat || IsMobileScreen();

            if (useStretchLayout)
            {
                if (options.UseFullscreenChat)
                    container.AddToClassList(className: FullscreenLayoutClassName);
                else
                    container.RemoveFromClassList(className: FullscreenLayoutClassName);

                if (IsMobileScreen())
                    container.AddToClassList(className: MobileClassName);
                else
                    container.RemoveFromClassList(className: MobileClassName);

                container.style.left = margin;
                container.style.right = margin;
                container.style.top = margin;
                container.style.bottom = margin;
                container.style.width = StyleKeyword.Auto;
                container.style.height = StyleKeyword.Auto;
                return;
            }

            container.RemoveFromClassList(className: FullscreenLayoutClassName);
            container.RemoveFromClassList(className: MobileClassName);

            container.style.left = StyleKeyword.Auto;
            container.style.top = StyleKeyword.Auto;
            container.style.right = 24f;
            container.style.bottom = 24f;
            container.style.width = Mathf.Min(a: configuredWidth, b: maxWidth);
            container.style.height = Mathf.Min(a: configuredHeight, b: maxHeight);
        }

        private static bool IsMobileScreen()
        {
            float w = Mathf.Max(a: 1f, b: Screen.width);
            float h = Mathf.Max(a: 1f, b: Screen.height);
            return w <= 720f || h <= 560f;
        }

        private void OnClearClicked(ClickEvent _)
        {
            ClearChat();
        }

        private void OnCollapseClicked(ClickEvent _)
        {
            SetCollapsed(collapsed: true, persist: true);
        }

        private void OnFabClicked(ClickEvent _)
        {
            SetCollapsed(collapsed: false, persist: true);
        }

        /// <summary>
        /// Switches the panel between expanded chat mode and the collapsed floating action button.
        /// </summary>
        public void SetCollapsed(bool collapsed, bool persist = true)
        {
            bool changed = IsCollapsed != collapsed;
            IsCollapsed = collapsed;

            ApplyPanelStateToTree();

            if (persist) PlayerPrefs.SetInt(key: CollapsedPrefsKey, value: collapsed ? 1 : 0);

            if (collapsed)
            {
                ReleaseChatKeyboardFocus();
                Root?.schedule.Execute(updateEvent: ReleaseChatKeyboardFocus);
            }
            else
            {
                InputField?.schedule.Execute(updateEvent: FocusInputField);
            }

            if (changed) OnCollapsedStateChanged(collapsed: collapsed);
        }

        /// <summary>
        /// Called after the panel changes between expanded chat and collapsed FAB modes.
        /// </summary>
        /// <param name="collapsed">Whether the panel is now collapsed.</param>
        protected virtual void OnCollapsedStateChanged(bool collapsed)
        {
        }


        /// <summary>Resolved open-chat keyboard shortcut state after runtime overrides.</summary>
        public bool EffectiveOpenChatKeyboardShortcutEnabled => IsOpenChatKeyboardShortcutEnabled();

        /// <summary>Resolved open-chat hotkey after runtime overrides.</summary>
        public KeyCode EffectiveOpenChatHotkey => ResolvedOpenChatHotkey();

        /// <summary>Resolved escape-shortcut state after runtime overrides.</summary>
        public bool EffectiveEscapeChatShortcutsEnabled => IsEscapeChatShortcutEnabled();

        /// <summary>Resolved cursor-gating state after runtime overrides.</summary>
        public bool EffectiveChatRequiresVisibleCursor => IsChatRequiresVisibleCursorEnabled();

        /// <summary>
        /// Overrides whether the runtime open-chat keyboard shortcut is enabled.
        /// </summary>
        public void SetRuntimeOpenChatKeyboardShortcutEnabled(bool? enabled)
        {
            _runtimeOverrideOpenChatShortcutEnabled = enabled;
            ApplyShortcutTooltips();
        }

        /// <summary>
        /// Overrides the runtime hotkey used to open chat.
        /// </summary>
        public void SetRuntimeOpenChatHotkey(KeyCode? hotkey)
        {
            _runtimeOverrideOpenChatHotkey = hotkey;
            ApplyShortcutTooltips();
        }

        /// <summary>
        /// Overrides whether Escape can blur or collapse the chat panel.
        /// </summary>
        public void SetRuntimeEscapeChatShortcutsEnabled(bool? enabled)
        {
            _runtimeOverrideEscapeChatShortcuts = enabled;
            ApplyShortcutTooltips();
        }

        /// <summary>
        /// Overrides whether chat hotkeys require a visible, unlocked mouse cursor (see
        /// <see cref="ICoreAiChatOptions.ChatRequiresVisibleCursor"/>).
        /// </summary>
        public void SetRuntimeChatRequiresVisibleCursor(bool? requiresVisibleCursor)
        {
            _runtimeOverrideChatRequiresVisibleCursor = requiresVisibleCursor;
        }

        /// <summary>Clears runtime hotkey overrides so the panel uses configuration defaults again.</summary>
        public void ClearRuntimeHotkeyOverrides()
        {
            _runtimeOverrideOpenChatShortcutEnabled = null;
            _runtimeOverrideOpenChatHotkey = null;
            _runtimeOverrideEscapeChatShortcuts = null;
            _runtimeOverrideChatRequiresVisibleCursor = null;
            ApplyShortcutTooltips();
        }

        private readonly string _uiFocusSurfaceId = "coreai.chat." + Guid.NewGuid().ToString(format: "N");
        private UiFocus.ICoreAiUiFocus _uiFocus;
        private bool _uiFocusResolved;
        private bool _inputHasFocus;
        private bool _pointerOverPanel;

        /// <summary>
        /// The UI focus service this panel reports its text focus and pointer hover to; resolved from the
        /// scene's CoreAI scope on first use unless a host supplies one here.
        /// </summary>
        public void SetUiFocus(UiFocus.ICoreAiUiFocus uiFocus)
        {
            _uiFocus?.Clear(surfaceId: _uiFocusSurfaceId);
            _uiFocus = uiFocus;
            _uiFocusResolved = true;
            ReportUiFocus();
        }

        private void BindUiFocusReporting()
        {
            InputField?.RegisterCallback<FocusInEvent>(_ => SetInputFocus(focused: true));
            InputField?.RegisterCallback<FocusOutEvent>(_ => SetInputFocus(focused: false));
            Root?.RegisterCallback<PointerEnterEvent>(_ => SetPointerOver(over: true));
            Root?.RegisterCallback<PointerLeaveEvent>(_ => SetPointerOver(over: false));
        }

        private void SetInputFocus(bool focused)
        {
            _inputHasFocus = focused;
            ReportUiFocus();
        }

        private void SetPointerOver(bool over)
        {
            _pointerOverPanel = over;
            ReportUiFocus();
        }

        private void ReportUiFocus()
        {
            UiFocus.ICoreAiUiFocus focus = ResolveUiFocus();
            focus?.Report(surfaceId: _uiFocusSurfaceId, textFocused: _inputHasFocus, pointerOver: _pointerOverPanel);
        }

        private void ClearUiFocus()
        {
            _inputHasFocus = false;
            _pointerOverPanel = false;
            _uiFocus?.Clear(surfaceId: _uiFocusSurfaceId);
        }

        private UiFocus.ICoreAiUiFocus ResolveUiFocus()
        {
            if (_uiFocusResolved) return _uiFocus;

            _uiFocus = FindSceneUiFocus();
            _uiFocusResolved = _uiFocus != null;
            return _uiFocus;
        }

        /// <summary>
        /// The UI focus service of the scene's CoreAI scope, or null while no scope is built; the fallback
        /// path for surfaces (this panel, the Hub) that the container does not construct.
        /// </summary>
        public static UiFocus.ICoreAiUiFocus FindSceneUiFocus()
        {
            CoreAILifetimeScope lifetimeScope =
                FindAnyObjectByType<CoreAILifetimeScope>(findObjectsInactive: FindObjectsInactive.Include);
            if (lifetimeScope?.Container == null) return null;

            try
            {
                return (UiFocus.ICoreAiUiFocus)lifetimeScope.Container.Resolve(
                    type: typeof(UiFocus.ICoreAiUiFocus));
            }
            catch (Exception)
            {
                return null;
            }
        }

        protected virtual void InitService()
        {
            TryResolveActorIdentityProviderFromScene();

            _chatService = CoreAiChatService.TryCreateFromScene();
            if (_chatService == null)
            {
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] CoreAiChatService not available (no CoreAILifetimeScope on scene?).");
                return;
            }

            EnsureCameraToolForActiveRole();
        }

        private bool TryResolveActorIdentityProviderFromScene()
        {
            CoreAILifetimeScope lifetimeScope =
                FindAnyObjectByType<CoreAILifetimeScope>(findObjectsInactive: FindObjectsInactive.Include);
            if (lifetimeScope?.Container == null) return false;

            try
            {
                SetActorIdentityProvider(
                    actorIdentityProvider: (IActorIdentityProvider)lifetimeScope.Container.Resolve(
                        type: typeof(IActorIdentityProvider)));
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] Resolve IActorIdentityProvider: {ex.Message}");
                return false;
            }
        }

        private IActorIdentityProvider ResolveActorIdentityProvider()
        {
            if (_actorIdentityProvider == null) TryResolveActorIdentityProviderFromScene();

            _actorIdentityProvider ??= CoreServicesInstaller.DefaultLocalHostIdentityProvider;
            return _actorIdentityProvider;
        }

        /// <summary>
        /// Gives the active chat agent the runtime camera tool when <see cref="ICoreAiChatOptions.EnableCameraTool"/>
        /// is on. No-op when the service or agent-vision wiring is absent (silent degrade for text-only /
        /// headless scenes). Called on service init and whenever the agent is switched.
        /// </summary>
        private void EnsureCameraToolForActiveRole()
        {
            if (_chatService == null || !Options.EnableCameraTool) return;

            _chatService.TryEnsureCameraToolForRole(roleId: ActiveRoleId, enabled: true);
        }

        /// <summary>
        /// Rebuilds the visible startup transcript from persisted chat history or the welcome message.
        /// </summary>
        protected virtual void HydrateStartupMessagesFromStore()
        {
            if (MessageScroll == null) return;

            string roleNotice = ResolveActiveChatRole();
            (string Role, string Actor, string World, AgentMemoryScope Scope) owner = GetTranscriptOwner();
            if (!_visibleTranscript.HasValue || !_visibleTranscript.Value.Equals(other: owner))
            {
                ParkVisibleTranscript();
                _visibleTranscript = owner;
                _readerReleasedAnchor = false;
                _readerFollowsBottom = true;
                _turnAnchorRow = null;
                if (_roleTranscripts.Remove(key: owner, value: out List<VisualElement> rows))
                {
                    foreach (VisualElement row in rows) MessageScroll.Add(child: row);
                }
                else
                {
                    TryAppendPersistedChatHistoryFromStore();
                    if (GetMessageScrollChildCount() == 0)
                    {
                        ICoreAiChatOptions options = Options;
                        if (_chatService != null && options.LoadPersistedChatOnStartup)
                            AppendSessionNotice(text: _chatService.DescribeChatSession(roleId: ActiveRoleId,
                                surface: options.HeaderTitle));
                        AppendGreeting();
                    }
                }
                ScrollToBottom();
            }
            if (roleNotice.Length > 0) AppendSessionNotice(text: roleNotice);
            if (_agentDropdown != null && _agentDropdown.value != ActiveRoleId)
                _agentDropdown.SetValueWithoutNotify(newValue: ActiveRoleId);
            FitRoleValue();
            AskUserBatch openQuestions = _activeAskUserSession?.Current;
            if (openQuestions != null && !ReferenceEquals(objA: openQuestions, objB: _shownAskUserBatch))
                OnAskUserOpened(batch: openQuestions);
        }

        /// <summary>
        /// Re-renders the visible transcript from the chat store, dropping the rows on screen and any parked copy of
        /// this transcript. <see cref="HydrateStartupMessagesFromStore"/> keeps the rows of a transcript that is
        /// already shown, so a host that changed the stored history itself (an import, a restore from its server)
        /// calls this to show what the store now holds. Role and actor switches restore their own transcripts and
        /// need no call.
        /// </summary>
        /// <returns>False, with nothing changed, while a turn is running: its bubbles live in the rows this drops.</returns>
        public bool ReloadTranscriptFromStore()
        {
            if (MessageScroll == null || IsBusy) return false;

            // WHY no Clear here: with no visible transcript the hydration clears the rows itself, after an override
            // of HydrateStartupMessagesFromStore has seen them (a host keeps its own rows, such as cards, that way).
            _roleTranscripts.Remove(key: GetTranscriptOwner());
            _turnStreamingBubbles.Clear();
            _turnAnchorRow = null;
            _visibleTranscript = null;
            HydrateStartupMessagesFromStore();
            return true;
        }

        private (string Role, string Actor, string World, AgentMemoryScope Scope) GetTranscriptOwner()
        {
            string roleId = ActiveRoleId;
            ActorContext actor = ResolveActorIdentityProvider().GetActorContext(roleId: roleId);
            if (_chatService != null) actor = _chatService.BindActorContext(actorContext: actor, roleId: roleId);
            return (roleId, actor.ActorId, actor.WorldId, actor.MemoryScope);
        }

        private void RefreshChatSessionUi()
        {
            RefreshAgentDropdown();
            RefreshOrchestrationRows();
        }

        internal void RefreshOrchestrationRows()
        {
            OrchestratorChatDriver driver = _chatService?.OrchestratorMode;
            if (!ReferenceEquals(objA: driver, objB: _transcriptDriver))
            {
                _transcriptDriver = driver;
                _orchestrationTranscript = driver == null ? null : new OrchestrationChatOverlayBridge(
                    driver: driver, status: null, activeTraceId: null, messages: new OrchestrationRows(panel: this));
            }
            if (_orchestrationTranscript == null || MessageScroll == null) return;

            HydrateStartupMessagesFromStore();
            string roleId = ActiveRoleId;
            ActorContext actor = ResolveActorIdentityProvider().GetActorContext(roleId: roleId);
            actor = _chatService.BindActorContext(actorContext: actor, roleId: roleId);
            string key = OrchestratorSessionRegistry.ResolveConversationKey(conversationId: null, actor: actor,
                leadRoleId: roleId);
            if (driver.Sessions.TryGet(conversationKey: key, session: out OrchestratorSession session))
            {
                _orchestrationTranscript.TickTranscript(session: session);
                if (CanStartAgentTurn() && !IsActionInProgress() &&
                    driver.TryTakeWake(conversationKey: key, wake: out LeadWake wake))
                    RunLeadWakeAsync(driver: driver, wake: wake).Forget();
            }
        }

        private async UniTask RunLeadWakeAsync(OrchestratorChatDriver driver, LeadWake wake)
        {
            try
            {
                AiTaskRequest request = BuildAiTaskRequest(userText: wake.Text, roleId: ActiveRoleId);
                request.TraceId = wake.TraceId;
                request.ConversationId = wake.ConversationKey;
                request.IsSubAgentWake = true;
                if (driver.Style != OrchestrationStyle.Team || !driver.Applies(request: request))
                {
                    driver.DeferWake(wake: wake);
                    return;
                }

                await RunAgentTurnAsync(userTextForModel: wake.Text, simulatedAssistantReply: null,
                    cancellationToken: CancellationToken.None, wakeRequest: request);
            }
            finally
            {
                driver.ReturnWake(wake: wake);
            }
        }

        private sealed class OrchestrationRows : IChatOverlayMessages, IChatOverlayTaskStatus
        {
            private readonly CoreAiChatPanel _panel;
            private readonly object _rowOwner = new();

            public OrchestrationRows(CoreAiChatPanel panel) => _panel = panel;

            public void PostSystemMessage(string text) => _panel.AppendStatusRow(text: text);

            public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System) =>
                _panel.AppendStatusRow(text: string.IsNullOrEmpty(value: speaker) ? text : speaker + ": " + text);

            public void UpsertTaskStatus(string key, string speaker, string text, string details)
            {
                ScrollView scroll = _panel.MessageScroll;
                if (scroll == null) return;

                const string rowClass = "coreai-chat-task-status";
                const string detailsClass = "coreai-chat-task-status__details";
                Foldout row = null;
                VisualElement content = scroll.contentContainer;
                for (int i = 0; i < content.childCount; i++)
                    if (content[i] is Foldout candidate && candidate.name == key &&
                        ReferenceEquals(objA: candidate.userData, objB: _rowOwner))
                    {
                        row = candidate;
                        break;
                    }

                bool add = row == null;
                Label reason;
                if (add)
                {
                    row = new Foldout { name = key, value = false, userData = _rowOwner };
                    row.AddToClassList(className: rowClass);
                    reason = new Label { enableRichText = false };
                    reason.AddToClassList(className: detailsClass);
                    row.Add(child: reason);
                }
                else
                {
                    reason = row.Q<Label>(className: detailsClass);
                }
                row.text = string.IsNullOrEmpty(value: speaker) ? text : speaker + ": " + text;
                reason.text = details;
                if (add) _panel.AppendTranscriptStatus(row: row);
            }
        }

        private void ParkVisibleTranscript(bool resumingStream = false)
        {
            Volatile.Write(location: ref _transcriptRevision, value: new object());
            if (MessageScroll != null)
            {
                if (_visibleTranscript.HasValue)
                {
                    // WHY: the live view also holds display-only messages and recovery buttons. The model
                    // history remains in the service's store and is never rebuilt from these rows.
                    List<VisualElement> rows = new();
                    foreach (VisualElement row in MessageScroll.contentContainer.Children())
                    {
                        // WHY: an in-flight stream reconstructs its open segment when it sees the new root.
                        if (resumingStream && _streamingLabel != null && row.Contains(_streamingLabel)) continue;
                        rows.Add(item: row);
                    }
                    _roleTranscripts[_visibleTranscript.Value] = rows;
                }
                MessageScroll.Clear();
            }
            _visibleTranscript = null;
        }

        private void AppendGreeting()
        {
            if (string.IsNullOrEmpty(value: Options.WelcomeMessage)) return;
            AppendMessageBubble(text: Options.WelcomeMessage, isUser: false)
                .AddToClassList(className: "coreai-chat-line--greeting");
        }

        private void AppendSessionNotice(string text)
        {
            AppendMessageBubble(text: text, isUser: false)?.AddToClassList(className: "coreai-chat-line--session");
        }

        private string ResolveActiveChatRole()
        {
            if (_chatService == null) return "";
            IPlayerChatRoleStore store = EffectivePlayerRoleStore;
            if (store != null && !ReferenceEquals(objA: store, objB: _loadedPlayerRoleStore))
            {
                _loadedPlayerRoleStore = store;
                string saved = store.ReadPlayerChatRole();
                if (!string.IsNullOrWhiteSpace(value: saved))
                {
                    _hasPlayerRoleOverride = true;
                    _activeRoleId = saved;
                }
            }
            string hostRole = Options.RoleId;
            if (_hasPlayerRoleOverride)
            {
                string selected = _chatService.ResolveChatRole(roleId: ActiveRoleId, notice: out string selectionNotice,
                    playerSelection: true);
                if (selectionNotice.Length == 0)
                {
                    _activeRoleId = selected;
                    return "";
                }

                string previous = ActiveRoleId;
                _hasPlayerRoleOverride = false;
                store?.SavePlayerChatRole(roleId: "");
                _activeRoleId = _chatService.ResolveChatRole(roleId: hostRole, notice: out _);
                return "The selected chat role '" + previous + "' is no longer available. Using " + _activeRoleId + ".";
            }
            _activeRoleId = _chatService.ResolveChatRole(roleId: _activeRoleId ?? hostRole, notice: out string notice);
            return notice;
        }

        /// <summary>
        /// Attempts to append persisted chat history from store and returns whether the operation succeeded.
        /// </summary>
        protected virtual void TryAppendPersistedChatHistoryFromStore()
        {
            if (MessageScroll == null) return;

            ICoreAiChatOptions options = Options;
            if (!options.LoadPersistedChatOnStartup) return;

            if (_chatService == null) return;

            string roleId = ActiveRoleId;
            int max = options.MaxPersistedMessagesForUi;
            ActorContext actor = ResolveActorIdentityProvider().GetActorContext(roleId: roleId);
            bool ok = _chatService.TryGetPersistedChatHistory(roleId: roleId, messages: out ChatMessage[] history,
                maxMessages: max, actorContext: actor);
            if (!ok) return;

            const int pageSize = 32;
            int olderEnd = Math.Max(val1: 0, val2: history.Length - pageSize);
            bool showToolCalls = options.ShowToolCallsInChat;
            AppendPersistedMessages(history: history, start: olderEnd, end: history.Length,
                showToolCalls: showToolCalls, insertAt: GetMessageScrollChildCount());
            if (olderEnd == 0) return;

            Button older = new()
            {
                text = CoreAiLocalization.Current.Get(key: CoreAiStringKeys.ChatPanelLoadOlder,
                    fallback: "Load older messages")
            };
            LocalizedCaption olderCaption = new(key: CoreAiStringKeys.ChatPanelLoadOlder,
                fallback: "Load older messages", apply: text => older.text = text);
            older.RegisterCallback<DetachFromPanelEvent>(callback: _ => olderCaption.Dispose());
            older.AddToClassList(className: "coreai-chat-history-older");
            older.clicked += () =>
            {
                if (MessageScroll?.Contains(child: older) != true) return;

                int start = Math.Max(val1: 0, val2: olderEnd - pageSize);
                AppendPersistedMessages(history: history, start: start, end: olderEnd, showToolCalls: showToolCalls,
                    insertAt: 1);
                olderEnd = start;
                if (olderEnd == 0) older.RemoveFromHierarchy();
            };
            MessageScroll.Insert(index: 0, element: older);
        }

        private void AppendPersistedMessages(ChatMessage[] history, int start, int end, bool showToolCalls, int insertAt)
        {
            for (int i = start; i < end; i++)
            {
                ChatMessage display = history[i];
                bool isUser = string.Equals(a: display.Role?.Trim(), b: "user",
                    comparisonType: StringComparison.OrdinalIgnoreCase);
                display.Content = FormatPersistedMessageForUi(content: display.Content ?? "", isUser: isUser);
                if (string.IsNullOrWhiteSpace(value: display.Content) ||
                    !ShouldRenderPersistedMessageForUi(message: display, showToolCallsInChat: showToolCalls))
                    continue;

                AppendMessageBubble(text: display.Content.TrimEnd(), isUser: isUser, restoreIndex: insertAt++);
            }
        }

        internal static bool ShouldRenderPersistedMessageForUi(ChatMessage message, bool showToolCallsInChat)
        {
            string role = message.Role?.Trim();
            if (string.Equals(a: role, b: "user", comparisonType: StringComparison.OrdinalIgnoreCase)) return true;

            if (string.Equals(a: role, b: "assistant", comparisonType: StringComparison.OrdinalIgnoreCase))
                return showToolCallsInChat || !IsToolLifecycleNotification(text: message.Content);

            return false;
        }

        internal static string FormatPersistedMessageForUi(string content, bool isUser)
        {
            if (!isUser || string.IsNullOrWhiteSpace(value: content)) return content ?? "";

            string trimmed = content.TrimStart();
            if (!trimmed.StartsWith(value: "{", comparisonType: StringComparison.Ordinal)) return content;

            try
            {
                string hint = JObject.Parse(json: trimmed)[propertyName: "hint"]?.ToString();
                return string.IsNullOrWhiteSpace(value: hint) ? content : hint;
            }
            catch (Exception ex)
            {
                // WHY: user text that merely starts with '{' is not guaranteed to be composer JSON;
                // rendering the raw content is the correct fallback, but never fail silently.
                Logger.LogDebug(feature: GameLogFeature.Core,
                    message:
                    $"[CoreAiChatPanel] Persisted message hint parse failed; rendering raw content: {ex.Message}");
                return content;
            }
        }

        /// <summary>Number of visual children currently hosted by the message scroll view.</summary>
        protected int GetMessageScrollChildCount()
        {
            if (MessageScroll == null) return 0;

            VisualElement content = MessageScroll.contentContainer;
            return content != null ? content.childCount : MessageScroll.childCount;
        }

        private static void MarkInputEventHandled(EventBase evt)
        {
            evt.StopImmediatePropagation();

            if (evt.target is VisualElement targetElement && targetElement.focusController != null)
            {
                targetElement.focusController.IgnoreEvent(evt: evt);
                return;
            }

            if (evt.currentTarget is VisualElement currentElement && currentElement.focusController != null)
                currentElement.focusController.IgnoreEvent(evt: evt);
        }

        private void OnSendClicked(ClickEvent evt)
        {
            MarkInputEventHandled(evt: evt);

            try
            {
                TrySendInput(fromButton: true);
            }
            catch (Exception ex)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] Send/stop button handler failed: {ex}");
                ResetBusyStateWithoutCancellation();
            }
        }

        private void OnInputKeyDown(KeyDownEvent evt)
        {
            bool isEnter =
                evt.keyCode == KeyCode.Return ||
                evt.keyCode == KeyCode.KeypadEnter ||
                evt.character == '\n' ||
                evt.character == '\r';

            if (!isEnter) return;

            bool sendOnShiftEnter = Options.SendOnShiftEnter;
            bool shouldSend = ShouldSubmitOnEnter(sendOnShiftEnter: sendOnShiftEnter, shiftHeld: evt.shiftKey);

            if (!shouldSend) return;

            MarkInputEventHandled(evt: evt);

            TrySendInput(fromButton: false);
        }

        private void OnRootKeyDown(KeyDownEvent evt)
        {
            if (IsEscape(evt: evt) && CoreAiPopupMenu.CloseWithin(bounds: EndpointPopupBounds()))
            {
                MarkInputEventHandled(evt: evt);
                return;
            }
            if (!IsChatInputAllowedNow()) return;

            if (IsCollapsed && IsOpenChatKeyboardShortcutEnabled() &&
                IsOpenChatHotkeyFromKeys(openHotkey: ResolvedOpenChatHotkey(), keyCode: evt.keyCode,
                    character: evt.character, ctrlHeld: evt.ctrlKey,
                    commandHeld: evt.commandKey, altHeld: evt.altKey))
            {
                MarkInputEventHandled(evt: evt);
                SetCollapsed(collapsed: false, persist: true);
                return;
            }

            if (!IsCollapsed && IsEscapeChatShortcutEnabled() && IsEscape(evt: evt))
            {
                MarkInputEventHandled(evt: evt);
                if (TryDismissQuestion()) return;
                if (IsRequestInProgress)
                {
                    if (Options.EnableStopGeneration) StopActiveGeneration();
                }
                else
                {
                    SetCollapsed(collapsed: true, persist: true);
                }
            }
        }

        /// <summary>Returns whether the supplied key state matches the configured open-chat shortcut.</summary>
        internal static bool IsOpenChatHotkeyFromKeys(
            KeyCode openHotkey,
            KeyCode keyCode,
            char character,
            bool ctrlHeld,
            bool commandHeld,
            bool altHeld)
        {
            if (ctrlHeld || commandHeld || altHeld) return false;

            if (openHotkey == KeyCode.None) return false;

            if (keyCode == openHotkey) return true;

            if (openHotkey >= KeyCode.A && openHotkey <= KeyCode.Z)
            {
                char expectedLower = (char)('a' + (openHotkey - KeyCode.A));
                return char.ToLowerInvariant(c: character) == expectedLower;
            }

            return false;
        }

        /// <summary>
        /// After a few seconds of visible assistant output in this turn, shows the configured hint under the typing row.
        /// </summary>
        private void TickLongRequestHint()
        {
            if (_longRequestHint == null || !IsElementReadyForStyle(element: _longRequestHint)) return;

            bool busy = IsLongRequestHintBusy();
            if (!busy)
            {
                ResetLongRequestHint();
                return;
            }

            if (float.IsNaN(f: _longRequestHintArmedSince)) _longRequestHintArmedSince = Time.realtimeSinceStartup;

            float elapsed = Time.realtimeSinceStartup - _longRequestHintArmedSince;
            if (elapsed < LongRequestHintMinSeconds)
            {
                _longRequestHint.style.display = DisplayStyle.None;
                return;
            }

            string tpl = Options.LongRequestHintFormat;
            if (string.IsNullOrWhiteSpace(value: tpl))
            {
                ResetLongRequestHint();
                return;
            }

            int sec = Mathf.Max(a: (int)LongRequestHintMinSeconds, b: Mathf.FloorToInt(f: elapsed));
            if (sec != _longRequestHintShownSeconds)
            {
                _longRequestHintShownSeconds = sec;
                _longRequestHint.text = tpl.Replace(oldValue: "{elapsed}", newValue: sec.ToString());
            }

            _longRequestHint.style.display = DisplayStyle.Flex;
        }

        /// <summary>
        /// Long-hint while the panel is busy on an LLM turn (typing, streaming, or non-stream wait).
        /// The timer starts when the request is sent, not after the first streamed character,
        /// because fast replies often never reach the hint threshold.
        /// </summary>
        private bool IsLongRequestHintBusy()
        {
            return _isSending && !_isStreaming;
        }

        private void ResetLongRequestHint()
        {
            _longRequestHintArmedSince = float.NaN;
            _longRequestHintShownSeconds = -1;
            if (_longRequestHint == null || !IsElementReadyForStyle(element: _longRequestHint)) return;

            _longRequestHint.style.display = DisplayStyle.None;
            _longRequestHint.text = string.Empty;
        }

        /// <summary>
        /// Handles keyboard shortcuts for opening, collapsing, and stopping the chat panel.
        /// </summary>
        private void PollChatToggleShortcuts()
        {
            try
            {
                if (!IsChatInputAllowedNow()) return;

                bool noUitkKeyboardFocus =
                    Root == null ||
                    Root.focusController == null ||
                    Root.focusController.focusedElement == null;

                if (!noUitkKeyboardFocus ||
                    IsAnotherSurfaceTyping(anySurfaceHasTextFocus: ResolveUiFocus()?.HoldsKeyboard ?? false,
                        ownInputHasFocus: _inputHasFocus)) return;

                if (IsCollapsed)
                {
                    if (IsOpenChatKeyboardShortcutEnabled() &&
                        Input.GetKeyDown(key: ResolvedOpenChatHotkey()) &&
                        !Input.GetKey(key: KeyCode.LeftControl) &&
                        !Input.GetKey(key: KeyCode.RightControl) &&
                        !Input.GetKey(key: KeyCode.LeftCommand) &&
                        !Input.GetKey(key: KeyCode.RightCommand) &&
                        !Input.GetKey(key: KeyCode.LeftAlt) &&
                        !Input.GetKey(key: KeyCode.RightAlt))
                        SetCollapsed(collapsed: false, persist: true);
                }
                else if (IsEscapeChatShortcutEnabled())
                {
                    if (Input.GetKeyDown(key: KeyCode.Escape))
                    {
                        if (_questionDismissedFrame == Time.frameCount || TryDismissQuestion()) return;
                        if (IsRequestInProgress)
                        {
                            if (Options.EnableStopGeneration) StopActiveGeneration();
                        }
                        else
                        {
                            SetCollapsed(collapsed: true, persist: true);
                        }
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                // WHY: legacy Input can throw during editor teardown / input-system switches; polling
                // resumes next frame, but keep a debug trace instead of swallowing silently.
                Logger.LogDebug(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] PollChatToggleShortcuts skipped this frame: {ex.Message}");
            }
        }

        private static bool IsEscape(KeyDownEvent evt)
        {
            return IsEscapeKey(keyCode: evt.keyCode, character: evt.character);
        }

        internal static bool IsEscapeKey(KeyCode keyCode, char character)
        {
            return keyCode == KeyCode.Escape || character == 27;
        }

        /// <summary>
        /// Whether an AI request/stream is currently in progress for this panel. `_isSending` covers the
        /// whole agent turn (RunAgentTurnAsync `finally`); `_isStreaming` stays true until the streaming
        /// enumerator fully completes (LLM chunks + orchestrator post-work) — do not clear it on
        /// `chunk.IsDone` alone. Public so host UI (e.g. the CoreAI Hub) can decide what Escape does
        /// without duplicating the panel's busy bookkeeping.
        /// </summary>
        public bool IsRequestInProgress => _isSending || _isStreaming;

        /// <summary>Effective "Enable Stop Generation" setting after config/runtime options.</summary>
        public bool EffectiveEnableStopGeneration => Options.EnableStopGeneration;

        /// <summary>
        /// Fires <see cref="BusyStateChanged"/> whenever <see cref="IsBusy"/> transitions.
        /// Call right after any mutation of <c>_isSending</c>/<c>_isStreaming</c>/<c>_isStopping</c>/<c>_isClearing</c>.
        /// </summary>
        private void RaiseBusyStateChangedIfChanged()
        {
            bool current = IsBusy;
            if (current == _lastPublishedBusy) return;

            _lastPublishedBusy = current;
            try
            {
                BusyStateChanged?.Invoke(obj: current);
            }
            catch (Exception ex)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] BusyStateChanged handler error: {ex}");
            }
        }

        /// <summary>
        /// Resets busy state without cancellation to its default state.
        /// </summary>
        /// <remarks>
        /// WHEN TO USE THIS vs <see cref="AbandonCurrentTurn"/>: this method only clears the four busy
        /// flags and the typing/streaming UI — it does NOT move <see cref="_currentTurnGeneration"/> and
        /// does NOT cancel the in-flight request. Use it when the turn itself is already finished or
        /// already being torn down by its own code path (e.g. a host reacting to
        /// <see cref="BusyStateChanged"/> after the turn's own <c>finally</c> already ran) and only the
        /// UI affordance needs a nudge.
        /// <para>
        /// Do NOT use this alone as a "the host gave up waiting" watchdog action: the turn keeps running
        /// underneath, <see cref="IsStaleTurn"/> still reports it as current, and when it eventually
        /// completes or fails it will append its own transcript/error bubble on top of whatever the host
        /// already told the player — a second, redundant message for one failure. For that case call
        /// <see cref="AbandonCurrentTurn"/> instead, which moves the turn generation AND cancels the
        /// request AND resets busy state (by calling this method) in one safe operation.
        /// </para>
        /// </remarks>
        public void ResetBusyStateWithoutCancellation()
        {
            _activeUiProgress = null;
            RefreshRetryStatus();
            HideTypingIndicator();
            _isSending = false;
            _isStreaming = false;
            _isStopping = false;
            _isClearing = false;
            FinishStreaming();
            UpdateSendButtonVisualState();
            RaiseBusyStateChangedIfChanged();
        }

        /// <summary>
        /// Lets a caller-owned watchdog (e.g. a host's own request timeout, independent of this panel's
        /// internal cancellation) honestly give up on the current turn instead of only hiding the busy
        /// UI while the turn keeps running underneath.
        /// </summary>
        /// <remarks>
        /// WHY this exists: a host may run its own timeout shorter than the actual HTTP timeout (e.g. it
        /// warns the player "teacher didn't answer" after 60s against a 160s HTTP timeout) and then calls
        /// <see cref="ResetBusyStateWithoutCancellation"/> to unlock its UI. That alone does not move
        /// <see cref="_currentTurnGeneration"/> and does not cancel the request, so when the real call
        /// later completes or fails, <see cref="IsStaleTurn"/> still reports the turn as CURRENT and its
        /// own error handling appends a second, redundant bubble on top of the message the host already
        /// showed. This method fixes that at the source instead of asking every such host to suppress its
        /// own second message:
        /// <list type="number">
        /// <item>Bumps <see cref="_currentTurnGeneration"/> the same way the start of a turn does (see
        /// <see cref="RunAgentTurnAsync"/>). The in-flight turn becomes stale by construction, so every
        /// <see cref="IsStaleTurn"/> check already inside it stops touching the transcript/busy state on
        /// its own — nothing is suppressed after the fact, the turn is honestly marked abandoned.</item>
        /// <item>Cancels the in-flight request the same way <see cref="StopActiveGeneration"/> does
        /// (same active-request-CTS handling, same <c>CoreAi.StopAgent</c> / <see cref="_chatService"/>
        /// fallback, same root-CTS replace): keeping the call alive would only burn provider tokens for a
        /// result nobody will read, since it is now guaranteed to be discarded as stale.</item>
        /// <item>Resets busy state via <see cref="ResetBusyStateWithoutCancellation"/> so the UI is
        /// immediately usable again.</item>
        /// </list>
        /// WHY main-thread only: like <see cref="GetOrCreateCancellationTokenSource"/> (see its own
        /// remarks on the same race), this method cancels, disposes, and replaces
        /// <see cref="_activeRequestCts"/> / <see cref="_cts"/>. Calling it off the main thread risks the
        /// same use-after-dispose race as calling that mutator off the main thread — call it from the
        /// main/Unity thread only.
        /// </remarks>
        /// <returns>
        /// <c>true</c> if a turn was in flight and got abandoned; <c>false</c> if there was nothing to
        /// abandon (nothing was cancelled, but busy state is still safely reset). After <see cref="OnDestroy"/>
        /// this is a no-op that returns <c>false</c>: the destroy already cancelled the request.
        /// </returns>
        public bool AbandonCurrentTurn()
        {
            // WHY: OnDestroy already cancelled the request and released the root source; the turn that may still
            // be unwinding owns its own teardown. Going on from here would arm a fresh root on a dead panel.
            if (_destroyed) return false;

            bool wasInProgress = IsRequestInProgress;

            // WHY: bump first and unconditionally. Every IsStaleTurn check the (possibly still unwinding)
            // in-flight turn runs from this point on compares against a generation that has already moved
            // on, so it stops touching the transcript/busy state under its own logic — this is what makes
            // the "second error message" defect impossible rather than merely suppressed.
            Interlocked.Increment(location: ref _currentTurnGeneration);
            _activeInbox?.Close();
            _activeInbox = null;
            _lateLines.Clear();

            string roleId = ActiveRoleId;
            CancellationTokenSource activeRequestCts = _activeRequestCts;

            StopActorWork(roleId: roleId);

            // WHY: cancel the active HTTP/streaming request directly, exactly like StopActiveGeneration.
            // On WebGL, cancellation callbacks can surface browser/JS-side exceptions; abandon must never
            // throw back into the caller (typically a host's Update loop / watchdog tick).
            if (IsCancellationSourceActive(source: activeRequestCts))
                try
                {
                    activeRequestCts.Cancel();
                }
                catch (Exception cancelEx)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] AbandonCurrentTurn: request cancel failed: {cancelEx.Message}");
                }

            if (ReferenceEquals(objA: _activeRequestCts, objB: activeRequestCts))
            {
                _activeRequestCts = null;
                _activeRequestActor = null;
            }

            CancelAndReplaceRootCancellationSource(context: "AbandonCurrentTurn");

            ResetBusyStateWithoutCancellation();

            return wasInProgress;
        }

        private void RaiseToolRoundStarted(int iteration, string lastToolName)
        {
            try
            {
                ToolRoundStarted?.Invoke(arg1: iteration, arg2: lastToolName);
            }
            catch (Exception ex)
            {
                Logger.LogError(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] ToolRoundStarted handler error: {ex}");
            }
        }

        private bool IsActionInProgress()
        {
            return IsChatInputLocked(isSending: _isSending, isStreaming: _isStreaming, isStopping: _isStopping,
                isClearing: _isClearing);
        }

        private bool CanStartAgentTurn()
        {
            return _lifecycleActive;
        }

        private bool OwnsActiveTurn(int turnGeneration, CancellationTokenSource requestCts)
        {
            return CanStartAgentTurn() &&
                   !IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration) &&
                   ReferenceEquals(objA: _activeRequestCts, objB: requestCts) &&
                   IsCancellationSourceActive(source: requestCts);
        }

        internal static bool ShouldSubmitOnEnter(bool sendOnShiftEnter, bool shiftHeld)
        {
            return sendOnShiftEnter ? shiftHeld : !shiftHeld;
        }

        internal static bool IsChatInputLocked(bool isSending, bool isStreaming, bool isStopping, bool isClearing)
        {
            return isSending || isStreaming || isStopping || isClearing;
        }

        private void TrySendInput(bool fromButton)
        {
            // WHY a running turn no longer blocks the input: the line goes to the turn's inbox and reaches the model
            // at its next step, without interrupting the stream or the thinking. Stopping is the stop button's (and
            // Escape's) job alone.
            bool midTurn = IsRequestInProgress && !_isStopping && !_isClearing;
            if (!midTurn && IsActionInProgress()) return;

            // WHY: even if the button is disabled, TextField key events can still fire.
            if (SendButton != null && !SendButton.enabledSelf) return;

            if (InputField == null || string.IsNullOrWhiteSpace(value: InputField.text)) return;

            IAskUserSession questions = _activeAskUserSession;
            AskUserBatch batch = questions?.Current;
            if (batch != null)
            {
                if (questions.TrySubmitText(batch: batch, text: InputField.text)) InputField.value = string.Empty;
                InputField.schedule.Execute(updateEvent: FocusInputField);
                return;
            }

            string text = ApplyUserInputLengthLimit(text: InputField.text.Trim(), maxLength: Options.MaxMessageLength,
                originalLength: out int typedLength);
            if (typedLength > 0)
            {
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] User message cut to MaxMessageLength: {typedLength} chars typed -> " +
                             $"{text.Length} sent, {typedLength - text.Length} dropped. Set MaxMessageLength to 0 to disable the limit.");
                RaiseMessageTruncated(originalLength: typedLength, maxLength: Options.MaxMessageLength);
            }

            InputField.value = string.Empty;
            InputField.schedule.Execute(updateEvent: FocusInputField);

            if (TryRunCompactCommand(text: text, midTurn: midTurn)) return;

            text = OnMessageSending(text: text);
            if (string.IsNullOrEmpty(value: text)) return;

            AddMessage(text: text, isUser: true);
            OnUserMessageSent?.Invoke(obj: text);

            if (midTurn)
            {
                PostToRunningTurn(text: text);
                return;
            }

            SendToAI(userText: text);
        }

        /// <summary>
        /// <c>/compact [instruction]</c> typed into this chat compacts the active agent's conversation
        /// (<see cref="CompactConversationAsync"/>) instead of going to the model. Refused while an answer runs: that
        /// turn commits its own messages when it ends.
        /// </summary>
        private bool TryRunCompactCommand(string text, bool midTurn)
        {
            if (!TryParseCompactCommand(text: text, instruction: out string instruction)) return false;

            AddMessage(text: text, isUser: true);
            if (midTurn)
            {
                AddMessage(text: "Wait for the answer to end (or stop it), then /compact.", isUser: false);
                return true;
            }

            if (IsCancellationSourceActive(source: _compactCommandCts))
            {
                AddMessage(text: "Nothing was compacted: a compaction is already running.", isUser: false);
                return true;
            }

            RunCompactCommandAsync(instruction: instruction).Forget();
            return true;
        }

        /// <summary>True for <c>/compact</c> alone or followed by an instruction; the instruction is trimmed.</summary>
        internal static bool TryParseCompactCommand(string text, out string instruction)
        {
            const string command = "/compact";
            instruction = "";
            string trimmed = text?.Trim() ?? "";
            if (!trimmed.StartsWith(value: command, comparisonType: StringComparison.OrdinalIgnoreCase)) return false;

            if (trimmed.Length > command.Length && !char.IsWhiteSpace(c: trimmed[index: command.Length])) return false;

            instruction = trimmed.Substring(startIndex: command.Length).Trim();
            return true;
        }

        private async UniTaskVoid RunCompactCommandAsync(string instruction)
        {
            using CancellationTokenSource command = CancellationTokenSource.CreateLinkedTokenSource(
                token1: GetOrCreateCancellationTokenSource().Token, token2: CancellationToken.None);
            _compactCommandCts = command;
            UpdateSendButtonVisualState();
            AddMessage(text: "Compacting the conversation...", isUser: false);
            string reply;
            try
            {
                ConversationCompactionResult result = await CompactConversationAsync(instruction: instruction,
                    cancellationToken: command.Token);
                reply = result?.Describe() ?? "Nothing was compacted: the service returned no result.";
            }
            catch (OperationCanceledException) when (command.IsCancellationRequested)
            {
                reply = "Nothing was compacted: the operation was stopped.";
            }
            catch (Exception ex)
            {
                reply = $"Nothing was compacted: {ex.Message}";
            }

            await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                cancellationToken: CancellationToken.None);
            if (ReferenceEquals(objA: _compactCommandCts, objB: command)) _compactCommandCts = null;
            if (_destroyed) return;

            UpdateSendButtonVisualState();
            AddMessage(text: reply, isUser: false);
        }

        /// <summary>
        /// Compacts the conversation of the agent this panel talks to now, what <c>/compact [instruction]</c> typed
        /// here runs: the history since the last summary becomes one frozen summary the conversation continues from.
        /// Works while automatic compaction is off.
        /// </summary>
        public Task<ConversationCompactionResult> CompactConversationAsync(string instruction = "",
            CancellationToken cancellationToken = default)
        {
            string roleId = ActiveRoleId;
            ActorContext actor = ResolveActorIdentityProvider().GetActorContext(roleId: roleId);
            return _chatService != null
                ? _chatService.CompactConversationAsync(roleId: roleId, instruction: instruction, actorContext: actor,
                    ct: cancellationToken)
                : CoreAi.CompactConversationAsync(roleId: roleId, instruction: instruction, actorContext: actor,
                    cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Hands a line the player sent during a turn to that turn: its inbox delivers it at the model's next step. A
        /// turn that no longer takes lines (it is ending) leaves the line for a turn of its own afterwards.
        /// </summary>
        private void PostToRunningTurn(string text)
        {
            LlmTurnInbox inbox = _activeInbox;
            if (inbox != null && inbox.TryPost(text: text)) return;

            _lateLines.Add(item: text);
        }

        /// <summary>
        /// Ends <paramref name="inbox"/> with its turn. After an answer, lines the model never saw (and lines sent while
        /// the turn was ending) start a turn of their own; after a stop or a failure the inbox's lines stay for the
        /// orchestrator, which records them in the history for the next turn the player starts.
        /// </summary>
        private void EndTurnInbox(LlmTurnInbox inbox, bool answered)
        {
            if (inbox == null) return;

            inbox.Close();
            if (ReferenceEquals(objA: _activeInbox, objB: inbox)) _activeInbox = null;

            List<string> next = new();
            if (answered) next.AddRange(collection: inbox.TakeUndelivered());

            next.AddRange(collection: _lateLines);
            _lateLines.Clear();
            if (next.Count == 0 || _destroyed || !CanStartAgentTurn()) return;

            string joined = string.Join(separator: "\n", values: next);
            if (_activeInbox != null && _activeInbox.TryPost(text: joined)) return;

            if (IsActionInProgress())
            {
                _lateLines.Add(item: joined);
                return;
            }

            SendToAI(userText: joined);
        }

        /// <summary>
        /// Submits a message from gameplay/test code through the same turn pipeline used by the UI.
        /// <para>
        /// With <see cref="CoreAiChatExternalSubmitOptions.Attachments"/> holding at least one non-null attachment the
        /// text may be blank (an image-only or file-only message): the user bubble then shows the attachment
        /// placeholders (<c>[attachment: shot.png image/png 48 KB]</c>, the same line the history stores) and
        /// <see cref="OnMessageSending"/> is not called, because there is no text to filter. Non-blank text always
        /// goes through <see cref="OnMessageSending"/>; a hook that empties it cancels the submit
        /// (<see cref="CoreAiChatExternalSubmitRejection.Filtered"/>) even when files are attached. Blank text with no
        /// attachment is <see cref="CoreAiChatExternalSubmitRejection.EmptyInput"/>.
        /// </para>
        /// </summary>
        /// <returns>
        /// Final assistant text, simulated text, or <c>null</c> when the panel is busy, canceled, or given empty input.
        /// </returns>
        public Task<string?> SubmitMessageFromExternalAsync(
            string messageText,
            CoreAiChatExternalSubmitOptions options = null,
            CancellationToken cancellationToken = default)
        {
            return SubmitExternalCoreAsync(messageText: messageText, options: options,
                cancellationToken: cancellationToken, outcome: null);
        }

        /// <summary>
        /// Submits through the existing panel pipeline with truthful admission and completion status.
        /// Failed admitted turns are never automatically retried. Failure presentation belongs to the caller.
        /// </summary>
        public async Task<CoreAiChatExternalSubmitResult> SubmitMessageFromExternalResultAsync(
            string messageText, CoreAiChatExternalSubmitOptions options = null,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatExternalSubmitResult outcome = new();
            CancellationToken deadlineToken = options?.DeadlineCancellationToken ?? CancellationToken.None;
            try
            {
                if (RejectInterruptedBeforeAdmission(outcome: outcome, callerToken: cancellationToken,
                        deadlineToken: deadlineToken,
                        cancelledMessage: "External submit was cancelled."))
                    return outcome;

                await SubmitExternalCoreAsync(messageText: messageText, options: options,
                    cancellationToken: cancellationToken, outcome: outcome);
            }
            catch (OperationCanceledException error)
            {
                LlmErrorCode interruption = LlmCancellation.Classify(exception: error, callerToken: cancellationToken,
                    deadlineToken: deadlineToken);
                SetExternalFailure(outcome: outcome, code: interruption,
                    error: interruption == LlmErrorCode.Timeout ? error.Message : "External submit was cancelled.");
            }
            catch (Exception error)
            {
                SetExternalFailure(outcome: outcome,
                    code: error is LlmClientException typed ? typed.ErrorCode : LlmErrorCode.ProviderError,
                    error: error.Message, provider: error as LlmClientException);
            }

            outcome.Completion ??= new LlmCompletionResult
                { Ok = false, ErrorCode = LlmErrorCode.InvalidRequest, Error = "External submit was not admitted." };
            return outcome;
        }

        /// <summary>
        /// The typed-input limit: returns <paramref name="text"/> cut to <paramref name="maxLength"/> characters
        /// (a surrogate pair is never split). <paramref name="originalLength"/> is the length before the cut, or 0
        /// when nothing was cut (limit off or text within it). The result is never empty: when the limit falls
        /// inside a leading surrogate pair (a limit of 1 and an emoji first), the whole pair is kept, one character
        /// over the limit, rather than sending nothing and clearing what the user typed.
        /// </summary>
        internal static string ApplyUserInputLengthLimit(string text, int maxLength, out int originalLength)
        {
            originalLength = 0;
            if (string.IsNullOrEmpty(value: text) || maxLength <= 0 || text.Length <= maxLength) return text;

            int cut = char.IsHighSurrogate(c: text[index: maxLength - 1]) ? maxLength - 1 : maxLength;
            if (cut == 0) cut = 2;

            originalLength = text.Length;
            if (cut >= text.Length)
            {
                originalLength = 0;
                return text;
            }

            return text.Substring(startIndex: 0, length: cut);
        }

        private void RaiseMessageTruncated(int originalLength, int maxLength)
        {
            try
            {
                OnMessageTruncated?.Invoke(arg1: originalLength, arg2: maxLength);
            }
            catch (Exception error)
            {
                // WHY: a host's hint must not cost the user their message; the send goes on.
                Logger.LogError(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] OnMessageTruncated handler threw: {error.Message}");
            }
        }

        private async Task<string?> SubmitExternalCoreAsync(string messageText,
            CoreAiChatExternalSubmitOptions options, CancellationToken cancellationToken,
            CoreAiChatExternalSubmitResult outcome)
        {
            options ??= new CoreAiChatExternalSubmitOptions();

            if (!CanStartAgentTurn())
            {
                if (outcome != null) outcome.Rejection = CoreAiChatExternalSubmitRejection.Inactive;
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] SubmitMessageFromExternalAsync: ignored (panel inactive).");
                return null;
            }

            if (IsActionInProgress())
            {
                if (outcome != null) outcome.Rejection = CoreAiChatExternalSubmitRejection.Busy;
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] SubmitMessageFromExternalAsync: ignored (chat busy).");
                return null;
            }

            // WHY before the message is shaped: a caller token or host deadline that already fired must produce no
            // side effect at all - no OnMessageSending, no user bubble, no OnUserMessageSent, no turn the
            // orchestrator would record as unanswered. Both APIs take the same exit here; the string one presents the
            // interruption the way a turn stopped at this point would.
            if (RejectInterruptedBeforeAdmission(outcome: outcome, callerToken: cancellationToken,
                    deadlineToken: options.DeadlineCancellationToken,
                    cancelledMessage: "External submit was cancelled before admission."))
                return null;

            bool hasAttachments = AiUserMessageBuilder.HasAttachments(attachments: options.Attachments);
            if (string.IsNullOrWhiteSpace(value: messageText) && !hasAttachments)
            {
                if (outcome != null) outcome.Rejection = CoreAiChatExternalSubmitRejection.EmptyInput;
                return null;
            }

            // WHY no MaxMessageLength here: that limit bounds what a person types. Host-submitted text (a
            // briefing, a task statement, a hint request) is composed by code that owns its size; cutting it
            // with the typing limit silently removed the end of service instructions the model never saw.
            string text = messageText?.Trim() ?? "";

            if (text.Length > 0)
            {
                text = OnMessageSending(text: text);
                if (string.IsNullOrEmpty(value: text))
                {
                    if (outcome != null) outcome.Rejection = CoreAiChatExternalSubmitRejection.Filtered;
                    return null;
                }
            }

            if (outcome != null)
            {
                if (!CanStartAgentTurn() || IsActionInProgress())
                {
                    outcome.Rejection = CanStartAgentTurn()
                        ? CoreAiChatExternalSubmitRejection.Busy
                        : CoreAiChatExternalSubmitRejection.Inactive;
                    return null;
                }

                if (string.IsNullOrWhiteSpace(value: options.SimulatedAssistantReply) &&
                    (_chatService == null || !_chatService.SupportsTaskResults))
                {
                    outcome.Rejection = _chatService == null
                        ? CoreAiChatExternalSubmitRejection.ServiceUnavailable
                        : CoreAiChatExternalSubmitRejection.TypedResultsUnavailable;
                    return null;
                }
            }

            if (options.AppendUserMessageToChat)
            {
                string bubble = text.Length > 0 ? text : DescribeAttachmentsForBubble(attachments: options.Attachments);
                AddMessage(text: bubble, isUser: true);
                OnUserMessageSent?.Invoke(obj: bubble);
            }

            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(token1: GetOrCreateCancellationTokenSource().Token,
                    token2: cancellationToken);
            return await RunAgentTurnAsync(userTextForModel: text,
                simulatedAssistantReply: options.SimulatedAssistantReply, cancellationToken: linked.Token,
                outcome: outcome,
                deadlineToken: options.DeadlineCancellationToken, attachments: options.Attachments);
        }

        /// <summary>
        /// The user bubble of an attachments-only external message: one history placeholder per attachment
        /// (<see cref="AiAttachment.DescribeForHistory"/>), so the bubble matches what the conversation history stores.
        /// </summary>
        private static string DescribeAttachmentsForBubble(IReadOnlyList<AiAttachment> attachments)
        {
            StringBuilder bubble = new();
            for (int i = 0; i < attachments.Count; i++)
            {
                if (attachments[index: i] == null) continue;

                if (bubble.Length > 0) bubble.Append(value: '\n');

                bubble.Append(value: attachments[index: i].DescribeForHistory());
            }

            return bubble.ToString();
        }

        /// <summary>
        /// Rejects a submit whose caller token or host deadline already fired, with the matching code:
        /// <see cref="LlmErrorCode.Cancelled"/> for the caller, <see cref="LlmErrorCode.Timeout"/> for the deadline.
        /// The typed result carries the rejection; without one (the string API, the UI path) the panel presents it
        /// as the turn would have: the timeout bubble from <see cref="ResolveTimeoutMessage"/> for an elapsed
        /// deadline, nothing for a cancelled caller. Either way no turn starts and no user message is recorded.
        /// </summary>
        private bool RejectInterruptedBeforeAdmission(
            CoreAiChatExternalSubmitResult outcome,
            CancellationToken callerToken,
            CancellationToken deadlineToken,
            string cancelledMessage)
        {
            if (!callerToken.IsCancellationRequested && !deadlineToken.IsCancellationRequested) return false;

            LlmErrorCode code = LlmCancellation.ClassifyCode(code: LlmErrorCode.Cancelled, callerToken: callerToken,
                deadlineToken: deadlineToken);
            string detail = code == LlmErrorCode.Timeout
                ? "The host deadline elapsed before admission."
                : cancelledMessage;
            if (outcome != null)
            {
                outcome.Rejection = CoreAiChatExternalSubmitRejection.Cancelled;
                SetExternalFailure(outcome: outcome, code: code, error: detail);
                return true;
            }

            LogTurnInterruption(interruption: code, detail: detail);
            if (code == LlmErrorCode.Timeout)
            {
                // WHY not PresentTurnInterruption: that path is gated on the stop flag of a turn, and no turn exists
                // yet - a stale flag from an earlier UI stop must not swallow the host's timeout notice.
                string bubble = ResolveTimeoutMessage(stopRequestedByUser: false);
                if (!string.IsNullOrEmpty(value: bubble)) AddMessage(text: bubble, isUser: false);
            }

            return true;
        }

        private static void SetExternalFailure(CoreAiChatExternalSubmitResult outcome, LlmErrorCode code,
            string error, LlmClientException provider = null)
        {
            if (outcome == null) return;
            outcome.Completion ??= new LlmCompletionResult();
            outcome.Completion.Ok = false;
            outcome.Completion.ErrorCode = code;
            outcome.Completion.Error = error ?? "";
            if (provider != null)
            {
                outcome.Completion.HttpStatus = provider.HttpStatus;
                outcome.Completion.RetryAfterSeconds = provider.RetryAfterSeconds;
                outcome.Completion.ProviderErrorBody = provider.ProviderErrorBody;
            }
        }

        private static void CaptureExternalChunk(CoreAiChatExternalSubmitResult outcome, LlmStreamChunk chunk)
        {
            LlmCompletionResult result = outcome.Completion;
            if (!string.IsNullOrEmpty(value: chunk.Model)) result.Model = chunk.Model;
            if (chunk.HttpStatus.HasValue) result.HttpStatus = chunk.HttpStatus;
            if (chunk.RetryAfterSeconds.HasValue) result.RetryAfterSeconds = chunk.RetryAfterSeconds;
            if (!string.IsNullOrEmpty(value: chunk.ProviderErrorBody)) result.ProviderErrorBody = chunk.ProviderErrorBody;
            if (chunk.PromptTokens.HasValue) result.PromptTokens = chunk.PromptTokens;
            if (chunk.CompletionTokens.HasValue) result.CompletionTokens = chunk.CompletionTokens;
            if (chunk.TotalTokens.HasValue) result.TotalTokens = chunk.TotalTokens;
            if (chunk.LastRoundtripPromptTokens.HasValue)
                result.LastRoundtripPromptTokens = chunk.LastRoundtripPromptTokens;
            if (chunk.CacheReadTokens != 0) result.CacheReadTokens = chunk.CacheReadTokens;
            if (chunk.CacheWriteTokens != 0) result.CacheWriteTokens = chunk.CacheWriteTokens;
            if (chunk.ExecutedToolCalls != null && chunk.ExecutedToolCalls.Count > 0)
                result.ExecutedToolCalls = chunk.ExecutedToolCalls;
        }

        private CancellationTokenSource GetOrCreateCancellationTokenSource()
        {
            if (_cts == null || IsCancellationRequested(source: _cts))
            {
                CancellationTokenSource stale = _cts;
                _cts = new CancellationTokenSource();
                // WHY no Cancel: a source is only replaced once it is already cancelled (or gone), and Cancel on a
                // disposed source throws.
                stale?.Dispose();
            }

            return _cts;
        }

        /// <summary>Submits the user text to the AI chat service from the panel UI.</summary>
        private void SendToAI(string userText)
        {
            _ = SendToAIFromUiAsync(userText: userText);
        }

        private async Task SendToAIFromUiAsync(string userText)
        {
            try
            {
                await RunAgentTurnAsync(userTextForModel: userText, simulatedAssistantReply: null,
                    cancellationToken: GetOrCreateCancellationTokenSource().Token);
            }
            catch (OperationCanceledException)
            {
                // WHY: user stop/cancel is handled inside RunAgentTurnAsync when possible. Keep this
                // fire-and-forget entry point from surfacing an unobserved task exception on WebGL.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogError(feature: GameLogFeature.Core, message: $"[CoreAiChatPanel] SendToAI: {ex}");
            }
        }

        /// <summary>
        /// Runs one full agent turn (streaming or buffered) and returns the final assistant text, or
        /// <c>null</c> on cancel/error. A non-empty <paramref name="simulatedAssistantReply"/> bypasses
        /// the AI service and renders the given reply directly (test/demo path).
        /// </summary>
        private async Task<string?> RunAgentTurnAsync(
            string userTextForModel,
            string simulatedAssistantReply,
            CancellationToken cancellationToken,
            CoreAiChatExternalSubmitResult outcome = null,
            CancellationToken deadlineToken = default,
            IReadOnlyList<AiAttachment> attachments = null,
            AiTaskRequest wakeRequest = null)
        {
            if (!CanStartAgentTurn())
            {
                if (outcome != null) outcome.Rejection = CoreAiChatExternalSubmitRejection.Inactive;
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] RunAgentTurnAsync: ignored (panel inactive).");
                return null;
            }

            if (outcome != null && IsActionInProgress())
            {
                outcome.Rejection = CoreAiChatExternalSubmitRejection.Busy;
                return null;
            }

            if (RejectInterruptedBeforeAdmission(outcome: outcome, callerToken: cancellationToken,
                    deadlineToken: deadlineToken,
                    cancelledMessage: "External submit was cancelled before admission."))
                return null;

            if (!string.IsNullOrWhiteSpace(value: simulatedAssistantReply))
            {
                if (outcome != null)
                {
                    outcome.Admitted = true;
                    outcome.TurnGeneration = Interlocked.Increment(location: ref _currentTurnGeneration);
                }

                ResetLongRequestHint();
                string raw = simulatedAssistantReply.Trim();
                string stripped = StripThinkBlocks(text: raw);
                string formatted = FormatResponseText(rawText: string.IsNullOrEmpty(value: stripped) ? raw : stripped);
                if (outcome != null && string.IsNullOrWhiteSpace(value: formatted))
                {
                    SetExternalFailure(outcome: outcome, code: LlmErrorCode.EmptyResponse,
                        error: "The simulated turn produced no visible response.");
                    return null;
                }

                AddMessage(text: formatted, isUser: false);
                OnResponseReceived(fullResponse: formatted);
                OnAiResponseCompleted?.Invoke(obj: formatted);
                if (outcome != null) outcome.Completion = new LlmCompletionResult { Ok = true, Content = formatted };
                return formatted;
            }

            if (_chatService == null)
            {
                _isSending = false;
                ResetLongRequestHint();
                UpdateSendButtonVisualState();
                if (outcome == null)
                    AddChatFailure(message: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.RoutingError),
                        code: LlmErrorCode.RoutingError);
                else outcome.Rejection = CoreAiChatExternalSubmitRejection.ServiceUnavailable;
                return null;
            }

            if (outcome != null && !_chatService.SupportsTaskResults)
            {
                outcome.Rejection = CoreAiChatExternalSubmitRejection.TypedResultsUnavailable;
                SetExternalFailure(outcome: outcome, code: LlmErrorCode.InvalidRequest,
                    error: "The chat service does not expose typed task results.");
                return null;
            }

            HydrateStartupMessagesFromStore();
            string roleId = ActiveRoleId;
            // WHY: capture this turn's generation so code after awaits can detect "a newer turn is
            // already in flight" and drop stale UI appends/finishes (see IsStaleTurn).
            int turnGeneration = Interlocked.Increment(location: ref _currentTurnGeneration);
            _activeRequestTraceId = "";
            if (outcome != null)
            {
                outcome.Admitted = true;
                outcome.TurnGeneration = turnGeneration;
                SetExternalFailure(outcome: outcome, code: LlmErrorCode.Cancelled,
                    error: "The admitted turn did not complete.");
            }

            _toolRoundIterationInTurn = 1;
            _stopRequestedByUser = false;
            // WHY declared outside, created inside the try: the finally below is the single owner of the request
            // source, and it has to be able to release a source that was published to _activeRequestCts even when a
            // later step of the setup throws.
            CancellationTokenSource requestCts = null;
            // WHY the token is read once, here: a CancellationTokenSource's Token getter throws once the source
            // is disposed, while a token copy keeps answering IsCancellationRequested. Everything after the first
            // await - the catch included - uses this copy, never the source.
            CancellationToken requestToken = CancellationToken.None;
            LlmTurnInbox turnInbox = new();
            bool answered = false;
            (string Endpoint, bool? KeySent) route = default;

            try
            {
                requestCts = CancellationTokenSource.CreateLinkedTokenSource(
                    token1: GetOrCreateCancellationTokenSource().Token, token2: cancellationToken);
                requestToken = requestCts.Token;
                _activeRequestCts = requestCts;
                _activeInbox = turnInbox;
                // WHY the host deadline is not linked in here: requestToken is the "somebody asked to stop" side of
                // the classification below and of the orchestrator's metrics. The service links it with its own
                // idle deadline and the host deadline into the operation token, and reports a fired deadline at a
                // live caller as a timeout.
                if (!OwnsActiveTurn(turnGeneration: turnGeneration, requestCts: requestCts)) return null;

                if (!_isSending)
                {
                    // WHY: generation and the request CTS are installed before publishing busy=true.
                    // A synchronous handler may StopAgent; the ownership check immediately below then
                    // prevents this turn from ever entering the provider.
                    _isSending = true;
                    UpdateSendButtonVisualState();
                }

                if (!OwnsActiveTurn(turnGeneration: turnGeneration, requestCts: requestCts)) return null;

                ResetLongRequestHint();
                _nonStreamAssistantOutputStarted = false;
                _streamingStartedVisible = false;
                AiTaskRequest request = wakeRequest ?? BuildAiTaskRequest(userText: userTextForModel, roleId: roleId);
                if (string.IsNullOrWhiteSpace(value: request.TraceId)) request.TraceId = Guid.NewGuid().ToString(format: "N");
                _activeRequestTraceId = request.TraceId.Trim();
                route = _chatService.DescribeChatRoute(request: request);
                _activeUiEndpoint = route.Endpoint;
                request.Progress ??= new LlmRequestProgress();
                _activeUiProgress = request.Progress;
                BindAskUserSession(session: wakeRequest == null && MessageScroll != null ? Questions : null);
                AskUserTool.Attach(request: request, session: _activeAskUserSession);
                request.ActorContext =
                    _chatService.BindActorContext(actorContext: request.ActorContext, roleId: roleId);
                _activeRequestActor = request.ActorContext;
                request.Inbox = turnInbox;
                if (AiUserMessageBuilder.HasAttachments(attachments: attachments)) request.Attachments = attachments;

                bool uiStreaming = Options.EnableStreaming;
                bool useStreaming = ShouldUseStreamingForRole(roleId: roleId, uiConfigWantsStreaming: uiStreaming) &&
                                    _chatService.IsStreamingEnabled(roleId: roleId, uiFallback: uiStreaming);

                string? answer = useStreaming
                    ? await SendStreamingAsync(request: request, turnGeneration: turnGeneration, outcome: outcome,
                        callerToken: requestToken, deadlineToken: deadlineToken)
                    : await SendNonStreamingAsync(request: request, turnGeneration: turnGeneration,
                        callerToken: requestToken, deadlineToken: deadlineToken, outcome: outcome);
                answered = answer != null && !requestToken.IsCancellationRequested;
                return answer;
            }
            catch (OperationCanceledException error)
            {
                // WHY classified against the request token, not by exception type alone: that token links the
                // panel's own stop source and the external caller's token, so "it was cancelled" means someone
                // asked for it. Only a library timeout at a live token, or the host deadline
                // (CoreAiChatExternalSubmitOptions.DeadlineCancellationToken) firing while that token is alive, is
                // a timeout; every other cancellation (the caller's token, CoreAi.StopAgent from elsewhere) is not
                // "the service is not responding" and must never produce that bubble - a host counting those
                // bubbles read cancelled turns as outages.
                LlmErrorCode interruption = LlmCancellation.Classify(exception: error, callerToken: requestToken,
                    deadlineToken: deadlineToken);
                SetExternalFailure(outcome: outcome, code: interruption, error: error.Message);
                LogTurnInterruption(interruption: interruption, detail: error.Message);
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                    return null;

                FinishStreaming();
                HideTypingIndicator();
                ResetLongRequestHint();
                if (outcome == null) PresentTurnInterruption(interruption: interruption, route: route);

                return null;
            }
            catch (Exception ex)
            {
                SetExternalFailure(outcome: outcome,
                    code: ex is LlmClientException typed ? typed.ErrorCode : LlmErrorCode.ProviderError,
                    error: ex.Message, provider: ex as LlmClientException);
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                // WHY: two audiences, two strings. The log keeps EVERYTHING (typed code, HTTP status,
                // retry hint, raw provider body, stack trace); the transcript gets one readable
                // sentence. Pasting `ex.Message` into the bubble used to show players
                // `HTTP error 403: {"error":{...}}` — noise to them, and the body never reached the log.
                Logger.LogError(
                    feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] Error: {LlmErrorPresentation.ToDiagnosticText(exception: ex)} | {ex}");
                if (!IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    FinishStreaming();
                    if (outcome == null)
                    {
                        LlmClientException failure = LlmCancellation.FindClientException(exception: ex);
                        string message = failure?.HttpStatus is 401 or 403 &&
                                         LlmErrorPresentation.IsLocalEndpointDescription(endpoint: route.Endpoint)
                            ? CoreAiChatService.PresentChatFailure(route: route, code: failure.ErrorCode,
                                detail: failure.Message, status: failure.HttpStatus, body: failure.ProviderErrorBody)
                            : CoreAiChatService.DescribeChatFailure(route: route,
                                message: ResolveErrorMessage(exception: ex), status: failure?.HttpStatus);
                        AddChatFailure(message: message, code: failure?.ErrorCode ?? LlmErrorCode.ProviderError);
                    }
                }

                return null;
            }
            finally
            {
                try
                {
                    await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] RunAgentTurnAsync finally: SwitchToMainThread: {ex.Message}");
                }

                // WHY: when a newer turn superseded this one, its busy flags/streaming bubble/typing row
                // belong to that turn — a stale unwind must only release its own cancellation source.
                if (!IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    FinishStreaming();
                    HideTypingIndicator();
                    _isSending = false;
                    _stopRequestedByUser = false;
                    ResetLongRequestHint();
                    _lastToolNameInTurn = null;
                    _activeUiProgress = null;
                    BindAskUserSession(session: null);
                    RefreshRetryStatus();
                    MarkUsageDirty();
                    RefreshUsageLine();
                }

                if (requestCts != null)
                {
                    if (ReferenceEquals(objA: _activeRequestCts, objB: requestCts))
                    {
                        _activeRequestCts = null;
                        _activeRequestActor = null;
                    }

                    requestCts.Dispose();
                }

                if (!IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    UpdateSendButtonVisualState();
                    InputField?.schedule.Execute(updateEvent: FocusInputField);
                }

                // WHY last: a line left for a turn of its own starts one, and that turn must find this turn's busy
                // state already released.
                EndTurnInbox(inbox: turnInbox, answered: answered);
            }
        }

        /// <summary>
        /// Controls whether automatic focus-steering to the chat input field is active.
        /// Returns <c>true</c> by default so screen-space chat behaviour is unchanged. Override and
        /// return <c>false</c> in world-space / gaze UIs where stealing keyboard focus after every
        /// AI turn (or message send / panel expand) is harmful.
        /// </summary>
        protected virtual bool AutoFocusInputFieldEnabled => true;

        /// <summary>
        /// Moves keyboard focus back to the chat input field when the panel is active.
        /// No-op when <see cref="AutoFocusInputFieldEnabled"/> is <c>false</c>.
        /// </summary>
        private void FocusInputField()
        {
            if (!AutoFocusInputFieldEnabled) return;

            InputField?.Focus();
        }

        private void ReleaseChatKeyboardFocus()
        {
            Root?.panel?.focusController?.focusedElement?.Blur();
        }

        /// <summary>
        /// Build the <see cref="AiTaskRequest"/> for the next chat message. Default returns
        /// a minimal request (RoleId + Hint + SourceTag="Chat"). Override in subclasses to
        /// inject extra fields, e.g. <see cref="AiTaskRequest.ForcedToolMode"/> for
        /// deterministic tool-calling driven by an intent classifier.
        /// </summary>
        protected virtual AiTaskRequest BuildAiTaskRequest(string userText, string roleId)
        {
            IActorIdentityProvider actorIdentityProvider = ResolveActorIdentityProvider();
            ActorContext actorContext = actorIdentityProvider.GetActorContext(roleId: roleId);
            return new AiTaskRequest
            {
                RoleId = roleId,
                RoutingProfileId = _routingUiController is ICoreAiPlayerEndpointUiController
                    ? ""
                    : ResolveSelectedProfileId(),
                Hint = userText,
                SourceTag = "Chat",
                ActorContext = actorContext,
                CancellationScope = actorContext.SessionId
            };
        }

        /// <summary>
        /// Override in a subclass to add extra streaming gates per role. Default returns the chat UI flag only;
        /// WebGL incremental SSE, global settings, and per-role overrides are enforced in
        /// <see cref="CoreAiChatService"/>.
        /// This keeps panel-level policy separate from runtime settings when
        /// <see cref="CoreAISettingsAsset.Instance"/> differs from the DI-registered <see cref="ICoreAISettings"/> asset).
        /// </summary>
        protected virtual bool ShouldUseStreamingForRole(string roleId, bool uiConfigWantsStreaming)
        {
            _ = roleId;
            return uiConfigWantsStreaming;
        }

        private async Task<string?> SendStreamingAsync(
            AiTaskRequest request,
            int turnGeneration,
            CoreAiChatExternalSubmitResult outcome,
            CancellationToken callerToken,
            CancellationToken deadlineToken)
        {
            ShowTypingIndicator();
            (string Endpoint, bool? KeySent) route = _chatService.DescribeChatRoute(request: request);
            ResetThinkFilter();
            _streamingStartedVisible = false;
            _streamingBubbleSealed = false;
            // WHY: bubbles of the PREVIOUS turn must not leak into this one — a host reading
            // TurnStreamingBubbles would re-render already finished bubbles with the new answer.
            _turnStreamingBubbles.Clear();
            _turnAnchorRow = null;

            // WHY: yield so the UI thread can repaint (stop affordance) before ultra-fast stubs finish
            // the enumerator.
            await Task.Yield();
            if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration)) return null;

            // WHY: Task.Yield resumes on the stream client's continuation, which can be a worker thread.
            // The first UI mutations of the turn (send-button state, typing row and later the streaming bubble
            // from AppendVisibleText) must not run there: VisualElement creation and UITK writes are
            // main-thread only. The per-chunk switches below cover the middle of the stream; this one covers
            // the gap before the first chunk, where the earlier AppendVisibleText guard does not yet apply.
            await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                cancellationToken: CancellationToken.None);
            if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration)) return null;

            _isStreaming = true;
            UpdateSendButtonVisualState();

            // WHY builders, not strings: both accumulators grew by `+=` on EVERY visible chunk, which
            // copies the whole turn's text per token — quadratic in the answer length, on WebGL's single
            // thread, while the model is still speaking. Nothing here needs the text as a string until
            // the turn ends, so it is assembled once.
            StringBuilder fullResponse = new();
            // Reused across the whole turn: the separator rule lives in StreamedMessageJoiner and its
            // builder overload speaks LlmStreamChunk, so one scratch instance keeps that single owner
            // without trading an O(n) copy per chunk for an allocation per chunk.
            LlmStreamChunk joinScratch = new();
            // WHY deferred: outcome.Completion.Content was re-assigned the full text on every chunk.
            // The outcome object is created by SubmitExternalAsync, never escapes before this method's
            // finally runs, and nothing reads Content mid-stream — so the last write is the only one
            // that was ever observable. This flag marks that a write is owed.
            bool outcomeContentPending = false;
            bool terminalSeen = false;
            DateTime lastChunkAt = DateTime.UtcNow;
            // WHY: the bubbles THIS turn opened, tracked locally because _turnStreamingBubbles is reset by
            // whichever turn starts next — and an abandoned turn unwinds after that reset.
            List<Label> ownStreamingBubbles = new();
            // The text of the segment currently streaming into the open bubble (since that bubble opened).
            // Needed for exactly one case: the UI tree was re-bound mid-turn (the panel was disabled and
            // re-enabled, PanelRenderer reloaded the document) - the bubble was released, the feed was
            // cleared by hydration, and the answer keeps coming. The segment then opens a bubble in the new
            // tree from its start, instead of a tail with no beginning.
            StringBuilder segmentRendered = new();

            // Appends one visible piece to the full response and to the bubble on screen. The shared path
            // for stream chunks and for the tail the filter held back until the end of the stream.
            async Task AppendVisibleText(string visible, bool startsNewMessage)
            {
                // WHY: the stream client may jump to a worker thread between chunks; creating a
                // CoreAiChatMessageBubbleElement is main-thread only. Guarding here - at the single
                // place that mutates the bubble tree - also covers the final Flush tail, which arrives
                // after the loop and has no following chunk to drive another switch.
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);

                if (fullResponse.Length == 0) visible = NormalizeAssistantDisplayText(text: visible);

                if (string.IsNullOrEmpty(value: visible)) return;

                // An explicit boundary from the client: the NEXT message of the same stream has begun.
                // The boundary used to be caught only by the tool-progress hint heuristic
                // (see BufferedStreamingUseToolProgressHint above), and native tool calling has
                // no such hint - the second message was appended to the end of the first, and the
                // learner read the glued-together "Проверь себя:**Ход завершён…**" as one bubble.
                if (startsNewMessage)
                {
                    SealStreamingBubbleIfAny();
                    segmentRendered.Clear();
                }

                bool opensSegment = !_streamingStartedVisible || _streamingBubbleSealed;
                bool bubbleLostToRebind = !opensSegment && _streamingLabel == null && MessageScroll != null;
                if (opensSegment || bubbleLostToRebind)
                {
                    if (opensSegment) segmentRendered.Clear();

                    _streamingStartedVisible = true;
                    Label opened = StartStreaming();
                    if (opened != null)
                    {
                        ownStreamingBubbles.Add(item: opened);
                        if (bubbleLostToRebind && segmentRendered.Length > 0)
                            // The rebind path only: materialising the segment here costs one copy per
                            // lost bubble, not one per chunk.
                            AppendToStreaming(chunk: segmentRendered.ToString(), turnGeneration: turnGeneration);
                    }
                }

                // WHY: fullResponse keeps the complete text for history/handlers; only the
                // rendered streaming label is capped (see AppendToStreaming).
                string formatted = FormatResponseText(rawText: visible);
                // The bubbles have been split apart, but fullResponse goes to history and to the
                // handlers as ONE string - the boundary there has to stay a blank line, otherwise
                // the gluing returns the next time that same history is shown.
                AppendStreamedMessage(fullResponse: fullResponse, formatted: formatted,
                    startsNewMessage: startsNewMessage, scratch: joinScratch);
                if (outcome != null) outcomeContentPending = true;
                segmentRendered.Append(value: formatted);
                AppendToStreaming(chunk: formatted, turnGeneration: turnGeneration);
            }

            try
            {
                await foreach (LlmStreamChunk chunk in _chatService.SendMessageStreamingAsync(request: request,
                                   ct: callerToken,
                                   deadlineToken: deadlineToken))
                {
                    // WHY: stream-gap diagnostic: helps tell "model is slow" from "UI lost a chunk".
                    TimeSpan gap = DateTime.UtcNow - lastChunkAt;
                    if (gap.TotalSeconds > StreamGapWarnSeconds)
                        Logger.LogWarning(feature: GameLogFeature.Core,
                            message: $"[CoreAiChatPanel] Stream gap {gap.TotalSeconds:F1}s before chunk: " +
                                     $"BufferedNoToolBinding={chunk.BufferedStreamingNoToolBinding}, " +
                                     $"ToolHint={chunk.BufferedStreamingUseToolProgressHint}, " +
                                     $"TextLen={chunk.Text?.Length ?? 0}, IsDone={chunk.IsDone}");

                    lastChunkAt = DateTime.UtcNow;

                    // WHY: LLM/orchestrator stack uses ConfigureAwait(false); UITK must be touched on
                    // the main thread.
                    await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(cancellationToken: callerToken);

                    // WHY: a newer turn may have started while this one awaited (agent switch / stop +
                    // resend); stop touching the UI — the new turn owns the transcript and busy state.
                    if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                        return null;

                    if (outcome != null) CaptureExternalChunk(outcome: outcome, chunk: chunk);
                    terminalSeen |= chunk.IsDone;
                    LlmErrorCode interruption = ClassifyStreamInterruption(chunk: chunk, callerToken: callerToken,
                        deadlineToken: deadlineToken);
                    if (!string.IsNullOrEmpty(value: chunk.Error) || interruption != LlmErrorCode.None ||
                        (outcome != null && chunk.ErrorCode != LlmErrorCode.None))
                    {
                        if (_stopRequestedByUser && interruption == LlmErrorCode.Cancelled) return null;

                        if (outcome != null)
                        {
                            // A terminal failure may carry the final visible delta in the same chunk.
                            if (!string.IsNullOrEmpty(value: chunk.Text))
                                await AppendVisibleText(visible: FilterStreamChunk(chunk: chunk.Text),
                                    startsNewMessage: chunk.StartsNewMessage);
                            await AppendVisibleText(visible: _thinkFilter.Flush(), startsNewMessage: false);
                        }

                        if (interruption != LlmErrorCode.None)
                        {
                            // WHY: a terminal Timeout/Cancelled chunk is the same event as the exception the
                            // turn catches below, delivered as data. It gets the same presentation: a timeout
                            // bubble for a timeout, nothing for a cancellation - not the generic stream error.
                            // WHY the chunk's own text only when its code was not reclassified: the text of a
                            // provider error that became the caller's stop describes the fault, not the stop.
                            string detail = string.IsNullOrEmpty(value: chunk.Error) ||
                                            interruption != ReportedStreamCode(chunk: chunk)
                                ? DescribeInterruption(interruption: interruption)
                                : chunk.Error;
                            SetExternalFailure(outcome: outcome, code: interruption, error: detail);
                            LogTurnInterruption(interruption: interruption, detail: detail);
                            if (outcome == null) PresentTurnInterruption(interruption: interruption, route: route);
                            return null;
                        }

                        Logger.LogError(feature: GameLogFeature.Core,
                            message: $"[CoreAiChatPanel] Stream error: {chunk.Error}");
                        SetExternalFailure(outcome: outcome,
                            code: chunk.ErrorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : chunk.ErrorCode,
                            error: chunk.Error ?? "Streaming completion failed.");
                        if (outcome == null)
                        {
                            LlmErrorCode code = ReportedStreamCode(chunk: chunk);
                            string message = LlmErrorPresentation.ForChatTurn(code: code, detail: chunk.Error,
                                status: chunk.HttpStatus, retryAfterSeconds: chunk.RetryAfterSeconds,
                                body: chunk.ProviderErrorBody,
                                localEndpoint: LlmErrorPresentation.IsLocalEndpointDescription(endpoint: route.Endpoint));
                            AddChatFailure(message: CoreAiChatService.DescribeChatFailure(route: route,
                                    message: ResolveStreamErrorMessage(chunkError: message), status: chunk.HttpStatus),
                                code: code);
                        }
                        return null;
                    }

                    if (chunk.BufferedStreamingNoToolBinding)
                    {
                        // WHY: heuristic for tool-round boundary: the orchestrator only emits a tool-progress hint
                        // mid-stream when an LLM round just produced tool calls and a new round is about to
                        // start. If prose has already streamed in this turn (`_streamingStartedVisible`),
                        // want to show "tool X (k/N)" badges without reflection.
                        if (chunk.BufferedStreamingUseToolProgressHint && _streamingStartedVisible)
                        {
                            _toolRoundIterationInTurn++;
                            RaiseToolRoundStarted(iteration: _toolRoundIterationInTurn,
                                lastToolName: _lastToolNameInTurn);

                            // WHY: close the in-flight prose bubble at the tool-round boundary so the assistant
                            // answer after the tools lands in its own bubble below the tool-call bubbles
                            // (matches claude/cursor behaviour) instead of being appended to the bubble that
                            // was opened before the tools (which would leave tools below the answer).
                            SealStreamingBubbleIfAny();
                            // WHY: the segment before the tools has ended; if the bubble is already gone
                            // (the tree was released) there is nothing to seal, and without this reset the
                            // next prose after the tools would open in the new tree carrying somebody
                            // else's beginning.
                            segmentRendered.Clear();
                        }

                        if (chunk.BufferedStreamingUseToolProgressHint)
                        {
                            // WHY: mid-turn prose may already be streaming (typing row was hidden); show typing again.
                            if (_streamingStartedVisible) ShowTypingIndicator();

                            ApplyStreamingToolProgressTypingHint();
                        }
                        else
                        {
                            // WHY: restart the dot animation that ApplyStreamingToolProgressTypingHint
                            // paused (StopTypingAnimation), even before any prose has streamed.
                            ShowTypingIndicator();
                        }

                        continue;
                    }

                    if (!string.IsNullOrEmpty(value: chunk.Text))
                        await AppendVisibleText(visible: FilterStreamChunk(chunk: chunk.Text),
                            startsNewMessage: chunk.StartsNewMessage);
                }

                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(cancellationToken: callerToken);
                if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    SetExternalFailure(outcome: outcome, code: LlmErrorCode.Cancelled,
                        error: "A newer turn superseded this invocation.");
                    return null;
                }

                // WHY: the filter holds back a tail that looks like the start of a tag ("<", "<th") until
                // the next chunk proves otherwise. At the end of the stream there is no next chunk - without
                // Flush the teacher's answer "оператор сравнения: <" lost its last character both in the
                // feed and in history.
                await AppendVisibleText(visible: _thinkFilter.Flush(), startsNewMessage: false);

                if (fullResponse.Length == 0)
                {
                    SetExternalFailure(outcome: outcome, code: LlmErrorCode.EmptyResponse,
                        error: "The turn produced no visible assistant response.");
                    if (outcome == null) AddMessage(text: Options.NoResponseMessage ?? "No response.", isUser: false);
                    return null;
                }

                // The turn is over: assembling the string once here is the whole point of the builder.
                string completedResponse = fullResponse.ToString();

                if (outcome != null)
                {
                    if (!terminalSeen)
                    {
                        SetExternalFailure(outcome: outcome, code: LlmErrorCode.ProviderError,
                            error: "The stream ended without a terminal completion.");
                        return null;
                    }

                    outcome.Completion.Ok = true;
                    outcome.Completion.Error = "";
                    outcome.Completion.ErrorCode = LlmErrorCode.None;
                    outcome.Completion.Content = completedResponse;
                }

                OnResponseReceived(fullResponse: completedResponse);
                OnAiResponseCompleted?.Invoke(obj: completedResponse);
                return completedResponse;
            }
            finally
            {
                // WHY here: the per-chunk assignment this replaces was only ever observable through its
                // LAST write — the outcome object does not reach the caller until this finally has run.
                // Every early return (stale turn, stream error, cancelled) still hands back the partial
                // text it handed back before.
                if (outcomeContentPending && outcome?.Completion != null)
                    outcome.Completion.Content = fullResponse.ToString();

                try
                {
                    await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] SendStreamingAsync finally: SwitchToMainThread: {ex.Message}");
                }

                if (!IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    FinishStreaming();
                    HideTypingIndicator();
                    UpdateSendButtonVisualState();
                    ScrollToTurnAnchor();
                }
                else
                {
                    SealAbandonedTurnBubbles(bubbles: ownStreamingBubbles);
                }
            }
        }

        private async Task<string?> SendNonStreamingAsync(
            AiTaskRequest request,
            int turnGeneration,
            CancellationToken callerToken,
            CancellationToken deadlineToken,
            CoreAiChatExternalSubmitResult outcome)
        {
            ShowTypingIndicator();
            _nonStreamAssistantOutputStarted = false;

            try
            {
                string response;
                if (outcome == null)
                {
                    response = await _chatService.SendMessageAsync(request: request, ct: callerToken,
                        deadlineToken: deadlineToken);
                }
                else
                {
                    outcome.Completion =
                        await _chatService.SendMessageResultAsync(request: request, ct: callerToken,
                            deadlineToken: deadlineToken) ??
                        new LlmCompletionResult
                        {
                            Ok = false, ErrorCode = LlmErrorCode.EmptyResponse,
                            Error = "No task completion was returned."
                        };
                    if (!outcome.Completion.Ok) return null;
                    response = outcome.Completion.Content;
                }

                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                    cancellationToken: CancellationToken.None);
                if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    SetExternalFailure(outcome: outcome, code: LlmErrorCode.Cancelled,
                        error: "A newer turn superseded this invocation.");
                    return null;
                }

                HideTypingIndicator();

                if (string.IsNullOrEmpty(value: response))
                {
                    SetExternalFailure(outcome: outcome, code: LlmErrorCode.EmptyResponse,
                        error: "The turn produced no visible assistant response.");
                    if (outcome == null) AddMessage(text: Options.NoResponseMessage ?? "No response.", isUser: false);
                    return null;
                }

                response = StripThinkBlocks(text: response);
                string formatted = FormatResponseText(rawText: response);
                if (string.IsNullOrEmpty(value: formatted))
                {
                    SetExternalFailure(outcome: outcome, code: LlmErrorCode.EmptyResponse,
                        error: "The turn produced no visible assistant response.");
                    if (outcome == null) AddMessage(text: Options.NoResponseMessage ?? "No response.", isUser: false);
                    return null;
                }

                if (outcome != null) outcome.Completion.Content = formatted;
                _nonStreamAssistantOutputStarted = true;
                AddMessage(text: formatted, isUser: false);
                OnResponseReceived(fullResponse: formatted);
                OnAiResponseCompleted?.Invoke(obj: formatted);
                return formatted;
            }
            finally
            {
                try
                {
                    await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] SendNonStreamingAsync finally: UI thread hop: {ex.Message}");
                }

                if (!IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration))
                {
                    HideTypingIndicator();
                    ResetLongRequestHint();
                }
            }
        }

        /// <summary>Resets state used to remove hidden think blocks from model output.</summary>
        private void ResetThinkFilter()
        {
            _thinkFilter.Reset();
        }

        /// <summary>
        /// Removes hidden thought text from one streamed model chunk.
        /// </summary>
        private string FilterStreamChunk(string chunk)
        {
            return _thinkFilter.ProcessChunk(chunk: chunk);
        }

        /// <summary>Removes hidden think blocks from a complete model response string.</summary>
        internal static string StripThinkBlocks(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return text;

            return System.Text.RegularExpressions.Regex.Replace(
                input: text, pattern: @"<think>[\s\S]*?</think>\s*", replacement: "",
                options: System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        }

        /// <summary>
        /// Hook for subclasses to validate, rewrite, or cancel outgoing user text.
        /// </summary>
        protected virtual string OnMessageSending(string text)
        {
            return text;
        }

        /// <summary>
        /// Hook called after a full assistant response has been received.
        /// </summary>
        protected virtual void OnResponseReceived(string fullResponse)
        {
        }

        /// <summary>
        /// Builds assistant bubble text when a turn ends with a LIBRARY TIMEOUT: an
        /// <see cref="LlmOperationTimeoutException"/> or a terminal <see cref="LlmErrorCode.Timeout"/> chunk
        /// while the turn's token was still alive, or the host's
        /// <see cref="CoreAiChatExternalSubmitOptions.DeadlineCancellationToken"/> firing while the caller's token
        /// was alive (see <see cref="LlmCancellation"/>).
        /// A cancelled turn never reaches this hook - it goes to <see cref="ResolveCancelledMessage"/>.
        /// Return <c>null</c> or empty to skip <see cref="AddMessage"/> when the host already posted diagnostics.
        /// </summary>
        /// <param name="stopRequestedByUser">
        /// Kept for compatibility; the panel passes <c>false</c>, because a user stop is a cancellation.
        /// </param>
        protected virtual string ResolveTimeoutMessage(bool stopRequestedByUser)
        {
            if (stopRequestedByUser) return null;

            return Options.TimeoutMessage ?? CoreAiChatOptions.DefaultTimeoutMessage;
        }

        /// <summary>
        /// Builds assistant bubble text when a turn is CANCELLED rather than timed out: the caller's token
        /// (<see cref="SubmitMessageFromExternalAsync"/>), the panel's own stop source, or
        /// <c>CoreAi.StopAgent</c> from elsewhere stopped it. Default <c>null</c>: a cancellation was asked for,
        /// so the transcript says nothing. The user pressing Stop never reaches this hook either - that turn
        /// is already superseded. Override to show a note or to record the reason.
        /// </summary>
        protected virtual string ResolveCancelledMessage()
        {
            return null;
        }

        /// <summary>
        /// Presents a timed-out or cancelled UI turn: <see cref="ResolveTimeoutMessage"/> for
        /// <see cref="LlmErrorCode.Timeout"/>, <see cref="ResolveCancelledMessage"/> for everything else.
        /// </summary>
        private void PresentTurnInterruption(LlmErrorCode interruption, (string Endpoint, bool? KeySent) route)
        {
            if (_stopRequestedByUser) return;

            string bubble = interruption == LlmErrorCode.Timeout
                ? ResolveTimeoutMessage(stopRequestedByUser: false)
                : ResolveCancelledMessage();
            if (string.IsNullOrEmpty(value: bubble)) return;

            // WHY: only the framework's own wording names the endpoint. Text the host supplied (an override of the
            // hooks above or Options.TimeoutMessage) is its player-facing message and is shown as returned, like
            // the other failure hooks.
            if (bubble == CoreAiChatOptions.DefaultTimeoutMessage)
                bubble = CoreAiChatService.DescribeChatFailure(route: route,
                    message: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.Timeout));
            AddMessage(text: bubble, isUser: false);
        }

        private void AddChatFailure(string message, LlmErrorCode code)
        {
            AppendMessageBubble(text: Options.ErrorMessagePrefix + message, isUser: false)
                ?.AddToClassList(className: "coreai-chat-line--error");
            if (code is LlmErrorCode.RoutingError or LlmErrorCode.NotConfigured) OfferEndpointRecovery();
        }

        private VisualElement _localModelRecovery;

        private void ClearLocalModelRecovery()
        {
            _localModelRecovery?.RemoveFromHierarchy();
            _localModelRecovery = null;
        }

        private async void OfferEndpointRecovery()
        {
            ICoreAiRoutingUiController controller = _routingUiController ?? _chatService?.RoutingController;
            if (controller is not ICoreAiPlayerEndpointUiController playerEndpoints || MessageScroll == null) return;

            string recoveryRole = ActiveRoleId;
            foreach (LlmEndpointSnapshot candidate in controller.GetEndpoints())
            {
                if (candidate.State != LlmEndpointLifecycleState.Ready || !candidate.Descriptor.Active) continue;
                LlmEndpointDescriptor endpoint = candidate.Descriptor;
                Button recovery = null;
                recovery = AddEndpointRecoveryButton(text: "Use " + endpoint.DisplayName, clicked: () =>
                {
                    if (MessageScroll?.Contains(recovery) != true || !ReferenceEquals(objA: controller,
                            objB: _routingUiController ?? _chatService?.RoutingController) ||
                        ActiveRoleId != recoveryRole) return;
                    object revision = _transcriptRevision;
                    string role = ActiveRoleId;
                    int generation = _currentTurnGeneration;
                    CoreAiRoutingUiResult result = playerEndpoints.SelectRoleEndpoint(roleId: recoveryRole,
                        endpointId: endpoint.EndpointId);
                    if (!CanDisplayForTranscript(role: role, revision: revision, generation: generation)) return;
                    AddMessage(text: result.Ok ? "Using " + endpoint.DescribeForPlayer() + ". Send your message again."
                        : result.Message, isUser: false);
                });
            }

            if (controller.GetEndpoints().Count > 0 || !Application.isPlaying ||
                !CoreAiBackend.LocalModelDiscoveryEnabled || _localModelRecovery != null) return;
            VisualElement suggestions = new();
            _localModelRecovery = suggestions;
            MessageScroll.Add(child: suggestions);
            object revision = _transcriptRevision;
            int generation = _currentTurnGeneration;
            string role = ActiveRoleId;
            CancellationToken token = GetOrCreateCancellationTokenSource().Token;
            try
            {
                LlmEndpointDescriptor[] local = await CoreAiBackend.FindLocalModelServersAsync(cancellationToken: token);
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(cancellationToken: token);
                if (MessageScroll == null || !CanDisplayForTranscript(role: role, revision: revision, generation: generation) ||
                    controller.GetEndpoints().Count > 0 ||
                    !CoreAiBackend.LocalModelDiscoveryEnabled || !ReferenceEquals(objA: _localModelRecovery, objB: suggestions))
                {
                    if (ReferenceEquals(objA: _localModelRecovery, objB: suggestions)) ClearLocalModelRecovery();
                    return;
                }
                if (local.Length == 0) ClearLocalModelRecovery();
                foreach (LlmEndpointDescriptor endpoint in local)
                {
                    string address = new Uri(uriString: endpoint.BaseUrl).Authority;
                    AddEndpointRecoveryButton(text: "Found a model server at " + address + " - Use it", clicked: async () =>
                    {
                        if (MessageScroll?.Contains(suggestions) != true || !CoreAiBackend.LocalModelDiscoveryEnabled ||
                            controller.GetEndpoints().Count > 0 || ActiveRoleId != recoveryRole) return;
                        await CompleteEndpointRecoveryAsync(useEndpoint: () => CoreAiRoutingUi.UseDiscoveredEndpointForRoleAsync(
                            controller: playerEndpoints, endpoint: endpoint, roleId: recoveryRole,
                            cancellationToken: token), token: token);
                    }, container: suggestions);
                }
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(objA: _localModelRecovery, objB: suggestions)) ClearLocalModelRecovery();
            }
        }

        private async UniTask CompleteEndpointRecoveryAsync(Func<Task<CoreAiRoutingUiResult>> useEndpoint, CancellationToken token)
        {
            string role = ActiveRoleId;
            object revision = _transcriptRevision;
            int generation = _currentTurnGeneration;
            try
            {
                CoreAiRoutingUiResult result = await useEndpoint();
                await CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(cancellationToken: token);
                if (!CanDisplayForTranscript(role: role, revision: revision, generation: generation)) return;
                AddMessage(text: result.Ok ? result.Message + " Send your message again." : result.Message, isUser: false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        private bool CanDisplayForTranscript(string role, object revision, int generation)
        {
            return this != null && isActiveAndEnabled && ActiveRoleId == role &&
                   ReferenceEquals(objA: _transcriptRevision, objB: revision) && _currentTurnGeneration == generation &&
                   (!_visibleTranscript.HasValue || _visibleTranscript.Value.Equals(other: GetTranscriptOwner()));
        }

        private Button AddEndpointRecoveryButton(string text, Action clicked, VisualElement container = null)
        {
            Button button = new(clickEvent: clicked) { text = text };
            button.AddToClassList(className: "coreai-chat-endpoint-recovery");
            (container ?? MessageScroll).Add(child: button);
            button.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                if (evt.oldRect.height != evt.newRect.height) FollowRecoveryButton(button: button);
            });
            FollowRecoveryButton(button: button);
            return button;
        }

        private void FollowRecoveryButton(Button button)
        {
            if (MessageScroll?.Contains(button) != true || ReaderHoldsTheView) return;
            if (ScrollAnchor == ChatScrollAnchor.Bottom ||
                (ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom && _readerFollowsBottom)) ScrollToBottom();
        }

        private static void LogTurnInterruption(LlmErrorCode interruption, string detail)
        {
            string line =
                $"[CoreAiChatPanel] Turn interrupted (reason={DescribeInterruption(interruption: interruption)}): {detail}";
            if (interruption == LlmErrorCode.Timeout)
                Logger.LogWarning(feature: GameLogFeature.Core, message: line);
            else
                Logger.LogInfo(feature: GameLogFeature.Core, message: line);
        }

        private static string DescribeInterruption(LlmErrorCode interruption)
        {
            return interruption == LlmErrorCode.Timeout ? "timeout" : "cancelled";
        }

        /// <summary>
        /// <see cref="LlmErrorCode.Timeout"/> or <see cref="LlmErrorCode.Cancelled"/> when a stream chunk ends
        /// the turn as an interruption rather than a provider failure; <see cref="LlmErrorCode.None"/> otherwise.
        /// Any failure reported after the caller cancelled is the caller's stop
        /// (<see cref="LlmCancellation.ClassifyCode(LlmErrorCode, CancellationToken, CancellationToken)"/>).
        /// </summary>
        private static LlmErrorCode ClassifyStreamInterruption(
            LlmStreamChunk chunk,
            CancellationToken callerToken,
            CancellationToken deadlineToken)
        {
            LlmErrorCode code = LlmCancellation.ClassifyCode(code: ReportedStreamCode(chunk: chunk),
                callerToken: callerToken, deadlineToken: deadlineToken);
            return code == LlmErrorCode.Timeout || code == LlmErrorCode.Cancelled ? code : LlmErrorCode.None;
        }

        /// <summary>
        /// The failure code <paramref name="chunk"/> reports: its own code; for a chunk that carries only error
        /// text, <see cref="LlmErrorCode.Cancelled"/> from a legacy producer that writes <c>Error = "cancelled"</c>
        /// and otherwise the <see cref="LlmErrorCode.ProviderError"/> the chunk is presented as;
        /// <see cref="LlmErrorCode.None"/> for a chunk that did not fail.
        /// </summary>
        private static LlmErrorCode ReportedStreamCode(LlmStreamChunk chunk)
        {
            if (chunk.ErrorCode != LlmErrorCode.None || string.IsNullOrEmpty(value: chunk.Error))
                return chunk.ErrorCode;

            return string.Equals(a: chunk.Error, b: LlmCancellation.CancelledErrorText,
                comparisonType: StringComparison.OrdinalIgnoreCase)
                ? LlmErrorCode.Cancelled
                : LlmErrorCode.ProviderError;
        }

        /// <summary>
        /// Player-facing text for a failed turn (shown after <see cref="CoreAiChatConfig.ErrorMessagePrefix"/>).
        ///
        /// Default: a message authored by the backend for the player wins; otherwise a phrase for the
        /// typed <see cref="LlmErrorCode"/> — see <see cref="LlmErrorPresentation"/>. The technical
        /// detail (status, provider body, stack) is logged separately, so overriding this never hides
        /// diagnostics. Override to localize or to react to a specific error code.
        /// </summary>
        protected virtual string ResolveErrorMessage(Exception exception)
        {
            LlmClientException failure = LlmCancellation.FindClientException(exception: exception);
            return failure == null
                ? LlmErrorPresentation.ToUserMessage(exception: exception)
                : LlmErrorPresentation.ForChatTurn(code: failure.ErrorCode, detail: failure.Message,
                    status: failure.HttpStatus, retryAfterSeconds: failure.RetryAfterSeconds,
                    body: failure.ProviderErrorBody);
        }

        /// <summary>
        /// Player-facing text for an error reported inside a stream chunk (<see cref="LlmStreamChunk.Error"/>),
        /// where there is no exception to inspect — transport noise like the <c>HTTP error 500:</c>
        /// prefix is stripped, the rest is shown as-is.
        /// </summary>
        protected virtual string ResolveStreamErrorMessage(string chunkError)
        {
            string stripped = LlmErrorPresentation.StripHttpErrorPrefix(message: chunkError);
            return string.IsNullOrWhiteSpace(value: stripped) ? LlmErrorPresentation.DefaultUserMessage : stripped;
        }

        /// <summary>
        /// Formats assistant text before it is displayed in the chat transcript.
        /// </summary>
        protected virtual string FormatResponseText(string rawText)
        {
            return rawText;
        }

        /// <summary>
        /// Formats an executed tool call for optional display inside the chat transcript.
        /// </summary>
        protected virtual string FormatToolExecutedForChat(
            string roleId,
            string toolName,
            IDictionary<string, object?>? arguments,
            object? result)
        {
            _ = roleId;
            return CoreAiToolCallChatFormatter.BuildDisplayText(toolName: toolName, arguments: arguments,
                result: result);
        }

        internal static string NormalizeAssistantDisplayText(string text)
        {
            return string.IsNullOrEmpty(value: text) ? text : text.TrimStart();
        }

        /// <summary>
        /// Max characters of assistant text rendered into a single bubble. A backstop against the model
        /// occasionally emitting a very long dump (a real incident leaked ~16 000 chars of reasoning).
        /// </summary>
        internal const int MaxAssistantRenderChars = 4000;

        private const string CodeFence = "```";

        /// <summary>
        /// WebGL safety cap. Rendering one oversized message into a single bubble overflows UI Toolkit's
        /// GPU vertex/index buffer in WebGL (<c>GfxDevice::CopyBufferRanges: range reads out of bounds</c>
        /// → <c>memory access out of bounds</c> → app crash). Assistant text is hard-capped here as a
        /// package-level backstop (a host may also cap earlier). RENDER-ONLY: the full message still lives
        /// in chat memory/history; only what is drawn is bounded. Pure string logic — safe on Unity 6.0+.
        /// </summary>
        internal static string ClampAssistantForRender(string text)
        {
            return ClampAssistantForRender(text: text, drawnChars: out _);
        }

        /// <summary>
        /// Same as <see cref="ClampAssistantForRender(string)"/>, reporting how many characters of the message are
        /// drawn (the kept prefix, without the closing fence and ellipsis the clamp adds).
        /// </summary>
        internal static string ClampAssistantForRender(string text, out int drawnChars)
        {
            drawnChars = text?.Length ?? 0;
            if (string.IsNullOrEmpty(value: text) || text.Length <= MaxAssistantRenderChars) return text;

            int cut = char.IsHighSurrogate(c: text[index: MaxAssistantRenderChars - 1])
                ? MaxAssistantRenderChars - 1
                : MaxAssistantRenderChars;
            string clipped = text.Substring(startIndex: 0, length: cut);
            drawnChars = cut;

            // WHY: a truncation inside a ``` block leaves the fence open and breaks markdown layout; close it.
            int fences = 0;
            for (int i = clipped.IndexOf(value: CodeFence, comparisonType: StringComparison.Ordinal);
                 i >= 0;
                 i = clipped.IndexOf(value: CodeFence, startIndex: i + CodeFence.Length,
                     comparisonType: StringComparison.Ordinal))
                fences++;

            if ((fences & 1) == 1) clipped += "\n" + CodeFence;

            return clipped + "\n\n…";
        }

        /// <summary>
        /// Whether a turn that captured <paramref name="turnGeneration"/> at its start has been
        /// superseded by a newer turn. Stale turns must not mutate transcript or busy state.
        /// </summary>
        internal static bool IsStaleTurn(int turnGeneration, int currentTurnGeneration)
        {
            return turnGeneration != currentTurnGeneration;
        }

        /// <summary>
        /// Render-only append for one streamed chunk. Below <see cref="MaxAssistantRenderChars"/> the
        /// chunk is appended verbatim; the append that crosses the cap seals the bubble via
        /// <see cref="ClampAssistantForRender"/> (clamped, open code fence closed, ellipsis marker) and
        /// sets <paramref name="cappedAtLimit"/> so callers stop rendering later chunks. The full
        /// response text is accumulated separately and still reaches history/persistence untouched.
        /// </summary>
        internal static string AppendStreamingChunkForRender(
            string renderedText,
            string chunk,
            out bool cappedAtLimit)
        {
            renderedText ??= string.Empty;
            if (renderedText.Length >= MaxAssistantRenderChars)
            {
                cappedAtLimit = true;
                return renderedText;
            }

            if (string.IsNullOrEmpty(value: chunk))
            {
                cappedAtLimit = false;
                return renderedText;
            }

            string combined = renderedText + chunk;
            if (combined.Length <= MaxAssistantRenderChars)
            {
                cappedAtLimit = false;
                return combined;
            }

            cappedAtLimit = true;
            return ClampAssistantForRender(text: combined);
        }

        /// <summary>
        /// Creates message bubble.
        /// </summary>
        protected virtual VisualElement CreateMessageBubble(string text, bool isUser)
        {
            VisualElement row = CreateMessageBubbleRow(isUser: isUser);
            VisualElement avatar = row.Q<VisualElement>(name: "coreai-message-avatar");
            VisualElement contentSlot = row.Q<VisualElement>(name: "coreai-message-content-slot");

            if (!isUser)
            {
                VisualElement rendered =
                    BubbleRenderer?.CreateAssistantContent(text: NormalizeAssistantDisplayText(text: text));
                if (rendered != null)
                {
                    ApplyAvatarSprite(avatar: avatar);
                    AddBubbleContent(row: row, contentSlot: contentSlot, content: rendered);
                    return row;
                }

                Label bubble = new(text: NormalizeAssistantDisplayText(text: text));
                bubble.style.whiteSpace = WhiteSpace.Normal;
                bubble.AddToClassList(className: "coreai-chat-message");
                bubble.AddToClassList(className: "coreai-ai-message");
                MakeTextSelectable(label: bubble);

                ApplyAvatarSprite(avatar: avatar);
                AddBubbleContent(row: row, contentSlot: contentSlot, content: bubble);
            }
            else
            {
                avatar?.RemoveFromHierarchy();

                Label bubble = new(text: text);
                bubble.style.whiteSpace = WhiteSpace.Normal;
                bubble.AddToClassList(className: "coreai-chat-message");
                bubble.AddToClassList(className: "coreai-user-message");
                MakeTextSelectable(label: bubble);

                AddBubbleContent(row: row, contentSlot: contentSlot, content: bubble);
            }

            return row;
        }

        /// <summary>
        /// Lets the user highlight and copy (Ctrl/Cmd+C) part of a chat message. UI Toolkit
        /// <see cref="Label"/>s are not selectable by default, so message bubbles could not be copied.
        /// </summary>
        private static void MakeTextSelectable(Label label)
        {
            label.selection.isSelectable = true;
            label.selection.doubleClickSelectsWord = true;
            label.selection.tripleClickSelectsLine = true;
            label.focusable = true; // WHY: required so Ctrl/Cmd+C copies the active selection
        }

        private EventCallback<PointerUpEvent> _messageCopyMenuCallback;

        private void ShowMessageCopyMenu(PointerUpEvent evt)
        {
            if (evt.button != 1 || evt.currentTarget is not VisualElement row) return;

            string text = row.Q<CoreAiMarkdownView>()?.Markdown ?? row.Q<Label>(className: "coreai-chat-message")?.text;
            if (string.IsNullOrEmpty(value: text)) return;

            CoreAiPopupMenu.Show(anchor: row, bounds: EndpointPopupBounds(), items: new[]
            {
                new CoreAiPopupMenu.Item(label: "Copy message", select: () => CoreAiMarkdownClipboard.Write(text: text))
            });
            evt.StopPropagation();
        }

        /// <summary>
        /// Builds the bare message row (template clone or the built-in
        /// <see cref="CoreAiChatMessageBubbleElement"/>) with its side classes applied and no content.
        /// Exposed to subclasses so a host that only replaces the BUBBLE CONTENT (markdown, custom
        /// widgets) does not have to copy the row scaffolding — override
        /// <see cref="CreateMessageBubble"/>, call this, then fill <c>coreai-message-content-slot</c>.
        /// </summary>
        /// <param name="isUser">True for a user row, false for an assistant row.</param>
        protected VisualElement CreateMessageBubbleRow(bool isUser)
        {
            VisualElement row = null;
            if (messageBubbleTemplate != null)
            {
                TemplateContainer container = messageBubbleTemplate.CloneTree();
                row = container.Q<VisualElement>(name: "coreai-message-row");
                if (row != null) row.RemoveFromHierarchy();
            }

            if (row == null) row = new CoreAiChatMessageBubbleElement();

            row.RemoveFromClassList(className: "coreai-user-row");
            row.RemoveFromClassList(className: "coreai-ai-row");
            row.AddToClassList(className: "coreai-message-row");
            row.AddToClassList(className: isUser ? "coreai-user-row" : "coreai-ai-row");
            row.RegisterCallback(callback: _messageCopyMenuCallback ??= ShowMessageCopyMenu);

            // WHY: matched by INTERFACE, not by the concrete package element — a host whose bubble
            // template instantiates its own side-aware element still gets IsUser applied here.
            if (row is ICoreAiChatMessageBubble bubble) bubble.IsUser = isUser;

            return row;
        }

        private void ApplyAvatarSprite(VisualElement avatar)
        {
            if (avatar == null || config?.AiAvatarIcon == null) return;

            avatar.style.backgroundImage = Background.FromSprite(s: config.AiAvatarIcon);
        }

        private static void AddBubbleContent(VisualElement row, VisualElement contentSlot, VisualElement content)
        {
            if (contentSlot == null)
            {
                row.Add(child: content);
                return;
            }

            contentSlot.Clear();
            contentSlot.Add(child: content);
        }

        public void AddMessage(string text, bool isUser)
        {
            if (MessageScroll == null) return;

            if (!isUser && !Options.ShowToolCallsInChat && IsToolLifecycleNotification(text: text)) return;

            if (isUser && _chatService != null) HydrateStartupMessagesFromStore();
            AppendMessageBubble(text: text, isUser: isUser);
        }

        /// <summary>
        /// Renders one message bubble. The WebGL text cap is applied to live and persisted messages;
        /// only the rendered copy is shortened.
        /// </summary>
        private VisualElement AppendMessageBubble(string text, bool isUser, int restoreIndex = -1)
        {
            if (MessageScroll == null) return null;
            _visibleTranscript ??= GetTranscriptOwner();
            if (restoreIndex < 0) HideTypingIndicator();

            // WHY both sides: host-submitted user text is no longer bounded by MaxMessageLength (nor is typed
            // text when the limit is 0), so a long briefing appended as a user bubble can overflow the WebGL
            // vertex buffer exactly like a long reply.
            if (text != null && text.Length > MaxAssistantRenderChars)
            {
                int total = text.Length;
                text = ClampAssistantForRender(text: text, drawnChars: out int drawn);
                string line =
                    $"[CoreAiChatPanel] {(isUser ? "User" : "Assistant")} message drawn clipped: {total} chars " +
                    $"total -> {drawn} drawn, {total - drawn} not drawn (render cap; the full text stays in history).";
                // WHY: repeated reads of the same stored history should leave the warnings for live turns.
                if (restoreIndex >= 0)
                    Logger.LogInfo(feature: GameLogFeature.Core, message: line);
                else
                    Logger.LogWarning(feature: GameLogFeature.Core, message: line);
            }

            VisualElement bubble = CreateMessageBubble(text: text, isUser: isUser);
            if (restoreIndex >= 0)
            {
                MessageScroll.Insert(index: restoreIndex, element: bubble);
                return bubble;
            }

            if (isUser || IsRestoringHistory)
                RememberReaderPositionBeforeAppend();
            else
                NoteAssistantRowAppending();

            MessageScroll.Add(child: bubble);
            if (isUser)
            {
                // WHY: the learner's own message always lands at the bottom; the answer that follows
                // starts a fresh anchor. Sending is also a deliberate return to the bottom, so the
                // reader is following again — whatever they were reading before, they left it.
                _turnAnchorRow = null;
                _readerFollowsBottom = true;
                _readerReleasedAnchor = false;
                ScrollToBottom();
            }
            else
            {
                ScrollForNewAssistantRow(row: bubble);
            }
            return bubble;
        }

        private static bool IsToolLifecycleNotification(string text)
        {
            if (string.IsNullOrWhiteSpace(value: text)) return false;

            string value = text.TrimStart();
            return value.StartsWith(value: "Tool call completed:",
                       comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(value: "Tool calls completed:",
                       comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(value: "Tool call failed:", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(value: "Tool calls failed:", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(value: "Tool call started:", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(value: "Tool calls started:", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(value: "[Tool]", comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private void TryRegisterToolCallChatDisplay()
        {
            TryUnregisterToolCallChatDisplay();
            // WHY: always subscribe — the handler also tracks `_lastToolNameInTurn` for the
            // ToolRoundStarted public event, independent of `ShowToolCallsInChat`. The bubble-rendering
            // branch inside the handler is still gated by runtime options.
            _toolExecutedChatHandler = OnToolExecutedChatDisplay;
            CoreAi.OnToolExecuted += _toolExecutedChatHandler;
        }

        private void TryUnregisterToolCallChatDisplay()
        {
            if (_toolExecutedChatHandler == null) return;

            CoreAi.OnToolExecuted -= _toolExecutedChatHandler;
            _toolExecutedChatHandler = null;
        }

        private void OnToolExecutedChatDisplay(
            string roleId,
            string toolName,
            IDictionary<string, object?>? arguments,
            object? result)
        {
            object revision = Volatile.Read(location: ref _transcriptRevision);
            int generation = Volatile.Read(location: ref _currentTurnGeneration);
            if (roleId != ActiveRoleId) return;
            AgentSessionMember caller = AgentToolCallerScope.Current;

            UniTask.Void(async () =>
            {
                try
                {
                    // WHY: CoreAi.OnToolExecuted fires on a threadpool thread and
                    // GetOrCreateCancellationTokenSource() is a mutator (Cancel + Dispose + replace), so
                    // calling it here raced the Stop button into an ObjectDisposedException or a lost
                    // cancellation. Hop to the main thread first; the checks below already drop the bubble
                    // when the panel went away.
                    await SwitchToToolDisplayThreadAsync();
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (!CanDisplayForTranscript(role: roleId, revision: revision, generation: generation)) return;
                if (!string.IsNullOrEmpty(value: caller?.TraceId) && caller.TraceId != _activeRequestTraceId) return;
                if (caller?.ActorContext is ActorContext actor && _visibleTranscript.HasValue &&
                    (actor.ActorId != _visibleTranscript.Value.Actor || actor.WorldId != _visibleTranscript.Value.World)) return;
                _lastToolNameInTurn = toolName;
                if (!Options.ShowToolCallsInChat || MessageScroll == null) return;

                string line = FormatToolExecutedForChat(roleId: roleId, toolName: toolName, arguments: arguments,
                    result: result);
                if (string.IsNullOrWhiteSpace(value: line) ||
                    !CanDisplayForTranscript(role: roleId, revision: revision, generation: generation)) return;

                AppendToolCallBubble(text: line);
            });
        }

        /// <summary>Dispatches a tool notification to the panel's UI thread.</summary>
        protected virtual UniTask SwitchToToolDisplayThreadAsync() =>
            CoreAiWebGlUiThreadMarshaling.SwitchToMainThreadForUiOptional(cancellationToken: CancellationToken.None);

        private void AppendToolCallBubble(string text)
        {
            HideTypingIndicator();
            AppendStatusRow(text: text);
        }

        private void AppendStatusRow(string text)
        {
            if (MessageScroll == null) return;

            VisualElement row = new();
            row.AddToClassList(className: "coreai-message-row");
            row.AddToClassList(className: "coreai-tool-call-row");

            Label label = new(text: text.Trim());
            label.style.whiteSpace = WhiteSpace.Normal;
            label.AddToClassList(className: "coreai-chat-message");
            label.AddToClassList(className: "coreai-tool-call-message");

            row.Add(child: label);
            AppendTranscriptStatus(row: row);
        }

        private void AppendTranscriptStatus(VisualElement row)
        {
            _visibleTranscript ??= GetTranscriptOwner();
            RememberReaderPositionBeforeAppend();
            MessageScroll.Add(child: row);
            // WHY: a tool-call line is assistant content like any other, so it obeys the same scroll
            // policy — an unconditional jump to the bottom here would take the view away from a reader
            // who is deliberately looking further up.
            ScrollForNewAssistantRow(row: row);
        }

        public void SetSendEnabled(bool enabled)
        {
            if (SendButton != null) SendButton.SetEnabled(value: enabled);
        }

        private void StopActiveGeneration(string outgoingRoleId = null)
        {
            // WHY the destroyed check: OnDestroy already cancelled the request and released the root source; a stop
            // that arrives afterwards (a host's watchdog, a late button handler) would arm a new root nobody disposes.
            if (_destroyed || _isStopping ||
                (!IsRequestInProgress && !IsCancellationSourceActive(source: _compactCommandCts))) return;

            // WHY: Stop transfers turn ownership before any cancellation/busy callbacks. A reentrant
            // successor started by BusyStateChanged(false) receives a newer generation and cannot be
            // mistaken for the turn being stopped.
            Interlocked.Increment(location: ref _currentTurnGeneration);
            _isStopping = true;
            _activeUiProgress = null;
            RefreshRetryStatus();
            ResetLongRequestHint();
            UpdateControlButtonsState();
            UpdateSendButtonVisualState();
            try
            {
                _stopRequestedByUser = true;
                // WHY closed before the cancel: the lines already in it stay there for the orchestrator to keep in
                // the history, and a line sent after the stop is a turn of its own, never a continuation.
                _activeInbox?.Close();
                _activeInbox = null;
                _lateLines.Clear();
                string roleId = outgoingRoleId ?? ActiveRoleId;
                CancellationTokenSource activeRequestCts = _activeRequestCts;

                StopActorWork(roleId: roleId);

                // WHY: cancel the active HTTP/streaming request. On WebGL, cancellation callbacks can
                // surface browser/JS-side exceptions; stop must never throw back into the UI loop.
                if (IsCancellationSourceActive(source: activeRequestCts))
                {
                    try
                    {
                        activeRequestCts.Cancel();
                        if (ReferenceEquals(objA: _activeRequestCts, objB: activeRequestCts))
                        {
                            _activeRequestCts = null;
                            _activeRequestActor = null;
                        }
                    }
                    catch (Exception cancelEx)
                    {
                        if (ReferenceEquals(objA: _activeRequestCts, objB: activeRequestCts))
                        {
                            _activeRequestCts = null;
                            _activeRequestActor = null;
                        }

                        Logger.LogWarning(feature: GameLogFeature.Core,
                            message:
                            $"[CoreAiChatPanel] StopActiveGeneration: request cancel failed: {cancelEx.Message}");
                    }
                }
                else if (ReferenceEquals(objA: _activeRequestCts, objB: activeRequestCts))
                {
                    _activeRequestCts = null;
                    _activeRequestActor = null;
                }

                CancelAndReplaceRootCancellationSource(context: "StopActiveGeneration");
                FinishStreaming();
                HideTypingIndicator();
                _isSending = false;
            }
            finally
            {
                _isStopping = false;
                UpdateControlButtonsState();
                UpdateSendButtonVisualState();
            }
        }

        private static bool IsCancellationSourceActive(CancellationTokenSource source)
        {
            if (source == null) return false;

            try
            {
                _ = source.Token;
                return !source.IsCancellationRequested;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        private void CancelAndReplaceRootCancellationSource(string context)
        {
            CancellationTokenSource root = _cts;
            if (root != null)
            {
                try
                {
                    root.Cancel();
                }
                catch (Exception cancelEx)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] {context}: root cancel failed: {cancelEx.Message}");
                }

                try
                {
                    root.Dispose();
                }
                catch (Exception disposeEx)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] {context}: root dispose failed: {disposeEx.Message}");
                }
            }

            // WHY no replacement outside an active lifecycle: the next turn creates the root lazily through
            // GetOrCreateCancellationTokenSource, while a source armed on a disabled or destroyed panel has no owner
            // left to dispose it.
            if (!_lifecycleActive)
            {
                if (ReferenceEquals(objA: _cts, objB: root)) _cts = null;

                return;
            }

            if (ReferenceEquals(objA: _cts, objB: root) || _cts == null || IsCancellationRequested(source: _cts))
                _cts = new CancellationTokenSource();
        }

        private static bool IsCancellationRequested(CancellationTokenSource source)
        {
            if (source == null) return false;

            try
            {
                return source.IsCancellationRequested;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        private void UpdateControlButtonsState()
        {
            bool actionInProgress = IsActionInProgress();
            if (ClearButton != null) ClearButton.SetEnabled(value: !actionInProgress);
        }

        private void UpdateSendButtonVisualState()
        {
            // WHY: single funnel for busy-state changes — every flag mutation in the panel already
            // calls UpdateSendButtonVisualState() to refresh the send/stop affordance, so emitting the
            // public BusyStateChanged event here keeps the contract consistent without sprinkling
            // RaiseBusyStateChangedIfChanged() everywhere.
            RaiseBusyStateChangedIfChanged();

            bool isBusy = IsRequestInProgress || IsCancellationSourceActive(source: _compactCommandCts);
            bool stopEnabled = Options.EnableStopGeneration;
            ICoreAiChatTextOptions textOptions = TextOptions;
            if (SendButton != null)
            {
                SendButton.text = TextOrDefault(text: textOptions.SendButtonText,
                    fallback: CoreAiChatOptions.DefaultSendButtonText);
                SendButton.tooltip =
                    TextOrDefault(text: textOptions.SendButtonTooltip,
                        fallback: CoreAiChatOptions.DefaultSendButtonTooltip);
                SendButton.SetEnabled(
                    value: ShouldSendButtonBeEnabled(isStopping: _isStopping, isClearing: _isClearing));
                SendButton.RemoveFromClassList(className: SendButtonStopClassName);
            }

            if (StopButton != null)
            {
                StopButton.text = GetStopButtonText(stopText: textOptions.StopButtonText);
                StopButton.tooltip = GetStopButtonTooltip(stopTooltip: textOptions.StopButtonTooltip);
                StopButton.SetEnabled(
                    value: ShouldStopButtonBeEnabled(isStopping: _isStopping, isClearing: _isClearing));
                StopButton.style.display = ShouldShowStopButton(isBusy: isBusy, stopGenerationEnabled: stopEnabled)
                    ? DisplayStyle.Flex
                    : DisplayStyle.None;
            }
        }

        /// <summary>The stop button's text: <paramref name="stopText"/>, or the default when it is null.</summary>
        internal static string GetStopButtonText(string stopText = null)
        {
            return TextOrDefault(text: stopText, fallback: CoreAiChatOptions.DefaultStopButtonText);
        }

        /// <summary>The stop button's tooltip: <paramref name="stopTooltip"/>, or the default when it is null.</summary>
        internal static string GetStopButtonTooltip(string stopTooltip = null)
        {
            return TextOrDefault(text: stopTooltip, fallback: CoreAiChatOptions.DefaultStopButtonTooltip);
        }

        /// <summary>The stop button is on screen while a turn runs, when Stop Generation is on.</summary>
        internal static bool ShouldShowStopButton(bool isBusy, bool stopGenerationEnabled)
        {
            return isBusy && stopGenerationEnabled;
        }

        /// <summary>The stop button takes a click unless a stop or a clear is already under way.</summary>
        internal static bool ShouldStopButtonBeEnabled(bool isStopping, bool isClearing)
        {
            return !isStopping && !isClearing;
        }

        /// <summary>
        /// The send button takes a click unless a stop or a clear is under way. A running turn does not disable it:
        /// what the player sends then goes to the turn's inbox and reaches the model at its next step.
        /// </summary>
        internal static bool ShouldSendButtonBeEnabled(bool isStopping, bool isClearing)
        {
            return !isStopping && !isClearing;
        }

        public void ShowTypingIndicator()
        {
            // WHY: recorded BEFORE the readiness guard - the panel must know the indicator is due even
            // when the current tree cannot show it yet, so ApplyPanelStateToTree can restore it on the
            // next bind instead of leaving a running turn with no visible progress.
            _typingIndicatorVisible = true;
            _typingToolProgressHintActive = false;

            if (TypingIndicator == null || !IsElementReadyForStyle(element: TypingIndicator)) return;

            // WHY: streaming calls this on every chunk. Without stopping the previous scheduled item first,
            // each call leaked another repeating job — hundreds of live jobs per turn, and they fought the
            // tool-progress hint into a flicker.
            StopTypingAnimation();

            TypingIndicator.style.display = DisplayStyle.Flex;

            if (TypingLabel != null && IsElementReadyForStyle(element: TypingLabel))
                TypingLabel.text = Options.TypingIndicatorText ?? string.Empty;

            // WHY: a host can hand the panel its typing row outside BindUI (embedded trees, tests), so the
            // dots are re-resolved whenever they are missing or no longer part of a live tree.
            if (_typingDots == null || _typingDots.parent == null) _typingDots = ResolveOrCreateTypingDots();

            if (_typingDots == null || !IsElementReadyForStyle(element: _typingDots)) return;

            VisualElement dots = _typingDots;
            dots.style.display = DisplayStyle.Flex;
            // WHY: the only code left in this animation is one state flip — UI Toolkit has no @keyframes,
            // so a looping indicator needs a toggle to transition against. Duration, easing and the
            // per-dot stagger (transition-delay) live in CoreAiChatTypingDots.uss. The job holds the
            // element it animates (not the field), so a UI rebuild that clears the field cannot make a
            // still-draining job throw.
            _typingAnimation = dots.schedule
                .Execute(() => dots.ToggleInClassList(className: TypingDotsPulseClassName))
                .Every(intervalMs: TypingDotsPulseIntervalMilliseconds);
        }

        private void ApplyStreamingToolProgressTypingHint()
        {
            _typingToolProgressHintActive = true;

            if (TypingLabel == null || !IsElementReadyForStyle(element: TypingLabel)) return;

            StopTypingAnimation();
            // WHY: the hint is a STATIC status line ("running tools…"), so the dots must not keep
            // pulsing next to it — the same intent the old code had when it stopped the text animation.
            SetTypingDotsVisible(visible: false);
            string fromConfig = Options.StreamingToolProgressHint;
            TypingLabel.text = string.IsNullOrWhiteSpace(value: fromConfig)
                ? DefaultStreamingToolProgressHint
                : fromConfig.Trim();
        }

        public void HideTypingIndicator()
        {
            _typingIndicatorVisible = false;
            _typingToolProgressHintActive = false;

            if (TypingIndicator != null && IsElementReadyForStyle(element: TypingIndicator))
                TypingIndicator.style.display = DisplayStyle.None;

            StopTypingAnimation();
        }

        private void StopTypingAnimation()
        {
            _typingAnimation?.Pause();
            _typingAnimation = null;
            _typingDots?.RemoveFromClassList(className: TypingDotsPulseClassName);
        }

        private void SetTypingDotsVisible(bool visible)
        {
            if (_typingDots == null || !IsElementReadyForStyle(element: _typingDots)) return;

            _typingDots.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>
        /// Returns the three-dot element of the typing row, creating it when the host's chat UXML predates
        /// it. The package stylesheet that animates the dots is attached to the chat root here as well, so a
        /// host with its own UXML/USS gets a working indicator without copying any rules.
        /// </summary>
        private VisualElement ResolveOrCreateTypingDots()
        {
            if (TypingIndicator == null) return null;

            EnsureTypingDotsStyleSheet();

            VisualElement existing = TypingIndicator.Q<VisualElement>(name: TypingDotsElementName);
            if (existing != null) return existing;

            VisualElement dots = new() { name = TypingDotsElementName, pickingMode = PickingMode.Ignore };
            dots.AddToClassList(className: TypingDotsClassName);
            for (int index = 1; index <= TypingDotCount; index++)
            {
                VisualElement dot = new() { pickingMode = PickingMode.Ignore };
                dot.AddToClassList(className: TypingDotClassName);
                dot.AddToClassList(className: $"{TypingDotClassName}--{index}");
                dots.Add(child: dot);
            }

            VisualElement host = TypingLabel?.parent ?? TypingIndicator;
            host.Add(child: dots);
            return dots;
        }

        private void EnsureTypingDotsStyleSheet()
        {
            if (Root == null) return;

            StyleSheet sheet = Resources.Load<StyleSheet>(path: TypingDotsStyleSheetResourcePath);
            if (sheet == null || Root.styleSheets.Contains(styleSheet: sheet)) return;

            Root.styleSheets.Add(styleSheet: sheet);
        }

        /// <summary>
        /// USS class marking the ONE bubble a turn is currently streaming into. Hosts may probe the
        /// transcript for it to tell "a turn is producing text right now" from "the transcript is settled".
        /// </summary>
        public const string StreamingActiveUssClassName = "coreai-streaming-active";

        /// <summary>
        /// Takes the streaming affordance off the currently open bubble and lets go of it.
        /// </summary>
        private void ReleaseActiveStreamingBubble()
        {
            if (_streamingLabel == null) return;

            Label released = _streamingLabel;
            released.RemoveFromClassList(className: StreamingActiveUssClassName);
            _streamingLabel = null;
            // WHY the field, not BubbleRenderer: a bubble that never got text has nothing to complete, and teardown
            // must not resolve a renderer.
            _bubbleRenderer?.OnStreamingBubbleCompleted(bubble: released);
        }

        /// <summary>
        /// Opens a fresh assistant bubble for the in-flight turn and returns it (null when there is no
        /// message container to render into).
        /// </summary>
        private Label StartStreaming()
        {
            HideTypingIndicator();
            ResetLongRequestHint();
            _isStreaming = true;
            RaiseBusyStateChangedIfChanged();
            ReleaseActiveStreamingBubble();
            _streamingBubbleSealed = false;
            _streamingRenderCapReached = false;

            if (MessageScroll == null) return null;
            _visibleTranscript ??= GetTranscriptOwner();

            VisualElement templateRow = CreateMessageBubbleRow(isUser: false);
            VisualElement avatar = templateRow.Q<VisualElement>(name: "coreai-message-avatar");
            VisualElement contentSlot = templateRow.Q<VisualElement>(name: "coreai-message-content-slot");
            ApplyAvatarSprite(avatar: avatar);

            _streamingLabel = new Label(text: string.Empty);
            _streamingLabel.style.whiteSpace = WhiteSpace.Normal;
            _streamingLabel.AddToClassList(className: "coreai-chat-message");
            _streamingLabel.AddToClassList(className: "coreai-ai-message");
            _streamingLabel.AddToClassList(className: StreamingActiveUssClassName);
            MakeTextSelectable(label: _streamingLabel);

            AddBubbleContent(row: templateRow, contentSlot: contentSlot, content: _streamingLabel);
            // WHY: record the bubble in open order — after the turn a host needs EVERY segment, not
            // just the last one (see TurnStreamingBubbles).
            _turnStreamingBubbles.Add(item: _streamingLabel);
            NoteAssistantRowAppending();
            MessageScroll.Add(child: templateRow);
            ScrollForNewAssistantRow(row: templateRow);
            return _streamingLabel;
        }

        /// <summary>
        /// Appends one streamed chunk to the in-flight bubble's rendered text. Stale turns are dropped
        /// (defense-in-depth behind the <see cref="IsRequestInProgress"/> gate), and the rendered text
        /// is hard-capped at <see cref="MaxAssistantRenderChars"/> — the WebGL GPU-buffer backstop that
        /// <see cref="AddMessage"/> applies to non-streamed bubbles (full text still reaches history).
        /// </summary>
        private void AppendToStreaming(string chunk, int turnGeneration)
        {
            if (_streamingLabel == null || !_isStreaming || _streamingRenderCapReached) return;

            if (IsStaleTurn(turnGeneration: turnGeneration, currentTurnGeneration: _currentTurnGeneration)) return;

            // WHY: following the tail is re-evaluated on EVERY chunk. A learner who moved up in the middle
            // of an answer has by that very act stopped following - and the feed must let them go.
            if (ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom) RememberReaderPositionBeforeAppend();

            _streamingLabel.text =
                AppendStreamingChunkForRender(renderedText: _streamingLabel.text, chunk: chunk,
                    cappedAtLimit: out bool cappedAtLimit);
            if (cappedAtLimit)
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message:
                    $"[CoreAiChatPanel] Streamed assistant reply reached the render cap of {MaxAssistantRenderChars} " +
                    "chars; the rest of this reply is not drawn (the full text stays in history).");

            _streamingRenderCapReached = cappedAtLimit;
            BubbleRenderer?.OnStreamingTextChanged(bubble: _streamingLabel);
            if (ScrollAnchor == ChatScrollAnchor.Bottom
                || (ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom && _readerFollowsBottom))
                ScheduleStreamingScrollToBottom();
        }

        /// <summary>
        /// Appends the next piece of speech to the turn's full response. The message-separation rule itself
        /// is shared by every accumulator and lives in <see cref="StreamedMessageJoiner"/> - this is only
        /// the call.
        /// <para>
        /// The bubbles on screen have already been split apart, but <c>fullResponse</c> goes to the role's
        /// history and to the response handlers as ONE string, so the separator is needed here too:
        /// otherwise the glued-together "Проверь себя:**Ход завершён…**" surfaces again the next time that
        /// same history is shown.
        /// </para>
        /// </summary>
        internal static string AppendStreamedMessage(string fullResponse, string formatted, bool startsNewMessage)
        {
            return StreamedMessageJoiner.Append(accumulated: fullResponse, text: formatted,
                startsNewMessage: startsNewMessage);
        }

        /// <summary>
        /// The same contract for a builder accumulator, so a streamed turn never re-copies its own text.
        /// <para>
        /// WHY: the string form copies everything accumulated so far on every visible chunk, so the work
        /// grows with the square of the answer length — on WebGL's single thread, while the model is
        /// still generating. The separation rule itself is NOT duplicated here: it stays the one owned by
        /// <see cref="StreamedMessageJoiner"/>, which already has a builder overload.
        /// </para>
        /// <para>
        /// <paramref name="scratch"/> is one instance reused for the whole turn. The joiner's builder
        /// overload takes a chunk, and allocating a fresh one per token would just swap a large copy for
        /// a small allocation instead of removing per-chunk work.
        /// </para>
        /// </summary>
        internal static void AppendStreamedMessage(StringBuilder fullResponse, string formatted,
            bool startsNewMessage, LlmStreamChunk scratch)
        {
            scratch.Text = formatted;
            scratch.StartsNewMessage = startsNewMessage;
            StreamedMessageJoiner.Append(accumulated: fullResponse, chunk: scratch);
        }

        /// <summary>
        /// Closes the in-flight streaming bubble at a tool-round boundary so subsequent prose opens a
        /// fresh bubble below the tool-call bubbles (claude/cursor behaviour), instead of being appended
        /// to the bubble that was opened before the tools ran.
        /// </summary>
        private void SealStreamingBubbleIfAny()
        {
            if (_streamingLabel == null || !_isStreaming) return;

            ReleaseActiveStreamingBubble();
            _streamingBubbleSealed = true;
        }

        /// <summary>
        /// Brings the bubbles an ABANDONED turn opened to their terminal look.
        /// </summary>
        private void SealAbandonedTurnBubbles(List<Label> bubbles)
        {
            if (bubbles == null) return;

            for (int i = 0; i < bubbles.Count; i++)
            {
                Label bubble = bubbles[index: i];
                if (bubble == null) continue;

                if (ReferenceEquals(objA: bubble, objB: _streamingLabel))
                {
                    // WHY: the live turn has not opened a bubble of its own yet (StartStreaming reassigns
                    // this field), so the reference still points at OUR dead bubble — release it properly
                    // instead of leaving the next turn to orphan it.
                    ReleaseActiveStreamingBubble();
                    continue;
                }

                bubble.RemoveFromClassList(className: StreamingActiveUssClassName);
            }

            bubbles.Clear();
        }

        private void FinishStreaming()
        {
            _streamingScrollScheduled = false;
            ReleaseActiveStreamingBubble();
            _isStreaming = false;
            _streamingRenderCapReached = false;
            RaiseBusyStateChangedIfChanged();
        }

        /// <summary>
        /// Queues <paramref name="job"/> on the message ScrollView's scheduler, guarded against the panel
        /// being torn down before the job runs.
        /// <para>
        /// Every deferred scroll job MUST go through here. <see cref="ResetUiReferences"/> nulls the UI
        /// fields, but jobs queued earlier keep firing on the still-live visual tree until Unity detaches
        /// it, so a job landing in that window reads a null field — the scroll settle chain used to
        /// dereference <see cref="MessageScroll"/> there and threw out of
        /// <c>BaseRuntimePanel.Update</c>.
        /// </para>
        /// </summary>
        /// <param name="job">Work to run on the scheduler once the panel is confirmed alive.</param>
        /// <param name="delayMilliseconds">Delay before the first run; 0 runs on the next scheduler pass.</param>
        private void ScheduleOnMessageScroll(Action job, long delayMilliseconds = 0)
        {
            ScrollView scroll = MessageScroll;
            if (scroll == null) return;

            IVisualElementScheduledItem item = scroll.schedule.Execute(() => RunMessageScrollJob(job: job));
            if (delayMilliseconds > 0) item.StartingIn(delayMs: delayMilliseconds);
        }

        /// <summary>
        /// Same as <see cref="ScheduleOnMessageScroll"/> for a job that already carries the
        /// <see cref="RunMessageScrollJob"/> guard (the cached jobs built by <see cref="EnsureScrollJobs"/>),
        /// so scheduling it allocates no wrapper closure.
        /// </summary>
        private void ScheduleGuardedOnMessageScroll(Action guardedJob, long delayMilliseconds = 0)
        {
            ScrollView scroll = MessageScroll;
            if (scroll == null) return;

            IVisualElementScheduledItem item = scroll.schedule.Execute(updateEvent: guardedJob);
            if (delayMilliseconds > 0) item.StartingIn(delayMs: delayMilliseconds);
        }

        /// <summary>
        /// Runs a scheduled scroll job unless the panel or its UI references went away first. Named (not
        /// inlined into the closure) so the guard itself is reachable from a regression test.
        /// </summary>
        private void RunMessageScrollJob(Action job)
        {
            if (this == null || MessageScroll == null) return;

            job();
        }

        // The bottom-scroll jobs, built once per panel (see EnsureScrollJobs).
        private Action _guardedSnapScrollToBottomJob;
        private Action _guardedScrollToBottomPassJob;
        private Action _guardedStreamingScrollPassJob;

        /// <summary>
        /// Builds the bottom-scroll jobs once. They capture only the panel, so one instance of each
        /// serves every scroll for the panel's lifetime.
        /// <para>
        /// WHY: <see cref="ScheduleStreamingScrollToBottom"/> runs once per frame for the whole time an
        /// answer streams, and every run allocated the pass closure, the wrapper closure that guards
        /// it, the <see cref="SnapScrollToBottom"/> method-group delegate and a second wrapper - four
        /// delegates a frame, at 60 fps, for the entire answer. The scheduler item UI Toolkit creates
        /// per <c>schedule.Execute</c> remains; the delegates are now zero.
        /// </para>
        /// </summary>
        private void EnsureScrollJobs()
        {
            if (_guardedStreamingScrollPassJob != null) return;

            Action snapScrollToBottom = SnapScrollToBottom;
            _guardedSnapScrollToBottomJob = () => RunMessageScrollJob(job: snapScrollToBottom);

            Action scrollToBottomPass = () =>
            {
                _scrollToBottomScheduled = false;
                SnapScrollToBottom();
                ScheduleGuardedOnMessageScroll(guardedJob: _guardedSnapScrollToBottomJob);
                ScheduleGuardedOnMessageScroll(guardedJob: _guardedSnapScrollToBottomJob, delayMilliseconds: 80);
                ScheduleGuardedOnMessageScroll(guardedJob: _guardedSnapScrollToBottomJob, delayMilliseconds: 200);
                ScheduleGuardedOnMessageScroll(guardedJob: _guardedSnapScrollToBottomJob, delayMilliseconds: 500);
            };
            _guardedScrollToBottomPassJob = () => RunMessageScrollJob(job: scrollToBottomPass);

            Action streamingScrollPass = () =>
            {
                _streamingScrollScheduled = false;
                SnapScrollToBottom();
                ScheduleGuardedOnMessageScroll(guardedJob: _guardedSnapScrollToBottomJob);
            };
            _guardedStreamingScrollPassJob = () => RunMessageScrollJob(job: streamingScrollPass);
        }

        /// <summary>
        /// Requests a scroll to the newest message. Coalesced: a burst of appended messages schedules a
        /// single settle chain (immediate + delayed snaps for late layout passes) instead of five
        /// scheduler jobs per message.
        /// </summary>
        protected void ScrollToBottom()
        {
            if (MessageScroll == null) return;

            // WHY: a new request to go down outranks an earlier "the reader scrolled away" - it is either the
            // reader's own action (send, the jump button) or a mode that always follows.
            _pendingBottomSnapsCancelled = false;
            if (_scrollToBottomScheduled) return;

            _scrollToBottomScheduled = true;
            EnsureScrollJobs();
            ScheduleGuardedOnMessageScroll(guardedJob: _guardedScrollToBottomPassJob);
        }

        /// <summary>
        /// At most one pending scroll pass per streaming burst (see <see cref="AppendToStreaming"/>).
        /// </summary>
        private void ScheduleStreamingScrollToBottom()
        {
            if (MessageScroll == null) return;

            _pendingBottomSnapsCancelled = false;
            if (_streamingScrollScheduled) return;

            _streamingScrollScheduled = true;
            EnsureScrollJobs();
            ScheduleGuardedOnMessageScroll(guardedJob: _guardedStreamingScrollPassJob);
        }

        private void SnapScrollToBottom()
        {
            if (MessageScroll?.verticalScroller == null || _pendingBottomSnapsCancelled) return;

            Scroller vs = MessageScroll.verticalScroller;
            SetFeedScrollValue(scroller: vs, value: vs.highValue);
        }

        [Header(header: "Scroll")]
        [SerializeField]
        [Tooltip(
            tooltip: "Where the chat scrolls when the assistant writes. KeepPosition (default) — the view is never " +
                     "moved, new messages grow below and the jump-to-latest button counts them. Bottom — classic " +
                     "chat that follows the answer. AssistantMessageStart — the new answer is pinned by its top. " +
                     "FollowIfAtBottom — follows only while the reader stands at the bottom.")]
        private ChatScrollAnchor scrollAnchor = ChatScrollAnchor.KeepPosition;

        /// <summary>
        /// Scroll policy for NEW assistant messages. Comes from the inspector; a host that owns the
        /// policy in code overrides this property — then the inspector value is ignored.
        /// </summary>
        protected virtual ChatScrollAnchor ScrollAnchor => RuntimeScrollAnchor ?? scrollAnchor;

        /// <summary>Overrides the panel's configured scroll anchor until reset to null.</summary>
        public ChatScrollAnchor? RuntimeScrollAnchor { get; set; }

        /// <summary>
        /// Does this policy move the view when the ASSISTANT produces content? Pure and public so the
        /// rule is testable and states itself in one place: <see cref="ChatScrollAnchor.KeepPosition"/>
        /// never moves the view, <see cref="ChatScrollAnchor.FollowIfAtBottom"/> moves it only while
        /// the reader is standing at the bottom, the other modes always do.
        /// </summary>
        /// <param name="readerAtBottom">Where the reader stood BEFORE the content was appended.</param>
        public static bool MovesViewForAssistantContent(ChatScrollAnchor anchor, bool readerAtBottom)
        {
            return anchor switch
            {
                ChatScrollAnchor.KeepPosition => false,
                ChatScrollAnchor.FollowIfAtBottom => readerAtBottom,
                _ => true
            };
        }

        /// <summary>The "feed is at the bottom" threshold, in scroller units (content pixels).</summary>
        private const float AtBottomEpsilon = 8f;

        // WHY: where the reader stood BEFORE the insert. Afterwards the content height has already grown,
        // and the scroller alone can no longer tell "they are at the bottom" from "they moved up".
        private bool _readerFollowsBottom = true;

        /// <summary>Whether the feed stands at the bottom right now.</summary>
        protected bool IsReaderAtBottom()
        {
            Scroller vs = MessageScroll?.verticalScroller;
            if (vs == null) return true;

            return vs.highValue <= 0f || vs.value >= vs.highValue - AtBottomEpsilon;
        }

        /// <summary>
        /// Remembers the reader's position before a row is appended. Called BEFORE <c>MessageScroll.Add</c>:
        /// once the row is inserted, the answer to that question is no longer available.
        /// </summary>
        private void RememberReaderPositionBeforeAppend()
        {
            // WHY: a growing row moves the scroll limit before a queued snap can settle. Only a reader
            // scroll should release the follow policy while the limit is changing underneath it.
            _readerFollowsBottom = IsReaderAtBottom() ||
                (ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom && !ReaderHoldsTheView);
        }

        /// <summary>
        /// An assistant row is about to be appended: remember where the reader stood and count the message
        /// as unread when they are away from the bottom. Called BEFORE <c>MessageScroll.Add</c>.
        /// </summary>
        private void NoteAssistantRowAppending()
        {
            RememberReaderPositionBeforeAppend();
            // WHY: "at the bottom" is not "sees it" - under KeepPosition the feed stays put and the new row
            // lands below the edge, so only a policy that moves the view makes the message read on arrival.
            _scrollToLatest?.ObserveAssistantMessage(readerSeesIt: _readerFollowsBottom &&
                                                                   ShouldMoveViewForAssistantContent());
        }

        /// <summary>
        /// A host appended its own assistant content (a card, an interactive block) outside the panel's
        /// message paths. Counts it for the unread badge exactly like a message. Call BEFORE adding the row.
        /// </summary>
        protected void NoteAssistantContentArrived()
        {
            NoteAssistantRowAppending();
        }

        /// <summary>
        /// True while a host re-renders already-delivered history through <see cref="AddMessage"/> (for example
        /// a transcript loaded from its own backend). Such messages are not new, so they never become unread.
        /// </summary>
        protected virtual bool IsRestoringHistory => false;

        /// <summary>Unread assistant messages shown on the jump-to-latest badge (0 without a button).</summary>
        public int UnreadMessageCount => _scrollToLatest?.UnreadCount ?? 0;

        /// <summary>
        /// Shows or hides the jump-to-latest button or its badge. The default toggles
        /// <see cref="CoreAiChatScrollToLatest.VisibleClassName"/> and lets USS transitions animate it; a host
        /// with its own show/hide animation overrides this.
        /// </summary>
        protected virtual void ApplyScrollToLatestVisibility(VisualElement element, bool visible)
        {
            CoreAiChatScrollToLatest.ApplyVisibleClass(element: element, visible: visible);
        }

        /// <summary>The jump-to-latest button was pressed: back to the bottom, following again.</summary>
        protected virtual void OnScrollToLatestRequested()
        {
            FollowFeedAfterLearnerAction();
        }

        // WHY: the scroller cannot tell who moved it. Every value the panel sets itself is remembered here,
        // so a change that matches none of them is the reader's own scroll (wheel, drag, touch, a host's
        // wheel-step handler). A small ring instead of one slot: a change event can be dispatched after a
        // newer programmatic snap already replaced the previous target.
        private readonly float[] _recentProgrammaticScrollValues = { float.NaN, float.NaN, float.NaN, float.NaN };
        private int _nextProgrammaticScrollSlot;

        // WHY: ScrollToBottom settles over 500 ms (late layout passes). A reader who scrolls up inside that
        // window must not be dragged back down by the tail of the chain.
        private bool _pendingBottomSnapsCancelled;

        // WHY: the reader scrolled away from the bottom and owns the view until their next own action (a sent
        // message, the jump-to-latest button, returning to the bottom). Turn anchors and reveals do not move
        // the feed meanwhile - in any policy except Bottom, which follows by definition.
        private bool _readerReleasedAnchor;

        private bool ReaderHoldsTheView => _readerReleasedAnchor && ScrollAnchor != ChatScrollAnchor.Bottom;

        private CoreAiChatScrollToLatest _scrollToLatest;
        private Scroller _feedScroller;

        /// <summary>How far (scroller units) a reported value may drift from a value the panel set itself.</summary>
        private const float ProgrammaticScrollTolerance = 0.5f;

        /// <summary>Who moved the feed and where it ended up.</summary>
        public enum FeedScrollChange
        {
            /// <summary>The panel itself set this value (a snap) somewhere above the bottom.</summary>
            Programmatic = 0,

            /// <summary>The feed stands at the bottom, whoever moved it there.</summary>
            AtBottom = 1,

            /// <summary>The reader moved the feed away from the bottom.</summary>
            ReaderAway = 2
        }

        /// <summary>
        /// Classifies one scroller change. Pure, so the rule that keeps a reader's scroll from being
        /// undone is testable without a panel.
        /// </summary>
        public static FeedScrollChange ClassifyFeedScroll(
            float value,
            float highValue,
            IReadOnlyList<float> recentProgrammaticValues)
        {
            // WHY: at the bottom the feed follows, whoever put it there - a snap of the panel and a reader who
            // scrolled back down are the same state. Checking the ring first kept the hold of a reader who
            // returned exactly onto a bottom value the panel had set earlier (audit 7.50.0).
            if (highValue <= 0f || value >= highValue - AtBottomEpsilon) return FeedScrollChange.AtBottom;

            if (recentProgrammaticValues != null)
                foreach (float programmatic in recentProgrammaticValues)
                    if (!float.IsNaN(f: programmatic) &&
                        Mathf.Abs(f: value - programmatic) <= ProgrammaticScrollTolerance)
                        return FeedScrollChange.Programmatic;

            return FeedScrollChange.ReaderAway;
        }

        /// <summary>Sets the feed position on the panel's own behalf (see <see cref="ClassifyFeedScroll"/>).</summary>
        private void SetFeedScrollValue(Scroller scroller, float value)
        {
            float clamped = Mathf.Clamp(value: value, min: Mathf.Min(a: scroller.lowValue, b: scroller.highValue),
                max: Mathf.Max(a: scroller.lowValue, b: scroller.highValue));
            _recentProgrammaticScrollValues[_nextProgrammaticScrollSlot] = clamped;
            _nextProgrammaticScrollSlot = (_nextProgrammaticScrollSlot + 1) % _recentProgrammaticScrollValues.Length;
            scroller.value = clamped;
        }

        private void OnFeedScrollValueChanged(float value)
        {
            Scroller scroller = _feedScroller;
            if (scroller == null) return;

            switch (ClassifyFeedScroll(value: value, highValue: scroller.highValue,
                        recentProgrammaticValues: _recentProgrammaticScrollValues))
            {
                case FeedScrollChange.AtBottom:
                    _readerFollowsBottom = true;
                    _readerReleasedAnchor = false;
                    break;
                case FeedScrollChange.ReaderAway:
                    // WHY: the reader left the bottom on purpose. Every snap still queued (the settle tail of a
                    // ScrollToBottom, a turn anchor being re-applied) would undo that - drop them all. The anchor
                    // row itself is kept: dropping it sent ScrollToTurnAnchor down its "no anchor" branch, i.e.
                    // straight to the bottom (audit 7.50.0, AssistantMessageStart).
                    _readerFollowsBottom = false;
                    _pendingBottomSnapsCancelled = true;
                    _readerReleasedAnchor = true;
                    break;
            }
        }

        private void BindFeedScrollTracking()
        {
            // WHY: a host may call BindUI again without the unbind path (re-pointing Root at a new tree);
            // a second subscription would classify every scroll twice.
            if (_feedScroller != null) _feedScroller.valueChanged -= OnFeedScrollValueChanged;

            _feedScroller = MessageScroll?.verticalScroller;
            if (_feedScroller != null) _feedScroller.valueChanged += OnFeedScrollValueChanged;

            _scrollToLatest ??= new CoreAiChatScrollToLatest(
                isReaderAtBottom: IsReaderAtBottom,
                scrollToLatest: OnScrollToLatestRequested,
                applyVisibility: ApplyScrollToLatestVisibility);
            _scrollToLatest.Bind(root: Root, view: MessageScroll);
            if (MessageScroll != null && !_scrollToLatest.IsBound && ScrollAnchor == ChatScrollAnchor.KeepPosition
                && !_missingJumpToLatestReported)
            {
                // WHY: under KeepPosition an answer below the edge is announced ONLY by the jump-to-latest button;
                // a host UXML without it silently loses every sign that an answer arrived (audit 7.50.0).
                _missingJumpToLatestReported = true;
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: "[CoreAiChatPanel] ScrollAnchor is KeepPosition but the UXML has no '" +
                             CoreAiChatScrollToLatest.ButtonName + "' button: new answers below the edge will not be " +
                             "announced. Add the button (and '" + CoreAiChatScrollToLatest.BadgeName + "') or choose " +
                             "FollowIfAtBottom.");
            }
        }

        private bool _missingJumpToLatestReported;

        private void UnbindFeedScrollTracking(bool ignoreReleasedElements)
        {
            if (_feedScroller != null)
            {
                _feedScroller.valueChanged -= OnFeedScrollValueChanged;
                _feedScroller = null;
            }

            _scrollToLatest?.Unbind(ignoreReleasedElements: ignoreReleasedElements);
        }

        /// <summary>
        /// The learner acted inside the feed itself - answered an embedded card, pressed a button inside a
        /// message - and is waiting for what comes next exactly as they would after sending a message.
        /// <para>
        /// Such an action creates no user bubble, so the usual
        /// <c>AppendMessageBubble(isUser: true)</c> path does not catch it: the follow flag stayed whatever
        /// it had been while the card was being read. The card sits a whole screen above the bottom of the
        /// feed, so the reader is almost never "at the bottom" at the moment they press it, and the answer
        /// arrived outside the visible area.
        /// </para>
        /// </summary>
        public void FollowFeedAfterLearnerAction()
        {
            _turnAnchorRow = null;
            _readerFollowsBottom = true;
            _readerReleasedAnchor = false;
            ScrollToBottom();
        }

        /// <summary>Whether the view should be moved for assistant content right now.</summary>
        private bool ShouldMoveViewForAssistantContent()
        {
            return MovesViewForAssistantContent(anchor: ScrollAnchor, readerAtBottom: _readerFollowsBottom);
        }

        /// <summary>
        /// Scrolls for a row that was just appended for the assistant. In <see cref="ChatScrollAnchor.Bottom"/>
        /// this is <see cref="ScrollToBottom"/>; in <see cref="ChatScrollAnchor.KeepPosition"/> nothing
        /// moves at all. Otherwise the FIRST assistant row of the turn becomes the anchor and is pinned by
        /// its top; later rows of the same turn do not move the view — the reader must not lose their
        /// place mid-answer.
        /// </summary>
        protected void ScrollForNewAssistantRow(VisualElement row)
        {
            if (!ShouldMoveViewForAssistantContent() || ReaderHoldsTheView) return;

            if (ScrollAnchor == ChatScrollAnchor.Bottom
                || ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom)
            {
                ScrollToBottom();
                return;
            }

            if (row == null || (_turnAnchorRow != null && _turnAnchorRow.parent != null)) return;

            _turnAnchorRow = row;
            _turnAnchorMode = TurnAnchorMode.Start;
            ScheduleAnchorSettleChain(row: row, mode: TurnAnchorMode.Start);
        }

        /// <summary>
        /// Reveals a row (a card, an interactive block) with the MINIMAL scroll: nothing moves when it is
        /// already fully visible; a row taller than the viewport is pinned by its top. The row becomes the
        /// turn anchor, so later re-snaps (<see cref="ScrollToTurnAnchor"/>) keep it in view instead of
        /// jumping back to the message start. Falls back to <see cref="ScrollToBottom"/> in Bottom mode,
        /// and moves nothing in <see cref="ChatScrollAnchor.KeepPosition"/> — a card the reader has not
        /// scrolled to yet is still not a reason to take the view away from them.
        /// </summary>
        protected void ScrollToRevealRow(VisualElement row)
        {
            if (!ShouldMoveViewForAssistantContent() || ReaderHoldsTheView) return;

            if (ScrollAnchor == ChatScrollAnchor.Bottom
                || ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom
                || row == null)
            {
                ScrollToBottom();
                return;
            }

            _turnAnchorRow = row;
            _turnAnchorMode = TurnAnchorMode.Reveal;
            ScheduleAnchorSettleChain(row: row, mode: TurnAnchorMode.Reveal);
        }

        /// <summary>
        /// Re-applies the current turn anchor after the content height changed (markdown replaced a
        /// streamed label, a card was rebuilt). Bottom mode, or no anchor yet — <see cref="ScrollToBottom"/>;
        /// <see cref="ChatScrollAnchor.KeepPosition"/> — nothing moves.
        /// </summary>
        protected void ScrollToTurnAnchor()
        {
            if (!ShouldMoveViewForAssistantContent() || ReaderHoldsTheView) return;

            if (ScrollAnchor == ChatScrollAnchor.Bottom
                || ScrollAnchor == ChatScrollAnchor.FollowIfAtBottom
                || _turnAnchorRow == null
                || _turnAnchorRow.parent == null)
            {
                ScrollToBottom();
                return;
            }

            ScheduleAnchorSettleChain(row: _turnAnchorRow, mode: _turnAnchorMode);
        }

        /// <summary>
        /// Same settle chain as <see cref="ScrollToBottom"/> (immediate + next pass + 80/200/500 ms):
        /// row heights keep changing for a few layout passes after an append, so a single snap lands
        /// on a stale position.
        /// </summary>
        private void ScheduleAnchorSettleChain(VisualElement row, TurnAnchorMode mode)
        {
            if (MessageScroll == null || row == null) return;

            ScheduleOnMessageScroll(() =>
            {
                SnapScrollToAnchor(row: row, mode: mode);
                ScheduleOnMessageScroll(() => SnapScrollToAnchor(row: row, mode: mode));
                ScheduleOnMessageScroll(() => SnapScrollToAnchor(row: row, mode: mode), delayMilliseconds: 80);
                ScheduleOnMessageScroll(() => SnapScrollToAnchor(row: row, mode: mode), delayMilliseconds: 200);
                ScheduleOnMessageScroll(() => SnapScrollToAnchor(row: row, mode: mode), delayMilliseconds: 500);
            });
        }

        private void SnapScrollToAnchor(VisualElement row, TurnAnchorMode mode)
        {
            // WHY: a newer anchor (next turn, a revealed card) supersedes a chain still in flight, and a reader
            // who scrolled away cancels it.
            if (MessageScroll?.verticalScroller == null || row == null || row.parent == null ||
                !ReferenceEquals(objA: row, objB: _turnAnchorRow) || ReaderHoldsTheView)
                return;

            Scroller vs = MessageScroll.verticalScroller;
            Rect layout = row.layout;
            float viewportHeight = MessageScroll.contentViewport?.layout.height ?? 0f;
            SetFeedScrollValue(scroller: vs, value: mode == TurnAnchorMode.Reveal
                ? ResolveRevealScrollValue(rowTop: layout.yMin, rowBottom: layout.yMax, viewportHeight: viewportHeight,
                    currentValue: vs.value, lowValue: vs.lowValue,
                    highValue: vs.highValue)
                : ResolveRowStartScrollValue(rowTop: layout.yMin, lowValue: vs.lowValue, highValue: vs.highValue));
        }

        /// <summary>Scroller value that puts <paramref name="rowTop"/> (content-space) at the top of the viewport.</summary>
        public static float ResolveRowStartScrollValue(float rowTop, float lowValue, float highValue)
        {
            float min = Mathf.Min(a: lowValue, b: highValue);
            float max = Mathf.Max(a: lowValue, b: highValue);
            if (float.IsNaN(f: rowTop)) return max;

            return Mathf.Clamp(value: rowTop, min: min, max: max);
        }

        /// <summary>
        /// Minimal scroll that shows the whole row: unchanged when it already fits in view, its top when
        /// it is above the view or taller than the viewport, otherwise its bottom aligned to the bottom.
        /// </summary>
        public static float ResolveRevealScrollValue(
            float rowTop,
            float rowBottom,
            float viewportHeight,
            float currentValue,
            float lowValue,
            float highValue)
        {
            float min = Mathf.Min(a: lowValue, b: highValue);
            float max = Mathf.Max(a: lowValue, b: highValue);
            if (float.IsNaN(f: rowTop) || float.IsNaN(f: rowBottom))
                return Mathf.Clamp(value: currentValue, min: min, max: max);

            float rowHeight = rowBottom - rowTop;
            float target;
            if (viewportHeight <= 0f || rowHeight >= viewportHeight || rowTop < currentValue)
                target = rowTop;
            else if (rowBottom > currentValue + viewportHeight)
                target = rowBottom - viewportHeight;
            else
                target = currentValue;

            return Mathf.Clamp(value: target, min: min, max: max);
        }

        /// <summary>
        /// Clears chat.
        /// </summary>
        public void ClearChat()
        {
            ClearChat(clearChatHistory: true, clearLongTermMemory: false);
        }

        /// <summary>
        /// Clears chat. Every clear path - the header clear button, <see cref="ClearChat()"/> and host calls -
        /// goes through here and notifies <see cref="OnChatClearing"/> first.
        /// </summary>
        /// <param name="clearChatHistory">The clear chat history value.</param>
        /// <param name="clearLongTermMemory">The clear long term memory value.</param>
        public void ClearChat(bool clearChatHistory, bool clearLongTermMemory)
        {
            if (_isClearing) return;

            _isClearing = true;
            UpdateControlButtonsState();
            UpdateSendButtonVisualState();
            try
            {
                NotifyChatClearing(clearChatHistory: clearChatHistory, clearLongTermMemory: clearLongTermMemory);
                StopActiveGeneration();

                if (MessageScroll != null) MessageScroll.Clear();

                // WHY: the bubbles were just removed from the tree; a host must not be handed
                // detached elements to post-process.
                _turnStreamingBubbles.Clear();
                _turnAnchorRow = null;

                string roleId = ActiveRoleId;
                _roleTranscripts.Remove(key: GetTranscriptOwner());

                ActorContext actor = ResolveActorIdentityProvider().GetActorContext(roleId: roleId);
                try
                {
                    if (_chatService != null)
                        _chatService.ClearContext(roleId: roleId, clearChatHistory: clearChatHistory,
                            clearLongTermMemory: clearLongTermMemory, actorContext: actor);
                    else
                        CoreAi.ClearContext(roleId: roleId, clearChatHistory: clearChatHistory,
                            clearLongTermMemory: clearLongTermMemory, actorContext: actor);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[CoreAiChatPanel] ClearContext failed: {ex.Message}");
                }

                if (MessageScroll != null) AppendGreeting();
            }
            finally
            {
                _isClearing = false;
                UpdateControlButtonsState();
                UpdateSendButtonVisualState();
            }
        }

        /// <summary>
        /// Called once per <see cref="ClearChat(bool, bool)"/>, before the active generation is stopped and before
        /// <see cref="MessageScroll"/> is emptied - on every clear path, including the header clear button. A host
        /// that inserts its own rows into the feed (inline cards, widgets) closes their state here so nothing stays
        /// "live" without a row in the tree. The base implementation does nothing. An exception thrown here is logged
        /// and does not abort the clear.
        /// </summary>
        /// <param name="clearChatHistory">Whether the clear also wipes the role's chat history.</param>
        /// <param name="clearLongTermMemory">Whether the clear also wipes the role's long-term memory.</param>
        protected virtual void OnChatClearing(bool clearChatHistory, bool clearLongTermMemory)
        {
        }

        private void NotifyChatClearing(bool clearChatHistory, bool clearLongTermMemory)
        {
            try
            {
                OnChatClearing(clearChatHistory: clearChatHistory, clearLongTermMemory: clearLongTermMemory);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message:
                    $"[CoreAiChatPanel] OnChatClearing override failed; the chat is cleared anyway: {ex.Message}");
            }
        }

        /// <summary>
        /// Stops the active generation request and immediately restores the chat controls.
        /// The unified stop path leaves already streamed assistant text in place and does not append
        /// an extra cancellation message. A no-op once the panel is destroyed: <see cref="OnDestroy"/> already
        /// cancelled the request.
        /// </summary>
        public void StopAgent()
        {
            StopActiveGeneration();
        }

        private void StopActorWork(string roleId)
        {
            try
            {
                ActorContext actor = _activeRequestActor ??
                                     ResolveActorIdentityProvider().GetActorContext(roleId: roleId);
                if (_chatService != null)
                    _chatService.StopAgent(roleId: roleId, actorContext: actor);
                else
                    CoreAi.StopAgent(roleId: roleId, actorContext: actor);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[CoreAiChatPanel] Actor-specific stop failed: {ex.Message}");
            }
        }
    }
}
