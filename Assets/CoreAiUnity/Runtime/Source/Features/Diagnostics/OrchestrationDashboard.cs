using System.Collections.Generic;
using System.Text;
using CoreAI.Ai;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)
using UnityEngine.InputSystem;
#endif

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// On-screen diagnostics panel for CoreAI orchestration metrics.
    /// </summary>
    public sealed class OrchestrationDashboard : MonoBehaviour
    {
        [Header(header: "Metrics Source")]
        [Tooltip(tooltip: "Optional metrics source. If null, one is created on Start.")]
        private InMemoryAiOrchestrationMetrics _metrics;

        [Header(header: "Display Settings")]
        [SerializeField]
        private bool _showDashboard = true;

        [SerializeField]
        private KeyCode _toggleKey = KeyCode.F9;

        [SerializeField]
        private float _unresponsiveThresholdSeconds = 300f;

        private Rect _windowRect = new(x: 10, y: 10, width: 360, height: 280);
        private GUIStyle _headerStyle;
        private GUIStyle _valueStyle;
        private GUIStyle _alertStyle;
        private bool _stylesInitialized;

        /// <summary>Refresh cadence for the cached metrics view model (4x/second).</summary>
        private const float ViewModelRefreshIntervalSeconds = 0.25f;

        private readonly StringBuilder _scratch = new();
        private readonly List<string> _roleLines = new();
        private float _lastViewModelRefreshTime = float.NegativeInfinity;
        private string _globalMetricsText = "";
        private string _healthLastOkText = "";
        private bool _unresponsiveCached;

        /// <summary>Assigns the orchestration metrics source displayed by the dashboard.</summary>
        public void SetMetrics(InMemoryAiOrchestrationMetrics metrics)
        {
            _metrics = metrics;
        }

        private void Update()
        {
            if (IsToggleKeyPressedThisFrame()) _showDashboard = !_showDashboard;
        }

        /// <summary>
        /// Returns whether the configured dashboard toggle key was pressed during this frame.
        /// </summary>
        private bool IsToggleKeyPressedThisFrame()
        {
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
            if (!_showDashboard || _metrics == null) return;

            InitStyles();

            _windowRect = GUI.Window(id: 98765, clientRect: _windowRect, func: DrawWindow,
                text: "CoreAI - Orchestration Dashboard");
        }

        /// <summary>
        /// Rebuilds the cached view model from <see cref="_metrics"/> at most every
        /// <see cref="ViewModelRefreshIntervalSeconds"/>, so <see cref="DrawWindow"/> can reuse the same
        /// formatted strings across the several OnGUI repaints Unity issues per frame instead of
        /// re-formatting and re-allocating on each one.
        /// </summary>
        private void RefreshViewModelIfDue()
        {
            float now = Time.unscaledTime;
            if (now - _lastViewModelRefreshTime < ViewModelRefreshIntervalSeconds) return;

            _lastViewModelRefreshTime = now;

            _scratch.Clear();
            _scratch.AppendLine(
                value: $"  Completions: {_metrics.TotalCompletions} " +
                       $"(OK: {_metrics.SuccessfulCompletions}, Provider fail: {_metrics.ProviderFailures}, " +
                       $"Cancelled: {_metrics.CancelledCompletions}, Replaced: {_metrics.ReplacedCompletions}, " +
                       $"Deadline: {_metrics.DeadlineCancelledCompletions})");
            _scratch.AppendLine(value: $"  Avg Latency: {_metrics.AverageLatencyMs:F0} ms");
            _scratch.AppendLine(value: $"  Retries:     {_metrics.StructuredRetries}");
            _scratch.AppendLine(value: $"  Published:   {_metrics.CommandsPublished}");
            _globalMetricsText = _scratch.ToString();

            double secsSinceLast = _metrics.SecondsSinceLastSuccess;
            _unresponsiveCached = _metrics.IsLlmUnresponsive(thresholdSeconds: _unresponsiveThresholdSeconds);
            _healthLastOkText = $"  Last OK: {secsSinceLast:F0}s ago";

            _roleLines.Clear();
            Dictionary<string, InMemoryAiOrchestrationMetrics.RoleMetrics> roles = _metrics.GetAllRoleMetrics();
            foreach (KeyValuePair<string, InMemoryAiOrchestrationMetrics.RoleMetrics> kvp in roles)
            {
                InMemoryAiOrchestrationMetrics.RoleMetrics rm = kvp.Value;
                _roleLines.Add(
                    item: $"  {kvp.Key}: {rm.Successes}/{rm.Completions} OK, {rm.Failures} provider fail, " +
                          $"{rm.Cancellations} cancelled ({rm.Replacements} replaced, " +
                          $"{rm.DeadlineCancellations} deadline), {rm.AverageLatencyMs:F0}ms avg");
            }
        }

        private void DrawWindow(int id)
        {
            RefreshViewModelIfDue();

            GUILayout.Label(text: "Global Metrics", style: _headerStyle);
            GUILayout.Label(text: _globalMetricsText, style: _valueStyle);

            GUILayout.Label(text: "Health", style: _headerStyle);
            GUILayout.Label(text: _healthLastOkText, style: _unresponsiveCached ? _alertStyle : _valueStyle);

            if (_unresponsiveCached) GUILayout.Label(text: "  ! LLM UNRESPONSIVE", style: _alertStyle);

            if (_roleLines.Count > 0)
            {
                GUILayout.Label(text: "Per-Role", style: _headerStyle);
                for (int i = 0; i < _roleLines.Count; i++)
                    GUILayout.Label(text: _roleLines[index: i], style: _valueStyle);
            }

            GUILayout.Label(text: ToggleHintText, style: _valueStyle);
            GUI.DragWindow();
        }

        private string _toggleHintText;
        private KeyCode _toggleHintKey;

        /// <summary>
        /// Footer line of the window, rebuilt only when the hotkey changes.
        /// <para>
        /// WHY: the interpolation ran on every OnGUI repaint - several per frame while the dashboard is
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
    }
}
