using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// Masks credentials in diagnostic text before it leaves the process (session JSON, MCP output, journal errors):
    /// bearer tokens, <c>Authorization</c> and API-key header or field values, <c>sk-</c> style keys and key query
    /// parameters. A best-effort net under the rule that keys and headers are never recorded in the first place.
    /// </summary>
    public static class AgentSessionRedaction
    {
        /// <summary>What a masked value becomes.</summary>
        public const string Mask = "[redacted]";

        private static readonly Regex Bearer =
            new(pattern: @"(?i)\bbearer\s+[A-Za-z0-9._~+/=-]{6,}");

        private static readonly Regex HeaderValue =
            new(pattern: @"(?i)\b(authorization|proxy-authorization|x-api-key|api[-_]?key|x-goog-api-key)(\s*[:=]\s*)(?=[A-Za-z0-9._~+/=-]{8,}(?:[\s,"";}\]]|$))(?=[A-Za-z0-9._~+/=-]*[0-9_.~+/=-])[A-Za-z0-9._~+/=-]+");

        private static readonly Regex SecretKey = new(pattern: @"\b((?:sk|rk|pk)-|(?:gsk|xai|hf)_)\w[\w-]{7,}");

        private static readonly Regex JsonSecretValue =
            new(pattern: @"(?i)(""(?:token|access_token|refresh_token|api[-_]?key|authorization)""\s*:\s*"")(?:[^""\\]|\\.)*("")");

        private static readonly HashSet<string> SecretFields = new(comparer: StringComparer.OrdinalIgnoreCase)
        {
            "token", "access_token", "refresh_token", "api-key", "api_key", "apikey", "authorization", "x-api-key",
            "proxy-authorization", "x-goog-api-key"
        };

        private static readonly Regex QueryKey =
            new(pattern: @"(?i)([?&](?:key|api_key|apikey|access_token|token)=)[^&\s""]+");

        /// <summary>The text with every recognised credential replaced by <see cref="Mask"/>.</summary>
        public static string Scrub(string text, string credential = null) =>
            Scrub(text: text, credential: credential, echoedPrompt: null);

        internal static string Scrub(string text, string credential, IReadOnlyList<string> echoedPrompt)
        {
            if (string.IsNullOrEmpty(value: text)) return text ?? "";
            return ScrubValue(text: text, credentialForms: CredentialForms(credential: credential),
                echoedPrompt: echoedPrompt, depth: 0);
        }

        private static string[] CredentialForms(string credential)
        {
            string key = credential?.Trim() ?? "";
            if (key.StartsWith(value: "Bearer ", comparisonType: StringComparison.OrdinalIgnoreCase))
                key = key.Substring(startIndex: 7).Trim();
            if (key.Length == 0) return Array.Empty<string>();

            string encoded = Convert.ToBase64String(inArray: Encoding.UTF8.GetBytes(s: key));
            return new[] { key, Uri.EscapeDataString(stringToEscape: key), WebUtility.UrlEncode(value: key), encoded,
                encoded.TrimEnd(trimChar: '=').Replace(oldChar: '+', newChar: '-').Replace(oldChar: '/', newChar: '_') };
        }

        private static string ScrubValue(string text, string[] credentialForms, IReadOnlyList<string> echoedPrompt, int depth)
        {
            string trimmed = text.TrimStart();
            if (depth < 4 && trimmed.Length > 0 && trimmed[index: 0] is '{' or '[' or '"')
            {
                try
                {
                    JToken decoded = JToken.Parse(json: text);
                    if (ScrubDecoded(token: decoded, credentialForms: credentialForms, echoedPrompt: echoedPrompt, depth: depth + 1))
                        return decoded.ToString(formatting: Formatting.None);
                    return text;
                }
                catch (JsonException)
                {
                }
            }

            return ScrubText(text: text, credentialForms: credentialForms, echoedPrompt: echoedPrompt);
        }

        private static bool ScrubDecoded(JToken token, string[] credentialForms, IReadOnlyList<string> echoedPrompt, int depth)
        {
            if (token is JValue scalar && scalar.Type == JTokenType.String)
            {
                string original = (string)scalar.Value;
                string safe = ScrubValue(text: original, credentialForms: credentialForms, echoedPrompt: echoedPrompt, depth: depth);
                if (safe == original) return false;
                scalar.Value = safe;
                return true;
            }

            bool changed = false;
            if (token is JObject obj)
                foreach (JProperty property in new List<JProperty>(collection: obj.Properties()))
                {
                    JToken value = property.Value;
                    if (SecretFields.Contains(item: property.Name) && value.Type != JTokenType.Null)
                    {
                        changed |= value.ToString() != Mask;
                        property.Value = Mask;
                    }
                    else changed |= ScrubDecoded(token: value, credentialForms: credentialForms, echoedPrompt: echoedPrompt, depth: depth);

                    string name = ScrubText(text: property.Name, credentialForms: credentialForms, echoedPrompt: echoedPrompt);
                    if (name == property.Name) continue;
                    value = property.Value;
                    property.Remove();
                    obj[name] = value;
                    changed = true;
                }
            else if (token is JArray array)
                foreach (JToken item in array)
                    changed |= ScrubDecoded(token: item, credentialForms: credentialForms, echoedPrompt: echoedPrompt, depth: depth);
            return changed;
        }

        private static string ScrubText(string text, string[] credentialForms, IReadOnlyList<string> echoedPrompt)
        {
            string result = text;
            if (echoedPrompt != null)
                foreach (string prompt in echoedPrompt)
                {
                    if (result == prompt) return Mask;
                    if (prompt.Length >= 12) result = result.Replace(oldValue: prompt, newValue: Mask);
                    else if (prompt.Length >= 4 && result.Contains(value: prompt))
                        result = Regex.Replace(input: result, pattern: @"(?<!\w)" + Regex.Escape(str: prompt) + @"(?!\w)",
                            replacement: Mask);
                }

            foreach (string form in credentialForms)
                result = result.Replace(oldValue: form, newValue: Mask);
            result = JsonSecretValue.Replace(input: result, replacement: "$1" + Mask + "$2");
            result = Bearer.Replace(input: result, replacement: "Bearer " + Mask);
            result = HeaderValue.Replace(input: result, replacement: "$1$2" + Mask);
            result = SecretKey.Replace(input: result, replacement: "$1" + Mask);
            return QueryKey.Replace(input: result, replacement: "$1" + Mask);
        }
    }
}
