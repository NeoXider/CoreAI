#if COREAI_LLM
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace CoreAI.Tests.EditMode
{
    public sealed class RequestShapingEditModeTests
    {
        private SynchronizationContext _savedContext;

        // WHY: Assert.ThrowsAsync/CatchAsync and .Result block this thread; a continuation posted to Unity's
        // synchronization context would wait for the blocked thread forever (F12, see
        // SynchronousAsyncAssertionDeadlockGuardEditModeTests).
        [SetUp]
        public void SetUp()
        {
            _savedContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            MeaiOpenAiChatClient.ResetSessionCapabilities();
        }

        [TearDown]
        public void TearDown()
        {
            MeaiOpenAiChatClient.ResetSessionCapabilities();
            SynchronizationContext.SetSynchronizationContext(syncContext: _savedContext);
        }

        [TestCase(arg1: "https://api.openai.com", arg2: "https://api.openai.com/v1")]
        [TestCase(arg1: "https://api.anthropic.com/", arg2: "https://api.anthropic.com/v1")]
        [TestCase(arg1: "http://192.168.1.7:8080/custom", arg2: "http://192.168.1.7:8080/custom")]
        public void ProviderRootNormalization_IsSharedBySavedEndpointsAndActualRequests(string url, string expected)
        {
            Assert.AreEqual(expected: expected, actual: LlmReasoningDialectResolver.NormalizeBaseUrl(apiBaseUrl: url));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task StreamUsage_OpenAiAndAnthropicCountersReachTheConsumer(bool anthropic)
        {
            string openAi = "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n" +
                            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":40,\"prompt_tokens_details\":{\"cached_tokens\":20},\"completion_tokens_details\":{\"reasoning_tokens\":10}}}\n\n";
            string native =
                "data: {\"type\":\"message_start\",\"message\":{\"id\":\"a\",\"model\":\"claude\",\"usage\":{\"input_tokens\":20,\"cache_read_input_tokens\":5,\"cache_creation_input_tokens\":3,\"output_tokens\":0}}}\n\n" +
                "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}\n\n" +
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":8}}\n\n" +
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":8}}\n\n" +
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":20}}\n\n";
            CaptureTransport transport = new()
            {
                StreamBody = anthropic
                    ? native + "data: {\"type\":\"message_stop\"}\n\n"
                    : openAi + "data: [DONE]\n\n"
            };
            using MeaiOpenAiChatClient client = new(settings: Settings(), transport: transport);
            UsageDetails total = null;
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: new[]
                               { new ChatMessage(role: ChatRole.User, content: "hello") }))
            foreach (AIContent content in update.Contents)
                if (content is UsageContent usage)
                    total = LlmUsageAccumulator.Accumulate(total: total, add: usage.Details);
            Assert.IsNotNull(anObject: total);
            Assert.AreEqual(expected: anthropic ? 28 : 100, actual: total.InputTokenCount);
            Assert.AreEqual(expected: anthropic ? 20 : 40, actual: total.OutputTokenCount);
            Assert.AreEqual(expected: anthropic ? 5 : 20,
                actual: total.AdditionalCounts[
                    key: anthropic ? "cache_read_input_tokens" : "prompt_tokens_details.cached_tokens"]);
            if (!anthropic)
                Assert.AreEqual(expected: 10,
                    actual: total.AdditionalCounts[key: "completion_tokens_details.reasoning_tokens"]);
            Assert.AreEqual(expected: true,
                actual: JObject.Parse(json: transport.Request.JsonBody)[propertyName: "stream_options"]?[
                    "include_usage"]?.Value<bool>());
        }

        [TestCase(arg1: null, arg2: "stop", arg3: false)]
        [TestCase(arg1: "end_turn", arg2: "stop", arg3: false)]
        [TestCase(arg1: "stop_sequence", arg2: "stop", arg3: true)]
        [TestCase(arg1: "max_tokens", arg2: "length", arg3: true)]
        [TestCase(arg1: "tool_use", arg2: "tool_calls", arg3: false)]
        [TestCase(arg1: "vendor_reason", arg2: "vendor_reason", arg3: false)]
        public async Task AnthropicMessageStop_WithoutDonePreservesNativeFinishReason(string stopReason,
            string expected, bool includeUsage)
        {
            JObject delta = new()
            {
                [propertyName: "type"] = "message_delta",
                [propertyName: "delta"] = new JObject { [propertyName: "stop_reason"] = stopReason }
            };
            if (includeUsage) delta[propertyName: "usage"] = new JObject { [propertyName: "output_tokens"] = 9 };
            CaptureTransport transport = new()
            {
                StreamBody =
                    "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"native-id\",\"model\":\"claude\"}}\n\n" +
                    "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}\n\n" +
                    "event: message_delta\ndata: " + delta.ToString(formatting: Newtonsoft.Json.Formatting.None) +
                    "\n\n" +
                    "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"
            };
            using MeaiOpenAiChatClient client = new(settings: Settings(), transport: transport);
            ChatResponseUpdate last = null;
            UsageDetails total = null;
            StringBuilder text = new();
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: new[]
                               { new ChatMessage(role: ChatRole.User, content: "hello") }))
            {
                last = update;
                text.Append(value: update.Text);
                foreach (AIContent content in update.Contents)
                    if (content is UsageContent usage)
                        total = LlmUsageAccumulator.Accumulate(total: total, add: usage.Details);
            }

            Assert.AreEqual(expected: "ok", actual: text.ToString());
            Assert.IsNotNull(anObject: last);
            Assert.AreEqual(expected: new ChatFinishReason(value: expected), actual: last.FinishReason);
            Assert.AreEqual(expected: "native-id", actual: last.ResponseId);
            Assert.AreEqual(expected: "claude", actual: last.ModelId);
            Assert.AreEqual(expected: includeUsage ? 9L : (long?)null, actual: total?.OutputTokenCount);
            Assert.AreEqual(expected: 1, actual: transport.Bodies.Count,
                message: "A native terminal event must not trigger a replay.");
        }

        [TestCase(arg1: "https://api.deepseek.com/v1", arg2: true)]
        [TestCase(arg1: "https://api.openai.com/v1", arg2: false)]
        public async Task ToolRoundTrip_DeepSeekEchoesReasoningSeparatelyFromAnswer(string url, bool echoReasoning)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = url;
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            ChatMessage assistant = new(role: ChatRole.Assistant, contents: new List<AIContent>
            {
                new TextReasoningContent(text: "tool planning"),
                new FunctionCallContent(callId: "call-1", name: "ping", arguments: new Dictionary<string, object>())
            });
            ChatMessage tool = new(role: ChatRole.Tool,
                contents: new List<AIContent> { new FunctionResultContent(callId: "call-1", result: "ok") });
            await client.GetResponseAsync(chatMessages: new[]
                { new ChatMessage(role: ChatRole.User, content: "hello"), assistant, tool });
            JObject body = JObject.Parse(json: transport.Request.JsonBody);
            Assert.AreEqual(expected: echoReasoning ? "tool planning" : null,
                actual: body[propertyName: "messages"]?[1]?["reasoning_content"]?.Value<string>());
            Assert.AreEqual(expected: "call-1",
                actual: body[propertyName: "messages"]?[1]?["tool_calls"]?[0]?["id"]
                    ?.Value<string>());
            Assert.AreEqual(expected: "call-1",
                actual: body[propertyName: "messages"]?[2]?["tool_call_id"]?.Value<string>());
            Assert.AreNotEqual(expected: "tool planning",
                actual: body[propertyName: "messages"]?[1]?["content"]?.Value<string>());
        }

        [Test]
        public async Task ReasoningContentEcho_OnlyInTheCurrentToolLoop_NeverForAnEarlierTurn()
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.deepseek.com/v1";
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            await client.GetResponseAsync(chatMessages: new[]
            {
                new ChatMessage(role: ChatRole.User, content: "first question"),
                ToolCallWithReasoning(reasoning: "earlier turn planning", callId: "call-1"),
                ToolResult(callId: "call-1"),
                new ChatMessage(role: ChatRole.Assistant, contents: new List<AIContent>
                {
                    new TextReasoningContent(text: "earlier turn answer reasoning"),
                    new TextContent(text: "first answer")
                }),
                new ChatMessage(role: ChatRole.User, content: "second question"),
                ToolCallWithReasoning(reasoning: "current loop planning", callId: "call-2"),
                ToolResult(callId: "call-2")
            });

            JArray messages = (JArray)JObject.Parse(json: transport.Request.JsonBody)[propertyName: "messages"];
            Assert.AreEqual(expected: "current loop planning",
                actual: messages[index: 5][key: "reasoning_content"]?.Value<string>());
            StringAssert.DoesNotContain(expected: "earlier turn", actual: transport.Request.JsonBody,
                message: "reasoning of an earlier turn never goes back to the model");
        }

        [TestCase("https://api.deepseek.com/v1", true)]
        [TestCase("https://api.moonshot.ai/v1", true)]
        [TestCase("https://api.moonshot.cn/v1", true)]
        [TestCase("https://api.openai.com/v1", false)]
        [TestCase("https://openrouter.ai/api/v1", false)]
        [TestCase("http://127.0.0.1:1234/v1", false)]
        public void ReasoningContentEcho_IsAProviderCapability(string url, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: MeaiOpenAiChatClient.EchoesReasoningContent(apiBaseUrl: url));
        }

        private static ChatMessage ToolCallWithReasoning(string reasoning, string callId)
        {
            return new ChatMessage(role: ChatRole.Assistant, contents: new List<AIContent>
            {
                new TextReasoningContent(text: reasoning),
                new FunctionCallContent(callId: callId, name: "ping", arguments: new Dictionary<string, object>())
            });
        }

        private static ChatMessage ToolResult(string callId)
        {
            return new ChatMessage(role: ChatRole.Tool,
                contents: new List<AIContent> { new FunctionResultContent(callId: callId, result: "ok") });
        }

        [Test]
        public void ProviderHost_OverridesStaleLocalDialectForEveryOpenAiModel()
        {
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: LlmReasoningDialectResolver.Resolve(
                apiBaseUrl: "https://api.openai.com/v1", dialect: LlmReasoningDialect.QwenTemplate,
                effort: LlmReasoningEffort.High));
            Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: LlmReasoningDialectResolver.Resolve(
                apiBaseUrl: "https://openrouter.ai/api/v1", dialect: LlmReasoningDialect.QwenTemplate,
                effort: LlmReasoningEffort.High));
        }

        [TestCase("https://api.openai.com/v1", "gpt-4.1", null, "max_tokens", false)]
        [TestCase("https://api.openai.com/v1", "gpt-5.7-new", "reasoning", "max_output_tokens", true)]
        [TestCase("https://api.openai.com/v1", "gpt-6.1-terra", "reasoning", "max_output_tokens", true)]
        [TestCase("https://api.openai.com/v1", "o9-future", "reasoning", "max_output_tokens", true)]
        [TestCase("https://api.openai.com/v1", "future-model", "reasoning_effort", "max_completion_tokens", false)]
        [TestCase("https://openrouter.ai/api/v1", "vendor/future", "reasoning", "max_tokens", false)]
        [TestCase("https://api.deepseek.com/v1", "future-model", "reasoning_effort", "max_tokens", false)]
        [TestCase("https://api.groq.com/openai/v1", "future-model", "reasoning_effort", "max_tokens", false)]
        [TestCase("https://api.anthropic.com/v1", "claude-future", "thinking", "max_tokens", false)]
        [TestCase("http://127.0.0.1:1234/v1", "local-unknown", "reasoning_effort", "max_tokens", false)]
        [TestCase("http://192.168.1.154:8080/v1", "llama-unknown", "reasoning_effort", "max_tokens", false)]
        public async Task ProviderModelMatrix_PreservesToolsAndUsesProviderSchema(string url, string model,
            string reasoningField, string capField, bool omitTemperature)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = url;
            settings.Model = model;
            settings.DeclaredApiSurface = capField == "max_output_tokens" ? LlmApiSurface.Responses : LlmApiSurface.Auto;
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.High);
            options.MaxOutputTokens = 4096;
            options.Temperature = 0.4f;
            options.Tools = new List<AITool>
                { AIFunctionFactory.Create(method: (System.Func<string>)(() => "ok"), name: "ping") };
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: true, settings: settings, options: options));
            if (reasoningField == null) Assert.IsNull(anObject: body[propertyName: "reasoning_effort"]);
            else Assert.IsNotNull(anObject: body[propertyName: reasoningField]);
            Assert.AreEqual(expected: 4096, actual: body[propertyName: capField]?.Value<int>());
            Assert.AreEqual(expected: omitTemperature, actual: body[propertyName: "temperature"] == null);
            Assert.AreEqual(expected: "function",
                actual: body[propertyName: "tools"]?[0]?["type"]?.Value<string>());
            Assert.IsNull(anObject: body[propertyName: "chat_template_kwargs"]);
        }

        [Test]
        public async Task UnsupportedParameter_RetriesOnceAndLearnsForEndpointModel(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values("temperature", "reasoning_effort", "max_tokens", "max_completion_tokens", "parallel_tool_calls",
                "stream_options", "verbosity", "vendor_optional_field")]
            string parameter)
        {
            string replacement = parameter == "max_tokens" ? "max_completion_tokens" :
                parameter == "max_completion_tokens" ? "max_tokens" : null;
            OpenAiHttpOptions settings = Settings();
            settings.Model = "unknown-model";
            settings.OverrideMaxTokens = false;
            settings.ExtraBodyJson = new JObject { [propertyName: parameter] = 17 }.ToString();
            CaptureTransport transport = new()
            {
                ReasoningFailures = 1,
                ErrorBody = new JObject
                {
                    [propertyName: "error"] = new JObject
                    {
                        [propertyName: "param"] = parameter,
                        [propertyName: "message"] = "Unsupported parameter: " + parameter +
                                                    (replacement == null ? "" : "; use " + replacement + " instead")
                    }
                }.ToString()
            };
            CaptureLog log = new();
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming, options: new ChatOptions());
            }

            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count);
            JObject retry = JObject.Parse(json: transport.Bodies[index: 1]);
            Assert.IsNull(anObject: retry[propertyName: parameter]);
            if (replacement != null) Assert.IsNotNull(anObject: retry[propertyName: replacement]);
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming, options: new ChatOptions());
            }

            Assert.AreEqual(expected: 3, actual: transport.Bodies.Count);
            Assert.IsNull(anObject: JObject.Parse(json: transport.Bodies[index: 2])[propertyName: parameter]);
            Assert.AreEqual(expected: 1,
                actual: log.Warnings.FindAll(line => line.Contains(value: "server rejected")).Count);
            settings.Model = "different-model";
            JObject unrelated = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: new ChatOptions()));
            Assert.IsNotNull(anObject: unrelated[propertyName: parameter],
                message: "Learning must be scoped to the endpoint and model.");
            settings.Model = "unknown-model";
            settings.ApiBaseUrl = "https://another.example/v1";
            JObject otherEndpoint = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: new ChatOptions()));
            Assert.IsNotNull(anObject: otherEndpoint[propertyName: parameter],
                message: "A different endpoint must not inherit a rejected parameter.");
        }

        [Test]
        public async Task InvalidValue_DoesNotRetryOrPoisonLaterValidValue(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: "temperature", arg2: "reasoning_effort")]
            string parameter,
            [Values(arg1: "Invalid value", arg2: "Unsupported value", arg3: "Only supported values")]
            string rejection,
            [Values(arg1: null, arg2: "unsupported_value")]
            string code)
        {
            OpenAiHttpOptions settings = Settings();
            if (parameter == "reasoning_effort")
            {
                settings.ApiBaseUrl = "https://api.openai.com/v1";
                settings.Model = "gpt-5.7-new";
            }

            CaptureTransport transport = new()
            {
                ReasoningFailures = 1,
                ErrorBody = new JObject
                {
                    [propertyName: "error"] = new JObject
                    {
                        [propertyName: "param"] = parameter,
                        [propertyName: "code"] = code, [propertyName: "message"] = rejection + " for " + parameter
                    }
                }.ToString()
            };
            CaptureLog log = new();
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                ChatOptions invalid = parameter == "temperature"
                    ? new ChatOptions { Temperature = -1f }
                    : Reasoning(effort: LlmReasoningEffort.XHigh);
                LlmClientException failure = null;
                try
                {
                    await ExecuteAsync(client: client, streaming: streaming, options: invalid);
                }
                catch (LlmClientException ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(anObject: failure,
                    message: "An invalid value must surface without an undocumented fallback.");
                Assert.AreEqual(expected: 1, actual: transport.Bodies.Count);
            }

            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming,
                    options: parameter == "temperature"
                        ? new ChatOptions { Temperature = 0.2f }
                        : Reasoning(effort: LlmReasoningEffort.Low));
            }

            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count);
            JObject valid = JObject.Parse(json: transport.Bodies[index: 1]);
            if (parameter == "temperature")
                Assert.AreEqual(expected: 0.2f, actual: valid[propertyName: parameter]?.Value<float>());
            else Assert.AreEqual(expected: "low", actual: valid[propertyName: parameter]?.Value<string>());
            Assert.AreEqual(expected: 0,
                actual: log.Warnings.FindAll(line => line.Contains(value: "server rejected")).Count);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task UnsupportedOptionalField_StopsAfterOneRetry(bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ExtraBodyJson = "{\"verbosity\":\"high\"}";
            CaptureTransport transport = new()
            {
                ReasoningFailures = 2,
                ErrorBody = "{\"error\":{\"param\":\"verbosity\",\"code\":\"unsupported_parameter\"}}"
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            LlmClientException failure = null;
            try
            {
                await ExecuteAsync(client: client, streaming: streaming, options: new ChatOptions());
            }
            catch (LlmClientException ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(anObject: failure);
            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count,
                message: "Capability recovery must use only one retry.");
            Assert.IsNull(anObject: JObject.Parse(json: transport.Bodies[index: 1])[propertyName: "verbosity"]);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LearnedReasoningRejection_DoesNotRemoveRequiredSolToolNone(bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.openai.com/v1";
            settings.Model = "gpt-6-sol";
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            CaptureTransport transport = new() { ReasoningFailures = 1 };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            await ExecuteAsync(client: client, streaming: streaming,
                options: Reasoning(effort: LlmReasoningEffort.High));
            Assert.IsNull(anObject: JObject.Parse(json: transport.Bodies[index: 1])[propertyName: "reasoning_effort"]);
            ChatOptions tools = Reasoning(effort: LlmReasoningEffort.High);
            tools.Tools = new List<AITool>
                { AIFunctionFactory.Create(method: (System.Func<string>)(() => "ok"), name: "ping") };
            await ExecuteAsync(client: client, streaming: streaming, options: tools);
            Assert.AreEqual(expected: "none",
                actual: JObject.Parse(json: transport.Bodies[index: 2])[propertyName: "reasoning_effort"]
                    ?.Value<string>());
        }

        [Test]
        public async Task ExactEffort_RejectionAndLearnedCapabilityCannotDropTheMode(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(LlmReasoningEffort.None, LlmReasoningEffort.Minimal, LlmReasoningEffort.XHigh,
                LlmReasoningEffort.Max)]
            LlmReasoningEffort effort)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.OpenAi;
            CaptureTransport rejected = new() { ReasoningFailures = 1 };
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: rejected))
            {
                Assert.ThrowsAsync<LlmClientException>(() =>
                    ExecuteAsync(client: client, streaming: streaming, options: Reasoning(effort: effort)));
                Assert.AreEqual(expected: 1, actual: rejected.Bodies.Count);
            }

            CaptureTransport learned = new() { ReasoningFailures = 1 };
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: learned))
            {
                await ExecuteAsync(client: client, streaming: streaming,
                    options: Reasoning(effort: LlmReasoningEffort.High));
                Assert.AreEqual(expected: 2, actual: learned.Bodies.Count,
                    message: "The ordinary optional-parameter repair remains bounded and supported.");
                Assert.IsNull(
                    anObject: JObject.Parse(json: learned.Bodies[index: 1])[propertyName: "reasoning_effort"]);
                await ExecuteAsync(client: client, streaming: streaming, options: Reasoning(effort: effort));
                Assert.AreEqual(expected: effort.ToString().ToLowerInvariant(),
                    actual: JObject.Parse(json: learned.Bodies[index: 2])[propertyName: "reasoning_effort"]
                        ?.Value<string>());
            }
        }

        [TestCase(arg1: "claude-sonnet-5.5", arg2: LlmReasoningDialect.AnthropicCompat)]
        [TestCase(arg1: "claude-opus-5.5", arg2: LlmReasoningDialect.AnthropicCompat)]
        [TestCase(arg1: "claude-mythos-5", arg2: LlmReasoningDialect.AnthropicCompat)]
        [TestCase(arg1: "gemini-3-flash", arg2: LlmReasoningDialect.GeminiCompat)]
        [TestCase(arg1: "gemini-4-hydrogen", arg2: LlmReasoningDialect.GeminiCompat)]
        [TestCase(arg1: "gemini-2.5-pro", arg2: LlmReasoningDialect.GeminiCompat)]
        public void AlwaysThinkingModels_RefuseOffRatherThanPretend(string model, LlmReasoningDialect dialect)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Model = model;
            settings.ReasoningDialect = dialect;
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            Assert.ThrowsAsync<System.NotSupportedException>(() =>
                ExecuteAsync(client: client, streaming: false, options: Reasoning(effort: LlmReasoningEffort.None)));
            Assert.IsEmpty(collection: transport.Bodies);
        }

        [TestCase(arg1: "claude-opus-5", arg2: LlmReasoningDialect.AnthropicCompat)]
        [TestCase(arg1: "gemini-2.5-flash", arg2: LlmReasoningDialect.GeminiCompat)]
        public async Task OffCapableModels_EmitTheirDisabledWire(string model, LlmReasoningDialect dialect)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Model = model;
            settings.ReasoningDialect = dialect;
            settings.ExtraBodyJson = dialect == LlmReasoningDialect.AnthropicCompat
                ? "{\"output_config\":{\"effort\":\"max\",\"other\":true}}"
                : null;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: false, settings: settings,
                options: Reasoning(effort: LlmReasoningEffort.None)));
            if (dialect == LlmReasoningDialect.AnthropicCompat)
            {
                Assert.AreEqual(expected: "disabled",
                    actual: body[propertyName: "thinking"]?["type"]?.Value<string>());
                Assert.IsNull(anObject: body[propertyName: "output_config"]?["effort"]);
                Assert.AreEqual(expected: true,
                    actual: body[propertyName: "output_config"]?["other"]?.Value<bool>());
            }
            else
            {
                Assert.AreEqual(expected: "none", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
            }
        }

        [TestCase(arg1: LlmReasoningEffort.None, arg2: "thinking")]
        [TestCase(arg1: LlmReasoningEffort.Max, arg2: "thinking")]
        [TestCase(arg1: LlmReasoningEffort.Max, arg2: "output_config")]
        public void ClaudeExactControls_RejectWithoutDroppingTheControl(LlmReasoningEffort effort, string parameter)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Model = "claude-opus-5";
            settings.ReasoningDialect = LlmReasoningDialect.AnthropicCompat;
            CaptureTransport transport = new()
            {
                ReasoningFailures = 1,
                ErrorBody = new JObject
                {
                    [propertyName: "error"] = new JObject
                    {
                        [propertyName: "param"] = parameter,
                        [propertyName: "code"] = "unsupported_parameter",
                        [propertyName: "message"] = "Unsupported parameter: " + parameter
                    }
                }.ToString()
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            Assert.ThrowsAsync<LlmClientException>(() =>
                ExecuteAsync(client: client, streaming: false, options: Reasoning(effort: effort)));
            Assert.AreEqual(expected: 1, actual: transport.Bodies.Count);
        }

        [TestCase(arg1: LlmReasoningEffort.Max, arg2: 1024)]
        [TestCase(arg1: LlmReasoningEffort.XHigh, arg2: 1024)]
        [TestCase(arg1: LlmReasoningEffort.Minimal, arg2: null)]
        public void AdaptiveClaude_UnrepresentableBudgetOrMinimalRefuses(LlmReasoningEffort effort, int? budget)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Model = "claude-opus-5";
            settings.ReasoningDialect = LlmReasoningDialect.AnthropicCompat;
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            Assert.ThrowsAsync<System.NotSupportedException>(() =>
                ExecuteAsync(client: client, streaming: false, options: Reasoning(effort: effort, budget: budget)));
            Assert.IsEmpty(collection: transport.Bodies);
        }

        [Test]
        public async Task UnsupportedStructuralField_DoesNotRetryOrLearn(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values("model", "messages", "tools", "tool_choice", "stream")]
            string parameter)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ExtraBodyJson = new JObject { [propertyName: parameter] = "structural" }.ToString();
            CaptureTransport transport = new()
            {
                ReasoningFailures = 1,
                ErrorBody = new JObject
                {
                    [propertyName: "error"] = new JObject
                    {
                        [propertyName: "param"] = parameter,
                        [propertyName: "message"] = "Unsupported parameter: " + parameter
                    }
                }.ToString()
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            LlmClientException failure = null;
            try
            {
                await ExecuteAsync(client: client, streaming: streaming, options: new ChatOptions());
            }
            catch (LlmClientException ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(anObject: failure);
            Assert.AreEqual(expected: 1, actual: transport.Bodies.Count);
            await ExecuteAsync(client: client, streaming: streaming, options: new ChatOptions());
            Assert.IsNotNull(anObject: JObject.Parse(json: transport.Bodies[index: 1])[propertyName: parameter]);
        }

        [Test]
        public async Task OpenAiReasoningDialect_RuntimeOffAutoOffReachesWire(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: "gpt-5.7-new", arg2: "gpt-6.1-terra", arg3: "o9-future")]
            string model)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.openai.com/v1";
            settings.Model = model;
            settings.ReasoningEffort = LlmReasoningEffort.High;
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            foreach (LlmReasoningDialect dialect in new[]
                         { LlmReasoningDialect.Off, LlmReasoningDialect.Auto, LlmReasoningDialect.Off })
            {
                settings.ReasoningDialect = dialect;
                await ExecuteAsync(client: client, streaming: streaming,
                    options: Reasoning(effort: LlmReasoningEffort.Low));
                JObject body = JObject.Parse(json: transport.Request.JsonBody);
                Assert.AreEqual(expected: dialect == LlmReasoningDialect.Off ? null : "low",
                    actual: body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.IsNull(anObject: body[propertyName: "tools"]);
            }

            Assert.AreEqual(expected: 3, actual: transport.Bodies.Count);
        }

        [Test]
        public async Task LegacyReasoning_OpenAiHostUsesItsOwnDialect(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: LlmReasoningMode.ProviderDefault, arg2: LlmReasoningMode.Enabled,
                arg3: LlmReasoningMode.Disabled)]
            LlmReasoningMode mode,
            [Values(arg1: 0, arg2: 2048)]
            int budget)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.openai.com/v1";
            settings.ReasoningMode = mode;
            settings.ThinkingBudgetTokens = budget;
            string actual = await CaptureAsync(streaming: streaming, settings: settings, options: new ChatOptions());
            string expected = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]";
            if (streaming) expected += ",\"stream\":true,\"stream_options\":{\"include_usage\":true}";
            if (mode != LlmReasoningMode.ProviderDefault)
                expected += ",\"reasoning_effort\":\"" + (mode == LlmReasoningMode.Enabled ? "medium" : "none") + "\"";
            expected += "}";
            Assert.AreEqual(expected: expected, actual: actual,
                message: "OpenAI must never receive local template thinking controls.");
        }

        [TestCase(arg: "gpt-6.1-terra")]
        [TestCase(arg: "gpt-6.1-sol")]
        public void OpenAiReasoningModel_DialectIsOpenAiEvenWithDefaultEffort(string model)
        {
            Assert.IsTrue(
                condition: LlmReasoningDialectResolver.IsOpenAiReasoningModel(apiBaseUrl: "https://api.openai.com/v1",
                    model: model));
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: LlmReasoningDialectResolver.Resolve(
                apiBaseUrl: "https://api.openai.com/v1", dialect: LlmReasoningDialect.Auto,
                effort: LlmReasoningEffort.Default));
        }

        [Test]
        public async Task SolWithFunctionTools_DisablesReasoningAndPreservesNativeToolShape(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: LlmReasoningDialect.Auto, arg2: LlmReasoningDialect.Off)]
            LlmReasoningDialect dialect)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.openai.com/v1";
            settings.Model = "gpt-6-sol";
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            settings.ReasoningDialect = dialect;
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.High);
            options.MaxOutputTokens = 4096;
            options.Tools = new List<AITool>
                { AIFunctionFactory.Create(method: (System.Func<string>)(() => "ok"), name: "ping") };
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            Assert.AreEqual(expected: "none", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: "function",
                actual: body[propertyName: "tools"]?[0]?["type"]?.Value<string>());
            Assert.AreEqual(expected: "ping",
                actual: body[propertyName: "tools"]?[0]?["function"]?["name"]?.Value<string>());
            Assert.AreEqual(expected: 4096, actual: body[propertyName: "max_completion_tokens"]?.Value<int>());
            Assert.IsNull(anObject: body[propertyName: "temperature"]);
            Assert.IsNull(anObject: body[propertyName: "chat_template_kwargs"]);
        }

        [TestCase(arg1: false, arg2: 1)]
        [TestCase(arg1: true, arg2: 1)]
        [TestCase(arg1: false, arg2: 2)]
        [TestCase(arg1: true, arg2: 2)]
        public async Task OpenAiReasoningRejection_RetriesOnceWithThinkingOff(bool streaming, int failures)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.openai.com/v1";
            settings.Model = "gpt-5.7-new";
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            CaptureTransport transport = new()
            {
                ReasoningFailures = failures,
                ErrorBody =
                    "{\"error\":{\"message\":\"reasoning_effort is not supported with tools\",\"param\":\"reasoning_effort\"}}"
            };
            CaptureLog log = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log);
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.High);
            options.Tools = new List<AITool>
                { AIFunctionFactory.Create(method: (System.Func<string>)(() => "ok"), name: "ping") };
            LlmClientException failure = null;
            try
            {
                await ExecuteAsync(client: client, streaming: streaming, options: options);
            }
            catch (LlmClientException ex)
            {
                failure = ex;
            }

            Assert.AreEqual(expected: 2, actual: transport.Bodies.Count);
            Assert.AreEqual(expected: "high",
                actual: JObject.Parse(json: transport.Bodies[index: 0])[propertyName: "reasoning_effort"]
                    ?.Value<string>());
            Assert.AreEqual(expected: "none",
                actual: JObject.Parse(json: transport.Bodies[index: 1])[propertyName: "reasoning_effort"]
                    ?.Value<string>());
            Assert.AreEqual(expected: failures == 2, actual: failure != null);
            Assert.AreEqual(expected: 1,
                actual: log.Warnings.FindAll(line => line.Contains(value: "retrying once with reasoning off")).Count);
            await ExecuteAsync(client: client, streaming: streaming,
                options: Reasoning(effort: LlmReasoningEffort.Low));
            Assert.AreEqual(expected: "low",
                actual: JObject.Parse(json: transport.Bodies[index: 2])[propertyName: "reasoning_effort"]
                    ?.Value<string>(),
                message: "A tool-specific fallback must not change later tool-free requests.");
        }

        [Test]
        public async Task Reasoning_DialectsShapeActualRequestBodies(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(LlmReasoningDialect.OpenAi, LlmReasoningDialect.OpenRouter,
                LlmReasoningDialect.QwenTemplate, LlmReasoningDialect.AnthropicCompat,
                LlmReasoningDialect.GeminiCompat, LlmReasoningDialect.PassthroughEffort,
                LlmReasoningDialect.Off, LlmReasoningDialect.LlamaCpp)]
            LlmReasoningDialect dialect)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = dialect;
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.High, budget: 4096);
            options.MaxOutputTokens = 777;
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            switch (dialect)
            {
                case LlmReasoningDialect.OpenAi:
                    Assert.AreEqual(expected: "high", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
                    Assert.AreEqual(expected: 777, actual: body[propertyName: "max_completion_tokens"]?.Value<int>());
                    Assert.IsNull(anObject: body[propertyName: "max_tokens"]);
                    break;
                case LlmReasoningDialect.OpenRouter:
                    Assert.AreEqual(expected: "high",
                        actual: body[propertyName: "reasoning"]?["effort"]?.Value<string>());
                    Assert.AreEqual(expected: 4096,
                        actual: body[propertyName: "reasoning"]?["max_tokens"]?.Value<int>());
                    break;
                case LlmReasoningDialect.QwenTemplate:
                    Assert.AreEqual(expected: true, actual: body[propertyName: "enable_thinking"]?.Value<bool>());
                    Assert.AreEqual(expected: true,
                        actual: body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
                    Assert.AreEqual(expected: 4096, actual: body[propertyName: "thinking_budget"]?.Value<int>());
                    break;
                case LlmReasoningDialect.AnthropicCompat:
                    Assert.AreEqual(expected: "enabled",
                        actual: body[propertyName: "thinking"]?["type"]?.Value<string>());
                    Assert.AreEqual(expected: 4096,
                        actual: body[propertyName: "thinking"]?["budget_tokens"]?.Value<int>());
                    break;
                case LlmReasoningDialect.LlamaCpp:
                    Assert.AreEqual(expected: "high", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
                    Assert.AreEqual(expected: true,
                        actual: body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
                    Assert.AreEqual(expected: 4096,
                        actual: body[propertyName: "reasoning_budget_tokens"]?.Value<int>());
                    Assert.IsNull(anObject: body[propertyName: "thinking_budget"],
                        message: "llama.cpp does not read the Qwen provider budget field.");
                    Assert.AreEqual(expected: 777, actual: body[propertyName: "max_tokens"]?.Value<int>());
                    break;
                case LlmReasoningDialect.GeminiCompat:
                case LlmReasoningDialect.PassthroughEffort:
                    Assert.AreEqual(expected: "high", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
                    break;
                case LlmReasoningDialect.Off:
                    Assert.IsNull(anObject: body[propertyName: "reasoning_effort"]);
                    Assert.IsNull(anObject: body[propertyName: "reasoning"]);
                    Assert.IsNull(anObject: body[propertyName: "enable_thinking"]);
                    Assert.IsNull(anObject: body[propertyName: "thinking"]);
                    break;
            }
        }

        [Test]
        public async Task Reasoning_LlamaCppNoneDisablesTemplateThinking(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.LlamaCpp;
            settings.ExtraBodyJson = "{\"chat_template_kwargs\":{\"custom\":true,\"enable_thinking\":true}}";
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: LlmReasoningEffort.None)));
            Assert.AreEqual(expected: "none", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: false,
                actual: body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: true,
                actual: body[propertyName: "chat_template_kwargs"]?["custom"]?.Value<bool>());
            Assert.IsNull(anObject: body[propertyName: "reasoning_budget_tokens"]);
        }

        [Test]
        public async Task Reasoning_PerCallOverridesEndpointAndRawProviderFields(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.OpenAi;
            settings.ReasoningEffort = LlmReasoningEffort.Low;
            settings.ExtraBodyJson =
                "{\"reasoning_effort\":\"medium\",\"max_tokens\":99,\"max_completion_tokens\":100}";
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.XHigh);
            options.MaxOutputTokens = 256;
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            Assert.AreEqual(expected: "xhigh", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: 256, actual: body[propertyName: "max_completion_tokens"]?.Value<int>());
            Assert.IsNull(anObject: body[propertyName: "max_tokens"]);
        }

        [Test]
        public async Task Reasoning_DefaultInheritsEndpointEffortAndPerCallBudget(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.OpenRouter;
            settings.ReasoningEffort = LlmReasoningEffort.Low;
            settings.ThinkingBudgetTokens = 2048;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: LlmReasoningEffort.Default, budget: 3456)));
            Assert.AreEqual(expected: "low", actual: body[propertyName: "reasoning"]?["effort"]?.Value<string>());
            Assert.AreEqual(expected: 3456, actual: body[propertyName: "reasoning"]?["max_tokens"]?.Value<int>());
        }

        [Test]
        public async Task Reasoning_EndpointEffortAndBudgetReachActualBody(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.OpenRouter;
            settings.ReasoningEffort = LlmReasoningEffort.Medium;
            settings.ThinkingBudgetTokens = 2222;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: new ChatOptions()));
            Assert.AreEqual(expected: "medium",
                actual: body[propertyName: "reasoning"]?["effort"]?.Value<string>());
            Assert.AreEqual(expected: 2222, actual: body[propertyName: "reasoning"]?["max_tokens"]?.Value<int>());
        }

        [Test]
        public async Task Reasoning_OffSuppressesLegacyAndTypedControls(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: false, arg2: true)]
            bool typed)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.Off;
            settings.ReasoningMode = LlmReasoningMode.Enabled;
            settings.ThinkingBudgetTokens = 2222;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: typed ? Reasoning(effort: LlmReasoningEffort.High) : new ChatOptions()));
            Assert.IsNull(anObject: body[propertyName: "reasoning_effort"]);
            Assert.IsNull(anObject: body[propertyName: "enable_thinking"]);
            Assert.IsNull(anObject: body[propertyName: "chat_template_kwargs"]);
            Assert.IsNull(anObject: body[propertyName: "thinking_budget"]);
            Assert.IsNull(anObject: body[propertyName: "thinking"]);
        }

        [Test]
        public async Task Reasoning_AnthropicNoneDisablesThinkingWithoutBudget(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.AnthropicCompat;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: LlmReasoningEffort.None, budget: 4096)));
            Assert.AreEqual(expected: "disabled",
                actual: body[propertyName: "thinking"]?["type"]?.Value<string>());
            Assert.IsNull(anObject: body[propertyName: "thinking"]?["budget_tokens"]);
        }

        [Test]
        public async Task Reasoning_OpenAiTypedEffortPreservesUnrelatedTemplateParameters(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.OpenAi;
            settings.SetProviderBodyParameter(key: "chat_template_kwargs",
                value: new JObject { [propertyName: "custom_template"] = "keep" });
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: LlmReasoningEffort.Low)));
            Assert.AreEqual(expected: "low", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: "keep",
                actual: body[propertyName: "chat_template_kwargs"]?["custom_template"]?.Value<string>());
            Assert.IsNull(anObject: body[propertyName: "chat_template_kwargs"]?["enable_thinking"]);
        }

        [Test]
        public async Task Reasoning_AutoChoosesOpenAiOnlyForTypedEffort(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiBaseUrl = "https://api.openai.com/v1";
            settings.ReasoningMode = LlmReasoningMode.Disabled;
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.High);
            options.MaxOutputTokens = 777;
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            Assert.AreEqual(expected: "high", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: 777, actual: body[propertyName: "max_completion_tokens"]?.Value<int>());
            Assert.IsNull(anObject: body[propertyName: "enable_thinking"]);
            Assert.IsNull(anObject: body[propertyName: "chat_template_kwargs"]);
        }

        [Test]
        public async Task Reasoning_NoneDisablesQwenInBothTemplateLocations(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.QwenTemplate;
            settings.ExtraBodyJson =
                "{\"enable_thinking\":true,\"chat_template_kwargs\":{\"enable_thinking\":true,\"other\":1}}";
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: LlmReasoningEffort.None)));
            Assert.AreEqual(expected: false, actual: body[propertyName: "enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: false,
                actual: body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: 1,
                actual: body[propertyName: "chat_template_kwargs"]?["other"]?.Value<int>());
        }

        [Test]
        public async Task Reasoning_AnthropicDefaultBudgetAndMinimumReachBody(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(LlmReasoningEffort.Minimal, LlmReasoningEffort.Low, LlmReasoningEffort.Medium,
                LlmReasoningEffort.High)]
            LlmReasoningEffort effort,
            [Values(arg1: false, arg2: true)]
            bool explicitSmallBudget)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.AnthropicCompat;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: effort, budget: explicitSmallBudget ? 10 : (int?)null)));
            int expected = explicitSmallBudget
                ? 1024
                : effort switch
                {
                    LlmReasoningEffort.Medium => 4096,
                    LlmReasoningEffort.High => 8192,
                    _ => 1024
                };
            Assert.AreEqual(expected: expected,
                actual: body[propertyName: "thinking"]?["budget_tokens"]?.Value<int>());
        }

        [Test]
        public async Task Reasoning_GeminiAliasesAndPassthroughRetainEffort(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(LlmReasoningEffort.None, LlmReasoningEffort.Minimal, LlmReasoningEffort.Low,
                LlmReasoningEffort.Medium, LlmReasoningEffort.High, LlmReasoningEffort.XHigh)]
            LlmReasoningEffort effort,
            [Values(arg1: LlmReasoningDialect.GeminiCompat, arg2: LlmReasoningDialect.PassthroughEffort)]
            LlmReasoningDialect dialect)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = dialect;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: effort)));
            string expected = effort.ToString().ToLowerInvariant();
            Assert.AreEqual(expected: expected, actual: body[propertyName: "reasoning_effort"]?.Value<string>());
        }

        [TestCase(arg1: LlmReasoningEffort.Default, arg2: LlmReasoningMode.ProviderDefault,
            arg3: LlmReasoningEffort.Medium)]
        [TestCase(arg1: LlmReasoningEffort.Default, arg2: LlmReasoningMode.Disabled, arg3: LlmReasoningEffort.None)]
        [TestCase(arg1: LlmReasoningEffort.None, arg2: LlmReasoningMode.Enabled, arg3: LlmReasoningEffort.None)]
        [TestCase(arg1: LlmReasoningEffort.Minimal, arg2: LlmReasoningMode.Disabled, arg3: LlmReasoningEffort.Minimal)]
        [TestCase(arg1: LlmReasoningEffort.Max, arg2: LlmReasoningMode.ProviderDefault, arg3: LlmReasoningEffort.Max)]
        public void Reasoning_DefaultResolvesToMediumAndExplicitModesWin(LlmReasoningEffort effort,
            LlmReasoningMode legacy, LlmReasoningEffort expected)
        {
            Assert.AreEqual(expected: expected,
                actual: LlmReasoningDialectResolver.ResolveEffort(effort: effort, legacyMode: legacy));
            Assert.AreEqual(expected: LlmReasoningEffort.Medium, actual: new CoreAISettingsOptions().ReasoningEffort);
            Assert.AreEqual(expected: 0, actual: (int)LlmReasoningEffort.Default);
            Assert.AreEqual(expected: 6, actual: (int)LlmReasoningEffort.XHigh);
            Assert.AreEqual(expected: 7, actual: (int)LlmReasoningEffort.Max);
        }

        [Test]
        public async Task Reasoning_HighEndModesReachOpenAiAndAdaptiveClaude(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: LlmReasoningEffort.XHigh, arg2: LlmReasoningEffort.Max)]
            LlmReasoningEffort effort,
            [Values(arg1: false, arg2: true)]
            bool anthropic)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Model = anthropic ? "claude-opus-5" : "gpt-6-luna";
            settings.ReasoningDialect = anthropic ? LlmReasoningDialect.AnthropicCompat : LlmReasoningDialect.OpenAi;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: Reasoning(effort: effort)));
            Assert.AreEqual(expected: effort.ToString().ToLowerInvariant(), actual: anthropic
                ? body[propertyName: "output_config"]?["effort"]?.Value<string>()
                : body[propertyName: "reasoning_effort"]?.Value<string>());
            if (anthropic)
            {
                Assert.AreEqual(expected: "adaptive",
                    actual: body[propertyName: "thinking"]?["type"]?.Value<string>());
                Assert.IsNull(anObject: body[propertyName: "thinking"]?["budget_tokens"]);
            }
        }

        [Test]
        public void Reasoning_UnrepresentableHighEndModesRefuseBeforeSending(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: LlmReasoningEffort.XHigh, arg2: LlmReasoningEffort.Max)]
            LlmReasoningEffort effort,
            [Values(arg1: LlmReasoningDialect.AnthropicCompat, arg2: LlmReasoningDialect.QwenTemplate)]
            LlmReasoningDialect dialect,
            [Values(arg1: false, arg2: true)]
            bool explicitBudget)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = dialect;
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            Assert.ThrowsAsync<System.NotSupportedException>(() => ExecuteAsync(client: client, streaming: streaming,
                options: Reasoning(effort: effort, budget: explicitBudget ? 1024 : (int?)null)));
            Assert.IsEmpty(collection: transport.Bodies);
        }

        [Test]
        public void Reasoning_GeminiMaxRefusesInsteadOfClamping([Values(arg1: false, arg2: true)] bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = LlmReasoningDialect.GeminiCompat;
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            Assert.ThrowsAsync<System.NotSupportedException>(() =>
                ExecuteAsync(client: client, streaming: streaming, options: Reasoning(effort: LlmReasoningEffort.Max)));
            Assert.IsEmpty(collection: transport.Bodies);
        }

        [TestCase(arg1: "https://api.openai.com/v1", arg2: LlmReasoningDialect.OpenAi)]
        [TestCase(arg1: "https://team.openai.azure.com/openai", arg2: LlmReasoningDialect.OpenAi)]
        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: LlmReasoningDialect.OpenRouter)]
        [TestCase(arg1: "https://generativelanguage.googleapis.com/v1beta/openai",
            arg2: LlmReasoningDialect.GeminiCompat)]
        [TestCase(arg1: "https://api.anthropic.com/v1", arg2: LlmReasoningDialect.AnthropicCompat)]
        [TestCase(arg1: "https://dashscope.aliyuncs.com/compatible-mode/v1", arg2: LlmReasoningDialect.QwenTemplate)]
        [TestCase(arg1: "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
            arg2: LlmReasoningDialect.QwenTemplate)]
        [TestCase(arg1: "http://llmunity:13333/v1", arg2: LlmReasoningDialect.QwenTemplate)]
        [TestCase(arg1: "https://custom.example/v1", arg2: LlmReasoningDialect.PassthroughEffort)]
        public void Reasoning_AutoResolverRecognizesProviders(string url, LlmReasoningDialect expected)
        {
            Assert.AreEqual(expected: expected,
                actual: LlmReasoningDialectResolver.Resolve(apiBaseUrl: url, dialect: LlmReasoningDialect.Auto,
                    effort: LlmReasoningEffort.High));
            Assert.AreEqual(expected: LlmReasoningDialect.Off,
                actual: LlmReasoningDialectResolver.Resolve(apiBaseUrl: url, dialect: LlmReasoningDialect.Off,
                    effort: LlmReasoningEffort.High));
        }

        [Test]
        public void Reasoning_AutoUnknownUsesCompatibleEffort()
        {
            Assert.AreEqual(expected: LlmReasoningDialect.PassthroughEffort,
                actual: LlmReasoningDialectResolver.Resolve(apiBaseUrl: "https://custom.example/v1",
                    dialect: LlmReasoningDialect.Auto,
                    effort: LlmReasoningEffort.Default, legacyMode: LlmReasoningMode.Enabled));
        }

        [Test]
        public async Task Sampling_TypedValuesOverrideRawAndReachActualBody(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ExtraBodyJson =
                "{\"temperature\":1.0,\"max_tokens\":1,\"top_p\":1,\"seed\":1,\"stop\":[\"wrong\"],\"frequency_penalty\":0,\"presence_penalty\":0,\"response_format\":{\"type\":\"text\"}}";
            ChatOptions options = new()
            {
                Temperature = 0.3f,
                MaxOutputTokens = 654,
                TopP = 0.8f,
                Seed = 42,
                StopSequences = new[] { "END", "STOP" },
                FrequencyPenalty = 0.2f,
                PresencePenalty = -0.4f,
                ResponseFormat = ChatResponseFormat.Json
            };
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            Assert.That(actual: body[propertyName: "temperature"]?.Value<double>(),
                expression: Is.EqualTo(expected: 0.3).Within(amount: 0.00001));
            Assert.AreEqual(expected: 654, actual: body[propertyName: "max_tokens"]?.Value<int>());
            Assert.That(actual: body[propertyName: "top_p"]?.Value<double>(),
                expression: Is.EqualTo(expected: 0.8).Within(amount: 0.00001));
            Assert.AreEqual(expected: 42, actual: body[propertyName: "seed"]?.Value<int>());
            CollectionAssert.AreEqual(expected: new[] { "END", "STOP" },
                actual: body[propertyName: "stop"]?.ToObject<string[]>());
            Assert.That(actual: body[propertyName: "frequency_penalty"]?.Value<double>(),
                expression: Is.EqualTo(expected: 0.2).Within(amount: 0.00001));
            Assert.That(actual: body[propertyName: "presence_penalty"]?.Value<double>(),
                expression: Is.EqualTo(expected: -0.4).Within(amount: 0.00001));
            Assert.AreEqual(expected: "json_object",
                actual: body[propertyName: "response_format"]?["type"]?.Value<string>());
        }

        [Test]
        public async Task Sampling_JsonSchemaResponseFormatReachesActualBody(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            using JsonDocument schema =
                JsonDocument.Parse(json: "{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}}}");
            ChatOptions options = new()
            {
                ResponseFormat = ChatResponseFormat.ForJsonSchema(schema: schema.RootElement, schemaName: "result",
                    schemaDescription: "Structured result")
            };
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: Settings(), options: options));
            Assert.AreEqual(expected: "json_schema",
                actual: body[propertyName: "response_format"]?["type"]?.Value<string>());
            Assert.AreEqual(expected: "result",
                actual: body[propertyName: "response_format"]?["json_schema"]?["name"]?.Value<string>());
            Assert.AreEqual(expected: "boolean",
                actual: body[propertyName: "response_format"]?["json_schema"]?["schema"]?["properties"]?
                    [key: "ok"]?["type"]?.Value<string>());
        }

        [Test]
        public async Task Sampling_RawTemplateParametersRemainWritableWithoutTypedReasoning(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.SetProviderBodyParameter(key: "chat_template_kwargs",
                value: new JObject { [propertyName: "custom_template"] = "keep" });
            settings.SetProviderBodyParameter(key: "enable_thinking", value: true);
            settings.SetProviderBodyParameter(key: "thinking_budget", value: 3456);
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: new ChatOptions()));
            Assert.AreEqual(expected: "keep",
                actual: body[propertyName: "chat_template_kwargs"]?["custom_template"]?.Value<string>());
            Assert.AreEqual(expected: true, actual: body[propertyName: "enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: 3456, actual: body[propertyName: "thinking_budget"]?.Value<int>());
        }

        [Test]
        public async Task EndpointTemperature_PointOneAndTokenCapReachActualBody(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Temperature = 0.1f;
            settings.OverrideTemperature = true;
            settings.MaxTokens = 987;
            JObject body = JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings,
                options: new ChatOptions()));
            Assert.That(actual: body[propertyName: "temperature"]?.Value<double>(),
                expression: Is.EqualTo(expected: 0.1).Within(amount: 0.00001));
            Assert.AreEqual(expected: 987, actual: body[propertyName: "max_tokens"]?.Value<int>());
        }

        [Test]
        public async Task TokenCap_ExplicitUnlimitedSuppressesRawProviderCaps(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: false, arg2: true)]
            bool resolvedNull)
        {
            OpenAiHttpOptions settings = Settings();
            settings.MaxTokens = 999;
            settings.ExtraBodyJson = "{\"max_tokens\":100,\"max_completion_tokens\":200}";
            ChatOptions options = new()
            {
                MaxOutputTokens = resolvedNull ? null : (int?)0,
                AdditionalProperties = new AdditionalPropertiesDictionary()
            };
            if (resolvedNull) options.AdditionalProperties[key: "coreai.max_tokens_resolved"] = true;

            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            Assert.IsNull(anObject: body[propertyName: "max_tokens"],
                message: "An explicit unlimited request must suppress lower-priority token caps.");
            Assert.IsNull(anObject: body[propertyName: "max_completion_tokens"],
                message: "The alternate completion cap must not survive explicit unlimited.");
        }

        [Test]
        public async Task TokenCap_TypedPositiveCapSuppressesAlternateRawCap(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(arg1: LlmReasoningDialect.OpenAi, arg2: LlmReasoningDialect.PassthroughEffort)]
            LlmReasoningDialect dialect)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ReasoningDialect = dialect;
            settings.ExtraBodyJson = "{\"max_tokens\":100,\"max_completion_tokens\":200}";
            ChatOptions options = Reasoning(effort: LlmReasoningEffort.Low);
            options.MaxOutputTokens = 555;
            JObject body =
                JObject.Parse(json: await CaptureAsync(streaming: streaming, settings: settings, options: options));
            string expectedKey = dialect == LlmReasoningDialect.OpenAi ? "max_completion_tokens" : "max_tokens";
            string alternateKey = dialect == LlmReasoningDialect.OpenAi ? "max_tokens" : "max_completion_tokens";
            Assert.AreEqual(expected: 555, actual: body[propertyName: expectedKey]?.Value<int>());
            Assert.IsNull(anObject: body[propertyName: alternateKey],
                message: "Only the effective dialect's typed cap may remain in the request.");
        }

        [Test]
        public async Task TypedRawConflict_WarnsOnceAcrossRepeatedRequests(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            OpenAiHttpOptions settings = Settings();
            settings.ExtraBodyJson = "{\"top_p\":1}";
            CaptureLog log = new();
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log);
            ChatOptions options = new() { TopP = 0.4f };
            await ExecuteAsync(client: client, streaming: streaming, options: options);
            int firstWarnings = log.Warnings.Count;
            await ExecuteAsync(client: client, streaming: streaming, options: options);
            Assert.AreEqual(expected: 1, actual: firstWarnings,
                message: "A typed/raw collision must emit one warning.");
            Assert.AreEqual(expected: firstWarnings, actual: log.Warnings.Count,
                message: "The same collision must not warn on every request.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LegacyHttpSettings_UnsetOverridesOmitNumericDefaultsButExplicitOptionsReachWire(
            bool streaming)
        {
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: new LegacyHttpSettings(), transport: transport);
            await ExecuteAsync(client: client, streaming: streaming, options: null);
            JObject inherited = JObject.Parse(json: transport.Request.JsonBody);
            Assert.IsNull(anObject: inherited[propertyName: "temperature"],
                message: "A legacy numeric temperature does not opt into an override.");
            Assert.IsNull(anObject: inherited[propertyName: "max_tokens"],
                message: "A legacy numeric token cap does not opt into an override.");

            await ExecuteAsync(client: client, streaming: streaming,
                options: new ChatOptions { Temperature = 0.1f, MaxOutputTokens = 42 });
            JObject explicitOptions = JObject.Parse(json: transport.Request.JsonBody);
            Assert.AreEqual(expected: 0.1f, actual: (float)explicitOptions[propertyName: "temperature"]);
            Assert.AreEqual(expected: 42, actual: (int)explicitOptions[propertyName: "max_tokens"]);
        }

        private sealed class LegacyHttpSettings : IOpenAiHttpSettings
        {
            public string ApiBaseUrl => "https://legacy.test/v1";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "m";
            public float Temperature => 0.7f;
            public int RequestTimeoutSeconds => 30;
            public int MaxTokens => 512;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public IRequestHeaderProvider HeaderProvider => null;
        }

        private static OpenAiHttpOptions Settings()
        {
            return new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://custom.example/v1",
                Model = "m",
                OverrideTemperature = false,
                MaxTokens = 0,
                LogLlmInput = false,
                LogLlmOutput = false
            };
        }

        private static ChatOptions Reasoning(LlmReasoningEffort effort, int? budget = null)
        {
            return new ChatOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [key: "coreai.reasoning"] = new LlmReasoningOptions(effort: effort, budgetTokens: budget)
                }
            };
        }

        private static async Task<string> CaptureAsync(bool streaming, OpenAiHttpOptions settings, ChatOptions options)
        {
            CaptureTransport transport = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            await ExecuteAsync(client: client, streaming: streaming, options: options);
            Assert.IsNotNull(anObject: transport.Request);
            Assert.AreEqual(expected: streaming, actual: transport.Request.AcceptEventStream);
            return transport.Request.JsonBody;
        }

        private static async Task ExecuteAsync(MeaiOpenAiChatClient client, bool streaming, ChatOptions options)
        {
            ChatMessage[] messages = { new(role: ChatRole.User, content: "hello") };
            if (streaming)
                await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: messages,
                                   options: options))
                    Assert.IsNotNull(anObject: update);
            else
                await client.GetResponseAsync(chatMessages: messages, options: options);
        }

        private sealed class CaptureLog : ILog
        {
            public List<string> Warnings { get; } = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
            }
        }

        private sealed class CaptureTransport : IOpenAiHttpTransport
        {
            public string StreamBody { get; set; }
            public int ReasoningFailures { get; set; }

            public string ErrorBody { get; set; } =
                "{\"error\":{\"message\":\"Unsupported reasoning_effort\",\"param\":\"reasoning_effort\"}}";

            public List<string> Bodies { get; } = new();
            public OpenAiHttpPostRequest Request { get; private set; }
            public string DebugLabel => "RequestShapingCapture";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Request = request;
                Bodies.Add(item: request.JsonBody);
                if (Bodies.Count <= ReasoningFailures)
                    return Task.FromResult(result: new OpenAiHttpPostResult
                    {
                        StatusCode = 400,
                        BodyText = ErrorBody
                    });
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText = request.Url.EndsWith(value: "/responses")
                        ? "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"id\":\"msg_1\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}]}"
                        : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}"
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Request = request;
                Bodies.Add(item: request.JsonBody);
                if (Bodies.Count <= ReasoningFailures)
                    return Task.FromResult(result: new OpenAiHttpSseOpenResult
                    {
                        StatusCode = 400,
                        ErrorBodyText = ErrorBody
                    });
                string sse = StreamBody ?? (request.Url.EndsWith(value: "/responses")
                    ? "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_1\",\"delta\":\"ok\"}\n\n" +
                      "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[]}}\n\n"
                    : "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        [key: "Content-Type"] = new[] { "text/event-stream" }
                    }
                };
                return Task.FromResult(
                    result: result.WithRawStream(stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: sse))));
            }
        }
    }
}
#endif
