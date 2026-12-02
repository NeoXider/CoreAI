using System;
using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;

namespace CoreAI.Ai.SubAgents
{
    internal readonly struct SubAgentOutcome
    {
        internal const string Instructions =
            "Start your final reply with DONE: only when the whole task is complete. Follow it with what you did. " +
            "If any work remains, start with NOT DONE: and say what still needs to be done. " +
            "Use these English markers in every language, outside quotes and code.";

        internal const string ConfirmOutcome =
            "Continue and finish the remaining work, or answer DONE: with a short report if it is already complete.";

        private static readonly Regex Marker = new(
            pattern: @"\A(?:#+[ \t]+|[-+*][ \t]+|[0-9]+[.)][ \t]+)?(?<open>[*_]*)" +
                     @"(?<outcome>NOT[ \t]+DONE|DONE)[ \t]*(?<before>[*_]*)[ \t]*:(?<after>[*_]*)",
            options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex EmbeddedMarker = new(
            pattern: @"(?<![\p{L}\p{N}_])[*_\x60]*(?:NOT[ \t]+)?DONE[*_\x60]*[ \t]*:[*_\x60]*[ \t]*",
            options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private SubAgentOutcome(bool explicitOutcome, bool done, string report, string remaining, string blockedBy)
        {
            Explicit = explicitOutcome;
            Done = done;
            Report = report;
            RemainingText = remaining;
            BlockedBy = blockedBy;
        }

        public bool Explicit { get; }
        public bool Done { get; }
        public string Report { get; }
        public string BlockedBy { get; }
        private string RemainingText { get; }
        public string Remaining => string.IsNullOrWhiteSpace(value: RemainingText)
            ? "(the worker gave no description)" : RemainingText;

        internal static SubAgentOutcome Submitted(bool done, string report, string remaining, string blockedBy) =>
            new(explicitOutcome: true, done: done, report: WithoutMarkers(text: report),
                remaining: WithoutMarkers(text: remaining), blockedBy: WithoutMarkers(text: blockedBy));

        internal static SubAgentOutcome Unsubmitted(string content) =>
            new(explicitOutcome: false, done: false, report: "",
                remaining: WithoutMarkers(text: LlmReasoningText.Split(content: content, reasoning: out _).Trim()),
                blockedBy: "");

        public static SubAgentOutcome Parse(string content)
        {
            string text = LlmReasoningText.Split(content: content, reasoning: out _)
                .Replace(oldChar: '\uFEFF', newChar: ' ').Replace(oldChar: '\u00A0', newChar: ' ').Trim();
            Match match = Marker.Match(input: text);
            if (!match.Success) return Legacy(explicitOutcome: false, done: false, text: text);

            bool notDone = IsNotDone(marker: match);
            string report = StripMarker(text: text, marker: match);
            bool nested = false;
            while ((match = Marker.Match(input: report)).Success)
            {
                nested = true;
                notDone |= IsNotDone(marker: match);
                report = StripMarker(text: report, marker: match);
            }

            return Legacy(explicitOutcome: !nested || notDone, done: !nested && !notDone, text: report);
        }

        private static SubAgentOutcome Legacy(bool explicitOutcome, bool done, string text)
        {
            string report = WithoutMarkers(text: text);
            if (!HasReport(text: report)) return Unsubmitted(content: "");
            return new SubAgentOutcome(explicitOutcome: explicitOutcome, done: done, report: done ? report : "",
                remaining: report, blockedBy: "");
        }

        private static string WithoutMarkers(string text) =>
            text == null || text.IndexOf(value: "DONE", comparisonType: StringComparison.OrdinalIgnoreCase) < 0
                ? text
                : EmbeddedMarker.Replace(input: text, replacement: "").Trim();

        private static bool IsNotDone(Match marker) => !string.Equals(a: marker.Groups[groupname: "outcome"].Value,
            b: "DONE", comparisonType: StringComparison.OrdinalIgnoreCase);

        private static string StripMarker(string text, Match marker)
        {
            string opening = marker.Groups[groupname: "open"].Value;
            string report = text.Substring(startIndex: marker.Length).Trim();
            if (opening.Length > 0 && marker.Groups[groupname: "before"].Length == 0 &&
                marker.Groups[groupname: "after"].Length == 0 &&
                report.EndsWith(value: opening, comparisonType: StringComparison.Ordinal))
                report = report.Substring(startIndex: 0, length: report.Length - opening.Length).TrimEnd();
            return report;
        }

        private static bool HasReport(string text)
        {
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetterOrDigit(s: text, index: i)) return true;

            return false;
        }
    }

    /// <summary>The request-local terminal outcome of a sub-agent step.</summary>
    internal sealed class FinishTaskTool : LlmToolBase, IAIFunctionLlmTool
    {
        internal const string ToolName = "finish_task";
        internal const string Nudge = "Call finish_task to submit the task outcome.";
        private const string ReportDescription = "Short report of what you accomplished.";
        private const string RemainingDescription = "Required when done is false: what remains and the next concrete action.";
        private const string BlockerDescription =
            "Use only if another attempt cannot help. Name the blocker, such as 'needs the player', 'missing API', or 'error'.";
        private readonly object _gate = new();
        private readonly bool _worker;
        private SubAgentOutcome? _outcome;

        internal static readonly FinishTaskTool LeadSchema = new(worker: false);

        internal FinishTaskTool(bool worker = true)
        {
            _worker = worker;
        }

        public override string Name => ToolName;
        public override string Description =>
            "Worker only. Call alone after the other tool results. Set done only for a complete task. This ends the step.";
        public override bool IsMutating => false;
        public override bool EndsTurn => true;
        public override bool AllowDuplicates => true;
        public override string ParametersSchema => JsonParams(
            ("done", "boolean", true, "Whether the whole task is complete."),
            ("report", "string", true, ReportDescription),
            ("remaining", "string", false, RemainingDescription),
            ("blocked_by", "string", false, BlockerDescription));

        internal bool UsesTextFallback { get; set; }
        internal string Clarification => UsesTextFallback ? SubAgentOutcome.ConfirmOutcome : Nudge;

        internal bool HasSubmission
        {
            get
            {
                lock (_gate) return _outcome.HasValue;
            }
        }

        internal SubAgentOutcome ReadOutcome(string content)
        {
            lock (_gate)
            {
                if (_outcome.HasValue) return _outcome.Value;
            }

            return UsesTextFallback ? SubAgentOutcome.Parse(content: content) : SubAgentOutcome.Unsubmitted(content: content);
        }

        public AIFunction CreateAIFunction()
        {
            Func<bool, string, string, string, string> execute = Submit;
            return AIFunctionFactory.Create(method: execute,
                options: new AIFunctionFactoryOptions { Name = Name, Description = Description });
        }

        internal string Submit(
            [Description(description: "Whether the whole task is complete.")] bool done,
            [Description(description: ReportDescription)] string report,
            [Description(description: RemainingDescription)] string remaining = "",
            [Description(description: BlockerDescription)] string blocked_by = "")
        {
            if (!_worker) return Invalid(message: "Only the worker can submit its task outcome.");
            if (report == null || (done && string.IsNullOrWhiteSpace(value: report)))
                return Invalid(message: "Provide a short report.");
            if (!done && string.IsNullOrWhiteSpace(value: remaining))
                return Invalid(message: "Provide remaining work when done is false.");
            if (done && (!string.IsNullOrWhiteSpace(value: remaining) || !string.IsNullOrWhiteSpace(value: blocked_by)))
                return Invalid(message: "A completed task cannot have remaining work or a blocker.");

            lock (_gate)
            {
                if (UsesTextFallback) return Invalid(message: "This endpoint does not support finish_task.");
                if (_outcome.HasValue) return Invalid(message: "The task outcome was already submitted for this step.");

                _outcome = SubAgentOutcome.Submitted(done: done, report: report.Trim(), remaining: remaining?.Trim(),
                    blockedBy: blocked_by?.Trim());
            }

            return "{\"success\":true}";
        }

        private static string Invalid(string message)
        {
            return JsonConvert.SerializeObject(value: new { success = false, error = message });
        }

        internal sealed class CallGate : ILlmToolCallGate
        {
            private readonly ILlmToolCallGate _upstream;

            internal CallGate(ILlmToolCallGate upstream)
            {
                _upstream = upstream;
            }

            public LlmToolCallRefusal Check(string toolName) => Check(toolName: toolName, resolvedTool: null);

            internal LlmToolCallRefusal Check(string toolName, ILlmTool resolvedTool)
            {
                return string.Equals(a: toolName, b: ToolName, comparisonType: StringComparison.Ordinal)
                    ? null
                    : SubAgentToolCallGate.CheckResolved(gate: _upstream, toolName: toolName, resolvedTool: resolvedTool);
            }
        }
    }
}
