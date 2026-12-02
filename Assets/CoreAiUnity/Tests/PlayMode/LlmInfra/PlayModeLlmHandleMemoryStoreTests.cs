using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Offline guard for <see cref="LlmClientTestHelpers.WrapWithMemoryStore"/>. Every live suite relies on it
    /// to bind the built-in <c>memory</c> tool; a silent fall-through leaves the tool listed in the system
    /// prompt but stripped at execution ("'memory' tool requested ... but IAgentMemoryStore is null").
    /// </summary>
    public sealed class PlayModeLlmHandleMemoryStoreTests
    {
        [Test]
        public void WrapWithMemoryStore_UsesTheHandleRebuildPath()
        {
            SentinelLlmClient original = new();
            SentinelLlmClient rebuilt = new();
            InMemoryStore store = new();
            IAgentMemoryStore seen = null;
            PlayModeProductionLikeLlmHandle handle = new(
                client: original,
                resolvedBackend: PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp,
                rebuildWithMemoryStore: memoryStore =>
                {
                    seen = memoryStore;
                    return rebuilt;
                });

            ILlmClient wrapped = handle.WrapWithMemoryStore(memoryStore: store);

            Assert.AreSame(expected: rebuilt, actual: wrapped);
            Assert.AreSame(expected: store, actual: seen);
        }

        [Test]
        public void WrapWithMemoryStore_LiveBackendWithoutRebuildPath_Throws()
        {
            PlayModeProductionLikeLlmHandle handle = new(
                client: new SentinelLlmClient(),
                resolvedBackend: PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp);

            Assert.Throws<InvalidOperationException>(() =>
                handle.WrapWithMemoryStore(memoryStore: new InMemoryStore()));
        }

        [Test]
        public void WrapWithMemoryStore_OfflineStub_IsReturnedUnchanged()
        {
            SentinelLlmClient stub = new();
            PlayModeProductionLikeLlmHandle handle = new(client: stub,
                resolvedBackend: PlayModeProductionLikeLlmBackend.Offline);

            Assert.AreSame(expected: stub, actual: handle.WrapWithMemoryStore(memoryStore: new InMemoryStore()));
        }

        [Test]
        public void HttpHandle_WrapWithMemoryStore_BindsMemory()
        {
#if !COREAI_LLM
            Assert.Ignore("COREAI_LLM is not set: HTTP LLM clients are excluded from the build.");
#else
            PlayModeOpenAiTestConfig.ResolvedConfig config = new(
                baseUrl: "http://offline.invalid/v1", apiKey: "", model: "offline-model", streaming: false,
                nativeTools: true,
                extraBodyJson: "");
            PlayModeProductionLikeLlmHandle handle =
                PlayModeProductionLikeLlmFactory.CreateOpenAiHandle(config: config, temperature: 0.1f,
                    timeoutSeconds: 5);
            try
            {
                MeaiLlmClient bare = (MeaiLlmClient)handle.Client;
                MeaiLlmClient wrapped = (MeaiLlmClient)handle.WrapWithMemoryStore(memoryStore: new InMemoryStore());
                List<ILlmTool> memoryOnly = new() { new MemoryLlmTool() };

                Assert.AreEqual(expected: 0,
                    actual: bare.BuildAIFunctions(tools: memoryOnly, roleId: BuiltInAgentRoleIds.Agent).Count,
                    message: "the raw factory client carries no store, so memory cannot bind there");
                Assert.AreEqual(expected: 1,
                    actual: wrapped.BuildAIFunctions(tools: memoryOnly, roleId: BuiltInAgentRoleIds.Agent).Count,
                    message: "the wrapped client must bind the memory tool");
                Assert.IsTrue(condition: wrapped.SupportsNativeToolCalling);
            }
            finally
            {
                handle.Dispose();
            }
#endif
        }

        [Test]
        public void HttpHandle_WrapWithMemoryStore_PreservesTextChannelAndBindsMemory()
        {
#if !COREAI_LLM
            Assert.Ignore("COREAI_LLM is not set: HTTP LLM clients are excluded from the build.");
#else
            PlayModeOpenAiTestConfig.ResolvedConfig config = new(
                baseUrl: "http://offline.invalid/v1", apiKey: "", model: "offline-model", streaming: false,
                nativeTools: false,
                extraBodyJson: "");
            PlayModeProductionLikeLlmHandle handle =
                PlayModeProductionLikeLlmFactory.CreateOpenAiHandle(config: config, temperature: 0.1f,
                    timeoutSeconds: 5);
            try
            {
                MeaiLlmClient wrapped = (MeaiLlmClient)handle.WrapWithMemoryStore(memoryStore: new InMemoryStore());

                Assert.IsFalse(condition: handle.Client.SupportsNativeToolCalling);
                Assert.IsFalse(condition: wrapped.SupportsNativeToolCalling);
                List<ILlmTool> memoryOnly = new() { new MemoryLlmTool() };
                Assert.AreEqual(expected: 1,
                    actual: wrapped.BuildAIFunctions(tools: memoryOnly, roleId: BuiltInAgentRoleIds.Agent).Count,
                    message: "Text channel clients must bind memory after rebuilding with its store.");
                Assert.AreNotSame(expected: handle.Client, actual: wrapped);
            }
            finally
            {
                handle.Dispose();
            }
#endif
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void BenchmarkHttpHandle_UnlimitedTotalBudgetKeepsDefaultResponseWaitAndNoTemperature(bool target)
        {
#if !COREAI_LLM
            Assert.Ignore("COREAI_LLM is not set: HTTP LLM clients are excluded from the build.");
#else
            PlayModeOpenAiTestConfig.ResolvedConfig config = new(
                baseUrl: "http://offline.invalid/v1", apiKey: "", model: "offline-model", streaming: true,
                nativeTools: true,
                extraBodyJson: "");
            PlayModeProductionLikeLlmHandle handle;
            if (target)
                Assert.IsTrue(condition: PlayModeProductionLikeLlmFactory.TryCreateForEndpoint(baseUrl: config.BaseUrl,
                    model: config.Model,
                    apiKey: "", temperature: null, timeoutSeconds: 0, handle: out handle,
                    ignoreReason: out string reason), message: reason);
            else
                handle = PlayModeProductionLikeLlmFactory.CreateOpenAiHandle(config: config, temperature: null,
                    timeoutSeconds: 0);
            try
            {
                Assert.AreEqual(expected: 0, actual: handle._openAiSettings.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 0, actual: handle._coreAiSettings.LlmRequestTimeoutSeconds);
                Assert.AreEqual(expected: 180, actual: handle._coreAiSettings.LlmResponseWaitTimeoutSeconds);
                Assert.AreEqual(expected: 180, actual: handle._openAiSettings.ResponseWaitTimeoutSeconds,
                    message: "The HTTP settings must pin the response wait without consulting global settings.");
                AssertClientBudgets(client: handle.Client, totalSeconds: 0);
                Assert.IsFalse(condition: handle._openAiSettings.OverrideTemperature);
                MeaiLlmClient rebuilt = (MeaiLlmClient)handle.WrapWithMemoryStore(memoryStore: new InMemoryStore());
                Assert.IsNotNull(anObject: rebuilt);
                Assert.AreEqual(expected: 0, actual: handle._openAiSettings.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 0, actual: handle._coreAiSettings.LlmRequestTimeoutSeconds);
            }
            finally
            {
                handle.Dispose();
            }
#endif
        }

        [TestCase(arg1: PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp, arg2: 0)]
        [TestCase(arg1: PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp, arg2: 5)]
        [TestCase(arg1: PlayModeProductionLikeLlmBackend.LlmUnity, arg2: 0)]
        [TestCase(arg1: PlayModeProductionLikeLlmBackend.LlmUnity, arg2: 5)]
        public void AssetBackends_OverrideBudgetsWithoutMutatingSharedAsset(
            PlayModeProductionLikeLlmBackend backend, int totalSeconds)
        {
#if !COREAI_LLM
            Assert.Ignore("COREAI_LLM is not set: HTTP LLM clients are excluded from the build.");
#else
            CoreAISettingsAsset shared = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            shared.ConfigureHttpApi(baseUrl: "http://offline.invalid/v1", key: "", model: "model", temperature: 0.7f,
                timeoutSeconds: 120,
                overrideTemperature: true);
            CoreAISettingsOptions options = shared.ToOptions();
            options.LlmRequestTimeoutSeconds = 120;
            options.LlmResponseWaitTimeoutSeconds = 0;
            shared.ApplyOptions(options: options);
            PlayModeProductionLikeLlmHandle handle = null;
            try
            {
                handle = PlayModeProductionLikeLlmFactory.CreateAssetHttpHandle(settings: shared, temperature: null,
                    timeoutSeconds: totalSeconds, backend: backend);
                Assert.AreNotSame(expected: shared, actual: handle._coreAiSettings);
                Assert.AreEqual(expected: totalSeconds, actual: handle._coreAiSettings.LlmRequestTimeoutSeconds);
                Assert.AreEqual(expected: totalSeconds,
                    actual: handle._coreAiSettings.EffectiveHttpRequestTimeoutSeconds);
                Assert.AreEqual(expected: 180, actual: handle._coreAiSettings.LlmResponseWaitTimeoutSeconds);
                Assert.IsFalse(condition: handle._coreAiSettings.OverrideTemperature);
                AssertClientBudgets(client: handle.Client, totalSeconds: totalSeconds);
                AssertClientBudgets(client: handle.WrapWithMemoryStore(memoryStore: new InMemoryStore()),
                    totalSeconds: totalSeconds);
                Assert.AreEqual(expected: 120, actual: shared.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 120, actual: shared.LlmRequestTimeoutSeconds);
                Assert.AreEqual(expected: 0, actual: shared.LlmResponseWaitTimeoutSeconds);
                Assert.IsTrue(condition: shared.OverrideTemperature);
            }
            finally
            {
                handle?.Dispose();
                UnityEngine.Object.DestroyImmediate(obj: shared);
            }
#endif
        }

#if COREAI_LLM
        private static void AssertClientBudgets(ILlmClient client, int totalSeconds)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            MeaiLlmClient meai = client as MeaiLlmClient ??
                                 (MeaiLlmClient)typeof(OpenAiChatLlmClient)
                                     .GetField(name: "_client", bindingAttr: fields)
                                     .GetValue(obj: client);
            Microsoft.Extensions.AI.IChatClient inner = (Microsoft.Extensions.AI.IChatClient)typeof(MeaiLlmClient)
                .GetField(name: "_innerClient", bindingAttr: fields).GetValue(obj: meai);
            MeaiOpenAiChatClient http =
                (MeaiOpenAiChatClient)inner.GetService(serviceType: typeof(MeaiOpenAiChatClient));
            IOpenAiHttpSettings actual = (IOpenAiHttpSettings)typeof(MeaiOpenAiChatClient)
                .GetField(name: "_settings", bindingAttr: fields).GetValue(obj: http);
            Assert.AreEqual(expected: totalSeconds, actual: actual.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 180, actual: actual.ResponseWaitTimeoutSeconds);
            ICoreAISettings previous = CoreAISettings.Instance;
            try
            {
                CoreAISettings.Instance = new CoreAISettingsOptions { LlmResponseWaitTimeoutSeconds = 0 };
                object budget = typeof(MeaiOpenAiChatClient).GetMethod(name: "CreateTimeoutBudget", bindingAttr: fields)
                    .Invoke(obj: http, parameters: new object[] { null });
                Assert.AreEqual(expected: 180,
                    actual: budget.GetType().GetProperty(name: "ResponseWaitSeconds").GetValue(obj: budget),
                    message:
                    "The executing client must retain its response wait when a scene disables the global wait.");
            }
            finally
            {
                CoreAISettings.Instance = previous;
            }
        }
#endif

        private sealed class SentinelLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }
    }
}
