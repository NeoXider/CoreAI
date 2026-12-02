#if COREAI_LLM
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm.Gateway
{
    /// <summary>Optional v1 entitlement and usage protocol; server policy remains authoritative.</summary>
    public interface IGatewayServiceClient
    {
        Task<GatewayEntitlementSnapshot> CheckEntitlementAsync(string roleId,
            CancellationToken cancellationToken = default);

        Task ReportUsageAsync(GatewayUsagePayload payload, CancellationToken cancellationToken = default);
    }

    /// <summary>Unavailable is distinct from a valid positive or negative entitlement decision.</summary>
    public sealed class GatewayEntitlementSnapshot
    {
        public bool IsAvailable { get; set; }
        public bool Allowed { get; set; }
        public string ReasonCode { get; set; } = "";
        public string Message { get; set; } = "";
        public int? RetryAfterSeconds { get; set; }
        public int? HttpStatus { get; set; }
        public string PlanCode { get; set; } = "";
        public long TokensUsed { get; set; }
        public long TokensLimit { get; set; }
    }

    /// <summary>Observed CoreAiPro v1 wire fields; this is optional client analytics, not billing.</summary>
    public sealed class GatewayUsagePayload
    {
        [JsonProperty(propertyName: "trace_id")]
        public string TraceId { get; set; } = "";

        [JsonProperty(propertyName: "role_id")]
        public string RoleId { get; set; } = "";

        [JsonProperty(propertyName: "routing_profile_id")]
        public string RoutingProfileId { get; set; } = "";

        [JsonProperty(propertyName: "model")]
        public string Model { get; set; } = "";

        [JsonProperty(propertyName: "prompt_tokens")]
        public int PromptTokens { get; set; }

        [JsonProperty(propertyName: "completion_tokens")]
        public int CompletionTokens { get; set; }

        [JsonProperty(propertyName: "total_tokens")]
        public int TotalTokens { get; set; }

        [JsonProperty(propertyName: "streaming")]
        public bool Streaming { get; set; }

        [JsonProperty(propertyName: "success")]
        public bool Success { get; set; }

        [JsonProperty(propertyName: "estimated")]
        public bool Estimated { get; set; }
    }

    /// <summary>Bounded optional protocol client adapted from Neoxider CoreAiPro 0.1.0.</summary>
    public sealed class GatewayServiceClient : IGatewayServiceClient
    {
        private readonly GatewayClientOptions _options;
        private readonly IGatewayHttpTransport _transport;
        private readonly Func<string> _authorization;
        private readonly string _baseUrl;

        public GatewayServiceClient(GatewayClientOptions options, IGatewayHttpTransport transport,
            Func<string>? authorizationHeaderFactory = null)
        {
            _options = (options ?? throw new ArgumentNullException(paramName: nameof(options))).Snapshot();
            _transport = transport ?? throw new ArgumentNullException(paramName: nameof(transport));
            _authorization = authorizationHeaderFactory ?? (() => "");
            _baseUrl = GatewayClientOptions.ValidateEndpoint(endpoint: _options.GatewayBaseUrl,
                allowInsecureHttp: _options.AllowInsecureHttp).AbsoluteUri.TrimEnd(trimChar: '/');
            ValidatePath(path: _options.EntitlementPath);
            ValidatePath(path: _options.UsagePath);
        }

        public async Task<GatewayEntitlementSnapshot> CheckEntitlementAsync(string roleId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                GatewayHttpResponse response = await _transport.SendAsync(request: CreateRequest(method: "GET",
                        path: _options.EntitlementPath + "?role_id=" +
                              Uri.EscapeDataString(stringToEscape: roleId ?? ""), body: ""),
                    cancellationToken: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                string responseBody = response.BodyText ?? "";
                if (!response.IsSuccess || Encoding.UTF8.GetByteCount(s: responseBody) > _options.MaxResponseBytes)
                    return Unavailable(status: response.StatusCode, retry: RetryAfter(response: response));
                JObject body = JObject.Parse(json: responseBody);
                if (body[propertyName: "allowed"]?.Type != JTokenType.Boolean)
                    return Unavailable(status: response.StatusCode, retry: RetryAfter(response: response));
                return new GatewayEntitlementSnapshot
                {
                    IsAvailable = true,
                    Allowed = body[propertyName: "allowed"]!.Value<bool>(),
                    ReasonCode = body[propertyName: "reason_code"]?.Type == JTokenType.String
                        ? body[propertyName: "reason_code"]!.Value<string>() ?? ""
                        : "",
                    Message = body[propertyName: "message"]?.Type == JTokenType.String
                        ? body[propertyName: "message"]!.Value<string>() ?? ""
                        : "",
                    RetryAfterSeconds = body[propertyName: "retry_after_seconds"]?.Type == JTokenType.Integer
                        ? (int?)Math.Max(val1: 0,
                            val2: Math.Min(val1: int.MaxValue,
                                val2: body[propertyName: "retry_after_seconds"]!.Value<long>()))
                        : RetryAfter(response: response),
                    HttpStatus = response.StatusCode,
                    PlanCode = body[propertyName: "plan_code"]?.Type == JTokenType.String
                        ? body[propertyName: "plan_code"]!.Value<string>() ?? ""
                        : "",
                    TokensUsed = body[propertyName: "tokens_used"]?.Type == JTokenType.Integer
                        ? body[propertyName: "tokens_used"]!.Value<long>()
                        : 0,
                    TokensLimit = body[propertyName: "tokens_limit"]?.Type == JTokenType.Integer
                        ? body[propertyName: "tokens_limit"]!.Value<long>()
                        : 0
                };
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Unavailable();
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Unavailable();
            }
        }

        public async Task ReportUsageAsync(GatewayUsagePayload payload,
            CancellationToken cancellationToken = default)
        {
            if (payload == null) throw new ArgumentNullException(paramName: nameof(payload));
            cancellationToken.ThrowIfCancellationRequested();
            GatewayHttpResponse response = await _transport.SendAsync(
                request: CreateRequest(method: "POST", path: _options.UsagePath,
                    body: JsonConvert.SerializeObject(value: payload)), cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccess)
                throw new LlmClientException(message: "Gateway usage service rejected the report.",
                    errorCode: LlmErrorCode.BackendUnavailable, httpStatus: response.StatusCode,
                    retryAfterSeconds: RetryAfter(response: response));
        }

        private GatewayHttpRequest CreateRequest(string method, string path, string body)
        {
            List<KeyValuePair<string, string>> headers = new()
            {
                new KeyValuePair<string, string>(key: "Accept", value: "application/json")
            };
            string authorization = _authorization() ?? "";
            if (!string.IsNullOrWhiteSpace(value: authorization))
                headers.Add(item: new KeyValuePair<string, string>(key: "Authorization", value: authorization));
            return new GatewayHttpRequest
            {
                Method = method, Url = _baseUrl + path, JsonBody = body,
                Headers = headers, MaxResponseBytes = _options.MaxResponseBytes,
                TimeoutMilliseconds = _options.SideCallTimeoutMilliseconds
            };
        }

        private static void ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(value: path) ||
                !path.StartsWith(value: "/", comparisonType: StringComparison.Ordinal) ||
                path.StartsWith(value: "//", comparisonType: StringComparison.Ordinal) || path.Contains(value: "?") ||
                path.Contains(value: "#") ||
                path.Contains(value: "\\") || path.Contains(value: "\r") || path.Contains(value: "\n"))
                throw new ArgumentException(
                    message: "Gateway service paths must be absolute paths without query or fragment.");
        }

        private static GatewayEntitlementSnapshot Unavailable(int? status = null, int? retry = null)
        {
            return new GatewayEntitlementSnapshot { HttpStatus = status, RetryAfterSeconds = retry };
        }

        private static int? RetryAfter(GatewayHttpResponse response)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
            {
                if (!string.Equals(a: header.Key, b: "Retry-After",
                        comparisonType: StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string value in header.Value)
                    if (int.TryParse(s: value, style: NumberStyles.Integer, provider: CultureInfo.InvariantCulture,
                            result: out int seconds))
                        return Math.Max(val1: 0, val2: seconds);
            }

            return null;
        }
    }
}
#endif
