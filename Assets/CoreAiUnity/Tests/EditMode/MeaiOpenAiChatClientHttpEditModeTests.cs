#if COREAI_LLM
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>EditMode HTTP transport for <see cref="MeaiOpenAiChatClient"/> via <see cref="MeaiOpenAiChatClientEditorTestHooks"/> (no real network).</summary>
    public sealed class MeaiOpenAiChatClientHttpEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY: <see cref="GetResponseAsync_ClientOwnedApiWithoutModel_FailsWithAnExplicitConfigurationError"/>
        /// below is a synchronous [Test] that blocks on Assert.ThrowsAsync; detaching the context sends the
        /// awaited delegate's continuation to the thread pool instead of back onto this same blocked
        /// thread, which would deadlock.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
        }

        [TearDown]
        public void TearDown()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [TestCase(arg1: "gpt-6.1-terra", arg2: LlmReasoningEffort.Default, arg3: false)]
        [TestCase(arg1: "gpt-6.1-terra", arg2: LlmReasoningEffort.High, arg3: false)]
        [TestCase(arg1: "gpt-6.1-terra", arg2: LlmReasoningEffort.High, arg3: true)]
        [TestCase(arg1: "gpt-6.1-terra", arg2: LlmReasoningEffort.None, arg3: false)]
        [TestCase(arg1: "gpt-6.1-terra", arg2: LlmReasoningEffort.Low, arg3: false)]
        [TestCase(arg1: "gpt-6.1-terra", arg2: LlmReasoningEffort.Medium, arg3: true)]
        [TestCase(arg1: "gpt-5.1", arg2: LlmReasoningEffort.Default, arg3: false)]
        [TestCase(arg1: "gpt-5.1", arg2: LlmReasoningEffort.High, arg3: true)]
        [TestCase(arg1: "o3", arg2: LlmReasoningEffort.Default, arg3: false)]
        [TestCase(arg1: "o4-mini", arg2: LlmReasoningEffort.High, arg3: true)]
        public async Task OpenAiReasoningRequest_UsesCompletionBudgetWithoutSamplerOrVendorFields(
            string model, LlmReasoningEffort effort, bool streaming)
        {
            JObject captured = null;
            string url = null;
            string authorization = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () =>
                new HttpClient(handler: new DelegateHttpHandler(req =>
                {
                    captured = JObject.Parse(json: req.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                    url = req.RequestUri.AbsoluteUri;
                    authorization = req.Headers.Authorization?.ToString();
                    return OkJson(json: streaming
                        ? "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
                        : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}");
                }));
            OpenAiHttpOptions settings = new()
            {
                ApiBaseUrl = "https://api.openai.com/",
                ApiKey = "test-session-secret",
                Model = model,
                ReasoningEffort = effort,
                ReasoningDialect = LlmReasoningDialect.QwenTemplate,
                ExtraBodyJson = effort is LlmReasoningEffort.None or LlmReasoningEffort.Low or LlmReasoningEffort.Medium
                    ? "{\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"test\"}}],\"tool_choice\":\"auto\"}"
                    : "{\"temperature\":0.4,\"enable_thinking\":true,\"chat_template_kwargs\":{\"enable_thinking\":true}}"
            };
            using MeaiOpenAiChatClient client = new(settings: settings);
            MEAI.ChatOptions options = new() { MaxOutputTokens = 2048, Temperature = 0.3f, TopP = 0.7f };
            if (streaming)
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") },
                                   options: options))
                {
                }
            else
                await client.GetResponseAsync(
                    chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") },
                    options: options);

            Assert.AreEqual(expected: "https://api.openai.com/v1/chat/completions", actual: url);
            Assert.AreEqual(expected: "Bearer test-session-secret", actual: authorization);
            Assert.AreEqual(expected: model, actual: captured[propertyName: "model"]?.Value<string>());
            Assert.AreEqual(expected: 2048, actual: captured[propertyName: "max_completion_tokens"]?.Value<int>());
            // WHY: tools and tool_choice from ExtraBodyJson are a supported reasoning request now; only sampler
            // and vendor thinking fields are stripped for OpenAI reasoning models.
            foreach (string field in new[]
                         { "max_tokens", "temperature", "top_p", "enable_thinking", "chat_template_kwargs" })
                Assert.IsNull(anObject: captured[propertyName: field], message: field);
            if (effort is LlmReasoningEffort.None or LlmReasoningEffort.Low or LlmReasoningEffort.Medium)
                Assert.IsNotNull(anObject: captured[propertyName: "tools"], message: "declared tools survive");
            // WHY: the None -> Low floor belongs to the routed client and to an explicit Chat Completions surface
            // for models that need Responses with tools. This raw MEAI client runs on Auto, keeps declared tools,
            // and sends the requested Off effort unchanged; the floor is asserted by the routing tests instead.
            Assert.AreEqual(expected: effort == LlmReasoningEffort.Default ? null :
                effort.ToString().ToLowerInvariant(),
                actual: captured[propertyName: "reasoning_effort"]?.Value<string>());
            if (streaming)
                Assert.AreEqual(expected: true,
                    actual: captured[propertyName: "stream_options"]?["include_usage"]?.Value<bool>());
        }

        [Test]
        public void MeaiOpenAiChatClient_LivesInPortableCoreAssembly()
        {
            Assert.AreEqual(expected: "CoreAI.Core", actual: typeof(MeaiOpenAiChatClient).Assembly.GetName().Name);
        }

        [TestCase(arg1: "http://localhost:8080/v1/chat/completions", arg2: true)]
        [TestCase(arg1: "https://LOCALHOST/v1/chat/completions", arg2: true)]
        [TestCase(arg1: "http://127.0.0.1:8080/v1/chat/completions", arg2: true)]
        [TestCase(arg1: "http://127.42.7.9/v1/chat/completions", arg2: true)]
        [TestCase(arg1: "http://[::1]:8080/v1/chat/completions", arg2: true)]
        [TestCase(arg1: "https://api.openai.com/v1/chat/completions", arg2: false)]
        [TestCase(arg1: "https://llm.internal.example/v1/chat/completions", arg2: false)]
        [TestCase(arg1: "not-a-url", arg2: false)]
        public void HttpTransport_BypassesProxyOnlyForLoopback(string url, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: HttpClientOpenAiTransport.ShouldBypassProxy(url: url));
        }

        [Test]
        public async Task GetResponseAsync_Success_ReturnsAssistantText()
        {
            const string body =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hello from mock\"}}]}";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                    handler: new DelegateHttpHandler(_ => OkJson(json: body)))
                { Timeout = System.TimeSpan.FromSeconds(value: 30) };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            MEAI.ChatResponse r =
                await client.GetResponseAsync(chatMessages: new[]
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") });

            Assert.AreEqual(expected: "hello from mock", actual: r.Text);
        }

        [Test]
        public async Task GetResponseAsync_WithoutOptionsTemperature_OmitsTemperatureInJson()
        {
            const string body =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"x\"}}]}";
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: body);
                }))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }, options: null);

            Assert.NotNull(anObject: capturedJson);
            Assert.That(actual: capturedJson, expression: Does.Not.Contain(expected: "\"temperature\""));
            Assert.That(actual: capturedJson, expression: Does.Not.Contain(expected: "\"max_tokens\""),
                message: "Legacy numeric settings alone did not opt into a wire override.");
        }

        [Test]
        public async Task GetResponseAsync_WithOptionsTemperature_IncludesTemperatureInJson()
        {
            const string body =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"x\"}}]}";
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: body);
                }))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            MEAI.ChatOptions options = new() { Temperature = 0.42f };
            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") },
                options: options);

            Assert.NotNull(anObject: capturedJson);
            StringAssert.Contains(expected: "\"temperature\"", actual: capturedJson);
            StringAssert.Contains(expected: "0.42", actual: capturedJson);
        }

        [Test]
        public async Task GetResponseAsync_ProviderDefaultReasoning_DoesNotAddThinkingFields()
        {
            const string body =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"x\"}}]}";
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: body);
                }))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: new BodySettings());
            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }, options: null);

            Assert.NotNull(anObject: capturedJson);
            JObject request = JObject.Parse(json: capturedJson);
            Assert.IsNull(anObject: request[propertyName: "enable_thinking"]);
            Assert.IsNull(anObject: request[propertyName: "chat_template_kwargs"]);
            Assert.IsNull(anObject: request[propertyName: "thinking_budget"]);
        }

        [Test]
        public async Task GetResponseAsync_DisabledReasoning_AddsQwenThinkingControls()
        {
            const string body =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"x\"}}]}";
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: body);
                }))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: new BodySettings
            {
                ReasoningModeValue = LlmReasoningMode.Disabled,
                ThinkingBudgetTokensValue = 128
            });
            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }, options: null);

            Assert.NotNull(anObject: capturedJson);
            JObject request = JObject.Parse(json: capturedJson);
            Assert.AreEqual(expected: false, actual: request[propertyName: "enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: false,
                actual: request[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: 128, actual: request[propertyName: "thinking_budget"]?.Value<int>());
        }

        [Test]
        public async Task GetResponseAsync_EnabledReasoning_MergesProviderFieldsAndKeepsReasoningSeparate()
        {
            const string body =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"final answer\",\"reasoning_content\":\"hidden plan\"}}]}";
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: body);
                }))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: new BodySettings
            {
                ExtraBodyJsonValue = "{\"top_k\":20,\"chat_template_kwargs\":{\"custom\":true}}",
                ReasoningModeValue = LlmReasoningMode.Enabled
            });
            MEAI.ChatResponse response =
                await client.GetResponseAsync(
                    chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") },
                    options: null);

            Assert.NotNull(anObject: capturedJson);
            JObject request = JObject.Parse(json: capturedJson);
            Assert.AreEqual(expected: 20, actual: request[propertyName: "top_k"]?.Value<int>());
            Assert.AreEqual(expected: true, actual: request[propertyName: "enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: true,
                actual: request[propertyName: "chat_template_kwargs"]?["custom"]?.Value<bool>());
            Assert.AreEqual(expected: true,
                actual: request[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
            Assert.AreEqual(expected: "final answer", actual: response.Text);
            Assert.AreEqual(expected: "hidden plan",
                actual: response.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public void ProviderBodyParameters_NestedObjectAndArray_AreDeterministicAndRemovable()
        {
            OpenAiHttpOptions options = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);
            options.SetProviderBodyParameter(key: "zeta", value: new JObject
            {
                [propertyName: "z"] = 1,
                [propertyName: "a"] = new JArray(
                    new JObject { [propertyName: "y"] = 2, [propertyName: "b"] = 1 },
                    "tail")
            });
            options.SetProviderBodyParameter(key: "alpha", value: true);

            Assert.AreEqual(
                expected: "{\"alpha\":true,\"zeta\":{\"a\":[{\"b\":1,\"y\":2},\"tail\"],\"z\":1}}",
                actual: options.ExtraBodyJson);

            options.SetProviderBodyParameter(key: "explicit_null", value: JValue.CreateNull());
            Assert.AreEqual(expected: JTokenType.Null,
                actual: JObject.Parse(json: options.ExtraBodyJson)[propertyName: "explicit_null"]?.Type);
            options.SetProviderBodyParameter(key: "explicit_null", value: null);
            Assert.IsNull(anObject: JObject.Parse(json: options.ExtraBodyJson)[propertyName: "explicit_null"]);
            options.RemoveProviderBodyParameter(key: "alpha");
            Assert.IsNull(anObject: JObject.Parse(json: options.ExtraBodyJson)[propertyName: "alpha"]);
        }

        [TestCase(arg: "model")]
        [TestCase(arg: "MESSAGES")]
        [TestCase(arg: "stream")]
        [TestCase(arg: "stream_options")]
        [TestCase(arg: "tools")]
        [TestCase(arg: "tool_choice")]
        public void ProviderBodyParameters_ReservedKey_IsRejectedAtomically(string key)
        {
            const string secret = "do-not-print-provider-secret";
            OpenAiHttpOptions options = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);
            options.ExtraBodyJson = "{\"safe\":1}";

            System.ArgumentException ex = Assert.Throws<System.ArgumentException>(() =>
                options.SetProviderBodyParameter(key: key, value: secret));

            Assert.AreEqual(expected: "{\"safe\":1}", actual: options.ExtraBodyJson);
            StringAssert.Contains(expected: key, actual: ex.Message);
            StringAssert.DoesNotContain(expected: secret, actual: ex.ToString());
        }

        [TestCase(arg: "temperature")]
        [TestCase(arg: "max_tokens")]
        [TestCase(arg: "max_completion_tokens")]
        [TestCase(arg: "enable_thinking")]
        [TestCase(arg: "thinking_budget")]
        [TestCase(arg: "chat_template_kwargs")]
        [TestCase(arg: "reasoning_effort")]
        [TestCase(arg: "reasoning")]
        [TestCase(arg: "thinking")]
        [TestCase(arg: "top_p")]
        [TestCase(arg: "seed")]
        [TestCase(arg: "stop")]
        [TestCase(arg: "response_format")]
        [TestCase(arg: "frequency_penalty")]
        [TestCase(arg: "presence_penalty")]
        public void ProviderBodyParameters_RequestOptionKeysRemainWritableForDynamicResolution(string key)
        {
            OpenAiHttpOptions options = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);

            options.SetProviderBodyParameter(key: key, value: new JValue(value: 7));

            Assert.That(actual: OpenAiProviderBodyParameters.IsReserved(key: key), expression: Is.False);
            Assert.That(actual: JObject.Parse(json: options.ExtraBodyJson)[propertyName: key].Value<int>(),
                expression: Is.EqualTo(expected: 7));
            options.RemoveProviderBodyParameter(key: key);
            Assert.That(actual: JObject.Parse(json: options.ExtraBodyJson)[propertyName: key], expression: Is.Null);
        }

        [Test]
        public void ProviderBodyParameters_InvalidOrDuplicateRawJson_DoesNotMutateOrLeakValues()
        {
            const string secretA = "provider-secret-alpha";
            const string secretB = "provider-secret-beta";
            OpenAiHttpOptions invalid = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);
            invalid.ExtraBodyJson = "{\"token\":\"" + secretA + "\"";

            System.ArgumentException invalidEx = Assert.Throws<System.ArgumentException>(() =>
                invalid.SetProviderBodyParameter(key: "provider",
                    value: new JObject { [propertyName: "token"] = secretB }));

            Assert.AreEqual(expected: "{\"token\":\"" + secretA + "\"", actual: invalid.ExtraBodyJson);
            StringAssert.DoesNotContain(expected: secretA, actual: invalidEx.ToString());
            StringAssert.DoesNotContain(expected: secretB, actual: invalidEx.ToString());

            OpenAiHttpOptions duplicate = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);
            duplicate.ExtraBodyJson = "{\"route\":\"" + secretA + "\",\"route\":\"" + secretB + "\"}";
            System.ArgumentException duplicateEx = Assert.Throws<System.ArgumentException>(() =>
                duplicate.SetProviderBodyParameter(key: "session_id", value: "opaque-cohort"));

            StringAssert.DoesNotContain(expected: secretA, actual: duplicateEx.ToString());
            StringAssert.DoesNotContain(expected: secretB, actual: duplicateEx.ToString());
            StringAssert.Contains(expected: "without duplicate property names", actual: duplicateEx.Message);
        }

        [Test]
        public async Task GetResponseAsync_SafeProviderParameters_MergeNestedObjectAndArray()
        {
            const string body = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"x\"}}]}";
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: body);
                })) { Timeout = System.TimeSpan.FromSeconds(value: 30) };

            OpenAiHttpOptions options = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);
            options.SetProviderBodyParameter(key: "provider", value: new JObject
            {
                [propertyName: "order"] = new JArray(content: "cloudflare/fp8"),
                [propertyName: "allow_fallbacks"] = false
            });
            options.SetProviderBodyParameter(key: "session_id", value: "coreai-teacher-v3");

            MeaiOpenAiChatClient client = new(settings: options);
            await client.GetResponseAsync(chatMessages: new[]
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") });

            JObject request = JObject.Parse(json: capturedJson);
            Assert.AreEqual(expected: "cloudflare/fp8",
                actual: request[propertyName: "provider"]?["order"]?[0]?.Value<string>());
            Assert.AreEqual(expected: false,
                actual: request[propertyName: "provider"]?["allow_fallbacks"]?.Value<bool>());
            Assert.AreEqual(expected: "coreai-teacher-v3",
                actual: request[propertyName: "session_id"]?.Value<string>());
        }

        [Test]
        public async Task GetStreamingResponseAsync_SafeProviderParameters_MergeNestedObjectAndArray()
        {
            string capturedJson = null;
            // WHY: since 7.49.0 a stream without a terminal frame is an interrupted answer and fails.
            const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n\ndata: [DONE]\n\n";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkEventStream(stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: sse)));
                })) { Timeout = System.TimeSpan.FromSeconds(value: 30) };

            OpenAiHttpOptions options = OpenAiHttpOptions.From(source: TestHttpSettings.Instance);
            options.SetProviderBodyParameter(key: "provider", value: new JObject
            {
                [propertyName: "order"] = new JArray(content: "cloudflare/fp8"),
                [propertyName: "allow_fallbacks"] = false
            });

            MeaiOpenAiChatClient client = new(settings: options);
            await foreach (MEAI.ChatResponseUpdate _ in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
            {
            }

            JObject request = JObject.Parse(json: capturedJson);
            Assert.AreEqual(expected: "cloudflare/fp8",
                actual: request[propertyName: "provider"]?["order"]?[0]?.Value<string>());
            Assert.AreEqual(expected: false,
                actual: request[propertyName: "provider"]?["allow_fallbacks"]?.Value<bool>());
            Assert.AreEqual(expected: true, actual: request[propertyName: "stream"]?.Value<bool>());
        }

        [Test]
        public async Task GetResponseAsync_ServerManagedApiWithoutModel_OmitsModelFromTheBody()
        {
            string capturedJson = null;
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkJson(json: "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
                })) { Timeout = System.TimeSpan.FromSeconds(value: 30) };

            MeaiOpenAiChatClient client = new(settings: new ModelSettings
            {
                ModelValue = "",
                ExecutionModeValue = LlmExecutionMode.ServerManagedApi
            });

            await client.GetResponseAsync(chatMessages: new[]
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "x") });

            Assert.NotNull(anObject: capturedJson);
            Assert.IsNull(anObject: JObject.Parse(json: capturedJson)[propertyName: "model"],
                message: "ServerManagedApi means the BACKEND picks the model: sending an empty or invented name " +
                         "either fails at the provider or bills a model nobody selected.");
        }

        [Test]
        public void GetResponseAsync_ClientOwnedApiWithoutModel_FailsWithAnExplicitConfigurationError()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(_ =>
                    OkJson(json: "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}")))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: new ModelSettings
            {
                ModelValue = "",
                ExecutionModeValue = LlmExecutionMode.ClientOwnedApi
            });

            LlmClientException ex = Assert.ThrowsAsync<LlmClientException>(async () =>
                await client.GetResponseAsync(chatMessages: new[]
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "x") }));

            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: ex.ErrorCode,
                message: "A missing model is a configuration error, not a silent fallback to a built-in default.");
        }

        [Test]
        public async Task GetResponseAsync_ReportsTheModelTheProviderActuallyServed()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(_ => OkJson(
                    json: "{\"model\":\"router/actually-served\",\"choices\":[{\"message\":{\"content\":\"ok\"}}]}")))
            {
                Timeout = System.TimeSpan.FromSeconds(value: 30)
            };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);

            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new[]
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "x") });

            Assert.AreEqual(expected: "router/actually-served", actual: response.ModelId,
                message: "A proxy or router serves whatever it likes; usage history must name that, not the request.");
        }

        [Test]
        public void ParseSseUpdates_CarryTheServedModelId()
        {
            List<MEAI.ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseSseUpdatesForTests(
                    raw: "data: {\"model\":\"router/actually-served\",\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n")
                .ToList();

            Assert.AreEqual(expected: 1, actual: updates.Count);
            Assert.AreEqual(expected: "router/actually-served", actual: updates[index: 0].ModelId);
        }

        [Test]
        public async Task GetResponseAsync_429_MapsRetryAfterSeconds()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(_ =>
                {
                    HttpResponseMessage r = new(statusCode: (HttpStatusCode)429)
                    {
                        Content = new StringContent(content: "{}", encoding: Encoding.UTF8,
                            mediaType: "application/json")
                    };
                    r.Headers.TryAddWithoutValidation(name: "Retry-After", value: "7");
                    return r;
                })) { Timeout = System.TimeSpan.FromSeconds(value: 30) };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);

            try
            {
                await client.GetResponseAsync(chatMessages: new[]
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "x") });
            }
            catch (LlmClientException ex)
            {
                Assert.AreEqual(expected: 429, actual: ex.HttpStatus);
                Assert.AreEqual(expected: 7, actual: ex.RetryAfterSeconds);
                return;
            }

            Assert.Fail(message: "Expected LlmClientException for HTTP 429.");
        }

        [Test]
        public async Task GetStreamingResponseAsync_Sse_YieldsAggregatedText()
        {
            // WHY: since 7.49.0 a stream without a terminal frame is an interrupted answer and fails.
            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\n"
                + "data: {\"choices\":[{\"delta\":{\"content\":\"b\"}}]}\n\n"
                + "data: [DONE]\n\n";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(_ =>
                    OkEventStream(stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: sse)))))
            {
                Timeout = System.TimeSpan.FromHours(value: 1)
            };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            List<string> parts = new();
            await foreach (MEAI.ChatResponseUpdate u in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "x") }))
                if (!string.IsNullOrEmpty(value: u.Text))
                    parts.Add(item: u.Text);

            Assert.AreEqual(expected: "ab", actual: string.Concat(values: parts));
        }

        [Test]
        public void ParseSseUpdates_FinalUsageChunk_YieldsUsageContent()
        {
            const string sse =
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":7,\"total_tokens\":10}}\n\n";
            List<MEAI.ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 1, actual: updates.Count);
            MEAI.UsageContent usage = updates[index: 0].Contents?.OfType<MEAI.UsageContent>().FirstOrDefault();
            Assert.NotNull(anObject: usage);
            Assert.AreEqual(expected: 3, actual: usage.Details.InputTokenCount);
            Assert.AreEqual(expected: 7, actual: usage.Details.OutputTokenCount);
            Assert.AreEqual(expected: 10, actual: usage.Details.TotalTokenCount);
        }

        [Test]
        public async Task GetResponseAsync_PropagatesNativeResponseContracts()
        {
            const string body =
                "{\"id\":\"chatcmpl-abc\",\"model\":\"router/served\",\"choices\":[" +
                "{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"hi\"}}]," +
                "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":7,\"total_tokens\":17," +
                "\"prompt_tokens_details\":{\"cached_tokens\":4,\"audio_tokens\":1}," +
                "\"completion_tokens_details\":{\"reasoning_tokens\":5,\"audio_tokens\":2}}}";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                    handler: new DelegateHttpHandler(_ => OkJson(json: body)))
                { Timeout = System.TimeSpan.FromSeconds(value: 30) };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            MEAI.ChatResponse r =
                await client.GetResponseAsync(chatMessages: new[]
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") });

            Assert.AreEqual(expected: "chatcmpl-abc", actual: r.ResponseId);
            Assert.AreEqual(expected: "chatcmpl-abc", actual: r.Messages[index: 0].MessageId);
            Assert.AreEqual(expected: "router/served", actual: r.ModelId);
            Assert.AreEqual(expected: MEAI.ChatFinishReason.Stop, actual: r.FinishReason);
            Assert.AreEqual(expected: 10L, actual: r.Usage.InputTokenCount);
            Assert.AreEqual(expected: 7L, actual: r.Usage.OutputTokenCount);
            Assert.AreEqual(expected: 17L, actual: r.Usage.TotalTokenCount);
            // Everything outside the three counters MEAI types keeps its dotted wire path in
            // AdditionalCounts - one carrier for cache, reasoning, audio and vendor extensions alike.
            // The typed CachedInputTokenCount/ReasoningTokenCount properties are deliberately not used:
            // they exist only in Microsoft.Extensions.AI 10.x, above the consumer's 9.10.2 floor.
            Assert.AreEqual(expected: 4L, actual: r.Usage.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"]);
            Assert.AreEqual(expected: 5L,
                actual: r.Usage.AdditionalCounts[key: "completion_tokens_details.reasoning_tokens"]);
            Assert.AreEqual(expected: 1L, actual: r.Usage.AdditionalCounts[key: "prompt_tokens_details.audio_tokens"]);
            Assert.AreEqual(expected: 2L,
                actual: r.Usage.AdditionalCounts[key: "completion_tokens_details.audio_tokens"]);
        }

        [TestCase(arg1: "stop", arg2: "stop")]
        [TestCase(arg1: "length", arg2: "length")]
        [TestCase(arg1: "tool_calls", arg2: "tool_calls")]
        [TestCase(arg1: "content_filter", arg2: "content_filter")]
        public void ParseResponse_FinishReason_MapsToNativeStatics(string wire, string expected)
        {
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(
                json: "{\"choices\":[{\"finish_reason\":\"" + wire + "\",\"message\":{\"content\":\"x\"}}]}");
            Assert.AreEqual(expected: expected, actual: r.FinishReason.Value.Value);
        }

        [Test]
        public void ParseResponse_UnknownFinishReason_PreservedVerbatim()
        {
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(
                json: "{\"choices\":[{\"finish_reason\":\"pause_turn\",\"message\":{\"content\":\"x\"}}]}");
            Assert.AreEqual(expected: "pause_turn", actual: r.FinishReason.Value.Value);
        }

        [Test]
        public void ParseResponse_MissingWireId_SynthesizesSharedResponseAndMessageId()
        {
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(
                json: "{\"choices\":[{\"message\":{\"content\":\"x\"}}]}");
            Assert.IsNotEmpty(aString: r.ResponseId);
            StringAssert.StartsWith(expected: "synth_", actual: r.ResponseId);
            Assert.AreEqual(expected: r.ResponseId, actual: r.Messages[index: 0].MessageId);
        }

        [Test]
        public void GetService_ChatClientMetadata_ReturnsSelfConfiguration()
        {
            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            object svc = client.GetService(serviceType: typeof(MEAI.ChatClientMetadata));
            Assert.IsInstanceOf<MEAI.ChatClientMetadata>(actual: svc);
            MEAI.ChatClientMetadata meta = (MEAI.ChatClientMetadata)svc;
            Assert.AreEqual(expected: "openai", actual: meta.ProviderName);
            Assert.AreEqual(expected: "test-model", actual: meta.DefaultModelId);
            Assert.IsTrue(condition: meta.ProviderUri.ToString().StartsWith(value: "http://127.0.0.1:9"));
        }

        [Test]
        public void GetService_SelfAndUnknownTypes_FollowFallbackContract()
        {
            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            Assert.AreSame(expected: client, actual: client.GetService(serviceType: typeof(MEAI.IChatClient)));
            Assert.AreSame(expected: client, actual: client.GetService(serviceType: typeof(MeaiOpenAiChatClient)));
            Assert.IsNull(anObject: client.GetService(serviceType: typeof(string)));
            Assert.IsNull(anObject: client.GetService(serviceType: typeof(MEAI.ChatClientMetadata),
                serviceKey: new object()));
        }

        [Test]
        public async Task GetStreamingResponseAsync_RequestJson_ContainsStreamOptionsIncludeUsage()
        {
            string capturedJson = null;
            // WHY: the streaming client requires a terminal frame; an SSE body that stops after one delta is
            // now rejected instead of silently ending a completion.
            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n\n" +
                         "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                         "data: [DONE]\n\n";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new DelegateHttpHandler(req =>
                {
                    capturedJson = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return OkEventStream(stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: sse)));
                }))
            {
                Timeout = System.TimeSpan.FromHours(value: 1)
            };

            MeaiOpenAiChatClient client = new(settings: TestHttpSettings.Instance);
            await foreach (MEAI.ChatResponseUpdate _ in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "x") }))
            {
            }

            Assert.NotNull(anObject: capturedJson);
            StringAssert.Contains(expected: "stream_options", actual: capturedJson);
            StringAssert.Contains(expected: "include_usage", actual: capturedJson);
        }

        [Test]
        public void MapHttpStatus_BareRateSubstring_IsNotRateLimited()
        {
            // "generate"/"moderate" contain "rate": these must classify by status, never as RateLimited.
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 500,
                    body: "{\"error\":{\"message\":\"failed to generate a response\"}}", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 400,
                    body: "{\"error\":{\"message\":\"input was flagged as moderate risk\"}}", fallback: ""));
        }

        [Test]
        public void MapHttpStatus_ExplicitRateLimitSignals_AreRateLimited()
        {
            Assert.AreEqual(expected: LlmErrorCode.RateLimited,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 429, body: "", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.RateLimited,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 503,
                    body: "{\"error\":{\"message\":\"Rate limit reached for requests\"}}", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.RateLimited,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 503,
                    body: "{\"error\":{\"code\":\"rate_limit_exceeded\"}}", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.RateLimited,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 503,
                    body: "{\"error\":{\"message\":\"Too many requests, slow down\"}}", fallback: ""));
        }

        [Test]
        public void MapHttpStatus_QuotaAndAuth_KeepTheirClassification()
        {
            Assert.AreEqual(expected: LlmErrorCode.QuotaExceeded,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 402,
                    body: "{\"error\":{\"code\":\"quota_exceeded\"}}", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.AuthExpired,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 401, body: "", fallback: ""));
        }

        /// <summary>
        /// Audit 17 [1]/[3]: the exact HTTP 400 body logged in artifacts/testresults/pmall3.log (LM Studio
        /// re-escaping llama.cpp's refusal) mapped to InvalidRequest, so overflow recovery never ran.
        /// </summary>
        [Test]
        public void MapHttpStatus_LlamaCppContextOverflow_IsContextLengthExceeded()
        {
            const string evidenceBody =
                "{\"error\":\"Engine protocol predict request returned 400: {\\\"error\\\":{\\\"code\\\":400," +
                "\\\"message\\\":\\\"request (61849 tokens) exceeds the available context size (40192 tokens), try increasing it\\\"," +
                "\\\"type\\\":\\\"exceed_context_size_error\\\",\\\"n_prompt_tokens\\\":61849,\\\"n_ctx\\\":40192}}\"}";

            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 400, body: evidenceBody, fallback: ""),
                message: "The logged evidence body must classify as overflow.");
            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 400,
                    body: "{\"error\":{\"type\":\"exceed_context_size_error\"}}", fallback: ""),
                message: "The structured type alone is enough.");
            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 400, body: "",
                    fallback: "request (61849 tokens) exceeds the available context size (40192 tokens)"),
                message: "The human phrase alone is enough.");
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 400,
                    body: "{\"error\":{\"message\":\"unknown parameter: foo\"}}", fallback: ""),
                message: "An unrelated 400 stays InvalidRequest.");
        }

        private sealed class TestHttpSettings : IOpenAiHttpSettings
        {
            public static readonly TestHttpSettings Instance = new();

            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 60;
            public int MaxTokens => 512;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public string ApiBaseUrl => "http://127.0.0.1:9";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "test-model";
            public IRequestHeaderProvider? HeaderProvider => null;
        }

        private sealed class BodySettings : IOpenAiHttpSettings
        {
            public string ExtraBodyJsonValue { get; set; } = "";
            public LlmReasoningMode ReasoningModeValue { get; set; } = LlmReasoningMode.ProviderDefault;
            public int ThinkingBudgetTokensValue { get; set; }

            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 60;
            public int MaxTokens => 512;
            public string ExtraBodyJson => ExtraBodyJsonValue;
            public LlmReasoningMode ReasoningMode => ReasoningModeValue;
            public LlmReasoningDialect ReasoningDialect => LlmReasoningDialect.QwenTemplate;
            public int ThinkingBudgetTokens => ThinkingBudgetTokensValue;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public string ApiBaseUrl => "http://127.0.0.1:9";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "test-model";
            public IRequestHeaderProvider? HeaderProvider => null;
        }

        /// <summary>Settings whose model id and execution mode are set per test.</summary>
        private sealed class ModelSettings : IOpenAiHttpSettings
        {
            public string ModelValue { get; set; } = "";
            public LlmExecutionMode ExecutionModeValue { get; set; } = LlmExecutionMode.ClientOwnedApi;

            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 60;
            public int MaxTokens => 512;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public string ApiBaseUrl => "http://127.0.0.1:9";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => ModelValue;
            public LlmExecutionMode ExecutionMode => ExecutionModeValue;
            public IRequestHeaderProvider? HeaderProvider => null;
        }

        private sealed class DelegateHttpHandler : HttpMessageHandler
        {
            private readonly System.Func<HttpRequestMessage, HttpResponseMessage> _respond;

            public DelegateHttpHandler(System.Func<HttpRequestMessage, HttpResponseMessage> respond)
            {
                _respond = respond;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: _respond(arg: request));
            }
        }

        private static HttpResponseMessage OkJson(string json)
        {
            return new HttpResponseMessage(statusCode: HttpStatusCode.OK)
            {
                Content = new StringContent(content: json, encoding: Encoding.UTF8, mediaType: "application/json")
            };
        }

        private static HttpResponseMessage OkEventStream(Stream stream)
        {
            StreamContent content = new(content: stream);
            content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType: "text/event-stream");
            return new HttpResponseMessage(statusCode: HttpStatusCode.OK) { Content = content };
        }
    }

    /// <summary>
    /// EditMode tests for <see cref="HttpClientOpenAiTransport.OpenSseResponseStreamAsync"/>:
    /// <see cref="OpenAiHttpPostRequest.TransportTimeoutSeconds"/> bounds ONLY the time-to-headers
    /// phase (a backend that accepts TCP but never sends headers used to hang until external
    /// cancellation), never the streaming body, and the error-body read honors the caller token.
    /// </summary>
    public sealed class HttpClientOpenAiTransportSseEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
        }

        [TearDown]
        public void TearDown()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
        }

        private static OpenAiHttpPostRequest SseRequest(int timeoutSeconds)
        {
            return new OpenAiHttpPostRequest
            {
                Url = "http://127.0.0.1:9/v1/chat/completions",
                JsonBody = "{}",
                AcceptEventStream = true,
                TransportTimeoutSeconds = timeoutSeconds
            };
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ResponseWait_WithUnlimitedTotal_BoundsHeadersOrWholeNonStreamingBody(bool streaming)
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new AsyncDelegateHttpHandler(async (_, token) =>
                {
                    if (streaming)
                        await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                    return new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                    {
                        Content = new StreamContent(content: new NeverEndingStream())
                    };
                })) { Timeout = Timeout.InfiniteTimeSpan };
            OpenAiHttpPostRequest request = SseRequest(timeoutSeconds: 0);
            request.ResponseWaitTimeoutSeconds = 1;
            HttpClientOpenAiTransport transport = new();
            using CancellationTokenSource guard = new(delay: System.TimeSpan.FromSeconds(value: 10));
            bool timedOut = false;
            try
            {
                if (streaming)
                {
                    using OpenAiHttpSseOpenResult response =
                        await transport.OpenSseResponseStreamAsync(request: request, cancellationToken: guard.Token);
                }
                else
                {
                    await transport.PostNonStreamingAsync(request: request, cancellationToken: guard.Token);
                }
            }
            catch (System.OperationCanceledException)
            {
                timedOut = true;
                Assert.IsFalse(condition: guard.IsCancellationRequested,
                    message: "The response-wait policy must expire before the test guard.");
            }

            Assert.IsTrue(condition: timedOut,
                message: "An unlimited total ceiling must retain the independent response-wait deadline.");
        }

        [Test]
        public async Task OpenSse_BackendNeverSendsHeaders_CancelsAfterTransportTimeout()
        {
            // Backend accepts the request but never produces response headers.
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new AsyncDelegateHttpHandler(async (_, ct) =>
                {
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                    return null;
                })) { Timeout = Timeout.InfiniteTimeSpan };

            HttpClientOpenAiTransport transport = new();
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using OpenAiHttpSseOpenResult _ = await transport.OpenSseResponseStreamAsync(
                    request: SseRequest(timeoutSeconds: 1), cancellationToken: CancellationToken.None);
            }
            catch (System.OperationCanceledException)
            {
                sw.Stop();
                Assert.Less(arg1: sw.ElapsedMilliseconds, arg2: 10000,
                    message: "Header timeout must fire near TransportTimeoutSeconds, not hang.");
                return;
            }

            Assert.Fail(
                message: "Expected OperationCanceledException when no headers arrive within the transport timeout.");
        }

        [Test]
        public async Task OpenSse_HeaderTimeout_DoesNotBoundStreamingBody()
        {
            // Headers arrive immediately; the body's first bytes arrive AFTER the 1s header timeout.
            const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"late\"}}]}\n\n";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new AsyncDelegateHttpHandler((_, _) =>
                {
                    StreamContent content = new(content: new DelayedFirstReadStream(
                        data: Encoding.UTF8.GetBytes(s: sse), firstReadDelayMs: 1600));
                    content.Headers.ContentType =
                        new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType: "text/event-stream");
                    return Task.FromResult(result: new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                        { Content = content });
                })) { Timeout = Timeout.InfiniteTimeSpan };

            HttpClientOpenAiTransport transport = new();
            using OpenAiHttpSseOpenResult open = await transport.OpenSseResponseStreamAsync(
                request: SseRequest(timeoutSeconds: 1), cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 200, actual: open.StatusCode);
            Assert.NotNull(anObject: open.ResponseStream);
            using StreamReader reader = new(stream: open.ResponseStream, encoding: Encoding.UTF8);
            string body = await reader.ReadToEndAsync();
            Assert.AreEqual(expected: sse, actual: body,
                message: "The streaming body must stay readable after the header timeout has elapsed.");
        }

        [Test]
        public async Task OpenSse_ZeroTransportTimeout_DoesNotAddHeaderTimeout()
        {
            // 0/unset preserves the legacy behavior: only the caller token bounds the open phase.
            const string sse = "data: [DONE]\n\n";
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new AsyncDelegateHttpHandler(async (_, ct) =>
                {
                    await Task.Delay(millisecondsDelay: 300, cancellationToken: ct);
                    StreamContent content = new(content: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: sse)));
                    content.Headers.ContentType =
                        new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType: "text/event-stream");
                    return new HttpResponseMessage(statusCode: HttpStatusCode.OK) { Content = content };
                })) { Timeout = Timeout.InfiniteTimeSpan };

            HttpClientOpenAiTransport transport = new();
            using OpenAiHttpSseOpenResult open = await transport.OpenSseResponseStreamAsync(
                request: SseRequest(timeoutSeconds: 0), cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 200, actual: open.StatusCode);
        }

        [Test]
        public async Task OpenSse_ErrorBodyRead_HonorsCallerCancellation()
        {
            // Error status arrives, but the error body never does: the body read must observe
            // the caller token instead of hanging on an uncancellable ReadAsStringAsync.
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () => new HttpClient(
                handler: new AsyncDelegateHttpHandler((_, _) =>
                {
                    HttpResponseMessage response = new(statusCode: HttpStatusCode.InternalServerError)
                    {
                        Content = new StreamContent(content: new NeverEndingStream())
                    };
                    return Task.FromResult(result: response);
                })) { Timeout = Timeout.InfiniteTimeSpan };

            HttpClientOpenAiTransport transport = new();
            using CancellationTokenSource cts = new(delay: System.TimeSpan.FromMilliseconds(value: 250));
            try
            {
                using OpenAiHttpSseOpenResult _ = await transport.OpenSseResponseStreamAsync(
                    request: SseRequest(timeoutSeconds: 0), cancellationToken: cts.Token);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }

            Assert.Fail(message: "Expected OperationCanceledException while reading a stalled error body.");
        }

        private sealed class AsyncDelegateHttpHandler : HttpMessageHandler
        {
            private readonly System.Func<HttpRequestMessage, CancellationToken,
                Task<HttpResponseMessage>> _respond;

            public AsyncDelegateHttpHandler(
                System.Func<HttpRequestMessage, CancellationToken,
                    Task<HttpResponseMessage>> respond)
            {
                _respond = respond;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                return _respond(arg1: request, arg2: cancellationToken);
            }
        }

        /// <summary>Read-only stream whose FIRST read completes only after a delay (slow SSE body).</summary>
        private sealed class DelayedFirstReadStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _firstReadDelayMs;
            private int _pos;
            private bool _delayed;

            public DelayedFirstReadStream(byte[] data, int firstReadDelayMs)
            {
                _data = data;
                _firstReadDelayMs = firstReadDelayMs;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;

            public override long Position
            {
                get => _pos;
                set => throw new System.NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                if (!_delayed)
                {
                    _delayed = true;
                    await Task.Delay(millisecondsDelay: _firstReadDelayMs, cancellationToken: cancellationToken);
                }

                int n = System.Math.Min(val1: count, val2: _data.Length - _pos);
                System.Array.Copy(sourceArray: _data, sourceIndex: _pos, destinationArray: buffer,
                    destinationIndex: offset, length: n);
                _pos += n;
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return ReadAsync(buffer: buffer, offset: offset, count: count,
                        cancellationToken: CancellationToken.None)
                    .GetAwaiter().GetResult();
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new System.NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new System.NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new System.NotSupportedException();
            }
        }

        /// <summary>Read-only stream that never delivers data; completes only via cancellation.</summary>
        private sealed class NeverEndingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => long.MaxValue;

            public override long Position
            {
                get => 0;
                set => throw new System.NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return ReadAsync(buffer: buffer, offset: offset, count: count,
                        cancellationToken: CancellationToken.None)
                    .GetAwaiter().GetResult();
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new System.NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new System.NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new System.NotSupportedException();
            }
        }
    }
}
#endif
