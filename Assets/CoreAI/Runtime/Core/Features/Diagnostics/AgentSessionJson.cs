using System;
using System.Collections.Generic;
using System.Text;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;

namespace CoreAI.Diagnostics
{
    /// <summary>What <see cref="AgentSessionJson.Write"/> includes. Every option applies to the next call.</summary>
    public sealed class AgentSessionJsonOptions
    {
        /// <summary>Every section name, in output order.</summary>
        public static readonly string[] AllSections =
        {
            "config", "system", "tools", "skills", "history", "budget", "context", "requests", "totals", "members",
            "jobs", "notes"
        };

        /// <summary>Default characters of one message, description or excerpt.</summary>
        public const int DefaultClipChars = 400;

        /// <summary>
        /// False writes sizes only: no prompt, message, description or excerpt text. A record whose endpoint had input
        /// logging off is written without text either way.
        /// </summary>
        public bool IncludeContent { get; set; } = true;

        /// <summary>True writes every text whole (no clipping).</summary>
        public bool Full { get; set; }

        /// <summary>Characters kept of one message, tool description or job result (0 keeps all).</summary>
        public int ClipChars { get; set; } = DefaultClipChars;

        /// <summary>Characters kept of the system prompt (0 keeps all).</summary>
        public int SystemPromptChars { get; set; }

        /// <summary>First message of each history list.</summary>
        public int HistoryOffset { get; set; }

        /// <summary>Messages of each history list (0 writes all).</summary>
        public int HistoryLimit { get; set; } = 50;

        /// <summary>Latest requests written per agent (0 writes all kept).</summary>
        public int RequestLimit { get; set; } = 20;

        /// <summary>Sections to write (names from <see cref="AllSections"/>); null or empty writes all.</summary>
        public ICollection<string> Sections { get; set; }

        /// <summary>Indented output for a person.</summary>
        public bool Indented { get; set; }

        /// <summary>
        /// True writes each sub-agent's system prompt and message history as sent (paged and clipped like the lead's);
        /// false writes their sizes only.
        /// </summary>
        public bool MemberHistory { get; set; } = true;

        /// <summary>A copy, so a caller's options are never changed by a query.</summary>
        public AgentSessionJsonOptions Copy()
        {
            AgentSessionJsonOptions copy = (AgentSessionJsonOptions)MemberwiseClone();
            copy.Sections = Sections == null ? null : new List<string>(collection: Sections);
            return copy;
        }

        internal bool Has(string section)
        {
            if (Sections == null || Sections.Count == 0) return true;

            foreach (string name in Sections)
                if (string.Equals(a: name?.Trim(), b: section, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        internal int Clip => Full ? 0 : Math.Max(val1: 0, val2: ClipChars);

        internal int SystemClip => Full ? 0 : Math.Max(val1: 0, val2: SystemPromptChars);
    }

    /// <summary>
    /// The machine-readable form of an <see cref="AgentSessionSnapshot"/>: snake_case field names that stay stable
    /// within <see cref="Schema"/> (a renamed or removed field bumps it). Field list: <c>AGENT_SESSION_INSPECTOR.md</c>.
    /// Texts pass <see cref="AgentSessionRedaction"/>; keys and headers are never part of a snapshot.
    /// </summary>
    public static class AgentSessionJson
    {
        /// <summary>Schema id written as <c>schema</c>.</summary>
        public const string Schema = "coreai.agent_session/1";

        private static readonly ITokenEstimator Estimator = new HeuristicTokenEstimator();

        /// <summary>Writes <paramref name="snapshot"/>.</summary>
        public static JObject Write(AgentSessionSnapshot snapshot, AgentSessionJsonOptions options = null)
        {
            if (snapshot == null) throw new ArgumentNullException(paramName: nameof(snapshot));

            AgentSessionJsonOptions o = options ?? new AgentSessionJsonOptions();
            JObject json = new()
            {
                [propertyName: "schema"] = Schema,
                [propertyName: "role_id"] = snapshot.RoleId ?? "",
                [propertyName: "mode"] = new JObject
                {
                    [propertyName: "snapshot"] = string.IsNullOrEmpty(value: snapshot.Mode) ? "live" : snapshot.Mode,
                    [propertyName: "orchestration"] = snapshot.OrchestrationMode ?? "off"
                },
                [propertyName: "source"] = snapshot.SnapshotSource ?? "",
                [propertyName: "explicit_role"] = snapshot.RoleIsExplicitlyConfigured,
                [propertyName: "content"] = o.IncludeContent ? "included" : "sizes_only"
            };

            if (o.Has(section: "config")) json[propertyName: "role_config"] = RoleConfig(config: snapshot.RoleConfig);
            if (o.Has(section: "system")) json[propertyName: "system_prompt"] = SystemPrompt(snapshot: snapshot, o: o);
            if (o.Has(section: "tools")) json[propertyName: "tools"] = Tools(snapshot: snapshot, o: o);
            if (o.Has(section: "skills")) json[propertyName: "skills"] = Skills(snapshot: snapshot, o: o);
            if (o.Has(section: "history")) json[propertyName: "history"] = History(snapshot: snapshot, o: o);
            if (o.Has(section: "budget")) json[propertyName: "budget"] = Budget(budget: snapshot.Budget);
            if (o.Has(section: "context"))
            {
                json[propertyName: "context_report"] = ContextReport(report: snapshot.ContextReport);
                json[propertyName: "last_request"] = WireParts(view: snapshot.LastRequest);
            }

            if (o.Has(section: "requests"))
                json[propertyName: "requests"] = Requests(records: snapshot.Requests, o: o);
            if (o.Has(section: "totals")) json[propertyName: "totals"] = Totals(totals: snapshot.RequestTotals);
            if (o.Has(section: "members")) json[propertyName: "members"] = Members(snapshot: snapshot, o: o);
            if (o.Has(section: "jobs")) json[propertyName: "jobs"] = Jobs(jobs: snapshot.Jobs, o: o);
            if (o.Has(section: "notes")) json[propertyName: "notes"] = new JArray(content: snapshot.Notes.ToArray());

            return json;
        }

        /// <summary>One request record; text (prefix excerpts) only when <paramref name="includeContent"/> and recorded.</summary>
        public static JObject Request(AgentRequestRecord record, bool includeContent = true)
        {
            if (record == null) return new JObject();

            bool content = includeContent && record.ContentRecorded;
            JObject json = new()
            {
                [propertyName: "seq"] = record.Sequence,
                [propertyName: "member_seq"] = record.MemberSequence,
                [propertyName: "role_id"] = record.RoleId,
                [propertyName: "member"] = record.MemberName,
                [propertyName: "member_key"] = record.MemberKey,
                [propertyName: "session"] = record.SessionKey,
                [propertyName: "trace_id"] = record.TraceId,
                [propertyName: "endpoint"] = record.EndpointId,
                [propertyName: "model"] = record.Model,
                [propertyName: "api"] = record.ApiSurface,
                [propertyName: "streaming"] = record.Streaming,
                [propertyName: "attempts"] = record.Attempts,
                [propertyName: "status"] = record.Status,
                [propertyName: "started_unix_ms"] = record.StartedUnixMs,
                [propertyName: "ttfe_ms"] = Number(value: record.TimeToFirstEventMs),
                [propertyName: "ttft_ms"] = Number(value: record.TimeToFirstTextMs),
                [propertyName: "total_ms"] = Number(value: record.TotalMs),
                [propertyName: "effort"] = new JObject
                {
                    [propertyName: "requested"] = record.EffortRequested,
                    [propertyName: "resolved"] = record.EffortResolved,
                    [propertyName: "sent"] = record.EffortSent
                },
                [propertyName: "usage"] = new JObject
                {
                    [propertyName: "reported"] = record.UsageReported,
                    [propertyName: "prompt"] = record.PromptTokens,
                    [propertyName: "output"] = record.OutputTokens,
                    [propertyName: "reasoning"] = record.ReasoningTokens,
                    [propertyName: "cached"] = record.CachedTokens,
                    [propertyName: "cache_write"] = record.CacheWriteTokens,
                    [propertyName: "cache_hit_rate"] = Rate(value: record.CacheHitRate)
                },
                [propertyName: "cost_usd"] = Money(value: record.CostUsd),
                [propertyName: "body_bytes"] = record.BodyBytes,
                [propertyName: "body_tokens"] = record.BodyTokens,
                [propertyName: "parts"] = record.PartCount,
                [propertyName: "prefix"] = Prefix(prefix: record.Prefix, content: content)
            };
            if (record.Error.Length > 0 || record.ErrorCode.Length > 0)
            {
                json[propertyName: "error_code"] = record.ErrorCode;
                // WHY: a provider error may quote the prompt back, so it is text like any other.
                json[propertyName: "error"] = content ? record.Error : "(" + record.Error.Length + " chars)";
            }

            if (record.ReasoningChars > 0)
            {
                // WHY separate from the answer: reasoning is diagnostics only and never goes back to the model.
                json[propertyName: "reasoning_chars"] = record.ReasoningChars;
                if (content && record.ReasoningText.Length > 0)
                    json[propertyName: "reasoning_text"] = record.ReasoningText;
            }

            if (record.LeadTraceId.Length > 0)
            {
                json[propertyName: "lead_trace_id"] = record.LeadTraceId;
                json[propertyName: "lead_role_id"] = record.LeadRoleId;
            }

            return json;
        }

        /// <summary>Totals of an agent; null when there are none.</summary>
        public static JToken Totals(AgentRequestTotals totals)
        {
            if (totals == null) return JValue.CreateNull();

            return new JObject
            {
                [propertyName: "requests"] = totals.Requests,
                [propertyName: "ok"] = totals.Succeeded,
                [propertyName: "failed"] = totals.Failed,
                [propertyName: "with_usage"] = totals.WithUsage,
                [propertyName: "prompt_tokens"] = totals.PromptTokens,
                [propertyName: "output_tokens"] = totals.OutputTokens,
                [propertyName: "reasoning_tokens"] = totals.ReasoningTokens,
                [propertyName: "cached_tokens"] = totals.CachedTokens,
                [propertyName: "cache_write_tokens"] = totals.CacheWriteTokens,
                [propertyName: "cache_hit_rate"] = Rate(value: totals.CacheHitRate),
                [propertyName: "cost_usd"] = Math.Round(value: totals.CostUsd, digits: 6),
                [propertyName: "unpriced"] = totals.Unpriced,
                [propertyName: "avg_ttfe_ms"] = Number(value: totals.AverageTimeToFirstEventMs),
                [propertyName: "last_ttfe_ms"] = Number(value: totals.LastTimeToFirstEventMs)
            };
        }

        /// <summary>The prefix comparison of a request; null for an agent's first request.</summary>
        public static JToken Prefix(AgentRequestPrefix prefix, bool content)
        {
            if (prefix == null) return JValue.CreateNull();

            JObject json = new()
            {
                [propertyName: "compared_to_seq"] = prefix.ComparedToSequence,
                [propertyName: "compared_to"] = prefix.ComparedToMemberSequence,
                [propertyName: "common_bytes"] = prefix.CommonBytes,
                [propertyName: "common_tokens"] = prefix.CommonTokens,
                [propertyName: "previous_bytes"] = prefix.PreviousBytes,
                [propertyName: "next_bytes"] = prefix.NextBytes,
                [propertyName: "extends_previous"] = prefix.ExtendsPrevious,
                [propertyName: "part_index"] = prefix.PartIndex,
                [propertyName: "part"] = prefix.PartLabel,
                [propertyName: "line"] = prefix.Line,
                [propertyName: "column"] = prefix.Column,
                [propertyName: "explanation"] = prefix.Describe(includeExcerpts: content)
            };
            if (content && !prefix.ExtendsPrevious)
            {
                json[propertyName: "before"] = prefix.PreviousExcerpt;
                json[propertyName: "after"] = prefix.NextExcerpt;
            }

            return json;
        }

        /// <summary>The latest request's parts as sent: label, role and sizes, no text.</summary>
        public static JToken WireParts(AgentRequestWireView view)
        {
            if (view == null) return JValue.CreateNull();

            JArray parts = new();
            int bytes = 0;
            int tokens = 0;
            foreach (AgentRequestWirePart part in view.Parts)
            {
                bytes += part.Bytes;
                tokens += part.Tokens;
                parts.Add(item: new JObject
                {
                    [propertyName: "index"] = part.Index,
                    [propertyName: "label"] = part.Label,
                    [propertyName: "role"] = part.Role,
                    [propertyName: "bytes"] = part.Bytes,
                    [propertyName: "tokens"] = part.Tokens
                });
            }

            return new JObject
            {
                [propertyName: "seq"] = view.Sequence,
                [propertyName: "member_key"] = view.MemberKey,
                [propertyName: "bytes"] = bytes,
                [propertyName: "tokens"] = tokens,
                [propertyName: "parts"] = parts
            };
        }

        private static JObject RoleConfig(AgentSessionRoleConfigSnapshot config)
        {
            return new JObject
            {
                [propertyName: "with_chat_history"] = config.WithChatHistory,
                [propertyName: "persist_chat_history"] = config.PersistChatHistory,
                [propertyName: "context_tokens"] = config.ContextTokens,
                [propertyName: "max_chat_history_messages"] = config.MaxChatHistoryMessages,
                [propertyName: "max_output_tokens"] = config.MaxOutputTokens.HasValue
                    ? new JValue(value: config.MaxOutputTokens.Value)
                    : JValue.CreateNull(),
                [propertyName: "temperature"] = config.Temperature.HasValue
                    ? new JValue(value: Math.Round(value: config.Temperature.Value, digits: 3))
                    : JValue.CreateNull(),
                [propertyName: "use_memory_tool"] = config.UseMemoryTool,
                [propertyName: "tool_result_memory"] = config.ToolResultMemory.ToString(),
                [propertyName: "use_llm_context_compaction"] = config.UseLlmContextCompaction,
                [propertyName: "allow_duplicate_tool_calls"] = config.AllowDuplicateToolCalls.HasValue
                    ? new JValue(value: config.AllowDuplicateToolCalls.Value)
                    : JValue.CreateNull()
            };
        }

        private static JObject SystemPrompt(AgentSessionSnapshot snapshot, AgentSessionJsonOptions o)
        {
            AgentRequestWireView sent = snapshot.LastRequest;
            string composed = snapshot.ResolvedSystemPromptFinalEstimate ?? "";
            bool fromRequest = sent != null && sent.SystemPromptCharacters > 0;
            JObject json = new()
            {
                [propertyName: "source"] = fromRequest ? "last_request" : "composed",
                [propertyName: "chars"] = fromRequest ? sent.SystemPromptCharacters : composed.Length,
                [propertyName: "tokens"] = fromRequest
                    ? sent.SystemPromptTokens
                    : Estimator.EstimateText(text: composed)
            };
            string text = fromRequest ? sent.SystemPrompt : composed;
            bool shown = o.IncludeContent && (!fromRequest || sent.ContentRecorded) && text != null;
            if (shown) AddText(json: json, key: "text", text: text, clip: o.SystemClip);

            if (fromRequest)
                json[propertyName: "request_seq"] = sent.Sequence;

            json[propertyName: "composed"] = new JObject
            {
                [propertyName: "chars"] = composed.Length,
                [propertyName: "tokens"] = Estimator.EstimateText(text: composed)
            };
            json[propertyName: "parts"] = new JArray
            {
                Size(name: "universal_prefix", text: snapshot.UniversalSystemPromptPrefix),
                Size(name: "base", text: snapshot.BaseSystemPrompt),
                Size(name: "additional", text: snapshot.AdditionalSystemPrompt),
                Size(name: "memory", text: snapshot.MemoryText),
                Size(name: "conversation_summary", text: snapshot.ConversationSummary),
                Size(name: "runtime_context", text: RuntimeContextOf(snapshot: snapshot)),
                Size(name: "with_memory_and_tools", text: snapshot.ResolvedSystemPromptWithMemoryAndTools)
            };
            return json;
        }

        private static JObject SentSystemPrompt(AgentRequestWireView view, AgentSessionJsonOptions o)
        {
            JObject json = new()
            {
                [propertyName: "source"] = "last_request",
                [propertyName: "request_seq"] = view.Sequence,
                [propertyName: "chars"] = view.SystemPromptCharacters,
                [propertyName: "tokens"] = view.SystemPromptTokens
            };
            if (o.IncludeContent && view.ContentRecorded && view.SystemPrompt != null)
                AddText(json: json, key: "text", text: view.SystemPrompt, clip: o.SystemClip);
            return json;
        }

        private static string RuntimeContextOf(AgentSessionSnapshot snapshot)
        {
            string resolved = snapshot.ResolvedSystemPrompt ?? "";
            string withRuntime = snapshot.ResolvedSystemPromptWithRuntimeContext ?? "";
            if (withRuntime == AgentSessionSnapshot.UnavailableInEditMode) return "";

            return withRuntime.Length > resolved.Length &&
                   withRuntime.StartsWith(value: resolved.TrimEnd(), comparisonType: StringComparison.Ordinal)
                ? withRuntime.Substring(startIndex: resolved.TrimEnd().Length).Trim()
                : "";
        }

        private static JObject Size(string name, string text)
        {
            string value = text ?? "";
            return new JObject
            {
                [propertyName: "name"] = name,
                [propertyName: "chars"] = value.Length,
                [propertyName: "tokens"] = Estimator.EstimateText(text: value)
            };
        }

        private static JObject Tools(AgentSessionSnapshot snapshot, AgentSessionJsonOptions o)
        {
            JArray items = new();
            int total = 0;
            foreach (AgentSessionToolSnapshot tool in snapshot.Tools)
            {
                string schema = tool.ParametersSchema ?? "";
                string description = tool.Description ?? "";
                int schemaTokens = Estimator.EstimateText(text: schema);
                int tokens = Estimator.EstimateText(text: tool.Name ?? "") +
                             Estimator.EstimateText(text: description) + schemaTokens + 8;
                total += tokens;
                JObject item = new()
                {
                    [propertyName: "name"] = tool.Name ?? "",
                    [propertyName: "description_chars"] = description.Length,
                    [propertyName: "schema_chars"] = schema.Length,
                    [propertyName: "schema_tokens"] = schemaTokens,
                    [propertyName: "tokens"] = tokens,
                    [propertyName: "allow_duplicates"] = tool.AllowDuplicates
                };
                if (o.IncludeContent) AddText(json: item, key: "description", text: description, clip: o.Clip);
                items.Add(item: item);
            }

            return new JObject
            {
                [propertyName: "count"] = items.Count,
                [propertyName: "tokens"] = total,
                [propertyName: "items"] = items
            };
        }

        private static JObject Skills(AgentSessionSnapshot snapshot, AgentSessionJsonOptions o)
        {
            JArray items = new();
            foreach (AgentSessionSkillSnapshot skill in snapshot.Skills)
            {
                JObject item = new()
                {
                    [propertyName: "name"] = skill.Name ?? "",
                    [propertyName: "tools"] = new JArray(content: skill.ToolNames.ToArray()),
                    [propertyName: "instructions_chars"] = skill.InstructionsCharacters
                };
                if (o.IncludeContent)
                    AddText(json: item, key: "description", text: skill.Description ?? "", clip: o.Clip);
                items.Add(item: item);
            }

            return new JObject { [propertyName: "count"] = items.Count, [propertyName: "items"] = items };
        }

        private static JObject History(AgentSessionSnapshot snapshot, AgentSessionJsonOptions o)
        {
            return new JObject
            {
                [propertyName: "sent"] = SentHistory(view: snapshot.LastRequest, o: o),
                [propertyName: "stored"] = StoredHistory(messages: snapshot.ChatHistory, o: o),
                [propertyName: "request_estimate"] =
                    StoredHistory(messages: snapshot.EstimatedRequestChatHistory, o: o)
            };
        }

        private static JToken SentHistory(AgentRequestWireView view, AgentSessionJsonOptions o)
        {
            if (view == null) return JValue.CreateNull();

            List<AgentRequestWirePart> messages = new();
            foreach (AgentRequestWirePart part in view.Parts)
                if (part.Role != "tools" && part.Role != "instructions")
                    messages.Add(item: part);

            bool content = o.IncludeContent && view.ContentRecorded;
            JObject page = Page(count: messages.Count, o: o, start: out int start, end: out int end);
            JArray items = new();
            int tokens = 0;
            foreach (AgentRequestWirePart part in messages) tokens += part.Tokens;
            for (int i = start; i < end; i++)
            {
                AgentRequestWirePart part = messages[index: i];
                JObject item = new()
                {
                    [propertyName: "index"] = part.Index,
                    [propertyName: "role"] = part.Role,
                    [propertyName: "bytes"] = part.Bytes,
                    [propertyName: "chars"] = part.Characters,
                    [propertyName: "tokens"] = part.Tokens
                };
                if (content && part.Text != null) AddText(json: item, key: "content", text: part.Text, clip: o.Clip);
                items.Add(item: item);
            }

            page[propertyName: "request_seq"] = view.Sequence;
            page[propertyName: "tokens"] = tokens;
            page[propertyName: "messages"] = items;
            return page;
        }

        private static JObject StoredHistory(List<AgentSessionChatMessageSnapshot> messages,
            AgentSessionJsonOptions o)
        {
            JObject page = Page(count: messages.Count, o: o, start: out int start, end: out int end);
            JArray items = new();
            int tokens = 0;
            foreach (AgentSessionChatMessageSnapshot message in messages)
                tokens += Estimator.EstimateText(text: message.Content ?? "");
            for (int i = start; i < end; i++)
            {
                AgentSessionChatMessageSnapshot message = messages[index: i];
                string text = message.Content ?? "";
                JObject item = new()
                {
                    [propertyName: "index"] = i,
                    [propertyName: "role"] = message.Role ?? "",
                    [propertyName: "chars"] = text.Length,
                    [propertyName: "tokens"] = Estimator.EstimateText(text: text),
                    [propertyName: "timestamp"] = message.Timestamp
                };
                if (o.IncludeContent) AddText(json: item, key: "content", text: text, clip: o.Clip);
                items.Add(item: item);
            }

            page[propertyName: "tokens"] = tokens;
            page[propertyName: "messages"] = items;
            return page;
        }

        private static JObject Page(int count, AgentSessionJsonOptions o, out int start, out int end)
        {
            start = Math.Min(val1: Math.Max(val1: 0, val2: o.HistoryOffset), val2: count);
            end = o.HistoryLimit > 0 ? Math.Min(val1: count, val2: start + o.HistoryLimit) : count;
            return new JObject
            {
                [propertyName: "count"] = count,
                [propertyName: "offset"] = start,
                [propertyName: "returned"] = end - start,
                [propertyName: "next_offset"] = end < count ? end : -1
            };
        }

        private static JObject Budget(AgentSessionBudgetSnapshot budget)
        {
            return new JObject
            {
                [propertyName: "context_window_tokens"] = budget.ContextWindowTokens,
                [propertyName: "reserved_completion_tokens"] = budget.ReservedForCompletionTokens,
                [propertyName: "fixed_prompt_tokens"] = budget.EstimatedFixedPromptTokens,
                [propertyName: "history_budget_tokens"] = budget.HistoryTokenBudget,
                [propertyName: "reserved_slack_tokens"] = budget.ReservedSlackTokens,
                [propertyName: "system_tokens"] = budget.EstimatedSystemTokens,
                [propertyName: "user_tokens"] = budget.EstimatedUserTokens,
                [propertyName: "tools_tokens"] = budget.EstimatedToolsTokens,
                [propertyName: "stored_history_tokens"] = budget.EstimatedStoredChatHistoryTokens,
                [propertyName: "request_history_tokens"] = budget.EstimatedRequestChatHistoryTokens,
                [propertyName: "token_estimate_scale"] = Math.Round(value: budget.TokenEstimateScale, digits: 3)
            };
        }

        private static JToken ContextReport(AgentSessionContextReportSnapshot report)
        {
            if (report == null) return JValue.CreateNull();

            JArray parts = new();
            foreach (AgentSessionContextPart part in report.Parts)
                parts.Add(item: new JObject
                {
                    [propertyName: "name"] = part.Name,
                    [propertyName: "chars"] = part.Characters,
                    [propertyName: "tokens"] = part.Tokens,
                    [propertyName: "tool"] = part.IsTool
                });

            return new JObject
            {
                [propertyName: "source"] = report.Source,
                [propertyName: "total_tokens"] = report.TotalTokens,
                [propertyName: "tool_tokens"] = report.ToolTokens,
                [propertyName: "text_tokens"] = report.TextTokens,
                [propertyName: "parts"] = parts
            };
        }

        private static JObject Requests(List<AgentRequestRecord> records, AgentSessionJsonOptions o)
        {
            int start = o.RequestLimit > 0 ? Math.Max(val1: 0, val2: records.Count - o.RequestLimit) : 0;
            JArray items = new();
            for (int i = start; i < records.Count; i++)
                items.Add(item: Request(record: records[index: i], includeContent: o.IncludeContent));

            return new JObject
            {
                [propertyName: "count"] = records.Count,
                [propertyName: "returned"] = items.Count,
                [propertyName: "items"] = items
            };
        }

        private static JArray Members(AgentSessionSnapshot snapshot, AgentSessionJsonOptions o)
        {
            JArray members = new();
            foreach (AgentSessionSubAgentSnapshot member in snapshot.SubAgents)
            {
                JObject item = new()
                {
                    [propertyName: "key"] = member.Key,
                    [propertyName: "name"] = member.Name,
                    [propertyName: "role_id"] = member.RoleId,
                    [propertyName: "session"] = member.SessionKey,
                    [propertyName: "path"] = new JArray(content: member.MemberPath.ToArray()),
                    [propertyName: "source"] = member.Source,
                    [propertyName: "conversation"] = member.ConversationId,
                    [propertyName: "sub_agent_id"] = member.SubAgentId,
                    [propertyName: "label"] = member.Label,
                    [propertyName: "state"] = member.State,
                    [propertyName: "turns"] = member.Turns,
                    [propertyName: "steps"] = member.Steps,
                    [propertyName: "tool_calls"] = member.ToolCalls,
                    [propertyName: "pending_messages"] = member.PendingMessages,
                    [propertyName: "trace_id"] = member.TraceId,
                    [propertyName: "elapsed_s"] = Math.Round(value: member.ElapsedSeconds, digits: 1),
                    [propertyName: "requests"] = Requests(records: member.Requests, o: o),
                    [propertyName: "totals"] = Totals(totals: member.Totals),
                    [propertyName: "last_request"] = WireParts(view: member.LastRequest)
                };
                if (member.LastError.Length > 0)
                    item[propertyName: "last_error"] = o.IncludeContent
                        ? Clip(text: AgentSessionRedaction.Scrub(text: member.LastError), clip: o.Clip)
                        : "(" + member.LastError.Length + " chars)";
                if (o.MemberHistory && member.LastRequest != null)
                {
                    item[propertyName: "system_prompt"] = SentSystemPrompt(view: member.LastRequest, o: o);
                    item[propertyName: "history_sent"] = SentHistory(view: member.LastRequest, o: o);
                }

                members.Add(item: item);
            }

            return members;
        }

        private static JArray Jobs(List<AgentSessionJobSnapshot> jobs, AgentSessionJsonOptions o)
        {
            JArray items = new();
            foreach (AgentSessionJobSnapshot job in jobs)
            {
                JObject item = new()
                {
                    [propertyName: "id"] = job.Id,
                    [propertyName: "owner"] = new JObject
                    {
                        [propertyName: "key"] = job.OwnerKey,
                        [propertyName: "session"] = job.OwnerSession,
                        [propertyName: "path"] = new JArray(content: job.OwnerPath.ToArray()),
                        [propertyName: "name"] = job.OwnerName
                    },
                    [propertyName: "kind"] = job.Kind,
                    [propertyName: "label"] = job.Label,
                    [propertyName: "state"] = job.State,
                    [propertyName: "fraction"] = Math.Round(value: job.Fraction, digits: 3),
                    [propertyName: "elapsed_s"] = Math.Round(value: job.ElapsedSeconds, digits: 1),
                    [propertyName: "steps"] = job.Steps,
                    [propertyName: "detachable"] = job.Detachable,
                    [propertyName: "output_lines"] = job.OutputLines
                };
                if (o.IncludeContent)
                {
                    AddText(json: item, key: "progress", text: job.Progress, clip: o.Clip);
                    if (job.Error.Length > 0) AddText(json: item, key: "error", text: job.Error, clip: o.Clip);
                }

                items.Add(item: item);
            }

            return items;
        }

        private static void AddText(JObject json, string key, string text, int clip)
        {
            string value = AgentSessionRedaction.Scrub(text: text ?? "");
            string clipped = Clip(text: value, clip: clip);
            json[propertyName: key] = clipped;
            if (clipped.Length != value.Length) json[propertyName: key + "_clipped"] = true;
        }

        private static string Clip(string text, int clip)
        {
            return clip > 0 ? AgentRequestJournal.Clip(text: text, max: clip) : text ?? "";
        }

        private static JToken Number(double? value)
        {
            return value.HasValue ? new JValue(value: Math.Round(value: value.Value, digits: 1)) : JValue.CreateNull();
        }

        private static JToken Rate(double? value)
        {
            return value.HasValue ? new JValue(value: Math.Round(value: value.Value, digits: 3)) : JValue.CreateNull();
        }

        private static JToken Money(double? value)
        {
            return value.HasValue ? new JValue(value: Math.Round(value: value.Value, digits: 6)) : JValue.CreateNull();
        }

        /// <summary>Text of a compact table: one header row, then rows, columns separated by two spaces.</summary>
        internal static string Table(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
        {
            int[] widths = new int[columns.Count];
            for (int c = 0; c < columns.Count; c++) widths[c] = columns[index: c].Length;
            foreach (IReadOnlyList<string> row in rows)
                for (int c = 0; c < columns.Count && c < row.Count; c++)
                    widths[c] = Math.Max(val1: widths[c], val2: (row[index: c] ?? "").Length);

            StringBuilder text = new();
            AppendRow(text: text, cells: columns, widths: widths);
            foreach (IReadOnlyList<string> row in rows) AppendRow(text: text, cells: row, widths: widths);
            return text.ToString();
        }

        private static void AppendRow(StringBuilder text, IReadOnlyList<string> cells, int[] widths)
        {
            for (int c = 0; c < widths.Length; c++)
            {
                string cell = c < cells.Count ? cells[index: c] ?? "" : "";
                if (c > 0) text.Append(value: "  ");
                text.Append(value: c == widths.Length - 1 ? cell : cell.PadRight(totalWidth: widths[c]));
            }

            text.Append(value: '\n');
        }
    }
}
