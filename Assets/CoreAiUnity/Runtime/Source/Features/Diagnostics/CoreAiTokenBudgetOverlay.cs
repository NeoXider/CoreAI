using CoreAI.Ai;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)
using UnityEngine.InputSystem;
#endif

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// IMGUI overlay with runtime token-budget diagnostics: last-request and session token counts,
    /// estimated session cost (when prices are configured on <see cref="CoreAISettingsAsset"/>),
    /// and a rolling-window request-load indicator against the chat-service rate limiter.
    /// Toggle via the inspector flag or the hotkey (default F10, <see cref="KeyCode.None"/> disables it).
    /// Works in Editor Play Mode and players; outside Play Mode it renders a "no service" panel.
    /// For a game-styled UI on your own Canvas, use <see cref="CoreAiTokenBudgetUiView"/> instead.
    /// </summary>
    [ExecuteAlways]
    public sealed class CoreAiTokenBudgetOverlay : MonoBehaviour
    {
        [Header(header: "Display Settings")]
        [Tooltip(tooltip: "Show or hide the overlay window.")]
        [SerializeField]
        private bool _showOverlay = true;

        [Tooltip(tooltip: "Hotkey that toggles the overlay at runtime. Set to None to disable the hotkey.")]
        [SerializeField]
        private KeyCode _toggleKey = KeyCode.F10;

        [Tooltip(tooltip: "Rolling window length in seconds for the request-load indicator.")]
        [SerializeField]
        [Min(min: 1f)]
        private float _rollingWindowSeconds = 60f;

        private TokenBudgetRuntimeSource _source;

        private Rect _windowRect = new(x: 10, y: 300, width: 380, height: 260);
        private GUIStyle _headerStyle;
        private GUIStyle _valueStyle;
        private GUIStyle _alertStyle;
        private bool _stylesInitialized;

        /// <summary>Refresh cadence for the cached diagnostics view model (4x/second).</summary>
        private const float ViewModelRefreshIntervalSeconds = 0.25f;

        private float _lastViewModelRefreshTime = float.NegativeInfinity;
        private string _tokensText = "";
        private string _costText = "";
        private string _loadText = "";
        private bool _nearLimitCached;

        /// <summary>Aggregator behind the overlay; exposed for host code and tests.</summary>
        public TokenBudgetCalculator Calculator => GetOrCreateSource().Calculator;

        /// <summary>Show or hide the overlay window from code.</summary>
        public bool ShowOverlay
        {
            get => _showOverlay;
            set => _showOverlay = value;
        }

        /// <summary>Toggle hotkey; <see cref="KeyCode.None"/> disables it.</summary>
        public KeyCode ToggleKey
        {
            get => _toggleKey;
            set => _toggleKey = value;
        }

        private void Awake()
        {
            GetOrCreateSource();
        }

        private void OnDestroy()
        {
            _source?.Dispose();
            _source = null;
        }

        private TokenBudgetRuntimeSource GetOrCreateSource()
        {
            return _source ??= new TokenBudgetRuntimeSource(windowSeconds: _rollingWindowSeconds);
        }

        private void Update()
        {
            if (!Application.isPlaying) return;

            if (IsToggleKeyPressedThisFrame()) _showOverlay = !_showOverlay;

            GetOrCreateSource().TickResolve();
        }

        private bool IsToggleKeyPressedThisFrame()
        {
            if (_toggleKey == KeyCode.None) return false;
#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(key: _toggleKey)) return true;
#endif
#if ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)
            Keyboard kb = Keyboard.current;
            if (kb != null)
            {
                Key key = ToInputSystemKey(keyCode: _toggleKey);
                if (key != Key.None && kb[key: key].wasPressedThisFrame) return true;
            }
#endif
            return false;
        }

#if ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)
        /// <summary>
        /// Maps a legacy <see cref="KeyCode"/> value to the Input System key enum.
        /// </summary>
        private static Key ToInputSystemKey(KeyCode keyCode)
        {
            switch (keyCode)
            {
                case KeyCode.F1: return Key.F1;
                case KeyCode.F2: return Key.F2;
                case KeyCode.F3: return Key.F3;
                case KeyCode.F4: return Key.F4;
                case KeyCode.F5: return Key.F5;
                case KeyCode.F6: return Key.F6;
                case KeyCode.F7: return Key.F7;
                case KeyCode.F8: return Key.F8;
                case KeyCode.F9: return Key.F9;
                case KeyCode.F10: return Key.F10;
                case KeyCode.F11: return Key.F11;
                case KeyCode.F12: return Key.F12;
                case KeyCode.BackQuote: return Key.Backquote;
                case KeyCode.Tab: return Key.Tab;
                case KeyCode.Escape: return Key.Escape;
                case KeyCode.Return: return Key.Enter;
                case KeyCode.Space: return Key.Space;
                default: return Key.None;
            }
        }
#endif

        private void InitStyles()
        {
            if (_stylesInitialized) return;

            _headerStyle = new GUIStyle(other: GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                fontSize = 14,
                normal = { textColor = new Color(r: 0.3f, g: 0.8f, b: 1f) }
            };
            _valueStyle = new GUIStyle(other: GUI.skin.label)
            {
                fontSize = 12,
                normal = { textColor = Color.white }
            };
            _alertStyle = new GUIStyle(other: GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                fontSize = 12,
                normal = { textColor = new Color(r: 1f, g: 0.3f, b: 0.3f) }
            };

            _stylesInitialized = true;
        }

        private void OnGUI()
        {
            if (!_showOverlay) return;

            InitStyles();

            _windowRect = GUI.Window(id: 98766, clientRect: _windowRect, func: DrawWindow,
                text: "CoreAI - Token Budget");
        }

        private void DrawWindow(int id)
        {
            if (GUI.Button(position: new Rect(x: _windowRect.width - 58f, y: 2f, width: 52f, height: 18f),
                    text: "Hide")) _showOverlay = false;

            TokenBudgetRuntimeSource source = GetOrCreateSource();

            if (!Application.isPlaying || !source.IsResolved)
            {
                GUILayout.Label(text: "no service", style: _alertStyle);
                GUILayout.Label(
                    text: Application.isPlaying
                        ? "  Waiting for CoreAILifetimeScope..."
                        : "  Enter Play Mode with a CoreAILifetimeScope in the scene.",
                    style: _valueStyle);
                GUI.DragWindow(position: new Rect(x: 0, y: 0, width: _windowRect.width, height: 22f));
                return;
            }

            RefreshViewModelIfDue(source: source);

            GUILayout.Label(text: "Tokens", style: _headerStyle);
            GUILayout.Label(text: _tokensText, style: _valueStyle);

            GUILayout.Label(text: "Cost", style: _headerStyle);
            GUILayout.Label(text: _costText, style: _valueStyle);

            GUILayout.Label(text: "Request Load", style: _headerStyle);
            GUILayout.Label(text: _loadText, style: _nearLimitCached ? _alertStyle : _valueStyle);

            GUILayout.Label(text: ToggleHintText, style: _valueStyle);
            GUI.DragWindow(position: new Rect(x: 0, y: 0, width: _windowRect.width, height: 22f));
        }

        private string _toggleHintText;
        private KeyCode _toggleHintKey;

        /// <summary>
        /// Footer line of the window, rebuilt only when the hotkey changes.
        /// <para>
        /// WHY: the interpolation ran on every OnGUI repaint - several per frame while the overlay is
        /// shown - boxing the <see cref="KeyCode"/> and formatting a new string each time for a line
        /// that changes only when the hotkey does. Internal so a test can pin the reuse.
        /// </para>
        /// </summary>
        internal string ToggleHintText
        {
            get
            {
                if (_toggleHintText == null || _toggleHintKey != _toggleKey)
                {
                    _toggleHintKey = _toggleKey;
                    _toggleHintText = $"\n[{_toggleKey}] toggle  |  drag to move";
                }

                return _toggleHintText;
            }
        }

        /// <summary>
        /// Rebuilds the cached text fields from <paramref name="source"/> at most every
        /// <see cref="ViewModelRefreshIntervalSeconds"/>, so <see cref="DrawWindow"/> can reuse the same
        /// formatted strings across the several OnGUI repaints Unity issues per frame instead of
        /// re-formatting and re-allocating on each one.
        /// </summary>
        private void RefreshViewModelIfDue(TokenBudgetRuntimeSource source)
        {
            float now = Time.unscaledTime;
            if (now - _lastViewModelRefreshTime < ViewModelRefreshIntervalSeconds) return;

            _lastViewModelRefreshTime = now;

            TokenBudgetCalculator calc = source.Calculator;
            double nowSeconds = source.NowSeconds;

            _tokensText = Indent(text: TokenBudgetTextFormatter.FormatTokens(calc: calc));

            double inPrice = source.Settings?.InputTokenPricePer1KUsd ?? 0f;
            double outPrice = source.Settings?.OutputTokenPricePer1KUsd ?? 0f;
            _costText = Indent(text: TokenBudgetTextFormatter.FormatCost(calc: calc, inputPricePer1K: inPrice,
                outputPricePer1K: outPrice));

            RateLimiterMetrics rate = source.ChatService?.GetRateLimiterMetrics() ?? default;
            string loadText = TokenBudgetTextFormatter.FormatLoad(calc: calc, rate: rate, nowSeconds: nowSeconds,
                nearLimit: out bool nearLimit);
            _loadText = Indent(text: loadText);
            _nearLimitCached = nearLimit;
        }

        /// <summary>Prefixes every line with two spaces to match the section headers.</summary>
        private static string Indent(string text)
        {
            return string.IsNullOrEmpty(value: text) ? text : "  " + text.Replace(oldValue: "\n", newValue: "\n  ");
        }
    }
}
