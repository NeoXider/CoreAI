using System;
using System.Collections.Generic;
using System.Globalization;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// Read-only queries over a running game's agent sessions for code and tools (the MCP <c>agent_session</c> tool is a
    /// thin adapter over it): <see cref="List"/> roles, agents, sessions and members; <see cref="Get"/> one role's
    /// <see cref="AgentSessionSnapshot"/> as JSON with sections and paging; <see cref="Stats"/> a compact per-request
    /// usage and cache table. Output is bounded (<see cref="MaxOutputChars"/>) and passes
    /// <see cref="AgentSessionRedaction"/>; message text is included only while <see cref="ContentEnabled"/>.
    /// </summary>
    public sealed class AgentSessionDiagnostics
    {
        /// <summary>Default bound of one answer, in characters.</summary>
        public const int DefaultMaxOutputChars = 60000;

        /// <summary>Default requests of <see cref="Stats"/>.</summary>
        public const int DefaultStatsRows = 20;

        /// <summary>Largest <c>last</c> of <see cref="Stats"/>.</summary>
        public const int MaxStatsRows = 200;

        private static readonly string[] StatsColumns =
        {
            "seq", "role", "member", "api", "stream", "status", "prompt", "cached", "hit", "write", "out", "reason",
            "ttfe_ms", "ttft_ms", "total_ms", "effort_sent", "common_bytes", "diff_at", "cost_usd"
        };

        /// <summary>Creates the queries over <paramref name="inspector"/> and the services it carries.</summary>
        public AgentSessionDiagnostics(AgentSessionInspector inspector)
        {
            Inspector = inspector ?? throw new ArgumentNullException(paramName: nameof(inspector));
        }

        /// <summary>The inspector whose journal, jobs and sessions are read.</summary>
        public AgentSessionInspector Inspector { get; }

        /// <summary>
        /// The privacy setting text follows when <see cref="IncludeContent"/> is null, read at every query (the host
        /// passes its input-logging switch, <c>LogLlmInput</c>); null allows text.
        /// </summary>
        public Func<bool> ContentAllowed { get; set; }

        /// <summary>Overrides <see cref="ContentAllowed"/>: false writes sizes only, true includes text; null follows it.</summary>
        public bool? IncludeContent { get; set; }

        /// <summary>Bound of one answer in characters; a larger one is re-rendered smaller (at least 4,000).</summary>
        public int MaxOutputChars { get; set; } = DefaultMaxOutputChars;

        /// <summary>True when answers may carry prompt and message text.</summary>
        public bool ContentEnabled => IncludeContent ?? ContentAllowed?.Invoke() ?? true;

        /// <summary>
        /// Runs one MCP-shaped call: <c>action</c> <c>list</c> (default), <c>get</c> or <c>stats</c>, with the arguments
        /// <c>role</c>, <c>member</c>, <c>parts</c>, <c>content</c>, <c>full</c>, <c>clip</c>, <c>system_chars</c>,
        /// <c>history_offset</c>, <c>history_limit</c>, <c>requests</c>, <c>last</c> and <c>format</c>.
        /// </summary>
        public JObject Invoke(JObject arguments)
        {
            JObject args = arguments ?? new JObject();
            string action = (Text(args: args, key: "action") ?? "list").Trim().ToLowerInvariant();
            try
            {
                switch (action)
                {
                    case "list":
                        return List();
                    case "get":
                        return Get(roleId: Text(args: args, key: "role"), options: OptionsFrom(args: args),
                            member: Text(args: args, key: "member"));
                    case "stats":
                        return Stats(roleId: Text(args: args, key: "role"), member: Text(args: args, key: "member"),
                            last: Int(args: args, key: "last", fallback: DefaultStatsRows),
                            asText: string.Equals(a: Text(args: args, key: "format"), b: "text",
                                comparisonType: StringComparison.OrdinalIgnoreCase));
                    default:
                        return Failure(message: "Unknown action '" + action + "'. Use list, get or stats.");
                }
            }
            catch (Exception exception)
            {
                return Failure(message: AgentSessionRedaction.Scrub(text: exception.Message));
            }
        }

        /// <summary>Roles, the agents the journal saw, orchestrator sessions with their members, and job counts.</summary>
        public JObject List()
        {
            AgentRequestJournal journal = Inspector.RequestJournal;
            IReadOnlyList<AgentRequestJournalMember> agents = journal?.Members() ?? Array.Empty<AgentRequestJournalMember>();
            Dictionary<string, (int Requests, long LastSequence)> leadActivity = new(comparer: StringComparer.Ordinal);
            JArray agentRows = new();
            foreach (AgentRequestJournalMember agent in agents)
            {
                if (agent.IsLead)
                {
                    leadActivity.TryGetValue(key: agent.RoleId, value: out (int Requests, long LastSequence) known);
                    leadActivity[key: agent.RoleId] = (known.Requests + agent.Totals.Requests,
                        Math.Max(val1: known.LastSequence, val2: agent.LastSequence));
                }

                agentRows.Add(item: new JObject
                {
                    [propertyName: "key"] = agent.Key,
                    [propertyName: "role_id"] = agent.RoleId,
                    [propertyName: "session"] = agent.SessionKey,
                    [propertyName: "path"] = new JArray(content: ToArray(values: agent.MemberPath)),
                    [propertyName: "name"] = agent.Name,
                    [propertyName: "lead"] = agent.IsLead,
                    [propertyName: "lead_role_id"] = agent.LeadRoleId,
                    [propertyName: "requests"] = agent.Totals.Requests,
                    [propertyName: "kept"] = agent.KeptRequests,
                    [propertyName: "last_seq"] = agent.LastSequence,
                    [propertyName: "last_trace_id"] = agent.LastTraceId
                });
            }

            List<string> roleIds = new(collection: Inspector.GetKnownRoleIds());
            foreach (string role in leadActivity.Keys)
                if (!roleIds.Contains(item: role))
                    roleIds.Add(item: role);

            JArray roles = new();
            foreach (string role in roleIds)
            {
                leadActivity.TryGetValue(key: role, value: out (int Requests, long LastSequence) activity);
                roles.Add(item: new JObject
                {
                    [propertyName: "role_id"] = role,
                    [propertyName: "requests"] = activity.Requests,
                    [propertyName: "last_seq"] = activity.LastSequence
                });
            }

            JObject result = new()
            {
                [propertyName: "success"] = true,
                [propertyName: "roles"] = roles,
                [propertyName: "agents"] = agentRows,
                [propertyName: "sessions"] = Sessions(sessions: Inspector.OrchestratorSessions),
                [propertyName: "jobs"] = JobCounts(registry: Inspector.ToolJobs),
                [propertyName: "journal"] = Journal(journal: journal),
                [propertyName: "content"] = ContentEnabled ? "included" : "sizes_only"
            };
            return Bound(result: result, shrink: null);
        }

        /// <summary>
        /// One role's snapshot as <see cref="AgentSessionJson"/>; the most recently active lead role when
        /// <paramref name="roleId"/> is empty. <paramref name="member"/> (a key or a name) keeps only that sub-agent.
        /// </summary>
        public JObject Get(string roleId, AgentSessionJsonOptions options = null, string member = null)
        {
            AgentSessionJsonOptions o = options?.Copy() ?? new AgentSessionJsonOptions();
            bool askedContent = o.IncludeContent;
            o.IncludeContent = askedContent && ContentEnabled;
            string role = string.IsNullOrWhiteSpace(value: roleId) ? LatestLeadRole() : roleId.Trim();
            AgentSessionSnapshot snapshot = Inspector.Inspect(roleId: role);
            if (!string.IsNullOrWhiteSpace(value: member))
            {
                string wanted = member.Trim();
                snapshot.SubAgents.RemoveAll(match: candidate =>
                    !string.Equals(a: candidate.Key, b: wanted, comparisonType: StringComparison.Ordinal) &&
                    !string.Equals(a: candidate.Name, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase));
            }

            JObject result = Render(snapshot: snapshot, options: o, askedContent: askedContent);
            string full = result.ToString(formatting: Formatting.None);
            if (full.Length <= Limit()) return result;

            AgentSessionJsonOptions smaller = Shrink(options: o);
            result = Render(snapshot: snapshot, options: smaller, askedContent: askedContent);
            result[propertyName: "truncated"] = true;
            result[propertyName: "note"] =
                "The answer was larger than " + Limit() + " characters and was re-rendered with smaller pages and " +
                "clipped texts. Ask for fewer parts, a history page, or full=false.";
            if (result.ToString(formatting: Formatting.None).Length <= Limit()) return result;

            smaller.IncludeContent = false;
            result = Render(snapshot: snapshot, options: smaller, askedContent: askedContent);
            result[propertyName: "truncated"] = true;
            result[propertyName: "note"] = "Too large even when clipped: sizes only. Ask for fewer parts.";
            return Bound(result: result, shrink: null);
        }

        /// <summary>
        /// The latest <paramref name="last"/> requests as a compact table (columns and rows, or text), per-agent totals
        /// and every cache-miss explanation; all roles when <paramref name="roleId"/> is empty, one agent when
        /// <paramref name="member"/> (a key or a name) is given.
        /// </summary>
        public JObject Stats(string roleId = null, string member = null, int last = DefaultStatsRows,
            bool asText = false)
        {
            AgentRequestJournal journal = Inspector.RequestJournal;
            if (journal == null)
                return Failure(message: "No request journal is registered (AiOrchestrator.RequestJournal is null).");

            int rows = last <= 0 ? DefaultStatsRows : Math.Min(val1: last, val2: MaxStatsRows);
            string role = string.IsNullOrWhiteSpace(value: roleId) ? null : roleId.Trim();
            string wanted = string.IsNullOrWhiteSpace(value: member) ? null : member.Trim();
            List<AgentRequestRecord> records = new();
            foreach (AgentRequestRecord record in journal.Recent(max: 0, roleId: role, withSubAgents: true))
                if (wanted == null || string.Equals(a: record.MemberKey, b: wanted, comparisonType: StringComparison.Ordinal) ||
                    string.Equals(a: record.MemberName, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                    records.Add(item: record);

            if (records.Count > rows) records.RemoveRange(index: 0, count: records.Count - rows);

            bool content = ContentEnabled;
            List<IReadOnlyList<string>> table = new();
            JArray misses = new();
            foreach (AgentRequestRecord record in records)
            {
                table.Add(item: Row(record: record));
                if (record.Prefix != null && !record.Prefix.ExtendsPrevious)
                    misses.Add(item: record.MemberName + " (" + record.RoleId + ") " +
                                     record.Prefix.Describe(includeExcerpts: content && record.ContentRecorded));
            }

            JArray totals = new();
            foreach (AgentRequestJournalMember agent in journal.Members())
            {
                if (wanted != null && !string.Equals(a: agent.Key, b: wanted, comparisonType: StringComparison.Ordinal) &&
                    !string.Equals(a: agent.Name, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                    continue;

                if (role != null && !string.Equals(a: agent.IsLead ? agent.RoleId : agent.LeadRoleId, b: role,
                        comparisonType: StringComparison.Ordinal))
                    continue;

                JObject row = (JObject)AgentSessionJson.Totals(totals: agent.Totals);
                row.AddFirst(content: new JProperty(name: "member", content: agent.Name));
                row.AddFirst(content: new JProperty(name: "role_id", content: agent.RoleId));
                row.AddFirst(content: new JProperty(name: "key", content: agent.Key));
                totals.Add(item: row);
            }

            JObject result = new() { [propertyName: "success"] = true };
            if (asText)
            {
                result[propertyName: "table"] = AgentSessionJson.Table(columns: StatsColumns, rows: table);
            }
            else
            {
                result[propertyName: "columns"] = new JArray(content: StatsColumns);
                JArray rowArray = new();
                foreach (IReadOnlyList<string> row in table) rowArray.Add(item: new JArray(content: ToArray(values: row)));
                result[propertyName: "rows"] = rowArray;
            }

            result[propertyName: "totals"] = totals;
            result[propertyName: "misses"] = misses;
            result[propertyName: "content"] = content ? "included" : "sizes_only";
            return Bound(result: result, shrink: "rows");
        }

        private JObject Render(AgentSessionSnapshot snapshot, AgentSessionJsonOptions options, bool askedContent)
        {
            JObject json = AgentSessionJson.Write(snapshot: snapshot, options: options);
            json.AddFirst(content: new JProperty(name: "success", content: true));
            if (askedContent && !options.IncludeContent && !ContentEnabled)
                json[propertyName: "content_note"] =
                    "Message and prompt text is hidden by the privacy setting (input logging is off); sizes remain.";
            return json;
        }

        private static AgentSessionJsonOptions Shrink(AgentSessionJsonOptions options)
        {
            return new AgentSessionJsonOptions
            {
                IncludeContent = options.IncludeContent,
                Full = false,
                ClipChars = Math.Min(val1: options.ClipChars <= 0 ? 120 : options.ClipChars, val2: 120),
                SystemPromptChars = 4000,
                HistoryOffset = options.HistoryOffset,
                HistoryLimit = Math.Min(val1: options.HistoryLimit <= 0 ? 10 : options.HistoryLimit, val2: 10),
                RequestLimit = Math.Min(val1: options.RequestLimit <= 0 ? 5 : options.RequestLimit, val2: 5),
                Sections = options.Sections,
                MemberHistory = false
            };
        }

        private JObject Bound(JObject result, string shrink)
        {
            if (result.ToString(formatting: Formatting.None).Length <= Limit()) return result;

            if (shrink != null && result[propertyName: shrink] is JArray array)
                while (array.Count > 1 && result.ToString(formatting: Formatting.None).Length > Limit())
                    array.RemoveAt(index: 0);

            result[propertyName: "truncated"] = true;
            if (result.ToString(formatting: Formatting.None).Length <= Limit()) return result;

            return new JObject
            {
                [propertyName: "success"] = true,
                [propertyName: "truncated"] = true,
                [propertyName: "note"] = "The answer exceeded " + Limit() + " characters. Narrow it with role, " +
                                         "member, parts or last."
            };
        }

        private int Limit()
        {
            return Math.Max(val1: 4000, val2: MaxOutputChars);
        }

        private string LatestLeadRole()
        {
            AgentRequestJournal journal = Inspector.RequestJournal;
            AgentRequestJournalMember latest = null;
            if (journal != null)
                foreach (AgentRequestJournalMember agent in journal.Members())
                    if (agent.IsLead && (latest == null || agent.LastSequence > latest.LastSequence))
                        latest = agent;

            return latest?.RoleId ?? BuiltInAgentRoleIds.Agent;
        }

        private static IReadOnlyList<string> Row(AgentRequestRecord record)
        {
            AgentRequestPrefix prefix = record.Prefix;
            string diffAt = prefix == null
                ? "first"
                : prefix.ExtendsPrevious
                    ? "appends"
                    : prefix.PartLabel + " L" + prefix.Line.ToString(provider: CultureInfo.InvariantCulture) + ":" +
                      prefix.Column.ToString(provider: CultureInfo.InvariantCulture);
            return new[]
            {
                record.Sequence.ToString(provider: CultureInfo.InvariantCulture),
                record.RoleId,
                record.MemberName,
                record.ApiSurface,
                record.Streaming ? "sse" : "json",
                record.Status,
                record.PromptTokens.ToString(provider: CultureInfo.InvariantCulture),
                record.CachedTokens.ToString(provider: CultureInfo.InvariantCulture),
                record.CacheHitRate.HasValue
                    ? Math.Round(a: record.CacheHitRate.Value * 100d).ToString(provider: CultureInfo.InvariantCulture) + "%"
                    : "-",
                record.CacheWriteTokens.ToString(provider: CultureInfo.InvariantCulture),
                record.OutputTokens.ToString(provider: CultureInfo.InvariantCulture),
                record.ReasoningTokens.ToString(provider: CultureInfo.InvariantCulture),
                Ms(value: record.TimeToFirstEventMs),
                Ms(value: record.TimeToFirstTextMs),
                Ms(value: record.TotalMs),
                record.EffortSent,
                prefix == null ? "-" : prefix.CommonBytes.ToString(provider: CultureInfo.InvariantCulture),
                diffAt,
                record.CostUsd.HasValue
                    ? record.CostUsd.Value.ToString(format: "0.######", provider: CultureInfo.InvariantCulture)
                    : "-"
            };
        }

        private static string Ms(double? value)
        {
            return value.HasValue
                ? Math.Round(a: value.Value).ToString(provider: CultureInfo.InvariantCulture)
                : "-";
        }

        private static JArray Sessions(OrchestratorSessionRegistry sessions)
        {
            JArray rows = new();
            if (sessions == null) return rows;

            foreach (OrchestratorSession session in sessions.Sessions)
            {
                JArray members = new();
                IReadOnlyList<SubAgentMemberSnapshot> team = session?.Team?.Snapshot();
                if (team != null)
                    foreach (SubAgentMemberSnapshot member in team)
                        members.Add(item: new JObject
                        {
                            [propertyName: "name"] = member.Name,
                            [propertyName: "sub_agent_id"] = member.SubAgentId,
                            [propertyName: "label"] = member.Label,
                            [propertyName: "state"] = member.State.ToString().ToLowerInvariant(),
                            [propertyName: "turns"] = member.Turns,
                            [propertyName: "steps"] = member.Steps,
                            [propertyName: "trace_id"] = member.TraceId
                        });

                rows.Add(item: new JObject
                {
                    [propertyName: "conversation"] = session?.ConversationId ?? "",
                    [propertyName: "style"] = session?.Options?.Style.ToString().ToLowerInvariant() ?? "",
                    [propertyName: "members"] = members
                });
            }

            return rows;
        }

        private static JToken JobCounts(ToolJobRegistry registry)
        {
            if (registry == null) return JValue.CreateNull();

            IReadOnlyList<ToolJobSnapshot> jobs = registry.ListAll();
            int running = 0;
            foreach (ToolJobSnapshot job in jobs)
                if (!job.IsOver)
                    running++;

            return new JObject { [propertyName: "kept"] = jobs.Count, [propertyName: "running"] = running };
        }

        private static JToken Journal(AgentRequestJournal journal)
        {
            if (journal == null) return JValue.CreateNull();

            return new JObject
            {
                [propertyName: "enabled"] = journal.Enabled,
                [propertyName: "record_content"] = journal.RecordContent,
                [propertyName: "capacity_per_member"] = journal.CapacityPerMember,
                [propertyName: "max_members"] = journal.MaxMembers
            };
        }

        private static AgentSessionJsonOptions OptionsFrom(JObject args)
        {
            bool full = Bool(args: args, key: "full", fallback: false);
            string member = Text(args: args, key: "member");
            AgentSessionJsonOptions options = new()
            {
                IncludeContent = Bool(args: args, key: "content", fallback: true),
                Full = full,
                ClipChars = Math.Min(val1: Math.Max(val1: 0, val2: Int(args: args, key: "clip",
                    fallback: AgentSessionJsonOptions.DefaultClipChars)), val2: 20000),
                SystemPromptChars = Math.Max(val1: 0, val2: Int(args: args, key: "system_chars", fallback: 0)),
                HistoryOffset = Math.Max(val1: 0, val2: Int(args: args, key: "history_offset", fallback: 0)),
                HistoryLimit = Math.Min(val1: Math.Max(val1: 1, val2: Int(args: args, key: "history_limit", fallback: 20)),
                    val2: 200),
                RequestLimit = Math.Min(val1: Math.Max(val1: 1, val2: Int(args: args, key: "requests", fallback: 10)),
                    val2: MaxStatsRows),
                MemberHistory = full || !string.IsNullOrWhiteSpace(value: member)
            };
            List<string> parts = Parts(token: args[propertyName: "parts"]);
            if (parts.Count > 0) options.Sections = parts;
            return options;
        }

        private static List<string> Parts(JToken token)
        {
            List<string> parts = new();
            if (token is JArray array)
            {
                foreach (JToken item in array)
                    if (item.Type == JTokenType.String && item.ToString().Trim().Length > 0)
                        parts.Add(item: item.ToString().Trim());
            }
            else if (token != null && token.Type == JTokenType.String)
            {
                foreach (string part in token.ToString().Split(separator: ','))
                    if (part.Trim().Length > 0)
                        parts.Add(item: part.Trim());
            }

            return parts;
        }

        private static string Text(JObject args, string key)
        {
            JToken token = args[propertyName: key];
            return token == null || token.Type == JTokenType.Null ? null : token.ToString();
        }

        private static int Int(JObject args, string key, int fallback)
        {
            JToken token = args[propertyName: key];
            if (token == null) return fallback;

            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
                return (int)Math.Max(val1: int.MinValue, val2: Math.Min(val1: int.MaxValue, val2: token.Value<double>()));

            return int.TryParse(s: token.ToString(), style: NumberStyles.Integer, provider: CultureInfo.InvariantCulture,
                result: out int parsed)
                ? parsed
                : fallback;
        }

        private static bool Bool(JObject args, string key, bool fallback)
        {
            JToken token = args[propertyName: key];
            if (token == null) return fallback;

            if (token.Type == JTokenType.Boolean) return token.Value<bool>();

            return bool.TryParse(value: token.ToString(), result: out bool parsed) ? parsed : fallback;
        }

        private static object[] ToArray(IReadOnlyList<string> values)
        {
            object[] items = new object[values?.Count ?? 0];
            for (int i = 0; i < items.Length; i++) items[i] = values[index: i];
            return items;
        }

        private static JObject Failure(string message)
        {
            return new JObject { [propertyName: "success"] = false, [propertyName: "message"] = message };
        }
    }
}
