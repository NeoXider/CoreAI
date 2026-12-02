using System.Text;

namespace CoreAI.Ai
{
    public static class DataOverlayVersionPromptFormatter
    {
        private const int MaxChars = 8000;

        public static string Format(string overlayKey, DataOverlayVersionRecord snapshot)
        {
            if (string.IsNullOrWhiteSpace(value: overlayKey)) return "";

            StringBuilder sb = new(capacity: 256);
            sb.Append(value: "## Data_overlay_versioning\n");
            sb.Append(value: "overlay_key: ").Append(value: overlayKey.Trim()).Append(value: '\n');
            if (snapshot == null)
            {
                sb.Append(
                    value:
                    "No saved overlays for this key yet. First successful coreai_data_apply establishes baseline.\n");
                return sb.ToString();
            }

            sb.Append(value: "revision_count: ").Append(value: snapshot.History.Count).Append(value: '\n');
            sb.Append(value: "original_payload_baseline:\n```json\n");
            sb.Append(value: Clamp(s: snapshot.OriginalPayload, key: overlayKey, field: "original_payload_baseline"))
                .Append(value: "\n```\n");
            sb.Append(value: "current_payload:\n```json\n");
            sb.Append(value: Clamp(s: snapshot.CurrentPayload, key: overlayKey, field: "current_payload"))
                .Append(value: "\n```\n");
            return sb.ToString();
        }

        private static string Clamp(string s, string key, string field)
        {
            return VersionPromptClip.Clamp(s: s, maxChars: MaxChars,
                formatter: nameof(DataOverlayVersionPromptFormatter), key: key, field: field);
        }
    }
}
