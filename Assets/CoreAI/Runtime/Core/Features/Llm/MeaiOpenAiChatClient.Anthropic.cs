#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CoreAI.Ai;
using CoreAI.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Infrastructure.Llm
{
    public sealed partial class MeaiOpenAiChatClient
    {
        private const string AnthropicPrefixBlocksKey = "coreai.anthropic.prefix_blocks";
        private const string AnthropicToolInputKey = "coreai.anthropic.tool_input";
        private const string AnthropicSuffixBlocksKey = "coreai.anthropic.suffix_blocks";
        private static readonly HeuristicTokenEstimator AnthropicCacheEstimator = new();

        internal static List<KeyValuePair<string, string>> BuildAnthropicHeaders(string key, bool browser) =>
            OpenAiHttpSurface.For(surface: LlmApiSurface.AnthropicMessages).NativeHeaders(key: key, browser: browser);

        private Dictionary<string, object> BuildAnthropicRequestBody(List<MEAI.ChatMessage> msgs,
            MEAI.ChatOptions options, bool streaming, string model)
        {
            Dictionary<string, object> body = new();
            AddRequestModel(reqBody: body, model: model);
            model = (RequestModel(body: body) ?? "").ToLowerInvariant().Replace(oldChar: '.', newChar: '-');
            int? configuredCap = ResolveRequestTokenCap(options: options);
            int maxTokens = configuredCap > 0 ? configuredCap.Value : 4096;
            // WHY: The framework's generic output cap is larger than the limits on known Claude families.
            if (model.StartsWith(value: "claude-", comparisonType: StringComparison.Ordinal))
                maxTokens = Math.Min(val1: maxTokens, val2: AnthropicOutputLimit(model: model));
            body[key: "max_tokens"] = maxTokens;
            if (streaming) body[key: "stream"] = true;
            if (options?.StopSequences?.Count > 0) body[key: "stop_sequences"] = options.StopSequences;

            JArray tools = new();
            if (SupportsNativeToolsOn(surface: LlmApiSurface.AnthropicMessages) && options?.Tools != null)
                foreach (MEAI.AITool tool in options.Tools)
                    if (tool is MEAI.AIFunction function)
                        tools.Add(item: new JObject
                        {
                            [propertyName: "name"] = function.Name,
                            [propertyName: "description"] = function.Description,
                            [propertyName: "input_schema"] = JObject.Parse(json: function.JsonSchema.GetRawText())
                        });

            bool forced = tools.Count > 0 && options?.ToolMode is MEAI.RequiredChatToolMode;
            if (tools.Count > 0)
            {
                body[key: "tools"] = tools;
                JObject choice = new() { [propertyName: "type"] = "auto" };
                if (options.ToolMode is MEAI.NoneChatToolMode) choice[propertyName: "type"] = "none";
                if (options.ToolMode is MEAI.RequiredChatToolMode required)
                {
                    if (model.StartsWith(value: "claude-opus-5-5", comparisonType: StringComparison.Ordinal) ||
                        model.StartsWith(value: "claude-sonnet-5-5", comparisonType: StringComparison.Ordinal) ||
                        model.StartsWith(value: "claude-fable-5-1", comparisonType: StringComparison.Ordinal) ||
                        model.StartsWith(value: "claude-fable-5-2", comparisonType: StringComparison.Ordinal) ||
                        model.StartsWith(value: "claude-mythos-5-1", comparisonType: StringComparison.Ordinal) ||
                        model.StartsWith(value: "claude-mythos-5-2", comparisonType: StringComparison.Ordinal))
                        throw new LlmClientException(message: "This Claude model does not support forced tool choice.",
                            errorCode: LlmErrorCode.InvalidRequest);

                    choice[propertyName: "type"] = "any";
                    if (!string.IsNullOrEmpty(value: required.RequiredFunctionName))
                    {
                        choice[propertyName: "type"] = "tool";
                        choice[propertyName: "name"] = required.RequiredFunctionName;
                    }
                }

                if (options.AllowMultipleToolCalls == false && choice[propertyName: "type"]?.ToString() != "none")
                    choice[propertyName: "disable_parallel_tool_use"] = true;
                if (options.ToolMode != null || choice.Count > 1) body[key: "tool_choice"] = choice;
            }

            ApplyAnthropicThinking(body: body, model: model, effort: ResolveRequestedEffort(options: options),
                maxTokens: maxTokens, forced: forced);

            JArray system = new();
            JArray messages = new();
            int volatileIndex = msgs.FindIndex(match: message =>
                message?.AdditionalProperties?.TryGetValue(key: LlmCompletionRequest.VolatilePromptKey,
                    value: out object marked) == true && marked is true);
            if (volatileIndex < 0)
                volatileIndex = msgs.FindLastIndex(match: message => message?.Role == MEAI.ChatRole.User &&
                    !message.Contents.Any(content => content is MEAI.FunctionResultContent));
            if (volatileIndex < 0) volatileIndex = 0;

            JObject stableHistoryEnd = null;
            JArray currentBlocks = null;
            string currentRole = null;
            for (int index = 0; index < msgs.Count; index++)
            {
                MEAI.ChatMessage message = msgs[index: index];
                if (message == null) continue;
                if (message.Role == MEAI.ChatRole.System ||
                    message.Role.ToString().Equals(value: "developer", comparisonType: StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(value: message.Text))
                        system.Add(item: AnthropicTextBlock(text: message.Text));
                    continue;
                }

                string role = message.Role == MEAI.ChatRole.Assistant ? "assistant" : "user";
                JArray blocks = AnthropicMessageBlocks(message: message, echo: index > volatileIndex);
                if (blocks.Count == 0) continue;
                if (role != currentRole)
                {
                    currentRole = role;
                    currentBlocks = new JArray();
                    messages.Add(item: new JObject
                    {
                        [propertyName: "role"] = role,
                        [propertyName: "content"] = currentBlocks
                    });
                }
                foreach (JToken block in blocks) currentBlocks.Add(content: block);
                if (index < volatileIndex) stableHistoryEnd = currentBlocks.Last as JObject;
            }

            if (system.Count > 0) body[key: "system"] = system;
            body[key: "messages"] = messages;
            ApplyAnthropicCacheBreakpoints(tools: tools, system: system, messages: messages,
                historyEnd: stableHistoryEnd, policy: _settings.AnthropicPromptCache, model: model);
            return body;
        }

        private static int AnthropicOutputLimit(string model)
        {
            if (model.StartsWith(value: "claude-opus-4-7", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-opus-4-8", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-opus-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-sonnet-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-sonnet-4-6", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-haiku-5-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-fable-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-mythos-", comparisonType: StringComparison.Ordinal))
                return 128000;
            if (model.StartsWith(value: "claude-opus-4-6", comparisonType: StringComparison.Ordinal)) return 128000;
            if (model == "claude-opus-4" || model.StartsWith(value: "claude-opus-4-2025", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-opus-4-1", comparisonType: StringComparison.Ordinal)) return 32000;
            if (model.StartsWith(value: "claude-3-", comparisonType: StringComparison.Ordinal)) return 4096;
            return 64000;
        }

        private void ApplyAnthropicThinking(Dictionary<string, object> body, string model, LlmReasoningEffort effort,
            int maxTokens, bool forced)
        {
            if (_settings.ReasoningDialect == LlmReasoningDialect.Off) effort = LlmReasoningEffort.None;
            bool thinkingOnByDefault = model.StartsWith(value: "claude-opus-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-sonnet-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-haiku-5-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-fable-", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-mythos-", comparisonType: StringComparison.Ordinal);
            if (effort == LlmReasoningEffort.Default && _settings.ThinkingBudgetTokens <= 0 && !thinkingOnByDefault) return;

            bool adaptive = LlmReasoningDialectResolver.UsesAnthropicAdaptiveThinking(model: model);
            string effortName = effort.ToString().ToLowerInvariant();
            if (effort == LlmReasoningEffort.Minimal) effortName = "low";
            if (effort == LlmReasoningEffort.XHigh &&
                (model.StartsWith(value: "claude-opus-4-6", comparisonType: StringComparison.Ordinal) ||
                 model.StartsWith(value: "claude-sonnet-4-6", comparisonType: StringComparison.Ordinal) ||
                 model.StartsWith(value: "claude-mythos-preview", comparisonType: StringComparison.Ordinal)))
                effortName = "high";
            if (effort == LlmReasoningEffort.None)
            {
                if (model.StartsWith(value: "claude-sonnet-5-5", comparisonType: StringComparison.Ordinal))
                {
                    body[key: "thinking"] = new JObject { [propertyName: "type"] = "between_tools" };
                    return;
                }
                if (model.StartsWith(value: "claude-opus-5-5", comparisonType: StringComparison.Ordinal) ||
                    model.StartsWith(value: "claude-fable-", comparisonType: StringComparison.Ordinal) ||
                    model.StartsWith(value: "claude-mythos-", comparisonType: StringComparison.Ordinal))
                    effortName = "low";
                else
                {
                    body[key: "thinking"] = new JObject { [propertyName: "type"] = "disabled" };
                    return;
                }
            }

            if (adaptive)
            {
                body[key: "thinking"] = new JObject
                {
                    [propertyName: "type"] = "adaptive", [propertyName: "display"] = "summarized"
                };
                if (effort != LlmReasoningEffort.Default)
                    body[key: "output_config"] = new JObject { [propertyName: "effort"] = effortName };
                return;
            }

            // TODO: Verify thinking support for private aliases and future Claude families before shaping them.
            if (!model.StartsWith(value: "claude-opus-4", comparisonType: StringComparison.Ordinal) &&
                !model.StartsWith(value: "claude-sonnet-4", comparisonType: StringComparison.Ordinal) &&
                !model.StartsWith(value: "claude-haiku-4-5", comparisonType: StringComparison.Ordinal) &&
                !model.StartsWith(value: "claude-3-7-sonnet", comparisonType: StringComparison.Ordinal))
                return;

            // WHY: A forced call and a manual budget cannot coexist. The mandatory call takes precedence.
            if (forced) return;
            int? budget = _settings.ThinkingBudgetTokens > 0
                ? Math.Min(val1: _settings.ThinkingBudgetTokens, val2: maxTokens - AnswerReserveTokens)
                : FixedThinkingBudget(effort: effortName, maxTokens: maxTokens, approximated: out _);
            if (budget >= MinimumThinkingBudgetTokens)
                body[key: "thinking"] = new JObject
                {
                    [propertyName: "type"] = "enabled",
                    [propertyName: "budget_tokens"] = budget.Value
                };
        }

        /// <summary>
        /// True when <paramref name="message"/> carries signed thinking from the Anthropic Messages surface: a
        /// <c>thinking</c> or <c>redacted_thinking</c> block kept next to a tool call so the current tool loop replays it
        /// unmodified. <see cref="ToolLoopCompaction"/> leaves such a loop whole.
        /// </summary>
        public static bool CarriesSignedThinking(MEAI.ChatMessage message)
        {
            if (message?.Contents == null) return false;

            foreach (MEAI.AIContent content in message.Contents)
                if (content is MEAI.FunctionCallContent call && call.AdditionalProperties != null &&
                    (HasThinkingBlock(properties: call.AdditionalProperties, key: AnthropicPrefixBlocksKey) ||
                     HasThinkingBlock(properties: call.AdditionalProperties, key: AnthropicSuffixBlocksKey)))
                    return true;

            return false;
        }

        private static bool HasThinkingBlock(MEAI.AdditionalPropertiesDictionary properties, string key)
        {
            return properties.TryGetValue(key: key, value: out object value) && value is string blocks &&
                   (blocks.Contains(value: "\"type\":\"thinking\"") ||
                    blocks.Contains(value: "\"type\":\"redacted_thinking\""));
        }

        private static JObject AnthropicTextBlock(string text)
            => new() { [propertyName: "type"] = "text", [propertyName: "text"] = text };

        private static JArray AnthropicMessageBlocks(MEAI.ChatMessage message, bool echo)
        {
            JArray blocks = new();
            bool hasWirePrefix = echo && message.Contents.OfType<MEAI.FunctionCallContent>().Any(call =>
                call.AdditionalProperties?.ContainsKey(key: AnthropicPrefixBlocksKey) == true);
            StringBuilder echoedText = hasWirePrefix ? new StringBuilder() : null;
            foreach (MEAI.AIContent content in message.Contents)
            {
                switch (content)
                {
                    case MEAI.TextContent text when !hasWirePrefix && !string.IsNullOrWhiteSpace(value: text.Text):
                        blocks.Add(item: AnthropicTextBlock(text: text.Text));
                        break;
                    case MEAI.FunctionCallContent call:
                        if (echo) AddAnthropicEcho(blocks: blocks, call: call, key: AnthropicPrefixBlocksKey,
                            echoedText: echoedText);
                        blocks.Add(item: new JObject
                        {
                            [propertyName: "type"] = "tool_use",
                            [propertyName: "id"] = call.CallId,
                            [propertyName: "name"] = call.Name,
                            [propertyName: "input"] = AnthropicToolInput(call: call)
                        });
                        if (echo) AddAnthropicEcho(blocks: blocks, call: call, key: AnthropicSuffixBlocksKey,
                            echoedText: echoedText);
                        break;
                    case MEAI.FunctionResultContent result:
                        blocks.Add(item: new JObject
                        {
                            [propertyName: "type"] = "tool_result",
                            [propertyName: "tool_use_id"] = result.CallId,
                            [propertyName: "content"] = FunctionResultWireText(result: result.Result)
                        });
                        break;
                    default:
                        string url = TryGetImageUrl(content: content);
                        if (!string.IsNullOrEmpty(value: url)) blocks.Add(item: AnthropicImageBlock(url: url));
                        break;
                }
            }
            if (hasWirePrefix)
            {
                string text = message.Text;
                if (text.StartsWith(value: echoedText.ToString(), comparisonType: StringComparison.Ordinal) &&
                    text.Length > echoedText.Length)
                {
                    string remainder = text.Substring(startIndex: echoedText.Length);
                    if (!string.IsNullOrWhiteSpace(value: remainder)) blocks.Add(item: AnthropicTextBlock(text: remainder));
                }
            }
            return blocks;
        }

        private static JObject AnthropicToolInput(MEAI.FunctionCallContent call)
        {
            string json = call.AdditionalProperties?.TryGetValue(key: AnthropicToolInputKey, value: out object original) == true
                && original is string serialized ? serialized : SerializeToolCallArguments(arguments: call.Arguments);
            try { return ReadAnthropicJson(json: json); }
            catch (LlmClientException) { return new JObject(); }
        }

        private static void AddAnthropicEcho(JArray blocks, MEAI.FunctionCallContent call, string key,
            StringBuilder echoedText)
        {
            if (call.AdditionalProperties?.TryGetValue(key: key, value: out object value) != true ||
                value is not string serialized) return;
            using StringReader source = new(s: serialized);
            using JsonTextReader reader = new(reader: source) { DateParseHandling = DateParseHandling.None };
            foreach (JObject block in JArray.Load(reader: reader).OfType<JObject>())
            {
                if (block[propertyName: "type"]?.Value<string>() == "text")
                    echoedText?.Append(value: block[propertyName: "text"]?.Value<string>());
                blocks.Add(item: block);
            }
        }

        private static JObject AnthropicImageBlock(string url)
        {
            const string marker = ";base64,";
            int base64 = url.StartsWith(value: "data:", comparisonType: StringComparison.Ordinal)
                ? url.IndexOf(value: marker, comparisonType: StringComparison.Ordinal)
                : -1;
            JObject source = base64 < 0
                ? new JObject { [propertyName: "type"] = "url", [propertyName: "url"] = url }
                : new JObject
                {
                    [propertyName: "type"] = "base64",
                    [propertyName: "media_type"] = url.Substring(startIndex: 5, length: base64 - 5),
                    [propertyName: "data"] = url.Substring(startIndex: base64 + marker.Length)
                };
            return new JObject { [propertyName: "type"] = "image", [propertyName: "source"] = source };
        }

        internal static int AnthropicCacheMinimum(string model)
        {
            if (model.StartsWith(value: "claude-sonnet-5-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-haiku-5-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-opus-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-fable-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-mythos-5", comparisonType: StringComparison.Ordinal)) return 512;
            if (model.StartsWith(value: "claude-opus-4-7", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-mythos-preview", comparisonType: StringComparison.Ordinal)) return 2048;
            if (model.StartsWith(value: "claude-sonnet-4", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-sonnet-5", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-opus-4-8", comparisonType: StringComparison.Ordinal) ||
                model.StartsWith(value: "claude-opus-4-1", comparisonType: StringComparison.Ordinal) ||
                model == "claude-opus-4" || model.StartsWith(value: "claude-opus-4-2025", comparisonType: StringComparison.Ordinal))
                return 1024;
            // TODO: Verify the minimum for unlisted model aliases. Use the largest documented floor meanwhile.
            return 4096;
        }

        private static void ApplyAnthropicCacheBreakpoints(JArray tools, JArray system, JArray messages,
            JObject historyEnd, AnthropicPromptCache policy, string model)
        {
            if (policy == AnthropicPromptCache.Disabled) return;
            int minimum = AnthropicCacheMinimum(model: model);
            int tokens = 0;
            foreach (JObject tool in tools.OfType<JObject>())
                tokens += AnthropicCacheEstimator.EstimateText(text: tool.ToString(formatting: Formatting.None));
            if (tools.Last is JObject lastTool && tokens >= minimum)
                AddAnthropicBreakpoint(block: lastTool, policy: policy);

            foreach (JObject block in system.OfType<JObject>())
                tokens += AnthropicCacheEstimator.EstimateText(text: block[propertyName: "text"]?.Value<string>());
            if (system.Last is JObject lastSystem && tokens >= minimum)
                AddAnthropicBreakpoint(block: lastSystem, policy: policy);

            if (historyEnd == null) return;
            foreach (JObject message in messages.OfType<JObject>())
                foreach (JObject block in message[propertyName: "content"].OfType<JObject>())
                {
                    string type = block[propertyName: "type"]?.Value<string>();
                    if (type != "image") tokens += AnthropicCacheEstimator.EstimateText(text: type == "text"
                        ? block[propertyName: "text"]?.Value<string>()
                        : block.ToString(formatting: Formatting.None));
                    if (!ReferenceEquals(objA: block, objB: historyEnd)) continue;
                    if (tokens >= minimum) AddAnthropicBreakpoint(block: block, policy: policy);
                    return;
                }
        }

        private static void AddAnthropicBreakpoint(JObject block, AnthropicPromptCache policy)
        {
            JObject cache = new() { [propertyName: "type"] = "ephemeral" };
            if (policy == AnthropicPromptCache.OneHour) cache[propertyName: "ttl"] = "1h";
            block[propertyName: "cache_control"] = cache;
        }

        private static MEAI.ChatResponse ParseAnthropicResponse(string json, ILog log)
        {
            JObject root = ReadAnthropicJson(json: json);
            if (root[propertyName: "error"] is JObject error) throw AnthropicFailure(error: error, headers: null);
            AnthropicContentAssembly assembly = new(log: log);
            List<MEAI.AIContent> contents = new();
            if (root[propertyName: "content"] is JArray blocks)
                foreach (JObject block in blocks.OfType<JObject>())
                {
                    MEAI.AIContent visible = AnthropicVisible(block: block);
                    if (visible != null) contents.Add(item: visible);
                    MEAI.FunctionCallContent call = assembly.CompleteBlock(block: block);
                    if (call != null) contents.Add(item: call);
                }
            assembly.CompleteMessage();
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: contents))
            {
                ResponseId = root[propertyName: "id"]?.Value<string>() ?? SynthResponseId(),
                ModelId = root[propertyName: "model"]?.Value<string>(),
                FinishReason = AnthropicFinish(reason: root[propertyName: "stop_reason"]?.Value<string>()),
                Usage = root[propertyName: "usage"] is JObject usage
                    ? BuildUsageDetailsFromOpenAiUsageObject(usage: usage)
                    : null
            };
        }

        private static JObject ReadAnthropicJson(string json)
        {
            try
            {
                using StringReader source = new(s: json);
                using JsonTextReader reader = new(reader: source) { DateParseHandling = DateParseHandling.None };
                JObject result = JObject.Load(reader: reader);
                while (reader.Read()) { }
                return result;
            }
            catch (JsonException) { throw MalformedSsePayload(); }
        }

        private static MEAI.AIContent AnthropicVisible(JObject block)
        {
            return block[propertyName: "type"]?.Value<string>() switch
            {
                "text" when !string.IsNullOrEmpty(value: block[propertyName: "text"]?.Value<string>())
                    => new MEAI.TextContent(text: block[propertyName: "text"].Value<string>()),
                "thinking" when !string.IsNullOrEmpty(value: block[propertyName: "thinking"]?.Value<string>())
                    => new MEAI.TextReasoningContent(text: block[propertyName: "thinking"].Value<string>()),
                _ => null
            };
        }

        private static MEAI.ChatFinishReason AnthropicFinish(string reason)
            => MapFinishReason(value: string.IsNullOrEmpty(value: reason) ? "end_turn" : reason);

        private static LlmClientException AnthropicFailure(JObject error,
            IReadOnlyDictionary<string, IEnumerable<string>> headers)
        {
            int status = error[propertyName: "type"]?.Value<string>() switch
            {
                "invalid_request_error" => 400,
                "authentication_error" => 401,
                "billing_error" => 402,
                "permission_error" => 403,
                "not_found_error" => 404,
                "request_too_large" => 413,
                "rate_limit_error" => 429,
                "overloaded_error" => 529,
                _ => 500
            };
            // WHY: Raw streamed error details may echo the credential or private prompt data.
            return new LlmClientException(message: $"Anthropic Messages reported an upstream error ({status}).",
                errorCode: MapHttpStatus(status: status, body: error.ToString(formatting: Formatting.None), fallback: ""),
                httpStatus: status, retryAfterSeconds: TryParseRetryAfterHeaders(headers: headers));
        }

        private sealed class AnthropicContentAssembly
        {
            private readonly ILog _log;
            private readonly JArray _pending = new();
            private MEAI.FunctionCallContent _lastCall;

            public AnthropicContentAssembly(ILog log) => _log = log;

            public MEAI.FunctionCallContent CompleteBlock(JObject block)
            {
                switch (block[propertyName: "type"]?.Value<string>())
                {
                    case "text":
                        if (!string.IsNullOrWhiteSpace(value: block[propertyName: "text"]?.Value<string>()))
                            _pending.Add(item: block);
                        return null;
                    case "thinking":
                    case "redacted_thinking":
                        _pending.Add(item: block);
                        return null;
                    case "tool_use":
                        _lastCall = BuildResponsesFunctionCall(callId: block[propertyName: "id"]?.Value<string>(),
                            name: block[propertyName: "name"]?.Value<string>(),
                            arguments: block[propertyName: "input"]?.ToString(formatting: Formatting.None),
                            reasoningItems: null, log: _log);
                        _lastCall.AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                        {
                            [key: AnthropicPrefixBlocksKey] = _pending.ToString(formatting: Formatting.None)
                        };
                        if (block[propertyName: "input"] is JObject input)
                            _lastCall.AdditionalProperties[key: AnthropicToolInputKey] = input.ToString(formatting: Formatting.None);
                        _pending.Clear();
                        return _lastCall;
                    default:
                        return null;
                }
            }

            public void CompleteMessage()
            {
                if (_lastCall != null && _pending.Count > 0)
                    _lastCall.AdditionalProperties[key: AnthropicSuffixBlocksKey] =
                        _pending.ToString(formatting: Formatting.None);
            }
        }

        private sealed class AnthropicStreamParser : ISseWireParser
        {
            private readonly AnthropicContentAssembly _assembly;
            private readonly IReadOnlyDictionary<string, IEnumerable<string>> _headers;
            private readonly Dictionary<int, AnthropicStreamBlock> _blocks = new();
            private readonly JObject _usage = new();
            private string _id = SynthResponseId();
            private string _model;
            private string _finish;

            public AnthropicStreamParser(ILog log, IReadOnlyDictionary<string, IEnumerable<string>> headers)
            {
                _assembly = new AnthropicContentAssembly(log: log);
                _headers = headers;
            }

            public int FragmentVersion { get; private set; }
            public int FedArgumentCharacters { get; private set; }
            public string LastFedToolName { get; private set; } = "";
            public bool StreamEnded { get; private set; }
            public bool IsTerminalLine(string line) => false;
            public MEAI.ChatResponseUpdate DrainCompleted() => null;
            public MEAI.ChatResponseUpdate Flush() => null;

            public MEAI.ChatResponseUpdate ParseLine(string line)
            {
                if (!TryGetSseDataRange(line: line, start: out int start, end: out int end) || end <= start)
                    return null;
                JObject evt = ReadAnthropicJson(json: line.Substring(startIndex: start, length: end - start));
                int index = evt[propertyName: "index"]?.Value<int>() ?? 0;
                switch (evt[propertyName: "type"]?.Value<string>())
                {
                    case "message_start":
                        JToken message = evt[propertyName: "message"];
                        _id = message?["id"]?.Value<string>() ?? _id;
                        _model = message?["model"]?.Value<string>();
                        MergeUsage(usage: message?["usage"] as JObject);
                        return null;
                    case "content_block_start" when evt[propertyName: "content_block"] is JObject block:
                        _blocks[key: index] = new AnthropicStreamBlock(block: block);
                        MEAI.AIContent initial = AnthropicVisible(block: block);
                        return initial == null ? null : Update(content: initial);
                    case "content_block_delta" when _blocks.TryGetValue(key: index, value: out AnthropicStreamBlock pending):
                        return ApplyDelta(pending: pending, delta: evt[propertyName: "delta"]);
                    case "content_block_stop" when _blocks.TryGetValue(key: index, value: out AnthropicStreamBlock complete):
                        _blocks.Remove(key: index);
                        MEAI.FunctionCallContent call = _assembly.CompleteBlock(block: complete.Finish());
                        return call == null ? null : Update(content: call);
                    case "message_delta":
                        _finish = evt[propertyName: "delta"]?["stop_reason"]?.Value<string>() ?? _finish;
                        MergeUsage(usage: evt[propertyName: "usage"] as JObject);
                        return null;
                    case "message_stop":
                        _assembly.CompleteMessage();
                        StreamEnded = true;
                        MEAI.ChatResponseUpdate final = Update(content: null);
                        final.FinishReason = AnthropicFinish(reason: _finish);
                        MEAI.UsageDetails usage = BuildUsageDetailsFromOpenAiUsageObject(usage: _usage);
                        if (usage != null) final.Contents.Add(item: new MEAI.UsageContent(details: usage));
                        return final;
                    case "error" when evt[propertyName: "error"] is JObject error:
                        throw AnthropicFailure(error: error, headers: _headers);
                    default:
                        return null;
                }
            }

            private MEAI.ChatResponseUpdate ApplyDelta(AnthropicStreamBlock pending, JToken delta)
            {
                string field = delta?["type"]?.Value<string>() switch
                {
                    "text_delta" => "text",
                    "thinking_delta" => "thinking",
                    "signature_delta" => "signature",
                    "input_json_delta" => "partial_json",
                    _ => null
                };
                if (field == null) return null;
                string fragment = delta[key: field]?.Value<string>();
                if (string.IsNullOrEmpty(value: fragment)) return null;
                pending.Append(field: field, value: fragment);
                FragmentVersion++;
                if (field == "partial_json")
                {
                    LastFedToolName = pending.Name;
                    FedArgumentCharacters += fragment.Length;
                }
                return field switch
                {
                    "text" => Update(content: new MEAI.TextContent(text: fragment)),
                    "thinking" => Update(content: new MEAI.TextReasoningContent(text: fragment)),
                    _ => null
                };
            }

            private MEAI.ChatResponseUpdate Update(MEAI.AIContent content)
            {
                return new MEAI.ChatResponseUpdate
                {
                    Role = MEAI.ChatRole.Assistant,
                    ResponseId = _id,
                    MessageId = _id,
                    ModelId = _model,
                    Contents = content == null ? new List<MEAI.AIContent>() : new List<MEAI.AIContent> { content }
                };
            }

            private void MergeUsage(JObject usage)
            {
                if (usage == null) return;
                foreach (JProperty counter in usage.Properties())
                    if (counter.Value.Type != JTokenType.Null) _usage[propertyName: counter.Name] = counter.Value;
            }
        }

        private sealed class AnthropicStreamBlock
        {
            private readonly JObject _block;
            private readonly Dictionary<string, StringBuilder> _deltas = new(comparer: StringComparer.Ordinal);

            public AnthropicStreamBlock(JObject block) => _block = block;
            public string Name => _block[propertyName: "name"]?.Value<string>() ?? "";

            public void Append(string field, string value)
            {
                if (!_deltas.TryGetValue(key: field, value: out StringBuilder buffer))
                {
                    buffer = new StringBuilder(value: _block[propertyName: field]?.Value<string>() ?? "");
                    _deltas.Add(key: field, value: buffer);
                }
                buffer.Append(value: value);
            }

            public JObject Finish()
            {
                foreach (KeyValuePair<string, StringBuilder> pair in _deltas)
                {
                    if (pair.Key == "partial_json")
                    {
                        try { _block[propertyName: "input"] = ReadAnthropicJson(json: pair.Value.ToString()); }
                        catch (LlmClientException)
                        {
                            _block[propertyName: "input"] = pair.Value.ToString();
                        }
                    }
                    else _block[propertyName: pair.Key] = pair.Value.ToString();
                }
                return _block;
            }
        }
    }
}
#endif
