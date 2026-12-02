using System;
using System.Collections.Generic;
using System.Text;
using CoreAI.Ai;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// Serializable read-only snapshot of the context CoreAI can inspect for one agent role.
    /// </summary>
    [Serializable]
    public sealed class AgentSessionSnapshot
    {
        public const string UnavailableInEditMode = "(unavailable in Edit Mode)";

        public string SnapshotSource;
        public string RoleId;
        public bool RoleIsExplicitlyConfigured;
        public string UniversalSystemPromptPrefix;
        public string BaseSystemPrompt;
        public string AdditionalSystemPrompt;
        public string ResolvedSystemPrompt;
        public string ResolvedSystemPromptWithRuntimeContext;
        public string ResolvedSystemPromptWithMemoryAndTools;
        public string ResolvedSystemPromptFinalEstimate;
        public string MemoryText;
        public string ConversationSummary;
        public string UserPayloadEstimate;
        public AgentSessionRoleConfigSnapshot RoleConfig;
        public AgentSessionBudgetSnapshot Budget;
        public List<AgentSessionToolSnapshot> Tools = new();
        public List<AgentSessionChatMessageSnapshot> ChatHistory = new();
        public List<AgentSessionChatMessageSnapshot> EstimatedRequestChatHistory = new();
        public List<string> Notes = new();

        /// <summary><c>live</c> for a running container, <c>edit</c> for serialized inputs.</summary>
        public string Mode = "";

        /// <summary>Orchestrator mode of the container: <c>off</c>, <c>team</c> or <c>plan</c>.</summary>
        public string OrchestrationMode = "off";

        /// <summary>Skills the role's policy lists.</summary>
        public List<AgentSessionSkillSnapshot> Skills = new();

        /// <summary>Per-part context report from an <see cref="IAgentContextReportSource"/>; null without one.</summary>
        public AgentSessionContextReportSnapshot ContextReport;

        /// <summary>The role's lead requests the journal keeps, oldest first (copies).</summary>
        public List<AgentRequestRecord> Requests = new();

        /// <summary>Totals of the role's lead requests since the journal started; null without a journal.</summary>
        public AgentRequestTotals RequestTotals;

        /// <summary>The role's latest successful lead request as it went on the wire; null when none was recorded.</summary>
        public AgentRequestWireView LastRequest;

        /// <summary>Sub-agents of the role's sessions, with the same request data per member.</summary>
        public List<AgentSessionSubAgentSnapshot> SubAgents = new();

        /// <summary>Background tool jobs of the role's agents, with their owners.</summary>
        public List<AgentSessionJobSnapshot> Jobs = new();

        /// <summary>
        /// The snapshot as stable machine-readable JSON (<see cref="AgentSessionJson"/>, schema
        /// <see cref="AgentSessionJson.Schema"/>): sections, paging, clipping and content inclusion come from
        /// <paramref name="options"/> (defaults when null).
        /// </summary>
        public string ToJson(AgentSessionJsonOptions options = null)
        {
            return AgentSessionJson.Write(snapshot: this, options: options)
                .ToString(formatting: options?.Indented == true
                    ? Newtonsoft.Json.Formatting.Indented
                    : Newtonsoft.Json.Formatting.None);
        }

        /// <summary>Full dump (statistics + session) as a single string, e.g. for "copy both".</summary>
        public string ToReadableText()
        {
            StringBuilder sb = new();
            sb.Append(value: ToStatsText());
            sb.AppendLine();
            sb.Append(value: ToSessionText());
            return sb.ToString();
        }

        /// <summary>Role config, token/context budget, and diagnostic notes — the "statistics" view.</summary>
        public string ToStatsText()
        {
            StringBuilder sb = new();
            AppendHeader(sb: sb);

            sb.AppendLine(value: "Role Config");
            sb.AppendLine(value: "-----------");
            sb.AppendLine(value: $"WithChatHistory: {RoleConfig.WithChatHistory}");
            sb.AppendLine(value: $"PersistChatHistory: {RoleConfig.PersistChatHistory}");
            sb.AppendLine(value: $"ContextTokens: {RoleConfig.ContextTokens}");
            sb.AppendLine(value: $"MaxChatHistoryMessages: {RoleConfig.MaxChatHistoryMessages}");
            sb.AppendLine(value: $"UseMemoryTool: {RoleConfig.UseMemoryTool}");
            sb.AppendLine(value: $"ToolResultMemory: {RoleConfig.ToolResultMemory}");
            sb.AppendLine(value: $"UseLlmContextCompaction: {RoleConfig.UseLlmContextCompaction}");
            sb.AppendLine(value: $"MaxOutputTokens: {NullableToString(value: RoleConfig.MaxOutputTokens)}");
            sb.AppendLine(value: $"Temperature: {NullableToString(value: RoleConfig.Temperature)}");
            sb.AppendLine(
                value: $"AllowDuplicateToolCalls: {NullableToString(value: RoleConfig.AllowDuplicateToolCalls)}");
            sb.AppendLine();

            sb.AppendLine(value: "Token / Context Budget");
            sb.AppendLine(value: "----------------------");
            sb.AppendLine(value: $"Context window tokens: {Budget.ContextWindowTokens}");
            sb.AppendLine(value: $"Reserved completion tokens: {Budget.ReservedForCompletionTokens}");
            sb.AppendLine(value: $"Fixed prompt tokens (budget policy): {Budget.EstimatedFixedPromptTokens}");
            sb.AppendLine(value: $"History token budget: {Budget.HistoryTokenBudget}");
            sb.AppendLine(value: $"Reserved slack tokens: {Budget.ReservedSlackTokens}");
            sb.AppendLine(value: $"System tokens estimate: {Budget.EstimatedSystemTokens}");
            sb.AppendLine(value: $"User tokens estimate: {Budget.EstimatedUserTokens}");
            sb.AppendLine(value: $"Tools tokens estimate: {Budget.EstimatedToolsTokens}");
            sb.AppendLine(value: $"Stored chat history tokens estimate: {Budget.EstimatedStoredChatHistoryTokens}");
            sb.AppendLine(value: $"Estimated request chat history tokens: {Budget.EstimatedRequestChatHistoryTokens}");
            if (Budget.CacheReadTokens > 0) sb.AppendLine(value: $"Cache read tokens: {Budget.CacheReadTokens}");

            if (Budget.CacheWriteTokens > 0) sb.AppendLine(value: $"Cache write tokens: {Budget.CacheWriteTokens}");

            sb.AppendLine(value: $"Token estimate scale: {Budget.TokenEstimateScale:0.###}");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(value: SnapshotSource))
            {
                sb.AppendLine(value: "Snapshot");
                sb.AppendLine(value: "--------");
                sb.AppendLine(value: $"Source: {SnapshotSource}");
                sb.AppendLine();
            }

            if (Notes.Count > 0)
            {
                sb.AppendLine(value: "Notes");
                sb.AppendLine(value: "-----");
                for (int i = 0; i < Notes.Count; i++)
                {
                    sb.Append(value: "- ");
                    sb.AppendLine(value: Notes[index: i] ?? "");
                }
            }

            return sb.ToString();
        }

        /// <summary>System prompt parts, memory, summary, tools, and chat history — the "session" view.</summary>
        public string ToSessionText()
        {
            StringBuilder sb = new();
            AppendHeader(sb: sb);

            AppendSystemPromptSections(sb: sb);
            AppendSection(sb: sb, title: "User Payload Estimate", content: UserPayloadEstimate);
            AppendTools(sb: sb);
            AppendHistorySections(sb: sb, includeSystemMessages: true);

            return sb.ToString();
        }

        /// <summary>System prompt parts and tool contract data without chat history.</summary>
        public string ToSystemPromptText()
        {
            StringBuilder sb = new();
            AppendHeader(sb: sb);
            AppendSystemPromptSections(sb: sb);
            AppendTools(sb: sb);
            return sb.ToString();
        }

        /// <summary>Stored and estimated request history without any system prompt messages.</summary>
        public string ToHistoryText()
        {
            StringBuilder sb = new();
            AppendHeader(sb: sb);
            sb.AppendLine(
                value:
                "System-role messages are omitted from this view. Use the System view for prompts, memory tails, and summaries.");
            sb.AppendLine();
            AppendHistorySections(sb: sb, includeSystemMessages: false);
            return sb.ToString();
        }

        private void AppendSystemPromptSections(StringBuilder sb)
        {
            AppendSection(sb: sb, title: "Universal System Prompt Prefix", content: UniversalSystemPromptPrefix);
            AppendSection(sb: sb, title: "Base System Prompt", content: BaseSystemPrompt);
            AppendSection(sb: sb, title: "Additional System Prompt", content: AdditionalSystemPrompt);
            AppendSection(sb: sb, title: "Resolved System Prompt", content: ResolvedSystemPrompt);
            AppendSection(sb: sb, title: "Resolved System Prompt + Runtime Context",
                content: ResolvedSystemPromptWithRuntimeContext);
            AppendSection(sb: sb, title: "Memory", content: MemoryText);
            AppendSection(sb: sb, title: "Conversation Summary", content: ConversationSummary);
            AppendSection(sb: sb, title: "Resolved System Prompt + Memory + Tools",
                content: ResolvedSystemPromptWithMemoryAndTools);
            AppendSection(sb: sb, title: "Final System Prompt Estimate", content: ResolvedSystemPromptFinalEstimate);
        }

        private void AppendTools(StringBuilder sb)
        {
            sb.AppendLine(value: "Tools");
            sb.AppendLine(value: "-----");
            if (Tools.Count == 0)
                sb.AppendLine(value: "(none)");
            else
                for (int i = 0; i < Tools.Count; i++)
                {
                    AgentSessionToolSnapshot tool = Tools[index: i];
                    sb.AppendLine(value: $"{i + 1}. {tool.Name}");
                    sb.AppendLine(value: $"   Description: {EmptyLabel(value: tool.Description)}");
                    sb.AppendLine(value: $"   AllowDuplicates: {tool.AllowDuplicates}");
                    sb.AppendLine(value: $"   ParametersSchema: {EmptyLabel(value: tool.ParametersSchema)}");
                }

            sb.AppendLine();
        }

        private void AppendHistorySections(StringBuilder sb, bool includeSystemMessages)
        {
            AppendMessages(sb: sb, title: "Stored Chat History", messages: ChatHistory,
                includeSystemMessages: includeSystemMessages);
            AppendMessages(sb: sb, title: "Estimated Request Chat History", messages: EstimatedRequestChatHistory,
                includeSystemMessages: includeSystemMessages);
        }

        private void AppendHeader(StringBuilder sb)
        {
            sb.AppendLine(value: "CoreAI Agent Session Inspector");
            sb.AppendLine(value: "==============================");
            if (!string.IsNullOrWhiteSpace(value: SnapshotSource))
                sb.AppendLine(value: $"Snapshot source: {SnapshotSource}");

            sb.AppendLine(value: $"RoleId: {RoleId}");
            sb.AppendLine(value: $"Explicit policy role: {RoleIsExplicitlyConfigured}");
            sb.AppendLine();
        }

        private static void AppendSection(StringBuilder sb, string title, string content)
        {
            sb.AppendLine(value: title);
            sb.AppendLine(value: new string(c: '-', count: title.Length));
            sb.AppendLine(value: EmptyLabel(value: content));
            sb.AppendLine();
        }

        private static void AppendMessages(
            StringBuilder sb,
            string title,
            IReadOnlyList<AgentSessionChatMessageSnapshot> messages,
            bool includeSystemMessages)
        {
            sb.AppendLine(value: title);
            sb.AppendLine(value: new string(c: '-', count: title.Length));
            if (messages == null || messages.Count == 0)
            {
                sb.AppendLine(value: "(none)");
                sb.AppendLine();
                return;
            }

            bool wroteAny = false;
            for (int i = 0; i < messages.Count; i++)
            {
                AgentSessionChatMessageSnapshot message = messages[index: i];
                if (!includeSystemMessages &&
                    string.Equals(a: message.Role, b: "system", comparisonType: StringComparison.OrdinalIgnoreCase))
                    continue;

                wroteAny = true;
                sb.AppendLine(value: $"{i + 1}. [{message.Role}] {message.Timestamp}");
                sb.AppendLine(value: message.Content ?? "");
                sb.AppendLine();
            }

            if (!wroteAny)
            {
                sb.AppendLine(value: "(none)");
                sb.AppendLine();
            }
        }

        private static string EmptyLabel(string value)
        {
            return string.IsNullOrWhiteSpace(value: value) ? "(empty)" : value;
        }

        private static string NullableToString<T>(T? value) where T : struct
        {
            return value.HasValue ? value.Value.ToString() : "(null)";
        }
    }

    [Serializable]
    public sealed class AgentSessionToolSnapshot
    {
        public string Name;
        public string Description;
        public string ParametersSchema;
        public bool AllowDuplicates;
    }

    /// <summary>One skill of the role.</summary>
    [Serializable]
    public sealed class AgentSessionSkillSnapshot
    {
        public string Name = "";
        public string Description = "";
        public List<string> ToolNames = new();
        public int InstructionsCharacters;
    }

    /// <summary>
    /// One sub-agent of a session: what the orchestrator-mode team reports about it (state, turns, steps) and what the
    /// request journal recorded for it (requests, totals, the latest request as sent).
    /// </summary>
    [Serializable]
    public sealed class AgentSessionSubAgentSnapshot
    {
        /// <summary>Journal key (<c>role|session|path</c>), or <c>team:&lt;conversation&gt;/&lt;name&gt;</c> for a member that sent nothing yet.</summary>
        public string Key = "";

        public string Name = "";
        public string RoleId = "";
        public string SessionKey = "";
        public List<string> MemberPath = new();

        /// <summary><c>journal</c>, <c>team</c> or <c>journal+team</c>.</summary>
        public string Source = "";

        public string ConversationId = "";
        public string SubAgentId = "";
        public string Label = "";
        public string State = "";
        public int Turns;
        public int Steps;
        public int ToolCalls;
        public int PendingMessages;
        public string TraceId = "";
        public string LastError = "";
        public double ElapsedSeconds;
        public List<AgentRequestRecord> Requests = new();
        public AgentRequestTotals Totals;
        public AgentRequestWireView LastRequest;
    }

    /// <summary>One background tool job and the agent that owns it.</summary>
    [Serializable]
    public sealed class AgentSessionJobSnapshot
    {
        public string Id = "";
        public string OwnerKey = "";
        public string OwnerSession = "";
        public List<string> OwnerPath = new();
        public string OwnerName = "";
        public string Kind = "";
        public string Label = "";

        /// <summary><c>running</c>, <c>ok</c>, <c>failed</c>, <c>cancelled</c> or <c>interrupted</c>.</summary>
        public string State = "";

        public string Progress = "";
        public double Fraction;
        public double ElapsedSeconds;
        public int Steps;
        public bool Detachable;
        public int OutputLines;
        public string Error = "";
    }

    [Serializable]
    public sealed class AgentSessionChatMessageSnapshot
    {
        public string Role;
        public string Content;
        public long Timestamp;
    }

    [Serializable]
    public struct AgentSessionRoleConfigSnapshot
    {
        public bool UseMemoryTool;
        public MemoryToolAction DefaultAction;
        public bool? AllowDuplicateToolCalls;
        public bool WithChatHistory;
        public bool PersistChatHistory;
        public int ContextTokens;
        public int MaxChatHistoryMessages;
        public int? MaxOutputTokens;
        public ToolResultMemoryPolicy ToolResultMemory;
        public float? Temperature;
        public bool UseLlmContextCompaction;
    }

    [Serializable]
    public struct AgentSessionBudgetSnapshot
    {
        public int ContextWindowTokens;
        public int ReservedForCompletionTokens;
        public int EstimatedFixedPromptTokens;
        public int HistoryTokenBudget;
        public int ReservedSlackTokens;
        public int EstimatedSystemTokens;
        public int EstimatedUserTokens;
        public int EstimatedToolsTokens;
        public int EstimatedStoredChatHistoryTokens;
        public int EstimatedRequestChatHistoryTokens;
        public int CacheReadTokens;
        public int CacheWriteTokens;
        public double TokenEstimateScale;
    }
}
