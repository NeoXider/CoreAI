#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The OpenAI Responses surface of <see cref="MeaiOpenAiChatClient"/>: request shape, streamed events, usage,
    /// the Auto selection, learning from the server, the runtime setting and Stop. Synthetic fixtures only; no
    /// request leaves the process.
    /// </summary>
    public sealed class OpenAiResponsesApiEditModeTests
    {
        private const string OpenAiBase = "https://api.openai.com/v1";

        private const string TerraResponsesRejection =
            "{\"error\":{\"message\":\"Function tools with reasoning_effort are not supported for gpt-6.1-terra in " +
            "/v1/chat/completions. To use function tools, use /v1/responses or set reasoning_effort to 'none'.\"," +
            "\"type\":\"invalid_request_error\",\"param\":\"reasoning_effort\",\"code\":\"unsupported_parameter\"}}";

        private SynchronizationContext _savedContext;

        [Test]
        public void AutoSurfaceDoesNotChangeWhenToolsOrEffortChange()
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiSurface = LlmApiSurface.Auto;
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            Assert.AreEqual(expected: LlmApiSurface.ChatCompletions,
                actual: OpenAiApiSurfaceResolver.Resolve(settings: settings, hasFunctionTools: false, effort: LlmReasoningEffort.Low));
            Assert.AreEqual(expected: LlmApiSurface.ChatCompletions,
                actual: OpenAiApiSurfaceResolver.Resolve(settings: settings, hasFunctionTools: true, effort: LlmReasoningEffort.High));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task UnsuccessfulSurfaceSuggestion_DoesNotPinTheRetry(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => index == 0 ? (400, TerraResponsesRejection) : index == 1
                    ? (404, "{\"error\":{\"message\":\"Unknown route.\"}}") : (200, ChatCompletionsReply(streaming: streaming))
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            Assert.ThrowsAsync<LlmClientException>(async () => await ExecuteAsync(client: client, streaming: streaming,
                messages: BuilderPrompt(), options: new ChatOptions()));
            Assert.AreEqual(expected: LlmApiSurface.ChatCompletions, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings));
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: new ChatOptions());
            StringAssert.EndsWith(expected: "/chat/completions", actual: transport.Requests.Last().Url);
        }

        [Test]
        public void IncidentalOrNegativeRouteMention_IsNotAdvice()
        {
            Assert.IsFalse(condition: OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: 400,
                body: "{\"error\":{\"message\":\"Do not use /v1/responses for this model.\"}}"));
            Assert.IsFalse(condition: OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: 404,
                body: "{\"error\":{\"message\":\"Request failed at a gateway that also supports /v1/responses.\"}}"));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void SurfaceRetry_KeepsSelectedProxyModelAndReportsModelRejection(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://proxy.example/v1";
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.ExtraBodyJson = "{\"model\":\"stale-host-model\",\"temperature\":0.5,\"top_p\":0.9}";
            settings.ReasoningEffort = LlmReasoningEffort.Low;
            const string reason = "The model gpt-6.1-terra does not exist or you do not have access to it.";
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => index == 0 ? (400, TerraResponsesRejection) :
                    (404, "{\"error\":{\"message\":\"" + reason + "\",\"code\":\"model_not_found\"}}")
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(async () =>
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                    options: new ChatOptions { Temperature = 0.5f, TopP = 0.9f, MaxOutputTokens = 128 }));

            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            JObject chat = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            JObject responses = JObject.Parse(json: transport.Requests[index: 1].JsonBody);
            Assert.AreEqual(expected: settings.Model, actual: chat["model"]?.ToString());
            Assert.AreEqual(expected: settings.Model, actual: responses["model"]?.ToString());
            Assert.AreEqual(expected: 128, actual: chat["max_completion_tokens"]?.Value<int>());
            Assert.AreEqual(expected: 128, actual: responses["max_output_tokens"]?.Value<int>());
            Assert.AreEqual(expected: "low", actual: chat["reasoning_effort"]?.ToString());
            Assert.AreEqual(expected: "low", actual: responses["reasoning"]?["effort"]?.ToString());
            foreach (JObject body in new[] { chat, responses })
            {
                Assert.IsNull(anObject: body["temperature"]);
                Assert.IsNull(anObject: body["top_p"]);
                Assert.IsNull(anObject: body["max_tokens"]);
            }

            string shown = LlmErrorPresentation.ToUserMessage(exception: error);
            StringAssert.Contains(expected: "HTTP 404", actual: shown);
            StringAssert.Contains(expected: reason, actual: shown);
            StringAssert.DoesNotContain(expected: "paste the key", actual: shown);
        }

        [TestCase(arg1: 401, arg2: false)]
        [TestCase(arg1: 403, arg2: false)]
        [TestCase(arg1: 401, arg2: true)]
        [TestCase(arg1: 403, arg2: true)]
        public void KeylessLocalTransportShowsTheServerRefusal(int status, bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "http://localhost:1234/v1";
            settings.ApiKey = "";
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            const string reason = "The local model is paused.";
            ScriptedTransport transport = new()
            {
                Reply = (_, _) => (status, "{\"error\":{\"message\":\"" + reason + "\"}}")
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(async () =>
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                    options: new ChatOptions()));

            OpenAiHttpPostRequest sent = transport.Requests.Single();
            Assert.IsFalse(condition: sent.Headers.Any(header => string.Equals(a: header.Key, b: "Authorization",
                comparisonType: StringComparison.OrdinalIgnoreCase)));
            string shown = LlmErrorPresentation.ToUserMessage(exception: error);
            StringAssert.Contains(expected: "HTTP " + status, actual: shown);
            StringAssert.Contains(expected: reason, actual: shown);
            StringAssert.DoesNotContain(expected: "API key", actual: shown);
        }

        [Test]
        public async Task LocalProxyCanIdentifyItsModelWhenAnInheritedDefaultIsStale()
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "http://127.0.0.1:1234/v1";
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.Model = "stale-host-default";
            settings.UseAdvisedModelOnSurfaceFallback = true;
            const string completion = "{\"id\":\"resp_model\",\"model\":\"gpt-6.1-terra\",\"status\":\"completed\"," +
                "\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}]}";
            ScriptedTransport transport = new() { Reply = (_, index) => index == 0
                ? (400, TerraResponsesRejection)
                : (200, completion) };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            ChatOptions options = new() { TopP = 0.75f, MaxOutputTokens = 128 };
            await ExecuteAsync(client: client, streaming: false, messages: BuilderPrompt(), options: options);
            await ExecuteAsync(client: client, streaming: false, messages: BuilderPrompt(), options: options);

            Assert.AreEqual(expected: 3, actual: transport.Requests.Count);
            Assert.AreEqual(expected: "stale-host-default",
                actual: JObject.Parse(json: transport.Requests[0].JsonBody)["model"]?.ToString());
            foreach (OpenAiHttpPostRequest sent in transport.Requests.Skip(count: 1))
            {
                StringAssert.EndsWith(expected: "/responses", actual: sent.Url);
                JObject body = JObject.Parse(json: sent.JsonBody);
                Assert.AreEqual(expected: "gpt-6.1-terra", actual: body["model"]?.ToString());
                Assert.AreEqual(expected: 128, actual: body["max_output_tokens"]?.Value<int>());
                Assert.IsNull(anObject: body["top_p"]);
            }
        }

        [Test]
        public async Task ProvisionalRetry_UsesTheToolDecisionForItsOwnSurface()
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.ManagedToolChannel = LlmToolChannel.Auto;
            settings.RequestCompatibility = new OpenAiRequestCompatibility();
            settings.RequestCompatibility.Remember(name: OpenAiRequestCompatibility.ToolChannel + ".ChatCompletions",
                value: "native");
            settings.RequestCompatibility.Remember(name: OpenAiRequestCompatibility.ToolChannel + ".Responses",
                value: "text");
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => index == 0 ? (400, TerraResponsesRejection) : (200, TextBody())
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);

            await ExecuteAsync(client: client, streaming: false, messages: BuilderPrompt(),
                options: ToolOptions(effort: LlmReasoningEffort.Low, tools: PlaceBlockTool(onCall: null)));

            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            Assert.IsNotNull(anObject: JObject.Parse(json: transport.Requests[index: 0].JsonBody)["tools"]);
            StringAssert.EndsWith(expected: "/responses", actual: transport.Requests[index: 1].Url);
            Assert.IsNull(anObject: JObject.Parse(json: transport.Requests[index: 1].JsonBody)["tools"]);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ChatTransportConnectFailure_UsesTheSameAddressMessageAsTest(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "http://127.0.0.1:9/v1";
            ScriptedTransport transport = new()
            {
                Reply = (_, _) => throw new System.Net.Http.HttpRequestException(message: "The request could not be sent.",
                    inner: new System.IO.IOException(message: "Connection refused."))
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);

            // WHY awaited and not Assert.ThrowsAsync: that blocks Unity's main thread while the stream-open retry's
            // backoff resumes on it, and the EditMode run hung on this test.
            LlmClientException failure = null;
            try
            {
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                    options: new ChatOptions());
            }
            catch (LlmClientException exception)
            {
                failure = exception;
            }

            Assert.IsNotNull(anObject: failure, message: "a refused connection fails the turn");
            StringAssert.StartsWith(expected: "Nothing answered at " + settings.ApiBaseUrl, actual: failure.Message);
            StringAssert.Contains(expected: "Connection refused", actual: failure.Message);
            StringAssert.DoesNotContain(expected: "key", actual: failure.Message);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ConfirmedSurface_IsScopedToOneConfigurationAndExpiresAfterRepeatedFailures(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => index switch
                {
                    0 => (400, TerraResponsesRejection),
                    1 => (200, streaming ? TextStream() : TextBody()),
                    2 or 3 => (404, "{\"error\":{\"message\":\"Route unavailable.\"}}"),
                    _ => (200, ChatCompletionsReply(streaming: streaming))
                }
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: new ChatOptions());
            Assert.AreEqual(expected: LlmApiSurface.Responses, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings));

            OpenAiHttpOptions another = OpenAiHttpOptions.From(source: settings);
            another.ApiKey = "different-fixture-credential";
            Assert.AreEqual(expected: LlmApiSurface.ChatCompletions, actual: OpenAiApiSurfaceResolver.Resolve(settings: another));
            Assert.ThrowsAsync<LlmClientException>(async () => await ExecuteAsync(client: client, streaming: streaming,
                messages: BuilderPrompt(), options: new ChatOptions()));
            Assert.AreEqual(expected: LlmApiSurface.Responses, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings));
            Assert.ThrowsAsync<LlmClientException>(async () => await ExecuteAsync(client: client, streaming: streaming,
                messages: BuilderPrompt(), options: new ChatOptions()));
            Assert.AreEqual(expected: LlmApiSurface.ChatCompletions, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings));
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: new ChatOptions());
            StringAssert.EndsWith(expected: "/chat/completions", actual: transport.Requests.Last().Url);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void EscapedCredentialWireError_IsRedactedBeforeTheExceptionAndDiagnostics(bool streaming)
        {
            const string dummy = "opaque-fixture-credential";
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiKey = dummy;
            ScriptedTransport transport = new()
            {
                Reply = (_, _) => (401,
                    "{\"error\":{\"message\":\"api-key: expired, received opaque-fixture-\\u0063redential\"}}")
            };
            CaptureLog log = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log);
            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: new ChatOptions()));
            string providerMessage = (string)JObject.Parse(json: failure.ProviderErrorBody)["error"]["message"];
            Assert.IsFalse(condition: providerMessage.Contains(value: dummy), message: "Credential reached the exception.");
            StringAssert.Contains(expected: "api-key: expired, received [redacted]", actual: providerMessage);
            Assert.IsFalse(condition: log.Warnings.Any(line => line.Contains(value: dummy) || line.Contains(value: "\\u0063redential")),
                message: "A diagnostic retained a credential.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void ProviderEcho_DropsPrivatePromptFromDiagnosticsAndKeepsTheActionableReason(bool streaming)
        {
            const string prompt = "Confidential \u00e9tiquette and a private instruction";
            const string shortPrompt = "filepin";
            const string key = "synthetic-secret.+/key";
            string encoded = Convert.ToBase64String(inArray: Encoding.UTF8.GetBytes(s: key));
            string wire = new JObject
            {
                ["error"] = new JObject { ["message"] = "Incorrect API key provided: " + encoded, ["input"] = prompt },
                ["details"] = new JArray("Rejected this request: " + prompt, "Private input: " + shortPrompt)
            }.ToString(formatting: Formatting.None).Replace(oldValue: "é", newValue: "\\u00e9");
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiKey = key;
            settings.LogLlmInput = false;
            settings.EnableHttpDebugLogging = false;
            ScriptedTransport transport = new() { Reply = (_, _) => (401, wire) };
            CaptureLog log = new();
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log);

            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                await ExecuteAsync(client: client, streaming: streaming,
                    messages: new[]
                    {
                        new ChatMessage(role: ChatRole.System, content: shortPrompt),
                        new ChatMessage(role: ChatRole.User, content: prompt)
                    }, options: new ChatOptions()));

            foreach (string diagnostic in log.Entries.Concat(new[] { failure.ToString(), failure.ProviderErrorBody }))
            {
                StringAssert.DoesNotContain(expected: "private instruction", actual: diagnostic);
                StringAssert.DoesNotContain(expected: shortPrompt, actual: diagnostic);
                StringAssert.DoesNotContain(expected: encoded, actual: diagnostic);
            }
            string player = LlmErrorPresentation.ForChatTurn(code: failure.ErrorCode, detail: failure.Message,
                status: failure.HttpStatus, body: failure.ProviderErrorBody);
            StringAssert.Contains(expected: "Incorrect API key provided: [redacted]", actual: player);
            StringAssert.Contains(expected: "paste the key and press Save", actual: player);
        }

        [Test]
        public async Task EndpointCompatibility_RestoresLearnedSurfaceAndReasoningWithoutASecondRefusal()
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://responses.example.test/v1";
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.Model = "test-model";
            settings.ReasoningEffort = LlmReasoningEffort.Low;
            settings.RequestCompatibility = new OpenAiRequestCompatibility();
            ScriptedTransport transport = new()
            {
                Reply = (request, _) => request.Url.EndsWith(value: "/chat/completions", comparisonType: StringComparison.Ordinal)
                    ? (400, TerraResponsesRejection)
                    : JObject.Parse(json: request.JsonBody)["reasoning"]?["summary"] != null
                        ? (400, "{\"error\":{\"param\":\"reasoning.summary\",\"message\":\"Summary is unavailable.\"}}")
                        : (200, TextBody())
            };
            using (MeaiOpenAiChatClient first = new(settings: settings, transport: transport))
                await ExecuteAsync(client: first, streaming: false, messages: BuilderPrompt(), options: new ChatOptions());
            Assert.AreEqual(expected: 3, actual: transport.Requests.Count);
            string saved = JsonConvert.SerializeObject(value: settings.RequestCompatibility);

            MeaiOpenAiChatClient.ResetSessionCapabilities();
            OpenAiHttpOptions restored = OpenAiHttpOptions.From(source: settings);
            restored.RequestCompatibility = JsonConvert.DeserializeObject<OpenAiRequestCompatibility>(value: saved);
            transport.Requests.Clear();
            using (MeaiOpenAiChatClient restarted = new(settings: restored, transport: transport))
                await ExecuteAsync(client: restarted, streaming: false, messages: BuilderPrompt(), options: new ChatOptions());

            Assert.AreEqual(expected: 1, actual: transport.Requests.Count,
                message: string.Join(", ", transport.Requests.Select(selector: request => request.Url)));
            OpenAiHttpPostRequest firstRequest = transport.Requests[index: 0];
            StringAssert.EndsWith(expected: "/responses", actual: firstRequest.Url);
            JObject body = JObject.Parse(json: firstRequest.JsonBody);
            Assert.AreEqual(expected: "low", actual: body["reasoning"]?["effort"]?.Value<string>());
            Assert.IsNull(anObject: body["reasoning"]?["summary"]);
            Assert.AreEqual(expected: LlmApiSurface.Auto, actual: restored.ApiSurface);
        }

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

        [Test]
        public async Task Terra_ToolTurnWithMediumEffort_SendsTheGoldenResponsesRequest(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            ScriptedTransport transport = new() { Reply = (_, _) => (200, streaming ? TextStream() : TextBody()) };
            AIFunction placeBlock = PlaceBlockTool(onCall: null);
            using MeaiOpenAiChatClient client = new(settings: TerraSettings(), transport: transport);

            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                options: ToolOptions(effort: LlmReasoningEffort.Medium, tools: placeBlock));

            Assert.AreEqual(expected: 1, actual: transport.Requests.Count);
            Assert.AreEqual(expected: OpenAiBase + "/responses", actual: transport.Requests[index: 0].Url);
            Assert.AreEqual(expected: streaming, actual: transport.Requests[index: 0].AcceptEventStream);
            JObject expected = new()
            {
                [propertyName: "model"] = "gpt-6.1-terra",
                [propertyName: "input"] = new JArray
                {
                    new JObject { [propertyName: "role"] = "system", [propertyName: "content"] = "You are a builder." },
                    new JObject { [propertyName: "role"] = "user", [propertyName: "content"] = "Build a tower." }
                },
                [propertyName: "store"] = false,
                [propertyName: "tools"] = new JArray
                {
                    new JObject
                    {
                        [propertyName: "type"] = "function",
                        [propertyName: "name"] = "place_block",
                        [propertyName: "description"] = "Places one block.",
                        [propertyName: "parameters"] = JToken.Parse(json: placeBlock.JsonSchema.ToString()),
                        [propertyName: "strict"] = false
                    }
                },
                [propertyName: "tool_choice"] = "auto",
                [propertyName: "parallel_tool_calls"] = true,
                [propertyName: "max_output_tokens"] = 4096,
                [propertyName: "reasoning"] = new JObject
                {
                    [propertyName: "effort"] = "medium",
                    [propertyName: "summary"] = "auto"
                }
            };
            if (streaming) expected[propertyName: "stream"] = true;
            JObject actual = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            TestContext.Out.WriteLine(value: transport.Requests[index: 0].JsonBody);
            Assert.IsTrue(condition: JToken.DeepEquals(t1: expected, t2: actual),
                message: "Expected:\n" + expected + "\nActual:\n" + actual);
        }

        [Test]
        public async Task ToolRoundTrip_NonStreamingSmartLoop_SendsCallOutputAndEchoesReasoning()
        {
            int calls = 0;
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => (200, index == 0
                    ? new JObject
                    {
                        [propertyName: "id"] = "resp_1",
                        [propertyName: "model"] = "gpt-6.1-terra-2026-10-01",
                        [propertyName: "status"] = "completed",
                        [propertyName: "output"] = new JArray
                        {
                            ReasoningItem(id: "rs_1", summary: "Place the base first.", encrypted: "enc-1"),
                            FunctionCallItem(id: "fc_1", callId: "call_1", name: "place_block",
                                arguments: "{\"x\":1}")
                        },
                        [propertyName: "usage"] = Usage(input: 900, cached: 0, output: 40, reasoning: 30)
                    }.ToString(formatting: Formatting.None)
                    : TextBody(text: "Tower built."))
            };
            using MeaiOpenAiChatClient raw = new(settings: TerraSettings(), transport: transport);
            SmartToolCallingChatClient loop = new(innerClient: raw, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: Array.Empty<ILlmTool>(), roleId: "Test", maxConsecutiveErrors: 3);

            ChatResponse response = await loop.GetResponseAsync(chatMessages: BuilderPrompt(),
                options: ToolOptions(effort: LlmReasoningEffort.Medium,
                    tools: PlaceBlockTool(onCall: x =>
                    {
                        calls++;
                        Assert.AreEqual(expected: 1, actual: x);
                    })));

            Assert.AreEqual(expected: 1, actual: calls);
            StringAssert.Contains(expected: "Tower built.", actual: response.Text);
            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            Assert.IsTrue(condition: transport.Requests.All(request => request.Url.EndsWith(value: "/responses")));
            AssertRoundTripInput(body: JObject.Parse(json: transport.Requests[index: 1].JsonBody),
                output: "placed 1");
        }

        [Test]
        public async Task ToolRoundTrip_StreamingFunctionLoop_SendsCallOutputAndEchoesReasoning()
        {
            int calls = 0;
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => (200, index == 0
                    ? ToolCallStream(callId: "call_1", arguments: "{\"x\":1}")
                    : TextStream(text: "Tower built."))
            };
            using MeaiOpenAiChatClient raw = new(settings: TerraSettings(), transport: transport);
            FunctionInvokingChatClient loop = new(innerClient: raw);

            StringBuilder text = new();
            StringBuilder reasoning = new();
            await foreach (ChatResponseUpdate update in loop.GetStreamingResponseAsync(messages: BuilderPrompt(),
                               options: ToolOptions(effort: LlmReasoningEffort.Medium,
                                   tools: PlaceBlockTool(onCall: _ => calls++))))
            {
                text.Append(value: update.Text);
                foreach (TextReasoningContent part in update.Contents.OfType<TextReasoningContent>())
                    reasoning.Append(value: part.Text);
            }

            Assert.AreEqual(expected: 1, actual: calls);
            Assert.AreEqual(expected: "Tower built.", actual: text.ToString());
            Assert.AreEqual(expected: "Place the base first.\n\nThen stack.", actual: reasoning.ToString());
            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            AssertRoundTripInput(body: JObject.Parse(json: transport.Requests[index: 1].JsonBody),
                output: "placed 1");
        }

        [Test]
        public void StreamEvents_SplitAcrossTinyReads_ParseExactlyLikeOneRead([Values(1, 3, 7, 64)] int chunk)
        {
            List<ChatResponseUpdate> whole = StreamAsync(body: ToolCallStream(callId: "call_1",
                arguments: "{\"x\":12,\"note\":\"Grüße 東京 ✓\"}"), chunkSize: 0).GetAwaiter().GetResult();
            List<ChatResponseUpdate> split = StreamAsync(body: ToolCallStream(callId: "call_1",
                arguments: "{\"x\":12,\"note\":\"Grüße 東京 ✓\"}"), chunkSize: chunk).GetAwaiter().GetResult();

            Assert.AreEqual(expected: Describe(updates: whole), actual: Describe(updates: split));
            FunctionCallContent call = split.SelectMany(update => update.Contents).OfType<FunctionCallContent>()
                .Single();
            Assert.AreEqual(expected: "call_1", actual: call.CallId);
            Assert.AreEqual(expected: "Grüße 東京 ✓", actual: call.Arguments[key: "note"]?.ToString());
            Assert.AreEqual(expected: ChatFinishReason.ToolCalls, actual: split.Last().FinishReason);
        }

        [Test]
        public void FunctionCall_IsEmittedWhenItsItemIsDone_BeforeTheResponseCompletes()
        {
            List<ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseResponsesStreamForTests(
                lines: Lines(body: ToolCallStream(callId: "call_1", arguments: "{\"x\":2}")));
            int callIndex = updates.FindIndex(update => update.Contents.OfType<FunctionCallContent>().Any());
            int finishIndex = updates.FindIndex(update => update.FinishReason != null);

            Assert.GreaterOrEqual(arg1: callIndex, arg2: 0);
            Assert.Less(arg1: callIndex, arg2: finishIndex,
                message: "A tool call must reach the loop as soon as its item is done (execute-as-you-stream).");
            FunctionCallContent call = updates[index: callIndex].Contents.OfType<FunctionCallContent>().Single();
            Assert.AreEqual(expected: "place_block", actual: call.Name);
            Assert.AreEqual(expected: "2", actual: call.Arguments[key: "x"]?.ToString());
            StringAssert.Contains(expected: "enc-1",
                actual: call.AdditionalProperties[key: MeaiOpenAiChatClient.ResponsesReasoningItemsKey] as string);
            Assert.AreEqual(expected: 1, actual: updates.SelectMany(update => update.Contents)
                .OfType<FunctionCallContent>().Count(), message: "The completed output must not repeat the call.");
        }

        [Test]
        public void CompletedOutput_RecoversACallWhoseEventsWereLost()
        {
            string body = Event(type: "response.completed", payload: new JObject
            {
                [propertyName: "response"] = new JObject
                {
                    [propertyName: "id"] = "resp_lost",
                    [propertyName: "status"] = "completed",
                    [propertyName: "output"] = new JArray
                    {
                        FunctionCallItem(id: "fc_9", callId: "call_9", name: "place_block", arguments: "{\"x\":9}")
                    }
                }
            });
            List<ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseResponsesStreamForTests(lines: Lines(body: body));
            FunctionCallContent call = updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>()
                .Single();
            Assert.AreEqual(expected: "call_9", actual: call.CallId);
            Assert.AreEqual(expected: ChatFinishReason.ToolCalls, actual: updates.Last().FinishReason);
        }

        [Test]
        public void MalformedArguments_SurfaceTheParseErrorMarkersInsteadOfDroppingTheCall()
        {
            List<ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseResponsesStreamForTests(
                lines: Lines(body: ToolCallStream(callId: "call_1", arguments: "{\"x\":")));
            FunctionCallContent call = updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>()
                .Single();
            Assert.AreEqual(expected: true, actual: call.Arguments[key: ToolCallArgumentMarkers.ParseErrorKey]);
            Assert.AreEqual(expected: "{\"x\":", actual: call.Arguments[key: ToolCallArgumentMarkers.RawArgumentsKey]);
        }

        [Test]
        public void DoneOnlyProxy_EmitsEachTextOnceAndIgnoresUnknownEvents()
        {
            string body =
                Event(type: "response.created", payload: new JObject
                {
                    [propertyName: "response"] = new JObject
                        { [propertyName: "id"] = "resp_p", [propertyName: "model"] = "served-model" }
                }) +
                Event(type: "response.content_part.added", payload: new JObject { [propertyName: "item_id"] = "m1" }) +
                Event(type: "response.output_text.annotation.added",
                    payload: new JObject { [propertyName: "item_id"] = "m1" }) +
                Event(type: "response.vendor_future_event", payload: new JObject { [propertyName: "x"] = 1 }) +
                Event(type: "response.output_text.done",
                    payload: new JObject { [propertyName: "item_id"] = "m1", [propertyName: "text"] = "Hello" }) +
                Event(type: "response.output_item.done", payload: new JObject
                {
                    [propertyName: "item"] = MessageItem(id: "m1", text: "Hello")
                }) +
                Event(type: "response.output_item.done", payload: new JObject
                {
                    [propertyName: "item"] = MessageItem(id: "m2", text: " world")
                }) +
                Event(type: "response.completed", payload: new JObject
                {
                    [propertyName: "response"] = new JObject { [propertyName: "status"] = "completed" }
                });
            List<ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseResponsesStreamForTests(lines: Lines(body: body));
            Assert.AreEqual(expected: "Hello world", actual: string.Concat(values: updates.Select(update => update.Text)));
            Assert.AreEqual(expected: ChatFinishReason.Stop, actual: updates.Last().FinishReason);
            Assert.IsTrue(condition: updates.All(update => update.ResponseId == "resp_p"));
            Assert.IsTrue(condition: updates.All(update => update.ModelId == "served-model"));
        }

        [TestCase(arg1: "max_output_tokens", arg2: "length")]
        [TestCase(arg1: "content_filter", arg2: "content_filter")]
        [TestCase(arg1: "vendor_reason", arg2: "vendor_reason")]
        public void Incomplete_MapsItsReasonToTheFinishReason(string reason, string expected)
        {
            string body = Event(type: "response.output_text.delta",
                              payload: new JObject { [propertyName: "item_id"] = "m1", [propertyName: "delta"] = "Part" }) +
                          Event(type: "response.incomplete", payload: new JObject
                          {
                              [propertyName: "response"] = new JObject
                              {
                                  [propertyName: "status"] = "incomplete",
                                  [propertyName: "incomplete_details"] = new JObject
                                      { [propertyName: "reason"] = reason }
                              }
                          });
            List<ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseResponsesStreamForTests(lines: Lines(body: body));
            Assert.AreEqual(expected: new ChatFinishReason(value: expected), actual: updates.Last().FinishReason);
        }

        [TestCase(arg1: "error", arg2: "rate_limit_exceeded", arg3: LlmErrorCode.RateLimited)]
        [TestCase(arg1: "response.failed", arg2: "server_error", arg3: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg1: "response.failed", arg2: "invalid_prompt", arg3: LlmErrorCode.InvalidRequest)]
        [TestCase(arg1: "response.failed", arg2: "context_length_exceeded", arg3: LlmErrorCode.ContextLengthExceeded)]
        [TestCase(arg1: "error", arg2: "insufficient_quota", arg3: LlmErrorCode.QuotaExceeded)]
        public void ErrorEvents_ThrowATypedFailure(string eventType, string code, LlmErrorCode expected)
        {
            JObject error = new() { [propertyName: "code"] = code, [propertyName: "message"] = "Synthetic " + code };
            JObject payload = eventType == "error"
                ? error
                : new JObject
                {
                    [propertyName: "response"] = new JObject
                        { [propertyName: "status"] = "failed", [propertyName: "error"] = error }
                };
            string body = Event(type: "response.output_text.delta",
                              payload: new JObject { [propertyName: "item_id"] = "m1", [propertyName: "delta"] = "x" }) +
                          Event(type: eventType, payload: payload);

            LlmClientException failure = Assert.Throws<LlmClientException>(code: () =>
                MeaiOpenAiChatClient.ParseResponsesStreamForTests(lines: Lines(body: body)));
            Assert.AreEqual(expected: expected, actual: failure.ErrorCode);
            StringAssert.Contains(expected: code, actual: failure.Message);
        }

        [Test]
        public async Task ErrorEvent_ReachesTheStreamingCallerAsTheTypedFailure()
        {
            string body = Event(type: "error", payload: new JObject
            {
                [propertyName: "code"] = "rate_limit_exceeded",
                [propertyName: "message"] = "Rate limit reached."
            });
            LlmClientException failure = null;
            try
            {
                await StreamAsync(body: body, chunkSize: 0);
            }
            catch (LlmClientException ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(anObject: failure);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: failure.ErrorCode);
        }

        [Test]
        public async Task Usage_MapsInputCachedOutputAndReasoningTokens([Values(arg1: false, arg2: true)] bool streaming)
        {
            JObject usage = Usage(input: 1200, cached: 800, output: 300, reasoning: 200);
            ScriptedTransport transport = new()
            {
                Reply = (_, _) => (200, streaming
                    ? TextStream(usage: usage)
                    : new JObject
                    {
                        [propertyName: "id"] = "resp_u",
                        [propertyName: "status"] = "completed",
                        [propertyName: "output"] = new JArray { MessageItem(id: "m1", text: "ok") },
                        [propertyName: "usage"] = usage
                    }.ToString(formatting: Formatting.None))
            };
            using MeaiOpenAiChatClient client = new(settings: TerraSettings(), transport: transport);
            UsageDetails total = null;
            if (streaming)
            {
                await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: BuilderPrompt(),
                                   options: ToolOptions(effort: LlmReasoningEffort.Medium,
                                       tools: PlaceBlockTool(onCall: null))))
                foreach (UsageContent part in update.Contents.OfType<UsageContent>())
                    total = LlmUsageAccumulator.Accumulate(total: total, add: part.Details);
            }
            else
            {
                total = (await client.GetResponseAsync(chatMessages: BuilderPrompt(),
                    options: ToolOptions(effort: LlmReasoningEffort.Medium, tools: PlaceBlockTool(onCall: null))))
                    .Usage;
            }

            Assert.IsNotNull(anObject: total);
            Assert.AreEqual(expected: 1200, actual: total.InputTokenCount);
            Assert.AreEqual(expected: 300, actual: total.OutputTokenCount);
            Assert.AreEqual(expected: 1500, actual: total.TotalTokenCount);
            Assert.AreEqual(expected: 800, actual: total.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"]);
            Assert.AreEqual(expected: 200,
                actual: total.AdditionalCounts[key: "completion_tokens_details.reasoning_tokens"]);
        }

        [TestCase(LlmApiSurface.Auto, LlmApiSurface.Responses, LlmApiSurface.Responses)]
        [TestCase(LlmApiSurface.Auto, LlmApiSurface.Auto, LlmApiSurface.ChatCompletions)]
        [TestCase(LlmApiSurface.Auto, LlmApiSurface.AnthropicMessages, LlmApiSurface.AnthropicMessages)]
        [TestCase(LlmApiSurface.ChatCompletions, LlmApiSurface.Responses, LlmApiSurface.ChatCompletions)]
        [TestCase(LlmApiSurface.Responses, LlmApiSurface.AnthropicMessages, LlmApiSurface.Responses)]
        public void AutoSelection_UsesTheDeclaredRouteIndependentlyOfRequestOptions(LlmApiSurface setting,
            LlmApiSurface declared, LlmApiSurface expected)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiSurface = setting;
            settings.DeclaredApiSurface = declared;
            Assert.AreEqual(expected: expected, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings,
                hasFunctionTools: true, effort: LlmReasoningEffort.High));
            Assert.AreEqual(expected: expected, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings,
                hasFunctionTools: false, effort: LlmReasoningEffort.None));
        }

        [TestCase(arg1: false, arg2: "https://llm-gateway.example/v1")]
        [TestCase(arg1: true, arg2: "https://llm-gateway.example/v1")]
        [TestCase(arg1: false, arg2: OpenAiBase)]
        [TestCase(arg1: true, arg2: OpenAiBase)]
        public async Task ServerNamingResponses_SwitchesThatEndpointAndModelForTheSession(bool streaming, string url)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = url;
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.Model = url == OpenAiBase ? "gpt-7-future" : "gpt-6.1-terra";
            ScriptedTransport transport = new()
            {
                Reply = (request, _) => request.Url.EndsWith(value: "/chat/completions") &&
                                        request.JsonBody.Contains(value: "\"tools\"")
                    ? (400, TerraResponsesRejection)
                    : (200, request.Url.EndsWith(value: "/responses")
                        ? streaming ? TextStream() : TextBody()
                        : ChatCompletionsReply(streaming: streaming))
            };
            CaptureLog log = new();
            ChatOptions options = ToolOptions(effort: LlmReasoningEffort.Default, tools: PlaceBlockTool(onCall: null));
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);
            }

            Assert.AreEqual(expected: new[] { "/chat/completions", "/responses", "/responses" },
                actual: transport.Requests.Select(request => request.Url.Substring(startIndex: url.Length)).ToArray());
            Assert.IsNotNull(anObject: JObject.Parse(json: transport.Requests[index: 1].JsonBody)[propertyName: "tools"]);
            Assert.AreEqual(expected: 1,
                actual: log.Warnings.Count(line => line.Contains(value: "retrying on responses")));
            Assert.IsTrue(condition: OpenAiApiSurfaceResolver.HasLearnedResponses(settings: settings));

            settings.Model = "another-model";
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                    options: new ChatOptions());
            }

            StringAssert.EndsWith(expected: "/chat/completions", actual: transport.Requests.Last().Url,
                message: "Learning is scoped to the endpoint and the model that refused Chat Completions.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ChatCompletionsSetting_KeepsTheChatFallbackAndNeverLearnsResponses(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://llm-gateway.example/v1";
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            ScriptedTransport transport = new() { Reply = (_, _) => (400, TerraResponsesRejection) };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            try
            {
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                    options: ToolOptions(effort: LlmReasoningEffort.High, tools: PlaceBlockTool(onCall: null)));
            }
            catch (LlmClientException)
            {
            }

            Assert.IsTrue(condition: transport.Requests.All(request => request.Url.EndsWith(value: "/chat/completions")));
            Assert.IsFalse(condition: OpenAiApiSurfaceResolver.HasLearnedResponses(settings: settings));
        }

        [Test]
        public void ResponsesRequiredRejection_IsRecognisedWhenARouterWrapsIt()
        {
            string wrapped = new JObject
            {
                [propertyName: "error"] = new JObject
                {
                    [propertyName: "message"] = "Provider returned error",
                    [propertyName: "code"] = 400,
                    [propertyName: "metadata"] = new JObject
                    {
                        [propertyName: "raw"] = TerraResponsesRejection,
                        [propertyName: "provider_name"] = "OpenAI"
                    }
                }
            }.ToString(formatting: Formatting.None);

            Assert.IsTrue(condition: OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: 400,
                body: TerraResponsesRejection));
            Assert.IsTrue(condition: OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: 400, body: wrapped));
            Assert.IsFalse(condition: OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: 429, body: wrapped));
            Assert.IsFalse(condition: OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: 400,
                body: "{\"error\":{\"message\":\"Unsupported parameter: temperature\"}}"));
        }

        [TestCase(arg1: "https://llm-gateway.example/v1", arg2: false)]
        [TestCase(arg1: "https://llm-gateway.example/v1", arg2: true)]
        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: false)]
        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: true)]
        public async Task ChatCompletionsSetting_ToolsWithEffortRefusal_RetriesWithNoneOnceAndRemembersOnlyForTools(
            string url, bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = url;
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            ScriptedTransport transport = new()
            {
                Reply = (request, _) =>
                {
                    if (request.Url.EndsWith(value: "/responses")) return (200, streaming ? TextStream() : TextBody());

                    JObject body = JObject.Parse(json: request.JsonBody);
                    string effort = body[propertyName: "reasoning_effort"]?.ToString() ??
                                    body[propertyName: "reasoning"]?["effort"]?.ToString();
                    return body[propertyName: "tools"] != null && effort != null && effort != "none"
                        ? (400, TerraResponsesRejection)
                        : (200, ChatCompletionsReply(streaming: streaming));
                }
            };
            CaptureLog log = new();
            ChatOptions tools = ToolOptions(effort: LlmReasoningEffort.Medium, tools: PlaceBlockTool(onCall: null));
            ChatOptions text = new()
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                    { [key: "coreai.reasoning"] = new LlmReasoningOptions(effort: LlmReasoningEffort.Medium) }
            };
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: tools);
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: tools);
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: text);
            }

            string Effort(int index)
            {
                JObject body = JObject.Parse(json: transport.Requests[index: index].JsonBody);
                return body[propertyName: "reasoning_effort"]?.ToString() ??
                       body[propertyName: "reasoning"]?["effort"]?.ToString();
            }

            Assert.AreEqual(expected: 4, actual: transport.Requests.Count,
                message: "Only the first tool request may pay the refusal.");
            Assert.AreEqual(expected: new[] { "medium", "none", "none", "medium" },
                actual: new[] { Effort(index: 0), Effort(index: 1), Effort(index: 2), Effort(index: 3) });
            Assert.IsTrue(condition: transport.Requests.All(request => request.Url.EndsWith(value: "/chat/completions")));
            Assert.AreEqual(expected: 1, actual: log.Warnings.Count(line => line.Contains(value: "retrying once with reasoning off")));

            settings.ApiSurface = LlmApiSurface.Auto;
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport, log: log))
            {
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: tools);
            }

            Assert.AreEqual(expected: "medium", actual: Effort(index: 4),
                message: "The ChatCompletions fallback must not remove thinking from Auto tool turns.");
            Assert.IsTrue(condition: OpenAiApiSurfaceResolver.HasLearnedResponses(settings: settings),
                message: "On Auto the same refusal teaches Responses.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TerraOnChatCompletionsSetting_KeepsTextChatWithoutTools(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            ScriptedTransport transport = new() { Reply = (_, _) => (200, ChatCompletionsReply(streaming: streaming)) };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                options: ToolOptions(effort: LlmReasoningEffort.None, tools: PlaceBlockTool(onCall: null)));

            JObject body = JObject.Parse(json: transport.Requests.Single().JsonBody);
            StringAssert.EndsWith(expected: "/chat/completions", actual: transport.Requests.Single().Url);
            Assert.IsNull(anObject: body[propertyName: "tools"]);
            Assert.AreEqual(expected: "low", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ApiSurfaceSetting_RuntimeChatResponsesChat_ChangesTheNextRequest(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            ScriptedTransport transport = new()
            {
                Reply = (request, _) => (200, request.Url.EndsWith(value: "/responses")
                    ? streaming ? TextStream() : TextBody()
                    : ChatCompletionsReply(streaming: streaming))
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            ChatOptions options = ToolOptions(effort: LlmReasoningEffort.Medium, tools: PlaceBlockTool(onCall: null));
            List<string> expected = new();
            foreach (LlmApiSurface surface in new[]
                     {
                         LlmApiSurface.ChatCompletions, LlmApiSurface.Responses, LlmApiSurface.ChatCompletions,
                         LlmApiSurface.Auto
                     })
            {
                settings.ApiSurface = surface;
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);
                expected.Add(item: surface == LlmApiSurface.ChatCompletions
                    ? OpenAiBase + "/chat/completions"
                    : OpenAiBase + "/responses");
            }

            Assert.AreEqual(expected: expected, actual: transport.Requests.Select(request => request.Url).ToList());
        }

        [Test]
        public async Task Stop_MidStream_EndsTheTurnWithoutFurtherUpdates()
        {
            HangingStream stream = new(prefix: Encoding.UTF8.GetBytes(s: Event(type: "response.created",
                                                                                  payload: new JObject
                                                                                  {
                                                                                      [propertyName: "response"] =
                                                                                          new JObject
                                                                                          {
                                                                                              [propertyName: "id"] =
                                                                                                  "resp_stop"
                                                                                          }
                                                                                  }) +
                                                                              Event(type: "response.output_text.delta",
                                                                                  payload: new JObject
                                                                                  {
                                                                                      [propertyName: "item_id"] = "m1",
                                                                                      [propertyName: "delta"] = "Working"
                                                                                  })));
            ScriptedTransport transport = new() { StreamOverride = stream };
            OpenAiHttpOptions settings = TerraSettings();
            settings.ResponseWaitTimeoutSeconds = 0;
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            using CancellationTokenSource stop = new();
            int textUpdates = 0;
            OperationCanceledException stopped = null;
            try
            {
                await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: BuilderPrompt(),
                                   options: ToolOptions(effort: LlmReasoningEffort.Medium,
                                       tools: PlaceBlockTool(onCall: null)),
                                   cancellationToken: stop.Token))
                    if (!string.IsNullOrEmpty(value: update.Text))
                    {
                        textUpdates++;
                        stop.Cancel();
                    }
            }
            catch (OperationCanceledException ex)
            {
                stopped = ex;
            }

            Assert.IsNotNull(anObject: stopped, message: "Stop must end the stream with cancellation.");
            Assert.AreEqual(expected: 1, actual: textUpdates);
            Assert.AreEqual(expected: 1, actual: transport.Requests.Count, message: "Stop must not trigger a replay.");
            Assert.IsTrue(condition: stream.Disposed, message: "The response stream must be released on Stop.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryRejection_RetriesOnceWithoutTheSummaryAndRemembersIt(bool streaming)
        {
            ScriptedTransport transport = new()
            {
                Reply = (request, _) => request.JsonBody.Contains(value: "\"summary\"")
                    ? (400,
                        "{\"error\":{\"message\":\"Your organization must be verified to generate reasoning summaries.\"," +
                        "\"type\":\"invalid_request_error\",\"param\":\"reasoning.summary\",\"code\":\"unsupported_value\"}}")
                    : (200, streaming ? TextStream() : TextBody())
            };
            CaptureLog log = new();
            using MeaiOpenAiChatClient client = new(settings: TerraSettings(), transport: transport, log: log);
            ChatOptions options = ToolOptions(effort: LlmReasoningEffort.High, tools: PlaceBlockTool(onCall: null));
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);

            Assert.AreEqual(expected: 3, actual: transport.Requests.Count);
            JObject retried = JObject.Parse(json: transport.Requests[index: 1].JsonBody);
            Assert.AreEqual(expected: "high", actual: retried[propertyName: "reasoning"]?["effort"]?.Value<string>());
            Assert.IsNull(anObject: retried[propertyName: "reasoning"]?["summary"]);
            Assert.IsNull(anObject: JObject.Parse(json: transport.Requests[index: 2].JsonBody)[propertyName: "reasoning"]
                ?["summary"], message: "The refusal is remembered for this endpoint and model.");
            Assert.AreEqual(expected: 1, actual: log.Warnings.Count(line => line.Contains(value: "refused reasoning summaries")));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task EffortNoneRejection_RetriesWithLowAndRemembersTheFloor(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.Model = "gpt-6.3-fixture";
            ScriptedTransport transport = new()
            {
                Reply = (request, _) => request.JsonBody.Contains(value: "\"effort\":\"none\"")
                    ? (400,
                        "{\"error\":{\"message\":\"Unsupported value: 'none' is not supported with this model.\"," +
                        "\"type\":\"invalid_request_error\",\"param\":\"reasoning.effort\",\"code\":\"unsupported_value\"}}")
                    : (200, streaming ? TextStream() : TextBody())
            };
            settings.ApiSurface = LlmApiSurface.Responses;
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            ChatOptions options = ToolOptions(effort: LlmReasoningEffort.None, tools: PlaceBlockTool(onCall: null));
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: options);

            Assert.AreEqual(expected: new[] { "none", "low", "low" },
                actual: transport.Requests.Select(request =>
                    JObject.Parse(json: request.JsonBody)[propertyName: "reasoning"]?["effort"]?.Value<string>()).ToArray());
        }

        [TestCase(LlmApiSurface.ChatCompletions, "tools.channel.ChatCompletions")]
        [TestCase(LlmApiSurface.Responses, "tools.channel.Responses")]
        [TestCase(LlmApiSurface.AnthropicMessages, "tools.channel.AnthropicMessages")]
        public void WarmedToolChannelLookupUsesPersistedKeysWithoutAllocating(LlmApiSurface surface, string key)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ManagedToolChannel = LlmToolChannel.Auto;
            settings.RequestCompatibility = new OpenAiRequestCompatibility();
            settings.RequestCompatibility.Remember(name: key, value: "native");
            Assert.IsTrue(condition: settings.SupportsNativeTools(fallback: false, surface: surface));

            long before = GC.GetAllocatedBytesForCurrentThread();
            bool native = true;
            for (int iteration = 0; iteration < 1000; iteration++)
                native &= settings.SupportsNativeTools(fallback: false, surface: surface);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.IsTrue(condition: native);
            Assert.AreEqual(expected: 0L, actual: bytes);
        }

        [TestCase("gpt-6.2-sol", false)]
        [TestCase("gpt-6.2-sol", true)]
        [TestCase("gpt-6.2-astra", false)]
        [TestCase("gpt-6.2-astra", true)]
        public async Task Gpt62UsesLowOnTheFirstRequestAndRoutesToolsToResponses(string model, bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://gpt-proxy.example.test/v1";
            settings.Model = model;
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => (200, index == 0 ? ChatCompletionsReply(streaming: streaming) :
                    streaming ? TextStream() : TextBody())
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            ChatOptions text = new()
            {
                MaxOutputTokens = 2048, Temperature = 0.7f, TopP = 0.8f,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["coreai.reasoning"] = new LlmReasoningOptions(effort: LlmReasoningEffort.None)
                }
            };
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: text);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                options: ToolOptions(effort: LlmReasoningEffort.None, tools: PlaceBlockTool(onCall: null)));

            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            StringAssert.EndsWith(expected: "/chat/completions", actual: transport.Requests[0].Url);
            StringAssert.EndsWith(expected: "/responses", actual: transport.Requests[1].Url);
            JObject chat = JObject.Parse(json: transport.Requests[0].JsonBody);
            JObject response = JObject.Parse(json: transport.Requests[1].JsonBody);
            Assert.AreEqual(expected: "low", actual: chat["reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: 2048, actual: chat["max_completion_tokens"]?.Value<int>());
            Assert.AreEqual(expected: "low", actual: response["reasoning"]?["effort"]?.Value<string>());
            Assert.AreEqual(expected: 4096, actual: response["max_output_tokens"]?.Value<int>());
            Assert.AreEqual(expected: "place_block", actual: response["tools"]?[0]?["name"]?.Value<string>());
            foreach (JObject body in new[] { chat, response })
            {
                Assert.IsNull(anObject: body["temperature"]);
                Assert.IsNull(anObject: body["top_p"]);
                Assert.AreEqual(expected: model, actual: body["model"]?.Value<string>());
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task Gpt62ChatCompletionsPin_PreservesNativeTools(bool streaming)
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://gpt-proxy.example.test/v1";
            settings.Model = "gpt-6.2-sol";
            settings.ApiSurface = LlmApiSurface.ChatCompletions;
            settings.ManagedToolChannel = LlmToolChannel.Auto;
            settings.RequestCompatibility = new OpenAiRequestCompatibility();
            settings.RequestCompatibility.Remember(
                name: OpenAiRequestCompatibility.ToolChannelKey(surface: LlmApiSurface.ChatCompletions), value: "native");
            settings.RequestCompatibility.Remember(
                name: OpenAiRequestCompatibility.ToolChannelKey(surface: LlmApiSurface.Responses), value: "text");
            ScriptedTransport transport = new()
            {
                Reply = (request, _) => request.Url.EndsWith(value: "/chat/completions", comparisonType: StringComparison.Ordinal)
                    ? (200, ChatCompletionsReply(streaming: streaming))
                    : (404, "{\"error\":{\"message\":\"Use /v1/chat/completions\"}}")
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport, supportsNativeToolCalling: false);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(),
                options: ToolOptions(effort: LlmReasoningEffort.None, tools: PlaceBlockTool(onCall: null)));

            OpenAiHttpPostRequest request = transport.Requests.Single();
            StringAssert.EndsWith(expected: "/chat/completions", actual: request.Url);
            Assert.AreEqual(expected: streaming, actual: request.AcceptEventStream);
            JObject body = JObject.Parse(json: request.JsonBody);
            Assert.AreEqual(expected: "gpt-6.2-sol", actual: body["model"]?.Value<string>());
            Assert.AreEqual(expected: "place_block", actual: body["tools"]?[0]?["function"]?["name"]?.Value<string>());
            Assert.AreEqual(expected: "auto", actual: body["tool_choice"]?.Value<string>());
            Assert.AreEqual(expected: "low", actual: body["reasoning_effort"]?.Value<string>());
            Assert.IsTrue(condition: settings.SupportsNativeTools(fallback: false));
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public async Task UnnamedResponsesAdviceUsesAnAdvertisedDefaultOrSoleModel(bool streaming, bool explicitDefault)
        {
            const string expectedModel = "gpt-6.2-astra";
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://gpt-proxy.example.test/v1";
            settings.Model = "stale-host-default";
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.UseAdvisedModelOnSurfaceFallback = true;
            int lists = 0;
            settings.SurfaceFallbackModelList = _ =>
            {
                lists++;
                return Task.FromResult(result: new LlmModelListing
                {
                    Ok = true, PreferredModel = explicitDefault ? expectedModel : "",
                    Models = explicitDefault ? new[] { "other-model", expectedModel } : new[] { expectedModel }
                });
            };
            ScriptedTransport transport = new()
            {
                Reply = (_, index) => index == 0
                    ? (400, "{\"error\":{\"message\":\"Use /v1/responses for this model.\"}}")
                    : (200, streaming ? TextStream() : TextBody())
            };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: new ChatOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["coreai.reasoning"] = new LlmReasoningOptions(effort: LlmReasoningEffort.None)
                }
            });

            Assert.AreEqual(expected: 1, actual: lists);
            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            StringAssert.EndsWith(expected: "/responses", actual: transport.Requests[1].Url);
            JObject response = JObject.Parse(json: transport.Requests[1].JsonBody);
            Assert.AreEqual(expected: expectedModel, actual: response["model"]?.Value<string>());
            Assert.AreEqual(expected: "low", actual: response["reasoning"]?["effort"]?.Value<string>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AmbiguousCatalogueKeepsTheOriginalProviderFailure(bool streaming)
        {
            const string detail = "Use /v1/responses for this model.";
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiBaseUrl = "https://gpt-proxy.example.test/v1";
            settings.Model = "stale-host-default";
            settings.DeclaredApiSurface = LlmApiSurface.Auto;
            settings.UseAdvisedModelOnSurfaceFallback = true;
            settings.SurfaceFallbackModelList = _ => Task.FromResult(result: new LlmModelListing
            {
                Ok = true, Models = new[] { "gpt-6.2-sol", "gpt-6.2-astra" }
            });
            ScriptedTransport transport = new() { Reply = (_, _) => (400, "{\"error\":{\"message\":\"" + detail + "\"}}") };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);

            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(async () =>
                await ExecuteAsync(client: client, streaming: streaming, messages: BuilderPrompt(), options: null));
            Assert.AreEqual(expected: 400, actual: error.HttpStatus);
            StringAssert.Contains(expected: detail, actual: error.ProviderErrorBody);
            StringAssert.EndsWith(expected: "/chat/completions", actual: transport.Requests.Single().Url);
        }

        [Test]
        public async Task TransportWithoutSse_ReplaysTheResponsesBodyAsStreamingUpdates()
        {
            ScriptedTransport transport = new()
            {
                SupportsSseStreaming = false,
                Reply = (_, _) => (200, new JObject
                {
                    [propertyName: "id"] = "resp_webgl",
                    [propertyName: "model"] = "gpt-6.1-terra",
                    [propertyName: "status"] = "completed",
                    [propertyName: "output"] = new JArray
                    {
                        ReasoningItem(id: "rs_1", summary: "Plan.", encrypted: "enc-1"),
                        FunctionCallItem(id: "fc_1", callId: "call_1", name: "place_block", arguments: "{\"x\":3}")
                    },
                    [propertyName: "usage"] = Usage(input: 50, cached: 10, output: 20, reasoning: 5)
                }.ToString(formatting: Formatting.None))
            };
            using MeaiOpenAiChatClient client = new(settings: TerraSettings(), transport: transport);
            List<ChatResponseUpdate> updates = new();
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: BuilderPrompt(),
                               options: ToolOptions(effort: LlmReasoningEffort.Medium,
                                   tools: PlaceBlockTool(onCall: null))))
                updates.Add(item: update);

            Assert.IsFalse(condition: transport.Requests.Single().AcceptEventStream);
            StringAssert.EndsWith(expected: "/responses", actual: transport.Requests.Single().Url);
            FunctionCallContent call = updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>()
                .Single();
            Assert.AreEqual(expected: "call_1", actual: call.CallId);
            Assert.AreEqual(expected: "Plan.", actual: string.Concat(values: updates.SelectMany(update =>
                update.Contents.OfType<TextReasoningContent>().Select(part => part.Text))));
            Assert.AreEqual(expected: ChatFinishReason.ToolCalls, actual: updates.Last().FinishReason);
            Assert.AreEqual(expected: 50, actual: updates.SelectMany(update => update.Contents)
                .OfType<UsageContent>().Single().Details.InputTokenCount);
        }

        [Test]
        public async Task RefusedReasoningEcho_RetriesOnceWithoutItAndStopsEchoing()
        {
            int calls = 0;
            ScriptedTransport transport = new()
            {
                Reply = (request, index) =>
                {
                    if (index == 0) return (200, ToolCallStream(callId: "call_1", arguments: "{\"x\":1}"));

                    if (request.JsonBody.Contains(value: "\"encrypted_content\""))
                        return (400,
                            "{\"error\":{\"message\":\"The encrypted content for item rs_1 could not be verified.\"," +
                            "\"type\":\"invalid_request_error\",\"param\":\"input[2].encrypted_content\"," +
                            "\"code\":\"invalid_encrypted_content\"}}");

                    return (200, TextStream(text: "Tower built."));
                }
            };
            CaptureLog log = new();
            using MeaiOpenAiChatClient raw = new(settings: TerraSettings(), transport: transport, log: log);
            FunctionInvokingChatClient loop = new(innerClient: raw);
            StringBuilder text = new();
            await foreach (ChatResponseUpdate update in loop.GetStreamingResponseAsync(messages: BuilderPrompt(),
                               options: ToolOptions(effort: LlmReasoningEffort.Medium,
                                   tools: PlaceBlockTool(onCall: _ => calls++))))
                text.Append(value: update.Text);

            Assert.AreEqual(expected: 1, actual: calls);
            Assert.AreEqual(expected: "Tower built.", actual: text.ToString());
            Assert.AreEqual(expected: 3, actual: transport.Requests.Count);
            JArray retried = (JArray)JObject.Parse(json: transport.Requests[index: 2].JsonBody)[propertyName: "input"];
            Assert.IsFalse(condition: retried.Any(item => item[key: "type"]?.Value<string>() == "reasoning"));
            Assert.AreEqual(expected: "function_call_output", actual: retried.Last()?["type"]?.Value<string>());
            Assert.AreEqual(expected: 1,
                actual: log.Warnings.Count(line => line.Contains(value: "refused echoed reasoning items")));
        }

        [Test]
        public async Task ProviderBody_ChatOnlyFieldsStayOffTheResponsesWire()
        {
            OpenAiHttpOptions settings = TerraSettings();
            settings.ExtraBodyJson = "{\"max_tokens\":10,\"chat_template_kwargs\":{\"enable_thinking\":true}," +
                                     "\"reasoning_effort\":\"high\",\"verbosity\":\"low\",\"store\":true," +
                                     "\"service_tier\":\"flex\",\"tools\":[{\"type\":\"function\"}]}";
            ScriptedTransport transport = new() { Reply = (_, _) => (200, TextBody()) };
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            ChatOptions options = ToolOptions(effort: LlmReasoningEffort.Default, tools: PlaceBlockTool(onCall: null));
            settings.ApiSurface = LlmApiSurface.Responses;
            await client.GetResponseAsync(chatMessages: BuilderPrompt(), options: options);

            JObject body = JObject.Parse(json: transport.Requests.Single().JsonBody);
            foreach (string field in new[] { "max_tokens", "chat_template_kwargs", "reasoning_effort", "verbosity" })
                Assert.IsNull(anObject: body[propertyName: field], message: field);
            Assert.AreEqual(expected: "high", actual: body[propertyName: "reasoning"]?["effort"]?.Value<string>());
            Assert.AreEqual(expected: "low", actual: body[propertyName: "text"]?["verbosity"]?.Value<string>());
            Assert.AreEqual(expected: true, actual: body[propertyName: "store"]?.Value<bool>(),
                message: "A provider body may opt into stored responses.");
            Assert.AreEqual(expected: "flex", actual: body[propertyName: "service_tier"]?.Value<string>());
            Assert.AreEqual(expected: "place_block", actual: body[propertyName: "tools"]?[0]?["name"]?.Value<string>());
            Assert.AreEqual(expected: 4096, actual: body[propertyName: "max_output_tokens"]?.Value<int>());
        }

        [Test]
        public async Task ToolChoiceAndTextChannelEndpoint_FollowTheToolPolicy()
        {
            ScriptedTransport transport = new() { Reply = (_, _) => (200, TextBody()) };
            OpenAiHttpOptions settings = TerraSettings();
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport))
            {
                ChatOptions forced = ToolOptions(effort: LlmReasoningEffort.Low, tools: PlaceBlockTool(onCall: null));
                forced.ToolMode = ChatToolMode.RequireSpecific(functionName: "place_block");
                forced.AllowMultipleToolCalls = false;
                await client.GetResponseAsync(chatMessages: BuilderPrompt(), options: forced);
            }

            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.AreEqual(expected: "function", actual: body[propertyName: "tool_choice"]?["type"]?.Value<string>());
            Assert.AreEqual(expected: "place_block", actual: body[propertyName: "tool_choice"]?["name"]?.Value<string>());
            Assert.AreEqual(expected: false, actual: body[propertyName: "parallel_tool_calls"]?.Value<bool>());

            settings.ApiSurface = LlmApiSurface.Responses;
            using (MeaiOpenAiChatClient client = new(settings: settings, transport: transport,
                       supportsNativeToolCalling: false))
            {
                await client.GetResponseAsync(chatMessages: BuilderPrompt(),
                    options: ToolOptions(effort: LlmReasoningEffort.Low, tools: PlaceBlockTool(onCall: null)));
            }

            JObject textChannel = JObject.Parse(json: transport.Requests[index: 1].JsonBody);
            foreach (string field in new[] { "tools", "tool_choice", "parallel_tool_calls" })
                Assert.IsNull(anObject: textChannel[propertyName: field], message: field);
        }

        [Test]
        public void Input_MapsImagesSyntheticCallIdsAndToolResults()
        {
            List<ChatMessage> history = new()
            {
                new ChatMessage(role: ChatRole.User, contents: new List<AIContent>
                {
                    new TextContent(text: "What is this?"),
                    new DataContent(data: new byte[] { 1, 2, 3 }, mediaType: "image/png")
                }),
                new ChatMessage(role: ChatRole.Assistant, contents: new List<AIContent>
                {
                    new TextReasoningContent(text: "private reasoning"),
                    new TextContent(text: "Let me look."),
                    new FunctionCallContent(callId: "", name: "inspect", arguments: new Dictionary<string, object>
                        { ["id"] = 7 })
                }),
                new ChatMessage(role: ChatRole.Tool, contents: new List<AIContent>
                    { new FunctionResultContent(callId: "", result: null) }),
                new ChatMessage(role: ChatRole.Assistant, content: "It is a block.")
            };

            JArray input = JArray.FromObject(o: MeaiOpenAiChatClient.BuildResponsesInput(msgs: history));

            Assert.AreEqual(expected: "input_image", actual: input[index: 0]?["content"]?[1]?["type"]?.Value<string>());
            StringAssert.StartsWith(expected: "data:image/png;base64,",
                actual: input[index: 0]?["content"]?[1]?["image_url"]?.Value<string>());
            Assert.AreEqual(expected: "Let me look.", actual: input[index: 1]?["content"]?.Value<string>());
            Assert.AreEqual(expected: "function_call", actual: input[index: 2]?["type"]?.Value<string>());
            Assert.AreEqual(expected: "synth_0_0", actual: input[index: 2]?["call_id"]?.Value<string>());
            Assert.AreEqual(expected: "{\"id\":7}", actual: input[index: 2]?["arguments"]?.Value<string>());
            Assert.AreEqual(expected: "function_call_output", actual: input[index: 3]?["type"]?.Value<string>());
            Assert.AreEqual(expected: "synth_0_0", actual: input[index: 3]?["call_id"]?.Value<string>());
            Assert.AreEqual(expected: "success", actual: input[index: 3]?["output"]?.Value<string>());
            Assert.AreEqual(expected: "It is a block.", actual: input[index: 4]?["content"]?.Value<string>());
            StringAssert.DoesNotContain(expected: "private reasoning", actual: input.ToString());
        }

        [Test]
        public void PreviousTurnReasoning_IsRemovedFromResponsesInput()
        {
            FunctionCallContent call = new(callId: "previous", name: "inspect")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [MeaiOpenAiChatClient.ResponsesReasoningItemsKey] =
                        new JArray(ReasoningItem(id: "rs_old", summary: "Private previous reasoning.", encrypted: "old"))
                            .ToString()
                }
            };
            List<ChatMessage> history = new()
            {
                new ChatMessage(role: ChatRole.User, content: "Inspect."),
                new ChatMessage(role: ChatRole.Assistant, contents: new List<AIContent> { call }),
                new ChatMessage(role: ChatRole.Tool, contents: new List<AIContent>
                    { new FunctionResultContent(callId: "previous", result: "done") }),
                new ChatMessage(role: ChatRole.User, content: "Explain the result.")
            };

            JArray input = JArray.FromObject(o: MeaiOpenAiChatClient.BuildResponsesInput(msgs: history));
            StringAssert.DoesNotContain(expected: "rs_old", actual: input.ToString());
            Assert.AreEqual(expected: "function_call", actual: input[index: 1]?["type"]?.Value<string>());
            Assert.AreEqual(expected: "function_call_output", actual: input[index: 2]?["type"]?.Value<string>());
        }

        [Test]
        public void CompatReasoning_ContinuesAfterLiveInboxOrCameraFeedback()
        {
            ChatMessage task = new(role: ChatRole.User, content: "Inspect.");
            task.AdditionalProperties = new AdditionalPropertiesDictionary
                { [LlmCompletionRequest.VolatilePromptKey] = true };
            ChatMessage assistant = new(role: ChatRole.Assistant, contents: new List<AIContent>
            {
                new TextReasoningContent(text: "Required replay."),
                new FunctionCallContent(callId: "inspect1", name: "inspect")
            });
            List<ChatMessage> messages = new()
            {
                task, assistant, new ChatMessage(role: ChatRole.User, content: "Live steering or camera.")
            };
            List<Dictionary<string, object>> wire = new()
            {
                new Dictionary<string, object> { ["role"] = "user" },
                new Dictionary<string, object> { ["role"] = "assistant" },
                new Dictionary<string, object> { ["role"] = "user" }
            };

            MeaiOpenAiChatClient.EchoReasoningContent(msgs: messages, payload: wire);
            Assert.AreEqual(expected: "Required replay.",
                actual: wire[index: 1].TryGetValue(key: "reasoning_content", value: out object reasoning)
                    ? reasoning : null);
        }

        private static void AssertRoundTripInput(JObject body, string output)
        {
            JArray input = (JArray)body[propertyName: "input"];
            List<string> kinds = input.Select(item => item[key: "type"]?.Value<string>() ?? item[key: "role"]
                ?.Value<string>()).ToList();
            Assert.AreEqual(expected: new[] { "system", "user", "reasoning", "function_call", "function_call_output" },
                actual: kinds, message: input.ToString());
            Assert.AreEqual(expected: "rs_1", actual: input[index: 2]?["id"]?.Value<string>());
            Assert.AreEqual(expected: "enc-1", actual: input[index: 2]?["encrypted_content"]?.Value<string>());
            Assert.AreEqual(expected: "call_1", actual: input[index: 3]?["call_id"]?.Value<string>());
            Assert.AreEqual(expected: "place_block", actual: input[index: 3]?["name"]?.Value<string>());
            Assert.AreEqual(expected: 1,
                actual: JObject.Parse(json: input[index: 3]?["arguments"]?.Value<string>() ?? "{}")[propertyName: "x"]
                    ?.Value<int>());
            Assert.IsNull(anObject: input[index: 3]?["id"],
                message: "Output item ids stay off the input: nothing is stored under them with store:false.");
            Assert.AreEqual(expected: "call_1", actual: input[index: 4]?["call_id"]?.Value<string>());
            Assert.AreEqual(expected: output, actual: input[index: 4]?["output"]?.Value<string>());
        }

        private static OpenAiHttpOptions TerraSettings()
        {
            return new OpenAiHttpOptions
            {
                ApiBaseUrl = OpenAiBase,
                Model = "gpt-6.1-terra",
                DeclaredApiSurface = LlmApiSurface.Responses,
                OverrideTemperature = false,
                MaxTokens = 0,
                LogLlmInput = false,
                LogLlmOutput = false
            };
        }

        private static ChatMessage[] BuilderPrompt()
        {
            return new[]
            {
                new ChatMessage(role: ChatRole.System, content: "You are a builder."),
                new ChatMessage(role: ChatRole.User, content: "Build a tower.")
            };
        }

        private static AIFunction PlaceBlockTool(Action<int> onCall)
        {
            return AIFunctionFactory.Create(method: (Func<int, string>)(x =>
            {
                onCall?.Invoke(obj: x);
                return "placed " + x;
            }), name: "place_block", description: "Places one block.");
        }

        private static ChatOptions ToolOptions(LlmReasoningEffort effort, AIFunction tools)
        {
            return new ChatOptions
            {
                Tools = new List<AITool> { tools },
                ToolMode = ChatToolMode.Auto,
                AllowMultipleToolCalls = true,
                MaxOutputTokens = 4096,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [key: "coreai.reasoning"] = new LlmReasoningOptions(effort: effort)
                }
            };
        }

        private static async Task ExecuteAsync(MeaiOpenAiChatClient client, bool streaming,
            IEnumerable<ChatMessage> messages, ChatOptions options)
        {
            if (streaming)
                await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: messages,
                                   options: options))
                    Assert.IsNotNull(anObject: update);
            else
                await client.GetResponseAsync(chatMessages: messages, options: options);
        }

        private static async Task<List<ChatResponseUpdate>> StreamAsync(string body, int chunkSize)
        {
            ScriptedTransport transport = new() { Reply = (_, _) => (200, body), ChunkSize = chunkSize };
            OpenAiHttpOptions settings = TerraSettings();
            settings.ApiSurface = LlmApiSurface.Responses;
            using MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
            List<ChatResponseUpdate> updates = new();
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: BuilderPrompt(),
                               options: ToolOptions(effort: LlmReasoningEffort.Medium,
                                   tools: PlaceBlockTool(onCall: null))))
                updates.Add(item: update);
            return updates;
        }

        private static string Describe(IEnumerable<ChatResponseUpdate> updates)
        {
            StringBuilder text = new();
            foreach (ChatResponseUpdate update in updates)
            {
                text.Append(value: "[").Append(value: update.Text);
                foreach (AIContent content in update.Contents)
                    text.Append(value: content switch
                    {
                        TextReasoningContent reasoning => "|r:" + reasoning.Text,
                        FunctionCallContent call => "|c:" + call.CallId + ":" + call.Name + ":" +
                                                    JsonConvert.SerializeObject(value: call.Arguments),
                        UsageContent usage => "|u:" + usage.Details.InputTokenCount + "/" +
                                              usage.Details.OutputTokenCount,
                        _ => ""
                    });
                text.Append(value: "|f:").Append(value: update.FinishReason?.Value).Append(value: "]");
            }

            return text.ToString();
        }

        private static IEnumerable<string> Lines(string body)
        {
            return body.Split(separator: '\n');
        }

        private static string Event(string type, JObject payload)
        {
            payload[propertyName: "type"] = type;
            return "event: " + type + "\ndata: " + payload.ToString(formatting: Formatting.None) + "\n\n";
        }

        private static JObject ReasoningItem(string id, string summary, string encrypted)
        {
            return new JObject
            {
                [propertyName: "type"] = "reasoning",
                [propertyName: "id"] = id,
                [propertyName: "summary"] = new JArray
                {
                    new JObject { [propertyName: "type"] = "summary_text", [propertyName: "text"] = summary }
                },
                [propertyName: "encrypted_content"] = encrypted
            };
        }

        private static JObject FunctionCallItem(string id, string callId, string name, string arguments)
        {
            return new JObject
            {
                [propertyName: "type"] = "function_call",
                [propertyName: "id"] = id,
                [propertyName: "call_id"] = callId,
                [propertyName: "name"] = name,
                [propertyName: "arguments"] = arguments,
                [propertyName: "status"] = "completed"
            };
        }

        private static JObject MessageItem(string id, string text)
        {
            return new JObject
            {
                [propertyName: "type"] = "message",
                [propertyName: "id"] = id,
                [propertyName: "role"] = "assistant",
                [propertyName: "content"] = new JArray
                {
                    new JObject { [propertyName: "type"] = "output_text", [propertyName: "text"] = text }
                }
            };
        }

        private static JObject Usage(int input, int cached, int output, int reasoning)
        {
            return new JObject
            {
                [propertyName: "input_tokens"] = input,
                [propertyName: "input_tokens_details"] = new JObject { [propertyName: "cached_tokens"] = cached },
                [propertyName: "output_tokens"] = output,
                [propertyName: "output_tokens_details"] = new JObject { [propertyName: "reasoning_tokens"] = reasoning },
                [propertyName: "total_tokens"] = input + output
            };
        }

        private static string TextBody(string text = "ok")
        {
            return new JObject
            {
                [propertyName: "id"] = "resp_text",
                [propertyName: "status"] = "completed",
                [propertyName: "output"] = new JArray { MessageItem(id: "m1", text: text) }
            }.ToString(formatting: Formatting.None);
        }

        private static string TextStream(string text = "ok", JObject usage = null)
        {
            JObject completed = new()
            {
                [propertyName: "id"] = "resp_text",
                [propertyName: "status"] = "completed",
                [propertyName: "output"] = new JArray { MessageItem(id: "m1", text: text) }
            };
            if (usage != null) completed[propertyName: "usage"] = usage;
            return Event(type: "response.created", payload: new JObject
                   {
                       [propertyName: "response"] = new JObject
                           { [propertyName: "id"] = "resp_text", [propertyName: "status"] = "in_progress" }
                   }) +
                   Event(type: "response.output_item.added", payload: new JObject
                   {
                       [propertyName: "output_index"] = 0,
                       [propertyName: "item"] = new JObject
                           { [propertyName: "type"] = "message", [propertyName: "id"] = "m1" }
                   }) +
                   Event(type: "response.output_text.delta",
                       payload: new JObject { [propertyName: "item_id"] = "m1", [propertyName: "delta"] = text }) +
                   Event(type: "response.output_text.done",
                       payload: new JObject { [propertyName: "item_id"] = "m1", [propertyName: "text"] = text }) +
                   Event(type: "response.output_item.done",
                       payload: new JObject { [propertyName: "item"] = MessageItem(id: "m1", text: text) }) +
                   Event(type: "response.completed", payload: new JObject { [propertyName: "response"] = completed });
        }

        /// <summary>
        /// A reasoning item with two summary parts, then a function call streamed as added, two argument deltas,
        /// arguments done and item done, then the completed response with usage.
        /// </summary>
        private static string ToolCallStream(string callId, string arguments)
        {
            int half = arguments.Length / 2;
            JObject call = FunctionCallItem(id: "fc_1", callId: callId, name: "place_block", arguments: arguments);
            return Event(type: "response.created", payload: new JObject
                   {
                       [propertyName: "response"] = new JObject
                       {
                           [propertyName: "id"] = "resp_tool", [propertyName: "model"] = "gpt-6.1-terra-2026-10-01",
                           [propertyName: "status"] = "in_progress"
                       }
                   }) +
                   Event(type: "response.output_item.added", payload: new JObject
                   {
                       [propertyName: "output_index"] = 0,
                       [propertyName: "item"] = new JObject
                           { [propertyName: "type"] = "reasoning", [propertyName: "id"] = "rs_1" }
                   }) +
                   Event(type: "response.reasoning_summary_part.added", payload: new JObject
                       { [propertyName: "item_id"] = "rs_1", [propertyName: "summary_index"] = 0 }) +
                   Event(type: "response.reasoning_summary_text.delta", payload: new JObject
                   {
                       [propertyName: "item_id"] = "rs_1", [propertyName: "summary_index"] = 0,
                       [propertyName: "delta"] = "Place the base first."
                   }) +
                   Event(type: "response.reasoning_summary_text.delta", payload: new JObject
                   {
                       [propertyName: "item_id"] = "rs_1", [propertyName: "summary_index"] = 1,
                       [propertyName: "delta"] = "Then stack."
                   }) +
                   Event(type: "response.output_item.done", payload: new JObject
                   {
                       [propertyName: "output_index"] = 0,
                       [propertyName: "item"] = ReasoningItem(id: "rs_1", summary: "Place the base first.",
                           encrypted: "enc-1")
                   }) +
                   Event(type: "response.output_item.added", payload: new JObject
                   {
                       [propertyName: "output_index"] = 1,
                       [propertyName: "item"] = new JObject
                       {
                           [propertyName: "type"] = "function_call", [propertyName: "id"] = "fc_1",
                           [propertyName: "call_id"] = callId, [propertyName: "name"] = "place_block",
                           [propertyName: "arguments"] = ""
                       }
                   }) +
                   Event(type: "response.function_call_arguments.delta", payload: new JObject
                   {
                       [propertyName: "item_id"] = "fc_1", [propertyName: "output_index"] = 1,
                       [propertyName: "delta"] = arguments.Substring(startIndex: 0, length: half)
                   }) +
                   Event(type: "response.function_call_arguments.delta", payload: new JObject
                   {
                       [propertyName: "item_id"] = "fc_1", [propertyName: "output_index"] = 1,
                       [propertyName: "delta"] = arguments.Substring(startIndex: half)
                   }) +
                   Event(type: "response.function_call_arguments.done", payload: new JObject
                   {
                       [propertyName: "item_id"] = "fc_1", [propertyName: "output_index"] = 1,
                       [propertyName: "arguments"] = arguments
                   }) +
                   Event(type: "response.output_item.done", payload: new JObject
                       { [propertyName: "output_index"] = 1, [propertyName: "item"] = call }) +
                   Event(type: "response.completed", payload: new JObject
                   {
                       [propertyName: "response"] = new JObject
                       {
                           [propertyName: "id"] = "resp_tool", [propertyName: "status"] = "completed",
                           [propertyName: "output"] = new JArray
                           {
                               ReasoningItem(id: "rs_1", summary: "Place the base first.", encrypted: "enc-1"),
                               call
                           },
                           [propertyName: "usage"] = Usage(input: 900, cached: 100, output: 40, reasoning: 30)
                       }
                   });
        }

        private static string ChatCompletionsReply(bool streaming)
        {
            return streaming
                ? "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
                : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}";
        }

        private sealed class CaptureLog : ILog
        {
            public List<string> Warnings { get; } = new();
            public List<string> Entries { get; } = new();

            public void Debug(string message, string tag = null)
            {
                Entries.Add(item: message);
            }

            public void Info(string message, string tag = null)
            {
                Entries.Add(item: message);
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
                Entries.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                Entries.Add(item: message);
            }
        }

        private sealed class ScriptedTransport : IOpenAiHttpTransport
        {
            public readonly List<OpenAiHttpPostRequest> Requests = new();
            public Func<OpenAiHttpPostRequest, int, (int Status, string Body)> Reply;
            public int ChunkSize;
            public Stream StreamOverride;
            public string DebugLabel => "ResponsesScripted";
            public bool SupportsSseStreaming { get; set; } = true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                (int status, string body) = Next(request: request);
                return Task.FromResult(result: new OpenAiHttpPostResult { StatusCode = status, BodyText = body });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                if (StreamOverride != null)
                {
                    Requests.Add(item: request);
                    return Task.FromResult(result: new OpenAiHttpSseOpenResult { StatusCode = 200 }
                        .WithRawStream(stream: StreamOverride));
                }

                (int status, string body) = Next(request: request);
                OpenAiHttpSseOpenResult result = new() { StatusCode = status };
                if (status != 200)
                {
                    result.ErrorBodyText = body;
                    return Task.FromResult(result: result);
                }

                byte[] bytes = Encoding.UTF8.GetBytes(s: body);
                return Task.FromResult(result: result.WithRawStream(stream: ChunkSize > 0
                    ? new ChunkedStream(bytes: bytes, chunkSize: ChunkSize)
                    : new MemoryStream(buffer: bytes)));
            }

            private (int, string) Next(OpenAiHttpPostRequest request)
            {
                Requests.Add(item: request);
                return Reply(arg1: request, arg2: Requests.Count - 1);
            }
        }

        /// <summary>Hands out at most <c>chunkSize</c> bytes per read, splitting events and UTF-8 sequences.</summary>
        private sealed class ChunkedStream : Stream
        {
            private readonly MemoryStream _inner;
            private readonly int _chunkSize;

            public ChunkedStream(byte[] bytes, int chunkSize)
            {
                _inner = new MemoryStream(buffer: bytes);
                _chunkSize = chunkSize;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return _inner.Read(buffer: buffer, offset: offset, count: Math.Min(val1: count, val2: _chunkSize));
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(result: Read(buffer: buffer, offset: offset, count: count));
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        /// <summary>Delivers a prefix, then waits for cancellation like a provider that keeps generating.</summary>
        private sealed class HangingStream : Stream
        {
            private readonly byte[] _prefix;
            private int _position;

            public HangingStream(byte[] prefix)
            {
                _prefix = prefix;
            }

            public bool Disposed { get; private set; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                if (_position < _prefix.Length)
                {
                    int length = Math.Min(val1: count, val2: _prefix.Length - _position);
                    Array.Copy(sourceArray: _prefix, sourceIndex: _position, destinationArray: buffer,
                        destinationIndex: offset, length: length);
                    _position += length;
                    return length;
                }

                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                return 0;
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing: disposing);
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }
    }
}
#endif
