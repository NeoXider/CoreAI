using System;
using System.Text.RegularExpressions;
using CoreAI.Diagnostics;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>Optional, deduplicated navigation request consumed by a host when text input is idle.</summary>
    public static class LlmSetupNavigation
    {
        private static readonly object Gate = new();
        private static readonly System.Collections.Generic.HashSet<string> Seen = new(comparer: StringComparer.Ordinal);
        private static string _pending;
        private static bool _enabled = true;

        /// <summary>Enables automatic setup navigation for subsequent failures; disabling drops queued navigation.</summary>
        public static bool Enabled
        {
            get
            {
                lock (Gate)
                {
                    return _enabled;
                }
            }
            set
            {
                lock (Gate)
                {
                    _enabled = value;
                    if (!value) _pending = null;
                }
            }
        }

        public static void Reset()
        {
            lock (Gate)
            {
                Seen.Clear();
                _pending = null;
            }
        }

        public static bool IsSetupFailure(LlmErrorCode code, string detail)
        {
            if (code == LlmErrorCode.NotConfigured || code == LlmErrorCode.RoutingError ||
                code == LlmErrorCode.AuthExpired) return true;
            string text = (detail ?? "").ToLowerInvariant();
            return text.Contains(value: "http error 403") || (text.Contains(value: "model") &&
                                                              (text.Contains(value: "not found") ||
                                                               text.Contains(value: "does not exist") ||
                                                               text.Contains(value: "model is required") ||
                                                               text.Contains(value: "unknown model") ||
                                                               text.Contains(value: "no llm model is configured") ||
                                                               text.Contains(value: "no model is configured")));
        }

        public static void Request(string failureId, string reason)
        {
            if (!Enabled) return;
            string id = string.IsNullOrEmpty(value: failureId) ? reason ?? "setup" : failureId;
            lock (Gate)
            {
                if (!Seen.Add(item: id)) return;
                _pending = reason ?? "Choose an endpoint and model, then try again.";
            }
        }

        public static bool TryTake(bool isTyping, out string reason)
        {
            lock (Gate)
            {
                reason = null;
                if (!_enabled || isTyping || _pending == null) return false;
                reason = _pending;
                _pending = null;
                return true;
            }
        }
    }

    /// <summary>
    /// Turns an LLM failure into two different strings: one for the PLAYER, one for the LOG.
    ///
    /// WHY: the chat UI once pasted <c>exception.Message</c> straight into the feed, and the player saw
    /// <c>HTTP error 403: {"error":{"message":"..."}}</c> - technical, usually truncated and useless -
    /// while the log got the same short string and lost the provider's response body. This type splits
    /// the two audiences:
    /// <list type="bullet">
    /// <item><see cref="ToUserMessage(Exception, string)"/> - one readable sentence. The phrase OUR
    ///   backend wrote for the player wins (a gateway that already said "the teacher is unavailable, try
    ///   again in a minute" knows the product better than a library does); otherwise the built-in phrase
    ///   for the <see cref="LlmErrorCode"/>.</item>
    /// <item><see cref="ToDiagnosticText"/> - the error code, the HTTP status and the retry hint.</item>
    /// </list>
    /// <para>
    /// <b>Authorship is verified, not assumed.</b> Text is shown to the player only when the error body
    /// carries the canonical backend envelope - the top-level string fields <c>error_code</c>,
    /// <c>request_id</c> and <c>message</c> (the <c>error.message</c> mirror is accepted as the carrier of
    /// the text). A raw provider (OpenAI, Anthropic, Groq, OpenRouter, a proxy's HTML page) does not emit
    /// such an envelope, so its <c>error.message</c> - in the provider's language, with model names,
    /// organisation ids and billing links - is never mistaken for a player-facing phrase. HTTP 400 is the
    /// exception: its bounded, readable rejection reason is shown so the player can correct the request. A bare
    /// <c>HTTP error 503: ...</c> from an exception message is transport text and is not shown either.
    /// Even a message from the envelope passes through the noise filter
    /// (<see cref="IsPresentableToPlayer"/>): a stack trace or traceback that leaked into the backend's
    /// message never reaches the feed.
    /// </para>
    /// Portable core: no Unity types, so the same presentation is available to any host and headless test.
    /// </summary>
    public static class LlmErrorPresentation
    {
        /// <summary>Fallback phrase used when nothing more specific is known.</summary>
        public const string DefaultUserMessage =
            "Assistant request failed due to an unexpected error. Try again.";

        /// <summary>The longest backend message that is shown to the player as-is.</summary>
        public const int MaxUserMessageLength = 400;

        // WHY: real diagnostics arrive in several shapes, and none of them is a single-space "\n at ":
        //  - .NET frames: "\r\n   at Namespace.Type.Method(...)", THREE spaces after the line break;
        //  - JavaScript frames: "\n    at fn (file.js:12:3)";
        //  - Python tracebacks: "Traceback (most recent call last):" and 'File "x.py", line 3';
        //  - the exception line itself: "ValueError: ...", "TypeError: Failed to fetch",
        //    "System.Net.Http.HttpRequestException: ...".
        // Any of these markers means the text was written for an engineer, not for the player.
        private static readonly Regex StackFramePattern = new(
            pattern: @"(?:^|[\r\n])[ \t]*at[ \t]+\S",
            options: RegexOptions.CultureInvariant);

        private static readonly Regex PythonTracebackPattern = new(
            pattern: @"Traceback \(most recent call last\)|File ""[^""]*"", line \d+",
            options: RegexOptions.CultureInvariant);

        private static readonly Regex ExceptionLinePattern = new(
            pattern: @"(?:^|[\s(\[])[A-Za-z_][\w.]*(?:Exception|Error)\s*:",
            options: RegexOptions.CultureInvariant);

        /// <summary>One readable sentence for the chat bubble. Never returns null or empty.</summary>
        public static string ToUserMessage(Exception exception, string fallback = null)
        {
            if (exception is LlmRequestFailedException requestFailed)
                return ToUserMessage(exception: requestFailed.Failure, fallback: fallback);

            if (exception is LlmClientException llmException)
                return ToUserMessage(exception: llmException, fallback: fallback);

            if (exception is LlmOperationTimeoutException) return ForErrorCode(errorCode: LlmErrorCode.Timeout);

            if (exception is OperationCanceledException) return ForErrorCode(errorCode: LlmErrorCode.Cancelled);

            return Coalesce(preferred: fallback, fallback: DefaultUserMessage);
        }

        /// <summary>One readable sentence for the chat bubble, from a typed LLM failure.</summary>
        public const string ApiKeyRequiredMessage =
            "Open F2 AI Settings > Model, paste the key and press Save.";

        private const string ApiKeyPermissionMessage =
            "Check that this key may use this model, or pick another model or endpoint in F2 AI Settings > Model.";

        private static readonly Regex OrganizationId = new(pattern: @"\borg-[a-z0-9_-]{6,}\b",
            options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Masks the actual request credential and common credential shapes before errors leave the adapter.</summary>
        public static string ScrubProviderError(string text, string authorization = null) =>
            AgentSessionRedaction.Scrub(text: text, credential: authorization);

        /// <summary>Turns a failed chat request into a category, provider reason and next action.</summary>
        public static string ForChatTurn(LlmErrorCode code, string detail, int? status = null,
            int? retryAfterSeconds = null, string body = null) =>
            ForChatTurn(code: code, detail: detail, localEndpoint: false, status: status,
                retryAfterSeconds: retryAfterSeconds, body: body);

        /// <summary>Turns a failed chat request into a player-facing message for the endpoint that served it.</summary>
        public static string ForChatTurn(LlmErrorCode code, string detail, bool localEndpoint, int? status = null,
            int? retryAfterSeconds = null, string body = null)
        {
            string reason = ExtractBackendAuthoredMessage(providerErrorBody: body);
            if (!IsPresentableToPlayer(message: reason))
            {
                reason = StripHttpErrorPrefix(message: detail);
                try
                {
                    JObject parsed = JObject.Parse(json: body ?? "{}");
                    JToken error = parsed[propertyName: "error"];
                    JToken message = (error as JObject)?["message"] ?? parsed[propertyName: "message"] ??
                                     parsed[propertyName: "detail"] ?? error;
                    if (IsNonEmptyString(token: message)) reason = message.ToString();
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    if (status > 0 && IsPresentableToPlayer(message: body)) reason = body;
                }
            }

            reason = OrganizationId.Replace(input: ScrubProviderError(text: reason).Trim(), replacement: "[redacted]");
            if (reason.Length > MaxUserMessageLength)
                reason = reason.Substring(startIndex: 0, length: MaxUserMessageLength - 3) + "...";
            if (!IsPresentableToPlayer(message: reason)) reason = "";
            if (code == LlmErrorCode.ToolResultDeliveryFailed && reason.Length > 0) return reason;
            if (code == LlmErrorCode.RoutingError && reason.Length > 0 &&
                reason != LlmCancellation.CancelledErrorText) return reason;

            string action = ForErrorCode(errorCode: code, retryAfterSeconds: retryAfterSeconds);
            if (status is 401 or 403)
            {
                if (localEndpoint)
                    return $"HTTP {status} from the local server. " +
                           (reason.Length > 0 ? reason : "The local server refused the request.");
                return DescribeAuthorizationRefusal(subject: "The server", status: status.Value, reason: reason);
            }
            if (status.HasValue && status.Value > 0)
            {
                if (status == 404)
                    action = "Check the selected model and API surface in AI Settings > Endpoints.";
                else if (code == LlmErrorCode.BackendUnavailable)
                    action = "Check the provider status or choose another endpoint in AI Settings.";
                return $"HTTP {status} from the provider. " + WithReason(reason: reason, action: action);
            }
            if (code is LlmErrorCode.Cancelled or LlmErrorCode.Timeout) return action;
            return WithReason(reason: reason, action: action);
        }

        private static string WithReason(string reason, string action)
        {
            return reason.Length == 0 || action.Contains(value: reason) ? action : reason.TrimEnd('.') + ". " + action;
        }

        internal static string DescribeAuthorizationRefusal(string subject, int status, string reason = "", bool? keySent = null)
        {
            bool checkPermission = status == 403 && keySent != false;
            string cause = checkPermission ? "the key may lack permission for this model or request" :
                "the API key is missing or not accepted";
            return $"{subject} refused the request: {cause} (HTTP {status}). " +
                   DescribeKeyState(keySent: keySent) +
                   WithReason(reason: reason, action: checkPermission ? ApiKeyPermissionMessage : ApiKeyRequiredMessage);
        }

        private static string DescribeKeyState(bool? keySent) => keySent.HasValue
            ? keySent.Value ? "The key was sent. " : "No key is set for this endpoint. "
            : "";

        internal static string WithEndpointContext(string endpoint, string message, bool? keySent = null)
        {
            if (string.IsNullOrEmpty(value: endpoint) || message.Contains(value: endpoint)) return message;
            string address = EndpointAddress(endpoint: endpoint);
            if (address.Length > 0)
                message = message.Replace(oldValue: address, newValue: "this address");
            // WHY: the reason for the failure comes before the status of any credential.
            string keyState = DescribeKeyState(keySent: keySent).TrimEnd();
            if (keyState.Length == 0) return endpoint + " - " + message;
            string separator = message.EndsWith(value: ".", comparisonType: StringComparison.Ordinal) ? " " : ". ";
            return endpoint + " - " + message + separator + keyState;
        }

        internal static bool IsLocalEndpointDescription(string endpoint) =>
            LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: EndpointAddress(endpoint: endpoint ?? ""));

        private static string EndpointAddress(string endpoint)
        {
            int parentheses = endpoint.LastIndexOf(value: " (", comparisonType: StringComparison.Ordinal);
            if (parentheses >= 0 && endpoint.EndsWith(value: ")", comparisonType: StringComparison.Ordinal))
            {
                string address = endpoint.Substring(startIndex: parentheses + 2, length: endpoint.Length - parentheses - 3);
                if (Uri.TryCreate(uriString: address, uriKind: UriKind.Absolute, result: out Uri uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    return address;
            }
            return "";
        }

        public static string ToUserMessage(LlmClientException exception, string fallback = null)
        {
            if (exception == null) return Coalesce(preferred: fallback, fallback: DefaultUserMessage);
            if (exception.ErrorCode == LlmErrorCode.ToolResultDeliveryFailed)
                return ForChatTurn(code: exception.ErrorCode, detail: exception.Message);

            if (exception.IsLocalEndpoint && exception.HttpStatus is 401 or 403)
                return ForChatTurn(code: exception.ErrorCode, detail: exception.Message, status: exception.HttpStatus,
                    body: exception.ProviderErrorBody, localEndpoint: true);

            // WHY: the body of a 401 can echo the key/token that was sent back to us (providers do that),
            // so its text never reaches the feed - the player gets the "please sign in again" phrase.
            // Same rule as the redaction in the HTTP adapters; see MeaiOpenAiChatClient.BuildHttpException.
            if (exception.HttpStatus == 401) return ApiKeyRequiredMessage;
            if (exception.HttpStatus == 403) return ApiKeyPermissionMessage;
            if (exception.HttpStatus is 400 or 404 or 422)
                return ForChatTurn(code: exception.ErrorCode, detail: exception.Message, status: exception.HttpStatus,
                    retryAfterSeconds: exception.RetryAfterSeconds, body: exception.ProviderErrorBody);
            if (IsAuthFailure(exception: exception))
                return Coalesce(preferred: fallback, fallback: ForErrorCode(errorCode: LlmErrorCode.AuthExpired));

            // WHY: Authored backend sentences may replace the generic failure text.
            string authored = ScrubProviderError(text: ExtractBackendAuthoredMessage(
                providerErrorBody: exception.ProviderErrorBody));
            if (IsPresentableToPlayer(message: authored)) return authored.Trim();

            return Coalesce(preferred: fallback,
                fallback: ForErrorCode(errorCode: exception.ErrorCode, retryAfterSeconds: exception.RetryAfterSeconds));
        }

        /// <summary>Built-in phrase for a failure category; used when nobody wrote a better one.</summary>
        public static string ForErrorCode(LlmErrorCode errorCode, int? retryAfterSeconds = null)
        {
            string retryHint = retryAfterSeconds.HasValue && retryAfterSeconds.Value > 0
                ? $" Try again in {retryAfterSeconds.Value} s."
                : "";

            switch (errorCode)
            {
                case LlmErrorCode.Timeout:
                    return "No reply before the request timed out. Try again.";
                case LlmErrorCode.Cancelled:
                    return "The request was stopped.";
                case LlmErrorCode.EmptyResponse:
                    return "The assistant returned an empty answer. Please try again.";
                case LlmErrorCode.AuthExpired:
                    return "The provider did not authorize the request. Check the endpoint credentials and permissions in AI Settings.";
                case LlmErrorCode.QuotaExceeded:
                    return "The assistant quota for this account is used up.";
                case LlmErrorCode.ClientLimitExceeded:
                    return
                        "This session has reached its local assistant limit: too many requests, or a message that is too long.";
                case LlmErrorCode.PaymentRequired:
                    return "The assistant account has run out of credit. Please tell the maintainer.";
                case LlmErrorCode.PermanentProviderError:
                    return "The assistant provider refused this request. Please tell the maintainer.";
                case LlmErrorCode.RateLimited:
                    return "Provider rate limit: too many requests." + (retryHint.Length > 0 ? retryHint : " Try again shortly.");
                case LlmErrorCode.BackendUnavailable:
                    return "No readable reply from the assistant backend. Check the connection and try again.";
                case LlmErrorCode.ProviderError:
                    return "The model provider returned an error. Try again or choose another endpoint in AI Settings.";
                case LlmErrorCode.ToolLoopLimit:
                    return "Tool-loop limit reached. Break the task into smaller steps and try again.";
                case LlmErrorCode.ToolResultDeliveryFailed:
                    return "The completed tools did not fit in the model's context. Request less or use a larger context window.";
                case LlmErrorCode.InvalidRequest:
                    return "The assistant could not process this request.";
                case LlmErrorCode.RoutingError:
                    return "No assistant backend is available. Press F2, then open AI Settings > Model to choose an endpoint or use a detected local server.";
                case LlmErrorCode.ContextLengthExceeded:
                    return "The conversation got too long for the model. Start a new chat or shorten the message.";
                case LlmErrorCode.NotConfigured:
                    return
                        "No AI model or endpoint is set up. Open F2 AI Settings, choose an endpoint and model, then try again.";
                default:
                    return DefaultUserMessage;
            }
        }

        /// <summary>
        /// Formats the failure category, HTTP status and retry hint for logs.
        /// </summary>
        public static string ToDiagnosticText(Exception exception)
        {
            if (exception is LlmRequestFailedException requestFailed) exception = requestFailed.Failure;

            if (!(exception is LlmClientException llmException)) return exception?.GetType().Name ?? "";

            string status = llmException.HttpStatus.HasValue ? $" http={llmException.HttpStatus.Value}" : "";
            string retry = llmException.RetryAfterSeconds.HasValue
                ? $" retryAfter={llmException.RetryAfterSeconds.Value}s"
                : "";
            return $"code={llmException.ErrorCode}{status}{retry}";
        }

        /// <summary>
        /// The sentence our backend wrote for the player, or "" when the body is not the canonical backend
        /// envelope. The envelope is recognised by the top-level string fields <c>error_code</c>,
        /// <c>request_id</c> and <c>message</c> (the OpenAI-like <c>error.message</c> mirror is accepted as
        /// the carrier of the text too). A bare <c>{"error":{"message":...}}</c> is returned by any
        /// provider and says nothing about authorship - for it the result is "".
        /// </summary>
        public static string ExtractBackendAuthoredMessage(string providerErrorBody)
        {
            if (string.IsNullOrWhiteSpace(value: providerErrorBody)) return "";

            try
            {
                JObject parsed = JObject.Parse(json: providerErrorBody);
                if (!IsNonEmptyString(token: parsed[propertyName: "error_code"]) ||
                    !IsNonEmptyString(token: parsed[propertyName: "request_id"])) return "";

                JToken message = parsed[propertyName: "message"];
                if (!IsNonEmptyString(token: message)) message = parsed[propertyName: "error"]?["message"];

                return IsNonEmptyString(token: message) ? message.ToString().Trim() : "";
            }
            catch (Exception)
            {
                // Not JSON (an HTML error page, proxy text, a truncated body): nobody wrote anything for
                // the player, and a parse failure must not surface as a second error.
                return "";
            }
        }

        /// <summary>
        /// Strips the <c>HTTP error 403: </c> prefix that the HTTP adapters put in front of the provider's
        /// text. A diagnostic helper: what remains is provider text and is not player-facing on its own.
        /// </summary>
        public static string StripHttpErrorPrefix(string message)
        {
            if (string.IsNullOrWhiteSpace(value: message)) return "";

            const string marker = "HTTP error ";
            if (!message.StartsWith(value: marker, comparisonType: StringComparison.OrdinalIgnoreCase))
                return message.Trim();

            int separator = message.IndexOf(value: ':', startIndex: marker.Length);
            return separator < 0 || separator + 1 >= message.Length
                ? message.Trim()
                : message.Substring(startIndex: separator + 1).Trim();
        }

        /// <summary>
        /// May this be shown to the player? JSON dumps, stack traces, tracebacks, exception lines and
        /// novel-sized bodies are diagnostics, not UI copy; for those the built-in phrase is used.
        /// Public so that hosts rendering errors themselves apply the same filter.
        /// </summary>
        public static bool IsPresentableToPlayer(string message)
        {
            if (string.IsNullOrWhiteSpace(value: message) || message.Length > MaxUserMessageLength) return false;

            string trimmed = message.Trim();
            char first = trimmed[index: 0];
            if (first == '{' || first == '[' || first == '<') return false;

            return !StackFramePattern.IsMatch(input: trimmed)
                   && !PythonTracebackPattern.IsMatch(input: trimmed)
                   && !ExceptionLinePattern.IsMatch(input: trimmed);
        }

        /// <summary>
        /// A 401-class failure: its body is treated everywhere as carrying a secret. EITHER of the two
        /// markers is enough - an adapter may classify a 401 as <see cref="LlmErrorCode.AuthExpired"/>
        /// without a status, or pass the status along under a different code.
        /// </summary>
        private static bool IsAuthFailure(LlmClientException exception)
        {
            return exception.HttpStatus == 401 || exception.ErrorCode == LlmErrorCode.AuthExpired;
        }

        private static bool IsNonEmptyString(JToken token)
        {
            return token != null && token.Type == JTokenType.String &&
                   !string.IsNullOrWhiteSpace(value: token.ToString());
        }

        private static string Coalesce(string preferred, string fallback)
        {
            return string.IsNullOrWhiteSpace(value: preferred) ? fallback : preferred.Trim();
        }
    }
}
