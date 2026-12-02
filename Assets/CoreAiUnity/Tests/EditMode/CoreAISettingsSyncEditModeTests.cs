using System.Reflection;
using CoreAI.Ai;
using NUnit.Framework;
using UnityEngine;
using CoreAI.Composition;
using VContainer;
using CoreAI.Infrastructure.Llm;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CoreAISettings"/> static proxy delegation
    /// to the DI-registered <see cref="ICoreAISettings"/> instance.
    /// </summary>
    public sealed class CoreAISettingsSyncEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = null;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = null;
        }

        [Test]
        public void Instance_Delegation_ReadsFromAsset()
        {
            // Arrange test settings.
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ApplyOptions(options: new CoreAISettingsOptions
            {
                MaxLuaRepairRetries = 99,
                MaxToolCallRetries = 77,
                MaxContextOverflowRetries = 2,
                EnableMeaiDebugLogging = true,
                ContextWindowTokens = 12345,
                UniversalSystemPromptPrefix = "TEST PREFIX",
                Temperature = 0.99f,
                OverrideTemperature = true,
                EnableTokenCalibration = false,
                EnableContextPruning = false,
                EnableConversationHistorySummarization = false,
                ConversationCompactionFallback = ConversationCompactionFallback.None,
                ConversationCompactionRoutingProfileId = "summaries",
                LogToolCalls = false,
                LogToolCallArguments = false,
                LogToolCallResults = false,
                LogMeaiToolCallingSteps = false
            });

            // Act: set Instance.
            CoreAISettings.Instance = settings;

            // Assert: static properties delegate to Instance.
            Assert.AreEqual(expected: 99, actual: CoreAISettings.MaxLuaRepairRetries);
            Assert.AreEqual(expected: 77, actual: CoreAISettings.MaxToolCallRetries);
            Assert.AreEqual(expected: 2, actual: CoreAISettings.MaxContextOverflowRetries);
            Assert.AreEqual(expected: true, actual: CoreAISettings.EnableMeaiDebugLogging);
            Assert.AreEqual(expected: 12345, actual: CoreAISettings.ContextWindowTokens);
            Assert.AreEqual(expected: "TEST PREFIX", actual: CoreAISettings.UniversalSystemPromptPrefix);
            Assert.AreEqual(expected: 0.99f, actual: CoreAISettings.Temperature);
            Assert.IsTrue(condition: CoreAISettings.OverrideTemperature);
            Assert.IsFalse(condition: CoreAISettings.EnableTokenCalibration);
            Assert.IsFalse(condition: CoreAISettings.EnableContextPruning);
            Assert.IsFalse(condition: CoreAISettings.EnableConversationHistorySummarization);
            Assert.AreEqual(expected: ConversationCompactionFallback.None,
                actual: CoreAISettings.ConversationCompactionFallback);
            Assert.AreEqual(expected: "summaries", actual: CoreAISettings.ConversationCompactionRoutingProfileId);
            Assert.AreEqual(expected: false, actual: CoreAISettings.LogToolCalls);
            Assert.AreEqual(expected: false, actual: CoreAISettings.LogToolCallArguments);
            Assert.AreEqual(expected: false, actual: CoreAISettings.LogToolCallResults);
            Assert.AreEqual(expected: false, actual: CoreAISettings.LogMeaiToolCallingSteps);

            // Cleanup
            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void Override_TakesPrecedenceOverInstance()
        {
            // Arrange settings with MaxLuaRepairRetries = 99.
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ApplyOptions(options: new CoreAISettingsOptions
            {
                MaxLuaRepairRetries = 99
            });
            CoreAISettings.Instance = settings;

            // Act: local override.
            CoreAISettings.MaxLuaRepairRetries = 5;

            // Assert: override wins.
            Assert.AreEqual(expected: 5, actual: CoreAISettings.MaxLuaRepairRetries);

            // Cleanup
            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void ResetOverrides_RestoresInstanceDelegation()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ApplyOptions(options: new CoreAISettingsOptions
            {
                MaxLuaRepairRetries = 42
            });
            CoreAISettings.Instance = settings;

            // Set override
            CoreAISettings.MaxLuaRepairRetries = 999;
            Assert.AreEqual(expected: 999, actual: CoreAISettings.MaxLuaRepairRetries);

            // Reset
            CoreAISettings.ResetOverrides();
            Assert.AreEqual(expected: 42, actual: CoreAISettings.MaxLuaRepairRetries);

            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void NoInstance_UsesDefaults()
        {
            // Without Instance, defaults are used.
            Assert.AreEqual(expected: 3, actual: CoreAISettings.MaxLuaRepairRetries);
            Assert.AreEqual(expected: 3, actual: CoreAISettings.MaxContextOverflowRetries);
            Assert.AreEqual(expected: 0.1f, actual: CoreAISettings.Temperature);
            Assert.IsFalse(condition: CoreAISettings.OverrideTemperature);
            Assert.IsTrue(condition: CoreAISettings.EnableTokenCalibration);
            Assert.IsTrue(condition: CoreAISettings.EnableContextPruning);
            Assert.IsTrue(condition: CoreAISettings.EnableConversationHistorySummarization);
            Assert.AreEqual(expected: ConversationCompactionFallback.DropOldest,
                actual: CoreAISettings.ConversationCompactionFallback);
            Assert.AreEqual(expected: false, actual: CoreAISettings.EnableMeaiDebugLogging);
            Assert.AreEqual(expected: CoreAISettings.DefaultContextWindowTokens,
                actual: CoreAISettings.ContextWindowTokens);
        }

        [Test]
        public void Configure_SetsInstance_OnLifetimeScope()
        {
            // Arrange
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ApplyOptions(options: new CoreAISettingsOptions
            {
                MaxLuaRepairRetries = 99,
                Temperature = 0.99f
            });

            GameObject go = new(name: "TestScope");
            CoreAILifetimeScope scope = go.AddComponent<CoreAILifetimeScope>();
            typeof(CoreAILifetimeScope)
                .GetField(name: "coreAiSettings",
                    bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(obj: scope, value: settings);

            ContainerBuilder builder = new();
            MethodInfo configureMethod = typeof(CoreAILifetimeScope).GetMethod(name: "Configure",
                bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);

            // Act
            configureMethod.Invoke(obj: scope, parameters: new object[] { builder });

            // Instance should be assigned.
            Assert.AreSame(expected: settings, actual: CoreAISettings.Instance);
            Assert.AreEqual(expected: 99, actual: CoreAISettings.MaxLuaRepairRetries);
            Assert.AreEqual(expected: 0.99f, actual: CoreAISettings.Temperature);

            // Cleanup
            Object.DestroyImmediate(obj: go);
            Object.DestroyImmediate(obj: settings);
        }
    }
}
