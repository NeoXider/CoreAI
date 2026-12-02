using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CoreAiBackend"/>, the runtime backend switching facade. No live
    /// scope exists in EditMode, so switch methods must mutate settings, return <c>false</c>
    /// (settings-only), and still raise <see cref="CoreAiBackend.OnBackendChanged"/>.
    /// </summary>
    public sealed class CoreAiBackendEditModeTests
    {
        private CoreAISettingsAsset _previousInstance;
        private CoreAISettingsAsset _testSettings;

        [SetUp]
        public void SetUp()
        {
            // Never mutate the real project asset from tests: install a throwaway instance.
            _previousInstance = CoreAISettingsAsset.Instance;
            _testSettings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset.SetInstance(settings: _testSettings);
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettingsAsset.SetInstance(settings: _previousInstance);
            if (_testSettings != null) Object.DestroyImmediate(obj: _testSettings);
        }

        [Test]
        public void ApplyHttpApi_MutatesSettings_FiresEvent_ReturnsFalseWithoutScope()
        {
            List<CoreAiBackendStatus> events = new();

            void Handler(CoreAiBackendStatus s)
            {
                events.Add(item: s);
            }

            CoreAiBackend.OnBackendChanged += Handler;
            try
            {
                bool live = CoreAiBackend.ApplyHttpApi(
                    baseUrl: "http://127.0.0.1:9999/v1", apiKey: "test-key", model: "test-model", temperature: 0.4f,
                    timeoutSeconds: 77, maxTokens: 512);

                Assert.IsFalse(condition: live, message: "No live scope in EditMode: switch must be settings-only.");
                Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _testSettings.ExecutionMode);
                Assert.AreEqual(expected: "http://127.0.0.1:9999/v1", actual: _testSettings.ApiBaseUrl);
                Assert.AreEqual(expected: "test-key", actual: _testSettings.ApiKey);
                Assert.AreEqual(expected: "test-model", actual: _testSettings.ModelName);
                Assert.AreEqual(expected: 77, actual: _testSettings.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 512, actual: _testSettings.MaxTokens);

                Assert.AreEqual(expected: 1, actual: events.Count,
                    message: "OnBackendChanged must fire once per switch.");
                Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: events[index: 0].Mode);
                Assert.AreEqual(expected: "test-model", actual: events[index: 0].Model);
                Assert.IsFalse(condition: events[index: 0].IsLive);
            }
            finally
            {
                CoreAiBackend.OnBackendChanged -= Handler;
            }
        }

        [Test]
        public void ApplyOffline_And_ApplyAuto_SwitchExecutionMode()
        {
            CoreAiBackend.ApplyOffline();
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: _testSettings.ExecutionMode);

            CoreAiBackend.ApplyAuto();
            Assert.AreEqual(expected: LlmBackendType.Auto, actual: _testSettings.BackendType);
        }

        [Test]
        public void ApplyLlmUnity_SwitchesToLocalModel_AndKeepsGgufWhenNull()
        {
            _testSettings.ConfigureLlmUnity(ggufPath: "MyModel.gguf");

            CoreAiBackend.ApplyLlmUnity();

            Assert.AreEqual(expected: LlmExecutionMode.LocalModel, actual: _testSettings.ExecutionMode);
            Assert.AreEqual(expected: "MyModel.gguf", actual: _testSettings.GgufModelPath,
                message: "Null ggufModelPath must keep the configured path.");

            CoreAiBackend.ApplyLlmUnity(ggufModelPath: "Other.gguf");
            Assert.AreEqual(expected: "Other.gguf", actual: _testSettings.GgufModelPath);
        }

        [Test]
        public void HotSetters_MutateSettings_AndFireEvent()
        {
            _testSettings.ConfigureClientOwnedApi(baseUrl: "http://a/v1", key: "k", model: "m1");

            int fired = 0;

            void Handler(CoreAiBackendStatus s)
            {
                fired++;
            }

            CoreAiBackend.OnBackendChanged += Handler;
            try
            {
                CoreAiBackend.SetModel(model: "m2");
                CoreAiBackend.SetApiBaseUrl(baseUrl: "http://b/v1");
                CoreAiBackend.SetApiKey(apiKey: "k2");
            }
            finally
            {
                CoreAiBackend.OnBackendChanged -= Handler;
            }

            Assert.AreEqual(expected: "m2", actual: _testSettings.ModelName);
            Assert.AreEqual(expected: "http://b/v1", actual: _testSettings.ApiBaseUrl);
            Assert.AreEqual(expected: "k2", actual: _testSettings.ApiKey);
            Assert.AreEqual(expected: 3, actual: fired);
        }

        [Test]
        public void Status_ReflectsSettings()
        {
            _testSettings.ConfigureClientOwnedApi(baseUrl: "http://s/v1", key: "key", model: "status-model");

            CoreAiBackendStatus status = CoreAiBackend.Status;

            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: status.Mode);
            Assert.AreEqual(expected: "http://s/v1", actual: status.BaseUrl);
            Assert.AreEqual(expected: "status-model", actual: status.Model);
            Assert.IsFalse(condition: status.IsLive);
            StringAssert.Contains(expected: "status-model", actual: status.ToString());
        }

        [Test]
        public async Task VerifyAsync_WithoutScope_ReportsNotRunning()
        {
            CoreAiBackendHealth health = await CoreAiBackend.VerifyAsync(timeoutSeconds: 2);

            Assert.IsFalse(condition: health.Ok);
            StringAssert.Contains(expected: "scope", actual: health.Error.ToLowerInvariant());
        }

        [Test]
        public void EventHandlerException_DoesNotBreakSwitch()
        {
            void Throwing(CoreAiBackendStatus s)
            {
                throw new System.InvalidOperationException(message: "boom");
            }

            CoreAiBackend.OnBackendChanged += Throwing;
            try
            {
                Assert.DoesNotThrow(() => CoreAiBackend.ApplyOffline());
                Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: _testSettings.ExecutionMode);
            }
            finally
            {
                CoreAiBackend.OnBackendChanged -= Throwing;
            }
        }
    }
}
