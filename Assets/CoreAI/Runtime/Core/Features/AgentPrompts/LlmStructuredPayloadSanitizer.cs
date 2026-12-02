using System;

namespace CoreAI.Ai
{
    /// <summary>
    /// Strips markdown fences and extracts the first balanced JSON object from LLM text (legacy / heuristic parsers).
    /// Distinct from <c>CoreAI.Infrastructure.Llm.LlmResponseSanitizer</c> (system-prompt echo stripping).
    /// </summary>
    public static class LlmStructuredPayloadSanitizer
    {
        /// <summary>Removes one outer <c>```</c> / <c>```json</c> fence pair (one pass per edge).</summary>
        public static string StripMarkdownCodeFences(string s)
        {
            if (string.IsNullOrWhiteSpace(value: s)) return s;

            string t = s.Trim();
            if (!t.StartsWith(value: "```", comparisonType: StringComparison.Ordinal)) return t;

            int afterOpen = t.IndexOf(value: '\n');
            if (afterOpen < 0) afterOpen = t.IndexOf(value: '\r');

            if (afterOpen >= 0)
                t = t.Substring(startIndex: afterOpen + 1).TrimStart('\r', '\n');
            else
                t = t.Substring(startIndex: 3).TrimStart();

            int close = t.LastIndexOf(value: "```", comparisonType: StringComparison.Ordinal);
            if (close >= 0) t = t.Substring(startIndex: 0, length: close);

            return t.Trim();
        }

        /// <summary>
        /// Strips repeated fences and returns the first balanced top-level <c>{ ... }</c> object (string-aware).
        /// </summary>
        public static bool TryPrepareJsonObject(string raw, out string jsonObject)
        {
            jsonObject = null;
            if (string.IsNullOrWhiteSpace(value: raw)) return false;

            string work = raw.Trim();
            for (int pass = 0;
                 pass < 6 && work.StartsWith(value: "```", comparisonType: StringComparison.Ordinal);
                 pass++)
                work = StripMarkdownCodeFences(s: work);

            return TryExtractFirstBalancedJsonObject(s: work, json: out jsonObject);
        }

        private static bool TryExtractFirstBalancedJsonObject(string s, out string json)
        {
            json = null;
            if (string.IsNullOrEmpty(value: s)) return false;

            int start = s.IndexOf(value: '{');
            if (start < 0) return false;

            int depth = 0;
            bool inString = false;
            bool escape = false;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[index: i];
                if (escape)
                {
                    escape = false;
                    continue;
                }

                if (inString)
                {
                    if (c == '\\')
                        escape = true;
                    else if (c == '"') inString = false;

                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                    continue;
                }

                if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        json = s.Substring(startIndex: start, length: i - start + 1);
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
