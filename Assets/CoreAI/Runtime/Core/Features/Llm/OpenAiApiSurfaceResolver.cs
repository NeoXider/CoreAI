using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CoreAI.Ai;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Resolves the HTTP route from endpoint configuration and provider evidence.</summary>
    public static class OpenAiApiSurfaceResolver
    {
        private static ConditionalWeakTable<IOpenAiHttpSettings, StandaloneSurface> s_standalone = new();

        private sealed class StandaloneSurface
        {
            private readonly object _gate = new();
            private (string Url, string Model, LlmApiSurface Declaration, string Key, string Authorization, object HeaderProvider) _scope;
            private OpenAiRequestCompatibility _compatibility;

            public OpenAiRequestCompatibility Get(IOpenAiHttpSettings settings)
            {
                (string Url, string Model, LlmApiSurface Declaration, string Key, string Authorization, object HeaderProvider) scope =
                    (LlmReasoningDialectResolver.NormalizeBaseUrl(apiBaseUrl: settings.ApiBaseUrl), settings.Model,
                        settings.DeclaredApiSurface, settings.ApiKey, settings.AuthorizationHeader, settings.HeaderProvider);
                lock (_gate)
                {
                    if (_compatibility != null && _scope == scope) return _compatibility;
                    _scope = scope;
                    _compatibility = new OpenAiRequestCompatibility();
                    return _compatibility;
                }
            }
        }

        /// <summary>Resolves explicit configuration without borrowing another endpoint's observations.</summary>
        public static LlmApiSurface Resolve(LlmApiSurface setting, string apiBaseUrl, string model,
            LlmApiSurface declaredSurface = LlmApiSurface.Auto) => DefaultSurface(setting: setting, declaredSurface: declaredSurface);

        /// <summary>Compatibility overload. Tools and effort do not participate in route selection.</summary>
        public static LlmApiSurface Resolve(LlmApiSurface setting, string apiBaseUrl, string model,
            bool hasFunctionTools, LlmReasoningEffort effort, LlmReasoningDialect dialect = LlmReasoningDialect.Auto)
            => Resolve(setting: setting, apiBaseUrl: apiBaseUrl, model: model);

        /// <summary>Resolves a configured HTTP endpoint using its own confirmed observations.</summary>
        public static LlmApiSurface Resolve(IOpenAiHttpSettings settings)
        {
            if (settings == null) return LlmApiSurface.ChatCompletions;
            return ResolveEndpoint(setting: settings.ApiSurface, declaredSurface: settings.DeclaredApiSurface,
                compatibility: SurfaceState(settings: settings));
        }

        internal static LlmApiSurface ResolveToolSurface(IOpenAiHttpSettings settings, bool isGpt62)
        {
            LlmApiSurface setting = settings.ApiSurface;
            if (setting != LlmApiSurface.Auto) return setting;
            return isGpt62 ? LlmApiSurface.Responses : Resolve(settings: settings);
        }

        internal static LlmApiSurface ResolveEndpoint(LlmApiSurface setting, LlmApiSurface declaredSurface,
            OpenAiRequestCompatibility compatibility)
        {
            if (setting != LlmApiSurface.Auto) return setting;
            if (TryReadSurface(compatibility: compatibility, surface: out LlmApiSurface confirmed)) return confirmed;
            return DefaultSurface(setting: setting, declaredSurface: declaredSurface);
        }

        private static LlmApiSurface DefaultSurface(LlmApiSurface setting, LlmApiSurface declaredSurface) =>
            setting != LlmApiSurface.Auto ? setting : declaredSurface != LlmApiSurface.Auto
                ? declaredSurface : LlmApiSurface.ChatCompletions;

        internal static OpenAiRequestCompatibility SurfaceState(IOpenAiHttpSettings settings) =>
            (settings as OpenAiHttpOptions)?.RequestCompatibility ??
            s_standalone.GetValue(key: settings, createValueCallback: _ => new StandaloneSurface()).Get(settings: settings);

        internal static bool TryReadSurface(OpenAiRequestCompatibility compatibility, out LlmApiSurface surface)
        {
            surface = LlmApiSurface.Auto;
            return compatibility?.TryGet(name: OpenAiRequestCompatibility.ConfirmedApiSurface, value: out string name) == true &&
                Enum.TryParse(value: name, result: out surface) && surface is LlmApiSurface.Responses or
                    LlmApiSurface.ChatCompletions or LlmApiSurface.AnthropicMessages;
        }

        /// <summary>Compatibility overload. Tools and effort do not participate in route selection.</summary>
        public static LlmApiSurface Resolve(IOpenAiHttpSettings settings, bool hasFunctionTools, LlmReasoningEffort effort)
            => Resolve(settings: settings);

        /// <summary>True when this endpoint configuration has confirmed the Responses route.</summary>
        public static bool HasLearnedResponses(IOpenAiHttpSettings settings) =>
            TryReadSurface(compatibility: SurfaceState(settings: settings), surface: out LlmApiSurface surface) &&
            surface == LlmApiSurface.Responses;

        internal static void ResetLearned() => s_standalone = new();

        /// <summary>Checks whether a failed Chat Completions request was directed to Responses.</summary>
        public static bool IsResponsesRequiredRejection(int status, string body)
            => SuggestedSurface(status: status, body: body, current: LlmApiSurface.ChatCompletions)
               == LlmApiSurface.Responses;

        private static readonly Regex SurfaceAdvice = new(pattern:
            @"\b(?:use|switch\s+to|requires?)\s+(?:the\s+)?(?:POST\s+)?[`'\""]?(?:https?://[^\s/`'\""]+)?(?:/v1)?(?<route>/chat/completions|/responses|/messages)(?![\w/-])",
            options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex NegatedAdvice = new(pattern: @"\b(?:not|never|cannot|can't|don't|avoid)\b[^.!?;,]{0,24}$",
            options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex ChatModelAdvice = new(pattern:
            @"\bfor\s+[`'""]?(?<model>(?:gpt-\d|o\d)[a-z0-9.-]*)[`'""]?\s+in\s+[`'""]?(?:/v1)?/chat/completions\b",
            options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string AdvisedChatModel(string body)
        {
            MatchCollection models = ChatModelAdvice.Matches(input: ReadEvidence(body: body));
            return models.Count == 1 ? models[0].Groups["model"].Value : "";
        }

        internal static LlmApiSurface SuggestedSurface(int status, string body, LlmApiSurface current)
        {
            if ((status != 400 && status != 404) || string.IsNullOrEmpty(value: body)) return current;

            LlmApiSurface target = current;
            string evidence = ReadEvidence(body: body);
            foreach (Match advice in SurfaceAdvice.Matches(input: evidence))
            {
                int start = Math.Max(val1: 0, val2: advice.Index - 32);
                if (NegatedAdvice.IsMatch(input: evidence.Substring(startIndex: start, length: advice.Index - start))) continue;
                LlmApiSurface candidate = advice.Groups["route"].Value.ToLowerInvariant() switch
                {
                    "/responses" => LlmApiSurface.Responses,
                    "/messages" => LlmApiSurface.AnthropicMessages,
                    _ => LlmApiSurface.ChatCompletions
                };
                if (candidate == current) continue;
                if (target != current && target != candidate) return current;
                target = candidate;
            }
            return target;
        }

        private static string ReadEvidence(string body)
        {
            try
            {
                JObject root = JObject.Parse(json: body);
                JObject error = root["error"] as JObject;
                string message = error?["message"]?.ToString() ?? root["message"]?.ToString() ?? "";
                if (error?["metadata"]?["raw"] is JValue raw && raw.Type == JTokenType.String)
                {
                    string wrapped = raw.Value<string>();
                    return message + ". " + ReadEvidenceMessage(body: wrapped);
                }
                return message;
            }
            catch (JsonException)
            {
                return body;
            }
        }

        private static string ReadEvidenceMessage(string body)
        {
            if (string.IsNullOrEmpty(value: body)) return "";
            try
            {
                JObject root = JObject.Parse(json: body);
                return (root["error"] as JObject)?["message"]?.ToString() ?? root["message"]?.ToString() ?? "";
            }
            catch (JsonException)
            {
                return body;
            }
        }
    }

    /// <summary>Wire routes and authentication shared by chat, readiness and connection checks.</summary>
    internal sealed class OpenAiHttpSurface
    {
        private static readonly OpenAiHttpSurface Chat = new(route: "chat/completions", output: "choices");
        private static readonly OpenAiHttpSurface Response = new(route: "responses", output: "output",
            inputField: "input", limitField: "max_output_tokens");
        private static readonly OpenAiHttpSurface Messages = new(route: "messages", output: "content",
            nativeHeaders: true, directCompletion: true);

        private OpenAiHttpSurface(string route, string output, string inputField = "messages",
            string limitField = "max_tokens", bool nativeHeaders = false, bool directCompletion = false)
        {
            CompletionRoute = route;
            OutputField = output;
            InputField = inputField;
            LimitField = limitField;
            RequiresNativeHeaders = nativeHeaders;
            PreferDirectCompletion = directCompletion;
        }

        internal string CompletionRoute { get; }
        internal string OutputField { get; }
        internal bool RequiresNativeHeaders { get; }
        private bool PreferDirectCompletion { get; }
        private string InputField { get; }
        private string LimitField { get; }

        internal static OpenAiHttpSurface For(LlmApiSurface surface) => surface switch
        {
            LlmApiSurface.Responses => Response,
            LlmApiSurface.AnthropicMessages => Messages,
            _ => Chat
        };

        internal string NormalizeBaseUrl(string baseUrl) => PreferDirectCompletion && baseUrl.Length > 0 &&
            !baseUrl.EndsWith(value: "/v1", comparisonType: StringComparison.Ordinal) ? baseUrl + "/v1" : baseUrl;

        internal LlmEndpointReadinessMode ProbeMode(LlmEndpointReadinessMode requested, string model) =>
            PreferDirectCompletion && !string.IsNullOrWhiteSpace(value: model) ? LlmEndpointReadinessMode.CompletionsOnly : requested;

        internal List<KeyValuePair<string, string>> NativeHeaders(string key, bool browser)
        {
            List<KeyValuePair<string, string>> headers = new()
            {
                new(key: "anthropic-version", value: OpenAiHttpConstants.AnthropicApiVersion),
                new(key: "Content-Type", value: "application/json")
            };
            if (!string.IsNullOrWhiteSpace(value: key))
                headers.Add(item: new KeyValuePair<string, string>(key: "x-api-key", value: key.Trim()));
            if (browser)
                headers.Add(item: new KeyValuePair<string, string>(key: "anthropic-dangerous-direct-browser-access", value: "true"));
            return headers;
        }

        internal void ConfigureAuthentication(LlmConnectionHttpRequest request, string key, bool browser)
        {
            request.ApiKey = RequiresNativeHeaders ? "" : key;
            if (!RequiresNativeHeaders) return;
            foreach (KeyValuePair<string, string> header in NativeHeaders(key: key, browser: browser))
                if (request.Method == "POST" || header.Key != "Content-Type")
                    request.Headers[header.Key] = header.Value;
        }

        internal string MinimalBody(string model, string prompt, int? maxTokens)
        {
            JToken input = InputField == "input" ? new JValue(value: prompt) : new JArray(content: new JObject
            {
                ["role"] = "user", ["content"] = prompt
            });
            JObject body = new() { ["model"] = model, [InputField] = input, ["stream"] = false };
            if (maxTokens.HasValue) body[LimitField] = maxTokens.Value;
            if (InputField == "input") body["store"] = false;
            return body.ToString(formatting: Formatting.None);
        }
    }
}
