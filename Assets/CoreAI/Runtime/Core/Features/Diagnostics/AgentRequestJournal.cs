using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CoreAI.Ai;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Diagnostics
{
    /// <summary>The prices of one endpoint in USD per million tokens, for the journal's cost estimate.</summary>
    public interface IAgentRequestPriceSource
    {
        /// <summary>The entered prices of <paramref name="endpointId"/>; false when none are set.</summary>
        bool TryGetPrices(string endpointId, string model, out double? inputPerMillion, out double? outputPerMillion);

        /// <summary>Optional separate cache prices. Existing price sources use the standard input rate.</summary>
        bool TryGetPrices(string endpointId, string model, out double? inputPerMillion, out double? outputPerMillion,
            out double? cacheReadPerMillion, out double? cacheWritePerMillion)
        {
            cacheReadPerMillion = null;
            cacheWritePerMillion = null;
            return TryGetPrices(endpointId: endpointId, model: model, inputPerMillion: out inputPerMillion,
                outputPerMillion: out outputPerMillion);
        }
    }

    /// <summary>
    /// The per-agent journal of LLM requests: a bounded ring of <see cref="AgentRequestRecord"/> per role and member,
    /// filled where the OpenAI-compatible client sends (<c>MeaiOpenAiChatClient</c>), so every HTTP request of a turn
    /// (each tool roundtrip, each retry) is one record with its surface, effort, timing, usage and cost. At record
    /// time each request is compared with the agent's previous successful request (<see cref="PromptPrefixDiff"/>), so
    /// a cache miss is explained without keeping old bodies: only the latest request's prompt parts stay per agent.
    /// <para>
    /// The orchestrator puts the journal on each <see cref="LlmCompletionRequest"/> (<c>RequestJournal</c>) and the host
    /// client attaches an <see cref="AgentRequestJournalScope"/> to the chat options. Every option applies to the
    /// next request. Nothing is logged; no header, URL or key is recorded. Thread-safe.
    /// </para>
    /// </summary>
    public sealed class AgentRequestJournal
    {
        /// <summary>Status of a request in flight.</summary>
        public const string StatusRunning = "running";

        /// <summary>Status of a request that returned a response.</summary>
        public const string StatusOk = "ok";

        /// <summary>Status of a request that failed.</summary>
        public const string StatusFailed = "failed";

        /// <summary>Status of a request that was cancelled or abandoned by its reader.</summary>
        public const string StatusCancelled = "cancelled";

        /// <summary>Default records kept per agent.</summary>
        public const int DefaultCapacityPerMember = 32;

        /// <summary>Default agents kept; the least recently active goes first.</summary>
        public const int DefaultMaxMembers = 64;

        private const int MaxLeadTraces = 512;
        private const int MaxErrorChars = 300;

        private static readonly ITokenEstimator FallbackEstimator = new HeuristicTokenEstimator();

        private readonly object _gate = new();
        private readonly Dictionary<string, MemberLog> _members = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, string> _leadRoles = new(comparer: StringComparer.Ordinal);
        private readonly Queue<string> _leadOrder = new();
        private readonly Func<double> _monotonicSeconds;
        private readonly Func<long> _unixMilliseconds;
        private long _sequence;
        private long _touch;

        /// <summary>Creates a journal.</summary>
        /// <param name="monotonicSeconds">Clock for durations; a stopwatch when null.</param>
        /// <param name="unixMilliseconds">Wall clock for start times; UTC now when null.</param>
        public AgentRequestJournal(Func<double> monotonicSeconds = null, Func<long> unixMilliseconds = null)
        {
            _monotonicSeconds = monotonicSeconds ?? (() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
            _unixMilliseconds = unixMilliseconds ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        /// <summary>False records nothing (requests already running finish as recorded).</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// False keeps texts out of every record (sizes, positions and usage stay). A request whose endpoint has
        /// input logging off (<c>LogLlmInput</c>) is recorded without text either way.
        /// </summary>
        public bool RecordContent { get; set; } = true;

        /// <summary>Records kept per agent (at least 1).</summary>
        public int CapacityPerMember { get; set; } = DefaultCapacityPerMember;

        /// <summary>Agents kept (at least 1).</summary>
        public int MaxMembers { get; set; } = DefaultMaxMembers;

        /// <summary>Endpoint prices for <see cref="AgentRequestRecord.CostUsd"/>; null leaves costs unset.</summary>
        public IAgentRequestPriceSource PriceSource { get; set; }

        /// <summary>Token estimator for body and prefix sizes; heuristic when null.</summary>
        public ITokenEstimator TokenEstimator { get; set; }

        /// <summary>
        /// How many characters of a response's reasoning a record keeps, read when the request ends; null keeps
        /// <see cref="ICoreAISettings.DefaultTraceReasoningMaxChars"/>. The composition reads
        /// <see cref="ICoreAISettings.TraceReasoningMaxChars"/> here, so a change applies to the next request.
        /// </summary>
        public Func<int> ReasoningMaxChars { get; set; }

        /// <summary>Raised with a copy of every finished record, on the thread that finished it.</summary>
        public event Action<AgentRequestRecord> RequestCompleted;

        /// <summary>The journal key of an agent: <c>role|session|path</c>.</summary>
        public static string KeyOf(string roleId, AgentSessionMember member)
        {
            string role = (roleId ?? "").Trim();
            return member == null ? role + "||" : role + "|" + member.Key;
        }

        /// <summary>
        /// Starts a record; null when the journal is off. The caller reports the body it sends
        /// (<see cref="AgentRequestRecorder.Sending"/>) and ends the record exactly once.
        /// </summary>
        /// <param name="scope">Who sends.</param>
        /// <param name="streaming">True for a server-sent event request.</param>
        /// <param name="effortResolved">Effort the client resolved for this endpoint.</param>
        /// <param name="contentAllowed">False when the endpoint's input logging is off.</param>
        /// <param name="partsOfBody">Splits a sent body into prompt parts in wire order.</param>
        /// <param name="model">The client's model, recorded when the scope names none (a request that bypassed routing).</param>
        public AgentRequestRecorder Begin(AgentRequestJournalScope scope, bool streaming, string effortResolved,
            bool contentAllowed, Func<string, IReadOnlyList<PromptPrefixPart>> partsOfBody, string model = null,
            string credential = null)
        {
            if (!Enabled || scope == null) return null;

            AgentSessionMember member = scope.Member;
            string key = KeyOf(roleId: scope.RoleId, member: member);
            string trace = scope.TraceId ?? "";
            int sub = trace.IndexOf(value: ".sub.", comparisonType: StringComparison.Ordinal);
            string leadTrace = sub > 0 ? trace.Substring(startIndex: 0, length: sub) : "";
            IReadOnlyList<string> path = member?.MemberPath ?? Array.Empty<string>();
            AgentRequestRecord record = new()
            {
                RoleId = scope.RoleId,
                SessionKey = member?.SessionKey ?? "",
                MemberPath = path,
                MemberKey = key,
                MemberName = member?.Name ?? "lead",
                TraceId = trace,
                LeadTraceId = leadTrace,
                EndpointId = scope.EndpointId,
                Model = string.IsNullOrEmpty(value: scope.Model) ? model ?? "" : scope.Model,
                Streaming = streaming,
                StartedUnixMs = _unixMilliseconds(),
                EffortRequested = scope.EffortRequested,
                EffortResolved = string.IsNullOrEmpty(value: effortResolved) ? "default" : effortResolved,
                ContentRecorded = RecordContent && contentAllowed
            };

            lock (_gate)
            {
                if (path.Count == 0 && trace.Length > 0) RememberLeadTrace(trace: trace, roleId: scope.RoleId);
                if (leadTrace.Length > 0 && _leadRoles.TryGetValue(key: leadTrace, value: out string leadRole))
                    record.LeadRoleId = leadRole;

                MemberLog log = Touch(key: key, record: record);
                record.Sequence = ++_sequence;
                record.MemberSequence = ++log.Issued;
                log.Records.Add(item: record);
                int capacity = Math.Max(val1: 1, val2: CapacityPerMember);
                while (log.Records.Count > capacity) log.Records.RemoveAt(index: 0);
            }

            return new AgentRequestRecorder(journal: this, record: record, started: _monotonicSeconds(),
                partsOfBody: partsOfBody, credential: credential);
        }

        /// <summary>Every agent the journal keeps, most recently active first.</summary>
        public IReadOnlyList<AgentRequestJournalMember> Members()
        {
            List<AgentRequestJournalMember> members = new();
            lock (_gate)
            {
                List<MemberLog> logs = new(collection: _members.Values);
                logs.Sort((a, b) => b.Touched.CompareTo(value: a.Touched));
                foreach (MemberLog log in logs)
                {
                    AgentRequestRecord last = log.Records.Count > 0 ? log.Records[index: log.Records.Count - 1] : null;
                    members.Add(item: new AgentRequestJournalMember
                    {
                        Key = log.Key,
                        RoleId = log.RoleId,
                        SessionKey = log.SessionKey,
                        MemberPath = log.MemberPath,
                        Name = log.Name,
                        LeadRoleId = log.LeadRoleId,
                        KeptRequests = log.Records.Count,
                        Totals = log.Totals.Copy(),
                        LastSequence = last?.Sequence ?? 0,
                        LastTraceId = last?.TraceId ?? ""
                    });
                }
            }

            return members;
        }

        /// <summary>The kept records of one agent, oldest first; empty for an unknown key.</summary>
        public IReadOnlyList<AgentRequestRecord> Records(string memberKey)
        {
            List<AgentRequestRecord> records = new();
            lock (_gate)
            {
                if (memberKey != null && _members.TryGetValue(key: memberKey, value: out MemberLog log))
                    foreach (AgentRequestRecord record in log.Records)
                        records.Add(item: record.Copy());
            }

            return records;
        }

        /// <summary>
        /// The latest <paramref name="max"/> records across agents, oldest first; only <paramref name="roleId"/>'s when
        /// it is given (its sub-agents' requests count when <paramref name="withSubAgents"/>).
        /// </summary>
        public IReadOnlyList<AgentRequestRecord> Recent(int max, string roleId = null, bool withSubAgents = false)
        {
            List<AgentRequestRecord> records = new();
            lock (_gate)
            {
                foreach (MemberLog log in _members.Values)
                foreach (AgentRequestRecord record in log.Records)
                    if (BelongsTo(record: record, roleId: roleId, withSubAgents: withSubAgents))
                        records.Add(item: record.Copy());
            }

            records.Sort((a, b) => a.Sequence.CompareTo(value: b.Sequence));
            if (max > 0 && records.Count > max) records.RemoveRange(index: 0, count: records.Count - max);
            return records;
        }

        /// <summary>The latest successful request of an agent as it went on the wire; null when there is none.</summary>
        public AgentRequestWireView LastRequest(string memberKey)
        {
            lock (_gate)
            {
                if (memberKey == null || !_members.TryGetValue(key: memberKey, value: out MemberLog log) ||
                    log.LastWireView == null) return null;

                AgentRequestWireView view = log.LastWireView;
                return new AgentRequestWireView
                {
                    Sequence = view.Sequence,
                    MemberKey = view.MemberKey,
                    ContentRecorded = view.ContentRecorded,
                    SystemPrompt = view.SystemPrompt,
                    SystemPromptCharacters = view.SystemPromptCharacters,
                    SystemPromptTokens = view.SystemPromptTokens,
                    Parts = view.Parts.ConvertAll(part => new AgentRequestWirePart
                    {
                        Index = part.Index, Label = part.Label, Role = part.Role, Bytes = part.Bytes,
                        Characters = part.Characters, Tokens = part.Tokens, Text = part.Text
                    })
                };
            }
        }

        /// <summary>The role of the lead turn <paramref name="traceId"/> (or the lead trace it derives from); empty when unknown.</summary>
        public string LeadRoleOf(string traceId)
        {
            string trace = traceId ?? "";
            int sub = trace.IndexOf(value: ".sub.", comparisonType: StringComparison.Ordinal);
            if (sub > 0) trace = trace.Substring(startIndex: 0, length: sub);
            lock (_gate)
            {
                return _leadRoles.TryGetValue(key: trace, value: out string role) ? role : "";
            }
        }

        /// <summary>Forgets every record and agent.</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _members.Clear();
                _leadRoles.Clear();
                _leadOrder.Clear();
            }
        }

        internal double Now()
        {
            return _monotonicSeconds();
        }

        internal void Update(Action change)
        {
            lock (_gate)
            {
                change();
            }
        }

        internal void Finish(AgentRequestRecorder recorder, string status, string errorCode, string error)
        {
            string body;
            IReadOnlyList<PromptPrefixPart> previous;
            long previousSequence;
            int previousMemberSequence;
            IReadOnlyList<(string Hash, int Bytes, int Tokens)> previousDigests;
            double now = _monotonicSeconds();
            lock (_gate)
            {
                if (recorder.Finished) return;

                recorder.Finished = true;
                body = recorder.Body ?? "";
                _members.TryGetValue(key: recorder.Record.MemberKey, value: out MemberLog log);
                previous = log?.LastParts;
                previousSequence = log?.LastPartsSequence ?? 0;
                previousMemberSequence = log?.LastPartsMemberSequence ?? 0;
                previousDigests = log?.LastDigests;
            }

            ITokenEstimator estimator = Estimator();
            IReadOnlyList<PromptPrefixPart> parts = null;
            AgentRequestPrefix prefix = null;
            IReadOnlyList<(string Hash, int Bytes, int Tokens)> digests = null;
            AgentRequestWireView view = null;
            if (body.Length > 0)
            {
                parts = SplitBody(recorder: recorder, body: recorder.Scrub(text: body));
                bool content = recorder.Record.ContentRecorded;
                view = AgentRequestWireReader.Read(parts: parts, sequence: recorder.Record.Sequence,
                    memberKey: recorder.Record.MemberKey, contentRecorded: content, estimator: estimator);
                digests = DigestParts(parts: parts, estimator: estimator);
                if (previous != null && content)
                    prefix = BuildPrefix(previous: previous, next: parts, estimator: estimator,
                        content: true, comparedTo: previousSequence,
                        comparedToMember: previousMemberSequence, memberSequence: recorder.Record.MemberSequence);
                else if (previousDigests != null)
                    prefix = BuildMetadataPrefix(previous: previousDigests, next: digests, parts: parts,
                        comparedTo: previousSequence, comparedToMember: previousMemberSequence,
                        memberSequence: recorder.Record.MemberSequence);
            }

            AgentRequestRecord completed;
            lock (_gate)
            {
                AgentRequestRecord record = recorder.Record;
                record.Status = status;
                record.ErrorCode = errorCode ?? "";
                record.Error = record.ContentRecorded ? Clip(text: recorder.Scrub(text: error ?? ""), max: MaxErrorChars)
                    : record.ErrorCode;
                record.TotalMs = Milliseconds(seconds: now - recorder.Started);
                if (body.Length > 0)
                {
                    record.BodyBytes = Encoding.UTF8.GetByteCount(s: body);
                    record.BodyTokens = estimator.EstimateText(text: body);
                    record.PartCount = parts?.Count ?? 0;
                }

                record.Prefix = prefix;
                record.CostUsd = EstimateCost(record: record);
                if (_members.TryGetValue(key: record.MemberKey, value: out MemberLog log))
                {
                    log.Totals.Add(record: record);
                    if (parts != null && status == StatusOk && record.Sequence > log.LastPartsSequence)
                    {
                        log.LastParts = record.ContentRecorded ? parts : null;
                        log.LastDigests = digests;
                        log.LastWireView = view;
                        log.LastPartsSequence = record.Sequence;
                        log.LastPartsMemberSequence = record.MemberSequence;
                    }
                }

                completed = record.Copy();
            }

            Action<AgentRequestRecord> handlers = RequestCompleted;
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action<AgentRequestRecord>)handler)(obj: completed);
                }
                // WHY: a diagnostics subscriber must never fail the request it observes.
                catch (Exception)
                {
                }
        }

        private ITokenEstimator Estimator()
        {
            return TokenEstimator ?? FallbackEstimator;
        }

        private static IReadOnlyList<PromptPrefixPart> SplitBody(AgentRequestRecorder recorder, string body)
        {
            try
            {
                IReadOnlyList<PromptPrefixPart> parts = recorder.PartsOfBody?.Invoke(arg: body);
                if (parts != null) return parts;
            }
            catch (Exception)
            {
            }

            return new[] { new PromptPrefixPart(label: "body", text: body) };
        }

        private static List<(string Hash, int Bytes, int Tokens)> DigestParts(IReadOnlyList<PromptPrefixPart> parts,
            ITokenEstimator estimator)
        {
            using SHA256 hash = SHA256.Create();
            List<(string Hash, int Bytes, int Tokens)> digests = new(capacity: parts.Count);
            foreach (PromptPrefixPart part in parts)
            {
                string rendered = $"[{part.Label}]\n{part.Text}\n";
                byte[] bytes = Encoding.UTF8.GetBytes(s: rendered);
                digests.Add(item: (Convert.ToBase64String(inArray: hash.ComputeHash(buffer: bytes)), bytes.Length,
                    estimator.EstimateText(text: rendered)));
            }
            return digests;
        }

        private static AgentRequestPrefix BuildMetadataPrefix(
            IReadOnlyList<(string Hash, int Bytes, int Tokens)> previous,
            IReadOnlyList<(string Hash, int Bytes, int Tokens)> next, IReadOnlyList<PromptPrefixPart> parts,
            long comparedTo, int comparedToMember, int memberSequence)
        {
            AgentRequestPrefix prefix = new()
            {
                ComparedToSequence = comparedTo, ComparedToMemberSequence = comparedToMember,
                MemberSequence = memberSequence, PartIndex = -1
            };
            for (int i = 0; i < previous.Count; i++) prefix.PreviousBytes += previous[index: i].Bytes;
            for (int i = 0; i < next.Count; i++) prefix.NextBytes += next[index: i].Bytes;
            int same = 0;
            while (same < previous.Count && same < next.Count && previous[index: same].Hash == next[index: same].Hash)
            {
                prefix.CommonBytes += next[index: same].Bytes;
                prefix.CommonTokens += next[index: same].Tokens;
                same++;
            }
            prefix.ExtendsPrevious = same == previous.Count;
            if (!prefix.ExtendsPrevious && same < parts.Count)
            {
                prefix.PartIndex = same;
                prefix.PartLabel = parts[index: same].Label;
            }
            return prefix;
        }

        private static AgentRequestPrefix BuildPrefix(IReadOnlyList<PromptPrefixPart> previous,
            IReadOnlyList<PromptPrefixPart> next, ITokenEstimator estimator, bool content, long comparedTo,
            int comparedToMember, int memberSequence)
        {
            PromptPrefixComparison comparison = PromptPrefixDiff.Compare(previous: previous, next: next,
                estimator: estimator);
            AgentRequestPrefix prefix = new()
            {
                ComparedToSequence = comparedTo,
                ComparedToMemberSequence = comparedToMember,
                MemberSequence = memberSequence,
                CommonBytes = comparison.CommonBytes,
                CommonTokens = comparison.CommonTokens,
                PreviousBytes = comparison.PreviousBytes,
                NextBytes = comparison.NextBytes,
                ExtendsPrevious = comparison.NextExtendsPrevious,
                PartIndex = comparison.PartIndex,
                PartLabel = comparison.PartLabel,
                Line = comparison.Line,
                Column = comparison.Column,
                PreviousExcerpt = content ? AgentSessionRedaction.Scrub(text: comparison.PreviousExcerpt) : "",
                NextExcerpt = content ? AgentSessionRedaction.Scrub(text: comparison.NextExcerpt) : ""
            };
            if (comparison.PartIndex >= 0 && comparison.PartIndex < next.Count && comparison.Line == 1)
            {
                (int line, int column) = EscapedPosition(text: next[index: comparison.PartIndex].Text,
                    offset: comparison.Column - 1);
                prefix.Line = line;
                prefix.Column = column;
            }

            return prefix;
        }

        /// <summary>
        /// Line and column of <paramref name="offset"/> in compact JSON, counting each escaped newline of a string as a
        /// line break: a message part is one JSON line, while a reader thinks in the lines of the prompt it carries.
        /// </summary>
        internal static (int Line, int Column) EscapedPosition(string text, int offset)
        {
            int line = 1;
            int lineStart = 0;
            int end = Math.Min(val1: Math.Max(val1: 0, val2: offset), val2: text?.Length ?? 0);
            for (int i = 0; i < end; i++)
            {
                if (text[index: i] == '\n')
                {
                    line++;
                    lineStart = i + 1;
                    continue;
                }

                if (text[index: i] != '\\' || i + 1 >= end) continue;

                if (text[index: i + 1] == 'n')
                {
                    line++;
                    lineStart = i + 2;
                }

                i++;
            }

            return (line, end - lineStart + 1);
        }

        private double? EstimateCost(AgentRequestRecord record)
        {
            IAgentRequestPriceSource prices = PriceSource;
            if (prices == null || !record.UsageReported) return null;

            double? input;
            double? output;
            double? cacheRead;
            double? cacheWrite;
            try
            {
                if (!prices.TryGetPrices(endpointId: record.EndpointId, model: record.Model,
                        inputPerMillion: out input, outputPerMillion: out output,
                        cacheReadPerMillion: out cacheRead, cacheWritePerMillion: out cacheWrite))
                    return null;
            }
            catch (Exception)
            {
                return null;
            }

            return LlmUsageCountKeys.EstimateCostUsd(input: record.PromptTokens, output: record.OutputTokens,
                reasoning: record.ReasoningTokens, cacheRead: record.CachedTokens, cacheWrite: record.CacheWriteTokens,
                inputPrice: input, outputPrice: output, cacheReadPrice: cacheRead, cacheWritePrice: cacheWrite);
        }

        private MemberLog Touch(string key, AgentRequestRecord record)
        {
            if (!_members.TryGetValue(key: key, value: out MemberLog log))
            {
                int max = Math.Max(val1: 1, val2: MaxMembers);
                while (_members.Count >= max) EvictOldest();
                log = new MemberLog
                {
                    Key = key,
                    RoleId = record.RoleId,
                    SessionKey = record.SessionKey,
                    MemberPath = record.MemberPath,
                    Name = record.MemberName
                };
                _members.Add(key: key, value: log);
            }

            if (record.LeadRoleId.Length > 0) log.LeadRoleId = record.LeadRoleId;
            log.Touched = ++_touch;
            return log;
        }

        private void EvictOldest()
        {
            string oldest = null;
            long touched = long.MaxValue;
            foreach (KeyValuePair<string, MemberLog> pair in _members)
                if (pair.Value.Touched < touched)
                {
                    touched = pair.Value.Touched;
                    oldest = pair.Key;
                }

            if (oldest != null) _members.Remove(key: oldest);
        }

        private void RememberLeadTrace(string trace, string roleId)
        {
            if (_leadRoles.ContainsKey(key: trace)) return;

            _leadRoles.Add(key: trace, value: roleId ?? "");
            _leadOrder.Enqueue(item: trace);
            while (_leadOrder.Count > MaxLeadTraces) _leadRoles.Remove(key: _leadOrder.Dequeue());
        }

        private static bool BelongsTo(AgentRequestRecord record, string roleId, bool withSubAgents)
        {
            if (string.IsNullOrEmpty(value: roleId)) return true;

            if (record.IsLead)
                return string.Equals(a: record.RoleId, b: roleId, comparisonType: StringComparison.Ordinal);

            return withSubAgents &&
                   string.Equals(a: record.LeadRoleId, b: roleId, comparisonType: StringComparison.Ordinal);
        }

        internal static double Milliseconds(double seconds)
        {
            return Math.Round(value: Math.Max(val1: 0d, val2: seconds) * 1000d, digits: 1);
        }

        internal static string Clip(string text, int max)
        {
            if (string.IsNullOrEmpty(value: text) || max <= 0 || text.Length <= max) return text ?? "";

            int cut = max;
            if (char.IsHighSurrogate(c: text[index: cut - 1])) cut--;
            return text.Substring(startIndex: 0, length: cut) + "...[+" + (text.Length - cut) + " chars]";
        }

        private sealed class MemberLog
        {
            public string Key = "";
            public string RoleId = "";
            public string SessionKey = "";
            public IReadOnlyList<string> MemberPath = Array.Empty<string>();
            public string Name = "lead";
            public string LeadRoleId = "";
            public readonly List<AgentRequestRecord> Records = new();
            public readonly AgentRequestTotals Totals = new();
            public IReadOnlyList<PromptPrefixPart> LastParts;
            public long LastPartsSequence;
            public int LastPartsMemberSequence;
            public IReadOnlyList<(string Hash, int Bytes, int Tokens)> LastDigests;
            public AgentRequestWireView LastWireView;
            public int Issued;
            public long Touched;
        }
    }

    /// <summary>
    /// Who one LLM request belongs to and which journal records it. The host client attaches it to the request's
    /// chat options (<see cref="Attach"/>, key <see cref="OptionsKey"/>); the HTTP client reads it back
    /// (<see cref="Of"/>). Chat options never reach the wire body, so the scope costs the provider nothing.
    /// </summary>
    public sealed class AgentRequestJournalScope
    {
        /// <summary>Key of the scope in <c>ChatOptions.AdditionalProperties</c>.</summary>
        public const string OptionsKey = "coreai.request_journal";

        /// <summary>Creates a scope.</summary>
        public AgentRequestJournalScope(AgentRequestJournal journal, string roleId, AgentSessionMember member = null,
            string traceId = "", string endpointId = "", string model = "", string effortRequested = "default")
        {
            Journal = journal;
            RoleId = (roleId ?? "").Trim();
            Member = member;
            TraceId = traceId ?? "";
            EndpointId = endpointId ?? "";
            Model = model ?? "";
            EffortRequested = string.IsNullOrEmpty(value: effortRequested) ? "default" : effortRequested;
        }

        /// <summary>The journal that records.</summary>
        public AgentRequestJournal Journal { get; }

        /// <summary>Role of the request.</summary>
        public string RoleId { get; }

        /// <summary>Session member; null records under the role alone.</summary>
        public AgentSessionMember Member { get; }

        /// <summary>Trace id.</summary>
        public string TraceId { get; }

        /// <summary>Routed endpoint id.</summary>
        public string EndpointId { get; }

        /// <summary>Routed model.</summary>
        public string Model { get; }

        /// <summary>Effort the agent asked for.</summary>
        public string EffortRequested { get; }

        /// <summary>The scope of <paramref name="request"/>; null when it carries no journal.</summary>
        public static AgentRequestJournalScope FromRequest(LlmCompletionRequest request)
        {
            if (request?.RequestJournal == null) return null;

            LlmReasoningEffort? effort = request.Reasoning?.Effort;
            string requested = effort.HasValue && effort.Value != LlmReasoningEffort.Default
                ? effort.Value.ToString().ToLowerInvariant()
                : "default";
            return new AgentRequestJournalScope(journal: request.RequestJournal, roleId: request.AgentRoleId,
                member: request.AgentMember, traceId: request.TraceId, endpointId: request.ResolvedEndpointId,
                model: request.ResolvedModel, effortRequested: requested);
        }

        /// <summary>Attaches the scope of <paramref name="request"/> to <paramref name="options"/>; no-op without a journal.</summary>
        public static void Attach(MEAI.ChatOptions options, LlmCompletionRequest request)
        {
            AgentRequestJournalScope scope = FromRequest(request: request);
            if (options == null || scope == null) return;

            options.AdditionalProperties ??= new MEAI.AdditionalPropertiesDictionary();
            options.AdditionalProperties[key: OptionsKey] = scope;
        }

        /// <summary>The scope attached to <paramref name="options"/>; null when none.</summary>
        public static AgentRequestJournalScope Of(MEAI.ChatOptions options)
        {
            return options?.AdditionalProperties != null &&
                   options.AdditionalProperties.TryGetValue(key: OptionsKey, value: out object value)
                ? value as AgentRequestJournalScope
                : null;
        }

        /// <summary>Starts a record in <see cref="Journal"/>; null when the journal is off.</summary>
        public AgentRequestRecorder Begin(bool streaming, string effortResolved, bool contentAllowed,
            Func<string, IReadOnlyList<PromptPrefixPart>> partsOfBody, string model = null,
            string credential = null)
        {
            return Journal?.Begin(scope: this, streaming: streaming, effortResolved: effortResolved,
                contentAllowed: contentAllowed, partsOfBody: partsOfBody, model: model, credential: credential);
        }
    }

    /// <summary>
    /// The writer of one journal record, held by the client for the life of one request. Every method is cheap and
    /// safe to call more than once; the first end (<see cref="Complete"/>, <see cref="Fail"/>, <see cref="Abandon"/>)
    /// wins.
    /// </summary>
    public sealed class AgentRequestRecorder
    {
        private readonly AgentRequestJournal _journal;
        private readonly string _credential;
        private readonly System.Text.StringBuilder _reasoning = new();
        private int _reasoningChars;
        private bool _firstEvent;
        private bool _firstText;
        private bool _sawFinish;

        internal AgentRequestRecorder(AgentRequestJournal journal, AgentRequestRecord record, double started,
            Func<string, IReadOnlyList<PromptPrefixPart>> partsOfBody, string credential)
        {
            _journal = journal;
            _credential = credential;
            Record = record;
            Started = started;
            PartsOfBody = partsOfBody;
        }

        internal AgentRequestRecord Record { get; }

        internal double Started { get; }

        internal Func<string, IReadOnlyList<PromptPrefixPart>> PartsOfBody { get; }

        internal string Body { get; private set; } = "";

        internal string Scrub(string text) => AgentSessionRedaction.Scrub(text: text, credential: _credential);

        internal bool Finished { get; set; }

        /// <summary>Journal sequence of the record.</summary>
        public long Sequence => Record.Sequence;

        /// <summary>Reports one HTTP attempt: its surface, its body and the reasoning fields it carries.</summary>
        /// <param name="apiSurface"><c>chat_completions</c> or <c>responses</c>.</param>
        /// <param name="bodyJson">The exact body sent.</param>
        /// <param name="effortSent">Reasoning fields of the body (<c>reasoning_effort=high</c>).</param>
        /// <param name="streaming">True when this attempt asks for a server-sent event stream.</param>
        public void Sending(string apiSurface, string bodyJson, string effortSent, bool streaming)
        {
            _journal.Update(change: () =>
            {
                Record.Attempts++;
                Record.Streaming = streaming;
                Record.ApiSurface = apiSurface ?? "";
                Record.EffortSent = string.IsNullOrEmpty(value: effortSent) ? "none sent" : effortSent;
                Body = bodyJson ?? "";
            });
        }

        /// <summary>The first response event arrived (an SSE line, or the whole non-streaming body).</summary>
        public void MarkFirstEvent()
        {
            if (_firstEvent) return;

            _firstEvent = true;
            double ms = AgentRequestJournal.Milliseconds(seconds: _journal.Now() - Started);
            _journal.Update(change: () => Record.TimeToFirstEventMs = ms);
        }

        /// <summary>The first visible text arrived.</summary>
        public void MarkFirstText()
        {
            if (_firstText) return;

            MarkFirstEvent();
            _firstText = true;
            double ms = AgentRequestJournal.Milliseconds(seconds: _journal.Now() - Started);
            _journal.Update(change: () => Record.TimeToFirstTextMs = ms);
        }

        /// <summary>Takes what one streamed or buffered update says: first text, finish, usage.</summary>
        public void Observe(MEAI.ChatResponseUpdate update)
        {
            if (update == null) return;

            MarkFirstEvent();
            // WHY the flag first: ChatResponseUpdate.Text joins the update's contents on every read.
            if (!_firstText && !string.IsNullOrEmpty(value: update.Text)) MarkFirstText();

            if (update.FinishReason != null) _sawFinish = true;

            if (update.Contents == null) return;

            foreach (MEAI.AIContent content in update.Contents)
                if (content is MEAI.UsageContent usage)
                    RecordUsage(usage: usage.Details);
                else if (content is MEAI.TextReasoningContent reasoning)
                    AddReasoning(text: reasoning.Text);
        }

        /// <summary>Takes a buffered response: first text and usage.</summary>
        public void Observe(MEAI.ChatResponse response)
        {
            if (response == null) return;

            MarkFirstEvent();
            if (!string.IsNullOrEmpty(value: response.Text)) MarkFirstText();

            _sawFinish = true;
            RecordUsage(usage: response.Usage);
            if (response.Messages == null) return;

            foreach (MEAI.ChatMessage message in response.Messages)
            foreach (MEAI.AIContent content in message.Contents)
                if (content is MEAI.TextReasoningContent reasoning)
                    AddReasoning(text: reasoning.Text);
        }

        private void AddReasoning(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return;

            _reasoningChars += text.Length;
            if (!Record.ContentRecorded) return;

            _reasoning.Append(value: text);
            // WHY a bounded tail: only the end is ever shown, and a long reasoning stream must not grow the recorder.
            int keep = Math.Max(val1: 0, val2: ResolveReasoningMaxChars()) * 2 + 1024;
            if (_reasoning.Length > keep)
            {
                int cut = _reasoning.Length - keep;
                // WHY: Start the retained tail at a word boundary so a split credential cannot escape masking.
                while (cut < _reasoning.Length && !char.IsWhiteSpace(c: _reasoning[index: cut])) cut++;
                _reasoning.Remove(startIndex: 0, length: cut);
            }
        }

        private int ResolveReasoningMaxChars()
        {
            try
            {
                return _journal.ReasoningMaxChars?.Invoke() ?? ICoreAISettings.DefaultTraceReasoningMaxChars;
            }
            catch (Exception)
            {
                return ICoreAISettings.DefaultTraceReasoningMaxChars;
            }
        }

        private void FlushReasoning()
        {
            if (_reasoningChars == 0) return;

            int chars = _reasoningChars;
            string text = Record.ContentRecorded
                ? AgentTurnTrace.ClipReasoning(
                    reasoning: Scrub(text: _reasoning.ToString()),
                    maxChars: ResolveReasoningMaxChars())
                : "";
            _journal.Update(change: () =>
            {
                Record.ReasoningChars = chars;
                Record.ReasoningText = text;
            });
        }

        /// <summary>
        /// Takes provider usage: input and output counts and the vendor counters (<see cref="LlmUsageCountKeys"/>).
        /// Repeated reports merge by the larger value per field, so a provider that splits or repeats usage counts once.
        /// </summary>
        public void RecordUsage(MEAI.UsageDetails usage)
        {
            if (usage == null) return;

            int prompt = Clamp(value: usage.InputTokenCount ?? 0);
            int output = Clamp(value: usage.OutputTokenCount ?? 0);
            int reasoning = LlmUsageCountKeys.ReasoningTokens(counts: usage.AdditionalCounts) ?? 0;
            (int cached, int written) = LlmUsageCountKeys.CacheTokens(counts: usage.AdditionalCounts);
            _journal.Update(change: () =>
            {
                Record.UsageReported = true;
                Record.PromptTokens = Math.Max(val1: Record.PromptTokens, val2: prompt);
                Record.OutputTokens = Math.Max(val1: Record.OutputTokens, val2: output);
                Record.ReasoningTokens = Math.Max(val1: Record.ReasoningTokens, val2: reasoning);
                Record.CachedTokens = Math.Max(val1: Record.CachedTokens, val2: cached);
                Record.CacheWriteTokens = Math.Max(val1: Record.CacheWriteTokens, val2: written);
            });
        }

        /// <summary>Ends the record as answered.</summary>
        public void Complete()
        {
            FlushReasoning();
            _journal.Finish(recorder: this, status: AgentRequestJournal.StatusOk, errorCode: "", error: "");
        }

        /// <summary>Ends the record as failed (or cancelled for a cancellation).</summary>
        public void Fail(Exception error)
        {
            bool cancelled = error is OperationCanceledException;
            FlushReasoning();
            _journal.Finish(recorder: this,
                status: cancelled ? AgentRequestJournal.StatusCancelled : AgentRequestJournal.StatusFailed,
                errorCode: error?.GetType().Name ?? "", error: error?.Message ?? "");
        }

        /// <summary>
        /// Ends a record whose reader stopped early: answered when the response had already finished, cancelled
        /// otherwise. No-op after another end.
        /// </summary>
        public void Abandon()
        {
            if (_sawFinish)
            {
                Complete();
                return;
            }

            FlushReasoning();
            _journal.Finish(recorder: this, status: AgentRequestJournal.StatusCancelled, errorCode: "",
                error: "the reader stopped before the response ended");
        }

        /// <summary>Estimates cost from provider totals and optional USD prices per million tokens.</summary>
        public static double? EstimateCostUsd(long input, long output, long reasoning, long cacheRead, long cacheWrite,
            double? inputPrice, double? outputPrice, double? cacheReadPrice, double? cacheWritePrice)
        {
            if (!inputPrice.HasValue && !outputPrice.HasValue && !cacheReadPrice.HasValue && !cacheWritePrice.HasValue)
                return null;
            // WHY: Older providers and saved rows can omit total input while still reporting a cache count.
            long uncached = Math.Max(val1: 0, val2: input - cacheRead - cacheWrite);
            cacheReadPrice ??= inputPrice;
            cacheWritePrice ??= inputPrice;
            if ((uncached > 0 && !inputPrice.HasValue) || (cacheRead > 0 && !cacheReadPrice.HasValue) ||
                (cacheWrite > 0 && !cacheWritePrice.HasValue) || ((output > 0 || reasoning > 0) && !outputPrice.HasValue))
                return null;
            return (uncached * (inputPrice ?? 0) + cacheRead * (cacheReadPrice ?? 0) +
                    cacheWrite * (cacheWritePrice ?? 0) + output * (outputPrice ?? 0)) / 1000000d;
        }

        private static int Clamp(long value)
        {
            if (value <= 0) return 0;

            return value > int.MaxValue ? int.MaxValue : (int)value;
        }
    }

    /// <summary>
    /// Reads provider usage counters from <c>UsageDetails.AdditionalCounts</c>, the one place reasoning and cache counts
    /// travel (MEAI 9.x has no typed field for them, and cache writes have none in any version). Keys are matched by
    /// name: every key with <c>cache</c> and <c>read</c>/<c>cached</c> is a read, with <c>write</c>/<c>creation</c>/
    /// <c>create</c> a write; matching keys are summed.
    /// </summary>
    public static class LlmUsageCountKeys
    {
        /// <summary>Reasoning tokens (<c>reasoning_tokens</c>, also nested as <c>*.reasoning_tokens</c>); null when absent.</summary>
        public static int? ReasoningTokens(IEnumerable<KeyValuePair<string, long>> counts)
        {
            if (counts == null) return null;

            foreach (KeyValuePair<string, long> count in counts)
                if (count.Key != null &&
                    (count.Key.Equals(value: "reasoning_tokens", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                     count.Key.EndsWith(value: ".reasoning_tokens", comparisonType: StringComparison.OrdinalIgnoreCase)))
                    return Clamp(value: count.Value);

            return null;
        }

        /// <summary>Prompt-cache reads and writes.</summary>
        public static (int CacheReadTokens, int CacheWriteTokens) CacheTokens(
            IEnumerable<KeyValuePair<string, long>> counts)
        {
            if (counts == null) return (0, 0);

            long cacheRead = 0;
            long cacheWrite = 0;
            long anthropicWriteDetails = 0;
            bool hasAnthropicWriteTotal = false;
            foreach (KeyValuePair<string, long> count in counts)
            {
                string key = count.Key;
                if (string.IsNullOrEmpty(value: key) ||
                    key.IndexOf(value: "cache", comparisonType: StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                bool isRead = key.IndexOf(value: "read", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                              key.IndexOf(value: "cached", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0;
                bool isWrite = key.IndexOf(value: "write", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                               key.IndexOf(value: "creation", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                               key.IndexOf(value: "create", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0;
                if (isRead) cacheRead += Math.Max(val1: 0, val2: count.Value);

                if (!isWrite) continue;
                if (key.StartsWith(value: "cache_creation.", comparisonType: StringComparison.Ordinal))
                    anthropicWriteDetails += Math.Max(val1: 0, val2: count.Value);
                else
                {
                    hasAnthropicWriteTotal |= key == "cache_creation_input_tokens";
                    cacheWrite += Math.Max(val1: 0, val2: count.Value);
                }
            }

            return (Clamp(value: cacheRead), Clamp(value: cacheWrite + (hasAnthropicWriteTotal ? 0 : anthropicWriteDetails)));
        }

        /// <summary>Estimates cost from provider totals and optional USD prices per million tokens.</summary>
        public static double? EstimateCostUsd(long input, long output, long reasoning, long cacheRead, long cacheWrite,
            double? inputPrice, double? outputPrice, double? cacheReadPrice, double? cacheWritePrice)
        {
            if (!inputPrice.HasValue && !outputPrice.HasValue && !cacheReadPrice.HasValue && !cacheWritePrice.HasValue)
                return null;
            // WHY: Older providers and saved rows can omit total input while still reporting a cache count.
            long uncached = Math.Max(val1: 0, val2: input - cacheRead - cacheWrite);
            cacheReadPrice ??= inputPrice;
            cacheWritePrice ??= inputPrice;
            if ((uncached > 0 && !inputPrice.HasValue) || (cacheRead > 0 && !cacheReadPrice.HasValue) ||
                (cacheWrite > 0 && !cacheWritePrice.HasValue) || ((output > 0 || reasoning > 0) && !outputPrice.HasValue))
                return null;
            return (uncached * (inputPrice ?? 0) + cacheRead * (cacheReadPrice ?? 0) +
                    cacheWrite * (cacheWritePrice ?? 0) + output * (outputPrice ?? 0)) / 1000000d;
        }

        private static int Clamp(long value)
        {
            if (value <= 0) return 0;

            return value > int.MaxValue ? int.MaxValue : (int)value;
        }
    }

    /// <summary>Turns the kept prompt parts of a request into the readable wire view.</summary>
    internal static class AgentRequestWireReader
    {
        public static AgentRequestWireView Read(IReadOnlyList<PromptPrefixPart> parts, long sequence, string memberKey,
            bool contentRecorded, ITokenEstimator estimator)
        {
            AgentRequestWireView view = new()
                { Sequence = sequence, MemberKey = memberKey ?? "", ContentRecorded = contentRecorded };
            string system = null;
            for (int index = 0; index < parts.Count; index++)
            {
                PromptPrefixPart part = parts[index: index];
                (string role, string text) = Readable(part: part);
                if (system == null && (role == "instructions" || role == "system" || role == "developer") &&
                    !part.Label.StartsWith(value: "tools", comparisonType: StringComparison.Ordinal))
                    system = text;

                view.Parts.Add(item: new AgentRequestWirePart
                {
                    Index = index,
                    Label = part.Label,
                    Role = role,
                    Bytes = Encoding.UTF8.GetByteCount(s: part.Text),
                    Characters = text.Length,
                    Tokens = estimator.EstimateText(text: part.Text),
                    Text = contentRecorded ? AgentSessionRedaction.Scrub(text: text) : null
                });
            }

            string prompt = system ?? "";
            view.SystemPromptCharacters = prompt.Length;
            view.SystemPromptTokens = estimator.EstimateText(text: prompt);
            view.SystemPrompt = contentRecorded && system != null ? AgentSessionRedaction.Scrub(text: prompt) : null;
            return view;
        }

        private static (string Role, string Text) Readable(PromptPrefixPart part)
        {
            string label = part.Label ?? "";
            if (label == "tools") return ("tools", ToolNames(json: part.Text));

            if (label == "instructions") return ("instructions", part.Text);

            int open = label.LastIndexOf(value: '(');
            int close = label.LastIndexOf(value: ')');
            string role = open >= 0 && close > open ? label.Substring(startIndex: open + 1, length: close - open - 1) : label;
            JObject item;
            try
            {
                item = JObject.Parse(json: part.Text);
            }
            catch (JsonException)
            {
                return (role, part.Text);
            }

            StringBuilder text = new();
            AppendContent(text: text, content: item[propertyName: "content"]);
            if (item[propertyName: "tool_calls"] is JArray calls)
                foreach (JToken call in calls)
                    AppendLine(text: text, line: "tool_call " + Child(token: call[key: "function"], key: "name") + " " +
                                                 Child(token: call[key: "function"], key: "arguments"));

            string type = item[propertyName: "type"]?.ToString() ?? "";
            if (type == "function_call")
                AppendLine(text: text, line: "function_call " + item[propertyName: "name"] + " " +
                                             item[propertyName: "arguments"]);
            else if (type == "function_call_output")
                AppendLine(text: text, line: item[propertyName: "output"]?.ToString() ?? "");

            return (role, text.ToString());
        }

        private static string Child(JToken token, string key)
        {
            return token is JObject json ? json[propertyName: key]?.ToString() : null;
        }

        private static void AppendContent(StringBuilder text, JToken content)
        {
            if (content == null || content.Type == JTokenType.Null) return;

            if (content.Type == JTokenType.String)
            {
                AppendLine(text: text, line: content.ToString());
                return;
            }

            if (content is not JArray items) return;

            foreach (JToken item in items)
            {
                string piece = item[key: "text"]?.ToString();
                if (piece != null) AppendLine(text: text, line: piece);
                else if (item[key: "type"] != null) AppendLine(text: text, line: "[" + item[key: "type"] + "]");
            }
        }

        private static void AppendLine(StringBuilder text, string line)
        {
            if (text.Length > 0) text.Append(value: '\n');
            text.Append(value: line);
        }

        private static string ToolNames(string json)
        {
            try
            {
                JArray tools = JArray.Parse(json: json);
                List<string> names = new();
                foreach (JToken tool in tools)
                {
                    string name = Child(token: tool[key: "function"], key: "name") ?? tool[key: "name"]?.ToString();
                    if (!string.IsNullOrEmpty(value: name)) names.Add(item: name);
                }

                return names.Count + " tools: " + string.Join(separator: ", ", values: names);
            }
            catch (JsonException)
            {
                return "tools";
            }
        }
    }
}
