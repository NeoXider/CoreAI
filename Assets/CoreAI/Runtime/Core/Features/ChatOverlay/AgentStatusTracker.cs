using System;
using System.Collections.Generic;

namespace CoreAI.ChatOverlay
{
    /// <summary>What the agent is doing, as the status line shows it.</summary>
    public enum AgentStatusKind
    {
        /// <summary>No turn is running; the status line is hidden.</summary>
        Idle = 0,

        /// <summary>The model works and no tool runs.</summary>
        Thinking = 1,

        /// <summary>The answer streams into the feed.</summary>
        Answering = 2,

        /// <summary>A tool runs.</summary>
        RunningTool = 3,

        /// <summary>A tool or request failed and the agent is about to try again.</summary>
        Retrying = 4,

        /// <summary>The model writes a tool call: its arguments stream and nothing shows yet.</summary>
        ComposingTool = 5
    }

    /// <summary>
    /// Engine-free state of the agent HUD: one status per turn, fed by tool-call events and stream progress,
    /// cleared when the turn ends (done, error or cancel). <see cref="Version"/> changes on every transition so a
    /// view re-renders only when something changed.
    /// </summary>
    public sealed class AgentStatusTracker
    {
        private readonly ChatOverlayOptions _options;
        private readonly List<string> _runningTools = new();
        private readonly Dictionary<string, int> _failures = new(comparer: StringComparer.OrdinalIgnoreCase);
        private string _subject = "";
        private long _streamedCharacters;
        private int _composingCharacters;
        private string _shownOutputTokens = "";

        /// <summary>Creates a tracker that formats with <paramref name="options"/>.</summary>
        public AgentStatusTracker(ChatOverlayOptions options = null)
        {
            _options = options ?? new ChatOverlayOptions();
        }

        /// <summary>Current activity.</summary>
        public AgentStatusKind Kind { get; private set; }

        /// <summary>Tool the status is about (running, retrying or being written); empty otherwise.</summary>
        public string ToolName => Kind == AgentStatusKind.RunningTool || Kind == AgentStatusKind.Retrying ||
                                  Kind == AgentStatusKind.ComposingTool
            ? _subject
            : "";

        /// <summary>
        /// Argument characters of the tool call being written, as last reported; 0 in every other state.
        /// </summary>
        public int ComposingCharacters => Kind == AgentStatusKind.ComposingTool ? _composingCharacters : 0;

        /// <summary>
        /// Output tokens of the running turn so far: an estimate from the characters that arrived (answer,
        /// reasoning and tool-call arguments), 0 before any did. Kept after the turn ends until the next begins.
        /// </summary>
        public int OutputTokens { get; private set; }

        /// <summary>Repeated attempt number of <see cref="ToolName"/>; 0 for the first attempt.</summary>
        public int RetryAttempt { get; private set; }

        /// <summary>True while a turn runs.</summary>
        public bool IsActive => Kind != AgentStatusKind.Idle;

        /// <summary>Chat clock time the running turn began.</summary>
        public double TurnStartedAt { get; private set; }

        /// <summary>Increases on every change of the status.</summary>
        public int Version { get; private set; }

        /// <summary>
        /// Optional text another component sets for the running turn (orchestrator mode writes the plan line,
        /// "builder: walls 2/5"). While set it replaces the thinking and running-tool texts; answering and
        /// retrying keep their own. Cleared when a turn begins or ends.
        /// </summary>
        public string Detail { get; private set; } = "";

        /// <summary>
        /// Optional text shown while NO turn runs: work that goes on in the background of the conversation
        /// (sub-agents still working after the chat agent answered). Empty hides the status line when idle.
        /// It is not touched by a turn beginning or ending; whoever set it clears it.
        /// </summary>
        public string BackgroundDetail { get; private set; } = "";

        /// <summary>Sets <see cref="BackgroundDetail"/>; empty clears it.</summary>
        public void SetBackgroundDetail(string detail)
        {
            string trimmed = detail?.Trim() ?? "";
            if (string.Equals(a: trimmed, b: BackgroundDetail, comparisonType: StringComparison.Ordinal)) return;

            BackgroundDetail = trimmed;
            Version++;
        }

        /// <summary>Sets <see cref="Detail"/> while a turn runs; empty clears it.</summary>
        public void SetDetail(string detail)
        {
            string trimmed = IsActive ? detail?.Trim() ?? "" : "";
            if (string.Equals(a: trimmed, b: Detail, comparisonType: StringComparison.Ordinal)) return;

            Detail = trimmed;
            Version++;
        }

        /// <summary>Starts a turn: the status becomes "thinking" and the elapsed time counts from <paramref name="now"/>.</summary>
        public void BeginTurn(double now)
        {
            _runningTools.Clear();
            _failures.Clear();
            TurnStartedAt = now;
            Kind = AgentStatusKind.Thinking;
            _subject = "";
            RetryAttempt = 0;
            Detail = "";
            _streamedCharacters = 0;
            _composingCharacters = 0;
            _shownOutputTokens = "";
            OutputTokens = 0;
            Version++;
        }

        /// <summary>
        /// The model is writing a call of <paramref name="toolName"/>; <paramref name="characters"/> is the
        /// size of the arguments so far in the current model response (it starts again with the next response).
        /// </summary>
        public void ToolComposing(string toolName, int characters)
        {
            if (!IsActive) return;

            int size = Math.Max(val1: 0, val2: characters);
            if (size < _composingCharacters)
                // WHY: a smaller size means the next response began; what the previous one wrote stays counted.
                _streamedCharacters += _composingCharacters;

            _composingCharacters = size;
            RefreshOutputTokens();
            if (_runningTools.Count == 0 && Kind != AgentStatusKind.Retrying)
                Set(kind: AgentStatusKind.ComposingTool, subject: Normalize(toolName: toolName), attempt: 0);
        }

        /// <summary>
        /// Counts <paramref name="characters"/> of answer or reasoning text that arrived in the running turn
        /// towards <see cref="OutputTokens"/>.
        /// </summary>
        public void AddStreamedCharacters(int characters)
        {
            if (!IsActive || characters <= 0) return;

            _streamedCharacters += characters;
            RefreshOutputTokens();
        }

        /// <summary>The model works without visible output (reasoning, a progress hint).</summary>
        public void MarkThinking()
        {
            if (IsActive && _runningTools.Count == 0 && Kind != AgentStatusKind.Retrying)
                Set(kind: AgentStatusKind.Thinking, subject: "", attempt: 0);
        }

        /// <summary>Visible answer text arrived.</summary>
        public void MarkAnswering()
        {
            if (IsActive && _runningTools.Count == 0) Set(kind: AgentStatusKind.Answering, subject: "", attempt: 0);
        }

        /// <summary>A tool of this turn started.</summary>
        public void ToolStarted(string toolName)
        {
            if (!IsActive) return;

            string tool = Normalize(toolName: toolName);
            _runningTools.Add(item: tool);
            _failures.TryGetValue(key: tool, value: out int failures);
            Set(kind: AgentStatusKind.RunningTool, subject: tool, attempt: failures);
        }

        /// <summary>A tool of this turn finished successfully.</summary>
        public void ToolCompleted(string toolName)
        {
            if (!IsActive) return;

            string tool = Normalize(toolName: toolName);
            RemoveRunning(tool: tool);
            _failures.Remove(key: tool);
            ShowRemainingOrThinking();
        }

        /// <summary>A tool of this turn failed; the status says the agent will try again.</summary>
        public void ToolFailed(string toolName)
        {
            if (!IsActive) return;

            string tool = Normalize(toolName: toolName);
            RemoveRunning(tool: tool);
            _failures.TryGetValue(key: tool, value: out int failures);
            failures++;
            _failures[key: tool] = failures;
            if (_runningTools.Count > 0)
            {
                ShowRemainingOrThinking();
                return;
            }

            Set(kind: AgentStatusKind.Retrying, subject: tool, attempt: failures);
        }

        /// <summary>
        /// A retry reported by something other than a tool event (a request retry, a host hook):
        /// <paramref name="subject"/> is shown with the retrying format.
        /// </summary>
        public void ReportRetry(string subject, int attempt)
        {
            if (IsActive)
                Set(kind: AgentStatusKind.Retrying, subject: Normalize(toolName: subject),
                    attempt: Math.Max(val1: 1, val2: attempt));
        }

        /// <summary>Ends the turn (done, error or cancel); the status line clears.</summary>
        public void EndTurn()
        {
            _runningTools.Clear();
            _failures.Clear();
            Detail = "";
            Set(kind: AgentStatusKind.Idle, subject: "", attempt: 0);
        }

        /// <summary>Whole seconds since the turn began; -1 when idle.</summary>
        public int ElapsedSeconds(double now)
        {
            return IsActive ? (int)Math.Max(val1: 0d, val2: Math.Floor(d: now - TurnStartedAt)) : -1;
        }

        /// <summary>
        /// The status line text at <paramref name="now"/>; when idle, <see cref="BackgroundDetail"/> (empty
        /// unless background work was reported).
        /// </summary>
        public string Format(double now)
        {
            if (!IsActive) return BackgroundDetail;

            string status;
            switch (Kind)
            {
                case AgentStatusKind.RunningTool when Detail.Length > 0:
                case AgentStatusKind.ComposingTool when Detail.Length > 0:
                case AgentStatusKind.Thinking when Detail.Length > 0:
                    status = Detail;
                    break;
                case AgentStatusKind.ComposingTool:
                    status = ComposingToolText(tool: _subject);
                    break;
                case AgentStatusKind.RunningTool:
                    status = RunningToolText(tool: _subject);
                    if (RetryAttempt > 0)
                        status = (_options.RetryAttemptFormat ?? "{status}")
                            .Replace(oldValue: "{status}", newValue: status)
                            .Replace(oldValue: "{attempt}", newValue: RetryAttempt.ToString());

                    break;
                case AgentStatusKind.Retrying:
                    status = (_options.RetryingToolFormat ?? "").Replace(oldValue: "{tool}", newValue: _subject);
                    break;
                case AgentStatusKind.Answering:
                    status = _options.AnsweringText ?? "";
                    break;
                default:
                    status = _options.ThinkingText ?? "";
                    break;
            }

            double elapsed = now - TurnStartedAt;
            if (elapsed < _options.ShowElapsedAfterSeconds || string.IsNullOrEmpty(value: _options.ElapsedFormat))
                return status;

            string timed = _options.ElapsedFormat
                .Replace(oldValue: "{status}", newValue: status)
                .Replace(oldValue: "{elapsed}", newValue: ElapsedSeconds(now: now).ToString());
            if (OutputTokens <= 0 || string.IsNullOrEmpty(value: _options.OutputTokensFormat)) return timed;

            return _options.OutputTokensFormat
                .Replace(oldValue: "{status}", newValue: timed)
                .Replace(oldValue: "{tokens}", newValue: FormatTokens(tokens: OutputTokens));
        }

        /// <summary>
        /// A token count as the status shows it: to the nearest ten below a thousand ("350"), in thousands with
        /// one decimal above ("1.2k"). The count is an estimate, so more digits would only flicker.
        /// </summary>
        public static string FormatTokens(int tokens)
        {
            if (tokens <= 0) return "0";

            if (tokens < 1000)
            {
                int rounded = Math.Max(val1: 10,
                    val2: (int)Math.Round(value: tokens / 10d, mode: MidpointRounding.AwayFromZero) * 10);
                if (rounded < 1000)
                    return rounded.ToString(provider: System.Globalization.CultureInfo.InvariantCulture);
            }

            return (tokens / 1000d).ToString(format: "0.0",
                provider: System.Globalization.CultureInfo.InvariantCulture) + "k";
        }

        private void RefreshOutputTokens()
        {
            double perToken = _options.CharactersPerOutputToken > 0d ? _options.CharactersPerOutputToken : 4d;
            OutputTokens = (int)Math.Min(val1: int.MaxValue,
                val2: Math.Ceiling(a: (_streamedCharacters + _composingCharacters) / perToken));
            // WHY the shown text decides: the count moves with every chunk, and a version per chunk would make
            // every listener redraw for a number that reads the same.
            string shown = FormatTokens(tokens: OutputTokens);
            if (!string.Equals(a: shown, b: _shownOutputTokens, comparisonType: StringComparison.Ordinal))
            {
                _shownOutputTokens = shown;
                Version++;
            }
        }

        private string ComposingToolText(string tool)
        {
            IDictionary<string, string> custom = _options.ComposingToolTexts;
            if (custom != null && custom.TryGetValue(key: tool, value: out string text) &&
                !string.IsNullOrEmpty(value: text)) return text;

            return (_options.ComposingToolFormat ?? "{tool}").Replace(oldValue: "{tool}", newValue: tool);
        }

        private string RunningToolText(string tool)
        {
            IDictionary<string, string> custom = _options.ToolStatusTexts;
            if (custom != null && custom.TryGetValue(key: tool, value: out string text) &&
                !string.IsNullOrEmpty(value: text)) return text;

            return (_options.RunningToolFormat ?? "{tool}").Replace(oldValue: "{tool}", newValue: tool);
        }

        private void ShowRemainingOrThinking()
        {
            if (_runningTools.Count > 0)
            {
                string tool = _runningTools[index: _runningTools.Count - 1];
                _failures.TryGetValue(key: tool, value: out int failures);
                Set(kind: AgentStatusKind.RunningTool, subject: tool, attempt: failures);
                return;
            }

            Set(kind: AgentStatusKind.Thinking, subject: "", attempt: 0);
        }

        private void RemoveRunning(string tool)
        {
            for (int i = _runningTools.Count - 1; i >= 0; i--)
                if (string.Equals(a: _runningTools[index: i], b: tool,
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    _runningTools.RemoveAt(index: i);
                    return;
                }
        }

        private void Set(AgentStatusKind kind, string subject, int attempt)
        {
            if (Kind == kind && RetryAttempt == attempt &&
                string.Equals(a: _subject, b: subject, comparisonType: StringComparison.Ordinal)) return;

            Kind = kind;
            _subject = subject ?? "";
            RetryAttempt = attempt;
            Version++;
        }

        private static string Normalize(string toolName)
        {
            return string.IsNullOrWhiteSpace(value: toolName) ? "tool" : toolName.Trim();
        }
    }
}
