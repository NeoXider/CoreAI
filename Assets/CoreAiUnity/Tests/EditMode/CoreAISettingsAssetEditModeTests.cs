using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Config;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Llm.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CoreAISettingsAsset"/> defaults and validation.
    /// </summary>
    public sealed class CoreAISettingsAssetEditModeTests
    {
        [TestCase(8000, 0)]
        [TestCase(4200, 4200)]
        [TestCase(35_000, 35_000)]
        [TestCase(0, 0)]
        public void LegacyToolResultCap_MigratesOnlyExplicitValues(int legacy, int expectedCap)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                JsonUtility.FromJsonOverwrite(json: $"{{\"maxToolResultChars\":{legacy}}}", objectToOverwrite: settings);
                Assert.AreEqual(expected: expectedCap, actual: settings.MaxToolResultChars);
                Assert.AreEqual(expected: 32_000, actual: settings.ToolResultWarnChars);

                settings.MaxToolResultChars = 8000;
                settings.ToolResultWarnChars = 12_000;
                JsonUtility.FromJsonOverwrite(json: JsonUtility.ToJson(obj: settings), objectToOverwrite: settings);
                Assert.AreEqual(expected: 8000, actual: settings.MaxToolResultChars);
                Assert.AreEqual(expected: 12_000, actual: settings.ToolResultWarnChars);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void SavedTimeoutAndTokenValues_SurviveDeserialization()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                JsonUtility.FromJsonOverwrite(
                    json: "{\"requestTimeoutSeconds\":120,\"llmRequestTimeoutSeconds\":120," +
                          "\"maxTokens\":128000,\"enableMaxTokensOverriding\":true}", objectToOverwrite: settings);
                Assert.AreEqual(expected: 120, actual: settings.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 120f, actual: settings.LlmRequestTimeoutSeconds);
                Assert.AreEqual(expected: 128000, actual: settings.MaxTokens);
                Assert.AreEqual(expected: 180f, actual: settings.LlmResponseWaitTimeoutSeconds);
                settings.ApplyOptions(options: new CoreAISettingsOptions
                {
                    LlmRequestTimeoutSeconds = 0f,
                    LlmResponseWaitTimeoutSeconds = 0f,
                    MaxTokens = 0
                });
                Assert.AreEqual(expected: 0f, actual: settings.LlmRequestTimeoutSeconds);
                Assert.AreEqual(expected: 0f, actual: settings.LlmResponseWaitTimeoutSeconds);
                Assert.AreEqual(expected: 0, actual: settings.MaxTokens);
                Assert.IsFalse(condition: settings.OverrideMaxTokens);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [TestCase(arg: "maxToolCallRoundtrips")]
        [TestCase(arg: "llmUnityToolChannel")]
        public void SettingsInspector_ExposesSerializedToolControls(string propertyName)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                VisualTreeAsset template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                    assetPath: "Assets/CoreAiUnity/Editor/CoreAISettingsAssetEditor.uxml");
                Assert.IsNotNull(anObject: template);
                TemplateContainer content = template.CloneTree();
                PropertyField field = content.Query<PropertyField>().ToList()
                    .Find(candidate => candidate.bindingPath == propertyName);
                Assert.IsNotNull(anObject: field, message: "The custom inspector must expose " + propertyName + ".");
                SerializedObject serialized = new(obj: settings);
                SerializedProperty property = serialized.FindProperty(propertyPath: propertyName);
                Assert.IsNotNull(anObject: property);
                field.BindProperty(property: property);
                property.intValue = 1;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                if (propertyName == "maxToolCallRoundtrips")
                    Assert.AreEqual(expected: 1, actual: settings.MaxToolCallRoundtrips);
                else
                    Assert.AreEqual(expected: LlmToolChannel.Native, actual: settings.LlmUnityToolChannel);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void SettingsInspector_LegacyBackendFieldIsAutoOnly()
        {
            VisualTreeAsset template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                assetPath: "Assets/CoreAiUnity/Editor/CoreAISettingsAssetEditor.uxml");
            Assert.IsNotNull(anObject: template);
            TemplateContainer content = template.CloneTree();
            Assert.IsNotNull(anObject: content.Q<PropertyField>(name: "execution-mode-field"));
            Assert.IsNotNull(anObject: content.Q<PropertyField>(name: "backend-type-field"));
            Assert.IsNotNull(anObject: content.Q<HelpBox>(name: "legacy-backend-hint"));

            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                Assert.IsTrue(condition: CoreAISettingsAssetEditor.ShouldShowLegacyBackendField(settings: settings));
                Assert.AreEqual(expected: "Auto: LLMUnity -> HTTP API -> Offline",
                    actual: CoreAISettingsAssetEditor.BuildRouteHint(settings: settings,
                        priorityHint: "LLMUnity -> HTTP API -> Offline"));

                settings.ConfigureClientOwnedApi(baseUrl: "https://example.test/v1", key: "", model: "test-model");
                Assert.IsFalse(condition: CoreAISettingsAssetEditor.ShouldShowLegacyBackendField(settings: settings));
                Assert.AreEqual(expected: "HTTP API: https://example.test/v1 (model: test-model)",
                    actual: CoreAISettingsAssetEditor.BuildRouteHint(settings: settings, priorityHint: "unused"));

                settings.ConfigureLlmUnity(agentName: "", ggufPath: "test.gguf");
                Assert.IsFalse(condition: CoreAISettingsAssetEditor.ShouldShowLegacyBackendField(settings: settings));
                Assert.AreEqual(expected: "LLMUnity: LLMAgent scene/runtime host with GGUF model",
                    actual: CoreAISettingsAssetEditor.BuildRouteHint(settings: settings, priorityHint: "unused"));

                settings.ConfigureAuto();
                Assert.IsTrue(condition: CoreAISettingsAssetEditor.ShouldShowLegacyBackendField(settings: settings));
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void CreateAsset_WithDefaults_ShouldHaveCorrectValues()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            Assert.AreEqual(expected: LlmBackendType.Auto, actual: settings.BackendType);
            Assert.AreEqual(expected: LlmExecutionMode.Auto, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: LlmAutoPriority.LlmUnityFirst, actual: settings.AutoPriority);
            Assert.AreEqual(expected: "http://localhost:1234/v1", actual: settings.ApiBaseUrl);
            Assert.AreEqual(expected: "", actual: settings.ApiKey);
            Assert.AreEqual(expected: "Qwen3.5-2B-Q4_K_M.gguf", actual: settings.ModelName,
                message: "No HTTP model ships by default; in Auto mode the getter falls back to the GGUF hint. " +
                         "There is no built-in 'gpt-4o-mini' any more - an unset HTTP model must surface as an " +
                         "explicit configuration error, not as silent traffic to a model nobody selected.");
            Assert.AreEqual(expected: 0.1f, actual: settings.Temperature);
            Assert.IsFalse(condition: settings.OverrideTemperature);
            Assert.IsFalse(condition: settings.OverrideMaxTokens,
                message: "No output cap by default: the provider decides.");
            Assert.AreEqual(expected: 0, actual: settings.MaxTokens,
                message: "0 = no max_tokens sent when overriding is disabled.");
            Assert.AreEqual(expected: 0, actual: settings.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 0f, actual: settings.LlmRequestTimeoutSeconds);
            Assert.AreEqual(expected: 180f, actual: settings.LlmResponseWaitTimeoutSeconds);
            SerializedObject defaults = new(obj: settings);
            Assert.AreEqual(expected: 262144, actual: defaults.FindProperty(propertyPath: "maxTokens").intValue);
            Assert.AreEqual(expected: "", actual: settings.LlmUnityAgentName);
            Assert.AreEqual(expected: "Qwen3.5-2B-Q4_K_M.gguf", actual: settings.GgufModelPath);
            Assert.AreEqual(expected: true, actual: settings.LlmUnityDontDestroyOnLoad);
            Assert.AreEqual(expected: 120f, actual: settings.LlmUnityStartupTimeoutSeconds);
            Assert.AreEqual(expected: 1f, actual: settings.LlmUnityStartupDelaySeconds);
            Assert.AreEqual(expected: false, actual: settings.LlmUnityKeepAlive);
            Assert.AreEqual(expected: 1, actual: settings.LlmUnityMaxConcurrentChats);
            Assert.AreEqual(expected: 3, actual: settings.MaxLuaRepairRetries);
            Assert.AreEqual(expected: 3, actual: settings.MaxToolCallRetries);
            Assert.AreEqual(expected: 1, actual: settings.MaxLlmRequestRetries);
            Assert.IsFalse(condition: settings.OverrideContextWindow,
                message: "No client-side window assumed by default.");
            Assert.AreEqual(expected: CoreAISettings.UnlimitedContextWindowTokens, actual: settings.ContextWindowTokens,
                message: "Unlimited sentinel when context window overriding is disabled.");
            Assert.AreEqual(expected: false, actual: settings.EnableMeaiDebugLogging);
            Assert.AreEqual(expected: false, actual: settings.EnableHttpDebugLogging);
            Assert.AreEqual(expected: true, actual: settings.EnableStreaming,
                message: "Streaming is enabled by default");
            Assert.AreEqual(expected: true, actual: settings.EnableTokenCalibration,
                message: "Token calibration is enabled by default");
            Assert.AreEqual(expected: true, actual: settings.WebGlNativeStreaming,
                message: "WebGL native SSE is enabled by default");
            Assert.AreEqual(expected: false, actual: settings.SameOriginCredentials);
            Assert.AreEqual(expected: false, actual: settings.OfflineUseCustomResponse);
            Assert.AreEqual(expected: "Offline mode: LLM unavailable", actual: settings.OfflineCustomResponse);
            Assert.AreEqual(expected: "*", actual: settings.OfflineCustomResponseRoles);
            Assert.AreEqual(expected: 0, actual: settings.MaxClientLimitedRequestsPerSession);
            Assert.AreEqual(expected: 0, actual: settings.MaxClientLimitedPromptChars);
            Assert.IsTrue(condition: settings.EnableConversationHistorySummarization);
            Assert.AreEqual(expected: 0, actual: settings.ConversationRolledSummaryMaxTokens);
            Assert.AreEqual(expected: CoreAISettings.DefaultConversationCompactionTriggerRatio,
                actual: settings.ConversationCompactionTriggerRatio);
            Assert.AreEqual(expected: "", actual: settings.ConversationCompactionRoutingProfileId);
            Assert.AreEqual(expected: ConversationCompactionFallback.DropOldest,
                actual: settings.ConversationCompactionFallback);
            Assert.IsTrue(condition: settings.EnableContextPruning);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ReasoningFields_DefaultToLegacyCompatibleValues_AndBindInInspector()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                // WHY: the serialized primary effort stays the Default sentinel; the getter resolves it to Medium.
                Assert.AreEqual(expected: LlmReasoningEffort.Medium, actual: settings.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.Auto, actual: settings.ReasoningDialect);
                Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: settings.SecondaryReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.Auto, actual: settings.SecondaryReasoningDialect);
                SerializedObject serialized = new(obj: settings);
                foreach (string field in new[]
                         {
                             "reasoningEffort", "reasoningDialect",
                             "secondaryReasoningEffort", "secondaryReasoningDialect"
                         })
                    Assert.IsNotNull(anObject: serialized.FindProperty(propertyPath: field), message: field);
                Assert.AreEqual(expected: (int)LlmReasoningEffort.Default,
                    actual: serialized.FindProperty(propertyPath: "reasoningEffort").intValue);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void ReasoningFields_SurviveApiPresetsAndPortableRoundTrip()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset copy = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureReasoning(effort: LlmReasoningEffort.High, dialect: LlmReasoningDialect.OpenAi);
                settings.ConfigureFallbackReasoning(effort: LlmReasoningEffort.Low,
                    dialect: LlmReasoningDialect.OpenRouter,
                    mode: LlmReasoningMode.Enabled, thinkingBudget: 2048, extraBody: "{\"top_k\":20}");
                settings.ConfigureHttpApi(baseUrl: "https://primary.test/v1", key: "", model: "primary");
                settings.ConfigureClientOwnedApi(baseUrl: "https://primary.test/v1", key: "", model: "primary");
                settings.ConfigureClientLimited(baseUrl: "https://primary.test/v1", key: "", model: "primary",
                    maxRequestsPerSession: 3, maxPromptChars: 1024);
                settings.ConfigureServerManagedApi(backendBaseUrl: "https://proxy.test/v1", model: "primary");
                settings.ConfigureLlmUnity(agentName: "", ggufPath: "model.gguf");
                settings.ConfigureOffline();
                settings.ConfigureAuto();
                settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "https://fallback.test/v1",
                    secondaryModel: "secondary");
                copy.ApplyOptions(options: settings.ToOptions());
                foreach (CoreAISettingsAsset actual in new[] { settings, copy })
                {
                    Assert.AreEqual(expected: LlmReasoningEffort.High, actual: actual.ReasoningEffort);
                    Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: actual.ReasoningDialect);
                    Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: actual.SecondaryReasoningEffort);
                    Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: actual.SecondaryReasoningDialect);
                }

                Assert.AreEqual(expected: LlmReasoningMode.Enabled, actual: settings.SecondaryReasoningMode);
                Assert.AreEqual(expected: 2048, actual: settings.SecondaryThinkingBudgetTokens);
                Assert.AreEqual(expected: "{\"top_k\":20}", actual: settings.SecondaryExtraBodyJson);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
                Object.DestroyImmediate(obj: copy);
            }
        }

        [Test]
        public void SerializedObject_HasEnableStreaming_ForInspectorBinding()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            SerializedObject so = new(obj: settings);
            SerializedProperty prop = so.FindProperty(propertyPath: "enableStreaming");
            Assert.IsNotNull(anObject: prop, message: "CoreAISettingsAssetEditor Essentials binds enableStreaming.");
            Assert.AreEqual(expected: SerializedPropertyType.Boolean, actual: prop.propertyType);
            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void HasValidFallbackBackend_ShouldRequireEnabledAndConfiguredSecondaryBackend()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "https://openrouter.ai/api/v1/",
                secondaryModel: "google/gemini-2.5-flash");
            Assert.IsTrue(condition: settings.HasValidFallbackBackend,
                message: "Fallback should be valid only when enabled and both URL + model are configured");
            Assert.AreEqual(
                expected: "https://openrouter.ai/api/v1",
                actual: settings.SecondaryApiBaseUrl,
                message: "Secondary URL should be normalized by stripping trailing slash");

            settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "https://openrouter.ai/api/v1/",
                secondaryModel: "   ");
            Assert.IsFalse(condition: settings.HasValidFallbackBackend,
                message: "Fallback should be invalid when secondary model is missing");

            settings.ConfigureFallbackBackend(enabled: true, secondaryBaseUrl: "  ",
                secondaryModel: "google/gemini-2.5-flash");
            Assert.IsFalse(condition: settings.HasValidFallbackBackend,
                message: "Fallback should be invalid when secondary URL is missing");

            settings.ConfigureFallbackBackend(enabled: false, secondaryBaseUrl: "https://openrouter.ai/api/v1",
                secondaryModel: "google/gemini-2.5-flash");
            Assert.IsFalse(condition: settings.HasValidFallbackBackend,
                message: "Fallback should be invalid when disabled even if URL+model are filled");

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void SecondaryApiBaseUrl_ShouldBeEmptyWhenUnset_AndReturnTrimmedValue()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            Assert.AreEqual(expected: string.Empty, actual: settings.SecondaryApiBaseUrl);

            settings.ConfigureFallbackBackend(enabled: false, secondaryBaseUrl: "https://openrouter.ai/api/v1/",
                secondaryModel: "m");
            Assert.AreEqual(expected: "https://openrouter.ai/api/v1", actual: settings.SecondaryApiBaseUrl);

            settings.ConfigureFallbackBackend(enabled: false, secondaryBaseUrl: "   ", secondaryModel: "m");
            Assert.AreEqual(expected: string.Empty, actual: settings.SecondaryApiBaseUrl);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ApiBaseUrl_ShouldDefaultToLocalhostAndTrimTrailingSlash()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            Assert.AreEqual(expected: "http://localhost:1234/v1", actual: settings.ApiBaseUrl);

            settings.SetApiBaseUrl(baseUrl: "https://openrouter.ai/api/v1/");
            Assert.AreEqual(expected: "https://openrouter.ai/api/v1", actual: settings.ApiBaseUrl);

            settings.SetApiBaseUrl(baseUrl: "  ");
            Assert.AreEqual(expected: "http://localhost:1234/v1", actual: settings.ApiBaseUrl);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ModelName_ShouldFallbackToGgufForLocalModes_AndStayEmptyForNonLocalModes()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            // Direct local-mode path
            settings.SetModelResolution(
                mode: LlmExecutionMode.LocalModel, backend: LlmBackendType.LlmUnity, model: "   ",
                ggufPath: "local-model.gguf");
            Assert.AreEqual(expected: "local-model.gguf", actual: settings.ModelName);

            // Auto mode resolves to LocalModel when backend is LlmUnity
            settings.SetModelResolution(
                mode: LlmExecutionMode.Auto, backend: LlmBackendType.LlmUnity, model: "   ",
                ggufPath: "local-model.gguf");
            Assert.AreEqual(expected: "local-model.gguf", actual: settings.ModelName);

            // Auto + HTTP backend should not use local GGUF fallback - and must not invent one either.
            settings.SetModelResolution(
                mode: LlmExecutionMode.Auto, backend: LlmBackendType.OpenAiHttp, model: "   ",
                ggufPath: "local-model.gguf");
            Assert.AreEqual(expected: "", actual: settings.ModelName,
                message: "A hidden 'gpt-4o-mini' default sent traffic to a model nobody selected and then reported " +
                         "that invented name in logs, usage history and the token estimator's encoding pick.");

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void EffectiveHttpRequestTimeoutSeconds_IsMinOfHttpAndOrchestratorCeiling()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureHttpApi(baseUrl: "https://api.test.com/v1", key: "sk", model: "m", temperature: 0.1f,
                timeoutSeconds: 500, maxTokens: 2048);
            settings.SetOrchestratorTimeoutSeconds(seconds: 45f);
            Assert.AreEqual(expected: 45, actual: settings.EffectiveHttpRequestTimeoutSeconds);
            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void BackendProperties_ShouldReturnCorrectBooleans()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            // Auto by default
            Assert.AreEqual(expected: LlmBackendType.Auto, actual: settings.BackendType);
            Assert.AreEqual(expected: false, actual: settings.UseHttpApi);
            Assert.AreEqual(expected: true, actual: settings.UseLlmUnity);
            Assert.AreEqual(expected: false, actual: settings.UseOffline);

            // Switch to HTTP
            settings.ConfigureHttpApi(baseUrl: "https://api.openai.com/v1", key: "sk-test", model: "gpt-4");
            Assert.AreEqual(expected: LlmBackendType.OpenAiHttp, actual: settings.BackendType);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: true, actual: settings.UseHttpApi);
            Assert.AreEqual(expected: true, actual: settings.UseClientOwnedApi);
            Assert.AreEqual(expected: false, actual: settings.UseLlmUnity);
            Assert.AreEqual(expected: false, actual: settings.UseOffline);

            // Switch to Offline
            settings.ConfigureOffline();
            Assert.AreEqual(expected: LlmBackendType.Offline, actual: settings.BackendType);
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: false, actual: settings.UseHttpApi);
            Assert.AreEqual(expected: false, actual: settings.UseLlmUnity);
            Assert.AreEqual(expected: true, actual: settings.UseOffline);

            // Switch to Auto
            settings.ConfigureAuto();
            Assert.AreEqual(expected: LlmBackendType.Auto, actual: settings.BackendType);
            Assert.AreEqual(expected: LlmExecutionMode.Auto, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: false, actual: settings.UseHttpApi);
            Assert.AreEqual(expected: true, actual: settings.UseLlmUnity);
            Assert.AreEqual(expected: false, actual: settings.UseOffline);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ConfigureHttpApi_ShouldSetAllValues()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureHttpApi(baseUrl: "https://api.test.com/v1", key: "sk-123", model: "test-model",
                temperature: 0.5f, timeoutSeconds: 60, maxTokens: 2048, overrideTemperature: true);

            Assert.AreEqual(expected: LlmBackendType.OpenAiHttp, actual: settings.BackendType);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: "https://api.test.com/v1", actual: settings.ApiBaseUrl);
            Assert.AreEqual(expected: "sk-123", actual: settings.ApiKey);
            Assert.AreEqual(expected: "test-model", actual: settings.ModelName);
            Assert.AreEqual(expected: 0.5f, actual: settings.Temperature);
            Assert.IsTrue(condition: settings.OverrideTemperature);
            Assert.AreEqual(expected: 60, actual: settings.RequestTimeoutSeconds);
            Assert.IsTrue(condition: settings.OverrideMaxTokens,
                message: "Explicit positive maxTokens enables the output cap.");
            Assert.AreEqual(expected: 2048, actual: settings.MaxTokens);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ConfigureHttpApi_WithZeroMaxTokens_DisablesTheOutputCap()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureHttpApi(baseUrl: "https://api.test.com/v1", key: "sk-123", model: "test-model",
                maxTokens: 0);

            Assert.IsFalse(condition: settings.OverrideMaxTokens);
            Assert.AreEqual(expected: 0, actual: settings.MaxTokens,
                message: "No max_tokens is sent; the provider decides.");

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ApplyOptions_ResolvedLimits_RoundtripTheOverrideToggles()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ApplyOptions(options: new CoreAISettingsOptions
                {
                    MaxTokens = 4096,
                    ContextWindowTokens = 32768
                });
                Assert.IsTrue(condition: settings.OverrideMaxTokens);
                Assert.AreEqual(expected: 4096, actual: settings.MaxTokens);
                Assert.IsTrue(condition: settings.OverrideContextWindow);
                Assert.AreEqual(expected: 32768, actual: settings.ContextWindowTokens);

                settings.ApplyOptions(options: new CoreAISettingsOptions
                {
                    MaxTokens = 0,
                    ContextWindowTokens = CoreAISettings.UnlimitedContextWindowTokens
                });
                Assert.IsFalse(condition: settings.OverrideMaxTokens,
                    message: "Resolved MaxTokens 0 maps back to override off.");
                Assert.AreEqual(expected: 0, actual: settings.MaxTokens);
                Assert.IsFalse(condition: settings.OverrideContextWindow,
                    message: "The unlimited sentinel maps back to override off.");
                Assert.AreEqual(expected: CoreAISettings.UnlimitedContextWindowTokens,
                    actual: settings.ContextWindowTokens);

                // ToOptions -> ApplyOptions roundtrip is stable for the disabled state.
                CoreAISettingsOptions snapshot = settings.ToOptions();
                Assert.AreEqual(expected: 0, actual: snapshot.MaxTokens);
                Assert.AreEqual(expected: CoreAISettings.UnlimitedContextWindowTokens,
                    actual: snapshot.ContextWindowTokens);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void ConfigureClientLimited_ShouldSetModeAndLimits()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureClientLimited(baseUrl: "https://api.test.com/v1", key: "sk-123", model: "test-model",
                maxRequestsPerSession: 3, maxPromptChars: 512);

            Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: true, actual: settings.UseHttpApi);
            Assert.AreEqual(expected: true, actual: settings.UseClientLimited);
            Assert.AreEqual(expected: 3, actual: settings.MaxClientLimitedRequestsPerSession);
            Assert.AreEqual(expected: 512, actual: settings.MaxClientLimitedPromptChars);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ConfigureServerManagedApi_ShouldAllowEmptyProviderKey()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureServerManagedApi(backendBaseUrl: "https://game.example.com/v1", model: "proxy-model");

            Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: settings.ExecutionMode);
            Assert.AreEqual(expected: true, actual: settings.UseHttpApi);
            Assert.AreEqual(expected: true, actual: settings.UseServerManagedApi);
            Assert.AreEqual(expected: "", actual: settings.ApiKey);
            Assert.AreEqual(expected: "https://game.example.com/v1", actual: settings.ApiBaseUrl);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ConfigureLlmUnity_ShouldSetAllValues()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureLlmUnity(agentName: "MyAgent", ggufPath: "model.gguf", keepAlive: true,
                startupTimeout: 60f, startupDelay: 2f, dontDestroyOnLoad: false);

            Assert.AreEqual(expected: LlmBackendType.LlmUnity, actual: settings.BackendType);
            Assert.AreEqual(expected: "MyAgent", actual: settings.LlmUnityAgentName);
            Assert.AreEqual(expected: "model.gguf", actual: settings.GgufModelPath);
            Assert.AreEqual(expected: true, actual: settings.LlmUnityKeepAlive);
            Assert.AreEqual(expected: 60f, actual: settings.LlmUnityStartupTimeoutSeconds);
            Assert.AreEqual(expected: 2f, actual: settings.LlmUnityStartupDelaySeconds);
            Assert.AreEqual(expected: false, actual: settings.LlmUnityDontDestroyOnLoad);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void OfflineCustomResponse_ShouldMatchRoles()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();

            // Custom response is disabled by default
            Assert.AreEqual(expected: false, actual: settings.ShouldUseOfflineCustomResponse(roleId: "Creator"));

            // Enable with wildcard roles
            settings.ConfigureOffline(useCustomResponse: true, roles: "*");
            Assert.AreEqual(expected: true, actual: settings.ShouldUseOfflineCustomResponse(roleId: "Creator"));
            Assert.AreEqual(expected: true, actual: settings.ShouldUseOfflineCustomResponse(roleId: "Agent"));

            // Specific roles
            settings.ConfigureOffline(useCustomResponse: true, roles: "Creator,Agent");
            Assert.AreEqual(expected: true, actual: settings.ShouldUseOfflineCustomResponse(roleId: "Creator"));
            Assert.AreEqual(expected: true, actual: settings.ShouldUseOfflineCustomResponse(roleId: "Agent"));
            Assert.AreEqual(expected: false, actual: settings.ShouldUseOfflineCustomResponse(roleId: "Merchant"));

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void SetInstance_ShouldOverrideSingleton()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset.SetInstance(settings: settings);

            Assert.AreSame(expected: settings, actual: CoreAISettingsAsset.Instance);

            CoreAISettingsAsset.ResetInstance();
            Object.DestroyImmediate(obj: settings);
        }
    }
}
