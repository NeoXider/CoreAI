using System;
using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage proving that filtered entries never reach the sink, that the unconfigured
    /// defaults stay usable, and that <see cref="GameLogFilter"/> retunes logging while the game runs.
    /// </summary>
    [TestFixture]
    public sealed class GameLogFilteringEditModeTests
    {
        private GameLogSettingsOptions _savedFilter;

        [SetUp]
        public void SetUp()
        {
            _savedFilter = GameLogFilter.Snapshot();
        }

        [TearDown]
        public void TearDown()
        {
            GameLogFilter.UseAuthoredSettings(authored: _savedFilter);
        }

        #region Feature Mask Arithmetic

        [Test]
        public void AllBuiltIn_ContainsMetrics()
        {
            Assert.AreEqual(expected: 63, actual: (int)GameLogFeature.AllBuiltIn,
                message: "Core|Composition|MessagePipe|ExampleRoguelite|Llm|Metrics = 1+2+4+8+16+32");
            Assert.IsTrue(condition: (GameLogFeature.AllBuiltIn & GameLogFeature.Metrics) != 0);
        }

        [Test]
        public void All_ContainsEveryDeclaredCategory()
        {
            Assert.AreEqual(expected: 831, actual: (int)GameLogFeature.All,
                message: "AllBuiltIn(63) | CustomA(256) | CustomB(512)");

            foreach (GameLogFeature feature in Enum.GetValues(enumType: typeof(GameLogFeature)))
                Assert.AreEqual(expected: feature, actual: GameLogFeature.All & feature,
                    message: $"{feature} is not covered by GameLogFeature.All");
        }

        [Test]
        public void NewAsset_DefaultsToEveryCategory()
        {
            GameLogSettingsAsset asset = ScriptableObject.CreateInstance<GameLogSettingsAsset>();
            try
            {
                GameLogSettingsOptions options = asset.ToOptions();
                Assert.AreEqual(expected: GameLogFeature.All, actual: options.EnabledFeatures);
                Assert.IsTrue(condition: options.IncludeCoreAiPrefix);
                Assert.IsTrue(condition: options.IncludeFeaturePrefix);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: asset);
            }
        }

        #endregion

        #region Filtered Entries Never Reach The Sink

        [Test]
        public void Info_BelowMinimumLevel_NeverReachesSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink,
                settings: Settings(features: GameLogFeature.All, minimumLevel: GameLogLevel.Warning));

            logger.LogInfo(feature: GameLogFeature.Core, message: "info");
            logger.LogDebug(feature: GameLogFeature.Core, message: "debug");

            Assert.IsEmpty(collection: sink.Entries);
        }

        [Test]
        public void Warning_AtMinimumLevel_ReachesSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink,
                settings: Settings(features: GameLogFeature.All, minimumLevel: GameLogLevel.Warning));

            logger.LogWarning(feature: GameLogFeature.Core, message: "warning");

            Assert.AreEqual(expected: 1, actual: sink.Entries.Count);
            Assert.AreEqual(expected: GameLogLevel.Warning, actual: sink.Entries[index: 0].Level);
            StringAssert.Contains(expected: "warning", actual: sink.Entries[index: 0].Message);
        }

        [Test]
        public void Error_OnDisabledCategory_NeverReachesSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink,
                settings: Settings(features: GameLogFeature.Core, minimumLevel: GameLogLevel.Debug));

            logger.LogError(feature: GameLogFeature.Llm, message: "llm error");

            Assert.IsEmpty(collection: sink.Entries,
                message: "An error on a disabled category must be dropped before the sink");
        }

        [Test]
        public void LevelAndCategory_Combined_OnlyMatchingEntryReachesSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink,
                settings: Settings(features: GameLogFeature.Llm, minimumLevel: GameLogLevel.Warning));

            logger.LogInfo(feature: GameLogFeature.Llm, message: "right category, level too low");
            logger.LogWarning(feature: GameLogFeature.Core, message: "right level, wrong category");
            logger.LogWarning(feature: GameLogFeature.Llm, message: "kept");

            Assert.AreEqual(expected: 1, actual: sink.Entries.Count);
            StringAssert.Contains(expected: "kept", actual: sink.Entries[index: 0].Message);
        }

        [Test]
        public void NoneCategory_NeverReachesSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink,
                settings: Settings(features: GameLogFeature.All, minimumLevel: GameLogLevel.Debug));

            logger.LogError(feature: GameLogFeature.None, message: "unattributed");

            Assert.IsEmpty(collection: sink.Entries);
        }

        [Test]
        public void Metrics_WithAllCategoriesEnabled_ReachesSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink,
                settings: Settings(features: GameLogFeature.All, minimumLevel: GameLogLevel.Debug));

            logger.LogInfo(feature: GameLogFeature.Metrics, message: "metrics entry");

            Assert.AreEqual(expected: 1, actual: sink.Entries.Count,
                message: "GameLogFeature.All must not silently mute Metrics");
        }

        #endregion

        #region Defaults Without An Assigned Asset

        [Test]
        public void DefaultSettings_KeepInfo_AndRespectCategories()
        {
            DefaultGameLogSettings defaults = new();

            Assert.IsTrue(condition: defaults.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Info));
            Assert.IsTrue(condition: defaults.ShouldLog(feature: GameLogFeature.Metrics, level: GameLogLevel.Info));
            Assert.IsFalse(condition: defaults.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Debug));
            Assert.IsFalse(condition: defaults.ShouldLog(feature: GameLogFeature.None, level: GameLogLevel.Error));
        }

        [Test]
        public void DefaultSettings_DeliverInfoToSink()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink, settings: new DefaultGameLogSettings());

            logger.LogInfo(feature: GameLogFeature.Llm, message: "default info");
            logger.LogDebug(feature: GameLogFeature.Llm, message: "default debug");

            Assert.AreEqual(expected: 1, actual: sink.Entries.Count);
            Assert.AreEqual(expected: GameLogLevel.Info, actual: sink.Entries[index: 0].Level);
        }

        #endregion

        #region Final Output Formatting

        [TestCase(arg1: true, arg2: true, arg3: "[CoreAI] [Core] ")]
        [TestCase(arg1: true, arg2: false, arg3: "[CoreAI] ")]
        [TestCase(arg1: false, arg2: true, arg3: "[Core] ")]
        [TestCase(arg1: false, arg2: false, arg3: "")]
        public void PrefixOptions_WriteExpectedFinalUnityMessage(
            bool includeCoreAiPrefix,
            bool includeFeaturePrefix,
            string expectedPrefix)
        {
            string token = "coreai-prefix-probe-" + Guid.NewGuid().ToString(format: "N");
            string captured = null;
            GameLogSettingsOptions settings = new()
            {
                EnabledFeatures = GameLogFeature.All,
                MinimumLevel = GameLogLevel.Debug,
                IncludeCoreAiPrefix = includeCoreAiPrefix,
                IncludeFeaturePrefix = includeFeaturePrefix
            };

            void Handler(string condition, string stackTrace, LogType type)
            {
                if (condition != null && condition.Contains(value: token)) captured = condition;
            }

            Application.logMessageReceived += Handler;
            try
            {
                FilteringGameLogger logger = new(sink: new UnityGameLogSink(settings: settings), settings: settings);
                logger.LogInfo(feature: GameLogFeature.Core, message: token);

                Assert.AreEqual(expected: expectedPrefix + token, actual: captured);
            }
            finally
            {
                Application.logMessageReceived -= Handler;
            }
        }

        #endregion

        #region Runtime Filter API

        [Test]
        public void GameLogFilter_MinimumLevel_RetunesALiveLogger()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink, settings: GameLogFilter.Settings);
            GameLogFilter.UseAuthoredSettings(authored: new GameLogSettingsOptions
            {
                EnabledFeatures = GameLogFeature.All,
                MinimumLevel = GameLogLevel.Debug
            });

            logger.LogDebug(feature: GameLogFeature.Core, message: "before");
            GameLogFilter.MinimumLevel = GameLogLevel.Error;
            logger.LogDebug(feature: GameLogFeature.Core, message: "after");

            Assert.AreEqual(expected: 1, actual: sink.Entries.Count);
            StringAssert.Contains(expected: "before", actual: sink.Entries[index: 0].Message);
        }

        [Test]
        public void GameLogFilter_SetFeatureEnabled_TogglesOneCategoryOnly()
        {
            FakeGameLogSink sink = new();
            FilteringGameLogger logger = new(sink: sink, settings: GameLogFilter.Settings);
            GameLogFilter.UseAuthoredSettings(authored: new GameLogSettingsOptions
            {
                EnabledFeatures = GameLogFeature.All,
                MinimumLevel = GameLogLevel.Debug
            });

            GameLogFilter.SetFeatureEnabled(feature: GameLogFeature.Llm, enabled: false);

            Assert.IsFalse(condition: GameLogFilter.IsFeatureEnabled(feature: GameLogFeature.Llm));
            Assert.IsTrue(condition: GameLogFilter.IsFeatureEnabled(feature: GameLogFeature.Core));

            logger.LogError(feature: GameLogFeature.Llm, message: "muted");
            logger.LogError(feature: GameLogFeature.Core, message: "kept");

            Assert.AreEqual(expected: 1, actual: sink.Entries.Count);
            StringAssert.Contains(expected: "kept", actual: sink.Entries[index: 0].Message);

            GameLogFilter.SetFeatureEnabled(feature: GameLogFeature.Llm, enabled: true);
            logger.LogError(feature: GameLogFeature.Llm, message: "unmuted");

            Assert.AreEqual(expected: 2, actual: sink.Entries.Count);
        }

        [Test]
        public void GameLogFilter_EnabledFeatures_ReplacesTheWholeMask()
        {
            GameLogFilter.UseAuthoredSettings(authored: new GameLogSettingsOptions
            {
                EnabledFeatures = GameLogFeature.All,
                MinimumLevel = GameLogLevel.Debug
            });

            GameLogFilter.EnabledFeatures = GameLogFeature.Llm | GameLogFeature.Metrics;

            Assert.AreEqual(expected: GameLogFeature.Llm | GameLogFeature.Metrics,
                actual: GameLogFilter.EnabledFeatures);
            Assert.IsFalse(
                condition: GameLogFilter.Settings.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Error));
            Assert.IsTrue(condition: GameLogFilter.Settings.ShouldLog(feature: GameLogFeature.Metrics,
                level: GameLogLevel.Debug));
        }

        [Test]
        public void GameLogFilter_ResetToAuthored_DiscardsRuntimeEdits()
        {
            GameLogFilter.UseAuthoredSettings(authored: new GameLogSettingsOptions
            {
                EnabledFeatures = GameLogFeature.Core | GameLogFeature.Llm,
                MinimumLevel = GameLogLevel.Warning
            });

            GameLogFilter.EnabledFeatures = GameLogFeature.None;
            GameLogFilter.MinimumLevel = GameLogLevel.Error;
            GameLogFilter.ResetToAuthored();

            Assert.AreEqual(expected: GameLogFeature.Core | GameLogFeature.Llm, actual: GameLogFilter.EnabledFeatures);
            Assert.AreEqual(expected: GameLogLevel.Warning, actual: GameLogFilter.MinimumLevel);
        }

        [Test]
        public void GameLogFilter_AlsoDrivesTheUnscopedFallbackLogger()
        {
            string token = "coreai-filter-probe-" + Guid.NewGuid().ToString(format: "N");
            List<string> captured = new();

            void Handler(string condition, string stackTrace, LogType type)
            {
                if (condition != null && condition.Contains(value: token)) captured.Add(item: condition);
            }

            Application.logMessageReceived += Handler;
            try
            {
                GameLogFilter.UseAuthoredSettings(authored: new GameLogSettingsOptions
                {
                    EnabledFeatures = GameLogFeature.All,
                    MinimumLevel = GameLogLevel.Error
                });
                GameLoggerUnscopedFallback.Instance.LogInfo(feature: GameLogFeature.Core, message: token + " muted");

                Assert.IsEmpty(collection: captured,
                    message: "The unscoped fallback logger must honour the runtime filter");

                GameLogFilter.MinimumLevel = GameLogLevel.Info;
                GameLoggerUnscopedFallback.Instance.LogInfo(feature: GameLogFeature.Core, message: token + " audible");

                Assert.AreEqual(expected: 1, actual: captured.Count);
            }
            finally
            {
                Application.logMessageReceived -= Handler;
            }
        }

        #endregion

        #region Asset Migration

        [Test]
        public void Migration_LegacyVersionAndLegacyPreset_WidensToAllBuiltIn()
        {
            const GameLogFeature legacyBeforeLlm = GameLogFeature.Core | GameLogFeature.Composition |
                                                   GameLogFeature.MessagePipe | GameLogFeature.ExampleRoguelite;
            const GameLogFeature legacyBeforeMetrics = legacyBeforeLlm | GameLogFeature.Llm;

            Assert.IsTrue(condition: GameLogSettingsAsset.TryMigrateFeatures(version: 0, features: legacyBeforeLlm,
                migrated: out GameLogFeature fromOldest));
            Assert.AreEqual(expected: GameLogFeature.AllBuiltIn, actual: fromOldest);

            Assert.IsTrue(
                condition: GameLogSettingsAsset.TryMigrateFeatures(version: 0, features: legacyBeforeMetrics,
                    migrated: out GameLogFeature fromRecent));
            Assert.AreEqual(expected: GameLogFeature.AllBuiltIn, actual: fromRecent);
        }

        [Test]
        public void Migration_CurrentVersion_KeepsEverythingExceptLlmAndMetrics()
        {
            const GameLogFeature deliberate = GameLogFeature.Core | GameLogFeature.Composition |
                                              GameLogFeature.MessagePipe | GameLogFeature.ExampleRoguelite;

            Assert.IsFalse(
                condition: GameLogSettingsAsset.TryMigrateFeatures(version: 1, features: deliberate,
                    migrated: out GameLogFeature unchanged),
                message: "A migrated asset must keep a deliberate selection that looks like an old preset");
            Assert.AreEqual(expected: deliberate, actual: unchanged);
        }

        [Test]
        public void Migration_LegacyVersionAndCustomMask_LeavesTheMaskAlone()
        {
            const GameLogFeature custom = GameLogFeature.Core | GameLogFeature.Metrics;

            Assert.IsFalse(condition: GameLogSettingsAsset.TryMigrateFeatures(version: 0, features: custom,
                migrated: out GameLogFeature unchanged));
            Assert.AreEqual(expected: custom, actual: unchanged);
        }

        [Test]
        public void Asset_RoundTripsAMaskWithoutLlmAndMetrics()
        {
            const GameLogFeature deliberate = GameLogFeature.Core | GameLogFeature.Composition |
                                              GameLogFeature.MessagePipe | GameLogFeature.ExampleRoguelite;
            GameLogSettingsAsset asset = ScriptableObject.CreateInstance<GameLogSettingsAsset>();
            try
            {
                asset.ApplyOptions(options: new GameLogSettingsOptions
                {
                    EnabledFeatures = deliberate,
                    MinimumLevel = GameLogLevel.Info
                });

                Assert.AreEqual(expected: deliberate, actual: asset.ToOptions().EnabledFeatures);
                Assert.IsFalse(condition: asset.ShouldLog(feature: GameLogFeature.Llm, level: GameLogLevel.Error));
                Assert.IsTrue(condition: asset.ShouldLog(feature: GameLogFeature.Core, level: GameLogLevel.Info));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: asset);
            }
        }

        #endregion

        #region Helpers

        private static RuntimeGameLogSettings Settings(GameLogFeature features, GameLogLevel minimumLevel)
        {
            return new RuntimeGameLogSettings(enabledFeatures: features, minimumLevel: minimumLevel);
        }

        /// <summary>Sink that records everything the filter let through.</summary>
        private sealed class FakeGameLogSink : IGameLogSink
        {
            public readonly List<(GameLogLevel Level, string Message)> Entries = new();

            public void Write(GameLogLevel level, string message, UnityEngine.Object context = null)
            {
                Entries.Add(item: (level, message));
            }
        }

        #endregion
    }
}
