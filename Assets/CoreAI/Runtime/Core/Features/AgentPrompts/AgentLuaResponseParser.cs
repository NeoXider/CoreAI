using System;

namespace CoreAI.Ai
{
    /// <summary>
    /// Extracts Lua source from Agent responses.
    /// </summary>
    public static class AgentLuaResponseParser
    {
        /// <summary>Attempts to extract Lua code from an Agent response.</summary>
        public static bool TryExtractLuaCode(string content, out string luaCode)
        {
            luaCode = null;
            if (string.IsNullOrEmpty(value: content)) return false;

            int start = IndexOfFencedBlock(content: content, fenceOpen: "```lua",
                comparison: StringComparison.OrdinalIgnoreCase);
            if (start < 0)
                start = IndexOfFencedBlock(content: content, fenceOpen: "```Lua", comparison: StringComparison.Ordinal);

            if (start < 0) return false;

            int end = content.IndexOf(value: "```", startIndex: start, comparisonType: StringComparison.Ordinal);
            if (end < 0) return false;

            luaCode = content.Substring(startIndex: start, length: end - start).Trim();
            return !string.IsNullOrEmpty(value: luaCode);
        }

        private static int IndexOfFencedBlock(string content, string fenceOpen, StringComparison comparison)
        {
            int i = content.IndexOf(value: fenceOpen, comparisonType: comparison);
            if (i < 0) return -1;

            int lineBreak = content.IndexOf(value: '\n', startIndex: i + fenceOpen.Length);
            if (lineBreak < 0) return -1;

            return lineBreak + 1;
        }
    }
}
