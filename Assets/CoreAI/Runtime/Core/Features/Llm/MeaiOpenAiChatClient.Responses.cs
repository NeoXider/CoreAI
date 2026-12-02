#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// The OpenAI Responses wire of <see cref="MeaiOpenAiChatClient"/>: <c>POST {base}/responses</c> request
    /// shaping, the non-streaming response and the streaming events. Everything it produces is the same MEAI
    /// content the Chat Completions wire produces (text, <see cref="MEAI.TextReasoningContent"/>,
    /// <see cref="MEAI.FunctionCallContent"/>, <see cref="MEAI.UsageContent"/> and finish reasons), so the tool
    /// loops, the usage tracker, the retry decorator and Stop do not depend on the surface.
    /// <para>
    /// WHY one transport loop for the shared surfaces: retries, backoff, timeouts, cancellation and the WebGL
    /// player-loop delays live in the shared loops of the main file; only the URL, the request body and the
    /// per-line parser differ, which is what this file owns.
    /// </para>
    /// </summary>
    public sealed partial class MeaiOpenAiChatClient
    {
        /// <summary>
        /// <see cref="MEAI.FunctionCallContent.AdditionalProperties"/> key carrying the Responses reasoning items
        /// (a JSON array) that preceded the call in the model output. They go back before the call on the next
        /// request so a reasoning model continues its reasoning after the tool result.
        /// </summary>
        public const string ResponsesReasoningItemsKey = "coreai.responses.reasoning_items";

        private const string LearnedReasoningSummaryOff = "reasoning.summary";
        private const string LearnedReasoningEffortFloor = "reasoning.effort.floor";
        private const string LearnedReasoningEchoOff = "reasoning.echo";

        /// <summary>
        /// Smallest <c>max_output_tokens</c> the Responses API accepts. WHY clamp: a tiny cap (a probe asking for
        /// one token) is a valid Chat Completions request but an HTTP 400 on Responses.
        /// </summary>
        private const int ResponsesMinOutputTokens = 16;

        /// <summary>
        /// Chat Completions fields a provider body may carry that have no meaning on Responses or would be rejected
        /// there. The Responses equivalents (<c>reasoning</c>, <c>max_output_tokens</c>, <c>text</c>) are written
        /// from the typed settings instead.
        /// </summary>
        private static readonly string[] ChatOnlyBodyFields =
        {
            "messages", "max_tokens", "max_completion_tokens", "reasoning_effort", "stream_options", "enable_thinking",
            "chat_template_kwargs", "thinking_budget", "reasoning_budget_tokens", "thinking", "response_format",
            "functions", "function_call", "tools", "tool_choice", "n", "logprobs", "top_logprobs", "seed", "stop",
            "frequency_penalty", "presence_penalty", "verbosity", "output_config"
        };

        /// <summary>The surface this request uses (see <see cref="OpenAiApiSurfaceResolver"/>).</summary>

        /// <summary>
        /// The effort this request expresses, by the same precedence <see cref="ApplyReasoningOptions"/> uses:
        /// the per-call value, then the endpoint value, then the legacy enable/disable switch.
        /// </summary>
        private LlmReasoningEffort ResolveRequestedEffort(MEAI.ChatOptions options)
        {
            LlmReasoningEffort effort = LlmReasoningEffort.Default;
            if (options?.AdditionalProperties?.TryGetValue(key: "coreai.reasoning", value: out object value) == true &&
                value is LlmReasoningOptions reasoning)
                effort = reasoning.Effort;

            if (effort == LlmReasoningEffort.Default) effort = _settings.ReasoningEffort;

            if (effort == LlmReasoningEffort.Default && _settings.SendReasoningControls)
                effort = _settings.EnableReasoning ? LlmReasoningEffort.Medium : LlmReasoningEffort.None;

            return effort;
        }

        private string BuildRequestUrl(LlmApiSurface surface)
        {
            string apiBase = LlmReasoningDialectResolver.NormalizeBaseUrl(apiBaseUrl: _settings.ApiBaseUrl);
            OpenAiHttpSurface protocol = OpenAiHttpSurface.For(surface: surface);
            return protocol.NormalizeBaseUrl(baseUrl: apiBase) + "/" + protocol.CompletionRoute;
        }

        private Dictionary<string, object> BuildRequestBody(List<MEAI.ChatMessage> msgs, MEAI.ChatOptions options,
            bool streaming, LlmApiSurface surface, string model)
        {
            return surface switch
            {
                LlmApiSurface.AnthropicMessages => BuildAnthropicRequestBody(msgs: msgs, options: options,
                    streaming: streaming, model: model),
                LlmApiSurface.Responses => BuildResponsesRequestBody(msgs: msgs, options: options, streaming: streaming, model: model),
                _ => BuildChatCompletionsRequestBody(msgs: msgs, options: options, streaming: streaming, model: model)
            };
        }

        internal string BuildConnectionProbeBody(string prompt, LlmApiSurface surface, int? maxTokens)
        {
            List<MEAI.ChatMessage> messages = new() { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: prompt) };
            Dictionary<string, object> body = BuildRequestBody(msgs: messages,
                options: new MEAI.ChatOptions { MaxOutputTokens = maxTokens }, streaming: false, surface: surface,
                model: _settings.Model);
            return JsonConvert.SerializeObject(value: body);
        }

        private Dictionary<string, object> BuildChatCompletionsRequestBody(List<MEAI.ChatMessage> msgs,
            MEAI.ChatOptions options, bool streaming, string model)
        {
            List<Dictionary<string, object>> messages = BuildMessagesPayload(msgs: msgs);
            List<Dictionary<string, object>> toolsList = BuildToolsPayload(options: options);

            Dictionary<string, object> reqBody = new();
            AddRequestModel(reqBody: reqBody, model: model);
            reqBody[key: "messages"] = messages;
            if (streaming)
            {
                reqBody[key: "stream"] = true;
                reqBody[key: "stream_options"] = new Dictionary<string, object> { { "include_usage", true } };
            }

            ApplyBaseRequestOptions(request: reqBody, options: options);

            if (toolsList.Count > 0) reqBody[key: "tools"] = toolsList;

            bool isGpt62 = LlmReasoningDialectResolver.IsGpt62ReasoningModel(model: model);
            ApplyProviderSpecificRequestBody(reqBody: reqBody, options: options);
            ApplyToolCallingOptions(request: reqBody, options: options, isGpt62: isGpt62);
            ApplyLearnedCapabilities(request: reqBody);
            ApplyLearnedThinking(request: reqBody);
            ApplyProviderRetryAdjustments(request: reqBody);
            if (isGpt62 &&
                reqBody.TryGetValue(key: "reasoning_effort", value: out object effort) && BelowEffortFloor(effort: effort))
                reqBody[key: "reasoning_effort"] = "low";
            return reqBody;
        }

        /// <summary>
        /// Shapes a <c>POST /responses</c> body: input items from the history, function tools in the Responses
        /// shape, <c>reasoning.effort</c> (with an automatic reasoning summary), <c>max_output_tokens</c> and
        /// <c>store:false</c>.
        /// </summary>
        private Dictionary<string, object> BuildResponsesRequestBody(List<MEAI.ChatMessage> msgs,
            MEAI.ChatOptions options, bool streaming, string model)
        {
            Dictionary<string, object> body = new();
            AddRequestModel(reqBody: body, model: model);
            JObject extra = ParseExtraBody();
            foreach (JProperty property in extra.Properties())
                if (Array.IndexOf(array: ChatOnlyBodyFields, value: property.Name) < 0 && property.Name != "input" &&
                    property.Name != "model")
                    body[key: property.Name] = property.Value;

            body[key: "input"] = BuildResponsesInput(msgs: msgs,
                echoReasoning: !HasLearnedCapability(parameter: LearnedReasoningEchoOff));
            if (streaming) body[key: "stream"] = true;
            else body.Remove(key: "stream");

            // WHY store:false: CoreAI keeps the conversation itself and sends it whole every turn, so a stored
            // copy at the provider would only duplicate player data there. A provider body can still opt in.
            if (!body.ContainsKey(key: "store")) body[key: "store"] = false;

            ApplyResponsesTools(body: body, options: options);
            ApplyResponsesTokenCap(body: body, options: options);
            ApplyResponsesReasoning(body: body, options: options, extra: extra);
            ApplyResponsesSampling(body: body, options: options);
            ApplyResponsesTextFormat(body: body, options: options, extra: extra);
            ApplyLearnedCapabilities(request: body);
            ApplyProviderRetryAdjustments(request: body);
            if (LlmReasoningDialectResolver.IsGpt62ReasoningModel(model: model) &&
                body.TryGetValue(key: "reasoning", value: out object raw))
            {
                if (raw is IDictionary<string, object> reasoning && reasoning.TryGetValue(key: "effort", value: out object effort) &&
                    BelowEffortFloor(effort: effort))
                    reasoning[key: "effort"] = "low";
                else if (raw is JObject extraReasoning && BelowEffortFloor(effort: extraReasoning["effort"]))
                    extraReasoning["effort"] = "low";
            }
            // WHY: a retry adjustment recorded on a Chat Completions attempt of the same turn may re-add one of its
            // fields; the Responses wire must still never carry them.
            foreach (string field in ChatOnlyBodyFields)
                if (field != "tools" && field != "tool_choice")
                    body.Remove(key: field);
            return body;
        }

        private JObject ParseExtraBody()
        {
            string extraBodyJson = _settings.ExtraBodyJson;
            if (string.IsNullOrWhiteSpace(value: extraBodyJson)) return new JObject();

            try
            {
                return JObject.Parse(json: extraBodyJson);
            }
            catch (Exception ex)
            {
                _log.Warn(message: $"MeaiOpenAiChatClient: ignored invalid ExtraBodyJson: {ex.Message}",
                    tag: LogTag.Llm);
                return new JObject();
            }
        }

        private void ApplyResponsesTools(Dictionary<string, object> body, MEAI.ChatOptions options)
        {
            if (!SupportsNativeToolsOn(surface: LlmApiSurface.Responses))
            {
                body.Remove(key: "parallel_tool_calls");
                return;
            }

            List<Dictionary<string, object>> tools = BuildResponsesToolsPayload(options: options);
            if (tools.Count > 0) body[key: "tools"] = tools;

            switch (options?.ToolMode)
            {
                case MEAI.NoneChatToolMode:
                    body[key: "tool_choice"] = "none";
                    break;
                case MEAI.AutoChatToolMode:
                    body[key: "tool_choice"] = "auto";
                    break;
                case MEAI.RequiredChatToolMode required:
                    body[key: "tool_choice"] = string.IsNullOrEmpty(value: required.RequiredFunctionName)
                        ? "required"
                        : new Dictionary<string, object>
                        {
                            [key: "type"] = "function",
                            [key: "name"] = required.RequiredFunctionName
                        };
                    break;
            }

            if (options?.AllowMultipleToolCalls is bool allowMultiple) body[key: "parallel_tool_calls"] = allowMultiple;
        }

        /// <summary>
        /// Function tools in the Responses shape: <c>{type, name, description, parameters, strict:false}</c>, not
        /// nested under <c>function</c> as on Chat Completions.
        /// </summary>
        /// <remarks>
        /// WHY <c>strict:false</c> is sent explicitly: Responses tries strict mode by default, which requires
        /// <c>additionalProperties:false</c> and every property required. Schemas from <c>AIFunctionFactory</c>
        /// have optional parameters, and they keep the meaning they have on Chat Completions.
        /// </remarks>
        private static List<Dictionary<string, object>> BuildResponsesToolsPayload(MEAI.ChatOptions options)
        {
            List<Dictionary<string, object>> tools = new();
            if (options?.Tools == null) return tools;

            foreach (MEAI.AITool tool in options.Tools)
            {
                if (tool is not MEAI.AIFunction function) continue;

                Dictionary<string, object> entry = new()
                {
                    { "type", "function" },
                    { "name", function.Name }
                };
                if (!string.IsNullOrEmpty(value: function.Description)) entry[key: "description"] = function.Description;
                entry[key: "parameters"] = JsonConvert.DeserializeObject(value: function.JsonSchema.ToString());
                entry[key: "strict"] = false;
                tools.Add(item: entry);
            }

            return tools;
        }

        private void ApplyResponsesTokenCap(Dictionary<string, object> body, MEAI.ChatOptions options)
        {
            int? maxTokens = ResolveRequestTokenCap(options: options);
            if (maxTokens > 0)
                body[key: "max_output_tokens"] = Math.Max(val1: ResponsesMinOutputTokens, val2: maxTokens.Value);
            else if (maxTokens.HasValue ||
                     (options?.AdditionalProperties?.TryGetValue(key: "coreai.max_tokens_resolved",
                         value: out object resolved) == true && resolved is true))
                body.Remove(key: "max_output_tokens");
        }

        private void ApplyResponsesReasoning(Dictionary<string, object> body, MEAI.ChatOptions options, JObject extra)
        {
            // WHY: dialect Off stops typed emission but leaves a provider-body value alone, as on Chat Completions.
            if (_settings.ReasoningDialect == LlmReasoningDialect.Off) return;

            if (LlmReasoningDialectResolver.IsOpenAiNonReasoningModel(apiBaseUrl: _settings.ApiBaseUrl,
                    model: RequestModel(body: body)))
            {
                body.Remove(key: "reasoning");
                return;
            }

            LlmReasoningEffort effort = ResolveRequestedEffort(options: options);
            string effortText = effort == LlmReasoningEffort.Default
                ? extra[propertyName: "reasoning_effort"]?.Type == JTokenType.String
                    ? extra[propertyName: "reasoning_effort"].Value<string>()
                    : null
                : effort.ToString().ToLowerInvariant();
            if (string.IsNullOrEmpty(value: effortText)) return;

            // WHY: Models that require Responses for tools also reject none. A rejection on another model teaches the same floor.
            bool belowFloor = BelowEffortFloor(effort: effortText);
            if (belowFloor &&
                (LlmReasoningDialectResolver.RequiresResponsesForTools(apiBaseUrl: _settings.ApiBaseUrl,
                     model: RequestModel(body: body)) ||
                 HasLearnedCapability(parameter: LearnedReasoningEffortFloor)))
                effortText = "low";

            Dictionary<string, object> reasoning = new();
            if (body.TryGetValue(key: "reasoning", value: out object provided) && provided is JObject providedReasoning)
                foreach (JProperty property in providedReasoning.Properties())
                    reasoning[key: property.Name] = property.Value;

            reasoning[key: "effort"] = effortText;
            if (effortText != "none" && !reasoning.ContainsKey(key: "summary") &&
                !HasLearnedCapability(parameter: LearnedReasoningSummaryOff))
                // WHY: the summary is the only reasoning text OpenAI streams; without it the thinking section
                // stays empty. An organization that may not request summaries gets one retry without it.
                reasoning[key: "summary"] = "auto";

            body[key: "reasoning"] = reasoning;
        }

        private void ApplyResponsesSampling(Dictionary<string, object> body, MEAI.ChatOptions options)
        {
            if (LlmReasoningDialectResolver.IsOpenAiReasoningModel(apiBaseUrl: _settings.ApiBaseUrl,
                    model: RequestModel(body: body)))
            {
                body.Remove(key: "temperature");
                body.Remove(key: "top_p");
                return;
            }

            float? temperature = options?.Temperature ?? _settings.TemperatureOverride;
            if (temperature.HasValue) SetTypedBodyValue(request: body, key: "temperature", value: temperature.Value);

            if (options?.TopP.HasValue == true) SetTypedBodyValue(request: body, key: "top_p", value: options.TopP.Value);
        }

        private static void ApplyResponsesTextFormat(Dictionary<string, object> body, MEAI.ChatOptions options,
            JObject extra)
        {
            JObject text = body.TryGetValue(key: "text", value: out object provided) && provided is JObject providedText
                ? (JObject)providedText.DeepClone()
                : new JObject();
            if (extra[propertyName: "verbosity"]?.Type == JTokenType.String && text[propertyName: "verbosity"] == null)
                text[propertyName: "verbosity"] = extra[propertyName: "verbosity"].Value<string>();

            if (options?.ResponseFormat is MEAI.ChatResponseFormatJson json)
            {
                JObject format = new();
                if (json.Schema.HasValue)
                {
                    format[propertyName: "type"] = "json_schema";
                    format[propertyName: "name"] =
                        string.IsNullOrEmpty(value: json.SchemaName) ? "response" : json.SchemaName;
                    format[propertyName: "schema"] = JToken.Parse(json: json.Schema.Value.GetRawText());
                    if (!string.IsNullOrEmpty(value: json.SchemaDescription))
                        format[propertyName: "description"] = json.SchemaDescription;
                }
                else
                {
                    format[propertyName: "type"] = "json_object";
                }

                text[propertyName: "format"] = format;
            }
            else if (options?.ResponseFormat is MEAI.ChatResponseFormatText)
            {
                text[propertyName: "format"] = new JObject { [propertyName: "type"] = "text" };
            }

            if (text.Count > 0) body[key: "text"] = text;
            else body.Remove(key: "text");
        }

        /// <summary>
        /// Maps the chat history onto Responses input items: system, user and assistant messages, a
        /// <c>function_call</c> item per call (after the reasoning items that preceded it in the model output) and
        /// a <c>function_call_output</c> item per result. Ids are paired exactly as on Chat Completions, including
        /// the deterministic synthetic ids of calls that arrived without one.
        /// </summary>
        internal static List<object> BuildResponsesInput(IReadOnlyList<MEAI.ChatMessage> msgs,
            bool echoReasoning = true)
        {
            List<object> input = new();
            Queue<string> pendingSyntheticToolCallIds = new();
            int assistantToolCallMessageIndex = 0;

            int boundary = FindCurrentTurnBoundary(messages: msgs);
            for (int index = 0; index < msgs.Count; index++)
            {
                MEAI.ChatMessage msg = msgs[index: index];
                bool replayReasoning = echoReasoning && index > boundary;
                if (msg.Role == MEAI.ChatRole.Tool)
                {
                    List<MEAI.FunctionResultContent> results =
                        msg.Contents.OfType<MEAI.FunctionResultContent>().ToList();
                    if (results.Count > 0)
                    {
                        foreach (MEAI.FunctionResultContent result in results)
                        {
                            string callId = result.CallId;
                            if (string.IsNullOrEmpty(value: callId) && pendingSyntheticToolCallIds.Count > 0)
                                callId = pendingSyntheticToolCallIds.Dequeue();

                            input.Add(item: new Dictionary<string, object>
                            {
                                { "type", "function_call_output" },
                                { "call_id", callId ?? "" },
                                { "output", FunctionResultWireText(result: result.Result) }
                            });
                        }

                        continue;
                    }
                }

                if (msg.Role == MEAI.ChatRole.Assistant)
                {
                    List<MEAI.FunctionCallContent> calls = msg.Contents.OfType<MEAI.FunctionCallContent>().ToList();
                    string text = msg.Text;
                    if (calls.Count == 0)
                    {
                        if (!string.IsNullOrEmpty(value: text))
                            input.Add(item: new Dictionary<string, object>
                                { { "role", "assistant" }, { "content", text } });
                        continue;
                    }

                    if (replayReasoning) AddEchoedReasoningItems(input: input, call: calls[index: 0]);
                    if (!string.IsNullOrEmpty(value: text))
                        input.Add(item: new Dictionary<string, object> { { "role", "assistant" }, { "content", text } });

                    for (int callIndex = 0; callIndex < calls.Count; callIndex++)
                    {
                        MEAI.FunctionCallContent call = calls[index: callIndex];
                        if (callIndex > 0 && replayReasoning) AddEchoedReasoningItems(input: input, call: call);

                        string callId = call.CallId;
                        if (string.IsNullOrEmpty(value: callId))
                        {
                            callId = $"synth_{assistantToolCallMessageIndex}_{callIndex}";
                            pendingSyntheticToolCallIds.Enqueue(item: callId);
                        }

                        input.Add(item: new Dictionary<string, object>
                        {
                            { "type", "function_call" },
                            { "call_id", callId },
                            { "name", call.Name ?? "" },
                            { "arguments", SerializeToolCallArguments(arguments: call.Arguments) }
                        });
                    }

                    assistantToolCallMessageIndex++;
                    continue;
                }

                object content = BuildResponsesMessageContent(text: msg.Text, contents: msg.Contents);
                if (content is string plain && plain.Length == 0) continue;

                input.Add(item: new Dictionary<string, object>
                {
                    { "role", msg.Role == MEAI.ChatRole.Tool ? "user" : msg.Role.ToString().ToLowerInvariant() },
                    { "content", content }
                });
            }

            return input;
        }

        /// <summary>
        /// Text alone stays a string; images become <c>input_text</c> + <c>input_image</c> parts. Reasoning text is
        /// never part of the visible content.
        /// </summary>
        private static object BuildResponsesMessageContent(string text, IList<MEAI.AIContent> contents)
        {
            List<string> imageUrls = null;
            if (contents != null)
                foreach (MEAI.AIContent content in contents)
                {
                    string url = TryGetImageUrl(content: content);
                    if (!string.IsNullOrEmpty(value: url)) (imageUrls ??= new List<string>()).Add(item: url);
                }

            if (imageUrls == null) return text ?? "";

            List<object> parts = new();
            if (!string.IsNullOrEmpty(value: text))
                parts.Add(item: new Dictionary<string, object> { { "type", "input_text" }, { "text", text } });

            foreach (string url in imageUrls)
                parts.Add(item: new Dictionary<string, object>
                {
                    { "type", "input_image" },
                    { "image_url", url },
                    { "detail", "auto" }
                });

            return parts;
        }

        private static void AddEchoedReasoningItems(List<object> input, MEAI.FunctionCallContent call)
        {
            if (call.AdditionalProperties == null ||
                !call.AdditionalProperties.TryGetValue(key: ResponsesReasoningItemsKey, value: out object stored) ||
                stored is not string json || string.IsNullOrEmpty(value: json))
                return;

            try
            {
                foreach (JToken item in JArray.Parse(json: json))
                    if (item is JObject reasoning &&
                        !string.IsNullOrEmpty(value: reasoning[propertyName: "encrypted_content"]?.ToString()))
                        input.Add(item: reasoning);
            }
            catch (JsonException)
            {
                // WHY: the echo is an optimization; a damaged copy only costs the model its earlier reasoning.
            }
        }

        /// <summary>The wire text of one tool result, shared by the shared surfaces.</summary>
        private static string FunctionResultWireText(object result)
        {
            string text = result switch
            {
                string s => s,
                // WHY: fail-closed. An image result that somehow reached the wire unlifted
                // sends its summary text only - never the image bytes as text.
                LlmToolImageResult imageResult => imageResult.Text,
                // WHY: Newtonsoft serializes System.Text.Json's JsonElement struct by
                // reflection into a useless {"ValueKind":N}, which would blind the
                // model to its own tool results - emit the element's real JSON.
                System.Text.Json.JsonElement je =>
                    je.ValueKind == System.Text.Json.JsonValueKind.String
                        ? je.GetString() ?? ""
                        : je.GetRawText(),
                null => "",
                _ => JsonConvert.SerializeObject(value: result)
            };
            return string.IsNullOrEmpty(value: text) ? "success" : text;
        }

        /// <summary>
        /// On <c>Auto</c>, an HTTP 400 from Chat Completions that names <c>/v1/responses</c> teaches this endpoint
        /// and model to use Responses for the session; the caller retries the same turn once there.
        /// </summary>
        private bool TrySelectAlternateSurface(int status, string body, OpenAiRequestCompatibility surfaceState,
            ref LlmApiSurface surface, ref bool used)
        {
            if (used || _settings.ApiSurface != LlmApiSurface.Auto) return false;

            LlmApiSurface target = OpenAiApiSurfaceResolver.SuggestedSurface(status: status, body: body,
                current: surface);
            if (target == surface) return false;

            if (OpenAiApiSurfaceResolver.TryReadSurface(compatibility: surfaceState, surface: out _)) return false;
            used = true;
            surface = target;
            return true;
        }

        private void LogSurfaceRetry(LlmApiSurface surface) =>
            _log.Warn(message: $"MeaiOpenAiChatClient: retrying on {SurfaceName(surface: surface)} for this endpoint and model.",
                tag: LogTag.Llm);

        private static bool BelowEffortFloor(object effort) => effort?.ToString() is "none" or "minimal";

        private LlmApiSurface SelectRequestSurface(LlmApiSurface surface, string model, MEAI.ChatOptions options,
            List<MEAI.ChatMessage> messages)
        {
            if (surface != LlmApiSurface.ChatCompletions || _settings.ApiSurface != LlmApiSurface.Auto ||
                !LlmReasoningDialectResolver.IsGpt62ReasoningModel(model: model))
                return surface;

            if (options?.Tools?.Count > 0 && options.ToolMode is not MEAI.NoneChatToolMode)
                return LlmApiSurface.Responses;
            foreach (MEAI.ChatMessage message in messages)
                foreach (MEAI.AIContent content in message.Contents)
                    if (content is MEAI.FunctionCallContent or MEAI.FunctionResultContent)
                        return LlmApiSurface.Responses;
            return surface;
        }

        private async Task<string> ResolveSurfaceFallbackModelAsync(LlmApiSurface surface, string model, string body,
            CancellationToken cancellationToken)
        {
            model ??= "";
            if (!_settings.UseAdvisedModelOnSurfaceFallback || surface != LlmApiSurface.Responses)
                return model;

            string served = OpenAiApiSurfaceResolver.AdvisedChatModel(body: body);
            if (LlmReasoningDialectResolver.IsOpenAiReasoningModel(apiBaseUrl: _settings.ApiBaseUrl, model: served))
                return served;

            LlmModelListing listing;
            try
            {
                listing = await _settings.ListSurfaceFallbackModelsAsync(cancellationToken: cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return model;
            }
            IReadOnlyList<string> models = listing?.Models;
            if (listing?.Ok != true || models == null || models.Contains(value: model, comparer: StringComparer.Ordinal))
                return model;

            string preferred = listing.PreferredModel;
            // WHY: a catalogue with several entries does not establish which model the proxy is serving.
            if (!string.IsNullOrEmpty(value: preferred) && models.Contains(value: preferred, comparer: StringComparer.Ordinal))
                return preferred;
            return models.Count == 1 ? models[index: 0] : null;
        }

        private string SelectedRequestModel(LlmApiSurface surface, OpenAiRequestCompatibility surfaceState)
        {
            if (_settings.UseAdvisedModelOnSurfaceFallback &&
                OpenAiApiSurfaceResolver.TryReadSurface(compatibility: surfaceState, surface: out LlmApiSurface confirmed) &&
                surface == confirmed &&
                surfaceState.TryGet(name: OpenAiRequestCompatibility.ConfirmedWireModel, value: out string model))
                return model;
            return _settings.Model;
        }

        private static void RecordTerminalSurfaceFailure(OpenAiRequestCompatibility surfaceState, LlmApiSurface surface,
            int status)
        {
            if (status is 0 or 400 or 404 or 405 or 422 || status >= 500)
                surfaceState?.RecordSurfaceResult(surface: surface, usableReply: false, attemptedAlternate: false);
        }

        /// <summary>
        /// Repairs the two Responses rejections a valid request can still meet, each once and remembered for this
        /// endpoint and model: an organization that may not request reasoning summaries, and a model that
        /// rejects reasoning effort none (or minimal), which then uses low.
        /// </summary>
        private bool TryRepairResponsesRejection(int status, string body, Dictionary<string, object> request,
            ref bool used)
        {
            if (used || status != 400 || string.IsNullOrEmpty(value: body)) return false;

            Dictionary<string, object> reasoning =
                request.TryGetValue(key: "reasoning", value: out object value) &&
                value is Dictionary<string, object> typed
                    ? typed
                    : new Dictionary<string, object>();

            string parameter = "";
            string message = "";
            try
            {
                JObject error = JObject.Parse(json: body)[propertyName: "error"] as JObject;
                parameter = error?["param"]?.Type == JTokenType.String ? error[propertyName: "param"].Value<string>() : "";
                message = error?["message"]?.Type == JTokenType.String
                    ? error[propertyName: "message"].Value<string>()
                    : "";
            }
            catch (JsonException)
            {
                return false;
            }

            string lowerParameter = parameter.ToLowerInvariant();
            string lowerMessage = message.ToLowerInvariant();
            bool aboutReasoning = lowerParameter.Length == 0 || lowerParameter == "reasoning";
            if (request.TryGetValue(key: "input", value: out object inputValue) && inputValue is List<object> input &&
                input.Any(item => item is JObject echoed && echoed[propertyName: "type"]?.ToString() == "reasoning") &&
                (lowerParameter.StartsWith(value: "input", comparisonType: StringComparison.Ordinal) ||
                 (lowerMessage.Contains(value: "reasoning") &&
                  (lowerMessage.Contains(value: "item") || lowerMessage.Contains(value: "encrypted")))))
            {
                // WHY: echoed reasoning is an optimization. A server that cannot take it back (another
                // organization's encrypted content, a stricter history check) must not fail every later turn.
                used = true;
                input.RemoveAll(item => item is JObject echoed &&
                                        echoed[propertyName: "type"]?.ToString() == "reasoning");
                RememberResponsesRepair(parameter: LearnedReasoningEchoOff,
                    warning: "the server refused echoed reasoning items; retrying once without them. Reasoning " +
                             "is not carried across tool calls for this endpoint and model during this session.");
                return true;
            }

            if (reasoning.ContainsKey(key: "summary") &&
                (lowerParameter == "reasoning.summary" || (aboutReasoning && lowerMessage.Contains(value: "summar"))))
            {
                used = true;
                reasoning.Remove(key: "summary");
                RememberResponsesRepair(parameter: LearnedReasoningSummaryOff,
                    warning: "the server refused reasoning summaries; retrying once without them. Thinking text " +
                             "stays empty for this endpoint and model during this session.");
                return true;
            }

            string effort = reasoning.TryGetValue(key: "effort", value: out object current) ? current as string : null;
            if ((effort == "none" || effort == "minimal") &&
                (lowerParameter == "reasoning.effort" ||
                 (aboutReasoning && (lowerMessage.Contains(value: "reasoning.effort") ||
                                     lowerMessage.Contains(value: "reasoning_effort") ||
                                     lowerMessage.Contains(value: "'" + effort + "'")))))
            {
                used = true;
                reasoning[key: "effort"] = "low";
                if (!reasoning.ContainsKey(key: "summary") && !HasLearnedCapability(parameter: LearnedReasoningSummaryOff))
                    reasoning[key: "summary"] = "auto";
                RememberResponsesRepair(parameter: LearnedReasoningEffortFloor,
                    warning: "the model rejected reasoning effort " + effort + "; retrying once with low. Off maps " +
                             "to low for this endpoint and model during this session.");
                return true;
            }

            return false;
        }

        private void RememberResponsesRepair(string parameter, string warning)
        {
            if (RememberCapability(name: parameter, value: ""))
                _log.Warn(message: "MeaiOpenAiChatClient: " + warning, tag: LogTag.Llm);
        }

        private bool HasLearnedCapability(string parameter)
        {
            return TryReadCapability(name: parameter, value: out _);
        }

        private ISseWireParser CreateStreamParser(LlmApiSurface surface,
            IReadOnlyDictionary<string, IEnumerable<string>> headers)
        {
            return surface switch
            {
                LlmApiSurface.AnthropicMessages => new AnthropicStreamParser(log: _log, headers: headers),
                LlmApiSurface.Responses => new ResponsesStreamParser(log: _log),
                _ => new ChatCompletionsStreamParser(log: _log, allowOrphanClose: AllowsOrphanThinkClose)
            };
        }

        /// <summary>
        /// Parses a non-streaming Responses body (<c>output</c> items, <c>usage</c>, <c>status</c>) into the same
        /// <see cref="MEAI.ChatResponse"/> shape <see cref="ParseResponse"/> builds from Chat Completions.
        /// </summary>
        /// <exception cref="LlmClientException">The body reports a failed response.</exception>
        internal static MEAI.ChatResponse ParseResponsesResponse(string json, ILog log = null)
        {
            ILog logger = log ?? NullLog.Instance;
            JObject root;
            try
            {
                root = JObject.Parse(json: json);
            }
            catch (JsonException ex)
            {
                logger.Warn(
                    message:
                    $"MeaiOpenAiChatClient: failed to parse non-streaming Responses JSON - returning empty assistant message: {ex.Message}",
                    tag: LogTag.Llm);
                return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: ""));
            }

            string status = root[propertyName: "status"]?.ToString() ?? "";
            if (status == "failed" || root[propertyName: "error"] is JObject)
                throw BuildResponsesFailure(error: root[propertyName: "error"], fallbackCode: status);

            List<MEAI.AIContent> contents = new();
            List<JObject> pendingReasoning = new();
            bool anyCall = false;
            if (root[propertyName: "output"] is JArray output)
                foreach (JToken token in output)
                {
                    if (token is not JObject item) continue;

                    string type = item[propertyName: "type"]?.ToString();
                    if (type == "reasoning")
                    {
                        string reasoningText = ReasoningItemText(item: item);
                        if (!string.IsNullOrEmpty(value: reasoningText))
                            contents.Add(item: new MEAI.TextReasoningContent(text: reasoningText));
                        JObject echo = ReasoningItemForEcho(item: item);
                        if (echo != null) pendingReasoning.Add(item: echo);
                    }
                    else if (type == "message")
                    {
                        string text = MessageItemText(item: item);
                        if (!string.IsNullOrEmpty(value: text)) contents.Add(item: new MEAI.TextContent(text: text));
                    }
                    else if (type == "function_call")
                    {
                        anyCall = true;
                        MEAI.FunctionCallContent call = BuildResponsesFunctionCall(
                            callId: item[propertyName: "call_id"]?.ToString(),
                            name: item[propertyName: "name"]?.ToString() ?? "",
                            arguments: item[propertyName: "arguments"]?.ToString(),
                            reasoningItems: pendingReasoning, log: logger);
                        pendingReasoning.Clear();
                        contents.Add(item: call);
                    }
                }

            string wireId = root[propertyName: "id"]?.ToString();
            wireId = string.IsNullOrWhiteSpace(value: wireId) ? SynthResponseId() : wireId.Trim();
            MEAI.ChatMessage assistant = new(role: MEAI.ChatRole.Assistant, contents: contents) { MessageId = wireId };
            MEAI.ChatResponse response = new(message: assistant)
            {
                ResponseId = wireId,
                FinishReason = ResponsesFinishReason(response: root, anyFunctionCall: anyCall)
            };
            string servedModel = root[propertyName: "model"]?.ToString();
            if (!string.IsNullOrWhiteSpace(value: servedModel)) response.ModelId = servedModel.Trim();

            if (root[propertyName: "usage"] is JObject usage) response.Usage = MapResponsesUsage(usage: usage);

            return response;
        }

        /// <summary>
        /// Maps Responses usage onto the Chat Completions counter names (<c>prompt_tokens</c>,
        /// <c>prompt_tokens_details.cached_tokens</c>, <c>completion_tokens_details.reasoning_tokens</c>, ...),
        /// so every usage reader downstream sees one naming whichever surface answered.
        /// </summary>
        internal static MEAI.UsageDetails MapResponsesUsage(JObject usage)
        {
            if (usage == null) return null;

            JObject chat = new();
            foreach (JProperty property in usage.Properties())
            {
                string name = property.Name switch
                {
                    "input_tokens" => "prompt_tokens",
                    "output_tokens" => "completion_tokens",
                    "input_tokens_details" => "prompt_tokens_details",
                    "output_tokens_details" => "completion_tokens_details",
                    _ => property.Name
                };
                chat[propertyName: name] = property.Value.DeepClone();
            }

            return BuildUsageDetailsFromOpenAiUsageObject(usage: chat);
        }

        private static MEAI.ChatFinishReason? ResponsesFinishReason(JObject response, bool anyFunctionCall)
        {
            string status = response == null ? "" : response[propertyName: "status"]?.ToString() ?? "";
            if (status == "incomplete")
            {
                string reason = response[propertyName: "incomplete_details"]?["reason"]?.ToString() ?? "";
                if (reason == "max_output_tokens") return MEAI.ChatFinishReason.Length;
                if (reason == "content_filter") return MEAI.ChatFinishReason.ContentFilter;
                return new MEAI.ChatFinishReason(value: string.IsNullOrEmpty(value: reason) ? "incomplete" : reason);
            }

            if (status.Length == 0 || status == "completed")
                return anyFunctionCall ? MEAI.ChatFinishReason.ToolCalls : MEAI.ChatFinishReason.Stop;

            return new MEAI.ChatFinishReason(value: status);
        }

        /// <summary>
        /// A typed failure from a <c>response.failed</c> event, an <c>error</c> event or a failed response body.
        /// </summary>
        private static LlmClientException BuildResponsesFailure(JToken error, string fallbackCode)
        {
            string code = error?["code"]?.ToString();
            if (string.IsNullOrWhiteSpace(value: code)) code = error?["type"]?.ToString();
            if (string.IsNullOrWhiteSpace(value: code)) code = string.IsNullOrEmpty(value: fallbackCode) ? "error" : fallbackCode;
            string message = error?["message"]?.ToString() ?? "";
            string lowerCode = code.ToLowerInvariant();
            int status = lowerCode.Contains(value: "rate_limit") ? 429
                : lowerCode.Contains(value: "server_error") || lowerCode.Contains(value: "internal") ||
                  lowerCode.Contains(value: "overloaded") ? 503
                : lowerCode.Contains(value: "invalid") || lowerCode.Contains(value: "context_length") ? 400
                : 502;
            LlmErrorCode errorCode = MapHttpStatus(status: status, body: code + " " + message, fallback: "");
            string safeCode = code switch
            {
                "rate_limit_exceeded" or "server_error" or "invalid_prompt" or "context_length_exceeded" or
                    "insufficient_quota" => code,
                _ => errorCode.ToString()
            };
            return new LlmClientException(message: "LLM response failed (" + safeCode + ")",
                errorCode: errorCode, httpStatus: status, providerErrorBody: error?.ToString());
        }

        private static string MessageItemText(JObject item)
        {
            JToken content = item[propertyName: "content"];
            if (content?.Type == JTokenType.String) return content.Value<string>();

            if (content is not JArray parts) return "";

            StringBuilder text = new();
            foreach (JToken part in parts)
            {
                string type = part[key: "type"]?.ToString();
                string value = type == "refusal" ? part[key: "refusal"]?.ToString() : part[key: "text"]?.ToString();
                if (!string.IsNullOrEmpty(value: value) && (type == "output_text" || type == "refusal" || type == "text"))
                    text.Append(value: value);
            }

            return text.ToString();
        }

        private static string ReasoningItemText(JObject item)
        {
            List<string> parts = new();
            foreach (string field in new[] { "summary", "content" })
                if (item[propertyName: field] is JArray entries)
                    foreach (JToken entry in entries)
                    {
                        string text = entry[key: "text"]?.ToString();
                        if (!string.IsNullOrEmpty(value: text)) parts.Add(item: text);
                    }

            return string.Join(separator: "\n\n", values: parts);
        }

        /// <summary>
        /// The reasoning item as it can go back in input, or null when it has no encrypted content. WHY only
        /// encrypted items: with <c>store:false</c> an item the server cannot decrypt would be looked up by id, and
        /// nothing is stored under that id.
        /// </summary>
        private static JObject ReasoningItemForEcho(JObject item)
        {
            string encrypted = item[propertyName: "encrypted_content"]?.Type == JTokenType.String
                ? item[propertyName: "encrypted_content"].Value<string>()
                : null;
            if (string.IsNullOrEmpty(value: encrypted)) return null;

            JObject echo = new() { [propertyName: "type"] = "reasoning" };
            if (item[propertyName: "id"] != null) echo[propertyName: "id"] = item[propertyName: "id"].DeepClone();
            echo[propertyName: "summary"] = item[propertyName: "summary"] is JArray summary
                ? summary.DeepClone()
                : new JArray();
            echo[propertyName: "encrypted_content"] = encrypted;
            return echo;
        }

        private static MEAI.FunctionCallContent BuildResponsesFunctionCall(string callId, string name,
            string arguments, IReadOnlyList<JObject> reasoningItems, ILog log)
        {
            string argsJson = string.IsNullOrWhiteSpace(value: arguments) ? "{}" : arguments;
            Dictionary<string, object> args;
            try
            {
                args = JsonConvert.DeserializeObject<Dictionary<string, object>>(value: argsJson,
                           settings: ToolExecutionPolicy.RawArgumentJsonSettings(name: name)) ??
                       new Dictionary<string, object>();
            }
            catch (JsonException ex)
            {
                log.Warn(
                    message:
                    $"MeaiOpenAiChatClient: Responses tool call '{name}' (call_id='{callId}') had malformed arguments JSON - " +
                    $"surfacing raw string via parse-error markers: {ex.Message}",
                    tag: LogTag.Llm);
                args = new Dictionary<string, object>
                {
                    { ToolCallArgumentMarkers.RawArgumentsKey, argsJson },
                    { ToolCallArgumentMarkers.ParseErrorKey, true }
                };
            }

            MEAI.FunctionCallContent call = new(
                callId: string.IsNullOrWhiteSpace(value: callId) ? $"sse_{name}_{Guid.NewGuid():N}" : callId.Trim(),
                name: name, arguments: args);
            if (reasoningItems != null && reasoningItems.Count > 0)
                call.AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                {
                    [key: ResponsesReasoningItemsKey] =
                        new JArray(content: reasoningItems.Cast<object>().ToArray()).ToString(
                            formatting: Formatting.None)
                };

            return call;
        }

        /// <summary>EditMode tests: the Responses streaming parser over every line, as one streamed attempt.</summary>
        internal static List<MEAI.ChatResponseUpdate> ParseResponsesStreamForTests(IEnumerable<string> lines)
        {
            ResponsesStreamParser parser = new(log: NullLog.Instance);
            List<MEAI.ChatResponseUpdate> updates = new();
            foreach (string line in lines)
            {
                if (parser.IsTerminalLine(line: line)) break;

                MEAI.ChatResponseUpdate update = parser.ParseLine(line: line);
                if (update != null) updates.Add(item: update);
                MEAI.ChatResponseUpdate drained = parser.DrainCompleted();
                if (drained != null) updates.Add(item: drained);
                if (parser.StreamEnded) break;
            }

            MEAI.ChatResponseUpdate flushed = parser.Flush();
            if (flushed != null) updates.Add(item: flushed);
            return updates;
        }

        /// <summary>One streamed attempt's line parser, shared by the shared surfaces in the SSE loop.</summary>
        private interface ISseWireParser
        {
            /// <summary>Changes whenever a tool-call fragment arrives (semantic progress without an update).</summary>
            int FragmentVersion { get; }

            /// <summary>Tool-call argument characters received so far in this response.</summary>
            int FedArgumentCharacters { get; }

            /// <summary>Name of the tool call that took the latest fragment.</summary>
            string LastFedToolName { get; }

            /// <summary>True once a native terminal event ended the stream (no <c>[DONE]</c> follows).</summary>
            bool StreamEnded { get; }

            /// <summary>True for a <c>data: [DONE]</c> line.</summary>
            bool IsTerminalLine(string line);

            /// <summary>Parses one SSE line; null for blanks, comments, <c>event:</c> lines and silent events.</summary>
            MEAI.ChatResponseUpdate ParseLine(string line);

            /// <summary>Tool calls complete now, in provider order (execute-as-you-stream).</summary>
            MEAI.ChatResponseUpdate DrainCompleted();

            /// <summary>Whatever is still pending when the stream ends.</summary>
            MEAI.ChatResponseUpdate Flush();
        }

        private sealed class ChatCompletionsStreamParser : ISseWireParser
        {
            private readonly SseToolCallAccumulator _accumulator;

            public ChatCompletionsStreamParser(ILog log, bool allowOrphanClose)
            {
                _accumulator = new SseToolCallAccumulator(log: log, allowOrphanClose: allowOrphanClose);
            }

            public int FragmentVersion => _accumulator.FragmentVersion;
            public int FedArgumentCharacters => _accumulator.FedArgumentCharacters;
            public string LastFedToolName => _accumulator.LastFedToolName;
            public bool StreamEnded => _accumulator.AnthropicMessageStopped;

            public bool IsTerminalLine(string line)
            {
                return IsSseDoneLine(line: line);
            }

            public MEAI.ChatResponseUpdate ParseLine(string line)
            {
                return ParseSseLine(line: line, accumulator: _accumulator);
            }

            public MEAI.ChatResponseUpdate DrainCompleted()
            {
                return _accumulator.DrainCompleted();
            }

            public MEAI.ChatResponseUpdate Flush()
            {
                MEAI.ChatResponseUpdate update = _accumulator.Flush();
                string tail = _accumulator.FlushThink(reasoning: out string reasoning);
                if (string.IsNullOrEmpty(value: tail) && string.IsNullOrEmpty(value: reasoning)) return update;

                update ??= new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "")
                    { Contents = new List<MEAI.AIContent>() };
                int at = 0;
                if (!string.IsNullOrEmpty(value: reasoning))
                    update.Contents.Insert(index: at++, item: new MEAI.TextReasoningContent(text: reasoning));
                if (!string.IsNullOrEmpty(value: tail))
                    update.Contents.Insert(index: at, item: new MEAI.TextContent(text: tail));
                return update;
            }
        }

        /// <summary>
        /// Streaming Responses events to MEAI updates. Text deltas become text, reasoning summary (and raw
        /// reasoning) deltas become <see cref="MEAI.TextReasoningContent"/>, a function call is emitted the moment
        /// its item is done, and <c>response.completed</c> / <c>response.incomplete</c> carry usage and the finish
        /// reason. <c>response.failed</c> and <c>error</c> throw a typed <see cref="LlmClientException"/>. Unknown
        /// event types are ignored, so new events from the provider cannot break a turn.
        /// </summary>
        private sealed class ResponsesStreamParser : ISseWireParser
        {
            private readonly ILog _log;
            private readonly List<PendingCall> _pending = new();
            private readonly Dictionary<string, PendingCall> _pendingByItemId = new(comparer: StringComparer.Ordinal);
            private readonly Dictionary<int, PendingCall> _pendingByOutputIndex = new();
            private readonly HashSet<string> _emittedCallIds = new(comparer: StringComparer.Ordinal);
            private readonly HashSet<string> _drainedItemIds = new(comparer: StringComparer.Ordinal);
            private readonly HashSet<int> _drainedOutputIndexes = new();
            private readonly HashSet<string> _itemsWithText = new(comparer: StringComparer.Ordinal);
            private readonly HashSet<string> _itemsWithReasoning = new(comparer: StringComparer.Ordinal);
            private readonly List<JObject> _pendingReasoningItems = new();
            private string _responseId;
            private string _syntheticId;
            private string _model;
            private string _lastReasoningPart;
            private bool _emittedReasoning;
            private bool _emittedText;
            private bool _anyFunctionCall;
            private int _nextSequence;

            public ResponsesStreamParser(ILog log)
            {
                _log = log ?? NullLog.Instance;
            }

            public int FragmentVersion { get; private set; }
            public int FedArgumentCharacters { get; private set; }
            public string LastFedToolName { get; private set; } = "";
            public bool StreamEnded { get; private set; }

            private string ResponseId => !string.IsNullOrEmpty(value: _responseId)
                ? _responseId
                : _syntheticId ??= SynthResponseId();

            public bool IsTerminalLine(string line)
            {
                return IsSseDoneLine(line: line);
            }

            public MEAI.ChatResponseUpdate ParseLine(string line)
            {
                if (!TryGetSseDataRange(line: line, start: out int start, end: out int end) || end <= start ||
                    IsSseDoneRange(line: line, start: start, end: end))
                    return null;

                JObject root;
                try
                {
                    using StringReader source = new(s: line.Substring(startIndex: start, length: end - start));
                    using JsonTextReader reader = new(reader: source) { DateParseHandling = DateParseHandling.None };
                    root = JObject.Load(reader: reader);
                    while (reader.Read())
                    {
                    }
                }
                catch (JsonException)
                {
                    throw MalformedSsePayload();
                }

                string type = root[propertyName: "type"]?.Type == JTokenType.String
                    ? root[propertyName: "type"].Value<string>()
                    : "";
                switch (type)
                {
                    case "response.created":
                    case "response.in_progress":
                    case "response.queued":
                        LatchResponse(response: root[propertyName: "response"] as JObject);
                        return null;
                    case "response.output_item.added":
                        OnItemAdded(root: root);
                        return null;
                    case "response.function_call_arguments.delta":
                        OnArgumentsDelta(root: root);
                        return null;
                    case "response.function_call_arguments.done":
                        OnArgumentsDone(root: root);
                        return null;
                    case "response.output_item.done":
                        return OnItemDone(root: root);
                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        return TextDelta(itemId: root[propertyName: "item_id"]?.ToString(),
                            delta: root[propertyName: "delta"]?.ToString());
                    case "response.output_text.done":
                    case "response.refusal.done":
                        return TextDone(itemId: root[propertyName: "item_id"]?.ToString(),
                            text: root[propertyName: type == "response.refusal.done" ? "refusal" : "text"]
                                ?.ToString());
                    case "response.reasoning_summary_text.delta":
                    case "response.reasoning_text.delta":
                        return ReasoningDelta(root: root, part: type == "response.reasoning_text.delta"
                            ? "content:" + root[propertyName: "content_index"]
                            : "summary:" + root[propertyName: "summary_index"]);
                    case "response.completed":
                    case "response.incomplete":
                        return OnCompleted(response: root[propertyName: "response"] as JObject ?? new JObject(),
                            incomplete: type == "response.incomplete");
                    case "response.failed":
                        StreamEnded = true;
                        throw BuildResponsesFailure(error: root[propertyName: "response"]?["error"],
                            fallbackCode: "response_failed");
                    case "error":
                        StreamEnded = true;
                        throw BuildResponsesFailure(error: root[propertyName: "error"] as JObject ?? root,
                            fallbackCode: "error");
                    default:
                        if (type.Length == 0 && root[propertyName: "error"] is JObject bare)
                            throw BuildResponsesFailure(error: bare, fallbackCode: "error");
                        return null;
                }
            }

            private void LatchResponse(JObject response)
            {
                if (response == null) return;

                string id = response[propertyName: "id"]?.ToString();
                if (string.IsNullOrEmpty(value: _responseId) && !string.IsNullOrWhiteSpace(value: id))
                    _responseId = id.Trim();
                string model = response[propertyName: "model"]?.ToString();
                if (!string.IsNullOrWhiteSpace(value: model)) _model = model.Trim();
            }

            private void OnItemAdded(JObject root)
            {
                if (root[propertyName: "item"] is not JObject item ||
                    item[propertyName: "type"]?.ToString() != "function_call")
                    return;

                PendingCall pending = Resolve(itemId: item[propertyName: "id"]?.ToString(),
                    outputIndex: root[propertyName: "output_index"]?.Type == JTokenType.Integer
                        ? root[propertyName: "output_index"].Value<int>()
                        : (int?)null);
                if (pending == null) return;

                Adopt(pending: pending, item: item, final: false);
            }

            private void OnArgumentsDelta(JObject root)
            {
                PendingCall pending = Resolve(itemId: root[propertyName: "item_id"]?.ToString(),
                    outputIndex: OutputIndex(root: root));
                string delta = root[propertyName: "delta"]?.ToString();
                if (pending == null || string.IsNullOrEmpty(value: delta)) return;

                pending.Arguments.Append(value: delta);
                FedArgumentCharacters += delta.Length;
                FragmentVersion++;
                if (!string.IsNullOrEmpty(value: pending.Name)) LastFedToolName = pending.Name;
            }

            private void OnArgumentsDone(JObject root)
            {
                PendingCall pending = Resolve(itemId: root[propertyName: "item_id"]?.ToString(),
                    outputIndex: OutputIndex(root: root));
                if (pending == null) return;

                string name = root[propertyName: "name"]?.ToString();
                if (!string.IsNullOrEmpty(value: name)) pending.Name = name;
                string arguments = root[propertyName: "arguments"]?.ToString();
                if (arguments != null) pending.FinalArguments = arguments;
                pending.Done = true;
                FragmentVersion++;
            }

            private MEAI.ChatResponseUpdate OnItemDone(JObject root)
            {
                if (root[propertyName: "item"] is not JObject item) return null;

                string itemType = item[propertyName: "type"]?.ToString();
                string itemId = item[propertyName: "id"]?.ToString() ?? "";
                if (itemType == "function_call")
                {
                    PendingCall pending = Resolve(itemId: itemId, outputIndex: OutputIndex(root: root));
                    if (pending != null) Adopt(pending: pending, item: item, final: true);
                    return null;
                }

                if (itemType == "message" && !_itemsWithText.Contains(item: itemId))
                    return TextDone(itemId: itemId, text: MessageItemText(item: item));

                if (itemType != "reasoning") return null;

                JObject echo = ReasoningItemForEcho(item: item);
                if (echo != null) _pendingReasoningItems.Add(item: echo);
                if (_itemsWithReasoning.Contains(item: itemId)) return null;

                string summary = ReasoningItemText(item: item);
                return string.IsNullOrEmpty(value: summary)
                    ? null
                    : ReasoningUpdate(text: (_emittedReasoning ? "\n\n" : "") + summary, itemId: itemId);
            }

            private MEAI.ChatResponseUpdate TextDelta(string itemId, string delta)
            {
                if (string.IsNullOrEmpty(value: delta)) return null;

                if (!string.IsNullOrEmpty(value: itemId)) _itemsWithText.Add(item: itemId);
                _emittedText = true;
                return Stamp(update: new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: delta));
            }

            /// <summary>
            /// The full text of an item whose deltas never arrived (a proxy that forwards only the done events).
            /// An item that already streamed its deltas yields nothing here, so text is never duplicated.
            /// </summary>
            private MEAI.ChatResponseUpdate TextDone(string itemId, string text)
            {
                if (string.IsNullOrEmpty(value: text)) return null;

                bool streamed = string.IsNullOrEmpty(value: itemId)
                    ? _emittedText
                    : _itemsWithText.Contains(item: itemId);
                return streamed ? null : TextDelta(itemId: itemId, delta: text);
            }

            private MEAI.ChatResponseUpdate ReasoningDelta(JObject root, string part)
            {
                string delta = root[propertyName: "delta"]?.ToString();
                if (string.IsNullOrEmpty(value: delta)) return null;

                string itemId = root[propertyName: "item_id"]?.ToString() ?? "";
                string key = itemId + "|" + part;
                string separator = _emittedReasoning && _lastReasoningPart != null && _lastReasoningPart != key
                    ? "\n\n"
                    : "";
                _lastReasoningPart = key;
                return ReasoningUpdate(text: separator + delta, itemId: itemId);
            }

            private MEAI.ChatResponseUpdate ReasoningUpdate(string text, string itemId)
            {
                if (!string.IsNullOrEmpty(value: itemId)) _itemsWithReasoning.Add(item: itemId);
                _emittedReasoning = true;
                MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "")
                {
                    Contents = new List<MEAI.AIContent> { new MEAI.TextReasoningContent(text: text) }
                };
                return Stamp(update: update);
            }

            private MEAI.ChatResponseUpdate OnCompleted(JObject response, bool incomplete)
            {
                StreamEnded = true;
                if (incomplete && response[propertyName: "status"] == null) response[propertyName: "status"] = "incomplete";
                LatchResponse(response: response);
                if (response != null && response[propertyName: "output"] is JArray output)
                {
                    int index = 0;
                    foreach (JToken token in output)
                    {
                        // WHY: a call whose stream events were lost still reaches the tool loop from the final
                        // output; one that was already emitted is recognised by its call id and never repeated.
                        if (token is JObject item && item[propertyName: "type"]?.ToString() == "function_call")
                        {
                            string callId = item[propertyName: "call_id"]?.ToString();
                            string itemId = item[propertyName: "id"]?.ToString();
                            bool pendingAlready = !string.IsNullOrEmpty(value: itemId) &&
                                                  _pendingByItemId.ContainsKey(key: itemId);
                            bool emitted = !string.IsNullOrEmpty(value: callId) &&
                                           _emittedCallIds.Contains(item: callId);
                            if (!emitted && (pendingAlready || !string.IsNullOrEmpty(value: callId)))
                            {
                                PendingCall pending = Resolve(itemId: itemId, outputIndex: index);
                                if (pending != null) Adopt(pending: pending, item: item, final: true);
                            }
                        }

                        index++;
                    }
                }

                MEAI.ChatResponseUpdate terminal = Drain(readyOnly: true) ??
                                                    new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant,
                                                        content: "");
                terminal.Contents ??= new List<MEAI.AIContent>();
                if (response != null && response[propertyName: "usage"] is JObject usage)
                {
                    MEAI.UsageDetails details = MapResponsesUsage(usage: usage);
                    if (details != null) terminal.Contents.Add(item: new MEAI.UsageContent(details: details));
                }

                terminal.FinishReason = ResponsesFinishReason(response: response ?? new JObject(),
                    anyFunctionCall: _anyFunctionCall || _pending.Count > 0);
                return Stamp(update: terminal);
            }

            public MEAI.ChatResponseUpdate DrainCompleted()
            {
                return Drain(readyOnly: true);
            }

            public MEAI.ChatResponseUpdate Flush()
            {
                return Drain(readyOnly: false);
            }

            /// <summary>
            /// Emits the longest prefix, in output order, of calls whose item is done (all pending calls when
            /// flushing), so a dependent pair (create, then configure) never runs out of order.
            /// </summary>
            private MEAI.ChatResponseUpdate Drain(bool readyOnly)
            {
                if (_pending.Count == 0) return null;

                _pending.Sort(comparison: (left, right) =>
                {
                    int leftIndex = left.OutputIndex ?? int.MaxValue;
                    int rightIndex = right.OutputIndex ?? int.MaxValue;
                    return leftIndex != rightIndex
                        ? leftIndex.CompareTo(value: rightIndex)
                        : left.Sequence.CompareTo(value: right.Sequence);
                });

                List<MEAI.AIContent> calls = null;
                int drained = 0;
                foreach (PendingCall pending in _pending)
                {
                    bool ready = pending.Done && !string.IsNullOrEmpty(value: pending.Name);
                    if (readyOnly && !ready) break;

                    drained++;
                    if (string.IsNullOrEmpty(value: pending.Name))
                    {
                        _log.Warn(
                            message:
                            $"MeaiOpenAiChatClient: dropped a Responses tool call without a function name (call_id='{pending.CallId ?? ""}').",
                            tag: LogTag.Llm);
                        continue;
                    }

                    MEAI.FunctionCallContent call = BuildResponsesFunctionCall(callId: pending.CallId,
                        name: pending.Name, arguments: pending.FinalArguments ?? pending.Arguments.ToString(),
                        reasoningItems: pending.ReasoningItems, log: _log);
                    _emittedCallIds.Add(item: call.CallId);
                    _anyFunctionCall = true;
                    (calls ??= new List<MEAI.AIContent>()).Add(item: call);
                }

                for (int index = 0; index < drained; index++)
                {
                    PendingCall done = _pending[index: index];
                    if (!string.IsNullOrEmpty(value: done.ItemId))
                    {
                        _pendingByItemId.Remove(key: done.ItemId);
                        _drainedItemIds.Add(item: done.ItemId);
                    }

                    if (done.OutputIndex.HasValue)
                    {
                        _pendingByOutputIndex.Remove(key: done.OutputIndex.Value);
                        _drainedOutputIndexes.Add(item: done.OutputIndex.Value);
                    }
                }

                _pending.RemoveRange(index: 0, count: drained);
                if (calls == null) return null;

                MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "") { Contents = calls };
                return Stamp(update: update);
            }

            private PendingCall Resolve(string itemId, int? outputIndex)
            {
                // WHY: a call drains at arguments.done; its item.done (and any late fragment) must not create a
                // second pending entry that would run the call twice.
                if (!string.IsNullOrEmpty(value: itemId)
                        ? _drainedItemIds.Contains(item: itemId)
                        : outputIndex.HasValue && _drainedOutputIndexes.Contains(item: outputIndex.Value))
                    return null;

                if (!string.IsNullOrEmpty(value: itemId) &&
                    _pendingByItemId.TryGetValue(key: itemId, value: out PendingCall byId))
                {
                    if (outputIndex.HasValue && !byId.OutputIndex.HasValue)
                    {
                        byId.OutputIndex = outputIndex;
                        _pendingByOutputIndex[key: outputIndex.Value] = byId;
                    }

                    return byId;
                }

                if (string.IsNullOrEmpty(value: itemId) && outputIndex.HasValue &&
                    _pendingByOutputIndex.TryGetValue(key: outputIndex.Value, value: out PendingCall byIndex))
                    return byIndex;

                PendingCall created = new()
                {
                    ItemId = itemId,
                    OutputIndex = outputIndex,
                    Sequence = _nextSequence++,
                    // WHY here: reasoning items finish before the item that follows them starts, so the ones
                    // collected so far belong to this call.
                    ReasoningItems = _pendingReasoningItems.ToList()
                };
                _pendingReasoningItems.Clear();
                _pending.Add(item: created);
                if (!string.IsNullOrEmpty(value: itemId)) _pendingByItemId[key: itemId] = created;
                if (outputIndex.HasValue) _pendingByOutputIndex[key: outputIndex.Value] = created;
                FragmentVersion++;
                return created;
            }

            private void Adopt(PendingCall pending, JObject item, bool final)
            {
                string callId = item[propertyName: "call_id"]?.ToString();
                if (!string.IsNullOrWhiteSpace(value: callId)) pending.CallId = callId;
                string name = item[propertyName: "name"]?.ToString();
                if (!string.IsNullOrEmpty(value: name))
                {
                    pending.Name = name;
                    LastFedToolName = name;
                }

                string arguments = item[propertyName: "arguments"]?.ToString();
                if (final)
                {
                    if (arguments != null) pending.FinalArguments = arguments;
                    pending.Done = true;
                }
                else if (!string.IsNullOrEmpty(value: arguments))
                {
                    pending.Arguments.Append(value: arguments);
                    FedArgumentCharacters += arguments.Length;
                }

                FragmentVersion++;
            }

            private static int? OutputIndex(JObject root)
            {
                return root[propertyName: "output_index"]?.Type == JTokenType.Integer
                    ? root[propertyName: "output_index"].Value<int>()
                    : (int?)null;
            }

            private MEAI.ChatResponseUpdate Stamp(MEAI.ChatResponseUpdate update)
            {
                update.ResponseId = ResponseId;
                update.MessageId = ResponseId;
                if (!string.IsNullOrEmpty(value: _model)) update.ModelId = _model;
                return update;
            }

            private sealed class PendingCall
            {
                public string ItemId;
                public int? OutputIndex;
                public int Sequence;
                public string CallId;
                public string Name;
                public bool Done;
                public string FinalArguments;
                public readonly StringBuilder Arguments = new();
                public List<JObject> ReasoningItems;
            }
        }
    }
}
#endif
