using System;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>
    /// Extracts executable Lua payloads from AI responses.
    /// </summary>
    public static class AiLuaPayloadParser
    {
        /// <summary>Attempts to extract executable Lua code from an AI payload.</summary>
        public static bool TryGetExecutableLua(string payload, out string luaCode)
        {
            luaCode = null;
            if (string.IsNullOrWhiteSpace(value: payload)) return false;

            if (AgentLuaResponseParser.TryExtractLuaCode(content: payload, luaCode: out luaCode)) return true;

            if (LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: payload, jsonObject: out string jsonBody) &&
                TryExtractExecuteLuaJson(s: jsonBody, code: out luaCode))
                return true;

            return TryExtractExecuteLuaJson(s: payload, code: out luaCode);
        }

        private static bool TryExtractExecuteLuaJson(string s, out string code)
        {
            code = null;
            int anchor = IndexOfCommandType(s: s, typeValue: "ExecuteLua");
            if (anchor < 0) return false;

            return TryReadJsonStringProperty(s: s, prop: "code", searchFrom: anchor, value: out code) &&
                   !string.IsNullOrWhiteSpace(value: code);
        }

        private static int IndexOfCommandType(string s, string typeValue)
        {
            const string pat = "\"commandType\"";
            int i = 0;
            while (i < s.Length)
            {
                int p = s.IndexOf(value: pat, startIndex: i, comparisonType: StringComparison.OrdinalIgnoreCase);
                if (p < 0) return -1;

                int colon = s.IndexOf(value: ':', startIndex: p);
                if (colon < 0) return -1;

                int startQ = s.IndexOf(value: '"', startIndex: colon);
                if (startQ < 0) return -1;

                int endQ = FindClosingJsonStringEnd(s: s, from: startQ + 1);
                if (endQ < 0) return -1;

                string val = s.Substring(startIndex: startQ + 1, length: endQ - startQ - 1);
                if (val.Equals(value: typeValue, comparisonType: StringComparison.OrdinalIgnoreCase)) return p;

                i = endQ + 1;
            }

            return -1;
        }

        private static int FindClosingJsonStringEnd(string s, int from)
        {
            for (int i = from; i < s.Length; i++)
            {
                if (s[index: i] == '\\')
                {
                    i++;
                    continue;
                }

                if (s[index: i] == '"') return i;
            }

            return -1;
        }

        private static bool TryReadJsonStringProperty(string s, string prop, int searchFrom, out string value)
        {
            value = null;
            string key = "\"" + prop + "\"";
            int k = s.IndexOf(value: key, startIndex: searchFrom, comparisonType: StringComparison.OrdinalIgnoreCase);
            if (k < 0) return false;

            int colon = s.IndexOf(value: ':', startIndex: k + key.Length);
            if (colon < 0) return false;

            int i = colon + 1;
            while (i < s.Length && char.IsWhiteSpace(c: s[index: i])) i++;

            if (i >= s.Length || s[index: i] != '"') return false;

            i++;
            StringBuilder sb = new();
            while (i < s.Length)
            {
                char c = s[index: i++];
                if (c == '\\')
                {
                    if (i >= s.Length) return false;

                    char e = s[index: i++];
                    switch (e)
                    {
                        case 'n':
                            sb.Append(value: '\n');
                            break;
                        case 'r':
                            sb.Append(value: '\r');
                            break;
                        case 't':
                            sb.Append(value: '\t');
                            break;
                        case '"':
                            sb.Append(value: '"');
                            break;
                        case '\\':
                            sb.Append(value: '\\');
                            break;
                        default:
                            sb.Append(value: e);
                            break;
                    }

                    continue;
                }

                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }

                sb.Append(value: c);
            }

            return false;
        }
    }
}
