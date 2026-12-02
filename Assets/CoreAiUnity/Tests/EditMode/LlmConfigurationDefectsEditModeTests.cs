using System;
using System.Collections.Generic;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;
using VContainer;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
using LLMUnity;
#endif
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    public sealed class LlmConfigurationDefectsEditModeTests
    {
        private CoreAISettingsAsset _settings;
        private readonly List<HubSettingsPage> _pages = new();

        [SetUp]
        public void SetUp()
        {
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (HubSettingsPage page in _pages) page.OnDestroyed();

            _pages.Clear();
            Object.DestroyImmediate(obj: _settings);
        }

        private HubSettingsPage Own(HubSettingsPage page)
        {
            _pages.Add(item: page);
            return page;
        }

#if COREAI_LLM
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void AssetAdapters_ForwardNullableOverridesAndTypedReasoning(bool enabled)
        {
            _settings.ConfigureHttpApi(baseUrl: "https://primary.test/v1", key: "", model: "primary", temperature: 0.3f,
                maxTokens: enabled ? 333 : 0, overrideTemperature: enabled);
            _settings.ConfigureReasoning(effort: LlmReasoningEffort.High, dialect: LlmReasoningDialect.OpenAi);
            IOpenAiHttpSettings secondary = new LlmPipelineInstaller.SecondarySettingsAdapter(s: _settings);
            IOpenAiHttpSettings managed =
                new LlmPipelineInstaller.ServerManagedCoreSettingsAdapter(settings: _settings);
            IOpenAiHttpSettings local =
                new LlmUnityServerHttpSettings(settings: _settings, port: 13333, modelName: "local");
            foreach (IOpenAiHttpSettings adapter in new[] { secondary, managed, local })
            {
                Assert.AreEqual(expected: enabled ? (float?)0.3f : null, actual: adapter.TemperatureOverride);
                Assert.AreEqual(expected: enabled ? (int?)333 : null, actual: adapter.MaxTokensOverride);
            }

            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: managed.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: managed.ReasoningDialect);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: local.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: local.ReasoningDialect);
            _settings.ConfigureReasoning(effort: LlmReasoningEffort.High);
            Assert.AreEqual(expected: LlmReasoningDialect.QwenTemplate, actual: local.ReasoningDialect);
            ILlmClient primary = new OpenAiChatLlmClient(settings: _settings, supportsNativeToolCalling: true);
            LlmCompletionRequest request = new();
            primary.ResolveRequestSettings(request: request);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: request.EffectiveReasoningEffort);
            Assert.AreEqual(expected: enabled ? (float?)0.3f : null, actual: request.EffectiveTemperature);
            Assert.AreEqual(expected: enabled ? (int?)333 : null, actual: request.EffectiveMaxOutputTokens);
        }

        [Test]
        public async Task SecondaryEndpoint_RequestBodyUsesOwnDialectAndProviderFields()
        {
            _settings.ConfigureHttpApi(baseUrl: "https://primary.test/v1", key: "", model: "primary", temperature: 0.3f,
                maxTokens: 333, overrideTemperature: true);
            _settings.ConfigureReasoning(effort: LlmReasoningEffort.High, dialect: LlmReasoningDialect.QwenTemplate);
            _settings.SetProviderBodyParameter(key: "primary_only", value: new JValue(value: true));
            _settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "https://fallback.test/v1",
                secondaryModel: "fallback");
            _settings.ConfigureFallbackReasoning(effort: LlmReasoningEffort.Low, dialect: LlmReasoningDialect.OpenAi,
                extraBody: "{\"fallback_only\":true}");
            BodyCaptureHandler handler = new();
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new HttpClient(handler: handler, disposeHandler: false);
            try
            {
                ILlmClient secondary =
                    LlmPipelineInstaller.BuildSecondaryHttpClient(settings: _settings, memoryStore: null);
                LlmCompletionResult result = await secondary.CompleteAsync(request: new LlmCompletionRequest
                {
                    UserPayload = "hello"
                });
                Assert.IsTrue(condition: result.Ok, message: result.Error);
                JObject body = JObject.Parse(json: handler.Body);
                Assert.AreEqual(expected: "fallback", actual: body[propertyName: "model"]?.Value<string>());
                Assert.AreEqual(expected: "low", actual: body[propertyName: "reasoning_effort"]?.Value<string>());
                Assert.AreEqual(expected: 0.3f, actual: body[propertyName: "temperature"]?.Value<float>());
                Assert.AreEqual(expected: 333, actual: body[propertyName: "max_completion_tokens"]?.Value<int>());
                Assert.IsTrue(condition: body[propertyName: "fallback_only"]?.Value<bool>());
                Assert.IsNull(anObject: body[propertyName: "primary_only"]);
                Assert.IsNull(anObject: body[propertyName: "enable_thinking"]);
                Assert.IsNull(anObject: body[propertyName: "max_tokens"]);
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
                handler.Dispose();
            }
        }

        private sealed class BodyCaptureHandler : HttpMessageHandler
        {
            public string Body { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                Body = await request.Content.ReadAsStringAsync();
                return new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        content:
                        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}")
                };
            }
        }

        [TestCase(arg1: 0f, arg2: 0)]
        [TestCase(arg1: 0.5f, arg2: 1)]
        [TestCase(arg1: 600f, arg2: 600)]
        [TestCase(arg1: 1.5f, arg2: 2)]
        public void BuildHttpOptions_UsesExplicitTotalTimeoutWithoutHiddenCap(float ceiling, int expected)
        {
            _settings.SetOrchestratorTimeoutSeconds(seconds: ceiling);
            OpenAiHttpOptions options = LlmEndpointClientFactory.BuildHttpOptions(descriptor: Descriptor(),
                sessionApiKey: "", settings: _settings);
            Assert.AreEqual(expected: expected, actual: options.RequestTimeoutSeconds);
            Assert.AreEqual(expected: _settings.EffectiveHttpRequestTimeoutSeconds,
                actual: options.RequestTimeoutSeconds);
        }

        [Test]
        public void BuildHttpOptions_PreservesEndpointTimeoutOverrides()
        {
            LlmEndpointDescriptor first = Descriptor();
            first.RequestTimeoutSeconds = 240;
            first.ResponseWaitTimeoutSeconds = 0;
            OpenAiHttpOptions options =
                LlmEndpointClientFactory.BuildHttpOptions(descriptor: first, sessionApiKey: "", settings: _settings);
            Assert.AreEqual(expected: 240, actual: options.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 0, actual: options.ResponseWaitTimeoutSeconds);

            LlmEndpointDescriptor second = Descriptor();
            OpenAiHttpOptions other =
                LlmEndpointClientFactory.BuildHttpOptions(descriptor: second, sessionApiKey: "", settings: _settings);
            Assert.AreEqual(expected: 0, actual: other.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 180, actual: other.ResponseWaitTimeoutSeconds);
        }

        [TestCase(arg: 0f)]
        [TestCase(arg: 73f)]
        public void BuildHttpOptions_InheritsGlobalResponseWaitWithoutEnablingTotalCeiling(float wait)
        {
            OpenAiHttpOptions options = LlmEndpointClientFactory.BuildHttpOptions(
                descriptor: Descriptor(), sessionApiKey: "",
                settings: new CoreAISettingsOptions { LlmResponseWaitTimeoutSeconds = wait });
            Assert.AreEqual(expected: (int)wait, actual: options.ResponseWaitTimeoutSeconds);
            Assert.AreEqual(expected: 0, actual: options.RequestTimeoutSeconds);
        }

        [TestCase(arg1: 0f, arg2: 0)]
        [TestCase(arg1: 0.5f, arg2: 1)]
        [TestCase(arg1: 600f, arg2: 600)]
        public void BuildHttpOptions_PortableSettingsPreserveUnlimitedAndExplicitCeiling(float ceiling, int expected)
        {
            OpenAiHttpOptions options = LlmEndpointClientFactory.BuildHttpOptions(
                descriptor: Descriptor(), sessionApiKey: "",
                settings: new CoreAISettingsOptions { LlmRequestTimeoutSeconds = ceiling });
            Assert.AreEqual(expected: expected, actual: options.RequestTimeoutSeconds);
        }

        [Test]
        public void BuildHttpOptions_HonoursCustomHttpCapWithNoOrLargerCeiling()
        {
            _settings.ConfigureHttpApi(baseUrl: "https://example.test/v1", key: "", model: "test", timeoutSeconds: 73);
            foreach (float ceiling in new[] { 0f, 600f })
            {
                _settings.SetOrchestratorTimeoutSeconds(seconds: ceiling);
                Assert.AreEqual(expected: 73,
                    actual: LlmEndpointClientFactory
                        .BuildHttpOptions(descriptor: Descriptor(), sessionApiKey: "", settings: _settings)
                        .RequestTimeoutSeconds);
            }
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "  ")]
        public void HttpEndpoint_RejectsMissingModelBeforeTransport(string model)
        {
            LlmEndpointDescriptor endpoint = Descriptor();
            endpoint.Model = model;
            ArgumentException error = Assert.Throws<ArgumentException>(() =>
                LlmEndpointClientFactory.BuildHttpOptions(descriptor: endpoint, sessionApiKey: "",
                    settings: _settings));
            StringAssert.Contains(expected: "model", actual: error.Message);
            LlmEndpointClientFactory factory = new(settings: _settings, logger: GameLoggerUnscopedFallback.Instance);
            Assert.ThrowsAsync<ArgumentException>(async () =>
                await factory.ActivateAsync(descriptor: endpoint, sessionApiKey: "",
                    cancellationToken: CancellationToken.None));
            using LlmClientRegistry registry = new(logger: GameLoggerUnscopedFallback.Instance, settings: _settings);
            Assert.Throws<ArgumentException>(() => registry.AddOrUpdateEndpointAsync(descriptor: endpoint));
            StringAssert.Contains(expected: "model", actual: HubSettingsPage.ValidateEndpoint(endpoint: endpoint));
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "  ")]
        public void LlmUnityHttpSettings_RejectsMissingModelInsteadOfInventingOne(string model)
        {
            Assert.Throws<ArgumentException>(() =>
                new LlmUnityServerHttpSettings(settings: _settings, port: 13333, modelName: model));
        }
#endif

        [TestCase(arg1: "ConfigureHttpApi", arg2: LlmExecutionMode.ClientOwnedApi)]
        [TestCase(arg1: "ConfigureClientOwnedApi", arg2: LlmExecutionMode.ClientOwnedApi)]
        [TestCase(arg1: "ConfigureClientLimited", arg2: LlmExecutionMode.ClientLimited)]
        [TestCase(arg1: "ConfigureServerManagedApi", arg2: LlmExecutionMode.ServerManagedApi)]
        public void ConfigureApi_OriginalClrSignaturesForwardExplicitOptions(string methodName,
            LlmExecutionMode expectedMode)
        {
            bool limited = methodName == "ConfigureClientLimited";
            Type[] parameterTypes = limited
                ? new[]
                {
                    typeof(string), typeof(string), typeof(string), typeof(int), typeof(int),
                    typeof(float), typeof(int), typeof(int), typeof(bool)
                }
                : new[]
                {
                    typeof(string), typeof(string), typeof(string), typeof(float), typeof(int),
                    typeof(int), typeof(bool)
                };
            MethodInfo method = typeof(CoreAISettingsAsset).GetMethod(name: methodName, types: parameterTypes);
            Assert.IsNotNull(anObject: method,
                message: "Existing compiled callers require the original CLR signature.");
            foreach (ParameterInfo parameter in method.GetParameters())
                Assert.IsFalse(condition: parameter.IsOptional, message: parameter.Name);
            object[] arguments = limited
                ? new object[] { "https://legacy.test/v1", "key", "model", 5, 2000, 0.8f, 41, 512, true }
                : methodName == "ConfigureServerManagedApi"
                    ? new object[] { "https://legacy.test/v1", "model", "key", 0.8f, 41, 512, true }
                    : new object[] { "https://legacy.test/v1", "key", "model", 0.8f, 41, 512, true };
            _settings.ConfigureReasoning(effort: LlmReasoningEffort.High, dialect: LlmReasoningDialect.OpenAi);
            method.Invoke(obj: _settings, parameters: arguments);
            Assert.AreEqual(expected: expectedMode, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: "model", actual: _settings.ModelName);
            Assert.AreEqual(expected: "key", actual: _settings.ApiKey);
            Assert.AreEqual(expected: 0.8f, actual: _settings.Temperature);
            Assert.AreEqual(expected: 41, actual: _settings.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 512, actual: _settings.MaxTokens);
            Assert.IsTrue(condition: _settings.OverrideTemperature);
            Assert.IsTrue(condition: _settings.OverrideMaxTokens);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: _settings.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: _settings.ReasoningDialect);
            if (limited)
            {
                Assert.AreEqual(expected: 5, actual: _settings.MaxClientLimitedRequestsPerSession);
                Assert.AreEqual(expected: 2000, actual: _settings.MaxClientLimitedPromptChars);
            }
        }

        [TestCase(arg1: "http", arg2: false)]
        [TestCase(arg1: "owned", arg2: false)]
        [TestCase(arg1: "limited", arg2: false)]
        [TestCase(arg1: "managed", arg2: false)]
        [TestCase(arg1: "http", arg2: true)]
        [TestCase(arg1: "owned", arg2: true)]
        [TestCase(arg1: "limited", arg2: true)]
        [TestCase(arg1: "managed", arg2: true)]
        public void ConfigureApi_OmittedOptionsKeepCurrentValues(string method, bool overrides)
        {
            _settings.ConfigureHttpApi(baseUrl: "https://old.test/v1", key: "old", model: "old", temperature: 0.7f,
                timeoutSeconds: 73,
                maxTokens: overrides ? 321 : 0, overrideTemperature: overrides);
            Configure(method: method);
            Assert.AreEqual(expected: 0.7f, actual: _settings.Temperature);
            Assert.AreEqual(expected: 73, actual: _settings.RequestTimeoutSeconds);
            Assert.AreEqual(expected: overrides, actual: _settings.OverrideTemperature);
            Assert.AreEqual(expected: overrides, actual: _settings.OverrideMaxTokens);
            Assert.AreEqual(expected: overrides ? 321 : 0, actual: _settings.MaxTokens);
            Assert.AreEqual(expected: "new", actual: _settings.ModelName);
        }

        [TestCase(arg: "http")]
        [TestCase(arg: "owned")]
        [TestCase(arg: "limited")]
        [TestCase(arg: "managed")]
        public void ConfigureApi_ExplicitOptionsStillApply(string method)
        {
            Configure(method: method, temperature: 0.8f, timeout: 41, maxTokens: 512, overrideTemperature: true);
            Assert.AreEqual(expected: 0.8f, actual: _settings.Temperature);
            Assert.AreEqual(expected: 41, actual: _settings.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 512, actual: _settings.MaxTokens);
            Assert.IsTrue(condition: _settings.OverrideTemperature);
            Configure(method: method, maxTokens: 0, overrideTemperature: false);
            Assert.IsFalse(condition: _settings.OverrideTemperature);
            Assert.AreEqual(expected: 0, actual: _settings.MaxTokens);
            Assert.AreEqual(expected: 0.8f, actual: _settings.Temperature);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void ApplyServerManagedApi_PreservesTemperatureOverride(bool enabled)
        {
            CoreAISettingsAsset previous = CoreAISettingsAsset.Instance;
            CoreAISettingsAsset.SetInstance(settings: _settings);
            try
            {
                _settings.ConfigureHttpApi(baseUrl: "https://old.test/v1", key: "", model: "old", temperature: 0.6f,
                    timeoutSeconds: 73, maxTokens: 512, overrideTemperature: enabled);
                CoreAiBackend.ApplyServerManagedApi(backendBaseUrl: "https://proxy.test/v1", model: "new");
                Assert.AreEqual(expected: enabled, actual: _settings.OverrideTemperature);
                Assert.AreEqual(expected: 0.6f, actual: _settings.Temperature);
                Assert.AreEqual(expected: 512, actual: _settings.MaxTokens);
            }
            finally
            {
                CoreAISettingsAsset.SetInstance(settings: previous);
            }
        }

        [TestCase(arg: 1)]
        [TestCase(arg: 2)]
        [TestCase(arg: 7)]
        public void Pipeline_UsesConfiguredOrchestrationConcurrency(int concurrency)
        {
            SetField(target: _settings, name: "maxConcurrentOrchestrations", value: concurrency);
            ContainerBuilder builder = new();
            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: _settings);
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();
            builder.RegisterInstance<IAgentMemoryStore>(instance: new NullAgentMemoryStore());
            LlmPipelineInstaller.RegisterLlmPipelineForPlatform(builder: builder, settings: _settings,
                routingManifest: null, platform: RuntimePlatform.WebGLPlayer);
            using IObjectResolver container = builder.Build();
            Assert.AreEqual(expected: concurrency,
                actual: container.Resolve<AiOrchestrationQueueOptions>().MaxConcurrent);
        }

#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
        [TestCase(1)]
        [TestCase(3)]
        public void LlmUnityHost_UsesConfiguredChatConcurrency(int concurrency)
        {
            SetField(_settings, "llmUnityMaxConcurrentChats", concurrency);
            GameObject host = new("Inactive concurrency test host");
            host.SetActive(false);
            try
            {
                LLM llm = host.AddComponent<LLM>();
                LLMAgent agent = host.AddComponent<LLMAgent>();
                SetField(llm, "_model", "test.gguf");
                LlmUnityHostConfigurator.ApplyFromSettings(llm, agent, _settings, GameLoggerUnscopedFallback.Instance);
                Assert.AreEqual(concurrency, llm.parallelPrompts);
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }
#endif

        [Test]
        public void HubEdit_AllPublicSettableDescriptorPropertiesSurvive()
        {
            LlmEndpointDescriptor original = PopulatedDescriptor();
            RoutingController controller = new(descriptor: original);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, name: "LoadEndpointById", original.EndpointId);
            LlmEndpointDescriptor edited = (LlmEndpointDescriptor)Invoke(target: page, name: "ReadEndpointEditor");
            Assert.AreNotSame(expected: original, actual: edited);
            AssertPropertiesEqual(expected: ExpectedAfterHubEdit(source: original), actual: edited);
        }

        [Test]
        public void RegistryCloneAndFingerprint_CoverEveryPublicSettableDescriptorProperty()
        {
            LlmEndpointDescriptor populated = PopulatedDescriptor();
            AssertPropertiesEqual(expected: populated,
                actual: FileLlmEndpointRegistryStore.CloneDescriptor(source: populated));
            foreach (PropertyInfo property in DescriptorProperties())
            {
                LlmEndpointDescriptor original = new();
                LlmEndpointDescriptor changed = new();
                property.SetValue(obj: changed, value: property.GetValue(obj: populated));
                if (Equals(objA: property.GetValue(obj: original), objB: property.GetValue(obj: changed)))
                    Assert.Fail(message: "The reflection fixture must change property " + property.Name);

                // WHY: PassedConnectionTest is [JsonIgnore] in-memory evidence, not wire configuration. It must
                // round-trip through the editor clone but stay out of the fingerprint so a saved proof can still be
                // matched against the committed request on Save. SupportsVision is [JsonIgnore] too, but its setter
                // writes VisionOverride, which IS serialized; comparing the raw descriptors would measure that side
                // effect instead of the ignored accessor. Null the override on both fingerprint copies so this
                // branch tests only the ignored property. The value-change check above still uses the real
                // nullable-bool fixture values, and every serialized property still changes the fingerprint.
                if (Attribute.IsDefined(element: property, attributeType: typeof(JsonIgnoreAttribute)))
                {
                    LlmEndpointDescriptor fingerprintOriginal =
                        FileLlmEndpointRegistryStore.CloneDescriptor(source: original);
                    LlmEndpointDescriptor fingerprintChanged =
                        FileLlmEndpointRegistryStore.CloneDescriptor(source: changed);
                    fingerprintOriginal.VisionOverride = null;
                    fingerprintChanged.VisionOverride = null;
                    Assert.AreEqual(expected: Fingerprint(descriptor: fingerprintOriginal),
                        actual: Fingerprint(descriptor: fingerprintChanged), message: property.Name);
                    continue;
                }

                Assert.AreNotEqual(expected: Fingerprint(descriptor: original),
                    actual: Fingerprint(descriptor: changed), message: property.Name);
            }
        }

        [Test]
        public void HubEdit_PreservesExplicitNullHiddenProperties()
        {
            LlmEndpointDescriptor original = PopulatedDescriptor();
            original.ExtraBodyJson = null;
            typeof(LlmEndpointDescriptor).GetProperty(name: "Temperature")?.SetValue(obj: original, value: null);
            HubSettingsPage page =
                Own(page: new HubSettingsPage(settings: _settings,
                    routingController: new RoutingController(descriptor: original)));
            page.CreatePageContent();
            Invoke(target: page, name: "LoadEndpointById", original.EndpointId);
            LlmEndpointDescriptor edited = (LlmEndpointDescriptor)Invoke(target: page, name: "ReadEndpointEditor");
            AssertPropertiesEqual(expected: ExpectedAfterHubEdit(source: original), actual: edited);
        }

        [Test]
        public async Task HubRename_RoundTripsHiddenBehaviourThroughRegistry()
        {
            LlmEndpointDescriptor original = PopulatedDescriptor();
            original.Kind = LlmEndpointKind.Offline;
            original.Active = false;
            original.KeepWarm = false;
            using LlmClientRegistry registry = new(logger: GameLoggerUnscopedFallback.Instance, settings: _settings);
            await registry.AddOrUpdateEndpointAsync(descriptor: original);
            RoutingController controller = new(descriptor: registry.GetEndpoints()[index: 0].Descriptor);
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings, routingController: controller));
            page.CreatePageContent();
            Invoke(target: page, name: "LoadEndpointById", original.EndpointId);
            ((TextField)GetField(target: page, name: "_endpointName")).SetValueWithoutNotify(newValue: "Renamed");
            LlmEndpointDescriptor edited = (LlmEndpointDescriptor)Invoke(target: page, name: "ReadEndpointEditor");
            LlmEndpointSnapshot saved = await registry.AddOrUpdateEndpointAsync(descriptor: edited);
            Assert.AreEqual(expected: "Renamed", actual: saved.Descriptor.DisplayName);
            Assert.AreEqual(expected: "DisplayName", actual: original.DisplayName,
                message: "Editing must not mutate the original descriptor.");
            original.DisplayName = "Renamed";
            AssertPropertiesEqual(expected: ExpectedAfterHubEdit(source: original), actual: saved.Descriptor);
        }

        private void Configure(string method, float? temperature = null, int? timeout = null,
            int? maxTokens = null, bool? overrideTemperature = null)
        {
            switch (method)
            {
                case "http":
                    _settings.ConfigureHttpApi(baseUrl: "https://new.test/v1", key: "key", model: "new",
                        temperature: temperature, timeoutSeconds: timeout,
                        maxTokens: maxTokens, overrideTemperature: overrideTemperature);
                    break;
                case "owned":
                    _settings.ConfigureClientOwnedApi(baseUrl: "https://new.test/v1", key: "key", model: "new",
                        temperature: temperature, timeoutSeconds: timeout,
                        maxTokens: maxTokens, overrideTemperature: overrideTemperature);
                    break;
                case "limited":
                    _settings.ConfigureClientLimited(baseUrl: "https://new.test/v1", key: "key", model: "new",
                        maxRequestsPerSession: 3, maxPromptChars: 1000, temperature: temperature,
                        timeoutSeconds: timeout, maxTokens: maxTokens, overrideTemperature: overrideTemperature);
                    break;
                case "managed":
                    _settings.ConfigureServerManagedApi(backendBaseUrl: "https://new.test/v1", model: "new",
                        backendAuthToken: "key", temperature: temperature, timeoutSeconds: timeout,
                        maxTokens: maxTokens, overrideTemperature: overrideTemperature);
                    break;
                default:
                    Assert.Fail(message: method);
                    break;
            }
        }

        private static LlmEndpointDescriptor Descriptor()
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "test", DisplayName = "Test", BaseUrl = "https://example.test/v1", Model = "test"
            };
        }

        private static IEnumerable<PropertyInfo> DescriptorProperties()
        {
            foreach (PropertyInfo property in typeof(LlmEndpointDescriptor).GetProperties(
                         bindingAttr: BindingFlags.Public |
                                      BindingFlags.Instance))
                if (property.SetMethod?.IsPublic == true)
                    yield return property;
        }

        private static LlmEndpointDescriptor PopulatedDescriptor()
        {
            LlmEndpointDescriptor descriptor = new();
            foreach (PropertyInfo property in DescriptorProperties())
            {
                Type type = property.PropertyType;
                object value = type == typeof(string) ? property.Name
                    : type == typeof(int) ? (object)4096
                    : type == typeof(int?) ? (object)75
                    : type == typeof(bool) ? !(bool)property.GetValue(obj: descriptor)
                    : type == typeof(bool?) ? (object)!(bool)(property.GetValue(obj: descriptor) ?? false)
                    : type == typeof(float?) ? 0.7f
                    : type == typeof(double?) ? 1.25d
                    // WHY: the unsaved Test-connection proof is a public settable property too. It has no public
                    // constructor, but CoreAI.Core grants this assembly internals access, so build a real proof.
                    : type == typeof(LlmConnectionVerification) ? (object)new LlmConnectionVerification(
                        address: "https://fixture.test/v1", model: "fixture-model", key: "fixture-key",
                        surface: LlmApiSurface.Responses)
                    : type.IsEnum ? Enum.GetValues(enumType: type).GetValue(index: 1)
                    : throw new InvalidOperationException(
                        message: "Add a reflection fixture value for " + property.Name);
                property.SetValue(obj: descriptor, value: value);
            }

            descriptor.Model = "http-model-alias";
            descriptor.LocalModelPath = "local-model.gguf";
            // WHY: Kind/BaseUrl/Model/LocalModelPath setters clear VisionOverride (and LocalModelPath also clears
            // VisionLocalModelFingerprint). Set the vision fields last so the fixture exercises non-default values.
            descriptor.VisionOverride = true;
            descriptor.VisionEvidenceIdentity = "vision-evidence-fixture";
            descriptor.VisionMetadata = true;
            descriptor.VisionProbeResult = true;
            descriptor.VisionLocalModelFingerprint = "vision-fingerprint-fixture";
            return descriptor;
        }

        // WHY: an explicit ReasoningEffort supersedes the legacy ReasoningMode. HubSettingsPage resets the
        // legacy mode to ProviderDefault whenever an effort is selected, so a descriptor read back from the
        // editor legitimately differs from the source in that one property. Clone and registry round-trips
        // still preserve it, so only Hub-edit expectations are adapted here.
        private static LlmEndpointDescriptor ExpectedAfterHubEdit(LlmEndpointDescriptor source)
        {
            LlmEndpointDescriptor expected = FileLlmEndpointRegistryStore.CloneDescriptor(source: source);
            if (expected.ReasoningEffort != LlmReasoningEffort.Default)
                expected.ReasoningMode = LlmReasoningMode.ProviderDefault;
            return expected;
        }

        private static void AssertPropertiesEqual(LlmEndpointDescriptor expected, LlmEndpointDescriptor actual)
        {
            foreach (PropertyInfo property in DescriptorProperties())
                Assert.AreEqual(expected: property.GetValue(obj: expected), actual: property.GetValue(obj: actual),
                    message: property.Name);
        }

        private static string Fingerprint(LlmEndpointDescriptor descriptor)
        {
            MethodInfo method = typeof(LlmClientRegistry).GetMethod(name: "DescriptorFingerprint",
                bindingAttr: BindingFlags.NonPublic | BindingFlags.Static);
            return (string)method.Invoke(obj: null, parameters: new object[] { descriptor });
        }

        private static object Invoke(object target, string name, params object[] arguments)
        {
            return target.GetType().GetMethod(name: name, bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(obj: target, parameters: arguments);
        }

        private static object GetField(object target, string name)
        {
            return target.GetType().GetField(name: name, bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(obj: target);
        }

        private static void SetField(object target, string name, object value)
        {
            target.GetType().GetField(name: name, bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(obj: target, value: value);
        }

        private sealed class RoutingController : ICoreAiRoutingUiController
        {
            private readonly LlmEndpointDescriptor _descriptor;

            public event Action Changed
            {
                add { }
                remove { }
            }

            public RoutingController(LlmEndpointDescriptor descriptor)
            {
                _descriptor = descriptor;
            }

            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
            {
                return new[] { new LlmEndpointSnapshot { Descriptor = _descriptor } };
            }

            public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
            {
                return Array.Empty<LlmRuntimeProfile>();
            }

            public string GetProfileForRole(string roleId)
            {
                return "";
            }

            public CoreAiRoutingUiResult AssignProfileToRole(string roleId, string profileId)
            {
                return new CoreAiRoutingUiResult(ok: true);
            }

            public Task<CoreAiRoutingUiResult> SaveEndpointAsync(LlmEndpointDescriptor endpoint, string sessionApiKey,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }

            public Task<CoreAiRoutingUiResult> RemoveEndpointAsync(string endpointId,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new CoreAiRoutingUiResult(ok: true));
            }
        }
    }
}
