using System;
using System.Collections.Generic;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// One LLM request an agent sent, as <see cref="AgentRequestJournal"/> recorded it: who sent it, the API surface,
    /// the reasoning effort asked for and the one on the wire, timing, provider-reported usage (cache reads and
    /// writes included), the estimated cost, and where it stopped repeating the previous request of the same agent.
    /// A read returns a copy; a request still in flight has <see cref="Status"/> <c>running</c>.
    /// </summary>
    [Serializable]
    public sealed class AgentRequestRecord
    {
        /// <summary>Journal-wide order, from 1.</summary>
        public long Sequence { get; internal set; }

        /// <summary>Order within the agent (role and member), from 1.</summary>
        public int MemberSequence { get; internal set; }

        /// <summary>Role the request ran under.</summary>
        public string RoleId { get; internal set; } = "";

        /// <summary>Agent session (conversation) of the member, as <c>AgentSessionMember.SessionKey</c>.</summary>
        public string SessionKey { get; internal set; } = "";

        /// <summary>Member path inside the session; empty for the session's lead.</summary>
        public IReadOnlyList<string> MemberPath { get; internal set; } = Array.Empty<string>();

        /// <summary>The journal's key of the agent: <c>role|session|path</c>.</summary>
        public string MemberKey { get; internal set; } = "";

        /// <summary><c>lead</c> or the member's own name (last path element).</summary>
        public string MemberName { get; internal set; } = "lead";

        /// <summary>True for a request of the session's lead.</summary>
        public bool IsLead => MemberPath.Count == 0;

        /// <summary>Trace id of the turn.</summary>
        public string TraceId { get; internal set; } = "";

        /// <summary>The lead turn's trace a sub-agent trace derives from (<c>lead.sub.task.1</c>); empty for a lead.</summary>
        public string LeadTraceId { get; internal set; } = "";

        /// <summary>The role of that lead turn when the journal saw it; empty when unknown.</summary>
        public string LeadRoleId { get; internal set; } = "";

        /// <summary>CoreAI endpoint id the router picked; empty when the request bypassed routing.</summary>
        public string EndpointId { get; internal set; } = "";

        /// <summary>Model the client asked for.</summary>
        public string Model { get; internal set; } = "";

        /// <summary><c>chat_completions</c> or <c>responses</c>; the last attempt's surface.</summary>
        public string ApiSurface { get; internal set; } = "";

        /// <summary>True when the request asked for a server-sent event stream.</summary>
        public bool Streaming { get; internal set; }

        /// <summary>HTTP attempts (retries, repairs and a non-streaming fallback count).</summary>
        public int Attempts { get; internal set; }

        /// <summary>Start, in Unix milliseconds.</summary>
        public long StartedUnixMs { get; internal set; }

        /// <summary>Milliseconds from the start to the first response event (first SSE line, or the whole body).</summary>
        public double? TimeToFirstEventMs { get; internal set; }

        /// <summary>Milliseconds from the start to the first visible text.</summary>
        public double? TimeToFirstTextMs { get; internal set; }

        /// <summary>Milliseconds from the start to the end; null while running.</summary>
        public double? TotalMs { get; internal set; }

        /// <summary>Effort the agent asked for (per call or per role); <c>default</c> when it asked for none.</summary>
        public string EffortRequested { get; internal set; } = "default";

        /// <summary>Effort the client resolved for this endpoint and model.</summary>
        public string EffortResolved { get; internal set; } = "default";

        /// <summary>Reasoning fields as they went on the wire (<c>reasoning_effort=high</c>); <c>none sent</c> when absent.</summary>
        public string EffortSent { get; internal set; } = "";

        /// <summary><c>running</c>, <c>ok</c>, <c>failed</c> or <c>cancelled</c>.</summary>
        public string Status { get; internal set; } = "running";

        /// <summary>Error kind of a failed request (an exception type name), empty otherwise.</summary>
        public string ErrorCode { get; internal set; } = "";

        /// <summary>Short, redacted error text of a failed request.</summary>
        public string Error { get; internal set; } = "";

        /// <summary>True when the provider reported usage.</summary>
        public bool UsageReported { get; internal set; }

        /// <summary>Provider-reported prompt (input) tokens; cached tokens are part of them.</summary>
        public int PromptTokens { get; internal set; }

        /// <summary>Provider-reported output tokens.</summary>
        public int OutputTokens { get; internal set; }

        /// <summary>Provider-reported reasoning tokens (part of the output).</summary>
        public int ReasoningTokens { get; internal set; }

        /// <summary>Prompt tokens the provider served from its prompt cache.</summary>
        public int CachedTokens { get; internal set; }

        /// <summary>Prompt tokens written to the cache (Anthropic-style <c>cache_creation</c>).</summary>
        public int CacheWriteTokens { get; internal set; }

        /// <summary>Cached share of the prompt tokens, from 0 to 1; null when no prompt tokens were reported.</summary>
        public double? CacheHitRate => PromptTokens > 0 ? Math.Min(val1: 1d, val2: (double)CachedTokens / PromptTokens) : (double?)null;

        /// <summary>USD estimate at the endpoint's entered prices; null when not priced.</summary>
        public double? CostUsd { get; internal set; }

        /// <summary>UTF-8 bytes of the request body.</summary>
        public int BodyBytes { get; internal set; }

        /// <summary>Estimated tokens of the request body.</summary>
        public int BodyTokens { get; internal set; }

        /// <summary>Prompt parts of the body (tools, instructions, messages).</summary>
        public int PartCount { get; internal set; }

        /// <summary>How the request compares with the agent's previous request; null for its first.</summary>
        public AgentRequestPrefix Prefix { get; internal set; }

        /// <summary>True when the request's text may be shown (the endpoint's input logging and the journal allow it).</summary>
        public bool ContentRecorded { get; internal set; }

        /// <summary>Characters of reasoning the response carried on the provider's reasoning channel.</summary>
        public int ReasoningChars { get; internal set; }

        /// <summary>
        /// That reasoning, the end kept (<see cref="AgentRequestJournal.ReasoningMaxChars"/>); empty when the content
        /// is not recorded. Diagnostics only: reasoning never goes back to the model in a later turn.
        /// </summary>
        public string ReasoningText { get; internal set; } = "";

        internal AgentRequestRecord Copy()
        {
            AgentRequestRecord copy = (AgentRequestRecord)MemberwiseClone();
            copy.Prefix = Prefix?.Copy();
            return copy;
        }
    }

    /// <summary>
    /// Where a request stopped repeating the agent's previous request: the shared start is what a provider's prompt
    /// cache can serve, so the first difference explains a miss. Built from <see cref="PromptPrefixDiff.Compare"/>.
    /// </summary>
    [Serializable]
    public sealed class AgentRequestPrefix
    {
        /// <summary>Journal sequence of the request compared with.</summary>
        public long ComparedToSequence { get; internal set; }

        /// <summary>Agent-local number of the request compared with.</summary>
        public int ComparedToMemberSequence { get; internal set; }

        /// <summary>Agent-local number of this request.</summary>
        public int MemberSequence { get; internal set; }

        /// <summary>UTF-8 bytes both requests share from their start.</summary>
        public int CommonBytes { get; internal set; }

        /// <summary>Estimated tokens of the shared start.</summary>
        public int CommonTokens { get; internal set; }

        /// <summary>Bytes of the previous request's rendering.</summary>
        public int PreviousBytes { get; internal set; }

        /// <summary>Bytes of this request's rendering.</summary>
        public int NextBytes { get; internal set; }

        /// <summary>True when this request starts with the whole previous one (it only appended).</summary>
        public bool ExtendsPrevious { get; internal set; }

        /// <summary>Index of the part where the difference starts, or -1.</summary>
        public int PartIndex { get; internal set; } = -1;

        /// <summary>Label of that part (<c>tools</c>, <c>instructions</c>, <c>message 0 (system)</c>).</summary>
        public string PartLabel { get; internal set; } = "";

        /// <summary>1-based line inside the part's text (escaped newlines of a JSON string count as lines), or 0.</summary>
        public int Line { get; internal set; }

        /// <summary>1-based column on that line, or 0.</summary>
        public int Column { get; internal set; }

        /// <summary>Previous request around the difference; empty when content is not recorded.</summary>
        public string PreviousExcerpt { get; internal set; } = "";

        /// <summary>This request around the difference; empty when content is not recorded.</summary>
        public string NextExcerpt { get; internal set; } = "";

        /// <summary>
        /// One line for a person or an agent, e.g.
        /// <c>request 5 differs from request 4 at byte 1,312 (message 0 (system), line 14, column 3)</c>.
        /// </summary>
        public string Describe(bool includeExcerpts = true)
        {
            string head = FormattableString.Invariant(
                $"request {MemberSequence} vs request {ComparedToMemberSequence}: ");
            if (ExtendsPrevious)
                return head + FormattableString.Invariant(
                    $"repeats all {PreviousBytes:N0} bytes and appends {Math.Max(val1: 0, val2: NextBytes - PreviousBytes):N0} (~{CommonTokens:N0} tokens cacheable)");

            string text = head + FormattableString.Invariant(
                $"differs at byte {CommonBytes:N0} of {PreviousBytes:N0} (~{CommonTokens:N0} tokens cacheable)");
            if (PartIndex >= 0)
                text += FormattableString.Invariant($": {PartLabel}, line {Line}, column {Column}");

            if (includeExcerpts && (PreviousExcerpt.Length > 0 || NextExcerpt.Length > 0))
                text += "; before \"" + PreviousExcerpt + "\", now \"" + NextExcerpt + "\"";

            return text;
        }

        internal AgentRequestPrefix Copy()
        {
            return (AgentRequestPrefix)MemberwiseClone();
        }
    }

    /// <summary>Running totals of an agent's requests since the journal started (not bounded by its ring).</summary>
    [Serializable]
    public sealed class AgentRequestTotals
    {
        /// <summary>Requests finished.</summary>
        public int Requests { get; internal set; }

        /// <summary>Requests that ended <c>ok</c>.</summary>
        public int Succeeded { get; internal set; }

        /// <summary>Requests that failed or were cancelled.</summary>
        public int Failed { get; internal set; }

        /// <summary>Requests the provider reported usage for.</summary>
        public int WithUsage { get; internal set; }

        /// <summary>Prompt tokens.</summary>
        public long PromptTokens { get; internal set; }

        /// <summary>Output tokens.</summary>
        public long OutputTokens { get; internal set; }

        /// <summary>Reasoning tokens.</summary>
        public long ReasoningTokens { get; internal set; }

        /// <summary>Cached prompt tokens.</summary>
        public long CachedTokens { get; internal set; }

        /// <summary>Cache-write prompt tokens.</summary>
        public long CacheWriteTokens { get; internal set; }

        /// <summary>Summed USD estimate of the priced requests.</summary>
        public double CostUsd { get; internal set; }

        /// <summary>Requests that had usage but no price.</summary>
        public int Unpriced { get; internal set; }

        /// <summary>Sum of first-event times, for <see cref="AverageTimeToFirstEventMs"/>.</summary>
        public double TimeToFirstEventMsSum { get; internal set; }

        /// <summary>Requests with a first-event time.</summary>
        public int TimedRequests { get; internal set; }

        /// <summary>The latest request's first-event time.</summary>
        public double? LastTimeToFirstEventMs { get; internal set; }

        /// <summary>Cached share of all prompt tokens; null without prompt tokens.</summary>
        public double? CacheHitRate => PromptTokens > 0 ? Math.Min(val1: 1d, val2: (double)CachedTokens / PromptTokens) : (double?)null;

        /// <summary>Average first-event time; null when none was measured.</summary>
        public double? AverageTimeToFirstEventMs =>
            TimedRequests > 0 ? TimeToFirstEventMsSum / TimedRequests : (double?)null;

        internal void Add(AgentRequestRecord record)
        {
            Requests++;
            if (record.Status == AgentRequestJournal.StatusOk) Succeeded++;
            else Failed++;

            if (record.UsageReported) WithUsage++;
            PromptTokens += record.PromptTokens;
            OutputTokens += record.OutputTokens;
            ReasoningTokens += record.ReasoningTokens;
            CachedTokens += record.CachedTokens;
            CacheWriteTokens += record.CacheWriteTokens;
            if (record.CostUsd.HasValue) CostUsd += record.CostUsd.Value;
            else if (record.UsageReported) Unpriced++;

            if (record.TimeToFirstEventMs.HasValue)
            {
                TimeToFirstEventMsSum += record.TimeToFirstEventMs.Value;
                TimedRequests++;
                LastTimeToFirstEventMs = record.TimeToFirstEventMs;
            }
        }

        internal void Add(AgentRequestTotals other)
        {
            if (other == null) return;

            Requests += other.Requests;
            Succeeded += other.Succeeded;
            Failed += other.Failed;
            WithUsage += other.WithUsage;
            PromptTokens += other.PromptTokens;
            OutputTokens += other.OutputTokens;
            ReasoningTokens += other.ReasoningTokens;
            CachedTokens += other.CachedTokens;
            CacheWriteTokens += other.CacheWriteTokens;
            CostUsd += other.CostUsd;
            Unpriced += other.Unpriced;
            TimeToFirstEventMsSum += other.TimeToFirstEventMsSum;
            TimedRequests += other.TimedRequests;
            if (other.LastTimeToFirstEventMs.HasValue) LastTimeToFirstEventMs = other.LastTimeToFirstEventMs;
        }

        internal AgentRequestTotals Copy()
        {
            return (AgentRequestTotals)MemberwiseClone();
        }
    }

    /// <summary>One agent (role and member) the journal has seen.</summary>
    [Serializable]
    public sealed class AgentRequestJournalMember
    {
        /// <summary>The journal key: <c>role|session|path</c>.</summary>
        public string Key { get; internal set; } = "";

        /// <summary>Role.</summary>
        public string RoleId { get; internal set; } = "";

        /// <summary>Agent session.</summary>
        public string SessionKey { get; internal set; } = "";

        /// <summary>Member path; empty for a lead.</summary>
        public IReadOnlyList<string> MemberPath { get; internal set; } = Array.Empty<string>();

        /// <summary><c>lead</c> or the last path element.</summary>
        public string Name { get; internal set; } = "lead";

        /// <summary>True for a session's lead.</summary>
        public bool IsLead => MemberPath.Count == 0;

        /// <summary>Role of the lead turn a sub-agent derives from; empty for a lead or when unknown.</summary>
        public string LeadRoleId { get; internal set; } = "";

        /// <summary>Requests kept in the ring.</summary>
        public int KeptRequests { get; internal set; }

        /// <summary>Running totals since the journal started.</summary>
        public AgentRequestTotals Totals { get; internal set; } = new();

        /// <summary>Journal sequence of the latest request.</summary>
        public long LastSequence { get; internal set; }

        /// <summary>Trace id of the latest request.</summary>
        public string LastTraceId { get; internal set; } = "";
    }

    /// <summary>One prompt part of the latest request as sent: label, role, size, and text when it may be shown.</summary>
    [Serializable]
    public sealed class AgentRequestWirePart
    {
        /// <summary>Wire-order index.</summary>
        public int Index { get; internal set; }

        /// <summary>Label (<c>tools</c>, <c>instructions</c>, <c>message 3 (user)</c>).</summary>
        public string Label { get; internal set; } = "";

        /// <summary>Message role or item type; <c>tools</c> or <c>instructions</c> for those parts.</summary>
        public string Role { get; internal set; } = "";

        /// <summary>UTF-8 bytes of the part as serialized on the wire.</summary>
        public int Bytes { get; internal set; }

        /// <summary>Characters of the readable text.</summary>
        public int Characters { get; internal set; }

        /// <summary>Estimated tokens of the part as serialized on the wire.</summary>
        public int Tokens { get; internal set; }

        /// <summary>The readable text (message content, tool calls); null when content is not recorded.</summary>
        public string Text { get; internal set; }
    }

    /// <summary>The latest request of one agent as it went on the wire.</summary>
    [Serializable]
    public sealed class AgentRequestWireView
    {
        /// <summary>Journal sequence of the request.</summary>
        public long Sequence { get; internal set; }

        /// <summary>The agent's key.</summary>
        public string MemberKey { get; internal set; } = "";

        /// <summary>True when the texts below may be shown.</summary>
        public bool ContentRecorded { get; internal set; }

        /// <summary>The system prompt as sent (the system or developer message, or Responses instructions); null when hidden.</summary>
        public string SystemPrompt { get; internal set; }

        /// <summary>Characters of that system prompt.</summary>
        public int SystemPromptCharacters { get; internal set; }

        /// <summary>Estimated tokens of that system prompt.</summary>
        public int SystemPromptTokens { get; internal set; }

        /// <summary>Every prompt part in wire order.</summary>
        public List<AgentRequestWirePart> Parts { get; internal set; } = new();
    }
}
