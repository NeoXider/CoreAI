using System;
using System.Collections.Generic;

namespace CoreAI.Diagnostics
{
    /// <summary>One measured part of an agent's context: a name, its characters and its tokens.</summary>
    [Serializable]
    public sealed class AgentSessionContextPart
    {
        /// <summary>What the part is (<c>system prompt</c>, a tail block, <c>user message</c>, <c>tool name</c>).</summary>
        public string Name = "";

        /// <summary>Characters as the provider receives them.</summary>
        public int Characters;

        /// <summary>Tokens on the reporting meter.</summary>
        public int Tokens;

        /// <summary>True for a tool definition.</summary>
        public bool IsTool;
    }

    /// <summary>
    /// A per-part context report for the session snapshot: the parts of the request an agent is given, each with its
    /// size, and the totals. Filled by an <see cref="IAgentContextReportSource"/> when the host supplies one (for
    /// example from <c>AgentContextReport.FromRequest</c> of the request the orchestrator sends); the snapshot JSON
    /// writes it under <c>context_report</c>.
    /// </summary>
    [Serializable]
    public sealed class AgentSessionContextReportSnapshot
    {
        /// <summary>Where the report came from (the meter or the request it measured).</summary>
        public string Source = "";

        /// <summary>Every part, in request order.</summary>
        public List<AgentSessionContextPart> Parts = new();

        /// <summary>Tokens of every part.</summary>
        public int TotalTokens;

        /// <summary>Tokens of the tool definitions.</summary>
        public int ToolTokens;

        /// <summary>Tokens of everything but the tools.</summary>
        public int TextTokens => TotalTokens - ToolTokens;

        /// <summary>
        /// Builds a report from measured parts. A part named with <paramref name="toolPrefix"/> counts as a tool, as
        /// <c>AgentContextReport</c> names its tool parts (<c>tool &lt;name&gt;</c>).
        /// </summary>
        public static AgentSessionContextReportSnapshot From(
            IEnumerable<(string Name, int Characters, int Tokens)> parts, string source = "", string toolPrefix = "tool ")
        {
            AgentSessionContextReportSnapshot report = new() { Source = source ?? "" };
            if (parts == null) return report;

            foreach ((string name, int characters, int tokens) in parts)
            {
                bool isTool = !string.IsNullOrEmpty(value: toolPrefix) && name != null &&
                              name.StartsWith(value: toolPrefix, comparisonType: StringComparison.Ordinal);
                report.Parts.Add(item: new AgentSessionContextPart
                    { Name = name ?? "", Characters = characters, Tokens = tokens, IsTool = isTool });
                report.TotalTokens += tokens;
                if (isTool) report.ToolTokens += tokens;
            }

            return report;
        }
    }

    /// <summary>
    /// Supplies the per-part context report of a role for <see cref="AgentSessionInspector"/>. Optional: without one
    /// the snapshot still carries the latest request's wire parts and sizes from the request journal.
    /// </summary>
    public interface IAgentContextReportSource
    {
        /// <summary>The latest report of <paramref name="roleId"/>; false when there is none.</summary>
        bool TryGetReport(string roleId, out AgentSessionContextReportSnapshot report);
    }
}
