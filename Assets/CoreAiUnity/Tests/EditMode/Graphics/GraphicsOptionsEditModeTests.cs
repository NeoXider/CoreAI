using System;
using System.Collections.Generic;
using CoreAI.Look;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Engine-free contract of the player's graphics options: preset table, override layering, the JSON
    /// file contract and the options service. Linked into the portable suite, so it must never touch
    /// UnityEngine.
    /// </summary>
    public sealed class GraphicsOptionsEditModeTests
    {
        [Test]
        public void NoChoice_ResolvesToThePlatformDefaultPreset()
        {
            ResolvedGraphicsOptions desktop =
                GraphicsOptionsResolver.Resolve(options: GraphicsOptions.Default,
                    platformDefault: GraphicsQualityPreset.High);
            ResolvedGraphicsOptions web =
                GraphicsOptionsResolver.Resolve(options: GraphicsOptions.Default,
                    platformDefault: GraphicsQualityPreset.Medium);

            Assert.AreEqual(expected: GraphicsOptionsResolver.PresetValues(preset: GraphicsQualityPreset.High),
                actual: desktop);
            Assert.AreEqual(expected: GraphicsOptionsResolver.PresetValues(preset: GraphicsQualityPreset.Medium),
                actual: web);
            Assert.IsTrue(condition: desktop.PostProcessing, message: "post-processing is on by default on desktop");
            Assert.IsTrue(condition: web.PostProcessing,
                message: "post-processing is on by default on WebGL and mobile");
            Assert.AreEqual(expected: GraphicsAntiAliasing.Smaa, actual: desktop.AntiAliasing);
            Assert.AreEqual(expected: GraphicsAntiAliasing.Fxaa, actual: web.AntiAliasing);
        }

        [Test]
        public void ChosenPreset_BeatsThePlatformDefault()
        {
            ResolvedGraphicsOptions resolved = GraphicsOptionsResolver.Resolve(
                options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low),
                platformDefault: GraphicsQualityPreset.High);

            Assert.AreEqual(expected: GraphicsQualityPreset.Low, actual: resolved.Preset);
            Assert.IsFalse(condition: resolved.PostProcessing);
            Assert.AreEqual(expected: GraphicsShadowQuality.Hard, actual: resolved.Shadows);
            Assert.AreEqual(expected: 0.75f, actual: resolved.RenderScale);
        }

        [Test]
        public void Overrides_AreLayeredOnThePreset_AndOnlyThem()
        {
            GraphicsOptions options = new(preset: GraphicsQualityPreset.High, postProcessing: false,
                shadows: GraphicsShadowQuality.Off, fog: false);

            ResolvedGraphicsOptions resolved =
                GraphicsOptionsResolver.Resolve(options: options, platformDefault: GraphicsQualityPreset.Medium);

            Assert.IsFalse(condition: resolved.PostProcessing);
            Assert.AreEqual(expected: GraphicsShadowQuality.Off, actual: resolved.Shadows);
            Assert.IsFalse(condition: resolved.Fog);
            Assert.AreEqual(expected: GraphicsAntiAliasing.Smaa, actual: resolved.AntiAliasing,
                message: "not overridden: from High");
            Assert.IsTrue(condition: resolved.Sky, message: "not overridden: from High");
            Assert.AreEqual(expected: 1f, actual: resolved.RenderScale, message: "not overridden: from High");
        }

        [Test]
        public void UndefinedPresetOrValues_FallBackInsteadOfThrowing()
        {
            GraphicsOptions options = new(preset: (GraphicsQualityPreset)99, shadows: (GraphicsShadowQuality)7,
                antiAliasing: (GraphicsAntiAliasing)(-1));

            ResolvedGraphicsOptions resolved =
                GraphicsOptionsResolver.Resolve(options: options, platformDefault: GraphicsQualityPreset.High);
            ResolvedGraphicsOptions badPlatform =
                GraphicsOptionsResolver.Resolve(options: GraphicsOptions.Default,
                    platformDefault: (GraphicsQualityPreset)42);

            Assert.AreEqual(expected: GraphicsOptionsResolver.PresetValues(preset: GraphicsQualityPreset.High),
                actual: resolved);
            Assert.AreEqual(expected: GraphicsOptionsResolver.FallbackPreset, actual: badPlatform.Preset);
        }

        [Test]
        public void RenderScale_IsClampedIntoTheSupportedRange()
        {
            Assert.AreEqual(expected: GraphicsOptionsResolver.MinimumRenderScale,
                actual: Resolve(renderScale: 0.1f).RenderScale);
            Assert.AreEqual(expected: GraphicsOptionsResolver.MaximumRenderScale,
                actual: Resolve(renderScale: 3f).RenderScale);
            Assert.AreEqual(expected: 1f, actual: Resolve(renderScale: float.NaN).RenderScale,
                message: "NaN keeps the preset value");
            Assert.AreEqual(expected: 0.8f, actual: Resolve(renderScale: 0.8f).RenderScale,
                message: "an in-range value is kept as is");
        }

        [Test]
        public void TerrainChoices_RoundTripSurvivePresetIndependentCopiesAndClamp()
        {
            GraphicsOptions options = GraphicsOptions.Default.WithCutoutLeaves(value: true)
                .WithTerrainMeshBudgetMegabytes(value: 96).WithFog(value: false);
            Assert.AreEqual(expected: true, actual: options.CutoutLeaves);
            Assert.AreEqual(expected: 96, actual: options.TerrainMeshBudgetMegabytes);
            Assert.IsTrue(condition: options.HasOverrides, message: "Fog is an override.");
            Assert.IsFalse(condition: GraphicsOptions.Default.WithCutoutLeaves(value: true).HasOverrides,
                message: "The terrain choices are not preset overrides.");
            Assert.AreEqual(expected: true, actual: options.WithShadows(value: GraphicsShadowQuality.Off).CutoutLeaves,
                message: "Every copy carries the terrain choices.");
            Assert.AreNotEqual(expected: options, actual: options.WithCutoutLeaves(value: null));

            string json = GraphicsOptionsJson.Serialize(options: options);
            StringAssert.Contains(expected: "\"cutoutLeaves\": true", actual: json);
            StringAssert.Contains(expected: "\"terrainMeshBudgetMegabytes\": 96", actual: json);
            Assert.IsTrue(condition: GraphicsOptionsJson.TryDeserialize(json: json, options: out GraphicsOptions read,
                error: out string error), message: error);
            Assert.AreEqual(expected: options, actual: read);
            Assert.IsFalse(condition: GraphicsOptionsJson.TryDeserialize(
                json: "{ \"schemaVersion\": 1, \"terrainMeshBudgetMegabytes\": 1.5 }", options: out _, error: out _),
                message: "Mesh memory is a whole number of megabytes.");

            Assert.IsFalse(condition: GraphicsOptionsResolver.ResolveCutoutLeaves(value: null), message: "Solid by default.");
            Assert.AreEqual(expected: 0, actual: GraphicsOptionsResolver.ResolveTerrainMeshBudgetMegabytes(value: null));
            Assert.AreEqual(expected: 0, actual: GraphicsOptionsResolver.ResolveTerrainMeshBudgetMegabytes(value: -5));
            Assert.AreEqual(expected: GraphicsOptionsResolver.MaximumTerrainMeshBudgetMegabytes,
                actual: GraphicsOptionsResolver.ResolveTerrainMeshBudgetMegabytes(value: int.MaxValue));
        }

        [Test]
        public void LeafSway_IsOnByDefault_RoundTrips_AndSurvivesCopiesPresetsAndARestart()
        {
            Assert.IsTrue(condition: GraphicsOptionsResolver.ResolveLeafSway(value: null), message: "On by default.");
            Assert.IsTrue(condition: GraphicsOptionsResolver.DefaultLeafSway);
            Assert.IsFalse(condition: GraphicsOptionsResolver.ResolveLeafSway(value: false));
            GraphicsOptions options = GraphicsOptions.Default.WithLeafSway(value: false);
            Assert.IsFalse(condition: options.HasOverrides, message: "Leaf sway is not a preset override.");
            Assert.AreEqual(expected: false, actual: options.WithShadows(value: GraphicsShadowQuality.Off)
                .WithCutoutLeaves(value: true).WithTerrainMeshBudgetMegabytes(value: 64).LeafSway,
                message: "Every copy carries the leaf sway choice.");
            Assert.AreNotEqual(expected: options, actual: options.WithLeafSway(value: null));
            StringAssert.Contains(expected: "leafSway=False", actual: options.ToString());

            string json = GraphicsOptionsJson.Serialize(options: options);
            StringAssert.Contains(expected: "\"leafSway\": false", actual: json);
            Assert.IsTrue(condition: GraphicsOptionsJson.TryDeserialize(json: json, options: out GraphicsOptions read,
                error: out string error), message: error);
            Assert.AreEqual(expected: false, actual: read.LeafSway);
            Assert.IsFalse(condition: GraphicsOptionsJson.TryDeserialize(
                json: "{ \"schemaVersion\": 1, \"leafSway\": \"yes\" }", options: out _, error: out _));
            StringAssert.DoesNotContain(expected: "leafSway",
                actual: GraphicsOptionsJson.Serialize(options: GraphicsOptions.Default),
                message: "The default writes nothing.");

            InMemoryGraphicsOptionsStore store = new();
            GraphicsOptionsService first = new(store: store, platformDefaultPreset: GraphicsQualityPreset.Medium);
            first.SetOptions(options: first.Options.WithLeafSway(value: false));
            GraphicsOptionsService restarted = new(store: store, platformDefaultPreset: GraphicsQualityPreset.Medium);
            Assert.AreEqual(expected: false, actual: restarted.Options.LeafSway, message: "The choice survives a restart.");
        }

        [Test]
        public void Json_RoundTripsEveryOption()
        {
            GraphicsOptions options = new(preset: GraphicsQualityPreset.Low, postProcessing: true,
                shadows: GraphicsShadowQuality.Soft,
                antiAliasing: GraphicsAntiAliasing.Smaa, renderScale: 0.85f, fog: false, sky: false);

            string json = GraphicsOptionsJson.Serialize(options: options);
            bool ok = GraphicsOptionsJson.TryDeserialize(json: json, options: out GraphicsOptions read,
                error: out string error);

            Assert.IsTrue(condition: ok, message: error);
            Assert.AreEqual(expected: options, actual: read);
        }

        [Test]
        public void Json_DefaultOptions_WriteOnlyTheSchemaVersion()
        {
            string json = GraphicsOptionsJson.Serialize(options: GraphicsOptions.Default);

            StringAssert.Contains(expected: "\"schemaVersion\": 1", actual: json);
            StringAssert.DoesNotContain(expected: "preset", actual: json);
            Assert.IsTrue(condition: GraphicsOptionsJson.TryDeserialize(json: json, options: out GraphicsOptions read,
                error: out _));
            Assert.AreEqual(expected: GraphicsOptions.Default, actual: read);
        }

        [Test]
        public void Json_UnknownNames_ReadAsNotOverridden()
        {
            const string json = "{ \"schemaVersion\": 1, \"preset\": \"Ultra\", \"shadows\": \"RayTraced\", " +
                                "\"fog\": false, \"futureOption\": 3 }";

            bool ok = GraphicsOptionsJson.TryDeserialize(json: json, options: out GraphicsOptions read,
                error: out string error);

            Assert.IsTrue(condition: ok, message: error);
            Assert.IsNull(anObject: read.Preset, message: "an unknown preset becomes the platform default");
            Assert.IsNull(anObject: read.Shadows);
            Assert.AreEqual(expected: false, actual: read.Fog, message: "known values next to unknown ones are kept");
        }

        [TestCase(arg: "")]
        [TestCase(arg: "not json at all")]
        [TestCase(arg: "[1, 2, 3]")]
        [TestCase(arg: "{ \"preset\": \"High\" }")]
        [TestCase(arg: "{ \"schemaVersion\": 2, \"preset\": \"High\" }")]
        [TestCase(arg: "{ \"schemaVersion\": 1, \"postProcessing\": \"yes\" }")]
        [TestCase(arg: "{ \"schemaVersion\": 1, \"renderScale\": \"big\" }")]
        [TestCase(arg: "{ \"schemaVersion\": 1, \"preset\": 2 }")]
        public void Json_MalformedDocument_IsRejectedWithDefaults(string json)
        {
            bool ok = GraphicsOptionsJson.TryDeserialize(json: json, options: out GraphicsOptions read,
                error: out string error);

            Assert.IsFalse(condition: ok);
            Assert.AreEqual(expected: GraphicsOptions.Default, actual: read);
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: error),
                message: "the caller needs a reason to log");
        }

        [Test]
        public void Service_LoadsTheStoredChoice()
        {
            InMemoryGraphicsOptionsStore store =
                new(initial: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));

            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.High);

            Assert.AreEqual(expected: GraphicsQualityPreset.Low, actual: service.Effective.Preset);
            Assert.AreEqual(expected: GraphicsQualityPreset.High, actual: service.PlatformDefaultPreset);
        }

        [Test]
        public void Service_SetOptions_SavesThenRaisesChangedOnce()
        {
            InMemoryGraphicsOptionsStore store = new();
            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.High);
            List<ResolvedGraphicsOptions> raised = new();
            service.Changed += raised.Add;

            service.SetOptions(options: GraphicsOptions.Default.WithPostProcessing(value: false));

            Assert.AreEqual(expected: 1, actual: store.SaveCount);
            Assert.AreEqual(expected: GraphicsOptions.Default.WithPostProcessing(value: false), actual: store.Load());
            Assert.AreEqual(expected: 1, actual: raised.Count);
            Assert.IsFalse(condition: raised[index: 0].PostProcessing);
            Assert.AreSame(expected: service.Effective, actual: raised[index: 0]);
        }

        [Test]
        public void Service_EqualChoice_SavesAndRaisesNothing()
        {
            InMemoryGraphicsOptionsStore store =
                new(initial: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Medium));
            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.High);
            int raised = 0;
            service.Changed += _ => raised++;

            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Medium));

            Assert.AreEqual(expected: 0, actual: store.SaveCount);
            Assert.AreEqual(expected: 0, actual: raised);
        }

        [Test]
        public void Service_ResetToDefaults_DropsPresetAndOverrides()
        {
            InMemoryGraphicsOptionsStore store =
                new(initial: new GraphicsOptions(preset: GraphicsQualityPreset.Low, postProcessing: true));
            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.High);

            service.ResetToDefaults();

            Assert.AreEqual(expected: GraphicsOptions.Default, actual: service.Options);
            Assert.AreEqual(expected: GraphicsQualityPreset.High, actual: service.Effective.Preset);
        }

        [Test]
        public void Service_ReplacedStore_ReportsAFailedSave()
        {
            FailingStore store = new();
            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.Medium);
            ResolvedGraphicsOptions raised = null;
            service.Changed += effective => raised = effective;

            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));

            Assert.AreEqual(expected: 1, actual: store.SaveCalls,
                message: "the service writes through the store it was given");
            Assert.IsFalse(condition: service.LastSaveSucceeded);
            Assert.IsNotNull(anObject: raised, message: "the change still applies for this session");
            Assert.AreEqual(expected: GraphicsQualityPreset.Low, actual: service.Effective.Preset);
        }

        [Test]
        public void Service_ResetAfterAWriteFailure_RetriesTheSameOptions()
        {
            FailingStore store = new();
            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.High);
            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));
            service.ResetToDefaults();
            store.CanSave = true;

            service.ResetToDefaults();

            Assert.AreEqual(expected: 3, actual: store.SaveCalls);
            Assert.IsTrue(condition: service.LastSaveSucceeded);
        }

        [Test]
        public void Service_RequiresAStoreAndRejectsNullOptions()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new GraphicsOptionsService(store: null, platformDefaultPreset: GraphicsQualityPreset.High));
            GraphicsOptionsService service = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            Assert.Throws<ArgumentNullException>(() => service.SetOptions(options: null));
        }

        [Test]
        public void Options_HasOverrides_IgnoresThePreset()
        {
            Assert.IsFalse(condition: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.High).HasOverrides);
            Assert.IsTrue(condition: GraphicsOptions.Default.WithSky(value: false).HasOverrides);
            Assert.IsFalse(condition: GraphicsOptions.Default.WithSky(value: false).WithSky(value: null).HasOverrides);
        }

        private static ResolvedGraphicsOptions Resolve(float? renderScale)
        {
            return GraphicsOptionsResolver.Resolve(options: new GraphicsOptions(renderScale: renderScale),
                platformDefault: GraphicsQualityPreset.High);
        }

        private sealed class FailingStore : IGraphicsOptionsStore
        {
            public int SaveCalls { get; private set; }
            public bool CanSave { get; set; }

            public GraphicsOptions Load()
            {
                return GraphicsOptions.Default;
            }

            public bool Save(GraphicsOptions options)
            {
                SaveCalls++;
                return CanSave;
            }
        }
    }
}
