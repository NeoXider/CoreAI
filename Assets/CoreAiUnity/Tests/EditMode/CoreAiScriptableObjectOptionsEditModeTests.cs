using System.Collections.Generic;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Prompts;
using CoreAI.Infrastructure.World;
using CoreAI.Presentation.AiDashboard;
using CoreAI.Unity;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class CoreAiScriptableObjectOptionsEditModeTests
    {
        [Test]
        public void CoreAiChatConfig_ToOptionsAndApplyOptions_PreservePortableValues()
        {
            CoreAiChatConfig asset = ScriptableObject.CreateInstance<CoreAiChatConfig>();
            try
            {
                asset.ApplyOptions(options: new CoreAiChatOptions
                {
                    RoleId = "RuntimeChat",
                    HeaderTitle = "Runtime title",
                    WelcomeMessage = "Welcome",
                    LoadPersistedChatOnStartup = false,
                    MaxPersistedMessagesForUi = 12,
                    EnableStreaming = false,
                    EnableStopGeneration = false,
                    ShowToolCallsInChat = true,
                    ShowClearButton = false,
                    TypingIndicatorText = "Thinking",
                    StreamingToolProgressHint = "Tool",
                    LongRequestHintFormat = "Wait {elapsed}",
                    UseFullscreenChat = true,
                    ChatWidth = 700,
                    ChatHeight = 800,
                    SendOnShiftEnter = true,
                    MaxMessageLength = 123,
                    EnableOpenChatKeyboardShortcut = false,
                    EnableEscapeChatShortcuts = false,
                    ErrorMessagePrefix = "Err: ",
                    TimeoutMessage = "Timeout",
                    NoResponseMessage = "Empty"
                });

                CoreAiChatOptions options = asset.ToOptions();

                Assert.AreEqual(expected: "RuntimeChat", actual: options.RoleId);
                Assert.AreEqual(expected: "Runtime title", actual: options.HeaderTitle);
                Assert.IsTrue(condition: options.ShowToolCallsInChat);
                Assert.IsFalse(condition: options.EnableStopGeneration);
                Assert.IsFalse(condition: options.ShowClearButton);
                Assert.IsTrue(condition: options.UseFullscreenChat);
                Assert.AreEqual(expected: 123, actual: options.MaxMessageLength);
                Assert.IsFalse(condition: options.EnableOpenChatKeyboardShortcut);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void CoreAISettingsAsset_ToOptionsAndApplyOptions_PreservePortableValues()
        {
            CoreAISettingsAsset asset = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                asset.ApplyOptions(options: new CoreAISettingsOptions
                {
                    MaxLuaRepairRetries = 5,
                    EnableMeaiDebugLogging = true,
                    LlmRequestTimeoutSeconds = 77f,
                    LlmResponseWaitTimeoutSeconds = 93f,
                    MaxLlmRequestRetries = 3,
                    MaxContextOverflowRetries = 2,
                    EnableHttpDebugLogging = true,
                    LogTokenUsage = false,
                    ContextWindowTokens = 16384,
                    UniversalSystemPromptPrefix = "Prefix",
                    ToolContractAdditionalInstructions = "Contract",
                    Temperature = 1.1f,
                    OverrideTemperature = true,
                    MaxToolCallRetries = 4,
                    EnableStreaming = false,
                    MaxTokens = 4096,
                    MaxToolResultChars = 99,
                    ToolResultWarnChars = 101,
                    AssumedContextWindowTokens = 8192,
                    DefaultToolTimeoutMs = 88,
                    MaxResponseChars = 77,
                    MaxToolCallRoundtrips = 6,
                    AiModsDefaultFolder = "AI/Made"
                });

                CoreAISettingsOptions options = asset.ToOptions();

                Assert.AreEqual(expected: 5, actual: options.MaxLuaRepairRetries);
                Assert.IsTrue(condition: options.EnableMeaiDebugLogging);
                Assert.AreEqual(expected: 77f, actual: options.LlmRequestTimeoutSeconds);
                Assert.AreEqual(expected: 93f, actual: options.LlmResponseWaitTimeoutSeconds);
                Assert.AreEqual(expected: 2, actual: options.MaxContextOverflowRetries);
                Assert.AreEqual(expected: 16384, actual: options.ContextWindowTokens);
                Assert.AreEqual(expected: "Prefix", actual: options.UniversalSystemPromptPrefix);
                Assert.AreEqual(expected: "Contract", actual: options.ToolContractAdditionalInstructions);
                Assert.AreEqual(expected: 1.1f, actual: options.Temperature);
                Assert.IsTrue(condition: options.OverrideTemperature);
                Assert.IsFalse(condition: options.EnableStreaming);
                Assert.AreEqual(expected: 4096, actual: options.MaxTokens);
                Assert.AreEqual(expected: 99, actual: options.MaxToolResultChars);
                Assert.AreEqual(expected: 101, actual: options.ToolResultWarnChars);
                Assert.AreEqual(expected: 8192, actual: options.AssumedContextWindowTokens);
                Assert.AreEqual(expected: 6, actual: options.MaxToolCallRoundtrips);
                Assert.AreEqual(expected: "AI/Made", actual: options.AiModsDefaultFolder);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void OpenAiHttpLlmSettings_OriginalRuntimeConfigurationSignatureForwardsValues()
        {
            System.Type[] parameterTypes =
            {
                typeof(bool), typeof(string), typeof(string), typeof(string),
                typeof(float), typeof(int), typeof(int), typeof(LlmExecutionMode), typeof(int), typeof(int)
            };
            MethodInfo method =
                typeof(OpenAiHttpLlmSettings).GetMethod(name: "SetRuntimeConfiguration", types: parameterTypes);
            Assert.IsNotNull(anObject: method,
                message: "Existing compiled callers require the original CLR signature.");
            foreach (ParameterInfo parameter in method.GetParameters())
                Assert.IsFalse(condition: parameter.IsOptional, message: parameter.Name);
            OpenAiHttpLlmSettings asset = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            try
            {
                method.Invoke(obj: asset, parameters: new object[]
                {
                    true, "https://legacy.test/v1", "key", "model",
                    0.8f, 41, 512, LlmExecutionMode.ClientLimited, 5, 2000
                });
                OpenAiHttpOptions options = asset.ToOptions();
                Assert.IsTrue(condition: options.UseOpenAiCompatibleHttp);
                Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: options.ExecutionMode);
                Assert.AreEqual(expected: "https://legacy.test/v1", actual: options.ApiBaseUrl);
                Assert.AreEqual(expected: "key", actual: options.ApiKey);
                Assert.AreEqual(expected: "model", actual: options.Model);
                Assert.AreEqual(expected: 0.8f, actual: options.Temperature);
                Assert.AreEqual(expected: 41, actual: options.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 512, actual: options.MaxTokens);
                Assert.AreEqual(expected: 5, actual: options.MaxRequestsPerSession);
                Assert.AreEqual(expected: 2000, actual: options.MaxPromptChars);
                Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: options.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.Auto, actual: options.ReasoningDialect);
                Assert.IsTrue(condition: options.OverrideTemperature);
                Assert.IsTrue(condition: options.OverrideMaxTokens);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void OpenAiHttpLlmSettings_ToOptionsAndApplyOptions_PreservePortableValues()
        {
            OpenAiHttpLlmSettings asset = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            try
            {
                asset.ApplyOptions(options: new OpenAiHttpOptions
                {
                    UseOpenAiCompatibleHttp = true,
                    ExecutionMode = LlmExecutionMode.ClientLimited,
                    ApiBaseUrl = "https://api.example.com/v1/",
                    ApiKey = "sk-test",
                    Model = "model-a",
                    Temperature = 0.7f,
                    OverrideTemperature = false,
                    OverrideMaxTokens = false,
                    ReasoningEffort = LlmReasoningEffort.High,
                    ReasoningDialect = LlmReasoningDialect.OpenRouter,
                    RequestTimeoutSeconds = 44,
                    ResponseWaitTimeoutSeconds = 0,
                    MaxTokens = 512,
                    MaxRequestsPerSession = 3,
                    MaxPromptChars = 900,
                    LogLlmInput = false,
                    LogLlmOutput = false,
                    EnableHttpDebugLogging = true
                });

                OpenAiHttpOptions options = asset.ToOptions();

                Assert.IsTrue(condition: options.UseOpenAiCompatibleHttp);
                Assert.AreEqual(expected: LlmExecutionMode.ClientLimited, actual: options.ExecutionMode);
                Assert.AreEqual(expected: "https://api.example.com/v1", actual: options.ApiBaseUrl);
                Assert.AreEqual(expected: "sk-test", actual: options.ApiKey);
                Assert.AreEqual(expected: "model-a", actual: options.Model);
                Assert.AreEqual(expected: 0.7f, actual: options.Temperature);
                Assert.IsFalse(condition: options.OverrideTemperature);
                Assert.IsNull(anObject: asset.TemperatureOverride);
                Assert.IsFalse(condition: options.OverrideMaxTokens);
                Assert.IsNull(anObject: asset.MaxTokensOverride);
                Assert.AreEqual(expected: LlmReasoningEffort.High, actual: options.ReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: options.ReasoningDialect);
                Assert.AreEqual(expected: 0, actual: options.ResponseWaitTimeoutSeconds);
                Assert.AreEqual(expected: 3, actual: options.MaxRequestsPerSession);
                Assert.AreEqual(expected: 900, actual: options.MaxPromptChars);
                Assert.IsTrue(condition: options.EnableHttpDebugLogging);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void GameLogSettingsAsset_ToOptions_PreservesLoggingRules()
        {
            GameLogSettingsAsset asset = ScriptableObject.CreateInstance<GameLogSettingsAsset>();
            try
            {
                asset.ApplyOptions(options: new GameLogSettingsOptions
                {
                    EnabledFeatures = GameLogFeature.Core,
                    MinimumLevel = GameLogLevel.Warning
                });

                GameLogSettingsOptions options = asset.ToOptions();

                Assert.IsFalse(condition: asset.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Info));
                Assert.IsTrue(condition: asset.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Warning));
                Assert.IsFalse(condition: options.ShouldLog(feature: GameLogFeature.Llm, level: GameLogLevel.Error));
                Assert.IsTrue(condition: options.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Error));
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void AiPermissionsAsset_ToOptionsAndApplyOptions_PreserveFlags()
        {
            AiPermissionsAsset asset = ScriptableObject.CreateInstance<AiPermissionsAsset>();
            try
            {
                asset.ApplyOptions(options: new AiPermissionsOptions
                {
                    AllowCreator = false,
                    AllowAnalyzer = true,
                    AllowCoreMechanic = false
                });

                AiPermissionsOptions options = asset.ToOptions();

                Assert.IsFalse(condition: options.AllowCreator);
                Assert.IsTrue(condition: options.AllowAnalyzer);
                Assert.IsFalse(condition: options.AllowCoreMechanic);
                Assert.IsInstanceOf<IAiPermissions>(actual: asset);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void LlmRoutingManifest_ToOptions_BuildsPortableRouteTable()
        {
            LlmRoutingManifest manifest = ScriptableObject.CreateInstance<LlmRoutingManifest>();
            OpenAiHttpLlmSettings http = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            try
            {
                http.ApplyOptions(options: new OpenAiHttpOptions
                {
                    UseOpenAiCompatibleHttp = true,
                    ExecutionMode = LlmExecutionMode.ServerManagedApi,
                    Model = "route-model"
                });
                SetField(target: manifest, fieldName: "profiles", value: new List<LlmBackendProfileEntry>
                {
                    new()
                    {
                        profileId = "chat",
                        kind = LlmBackendKind.ServerManagedApi,
                        httpSettings = http,
                        contextWindowTokens = 4096
                    }
                });
                SetField(target: manifest, fieldName: "routes", value: new List<LlmRoleRouteEntry>
                {
                    new() { rolePattern = "SmartChat", profileId = "chat", sortOrder = 1 }
                });

                LlmRouteTable table = manifest.ToOptions();

                Assert.AreEqual(expected: 1, actual: table.Profiles.Count);
                Assert.AreEqual(expected: "chat", actual: table.Profiles[index: 0].ProfileId);
                Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: table.Profiles[index: 0].Mode);
                Assert.AreEqual(expected: "route-model", actual: table.Profiles[index: 0].Model);
                Assert.AreEqual(expected: 1, actual: table.Rules.Count);
                Assert.AreEqual(expected: "SmartChat", actual: table.Rules[index: 0].RolePattern);
            }
            finally
            {
                Object.DestroyImmediate(obj: http);
                Object.DestroyImmediate(obj: manifest);
            }
        }

        [Test]
        public void AgentPromptsManifest_ToDefinition_ReadsTextAssetContents()
        {
            AgentPromptsManifest manifest = ScriptableObject.CreateInstance<AgentPromptsManifest>();
            try
            {
                manifest.roleOverrides.Add(item: new AgentPromptsManifest.Entry
                {
                    roleId = "Teacher",
                    systemPrompt = new TextAsset(text: "System prompt"),
                    userPromptTemplate = new TextAsset(text: "User {hint}"),
                    overrideUniversalPrefix = true
                });

                AgentPromptsDefinition definition = manifest.ToDefinition();

                Assert.AreEqual(expected: 1, actual: definition.RoleOverrides.Count);
                Assert.AreEqual(expected: "Teacher", actual: definition.RoleOverrides[index: 0].RoleId);
                Assert.AreEqual(expected: "System prompt", actual: definition.RoleOverrides[index: 0].SystemPrompt);
                Assert.AreEqual(expected: "User {hint}", actual: definition.RoleOverrides[index: 0].UserPromptTemplate);
                Assert.IsTrue(condition: definition.RoleOverrides[index: 0].OverrideUniversalPrefix);
            }
            finally
            {
                Object.DestroyImmediate(obj: manifest);
            }
        }

        [Test]
        public void SkillSetAsset_ToSkillDefinition_BuildsPortableSkill()
        {
            SkillSetAsset asset = ScriptableObject.CreateInstance<SkillSetAsset>();
            try
            {
                asset.ApplyDefinition(definition: new SkillSetDefinition
                {
                    Name = "Crafting",
                    Description = "Craft items",
                    Instructions = "Use crafting tools"
                });

                SkillSetDefinition definition = asset.ToSkillDefinition();
                SkillSet skill = definition.BuildSkillSet();

                Assert.AreEqual(expected: "Crafting", actual: definition.Name);
                Assert.AreEqual(expected: "Craft items", actual: definition.Description);
                Assert.AreEqual(expected: "Use crafting tools", actual: definition.Instructions);
                Assert.AreEqual(expected: "Crafting", actual: skill.Name);

                asset.ApplyDefinition(definition: new SkillSetDefinition
                {
                    Name = "CraftingV2",
                    Description = "Updated craft items",
                    Instructions = "Use updated crafting tools"
                });
                SkillSetDefinition updated = asset.ToSkillDefinition();

                Assert.AreEqual(expected: "CraftingV2", actual: updated.Name);
                Assert.AreEqual(expected: "Updated craft items", actual: updated.Description);
                Assert.AreEqual(expected: "Use updated crafting tools", actual: updated.Instructions);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void CoreAiPrefabRegistryAsset_ImplementsRegistryContract()
        {
            CoreAiPrefabRegistryAsset asset = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                Assert.IsInstanceOf<ICoreAiPrefabRegistry>(actual: asset);
                Assert.IsFalse(condition: ((ICoreAiPrefabRegistry)asset).TryResolve(keyOrName: "missing",
                    prefab: out GameObject prefab));
                Assert.IsNull(anObject: prefab);
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        /// <summary>
        /// 0 is a VALID setting on the global asset and means "unlimited" — it must survive round-trips
        /// (SetMaxToolCallRoundtrips, ApplyOptions/ToOptions) and NOT be silently clamped back to the
        /// default. This pins the cross-layer semantics promised by ICoreAISettings ("0 = disable the cap").
        /// </summary>
        [Test]
        public void MaxToolCallRoundtrips_Zero_IsPreservedAsUnlimited()
        {
            CoreAISettingsAsset asset = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                asset.SetMaxToolCallRoundtrips(value: 0);
                Assert.AreEqual(expected: 0, actual: asset.MaxToolCallRoundtrips,
                    message: "0 must be kept as unlimited, not clamped to the default");

                // A negative (corrupt) value DOES fall back to the default 0.
                asset.SetMaxToolCallRoundtrips(value: -5);
                Assert.AreEqual(expected: 0, actual: asset.MaxToolCallRoundtrips,
                    message: "A negative value resets to the default (0)");

                // ApplyOptions(0) must also preserve unlimited through the portable options bridge.
                asset.ApplyOptions(options: new CoreAISettingsOptions { MaxToolCallRoundtrips = 0 });
                Assert.AreEqual(expected: 0, actual: asset.MaxToolCallRoundtrips,
                    message: "ApplyOptions(0) must keep unlimited");
            }
            finally
            {
                Object.DestroyImmediate(obj: asset);
            }
        }

        private static void SetField(object target, string fieldName, object value)
        {
            FieldInfo field = target.GetType()
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(anObject: field, message: fieldName);
            field.SetValue(obj: target, value: value);
        }
    }
}
