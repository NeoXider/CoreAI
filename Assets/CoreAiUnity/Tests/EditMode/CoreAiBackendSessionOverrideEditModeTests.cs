using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Newcomer audit A8: <see cref="CoreAiBackend"/> switches used to write into the shared
    /// <see cref="CoreAISettingsAsset"/>, so a key "supplied at runtime" outlived Play Mode, aborted the next build in
    /// the Resources key guard and was saved by the next inspector edit. Runtime switches now land in a
    /// non-serialized session override: the getters return the switched values, the serialized form of the asset
    /// (what the inspector saves and a build packs) stays byte-identical, and the override ends with the session.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiBackendSessionOverrideEditModeTests
    {
        private CoreAISettingsAsset _previousInstance;
        private CoreAISettingsAsset _settings;

        [SetUp]
        public void SetUp()
        {
            _previousInstance = CoreAISettingsAsset.Instance;
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureClientOwnedApi(baseUrl: "http://asset/v1", key: "", model: "asset-model");
            CoreAISettingsAsset.SetInstance(settings: _settings);
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettingsAsset.SetInstance(settings: _previousInstance);
            if (_settings != null) Object.DestroyImmediate(obj: _settings);
        }

        private string Serialized()
        {
            return JsonUtility.ToJson(obj: _settings);
        }

        [Test]
        public void RuntimeKeyChange_LeavesTheSerializedAssetUnchanged()
        {
            string before = Serialized();

            CoreAiBackend.SetApiKey(apiKey: "sk-runtime-only");

            Assert.AreEqual(expected: "sk-runtime-only", actual: _settings.ApiKey,
                message: "The running pipeline sees the runtime key.");
            Assert.IsTrue(condition: _settings.HasSessionOverrides);
            Assert.AreEqual(expected: before, actual: Serialized(),
                message: "Nothing the inspector saves or a build packs may change.");
            StringAssert.DoesNotContain(expected: "sk-runtime-only", actual: Serialized());
        }

        [Test]
        public void AuthoringKeyChange_IsWrittenIntoTheAsset()
        {
            string before = Serialized();

            _settings.SetApiKey(key: "sk-authored");

            Assert.AreNotEqual(expected: before, actual: Serialized(),
                message: "Negative twin: the asset's own setter edits the asset.");
            StringAssert.Contains(expected: "sk-authored", actual: Serialized());
            Assert.IsFalse(condition: _settings.HasSessionOverrides);
        }

        [Test]
        public void EveryBackendSwitch_LeavesTheSerializedAssetUnchanged()
        {
            string before = Serialized();

            CoreAiBackend.ApplyHttpApi(baseUrl: "http://runtime/v1", apiKey: "sk-1", model: "runtime-model",
                temperature: 0.7f, timeoutSeconds: 33, maxTokens: 1024, overrideTemperature: true);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: "http://runtime/v1", actual: _settings.ApiBaseUrl);
            Assert.AreEqual(expected: "runtime-model", actual: _settings.ModelName);
            Assert.AreEqual(expected: 33, actual: _settings.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 1024, actual: _settings.MaxTokens);

            CoreAiBackend.ApplyHttpApi(mode: LlmExecutionMode.ClientLimited, baseUrl: "http://limited/v1",
                apiKey: "sk-2", model: "m2");
            Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: _settings.ExecutionMode);

            CoreAiBackend.ApplyServerManagedApi(backendBaseUrl: "http://gateway/v1", model: "gateway-model",
                backendAuthToken: "token");
            Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: _settings.ExecutionMode);

            CoreAiBackend.SetModel(model: "m3");
            CoreAiBackend.SetApiBaseUrl(baseUrl: "http://other/v1");
            CoreAiBackend.ApplyOffline(useCustomResponse: true, customResponse: "runtime offline line", roles: "*");
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: "runtime offline line", actual: _settings.OfflineCustomResponse);

            CoreAiBackend.ApplyLlmUnity(ggufModelPath: "Runtime.gguf", agentName: null, numGpuLayers: 12);
            Assert.AreEqual(expected: "Runtime.gguf", actual: _settings.GgufModelPath);
            Assert.AreEqual(expected: 12, actual: _settings.NumGPULayers);

            CoreAiBackend.ApplyAuto();
            Assert.AreEqual(expected: LlmBackendType.Auto, actual: _settings.BackendType);

            Assert.AreEqual(expected: before, actual: Serialized());
        }

        [Test]
        public void EndOfSession_RestoresTheAssetValues()
        {
            CoreAiBackend.ApplyHttpApi(baseUrl: "http://runtime/v1", apiKey: "sk-runtime", model: "runtime-model");

            CoreAISettingsAsset.BeginNewSession();

            Assert.IsFalse(condition: _settings.HasSessionOverrides,
                message: "Play Mode entry and exit end the override.");
            Assert.AreEqual(expected: "", actual: _settings.ApiKey,
                message: "The Resources key guard sees the asset's key, not the runtime one.");
            Assert.AreEqual(expected: "asset-model", actual: _settings.ModelName);
            Assert.AreEqual(expected: "http://asset/v1", actual: _settings.ApiBaseUrl);
        }

        [Test]
        public void ClearSessionOverrides_RestoresTheAssetValues()
        {
            CoreAiBackend.SetModel(model: "runtime-model");

            CoreAiBackend.ClearSessionOverrides();

            Assert.IsFalse(condition: _settings.HasSessionOverrides);
            Assert.AreEqual(expected: "asset-model", actual: _settings.ModelName);
        }

        [Test]
        public void ExplicitAssetWrite_WinsOverAnEarlierRuntimeSwitch()
        {
            CoreAiBackend.SetModel(model: "runtime-model");

            _settings.SetModelName(model: "authored-model");

            Assert.AreEqual(expected: "authored-model", actual: _settings.ModelName,
                message: "The latest explicit write wins.");
            StringAssert.Contains(expected: "authored-model", actual: Serialized());
        }

        [Test]
        public void ApplyHttpApi_RejectsANonHttpMode()
        {
            Assert.Throws<System.ArgumentException>(() =>
                CoreAiBackend.ApplyHttpApi(mode: LlmExecutionMode.Offline, baseUrl: "http://x/v1", apiKey: "",
                    model: "m"));
        }
    }
}
