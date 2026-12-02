using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Newcomer audit A2: a build without the <c>COREAI_LLM</c> define used to answer every request with the
    /// canned <see cref="StubLlmClient"/> (<c>Ok = true</c>), so a forgotten define made NPCs speak
    /// <c>ApplyWaveModifier</c> JSON. Now every mode that needs the module fails with
    /// <see cref="LlmErrorCode.NotConfigured"/> and a message naming the fix, Offline keeps the offline stub, and
    /// the composition logs one warning. The decisions take the module state as a parameter, so both branches
    /// run in this build; <see cref="ResolvedClient_FollowsTheCompiledModule"/> checks the configuration that is
    /// actually compiled (CI runs it with and without the define).
    /// </summary>
    [TestFixture]
    public sealed class LlmModuleGateEditModeTests
    {
        private readonly List<Object> _created = new();

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
        }

        private CoreAISettingsAsset Settings(Action<CoreAISettingsAsset> configure)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _created.Add(item: settings);
            configure(obj: settings);
            return settings;
        }

        private CoreAISettingsAsset HttpSettings()
        {
            return Settings(s =>
                s.ConfigureClientOwnedApi(baseUrl: "http://localhost:1234/v1", key: "", model: "test-model"));
        }

        private static Task<LlmCompletionResult> Ask(ILlmClient client, string role = BuiltInAgentRoleIds.SmartChat)
        {
            return client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = role,
                SystemPrompt = "system",
                UserPayload = "Hello, blacksmith."
            }, cancellationToken: CancellationToken.None);
        }

        [Test]
        public async Task WithoutModule_HttpMode_FailsNotConfigured_AndTheMessageNamesTheFix()
        {
            ILlmClient client = LlmPipelineInstaller.ResolveClientWithoutLlmModule(settings: HttpSettings());

            Assert.IsInstanceOf<NotConfiguredLlmClient>(actual: client);
            LlmCompletionResult result = await Ask(client: client, role: "Blacksmith");
            Assert.IsFalse(condition: result.Ok, message: "A missing module must never answer Ok = true.");
            Assert.AreEqual(expected: LlmErrorCode.NotConfigured, actual: result.ErrorCode);
            StringAssert.Contains(expected: "COREAI_LLM", actual: result.Error);
            StringAssert.Contains(expected: "Offline", actual: result.Error,
                message: "The message names the deliberate alternative too.");
            Assert.IsEmpty(aString: result.Content, message: "No canned reply reaches the caller.");
        }

        [Test]
        public async Task WithoutModule_OfflineMode_KeepsTheDeterministicOfflineStub()
        {
            ILlmClient client =
                LlmPipelineInstaller.ResolveClientWithoutLlmModule(settings: Settings(s => s.ConfigureOffline()));

            Assert.IsInstanceOf<OfflineLlmClient>(actual: client);
            Assert.IsTrue(condition: (await Ask(client: client)).Ok,
                message: "Offline chosen on purpose keeps working.");
        }

        [Test]
        public void WithoutModule_LocalModel_FailsNotConfigured()
        {
            ILlmClient client = LlmPipelineInstaller.ResolveClientWithoutLlmModule(
                settings: Settings(s => s.ConfigureLlmUnity()));

            Assert.IsInstanceOf<NotConfiguredLlmClient>(actual: client);
            Assert.AreEqual(expected: LlmExecutionMode.LocalModel, actual: ((NotConfiguredLlmClient)client).Mode);
        }

        [Test]
        public void WithoutModule_Auto_ServesOfflineWithoutAModel_AndFailsOnceAModelIsConfigured()
        {
            CoreAISettingsAsset noModel = Settings(s =>
                s.SetModelResolution(mode: LlmExecutionMode.Auto, backend: LlmBackendType.Auto, model: "",
                    ggufPath: ""));
            CoreAISettingsAsset withModel = Settings(s =>
                s.SetModelResolution(mode: LlmExecutionMode.Auto, backend: LlmBackendType.Auto, model: "qwen3.5-4b",
                    ggufPath: ""));

            Assert.IsInstanceOf<OfflineLlmClient>(
                actual: LlmPipelineInstaller.ResolveClientWithoutLlmModule(settings: noModel),
                message: "With nothing configured Auto ends at the offline client, with or without the module.");
            Assert.IsInstanceOf<NotConfiguredLlmClient>(
                actual: LlmPipelineInstaller.ResolveClientWithoutLlmModule(settings: withModel),
                message:
                "With a model Auto would call it when the module is present, so without it the request fails.");
        }

        [Test]
        public void CompositionWarning_IsWrittenOnce_OnlyWhenTheModuleIsMissing()
        {
            CapturingLogger missing = new();
            CapturingLogger compiled = new();
            CapturingLogger offline = new();

            Assert.IsTrue(condition: LlmModuleGate.WarnWhenLlmModuleMissing(settings: HttpSettings(),
                moduleCompiled: false, logger: missing));
            Assert.IsFalse(condition: LlmModuleGate.WarnWhenLlmModuleMissing(settings: HttpSettings(),
                moduleCompiled: true, logger: compiled));
            Assert.IsFalse(condition: LlmModuleGate.WarnWhenLlmModuleMissing(
                settings: Settings(s => s.ConfigureOffline()), moduleCompiled: false,
                logger: offline));

            Assert.AreEqual(expected: 1, actual: missing.Warnings.Count);
            StringAssert.Contains(expected: "COREAI_LLM", actual: missing.Warnings[index: 0]);
            StringAssert.Contains(expected: "NotConfigured", actual: missing.Warnings[index: 0]);
            Assert.IsEmpty(collection: compiled.Warnings, message: "A build with the module logs nothing.");
            Assert.IsEmpty(collection: offline.Warnings, message: "Offline chosen on purpose logs nothing.");
        }

        [Test]
        public void CompositionWarning_ForAutoWithoutAModel_SaysTheOfflineStubServes()
        {
            CapturingLogger logger = new();

            Assert.IsTrue(condition: LlmModuleGate.WarnWhenLlmModuleMissing(
                settings: Settings(s => s.SetModelResolution(mode: LlmExecutionMode.Auto, backend: LlmBackendType.Auto,
                    model: "", ggufPath: "")), moduleCompiled: false,
                logger: logger));

            StringAssert.Contains(expected: "offline stub", actual: logger.Warnings[index: 0]);
        }

        [Test]
        public void ResolvedClient_FollowsTheCompiledModule()
        {
            CoreAISettingsAsset settings = HttpSettings();
            settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "http://localhost:1235/v1",
                secondaryModel: "fallback-model");

            ILlmClient primary = LlmPipelineInstaller.ResolveLlmClientForPlatform(
                settings: settings, logger: new CapturingLogger(), memoryStore: null, agentProvider: null,
                platform: Application.platform);
            ILlmClient secondary = LlmPipelineInstaller.BuildSecondaryHttpClient(settings: settings, memoryStore: null);

            bool compiled = LlmModuleGate.IsLlmModuleCompiled;
            Assert.AreEqual(expected: !compiled, actual: primary is NotConfiguredLlmClient,
                message: compiled
                    ? "With COREAI_LLM the HTTP mode builds a real client."
                    : "Without COREAI_LLM the HTTP mode must fail NotConfigured, not answer with a stub.");
            Assert.AreEqual(expected: !compiled, actual: secondary is NotConfiguredLlmClient,
                message: "Without the module the fallback backend fails the same way; a stub would answer a failover.");
            Assert.IsNotInstanceOf<StubLlmClient>(actual: primary);
        }

        [Test]
        public async Task NotConfigured_NeverFailsOverToTheSecondary()
        {
            CountingClient secondary = new(result: new LlmCompletionResult { Ok = true, Content = "canned" });
            FallbackLlmClientDecorator chain = new(
                primary: new NotConfiguredLlmClient(mode: LlmExecutionMode.ClientOwnedApi),
                secondary: secondary);

            LlmCompletionResult result = await Ask(client: chain);

            Assert.AreEqual(expected: LlmErrorCode.NotConfigured, actual: result.ErrorCode);
            Assert.AreEqual(expected: 0, actual: secondary.Calls,
                message: "A configuration fault is not a reason to switch backends.");
        }

        [Test]
        public async Task TransientPrimaryFailure_StillFailsOver()
        {
            CountingClient primary = new(result: new LlmCompletionResult
            {
                Ok = false, Error = "HTTP 503", ErrorCode = LlmErrorCode.BackendUnavailable
            });
            CountingClient secondary = new(result: new LlmCompletionResult { Ok = true, Content = "from secondary" });

            LlmCompletionResult result =
                await Ask(client: new FallbackLlmClientDecorator(primary: primary, secondary: secondary));

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: secondary.Calls);
        }

        private sealed class CountingClient : ILlmClient
        {
            private readonly LlmCompletionResult _result;

            public CountingClient(LlmCompletionResult result)
            {
                _result = result;
            }

            public int Calls { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(result: _result);
            }
        }

        private sealed class CapturingLogger : IGameLogger
        {
            public List<string> Warnings { get; } = new();

            public void LogDebug(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, Object context = null)
            {
                Warnings.Add(item: message);
            }

            public void LogError(GameLogFeature feature, string message, Object context = null)
            {
            }
        }
    }
}
