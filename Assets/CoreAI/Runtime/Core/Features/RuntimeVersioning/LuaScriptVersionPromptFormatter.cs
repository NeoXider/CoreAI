using System.Text;

namespace CoreAI.Ai
{
    /// <summary>Formats Lua script version data for Agent prompts.</summary>
    public static class LuaScriptVersionPromptFormatter
    {
        private const int MaxLuaChars = 6000;

        /// <summary>Formats a Lua script version snapshot for inclusion in an LLM prompt.</summary>
        public static string Format(string scriptKey, LuaScriptVersionRecord snapshot)
        {
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return "";

            StringBuilder sb = new(capacity: 256);
            sb.Append(value: "## Lua_script_versioning\n");
            sb.Append(value: "script_key: ").Append(value: scriptKey.Trim()).Append(value: '\n');
            if (snapshot == null)
            {
                sb.Append(
                    value:
                    "No saved revisions yet for this key. After the first successful sandbox run, the executed Lua becomes the original baseline.\n");
                sb.Append(
                    value:
                    "If the game seeded a baseline via SeedOriginal, it will appear on the next Agent call once the store has been updated.\n");
                return sb.ToString();
            }

            sb.Append(value: "revision_count: ").Append(value: snapshot.History.Count).Append(value: '\n');
            sb.Append(value: "original_lua_baseline (first accepted / seeded; use as revert target):\n```lua\n");
            sb.Append(value: Clamp(s: snapshot.OriginalLua, key: scriptKey, field: "original_lua_baseline"))
                .Append(value: "\n```\n");
            sb.Append(value: "current_saved_lua (last successful execution):\n```lua\n");
            sb.Append(value: Clamp(s: snapshot.CurrentLua, key: scriptKey, field: "current_saved_lua"))
                .Append(value: "\n```\n");
            if (!string.Equals(a: snapshot.OriginalLua, b: snapshot.CurrentLua))
                sb.Append(
                    value:
                    "The baseline and current differ. Prefer fixing forward; users can reset to baseline outside the model.\n");

            return sb.ToString();
        }

        private static string Clamp(string s, string key, string field)
        {
            return VersionPromptClip.Clamp(s: s, maxChars: MaxLuaChars,
                formatter: nameof(LuaScriptVersionPromptFormatter), key: key, field: field);
        }
    }
}
