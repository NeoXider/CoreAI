using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    /// <summary>
    /// The one deterministic order of a request's tools, used wherever tools are rendered into prompts or into
    /// provider-native tool arrays: first the role's stable tools sorted by name (ordinal), then the tools only this
    /// request carries (<see cref="LlmCompletionRequest.RequestToolNames"/>: Team controls, a host's per-request
    /// additions) sorted by name. WHY two blocks: providers cache the request from its start, tools first, so a tool
    /// that one request carries and the next does not must come after every tool both share, or it moves the whole
    /// stable part. The order is idempotent: ordering an ordered list returns the same list.
    /// </summary>
    public static class AiToolOrder
    {
        /// <summary>The role's tools alone, sorted by name (<see cref="Of"/> with no request-carried tools).</summary>
        public static IReadOnlyList<ILlmTool> Canonical(IReadOnlyList<ILlmTool> tools)
        {
            return Of(tools: tools, requestToolNames: null);
        }

        /// <summary>
        /// <paramref name="tools"/> in request order: those not named in <paramref name="requestToolNames"/> sorted
        /// by name, then those named there sorted by name, followed by the sub-agent completion schema.
        /// Ties keep their input order.
        /// </summary>
        public static IReadOnlyList<ILlmTool> Of(IReadOnlyList<ILlmTool> tools,
            IReadOnlyCollection<string> requestToolNames)
        {
            if (tools == null || tools.Count == 0) return Array.Empty<ILlmTool>();

            HashSet<string> carried = null;
            if (requestToolNames != null && requestToolNames.Count > 0)
            {
                carried = new HashSet<string>(comparer: StringComparer.Ordinal);
                foreach (string name in requestToolNames)
                    if (!string.IsNullOrWhiteSpace(value: name))
                        carried.Add(item: name.Trim());
            }

            List<ToolEntry> entries = new(capacity: tools.Count);
            for (int i = 0; i < tools.Count; i++)
            {
                ILlmTool tool = tools[index: i];
                bool perRequest = carried != null && tool?.Name != null && carried.Contains(item: tool.Name.Trim());
                int block = tool is SubAgents.FinishTaskTool ? 2 : perRequest ? 1 : 0;
                entries.Add(item: new ToolEntry(tool: tool, index: i, block: block));
            }

            entries.Sort(comparison: CompareEntries);

            ILlmTool[] sorted = new ILlmTool[entries.Count];
            for (int i = 0; i < entries.Count; i++) sorted[i] = entries[index: i].Tool;

            return sorted;
        }

        private static int CompareEntries(ToolEntry x, ToolEntry y)
        {
            if (x.Block != y.Block) return x.Block.CompareTo(value: y.Block);

            int nameCompare = StringComparer.Ordinal.Compare(x: x.Tool?.Name, y: y.Tool?.Name);
            return nameCompare != 0 ? nameCompare : x.Index.CompareTo(value: y.Index);
        }

        private readonly struct ToolEntry
        {
            public ToolEntry(ILlmTool tool, int index, int block)
            {
                Tool = tool;
                Index = index;
                Block = block;
            }

            public ILlmTool Tool { get; }
            public int Index { get; }
            public int Block { get; }
        }
    }
}
