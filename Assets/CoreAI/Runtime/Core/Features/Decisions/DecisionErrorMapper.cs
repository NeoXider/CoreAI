using System.Collections.Generic;
using System.Text;
using CoreAI.Ai;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Decisions
{
    /// <summary>
    /// Maps an HTTP failure of a decision endpoint onto <see cref="LlmErrorCode"/> and a named reason, and
    /// extracts a short provider message. Error bodies seen in the wild: TypeSafe <c>{"detail": ...}</c> (400) and
    /// <c>{"detail": [{"loc", "msg", "type"}]}</c> (422); OpenRouter and llama.cpp <c>{"error": {"code",
    /// "message"}}</c>. A body is never copied whole into a message, and a 401 body never at all.
    /// </summary>
    public static class DecisionErrorMapper
    {
        private const int MaxMessageChars = 300;

        /// <summary>Error category for an HTTP status and body.</summary>
        public static LlmErrorCode MapStatus(int status, string body)
        {
            string text = (body ?? "").ToLowerInvariant();
            if (status == 401 || status == 403) return LlmErrorCode.AuthExpired;

            if (status == 402) return LlmErrorCode.PaymentRequired;

            if (status == 429 || text.Contains(value: "rate limit") || text.Contains(value: "rate_limit"))
                return LlmErrorCode.RateLimited;

            if (status == 413 || IsContextOverflow(lowerText: text)) return LlmErrorCode.ContextLengthExceeded;

            if (status == 400 || status == 422) return LlmErrorCode.InvalidRequest;

            if (status == 408) return LlmErrorCode.Timeout;

            // WHY: llama-server answers 501 when the loaded model is not a decision model or cannot take images.
            // That is a property of the deployment; a replay returns the same 501, so it must not land in the
            // transient BackendUnavailable bucket that the 5xx sweep below would put it in.
            if (status == 501) return LlmErrorCode.PermanentProviderError;

            if (status == 0 || status >= 500) return LlmErrorCode.BackendUnavailable;

            if (status >= 400) return LlmErrorCode.PermanentProviderError;

            return LlmErrorCode.ProviderError;
        }

        /// <summary>Named reason for an HTTP status and body.</summary>
        public static string ReasonFor(int status, string body)
        {
            string text = (body ?? "").ToLowerInvariant();
            if (status == 501) return DecisionErrorReasons.NotADecisionModel;

            if (status == 400 || status == 422)
            {
                if ((text.Contains(value: "too many") || text.Contains(value: "at most") ||
                     text.Contains(value: "maximum")) &&
                    (text.Contains(value: "option") || text.Contains(value: "criteria") ||
                     text.Contains(value: "choice")))
                    return DecisionErrorReasons.TooManyOptions;

                if (text.Contains(value: "unsupported") || text.Contains(value: "not supported") ||
                    text.Contains(value: "unknown type") ||
                    text.Contains(value: "union_tag_invalid"))
                    return DecisionErrorReasons.UnsupportedQuestionType;
            }

            return DecisionErrorReasons.HttpError;
        }

        /// <summary>A failed result for an HTTP error response.</summary>
        /// <param name="status">HTTP status.</param>
        /// <param name="body">Response body.</param>
        /// <param name="backend">Backend name recorded on the result.</param>
        /// <param name="secret">The credential that was sent, scrubbed from the message if a body echoes it.</param>
        public static DecisionResult FromHttpFailure(int status, string body, string backend, string secret = "")
        {
            string providerMessage = status == 401 ? "[redacted auth error body]" : ExtractMessage(body: body);
            string message = Redact(text: $"Decision endpoint returned HTTP {status}" +
                                          (providerMessage.Length > 0 ? ": " + providerMessage : "."), secret: secret);
            return DecisionResult.Failure(errorCode: MapStatus(status: status, body: body),
                errorReason: ReasonFor(status: status, body: body), error: message, backend: backend,
                usage: null, httpStatus: status);
        }

        /// <summary>Short provider message from a decision error body; empty when there is none.</summary>
        public static string ExtractMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(value: body)) return "";

            string message;
            try
            {
                JToken root = JToken.Parse(json: body);
                message = root is JObject obj ? ExtractFromObject(root: obj) : "";
            }
            catch (JsonException)
            {
                message = "";
            }

            if (message.Length == 0) message = body.Trim();

            return Truncate(text: message.Replace(oldChar: '\n', newChar: ' ').Replace(oldChar: '\r', newChar: ' '));
        }

        /// <summary>Replaces every occurrence of <paramref name="secret"/> in <paramref name="text"/>.</summary>
        public static string Redact(string text, string secret)
        {
            if (string.IsNullOrEmpty(value: text) || string.IsNullOrEmpty(value: secret) || secret.Length < 4)
                return text ?? "";

            return text.Replace(oldValue: secret, newValue: "[redacted]");
        }

        private static string ExtractFromObject(JObject root)
        {
            JToken detail = root[propertyName: "detail"];
            if (detail is JValue detailValue && detailValue.Type == JTokenType.String) return (string)detailValue ?? "";

            if (detail is JArray detailItems)
            {
                List<string> parts = new();
                foreach (JToken item in detailItems)
                {
                    string msg = item?["msg"]?.ToString() ?? "";
                    string loc = item?["loc"] is JArray locArray
                        ? string.Join(separator: ".", values: locArray)
                        : "";
                    string type = item?["type"]?.ToString() ?? "";
                    StringBuilder part = new();
                    if (loc.Length > 0) part.Append(value: loc).Append(value: ": ");

                    part.Append(value: msg);
                    if (type.Length > 0) part.Append(value: " (").Append(value: type).Append(value: ')');

                    parts.Add(item: part.ToString());
                }

                return string.Join(separator: "; ", values: parts);
            }

            if (detail is JObject detailObject) return detailObject.ToString(formatting: Formatting.None);

            JToken error = root[propertyName: "error"];
            if (error is JObject errorObject) return errorObject[propertyName: "message"]?.ToString() ?? "";

            if (error is JValue errorValue && errorValue.Type == JTokenType.String) return (string)errorValue ?? "";

            return root[propertyName: "message"]?.ToString() ?? "";
        }

        private static bool IsContextOverflow(string lowerText)
        {
            return lowerText.Contains(value: "exceed_context_size") || lowerText.Contains(value: "context length") ||
                   lowerText.Contains(value: "context window") ||
                   lowerText.Contains(value: "exceeds the available context") ||
                   lowerText.Contains(value: "too many tokens") || lowerText.Contains(value: "context_length_exceeded");
        }

        private static string Truncate(string text)
        {
            return text.Length <= MaxMessageChars
                ? text
                : text.Substring(startIndex: 0, length: MaxMessageChars) + "...";
        }
    }
}
