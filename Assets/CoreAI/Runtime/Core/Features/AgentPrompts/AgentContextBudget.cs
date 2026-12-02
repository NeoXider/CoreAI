using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using CoreAI.Ai.SubAgents;

namespace CoreAI.Ai
{
    /// <summary>
    /// How much an agent's context may cost at the start of a game, before any conversation: its system prompt, the
    /// request's instruction, tool-availability and world-state blocks, the skill catalog and the tool definitions.
    /// The owner's targets (2026-11-18): about 2k tokens is ideal (the pi harness), 8-10k is acceptable (DSH). The
    /// shipped budget tests read these values; a host tightens them by setting its own (every property applies to the
    /// next measurement).
    /// </summary>
    public sealed class AgentContextBudgetOptions
    {
        /// <summary>Default hard ceiling of the main (chat) agent's start context.</summary>
        public const int DefaultStartCeilingTokens = 8000;

        /// <summary>
        /// Default hard ceiling of a sub-agent copy's start context (its task text included) under
        /// <see cref="SubAgentToolSet.Reduced"/>; a <see cref="SubAgentToolSet.SameAsLead"/> copy has the lead's ceiling.
        /// </summary>
        public const int DefaultSubAgentStartCeilingTokens = 6000;

        /// <summary>Default report-only target of the main agent's start context.</summary>
        public const int DefaultStartTargetTokens = 4000;

        /// <summary>Hard ceiling of the main agent's start context, in tokens; 0 or less checks nothing.</summary>
        public int StartCeilingTokens { get; set; } = DefaultStartCeilingTokens;

        /// <summary>
        /// Hard ceiling of a <see cref="SubAgentToolSet.Reduced"/> sub-agent copy's start context, in tokens; 0 or less
        /// checks nothing. <see cref="SubAgentStartCeilingFor"/> picks the ceiling for a tool set.
        /// </summary>
        public int SubAgentStartCeilingTokens { get; set; } = DefaultSubAgentStartCeilingTokens;

        /// <summary>Target of the main agent's start context, in tokens: reported, never enforced.</summary>
        public int StartTargetTokens { get; set; } = DefaultStartTargetTokens;

        /// <summary>Optional project-instruction cap. Zero includes every applicable document in full.</summary>
        public int ProjectInstructionsHardCapTokens { get; set; }

        /// <summary>
        /// The start ceiling of a sub-agent copy offered <paramref name="toolSet"/>: the lead's
        /// (<see cref="StartCeilingTokens"/>) under <see cref="SubAgentToolSet.SameAsLead"/>, and
        /// <see cref="SubAgentStartCeilingTokens"/> under <see cref="SubAgentToolSet.Reduced"/>.
        /// </summary>
        /// <remarks>
        /// WHY the lead's: a same-as-lead copy sends the lead's tool list and system prompt by design, so its start is
        /// the lead's start with the worker's tail instead of the lead's; a lower ceiling would contradict that design.
        /// </remarks>
        public int SubAgentStartCeilingFor(SubAgentToolSet toolSet)
        {
            return toolSet == SubAgentToolSet.SameAsLead ? StartCeilingTokens : SubAgentStartCeilingTokens;
        }
    }

    /// <summary>One measured part of a request's context.</summary>
    public sealed class AgentContextPart
    {
        internal AgentContextPart(string name, int characters, int tokens)
        {
            Name = name ?? "";
            Characters = characters;
            Tokens = tokens;
        }

        /// <summary>What the part is: <c>system prompt</c>, a tail block by its heading, <c>user message</c>, <c>tool name</c>.</summary>
        public string Name { get; }

        /// <summary>Characters of the part as the provider receives it (tool JSON for a tool).</summary>
        public int Characters { get; }

        /// <summary>Tokens on <see cref="PromptTokenCostMeter"/>.</summary>
        public int Tokens { get; }
    }

    /// <summary>
    /// The context one request carries, split by part and counted on <see cref="PromptTokenCostMeter"/> (the meter of
    /// <c>PROMPT_TOKEN_COSTS.md</c>): the system prompt, every system tail block (request instructions, tool
    /// availability, world state, memory), the user message and every tool definition. Built from the request the
    /// orchestrator actually sends (<see cref="FromRequest"/>), so it measures what a model is given, not an estimate.
    /// </summary>
    public sealed class AgentContextReport
    {
        private AgentContextReport(IReadOnlyList<AgentContextPart> parts)
        {
            Parts = parts;
            int total = 0;
            int tools = 0;
            foreach (AgentContextPart part in parts)
            {
                total += part.Tokens;
                if (part.Name.StartsWith(value: ToolPrefix, comparisonType: StringComparison.Ordinal))
                    tools += part.Tokens;
            }

            TotalTokens = total;
            ToolTokens = tools;
        }

        private const string ToolPrefix = "tool ";

        /// <summary>Every part, in request order (tools last).</summary>
        public IReadOnlyList<AgentContextPart> Parts { get; }

        /// <summary>Tokens of every part together.</summary>
        public int TotalTokens { get; }

        /// <summary>Tokens of the tool definitions alone.</summary>
        public int ToolTokens { get; }

        /// <summary>Tokens of everything but the tool definitions.</summary>
        public int TextTokens => TotalTokens - ToolTokens;

        /// <summary>Measures <paramref name="request"/>; null measures nothing.</summary>
        public static AgentContextReport FromRequest(LlmCompletionRequest request, PromptTokenCostMeter meter = null)
        {
            PromptTokenCostMeter counter = meter ?? new PromptTokenCostMeter();
            List<AgentContextPart> parts = new();
            if (request == null) return new AgentContextReport(parts: parts);

            AddText(parts: parts, counter: counter, name: "system prompt", text: request.SystemPrompt);
            if (request.ChatHistory != null)
                foreach (Microsoft.Extensions.AI.ChatMessage message in request.ChatHistory)
                {
                    string text = message?.Text ?? "";
                    string name = message?.Role == Microsoft.Extensions.AI.ChatRole.System
                        ? HeadingOf(text: text)
                        : "history (" + message?.Role.Value + ")";
                    AddText(parts: parts, counter: counter, name: name, text: text);
                }

            AddText(parts: parts, counter: counter, name: "user message", text: request.UserPayload);
            if (request.Tools != null)
                foreach (ILlmTool tool in request.Tools)
                {
                    if (tool == null) continue;

                    string json = PromptTokenCostMeter.ToProviderToolsJson(tool: tool);
                    parts.Add(item: new AgentContextPart(name: ToolPrefix + tool.Name, characters: json.Length,
                        tokens: counter.CountText(text: json)));
                }

            return new AgentContextReport(parts: parts.AsReadOnly());
        }

        /// <summary>True when the total is at most <paramref name="ceilingTokens"/> (0 or less is no ceiling).</summary>
        public bool IsWithin(int ceilingTokens)
        {
            return ceilingTokens <= 0 || TotalTokens <= ceilingTokens;
        }

        /// <summary>One line per part, largest first, then the total against <paramref name="target"/> and <paramref name="ceiling"/>.</summary>
        public string Format(int target = 0, int ceiling = 0)
        {
            List<AgentContextPart> sorted = new(collection: Parts);
            sorted.Sort((a, b) => b.Tokens.CompareTo(value: a.Tokens));
            StringBuilder text = new();
            foreach (AgentContextPart part in sorted)
                text.Append(value: part.Tokens.ToString(provider: CultureInfo.InvariantCulture).PadLeft(totalWidth: 6))
                    .Append(value: "  ").Append(value: part.Name)
                    .Append(value: " (").Append(value: part.Characters.ToString(provider: CultureInfo.InvariantCulture))
                    .Append(value: " chars)\n");

            text.Append(value: "total ").Append(value: TotalTokens.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: " tokens (tools ").Append(value: ToolTokens.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ", text ").Append(value: TextTokens.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: ")");
            if (target > 0)
                text.Append(value: ", target ").Append(value: target.ToString(provider: CultureInfo.InvariantCulture))
                    .Append(value: TotalTokens <= target ? " met" : " missed");

            if (ceiling > 0)
                text.Append(value: ", ceiling ").Append(value: ceiling.ToString(provider: CultureInfo.InvariantCulture));

            return text.ToString();
        }

        private static void AddText(List<AgentContextPart> parts, PromptTokenCostMeter counter, string name,
            string text)
        {
            if (string.IsNullOrEmpty(value: text)) return;

            parts.Add(item: new AgentContextPart(name: name, characters: text.Length,
                tokens: counter.CountText(text: text)));
        }

        private static string HeadingOf(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return "system block";

            int end = text.IndexOf(value: '\n');
            string first = (end < 0 ? text : text.Substring(startIndex: 0, length: end)).Trim();
            return first.StartsWith(value: "#", comparisonType: StringComparison.Ordinal)
                ? "block " + first.TrimStart('#', ' ')
                : "system block";
        }
    }
}
