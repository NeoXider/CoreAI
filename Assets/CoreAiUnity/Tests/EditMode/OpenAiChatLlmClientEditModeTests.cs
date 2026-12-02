using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="OpenAiChatLlmClient"/> and MEAI client factory wiring.
    /// </summary>
#if COREAI_LLM
    public sealed class OpenAiChatLlmClientEditModeTests
    {
        [Test]
        public void Constructor_WithOpenAiHttpSettings_ShouldCreateClient()
        {
            OpenAiHttpLlmSettings settings = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            settings.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "http://localhost:1234/v1",
                apiKey: "", model: "gpt-4o-mini");

            OpenAiChatLlmClient client = new(settings: settings, supportsNativeToolCalling: true);
            Assert.IsNotNull(anObject: client);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void Constructor_WithCoreAiSettings_ShouldCreateClient()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureHttpApi(baseUrl: "http://localhost:1234/v1", key: "", model: "test-model");

            OpenAiChatLlmClient client = new(settings: settings, supportsNativeToolCalling: true);
            Assert.IsNotNull(anObject: client);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void Constructor_WithFullParams_ShouldCreateClient()
        {
            OpenAiHttpLlmSettings settings = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            settings.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "http://localhost:1234/v1",
                apiKey: "", model: "test-model");

            OpenAiChatLlmClient client = new(settings: settings,
                coreSettings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: GameLoggerUnscopedFallback.Instance,
                supportsNativeToolCalling: true,
                memoryStore: null);
            Assert.IsNotNull(anObject: client);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void Constructor_NullSettings_ShouldThrow()
        {
            Assert.Throws<System.ArgumentNullException>(() =>
            {
                new OpenAiChatLlmClient(settings: (OpenAiHttpLlmSettings)null, supportsNativeToolCalling: true);
            });
        }

        [Test]
        public async Task CompleteAsync_WithoutRealBackend_ShouldReturnError()
        {
            OpenAiHttpLlmSettings settings = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            settings.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true,
                apiBaseUrl: "http://invalid-host-test:9999/v1", apiKey: "", model: "test", temperature: 0.2f,
                requestTimeoutSeconds: 5);

            OpenAiChatLlmClient client = new(settings: settings, supportsNativeToolCalling: true);

            // WHY: a failed transport now surfaces as a typed LlmClientException from MeaiOpenAiChatClient, so
            // that client no longer emits a warning for it. The MEAI wrapper logs the failure and converts it to
            // LlmCompletionResult.Ok == false, which is the observable contract asserted below.
            LogAssert.Expect(type: LogType.Warning,
                message: new System.Text.RegularExpressions.Regex(pattern: @".*\[Llm\] MeaiLlmClient:.*"));

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Test",
                SystemPrompt = "test",
                UserPayload = "test"
            });

            Assert.IsFalse(condition: result.Ok);

            Object.DestroyImmediate(obj: settings);
        }
    }
#endif
}
