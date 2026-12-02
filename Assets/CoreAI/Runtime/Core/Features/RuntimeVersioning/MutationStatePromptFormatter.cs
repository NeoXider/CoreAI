using System.Collections.Generic;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>Formats mutation state for inclusion in AI prompts.</summary>
    public static class MutationStatePromptFormatter
    {
        private const int MaxChars = 5000;

        public static string Format(
            string luaKey,
            LuaScriptVersionRecord luaSnapshot,
            IReadOnlyList<string> dataKeys,
            IReadOnlyList<DataOverlayVersionRecord> dataSnapshots)
        {
            StringBuilder sb = new(capacity: 512);
            sb.Append(value: "## Mutation_state\n");

            if (!string.IsNullOrWhiteSpace(value: luaKey))
            {
                sb.Append(value: "lua_key: ").Append(value: luaKey.Trim()).Append(value: '\n');
                if (luaSnapshot == null)
                {
                    sb.Append(value: "lua_revision_count: 0\n");
                }
                else
                {
                    sb.Append(value: "lua_revision_count: ").Append(value: luaSnapshot.History.Count)
                        .Append(value: '\n');
                    sb.Append(value: "lua_original_baseline:\n```lua\n")
                        .Append(value: Clamp(s: luaSnapshot.OriginalLua, key: luaKey, field: "lua_original_baseline"))
                        .Append(value: "\n```\n");
                    sb.Append(value: "lua_current:\n```lua\n").Append(value: Clamp(s: luaSnapshot.CurrentLua,
                            key: luaKey, field: "lua_current"))
                        .Append(value: "\n```\n");
                }
            }

            if (dataKeys != null && dataKeys.Count > 0)
                for (int i = 0; i < dataKeys.Count; i++)
                {
                    string key = dataKeys[index: i] ?? "";
                    DataOverlayVersionRecord snap = dataSnapshots != null && i < dataSnapshots.Count
                        ? dataSnapshots[index: i]
                        : null;
                    sb.Append(value: "data_key: ").Append(value: key).Append(value: '\n');
                    if (snap == null)
                    {
                        sb.Append(value: "data_revision_count: 0\n");
                        continue;
                    }

                    sb.Append(value: "data_revision_count: ").Append(value: snap.History.Count).Append(value: '\n');
                    sb.Append(value: "data_original_baseline:\n```json\n")
                        .Append(value: Clamp(s: snap.OriginalPayload, key: key, field: "data_original_baseline"))
                        .Append(value: "\n```\n");
                    sb.Append(value: "data_current:\n```json\n")
                        .Append(value: Clamp(s: snap.CurrentPayload, key: key, field: "data_current"))
                        .Append(value: "\n```\n");
                }

            return sb.ToString();
        }

        private static string Clamp(string s, string key, string field)
        {
            return VersionPromptClip.Clamp(s: s, maxChars: MaxChars, formatter: nameof(MutationStatePromptFormatter),
                key: key, field: field);
        }
    }

    /// <summary>
    /// The shared clip for stored Lua / data snapshots in versioning prompts: the kept prefix, then
    /// <c>…[+N chars]</c> on its own line inside the code fence. The snapshot is re-sent every turn unchanged, so
    /// the cut is logged once per formatter, key, field and length.
    /// </summary>
    internal static class VersionPromptClip
    {
        internal static string Clamp(string s, int maxChars, string formatter, string key, string field)
        {
            if (string.IsNullOrEmpty(value: s)) return "";

            string clipped = TruncationMarker.ClipBlock(text: s, maxChars: maxChars, droppedChars: out int dropped);
            if (dropped > 0)
                TruncationMarker.LogOnce(log: null, key: $"{formatter}|{key}|{field}|{s.Length}",
                    message: $"[{formatter}] '{key}' {field} clipped for the prompt: {s.Length} chars total -> " +
                             $"{s.Length - dropped} shown, {dropped} dropped (limit {maxChars}). Logged once per distinct snapshot.");

            return clipped;
        }
    }
}
