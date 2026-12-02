using UnityEngine;

namespace CoreAI.Chat
{
    /// <summary>
    /// ScriptableObject configuration for the CoreAI chat UI and runtime behavior.
    /// </summary>
    [CreateAssetMenu(fileName = "CoreAiChatConfig", menuName = "CoreAI/Chat Config")]
    public class CoreAiChatConfig : ScriptableObject, ICoreAiChatOptions, ICoreAiChatTextOptions
    {
        [Header(header: "Agent")]
        [Tooltip(tooltip: "Agent role id used for prompt routing and chat history.")]
        [SerializeField]
        private string _roleId = Ai.BuiltInAgentRoleIds.SmartChat;

        [Tooltip(
            tooltip:
            "Show an agent/role dropdown in the chat header so the user can switch the responding agent at runtime.")]
        [SerializeField]
        private bool _allowAgentSwitching;

        [Header(header: "UI - Header")]
        [SerializeField]
        private string _headerTitle = "AI Chat";

        [Header(header: "UI - Welcome")]
        [SerializeField]
        private string _welcomeMessage = "How can I help?";

        [Header(header: "UI - Text Overrides")]
        [SerializeField]
        private string _sendButtonText = CoreAiChatOptions.DefaultSendButtonText;

        [SerializeField]
        private string _stopButtonText = CoreAiChatOptions.DefaultStopButtonText;

        [SerializeField]
        private string _sendButtonTooltip = CoreAiChatOptions.DefaultSendButtonTooltip;

        [SerializeField]
        private string _stopButtonTooltip = CoreAiChatOptions.DefaultStopButtonTooltip;

        [SerializeField]
        private string _clearButtonText = CoreAiChatOptions.DefaultClearButtonText;

        [SerializeField]
        private string _clearButtonTooltip = CoreAiChatOptions.DefaultClearButtonTooltip;

        [SerializeField]
        private string _collapseButtonText = CoreAiChatOptions.DefaultCollapseButtonText;

        [SerializeField]
        private string _collapseButtonTooltip = CoreAiChatOptions.DefaultCollapseButtonTooltip;

        [SerializeField]
        private string _collapseButtonWithEscTooltip =
            CoreAiChatOptions.DefaultCollapseButtonWithEscTooltip;

        [SerializeField]
        private string _openChatTooltip = CoreAiChatOptions.DefaultOpenChatTooltip;

        [Tooltip(tooltip: "Use {hotkey} for the resolved open-chat key.")]
        [SerializeField]
        private string _openChatWithHotkeyTooltipFormat = CoreAiChatOptions.DefaultOpenChatWithHotkeyTooltipFormat;

        [SerializeField]
        private string _fabFallbackText = CoreAiChatOptions.DefaultFabFallbackText;

        [Tooltip(tooltip: "Load persisted chat history when the panel starts.")]
        [SerializeField]
        private bool _loadPersistedChatOnStartup = true;

        [Tooltip(
            tooltip:
            "Maximum number of persisted messages restored into the UI. Zero restores all available messages.")]
        [SerializeField]
        private int _maxPersistedMessagesForUi = 50;

        [Header(header: "UI - Icons")]
        [Tooltip(tooltip: "Optional AI avatar icon.")]
        [SerializeField]
        private Sprite _aiAvatarIcon;

        [Tooltip(tooltip: "Optional user avatar icon.")]
        [SerializeField]
        private Sprite _userAvatarIcon;

        [Header(header: "UI - Streaming")]
        [Tooltip(
            tooltip: "Display AI responses while they are generated. When false, the UI waits for the full response.")]
        [SerializeField]
        private bool _enableStreaming = true;

        [Tooltip(
            tooltip:
            "Allow the chat send button and Esc key to stop an active AI generation. When false, the send button stays disabled until the response finishes.")]
        [SerializeField]
        private bool _enableStopGeneration = true;

        [Tooltip(tooltip: "Show tool-call progress entries in chat when available.")]
        [SerializeField]
        private bool _showToolCallsInChat = false;

        [Tooltip(
            tooltip:
            "Show the clear button in the chat header. ClearChat remains available from code when this is disabled.")]
        [SerializeField]
        private bool _showClearButton = true;

        [Header(header: "UI - Typing Indicator")]
        [SerializeField]
        private string _typingIndicatorText = "";

        [Tooltip(
            tooltip:
            "Hint shown while a streaming response is waiting for tool progress. Empty value uses the panel default.")]
        [SerializeField]
        private string _streamingToolProgressHint = "Processing...";

        [Tooltip(
            tooltip:
            "Format shown when a request runs longer than the configured delay. Use {elapsed} for whole seconds; empty disables the hint.")]
        [SerializeField]
        private string _longRequestHintFormat = "Response is still being generated... ~{elapsed}s";

        [Header(header: "UI - Layout")]
        [CoreAiChatLayoutOption]
        [Tooltip(tooltip: "Stretch the chat panel close to fullscreen instead of using the floating window size.")]
        [SerializeField]
        private bool _useFullscreenChat;

        [Tooltip(tooltip: "Floating chat window width in pixels when fullscreen is disabled.")]
        [SerializeField]
        private int _chatWidth = 650;

        [Tooltip(tooltip: "Floating chat window height in pixels when fullscreen is disabled.")]
        [SerializeField]
        private int _chatHeight = 910;

        [Header(header: "Input")]
        [Tooltip(
            tooltip:
            "When true, Shift+Enter sends the message. When false, Enter sends and Shift+Enter inserts a newline.")]
        [SerializeField]
        private bool _sendOnShiftEnter = false;

        [Tooltip(tooltip: "Maximum length of a message the user types. Longer input is cut, logged as a warning and " +
                          "reported through CoreAiChatPanel.OnMessageTruncated. Host-submitted messages " +
                          "(SubmitMessageFromExternal*) are never cut. Zero disables the limit.")]
        [SerializeField]
        private int _maxMessageLength = 2000;

        [Header(header: "Hotkeys")]
        [Tooltip(tooltip: "Allow opening the collapsed chat from the keyboard.")]
        [SerializeField]
        private bool _enableOpenChatKeyboardShortcut = true;

        [Tooltip(tooltip: "Hotkey used to open the collapsed chat. Ctrl, Cmd, and Alt are not used.")]
        [SerializeField]
        private KeyCode _openChatHotkey = KeyCode.C;

        [Tooltip(tooltip: "When the chat is open, Esc stops generation or collapses the panel.")]
        [SerializeField]
        private bool _enableEscapeChatShortcuts = true;

        [Tooltip(
            tooltip: "Only handle the open hotkey and Esc while the mouse cursor is visible and unlocked. Keeps " +
                     "first-person / locked-cursor gameplay in control of WASD and other keys instead of the chat " +
                     "stealing keyboard focus. Disable to let chat hotkeys work regardless of cursor state.")]
        [SerializeField]
        private bool _chatRequiresVisibleCursor = true;

        [Header(header: "Tools")]
        [Tooltip(
            tooltip:
            "Give every chat agent the runtime camera tool (camera_capture / camera_look / camera_list) so a " +
            "vision-capable model can see and refine its own work. Text-only models never call it. Silently " +
            "skipped when the agent-vision service is unavailable (no world executor to render).")]
        [SerializeField]
        private bool _enableCameraTool = true;

        [Header(header: "Errors")]
        [SerializeField]
        private string _errorMessagePrefix = "Error: ";

        [SerializeField]
        private string _timeoutMessage = "Timeout.";

        [SerializeField]
        private string _noResponseMessage = "Could not get a response. Try again.";

        // === Public API ===

        public string RoleId => _roleId;
        public bool AllowAgentSwitching => _allowAgentSwitching;
        public string HeaderTitle => _headerTitle;
        public string WelcomeMessage => _welcomeMessage;
        public string SendButtonText => _sendButtonText;
        public string StopButtonText => _stopButtonText;
        public string SendButtonTooltip => _sendButtonTooltip;
        public string StopButtonTooltip => _stopButtonTooltip;
        public string ClearButtonText => _clearButtonText;
        public string ClearButtonTooltip => _clearButtonTooltip;
        public string CollapseButtonText => _collapseButtonText;
        public string CollapseButtonTooltip => _collapseButtonTooltip;
        public string CollapseButtonWithEscTooltip => _collapseButtonWithEscTooltip;
        public string OpenChatTooltip => _openChatTooltip;
        public string OpenChatWithHotkeyTooltipFormat => _openChatWithHotkeyTooltipFormat;
        public string FabFallbackText => _fabFallbackText;
        public bool LoadPersistedChatOnStartup => _loadPersistedChatOnStartup;
        public int MaxPersistedMessagesForUi => _maxPersistedMessagesForUi < 0 ? 0 : _maxPersistedMessagesForUi;
        public Sprite AiAvatarIcon => _aiAvatarIcon;
        public Sprite UserAvatarIcon => _userAvatarIcon;
        public bool EnableStreaming => _enableStreaming;
        public bool EnableStopGeneration => _enableStopGeneration;
        public bool ShowToolCallsInChat => _showToolCallsInChat;
        public bool ShowClearButton => _showClearButton;
        public string TypingIndicatorText => _typingIndicatorText;
        public string StreamingToolProgressHint => _streamingToolProgressHint ?? string.Empty;
        public string LongRequestHintFormat => _longRequestHintFormat ?? string.Empty;
        public bool UseFullscreenChat => _useFullscreenChat;
        public int ChatWidth => _chatWidth;
        public int ChatHeight => _chatHeight;
        public bool SendOnShiftEnter => _sendOnShiftEnter;
        public int MaxMessageLength => _maxMessageLength;
        public bool EnableOpenChatKeyboardShortcut => _enableOpenChatKeyboardShortcut;
        public KeyCode OpenChatHotkey => _openChatHotkey;
        public bool EnableEscapeChatShortcuts => _enableEscapeChatShortcuts;
        public bool ChatRequiresVisibleCursor => _chatRequiresVisibleCursor;
        public bool EnableCameraTool => _enableCameraTool;
        public string ErrorMessagePrefix => _errorMessagePrefix;
        public string TimeoutMessage => _timeoutMessage;
        public string NoResponseMessage => _noResponseMessage;

        public CoreAiChatOptions ToOptions()
        {
            return CoreAiChatOptions.From(source: this);
        }

        public void ApplyOptions(ICoreAiChatOptions options)
        {
            if (options == null) return;

            _roleId = options.RoleId;
            _allowAgentSwitching = options.AllowAgentSwitching;
            _headerTitle = options.HeaderTitle;
            _welcomeMessage = options.WelcomeMessage;

            ICoreAiChatTextOptions textOptions = options as ICoreAiChatTextOptions;
            _sendButtonText = textOptions?.SendButtonText ?? CoreAiChatOptions.DefaultSendButtonText;
            _stopButtonText = textOptions?.StopButtonText ?? CoreAiChatOptions.DefaultStopButtonText;
            _sendButtonTooltip = textOptions?.SendButtonTooltip ?? CoreAiChatOptions.DefaultSendButtonTooltip;
            _stopButtonTooltip = textOptions?.StopButtonTooltip ?? CoreAiChatOptions.DefaultStopButtonTooltip;
            _clearButtonText = textOptions?.ClearButtonText ?? CoreAiChatOptions.DefaultClearButtonText;
            _clearButtonTooltip = textOptions?.ClearButtonTooltip ?? CoreAiChatOptions.DefaultClearButtonTooltip;
            _collapseButtonText = textOptions?.CollapseButtonText ?? CoreAiChatOptions.DefaultCollapseButtonText;
            _collapseButtonTooltip =
                textOptions?.CollapseButtonTooltip ?? CoreAiChatOptions.DefaultCollapseButtonTooltip;
            _collapseButtonWithEscTooltip =
                textOptions?.CollapseButtonWithEscTooltip ?? CoreAiChatOptions.DefaultCollapseButtonWithEscTooltip;
            _openChatTooltip = textOptions?.OpenChatTooltip ?? CoreAiChatOptions.DefaultOpenChatTooltip;
            _openChatWithHotkeyTooltipFormat =
                textOptions?.OpenChatWithHotkeyTooltipFormat ??
                CoreAiChatOptions.DefaultOpenChatWithHotkeyTooltipFormat;
            _fabFallbackText = textOptions?.FabFallbackText ?? CoreAiChatOptions.DefaultFabFallbackText;
            _loadPersistedChatOnStartup = options.LoadPersistedChatOnStartup;
            _maxPersistedMessagesForUi = options.MaxPersistedMessagesForUi;
            _enableStreaming = options.EnableStreaming;
            _enableStopGeneration = options.EnableStopGeneration;
            _showToolCallsInChat = options.ShowToolCallsInChat;
            _showClearButton = options.ShowClearButton;
            _typingIndicatorText = options.TypingIndicatorText;
            _streamingToolProgressHint = options.StreamingToolProgressHint;
            _longRequestHintFormat = options.LongRequestHintFormat;
            _useFullscreenChat = options.UseFullscreenChat;
            _chatWidth = options.ChatWidth;
            _chatHeight = options.ChatHeight;
            _sendOnShiftEnter = options.SendOnShiftEnter;
            _maxMessageLength = options.MaxMessageLength;
            _enableOpenChatKeyboardShortcut = options.EnableOpenChatKeyboardShortcut;
            _enableEscapeChatShortcuts = options.EnableEscapeChatShortcuts;
            _chatRequiresVisibleCursor = options.ChatRequiresVisibleCursor;
            _enableCameraTool = options.EnableCameraTool;
            _errorMessagePrefix = options.ErrorMessagePrefix;
            _timeoutMessage = options.TimeoutMessage;
            _noResponseMessage = options.NoResponseMessage;
        }
    }
}
