#if COREAI_LLM
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class RuntimeEndpointRequestSettingsEditModeTests
    {
        private CoreAISettingsAsset _settings;
        private JObject _body;
        private string _url;
        private string _authorization;
        private int _status;
        private string _responseBody;
        private ILlmUsageTotalsStore _previousUsage;

        private sealed class MemoryUsageStore : ILlmUsageTotalsStore
        {
            public LlmUsageState Load()
            {
                return new LlmUsageState();
            }

            public void Save(LlmUsageState state)
            {
            }
        }

        [SetUp]
        public void SetUp()
        {
            MeaiOpenAiChatClient.ResetSessionCapabilities();
            _previousUsage = CoreAiApiUsage.Store;
            CoreAiApiUsage.Store = new MemoryUsageStore();
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _status = 200;
            _responseBody = null;
            _settings.ConfigureHttpApi(baseUrl: "https://global.test/v1", key: "", model: "global", temperature: 0.9f,
                maxTokens: 999,
                overrideTemperature: true);
            _settings.ConfigureReasoning(effort: LlmReasoningEffort.Low, dialect: LlmReasoningDialect.AnthropicCompat);
            _settings.SetProviderBodyParameter(key: "global_only", value: true);
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new HttpClient(handler: new CaptureHandler(owner: this));
        }

        [TearDown]
        public void TearDown()
        {
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
            CoreAiApiUsage.Store = _previousUsage;
            Object.DestroyImmediate(obj: _settings);
        }

        private sealed class ReloadStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState State = new();

            public LlmEndpointRegistryState Load()
            {
                return State;
            }

            public void Save(LlmEndpointRegistryState state)
            {
                State = state;
            }
        }

        [TestCase(arg1: false, arg2: 200)]
        [TestCase(arg1: true, arg2: 200)]
        [TestCase(arg1: false, arg2: 401)]
        [TestCase(arg1: false, arg2: 403)]
        public async Task EndpointReload_UsesSavedModelThinkingAndKey_AndOnlyServerRejectsMissingKey(bool remember,
            int status)
        {
            ICoreAiDeviceKeyStore previous = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new MemoryDeviceKeyStore();
            LlmSetupNavigation.Reset();
            try
            {
                ReloadStore store = new();
                LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
                descriptor.BaseUrl = "http://127.0.0.1:1234/v1";
                descriptor.ReasoningDialect = LlmReasoningDialect.Auto;
                descriptor.ReasoningEffort = LlmReasoningEffort.Low;
                LlmEndpointClientFactory factory = new(settings: _settings, logger: GameLoggerUnscopedFallback.Instance,
                    readinessProbe: new ReadyProbe());
                using (LlmClientRegistry initial = new(logger: GameLoggerUnscopedFallback.Instance, settings: _settings,
                           memoryStore: null, persistenceStore: store,
                           endpointClientFactory: factory))
                {
                    // WHY: a persisted credential lives in an origin+revision slot written by the player-save path;
                    // the bare endpoint id is no longer a credential store key.
                    await initial.SavePlayerEndpointAsync(descriptor: descriptor,
                        sessionApiKey: "synthetic-reload-secret", rememberKey: remember, useForChat: false);
                    initial.AssignRoleProfile(rolePattern: "*", profileId: descriptor.EndpointId);
                    if (!remember)
                        Assert.IsTrue(condition: new LlmEndpointRegistryUiController(registry: initial)
                            .ForgetKey(endpointId: descriptor.EndpointId).Ok);
                }

                CoreAiDeviceKeys.ResetSession();
                _settings.ConfigureOffline();
                _status = status;
                _responseBody = status >= 400 ? "{\"error\":{\"message\":\"Invalid API key\"}}" : null;
                using LlmClientRegistry restored = new(logger: GameLoggerUnscopedFallback.Instance, settings: _settings,
                    memoryStore: null, persistenceStore: store,
                    endpointClientFactory: factory);
                RoutingLlmClient chat = new(registry: restored);
                LlmCompletionResult result = await chat.CompleteAsync(request: new LlmCompletionRequest
                    { UserPayload = "hello", AgentRoleId = BuiltInAgentRoleIds.Agent, TraceId = "restored-turn" });
                Assert.AreEqual(expected: remember ? "synthetic-reload-secret" : null, actual: _authorization);
                Assert.AreEqual(expected: descriptor.Model, actual: _body[propertyName: "model"]?.Value<string>());
                Assert.AreEqual(expected: "low", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.AreEqual(expected: status == 200, actual: result.Ok);
                if (status == 200)
                {
                    Assert.IsTrue(condition: string.IsNullOrEmpty(value: result.Error));
                    Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out string unused));
                }
                else
                {
                    string text = LlmErrorPresentation.ToUserMessage(exception: LlmTurnFailure.CreateException(
                        operation: "chat",
                        error: result.Error,
                        errorCode: result.ErrorCode, httpStatus: result.HttpStatus,
                        retryAfterSeconds: result.RetryAfterSeconds, providerErrorBody: result.ProviderErrorBody));
                    StringAssert.Contains(expected: "F2 AI Settings", actual: text);
                    // WHY: the presenter names the next action, not a generic "API key" phrase.
                    StringAssert.Contains(expected: status == 401 ? "paste the key and press Save"
                            : "Check that this key may use this model", actual: text);
                    if (status == 403) StringAssert.DoesNotContain(expected: "paste the key", actual: text);
                    Assert.IsTrue(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out string reason));
                    Assert.IsFalse(condition: LlmSetupNavigation.TryTake(isTyping: false, reason: out reason));
                }
            }
            finally
            {
                CoreAiDeviceKeys.Store = previous;
                LlmSetupNavigation.Reset();
            }
        }

        [Test]
        public async Task SessionKey_EditOtherRequestSettingsAndForget_ChangesActualAuthorization()
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            Assert.IsTrue(condition: ((ILlmApiKeyController)client).SetApiKey(key: "synthetic-request-key"));
            Assert.IsTrue(condition: ((ILlmThinkingController)client).SetThinking(effort: LlmReasoningEffort.Low));
            await CompleteAsync(client: client, request: new LlmCompletionRequest { UserPayload = "hello" },
                streaming: false);
            Assert.AreEqual(expected: "synthetic-request-key", actual: _authorization);
            Assert.IsTrue(condition: ((ILlmApiKeyController)client).SetApiKey(key: ""));
            await CompleteAsync(client: client, request: new LlmCompletionRequest { UserPayload = "next" },
                streaming: false);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: _authorization));
        }

        [TestCase(arg1: false, arg2: LlmReasoningEffort.Default, arg3: "medium")]
        [TestCase(arg1: true, arg2: LlmReasoningEffort.Default, arg3: "medium")]
        [TestCase(arg1: false, arg2: LlmReasoningEffort.None, arg3: "none")]
        [TestCase(arg1: true, arg2: LlmReasoningEffort.None, arg3: "none")]
        [TestCase(arg1: false, arg2: LlmReasoningEffort.Max, arg3: "max")]
        public async Task DefaultAndExplicitEffort_ReachActualFrameworkWire(bool streaming, LlmReasoningEffort effort,
            string wire)
        {
            _settings.ConfigureReasoning(effort: LlmReasoningEffort.Default);
            Assert.AreEqual(expected: LlmReasoningEffort.Medium, actual: _settings.ReasoningEffort);
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.ReasoningEffort = effort;
            descriptor.ThinkingBudgetTokens = 0;
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            LlmCompletionRequest request = new() { UserPayload = "hello" };
            await CompleteAsync(client: client, request: request, streaming: streaming);
            Assert.AreEqual(expected: wire, actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: effort == LlmReasoningEffort.Default ? LlmReasoningEffort.Medium : effort,
                actual: request.EffectiveReasoningEffort);
            Assert.AreEqual(expected: effort, actual: descriptor.ReasoningEffort,
                message: "Resolving a request must not rewrite the saved descriptor.");
        }

        [TestCase(arg1: LlmEndpointKind.HttpOpenAi, arg2: false)]
        [TestCase(arg1: LlmEndpointKind.HttpOpenAi, arg2: true)]
        [TestCase(arg1: LlmEndpointKind.LlmUnity, arg2: false)]
        [TestCase(arg1: LlmEndpointKind.LlmUnity, arg2: true)]
        public async Task RuntimeEndpoint_DescriptorRequestSettingsReachWire(LlmEndpointKind kind, bool streaming)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: kind);
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            LlmCompletionRequest request = new() { UserPayload = "hello" };
            await CompleteAsync(client: client, request: request, streaming: streaming);

            Assert.AreEqual(expected: 0.35f, actual: _body[propertyName: "temperature"]?.Value<float>(),
                message: _body.ToString());
            Assert.AreEqual(expected: "endpoint", actual: _body[propertyName: "endpoint_only"]?.Value<string>());
            Assert.IsNull(anObject: _body[propertyName: "global_only"],
                message: "A runtime endpoint must own its provider body parameters.");
            Assert.AreEqual(expected: 0.35f, actual: request.EffectiveTemperature);
            Assert.AreEqual(expected: 321, actual: request.EffectiveMaxOutputTokens);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: request.EffectiveReasoningEffort);
            if (kind == LlmEndpointKind.HttpOpenAi)
            {
                Assert.AreEqual(expected: "high", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.AreEqual(expected: 321, actual: _body[propertyName: "max_completion_tokens"]?.Value<int>());
                Assert.IsNull(anObject: _body[propertyName: "max_tokens"]);
                Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: request.EffectiveReasoningDialect);
            }
            else
            {
                Assert.AreEqual(expected: true, actual: _body[propertyName: "enable_thinking"]?.Value<bool>());
                Assert.AreEqual(expected: true,
                    actual: _body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
                Assert.AreEqual(expected: 2048, actual: _body[propertyName: "thinking_budget"]?.Value<int>());
                Assert.AreEqual(expected: 321, actual: _body[propertyName: "max_tokens"]?.Value<int>());
                Assert.IsNull(anObject: _body[propertyName: "thinking"],
                    message: "Global Anthropic reasoning must not leak into a local endpoint.");
                Assert.AreEqual(expected: LlmReasoningDialect.QwenTemplate, actual: request.EffectiveReasoningDialect);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task OpenAiTerra_UsesSelectedCloudRouteAndLiveThinking(bool streaming)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.BaseUrl = "https://api.openai.com";
            descriptor.Model = "gpt-6.1-terra";
            descriptor.ReasoningDialect = LlmReasoningDialect.Auto;
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            Assert.IsTrue(condition: client.SupportsNativeToolCalling);
            await CompleteAsync(client: client, request: new LlmCompletionRequest { UserPayload = "hello" },
                streaming: streaming);
            Assert.AreEqual(expected: "https://api.openai.com/v1/chat/completions", actual: _url);
            Assert.AreEqual(expected: "gpt-6.1-terra", actual: _body[propertyName: "model"]?.Value<string>());
            Assert.AreEqual(expected: "high", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.IsNull(anObject: _body[propertyName: "temperature"]);
            Assert.IsNull(anObject: _body[propertyName: "tools"]);
            Assert.IsNull(anObject: _body[propertyName: "tool_choice"]);
            Assert.IsTrue(condition: ((ILlmThinkingController)client).SetThinking(effort: LlmReasoningEffort.Low));
            LlmCompletionRequest next = new() { UserPayload = "next turn" };
            await CompleteAsync(client: client, request: next, streaming: streaming);
            Assert.AreEqual(expected: "low", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: next.EffectiveReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: next.EffectiveReasoningDialect);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RegistryThinking_RuntimeOffHighOffChangesNextRequestWithoutReactivation(bool streaming)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.BaseUrl = "https://api.openai.com";
            descriptor.Model = "gpt-6.1-terra";
            descriptor.ReasoningDialect = LlmReasoningDialect.Auto;
            descriptor.ReasoningEffort = LlmReasoningEffort.None;
            ReloadStore store = new();
            LlmEndpointClientFactory factory = new(settings: _settings, logger: GameLoggerUnscopedFallback.Instance,
                readinessProbe: new ReadyProbe());
            using LlmClientRegistry registry = new(logger: GameLoggerUnscopedFallback.Instance, settings: _settings,
                memoryStore: null, persistenceStore: store,
                endpointClientFactory: factory);
            LlmEndpointSnapshot initial = await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            registry.AssignRoleProfile(rolePattern: "*", profileId: descriptor.EndpointId);
            RoutingLlmClient chat = new(registry: registry);
            foreach (LlmReasoningEffort effort in new[]
                         { LlmReasoningEffort.None, LlmReasoningEffort.High, LlmReasoningEffort.None })
            {
                registry.SetEndpointThinking(endpointId: descriptor.EndpointId, effort: effort);
                LlmCompletionRequest request = new()
                    { UserPayload = "next turn", AgentRoleId = BuiltInAgentRoleIds.SmartChat };
                await CompleteAsync(client: chat, request: request, streaming: streaming);
                // WHY: GPT-6.1 Terra rejects none, so Off is sent and reported as its floor (Low) while the stored
                // endpoint keeps None; the floor itself is pinned by
                // OpenAiReasoningRequest_UsesCompletionBudgetWithoutSamplerOrVendorFields.
                LlmReasoningEffort sent = effort == LlmReasoningEffort.None ? LlmReasoningEffort.Low : effort;
                Assert.AreEqual(expected: sent.ToString().ToLowerInvariant(),
                    actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.AreEqual(expected: sent, actual: request.EffectiveReasoningEffort);
                Assert.AreEqual(expected: effort, actual: store.State.Endpoints[index: 0].ReasoningEffort);
                Assert.AreEqual(expected: initial.Generation, actual: registry.GetEndpoints()[index: 0].Generation);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RegistryApiSurface_RuntimeChatResponsesChatChangesNextRequestWithoutReactivation(
            bool streaming)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.BaseUrl = "https://api.openai.com";
            descriptor.Model = "gpt-6.1-terra";
            descriptor.ReasoningDialect = LlmReasoningDialect.Auto;
            descriptor.ExtraBodyJson = "";
            ReloadStore store = new();
            LlmEndpointClientFactory factory = new(settings: _settings, logger: GameLoggerUnscopedFallback.Instance,
                readinessProbe: new ReadyProbe());
            using LlmClientRegistry registry = new(logger: GameLoggerUnscopedFallback.Instance, settings: _settings,
                memoryStore: null, persistenceStore: store,
                endpointClientFactory: factory);
            LlmEndpointSnapshot initial = await registry.AddOrUpdateEndpointAsync(descriptor: descriptor);
            registry.AssignRoleProfile(rolePattern: "*", profileId: descriptor.EndpointId);
            RoutingLlmClient chat = new(registry: registry);
            foreach (LlmApiSurface surface in new[]
                         { LlmApiSurface.ChatCompletions, LlmApiSurface.Responses, LlmApiSurface.ChatCompletions })
            {
                registry.SetEndpointApiSurface(endpointId: descriptor.EndpointId, surface: surface);
                await CompleteAsync(client: chat, request: new LlmCompletionRequest
                        { UserPayload = "next turn", AgentRoleId = BuiltInAgentRoleIds.SmartChat },
                    streaming: streaming);
                Assert.AreEqual(expected: surface == LlmApiSurface.Responses
                        ? "https://api.openai.com/v1/responses"
                        : "https://api.openai.com/v1/chat/completions",
                    actual: _url);
                Assert.AreEqual(expected: surface, actual: store.State.Endpoints[index: 0].ApiSurface);
                Assert.AreEqual(expected: initial.Generation, actual: registry.GetEndpoints()[index: 0].Generation);
            }
        }

        [TestCase(arg1: "gpt-6.1-terra", arg2: false)]
        [TestCase(arg1: "gpt-6.1-terra", arg2: true)]
        [TestCase(arg1: "gpt-6-sol", arg2: false)]
        [TestCase(arg1: "gpt-6-sol", arg2: true)]
        public async Task OpenAiToolTurn_AutoUsesChatCompletionsForModelsWithoutAResponsesRoute(string model,
            bool streaming)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.BaseUrl = "https://api.openai.com";
            descriptor.Model = model;
            descriptor.ReasoningDialect = LlmReasoningDialect.Auto;
            descriptor.ExtraBodyJson = "";
            Assert.AreEqual(expected: LlmApiSurface.Auto, actual: descriptor.ApiSurface);
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            IReadOnlyList<ILlmTool> tools = new ILlmTool[]
            {
                new DelegateLlmTool(name: "place_block", description: "Places one block.",
                    action: (System.Func<int, string>)(x => "placed " + x))
            };

            // WHY: Auto no longer assumes Responses for tool turns - only GPT-6.2 routes there by default and a
            // confirmed surface can override it. Without a probe confirmation these models take Chat Completions.
            // The tool-reasoning-off rule is gated to the explicit Chat Completions surface, so an Auto tool turn
            // keeps the endpoint's High effort for both models; the explicit surface below is what forces none.
            LlmCompletionRequest auto = new() { UserPayload = "build", Tools = tools };
            await CompleteAsync(client: client, request: auto, streaming: streaming);
            Assert.AreEqual(expected: "https://api.openai.com/v1/chat/completions", actual: _url);
            Assert.AreEqual(expected: "high", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
            Assert.AreEqual(expected: "place_block",
                actual: _body[propertyName: "tools"]?[0]?["function"]?["name"]?.Value<string>());
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: auto.EffectiveReasoningEffort);

            Assert.IsTrue(condition: ((ILlmApiSurfaceController)client).SetApiSurface(
                surface: LlmApiSurface.ChatCompletions));
            LlmCompletionRequest chat = new() { UserPayload = "build", Tools = tools };
            await CompleteAsync(client: client, request: chat, streaming: streaming);
            Assert.AreEqual(expected: "https://api.openai.com/v1/chat/completions", actual: _url);
            if (model == "gpt-6-sol")
            {
                Assert.AreEqual(expected: "none", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.AreEqual(expected: "place_block",
                    actual: _body[propertyName: "tools"]?[0]?["function"]?["name"]?.Value<string>());
                Assert.AreEqual(expected: LlmReasoningEffort.None, actual: chat.EffectiveReasoningEffort);
            }
            else
            {
                Assert.AreEqual(expected: "high", actual: _body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.IsNull(anObject: _body[propertyName: "tools"],
                    message: "Chat Completions cannot carry tools for this model, so the turn stays text chat.");
                Assert.AreEqual(expected: LlmReasoningEffort.High, actual: chat.EffectiveReasoningEffort);
            }
        }

        [Test]
        public void ApiSurface_SurvivesDescriptorCopiesAndReachesTheHttpOptions(
            [Values(LlmApiSurface.Auto, LlmApiSurface.ChatCompletions, LlmApiSurface.Responses)]
            LlmApiSurface surface)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.ApiSurface = surface;
            Assert.AreEqual(expected: surface,
                actual: FileLlmEndpointRegistryStore.CloneDescriptor(source: descriptor).ApiSurface);
            Assert.AreEqual(expected: surface, actual: LlmEndpointClientFactory.BuildHttpOptions(
                descriptor: descriptor, sessionApiKey: "", settings: _settings).ApiSurface);
        }

        [TestCase(arg: 401)]
        [TestCase(arg: 400)]
        public async Task HttpFailure_NonStreamingKeepsTheProviderReasonForChat(int status)
        {
            _status = status;
            _responseBody = "{\"error\":{\"message\":\"Unsupported parameter: temperature\"}}";
            ILlmClient client = await CreateClientAsync(descriptor: Descriptor(kind: LlmEndpointKind.HttpOpenAi));
            LlmCompletionResult result =
                await client.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "hello" });
            Assert.IsFalse(condition: result.Ok);
            System.Exception error = LlmTurnFailure.CreateException(operation: "chat", error: result.Error,
                errorCode: result.ErrorCode,
                httpStatus: result.HttpStatus, retryAfterSeconds: result.RetryAfterSeconds,
                providerErrorBody: result.ProviderErrorBody);
            string text = LlmErrorPresentation.ToUserMessage(exception: error);
            Assert.IsNotEmpty(aString: text);
            if (status == 400) StringAssert.Contains(expected: "Unsupported parameter: temperature", actual: text);
        }

        [TestCase(arg1: "https://api.anthropic.com/v1", arg2: LlmReasoningDialect.Auto)]
        [TestCase(arg1: "http://127.0.0.1:1234/v1", arg2: LlmReasoningDialect.QwenTemplate)]
        [TestCase(arg1: "http://192.168.1.154:8080/v1", arg2: LlmReasoningDialect.LlamaCpp)]
        public async Task Thinking_LiveChangesReuseEachProvidersDialect(string baseUrl, LlmReasoningDialect dialect)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.BaseUrl = baseUrl;
            descriptor.ReasoningDialect = dialect;
            descriptor.ThinkingBudgetTokens = 0;
            descriptor.ExtraBodyJson = "";
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            Assert.IsTrue(condition: ((ILlmThinkingController)client).SetThinking(effort: LlmReasoningEffort.Low));
            await CompleteAsync(client: client, request: new LlmCompletionRequest { UserPayload = "hello" },
                streaming: false);
            if (baseUrl.Contains(value: "anthropic"))
            {
                Assert.AreEqual(expected: "enabled",
                    actual: _body[propertyName: "thinking"]?["type"]?.Value<string>());
                Assert.AreEqual(expected: 1024,
                    actual: _body[propertyName: "thinking"]?["budget_tokens"]?.Value<int>());
            }
            else
            {
                Assert.AreEqual(expected: true,
                    actual: _body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
            }

            Assert.IsTrue(condition: ((ILlmThinkingController)client).SetThinking(effort: LlmReasoningEffort.None));
            await CompleteAsync(client: client, request: new LlmCompletionRequest { UserPayload = "hello" },
                streaming: false);
            if (baseUrl.Contains(value: "anthropic"))
                Assert.AreEqual(expected: "disabled",
                    actual: _body[propertyName: "thinking"]?["type"]?.Value<string>());
            else
                Assert.AreEqual(expected: false,
                    actual: _body[propertyName: "chat_template_kwargs"]?["enable_thinking"]?.Value<bool>());
        }

        [TestCase(arg: 401)]
        [TestCase(arg: 400)]
        public async Task OpenAiHttpFailure_ReachesTheChatStreamAsReadableText(int status)
        {
            _status = status;
            _responseBody = status == 401
                ? "{\"error\":{\"message\":\"Incorrect API key: test-session-secret\"}}"
                : "{\"error\":{\"message\":\"Unsupported parameter: temperature\"}}";
            ILlmClient client = await CreateClientAsync(descriptor: Descriptor(kind: LlmEndpointKind.HttpOpenAi));
            LlmClientException failure = null;
            try
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                                   { UserPayload = "hello" }))
                {
                }
            }
            catch (LlmClientException ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(anObject: failure,
                message: "A rejected stream must propagate its typed failure to the chat presenter.");
            string text = LlmErrorPresentation.StripHttpErrorPrefix(message: failure.Message);
            string bubble = LlmErrorPresentation.ToUserMessage(exception: failure);
            Assert.IsNotEmpty(aString: text);
            Assert.IsNotEmpty(aString: bubble);
            StringAssert.DoesNotContain(expected: "test-session-secret", actual: text);
            if (status == 400)
            {
                // WHY: streamed HTTP errors are published in controlled vocabulary - the raw body could echo the
                // prompt - while the chat bubble still carries the bounded provider reason.
                StringAssert.Contains(expected: "provider rejected the request", actual: text);
                StringAssert.DoesNotContain(expected: "Unsupported parameter: temperature", actual: text);
                StringAssert.Contains(expected: "Unsupported parameter: temperature", actual: bubble);
            }
            Assert.AreEqual(expected: status == 401 ? LlmErrorCode.AuthExpired : LlmErrorCode.InvalidRequest,
                actual: failure.ErrorCode);
        }

        [TestCase(arg1: false, arg2: 999)]
        [TestCase(arg1: true, arg2: 0)]
        public async Task RuntimeEndpoint_NullTemperatureAndZeroCapInheritUnlessExplicit(bool overrideCap,
            int expectedCap)
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.HttpOpenAi);
            descriptor.Temperature = null;
            descriptor.MaxTokens = 0;
            descriptor.OverrideMaxTokens = overrideCap;
            descriptor.ExtraBodyJson = "";
            ILlmClient client = await CreateClientAsync(descriptor: descriptor);
            await CompleteAsync(client: client, request: new LlmCompletionRequest { UserPayload = "hello" },
                streaming: false);
            Assert.AreEqual(expected: 0.9f, actual: _body[propertyName: "temperature"]?.Value<float>());
            if (overrideCap)
            {
                Assert.IsNull(anObject: _body[propertyName: "max_completion_tokens"]);
                Assert.IsNull(anObject: _body[propertyName: "max_tokens"]);
            }
            else
            {
                Assert.AreEqual(expected: expectedCap,
                    actual: _body[propertyName: "max_completion_tokens"]?.Value<int>());
            }
        }

        [Test]
        public void LlmUnityEndpoint_ExplicitDialectSurvivesResolvedHostAddress()
        {
            LlmEndpointDescriptor descriptor = Descriptor(kind: LlmEndpointKind.LlmUnity);
            descriptor.ReasoningDialect = LlmReasoningDialect.OpenRouter;
            OpenAiHttpOptions options = LlmEndpointClientFactory.BuildLlmUnityHttpOptions(
                descriptor: descriptor, sessionApiKey: "key", settings: _settings, port: 13333,
                modelName: "resolved-model");
            Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: options.ReasoningDialect);
            Assert.AreEqual(expected: "http://localhost:13333/v1", actual: options.ApiBaseUrl);
            Assert.AreEqual(expected: "resolved-model", actual: options.Model);
            Assert.AreEqual(expected: "endpoint-model", actual: descriptor.Model);
            Assert.AreEqual(expected: "https://endpoint.test/v1", actual: descriptor.BaseUrl);
        }

        private async Task<ILlmClient> CreateClientAsync(LlmEndpointDescriptor descriptor)
        {
            if (descriptor.Kind == LlmEndpointKind.LlmUnity)
            {
                // WHY: exercise the production local HTTP path without starting a native model host.
                OpenAiHttpOptions options = LlmEndpointClientFactory.BuildLlmUnityHttpOptions(
                    descriptor: descriptor, sessionApiKey: "", settings: _settings, port: 13333,
                    modelName: descriptor.Model);
                return new OpenAiChatLlmClient(settings: options, coreSettings: _settings,
                    logger: GameLoggerUnscopedFallback.Instance, supportsNativeToolCalling: true);
            }

            LlmEndpointClientFactory factory = new(settings: _settings, logger: GameLoggerUnscopedFallback.Instance,
                readinessProbe: new ReadyProbe());
            LlmEndpointClientActivation
                activation = await factory.ActivateAsync(descriptor: descriptor, sessionApiKey: "",
                    cancellationToken: CancellationToken.None);
            return activation.Client;
        }

        private static async Task CompleteAsync(ILlmClient client, LlmCompletionRequest request, bool streaming)
        {
            if (streaming)
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.IsTrue(condition: result.Ok, message: result.Error);
            }
        }

        private static LlmEndpointDescriptor Descriptor(LlmEndpointKind kind)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "endpoint",
                Kind = kind,
                BaseUrl = "https://endpoint.test/v1",
                Model = "endpoint-model",
                Temperature = 0.35f,
                MaxTokens = 321,
                ReasoningEffort = LlmReasoningEffort.High,
                ReasoningDialect = kind == LlmEndpointKind.LlmUnity
                    ? LlmReasoningDialect.Auto
                    : LlmReasoningDialect.OpenAi,
                ThinkingBudgetTokens = 2048,
                ExtraBodyJson = "{\"temperature\":0.8,\"reasoning_effort\":\"low\",\"endpoint_only\":\"endpoint\"}",
                ToolChannel = LlmToolChannel.Native
            };
        }

        private sealed class ReadyProbe : ILlmEndpointReadinessProbe
        {
            public Task<LlmEndpointReadinessResult> ProbeAsync(LlmEndpointReadinessRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmEndpointReadinessResult { IsReady = true, StatusCode = 200 });
            }
        }

        private sealed class CaptureHandler : HttpMessageHandler
        {
            private readonly RuntimeEndpointRequestSettingsEditModeTests _owner;

            public CaptureHandler(RuntimeEndpointRequestSettingsEditModeTests owner)
            {
                _owner = owner;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                _owner._body = JObject.Parse(json: await request.Content.ReadAsStringAsync());
                _owner._url = request.RequestUri.AbsoluteUri;
                _owner._authorization = request.Headers.Authorization?.Parameter;
                bool streaming = _owner._body[propertyName: "stream"]?.Value<bool>() == true;
                bool responses = request.RequestUri.AbsolutePath.EndsWith(value: "/responses");
                string body = responses
                    ? streaming
                        ? "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"m1\",\"delta\":\"ok\"}\n\n" +
                          "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[]}}\n\n"
                        : "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"id\":\"m1\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}]}"
                    : streaming
                        ? "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
                        : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}";
                return new HttpResponseMessage(statusCode: (HttpStatusCode)_owner._status)
                {
                    Content = new StringContent(content: _owner._responseBody ?? body, encoding: Encoding.UTF8,
                        mediaType: streaming ? "text/event-stream" : "application/json")
                };
            }
        }
    }
}
#endif
