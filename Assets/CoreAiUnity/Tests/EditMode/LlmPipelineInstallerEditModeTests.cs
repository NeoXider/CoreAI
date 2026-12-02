#if COREAI_LLM
using System;
using System.Reflection;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using VContainer;
using VContainer.Unity;
using Object = UnityEngine.Object;
using System.Threading;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Tests for <see cref="LlmPipelineInstaller"/> verifying that
    /// <see cref="IAgentMemoryStore"/> is correctly propagated through
    /// all LLM client construction paths (HTTP, ServerManaged, Auto).
    /// </summary>
    [TestFixture]
    public sealed class LlmPipelineInstallerEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: three synchronous [Test]s here block on GetAwaiter().GetResult().
        /// Under Unity's SynchronizationContext the awaited continuation is posted back to the thread
        /// that block is holding and the run hangs. Detaching is safe for this fixture specifically
        /// because its tests are synchronous — they touch Unity objects on the calling thread, never
        /// from a continuation that a detached context would move to the pool.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        private sealed class StubMemoryStore : IAgentMemoryStore
        {
            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = default;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return null;
            }
        }

        /// <summary>
        /// BuildHttpClient must propagate memoryStore to OpenAiChatLlmClient
        /// so that the memory tool's AIFunction can be bound in MeaiLlmClient.
        /// Before the fix, BuildHttpClient was called without memoryStore,
        /// causing memory tool calls to be silently stripped as no-ops.
        /// </summary>
        [Test]
        public void BuildHttpClient_PassesMemoryStore_ToOpenAiChatLlmClient()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            // Set minimum required fields for HTTP client creation
            SetField(obj: settings, fieldName: "apiBaseUrl", value: "http://localhost:1234/v1");
            SetField(obj: settings, fieldName: "modelName", value: "test-model");

            StubMemoryStore memoryStore = new();

            ILlmClient client = LlmPipelineInstaller.BuildHttpClient(
                settings: settings, mode: LlmExecutionMode.ClientOwnedApi, memoryStore: memoryStore);

            Assert.IsNotNull(anObject: client, message: "BuildHttpClient should return a client");
            Assert.IsInstanceOf<OpenAiChatLlmClient>(actual: client,
                message: "ClientOwnedApi mode should return OpenAiChatLlmClient");

            // Verify memory store was propagated by checking the inner MeaiLlmClient
            FieldInfo meaiField = typeof(OpenAiChatLlmClient)
                .GetField(name: "_client", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(anObject: meaiField, message: "Should find _client field on OpenAiChatLlmClient");
            object meaiClient = meaiField.GetValue(obj: client);
            Assert.IsNotNull(anObject: meaiClient, message: "MeaiLlmClient should exist");

            FieldInfo storeField = meaiClient.GetType()
                .GetField(name: "_memoryStore", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(anObject: storeField, message: "Should find _memoryStore field on MeaiLlmClient");
            object actualStore = storeField.GetValue(obj: meaiClient);

            Assert.AreSame(expected: memoryStore, actual: actualStore,
                message: "BuildHttpClient must propagate memoryStore to MeaiLlmClient — " +
                         "otherwise memory tool calls are silently stripped in HTTP modes");
        }

        /// <summary>
        /// The secondary (fallback) HTTP client must carry the same memory store as the primary: the role's
        /// system prompt still lists <c>memory</c> after a failover, and an unbound tool is advertised but
        /// stripped without execution. Before the fix BuildSecondaryHttpClient passed <c>null</c>.
        /// </summary>
        [Test]
        public void BuildSecondaryHttpClient_PassesMemoryStore_ToTheFallbackClient()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "http://localhost:1235/v1",
                    secondaryModel: "fallback-model");
                StubMemoryStore memoryStore = new();

                ILlmClient client =
                    LlmPipelineInstaller.BuildSecondaryHttpClient(settings: settings, memoryStore: memoryStore);

                Assert.IsInstanceOf<OpenAiChatLlmClient>(actual: client,
                    message: "the fallback backend is an OpenAI-compatible HTTP client");
                FieldInfo meaiField = typeof(OpenAiChatLlmClient)
                    .GetField(name: "_client", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
                object meaiClient = meaiField.GetValue(obj: client);
                FieldInfo storeField = meaiClient.GetType()
                    .GetField(name: "_memoryStore", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);

                Assert.AreSame(expected: memoryStore, actual: storeField.GetValue(obj: meaiClient),
                    message: "BuildSecondaryHttpClient must propagate memoryStore to the fallback MeaiLlmClient - " +
                             "otherwise memory is advertised in the prompt and stripped after a failover");
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void BuildHttpClient_WithoutMemoryStore_StillCreatesClient()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            SetField(obj: settings, fieldName: "apiBaseUrl", value: "http://localhost:1234/v1");
            SetField(obj: settings, fieldName: "modelName", value: "test-model");

            ILlmClient client = LlmPipelineInstaller.BuildHttpClient(
                settings: settings, mode: LlmExecutionMode.ClientOwnedApi);

            Assert.IsNotNull(anObject: client, message: "Should work without memoryStore (backwards compatible)");

            // memoryStore should be null in the inner client
            FieldInfo meaiField = typeof(OpenAiChatLlmClient)
                .GetField(name: "_client", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            object meaiClient = meaiField?.GetValue(obj: client);
            FieldInfo storeField = meaiClient?.GetType()
                .GetField(name: "_memoryStore", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            object actualStore = storeField?.GetValue(obj: meaiClient);

            Assert.IsNull(anObject: actualStore, message: "memoryStore should be null when not provided");
        }

        [Test]
        public void BuildHttpClient_ClientLimited_StillPassesMemoryStore()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            SetField(obj: settings, fieldName: "apiBaseUrl", value: "http://localhost:1234/v1");
            SetField(obj: settings, fieldName: "modelName", value: "test-model");

            StubMemoryStore memoryStore = new();

            ILlmClient client = LlmPipelineInstaller.BuildHttpClient(
                settings: settings, mode: LlmExecutionMode.ClientLimited, memoryStore: memoryStore);

            Assert.IsNotNull(anObject: client, message: "Should return a client for ClientLimited mode");
            // ClientLimited wraps in decorator — unwrap to verify
            Assert.IsInstanceOf<ClientLimitedLlmClientDecorator>(actual: client,
                message: "ClientLimited should wrap in ClientLimitedLlmClientDecorator");

            FieldInfo innerField = typeof(ClientLimitedLlmClientDecorator)
                .GetField(name: "_inner", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(anObject: innerField, message: "Should find _inner field");
            OpenAiChatLlmClient innerClient = innerField.GetValue(obj: client) as OpenAiChatLlmClient;
            Assert.IsNotNull(anObject: innerClient, message: "Inner client should be OpenAiChatLlmClient");

            FieldInfo meaiField = typeof(OpenAiChatLlmClient)
                .GetField(name: "_client", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            object meaiClient = meaiField?.GetValue(obj: innerClient);
            FieldInfo storeField = meaiClient?.GetType()
                .GetField(name: "_memoryStore", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
            object actualStore = storeField?.GetValue(obj: meaiClient);

            Assert.AreSame(expected: memoryStore, actual: actualStore,
                message: "ClientLimited mode must also propagate memoryStore through the decorator chain");
        }

#if COREAI_HAS_LLMUNITY
        [Test]
        public void WebGlComposition_BuildsWithoutLocalProvider_AndReturnsBrowserLimitation()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            IObjectResolver container = null;
            try
            {
                SetField(obj: settings, fieldName: "executionMode", value: LlmExecutionMode.LocalModel);
                ContainerBuilder builder = new();
                builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
                builder.RegisterCore();
                builder.RegisterInstance<IAgentMemoryStore>(instance: new StubMemoryStore());
                LlmPipelineInstaller.RegisterLlmPipelineForPlatform(
                    builder: builder,
                    settings: settings,
                    routingManifest: null,
                    platform: RuntimePlatform.WebGLPlayer);

                container = builder.Build();

                Assert.IsFalse(condition: container.TryResolve(resolved: out ILlmAgentProvider provider));
                Assert.IsNull(anObject: provider);

                ILlmClient client = container.Resolve<ILlmClient>();
                LlmCompletionResult result = client.CompleteAsync(request: new LlmCompletionRequest())
                    .GetAwaiter()
                    .GetResult();
                Assert.IsFalse(condition: result.Ok);
                Assert.AreEqual(expected: LlmErrorCode.RoutingError, actual: result.ErrorCode);
                Assert.AreEqual(expected: LocalModelPlatformSupport.BrowserUnavailableMessage, actual: result.Error);
            }
            finally
            {
                if (container is IDisposable disposable) disposable.Dispose();

                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void WebGlComposition_HttpModeBuildsHttpClientWithoutLocalProvider()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            IObjectResolver container = null;
            try
            {
                settings.ConfigureClientOwnedApi(baseUrl: "https://example.invalid/v1", key: "test-key",
                    model: "test-model");
                container = BuildPlatformContainer(settings: settings, platform: RuntimePlatform.WebGLPlayer);

                Assert.IsFalse(condition: container.TryResolve(resolved: out ILlmAgentProvider provider));
                Assert.IsNull(anObject: provider);
                Assert.IsInstanceOf<OpenAiChatLlmClient>(
                    actual: container.Resolve<ILlmClientRegistry>().ResolveClientForRole(roleId: "SmartChat"));
            }
            finally
            {
                Dispose(container: container);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void WebGlComposition_OfflineModeCompletesWithoutLocalProvider()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            IObjectResolver container = null;
            try
            {
                settings.ConfigureOffline(useCustomResponse: true, customResponse: "browser-offline",
                    roles: "SmartChat");
                container = BuildPlatformContainer(settings: settings, platform: RuntimePlatform.WebGLPlayer);

                Assert.IsFalse(condition: container.TryResolve(resolved: out ILlmAgentProvider provider));
                Assert.IsNull(anObject: provider);
                LlmCompletionResult result = container.Resolve<ILlmClientRegistry>()
                    .ResolveClientForRole(roleId: "SmartChat")
                    .CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "SmartChat" })
                    .GetAwaiter()
                    .GetResult();
                Assert.IsTrue(condition: result.Ok);
                Assert.AreEqual(expected: "browser-offline", actual: result.Content);
            }
            finally
            {
                Dispose(container: container);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void DesktopComposition_RegistersLocalProvider_AndAutostartCapability()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            IObjectResolver container = null;
            try
            {
                settings.ConfigureLlmUnity(ggufPath: "desktop.gguf");
                container = BuildPlatformContainer(settings: settings, platform: RuntimePlatform.WindowsPlayer);

#if UNITY_WEBGL
                Assert.IsFalse(condition: container.TryResolve(resolved: out ILlmAgentProvider provider));
                Assert.IsNull(anObject: provider);
                Assert.IsFalse(
                    condition: LlmPipelineInstaller.ShouldRegisterLocalModelProvider(
                        platform: RuntimePlatform.WindowsPlayer),
                    message:
                    "A WebGL-compiled assembly must not restore the stripped local provider through a platform override.");
                Assert.IsFalse(
                    condition: CoreAILifetimeScope.ShouldRegisterLlmUnityAutostart(
                        platform: RuntimePlatform.WindowsPlayer),
                    message:
                    "A WebGL-compiled assembly must not restore the stripped native autostart through a platform override.");
#else
                Assert.IsTrue(container.TryResolve(out ILlmAgentProvider provider));
                Assert.IsNotNull(provider);
                Assert.IsTrue(LlmPipelineInstaller.ShouldRegisterLocalModelProvider(RuntimePlatform.WindowsPlayer));
                Assert.IsTrue(CoreAILifetimeScope.ShouldRegisterLlmUnityAutostart(RuntimePlatform.WindowsPlayer));
#endif
                Assert.IsFalse(
                    condition: CoreAILifetimeScope.ShouldRegisterLlmUnityAutostart(
                        platform: RuntimePlatform.WebGLPlayer));
            }
            finally
            {
                Dispose(container: container);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void LiveScopeWithoutLocalProvider_ApplyOfflineReplacesClientAndCompletesRequest()
        {
            CoreAISettingsAsset previousSettings = CoreAISettingsAsset.Instance;
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            GameObject root = new(name: "CoreAI hot-swap scope without local provider");
            root.SetActive(value: false);
            IObjectResolver container = null;
            try
            {
                settings.ConfigureLlmUnity(ggufPath: "browser.gguf");
                CoreAISettingsAsset.SetInstance(settings: settings);
                container = BuildPlatformContainer(settings: settings, platform: RuntimePlatform.WebGLPlayer);
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                SetScopeContainer(scope: scope, container: container);
                Assert.IsFalse(condition: container.TryResolve(resolved: out ILlmAgentProvider provider));
                Assert.IsNull(anObject: provider);

                ILlmClientRegistry registry = container.Resolve<ILlmClientRegistry>();
                ILlmClient before = registry.ResolveClientForRole(roleId: "SmartChat");

                bool live = CoreAiBackend.ApplyOffline(useCustomResponse: true, customResponse: "hot-swapped-offline",
                    roles: "SmartChat");
                ILlmClient after = registry.ResolveClientForRole(roleId: "SmartChat");
                LlmCompletionResult result = after.CompleteAsync(
                        request: new LlmCompletionRequest { AgentRoleId = "SmartChat" })
                    .GetAwaiter()
                    .GetResult();

                Assert.IsTrue(condition: live,
                    message: "The existing scope must hot-swap even without ILlmAgentProvider.");
                Assert.AreNotSame(expected: before, actual: after);
                Assert.IsInstanceOf<OfflineLlmClient>(actual: after);
                Assert.IsTrue(condition: result.Ok);
                Assert.AreEqual(expected: "hot-swapped-offline", actual: result.Content);
            }
            finally
            {
                CoreAISettingsAsset.SetInstance(settings: previousSettings);
                Object.DestroyImmediate(obj: root);
                Dispose(container: container);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void LiveScopeWithoutLocalProvider_ApplyHttpApiReplacesClient()
        {
            CoreAISettingsAsset previousSettings = CoreAISettingsAsset.Instance;
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            GameObject root = new(name: "CoreAI HTTP hot-swap scope without local provider");
            root.SetActive(value: false);
            IObjectResolver container = null;
            try
            {
                settings.ConfigureOffline(useCustomResponse: true, customResponse: "before-http", roles: "SmartChat");
                CoreAISettingsAsset.SetInstance(settings: settings);
                container = BuildPlatformContainer(settings: settings, platform: RuntimePlatform.WebGLPlayer);
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                SetScopeContainer(scope: scope, container: container);

                ILlmClientRegistry registry = container.Resolve<ILlmClientRegistry>();
                ILlmClient before = registry.ResolveClientForRole(roleId: "SmartChat");
                bool live = CoreAiBackend.ApplyHttpApi(
                    baseUrl: "https://example.invalid/v1",
                    apiKey: "test-key",
                    model: "test-model");
                ILlmClient after = registry.ResolveClientForRole(roleId: "SmartChat");

                Assert.IsTrue(condition: live);
                Assert.AreNotSame(expected: before, actual: after);
                Assert.IsInstanceOf<OpenAiChatLlmClient>(actual: after);
            }
            finally
            {
                CoreAISettingsAsset.SetInstance(settings: previousSettings);
                Object.DestroyImmediate(obj: root);
                Dispose(container: container);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [TestCase(arg1: RuntimePlatform.WindowsPlayer, arg2: true)]
        [TestCase(arg1: RuntimePlatform.LinuxPlayer, arg2: true)]
        [TestCase(arg1: RuntimePlatform.OSXPlayer, arg2: true)]
        [TestCase(arg1: RuntimePlatform.Android, arg2: true)]
        [TestCase(arg1: RuntimePlatform.IPhonePlayer, arg2: true)]
        [TestCase(arg1: RuntimePlatform.WebGLPlayer, arg2: false)]
        [TestCase(arg1: RuntimePlatform.WSAPlayerARM, arg2: false)]
        public void LocalModelPlatformSupport_MatchesNativeLibraryTargets(RuntimePlatform platform, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: LocalModelPlatformSupport.IsSupported(platform: platform));
        }
#endif

        [Test]
        public void SecondaryAdapter_UsesIndependentProviderControls()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "http://localhost:1235/v1",
                    secondaryModel: "fallback-model",
                    secondaryKey: "fallback-key");
                settings.SetProviderBodyParameter(key: "top_k", value: new JValue(value: 40));
                settings.ConfigureReasoning(effort: LlmReasoningEffort.High, dialect: LlmReasoningDialect.QwenTemplate);
                settings.ConfigureFallbackReasoning(effort: LlmReasoningEffort.Low,
                    dialect: LlmReasoningDialect.OpenRouter,
                    mode: LlmReasoningMode.Disabled, thinkingBudget: 2048, extraBody: "{\"top_p\":0.5}");
                IOpenAiHttpSettings secondary = new LlmPipelineInstaller.SecondarySettingsAdapter(s: settings);
                Assert.AreEqual(expected: settings.SecondaryExtraBodyJson, actual: secondary.ExtraBodyJson);
                Assert.AreNotEqual(expected: settings.ExtraBodyJson, actual: secondary.ExtraBodyJson);
                Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: secondary.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: secondary.ReasoningDialect);
                Assert.AreEqual(expected: LlmReasoningMode.Disabled, actual: secondary.ReasoningMode);
                Assert.AreEqual(expected: 2048, actual: secondary.ThinkingBudgetTokens);
                Assert.AreEqual(expected: "http://localhost:1235/v1", actual: secondary.ApiBaseUrl);
                Assert.AreEqual(expected: "fallback-key", actual: secondary.ApiKey);
                Assert.AreEqual(expected: "fallback-model", actual: secondary.Model);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        /// <summary>
        /// The mirror case, and deliberately NOT symmetric. Under ServerManagedApi the proxy owns the
        /// request body: it overrides model/temperature/reasoning and caps tokens, so the knobs forwarded
        /// below cannot reach the provider unchecked. Raw <c>extraBodyJson</c> has no such owner — its keys
        /// travel straight through to whichever provider the operator selected today, and a strict
        /// OpenAI-compatible implementation answers 400 to an unknown parameter, from a field that cannot
        /// be changed without shipping a new build.
        /// </summary>
        [Test]
        public void ServerManagedAdapter_WithholdsProviderBodyJson_ButStillForwardsServerOwnedKnobs()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://example.invalid/api/v1/ai", model: "");
                settings.SetProviderBodyParameter(key: "top_k", value: new JValue(value: 40));

                IOpenAiHttpSettings serverManaged =
                    new LlmPipelineInstaller.ServerManagedCoreSettingsAdapter(settings: settings);

                Assert.IsNotEmpty(aString: settings.ExtraBodyJson,
                    message:
                    "guard the guard: the asset must actually carry a provider body for this to mean anything");
                Assert.IsEmpty(aString: serverManaged.ExtraBodyJson,
                    message:
                    "a client build must not inject unvalidated provider fields into the server-managed proxy");
                Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: serverManaged.ExecutionMode);
                Assert.AreEqual(expected: settings.MaxTokens, actual: serverManaged.MaxTokens,
                    message: "the withholding is scoped to the raw body: server-owned knobs still travel");
                Assert.AreEqual(expected: settings.ReasoningMode, actual: serverManaged.ReasoningMode);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        private static IObjectResolver BuildPlatformContainer(
            CoreAISettingsAsset settings,
            RuntimePlatform platform)
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();
            builder.RegisterInstance<IAgentMemoryStore>(instance: new StubMemoryStore());
            LlmPipelineInstaller.RegisterLlmPipelineForPlatform(builder: builder, settings: settings,
                routingManifest: null, platform: platform);
            return builder.Build();
        }

        private static void SetScopeContainer(CoreAILifetimeScope scope, IObjectResolver container)
        {
            PropertyInfo property = typeof(LifetimeScope).GetProperty(
                name: nameof(LifetimeScope.Container),
                bindingAttr: BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: property);
            property.SetValue(obj: scope, value: container);
        }

        private static void Dispose(IObjectResolver container)
        {
            if (container is IDisposable disposable) disposable.Dispose();
        }

        private static void SetField(object obj, string fieldName, object value)
        {
            FieldInfo field = obj.GetType().GetField(name: fieldName,
                bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
            if (field == null)
                // Unity SerializedField naming
                field = obj.GetType().GetField(name: fieldName,
                    bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);

            field?.SetValue(obj: obj, value: value);
        }
    }
}
#endif
