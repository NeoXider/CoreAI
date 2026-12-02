using CoreAI.Hub;
using CoreAI.Hub.UI;
using CoreAI.Look;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The Hub Graphics page. Its callbacks are called directly: a detached UI Toolkit element fires no
    /// <c>ChangeEvent</c>, so driving <c>element.value</c> would test nothing. Each callback must write
    /// through the options service, and the controls must follow the service's state.
    /// </summary>
    public sealed class HubGraphicsPageEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            CoreAiGraphicsUi.Service = null;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiGraphicsUi.Service = null;
        }

        [Test]
        public void Page_ShowsTheEffectiveOptions()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);

            Assert.AreEqual(expected: "High", actual: page.PresetField.value);
            Assert.IsTrue(condition: page.PostProcessingToggle.value);
            Assert.AreEqual(expected: "SMAA", actual: page.AntiAliasingField.value);
            Assert.AreEqual(expected: "Soft", actual: page.ShadowsField.value);
            Assert.AreEqual(expected: 1f, actual: page.RenderScaleSlider.value);
            Assert.IsTrue(condition: page.FogToggle.value);
            Assert.IsTrue(condition: page.SkyToggle.value);
            StringAssert.Contains(expected: "platform default", actual: page.CustomNote.text);
            Assert.IsNull(anObject: page.ManagedNote);
        }

        [Test]
        public void SelectPreset_StoresThePresetAndRefreshesEveryControl()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);

            page.SelectPreset(index: 0);

            Assert.AreEqual(expected: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low),
                actual: service.Options);
            Assert.AreEqual(expected: "Low", actual: page.PresetField.value);
            Assert.IsFalse(condition: page.PostProcessingToggle.value);
            Assert.AreEqual(expected: "Hard", actual: page.ShadowsField.value);
            Assert.AreEqual(expected: 0.75f, actual: page.RenderScaleSlider.value);
        }

        [Test]
        public void TerrainControls_WriteThroughTheService_AndSurviveAPresetChange()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.Medium);
            HubGraphicsPage page = Build(service: service);
            Assert.AreEqual(expected: "Solid", actual: page.LeavesField.value, message: "Solid by default.");
            Assert.AreEqual(expected: 0, actual: page.TerrainMeshMemoryField.value);
            Foldout advanced = page.TerrainMeshMemoryField.GetFirstAncestorOfType<Foldout>();
            Assert.IsNotNull(anObject: advanced, message: "Mesh memory sits under an Advanced fold.");
            Assert.IsFalse(condition: advanced.value);

            page.SelectLeaves(index: 1);
            page.SetTerrainMeshMemory(megabytes: 64);
            Assert.AreEqual(expected: true, actual: service.Options.CutoutLeaves);
            Assert.AreEqual(expected: 64, actual: service.Options.TerrainMeshBudgetMegabytes);
            Assert.AreEqual(expected: "Cutout", actual: page.LeavesField.value);
            Assert.AreEqual(expected: 64, actual: page.TerrainMeshMemoryField.value);

            page.SelectPreset(index: 2);
            Assert.AreEqual(expected: true, actual: service.Options.CutoutLeaves,
                message: "A preset does not reset the terrain choices.");
            Assert.AreEqual(expected: 64, actual: service.Options.TerrainMeshBudgetMegabytes);

            page.SelectLeaves(index: 0);
            page.SetTerrainMeshMemory(megabytes: 0);
            Assert.IsNull(anObject: service.Options.CutoutLeaves, message: "Solid stores no choice.");
            Assert.IsNull(anObject: service.Options.TerrainMeshBudgetMegabytes, message: "0 is the platform default.");
            page.SelectLeaves(index: 7);
            Assert.IsNull(anObject: service.Options.CutoutLeaves);
        }

        [Test]
        public void LeafSway_WritesThroughTheService_SurvivesAPresetChange_AndOnStoresNoChoice()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.Medium);
            HubGraphicsPage page = Build(service: service);
            Assert.AreEqual(expected: "On", actual: page.LeafSwayField.value, message: "On by default.");
            Assert.AreEqual(expected: "coreai-graphics-leaf-sway", actual: page.LeafSwayField.name);

            page.SelectLeafSway(index: 0);
            Assert.AreEqual(expected: false, actual: service.Options.LeafSway);
            Assert.AreEqual(expected: "Off", actual: page.LeafSwayField.value);

            page.SelectPreset(index: 0);
            Assert.AreEqual(expected: false, actual: service.Options.LeafSway, message: "A preset keeps the choice.");

            page.SelectLeafSway(index: 1);
            Assert.IsNull(anObject: service.Options.LeafSway, message: "On, the default, stores no choice.");
            page.SelectLeafSway(index: 5);
            Assert.IsNull(anObject: service.Options.LeafSway);
        }

        [Test]
        public void Switch_DifferentFromThePreset_IsStoredAsAnOverride()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);

            page.SetPostProcessing(value: false);

            Assert.AreEqual(expected: false, actual: service.Options.PostProcessing);
            Assert.IsFalse(condition: service.Effective.PostProcessing);
            StringAssert.Contains(expected: "Custom", actual: page.CustomNote.text);
        }

        [Test]
        public void Switch_BackToThePresetValue_DropsTheOverride()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);
            page.SetPostProcessing(value: false);

            page.SetPostProcessing(value: true);

            Assert.IsNull(anObject: service.Options.PostProcessing);
            Assert.IsFalse(condition: service.Options.HasOverrides);
        }

        [Test]
        public void EveryOptionCallback_WritesThroughTheService()
        {
            InMemoryGraphicsOptionsStore store = new();
            GraphicsOptionsService service = new(store: store, platformDefaultPreset: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);

            page.SelectShadows(index: 0);
            page.SelectAntiAliasing(index: 1);
            page.SetRenderScale(value: 0.83f);
            page.SetFog(value: false);
            page.SetSky(value: false);

            Assert.AreEqual(expected: GraphicsShadowQuality.Off, actual: service.Effective.Shadows);
            Assert.AreEqual(expected: GraphicsAntiAliasing.Fxaa, actual: service.Effective.AntiAliasing);
            Assert.AreEqual(expected: 0.85f, actual: service.Effective.RenderScale, delta: 0.0001f,
                message: "render scale snaps to 5% steps");
            Assert.IsFalse(condition: service.Effective.Fog);
            Assert.IsFalse(condition: service.Effective.Sky);
            Assert.AreEqual(expected: 5, actual: store.SaveCount);
            Assert.AreEqual(expected: "Off", actual: page.ShadowsField.value);
            Assert.AreEqual(expected: "FXAA", actual: page.AntiAliasingField.value);
            StringAssert.StartsWith(expected: "85%", actual: page.RenderScaleValue.text);
        }

        [Test]
        public void ResetToDefaults_DropsPresetAndOverrides()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.Medium);
            HubGraphicsPage page = Build(service: service);
            page.SelectPreset(index: 2);
            page.SetFog(value: false);

            page.ResetToDefaults();

            Assert.AreEqual(expected: GraphicsOptions.Default, actual: service.Options);
            Assert.AreEqual(expected: "Medium", actual: page.PresetField.value);
            Assert.IsTrue(condition: page.FogToggle.value);
        }

        [Test]
        public void OutOfRangeIndexes_AreIgnored()
        {
            InMemoryGraphicsOptionsStore store = new();
            HubGraphicsPage page =
                Build(service: new GraphicsOptionsService(store: store,
                    platformDefaultPreset: GraphicsQualityPreset.High));

            page.SelectPreset(index: -1);
            page.SelectPreset(index: 3);
            page.SelectShadows(index: 9);
            page.SelectAntiAliasing(index: -4);

            Assert.AreEqual(expected: 0, actual: store.SaveCount);
        }

        [Test]
        public void FailedSave_IsShownOnThePage()
        {
            GraphicsOptionsService service = new(store: new RefusingStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);

            page.SetSky(value: false);

            StringAssert.Contains(expected: "not saved", actual: page.StatusLabel.text);
            Assert.IsFalse(condition: page.SkyToggle.value, message: "the change still applies for this session");
        }

        [Test]
        public void NoService_SaysTheGameManagesGraphics_AndOffersNoSwitches()
        {
            HubGraphicsPage page = Build(service: null);

            Assert.IsNotNull(anObject: page.ManagedNote);
            Assert.AreEqual(expected: HubGraphicsPage.ManagedByGameNote, actual: page.ManagedNote.text);
            Assert.IsNull(anObject: page.PresetField);
            Assert.IsNull(anObject: page.PostProcessingToggle);
            page.SetFog(value: false);
        }

        [Test]
        public void PageWithoutOverride_FollowsTheServiceTheScopePublishes()
        {
            HubGraphicsPage page = Build(service: null);
            Assert.IsNull(anObject: page.PresetField);

            GraphicsOptionsService published = NewService(platformDefault: GraphicsQualityPreset.High);
            CoreAiGraphicsUi.Service = published;

            Assert.IsNotNull(anObject: page.PresetField,
                message: "the page rebuilds when a scope publishes its service");
            page.SetFog(value: false);
            Assert.IsFalse(condition: published.Effective.Fog);

            CoreAiGraphicsUi.Service = null;
            Assert.IsNull(anObject: page.PresetField);
            Assert.IsNotNull(anObject: page.ManagedNote);
            page.OnDestroyed();
        }

        [Test]
        public void OnDestroyed_StopsFollowingTheService()
        {
            GraphicsOptionsService service = NewService(platformDefault: GraphicsQualityPreset.High);
            HubGraphicsPage page = Build(service: service);

            page.OnDestroyed();
            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));

            Assert.AreEqual(expected: "High", actual: page.PresetField.value,
                message: "a destroyed page no longer refreshes");
        }

        [Test]
        public void RegisterAll_RegistersTheGraphicsPageBetweenSettingsAndStatistics()
        {
            HubPageRegistry registry = new();

            HubBuiltInPages.RegisterAll(registry: registry);

            Assert.IsTrue(condition: registry.TryGet(pageId: HubBuiltInPages.GraphicsPageId,
                factory: out System.Func<IHubPage> factory));
            IHubPage page = factory();
            Assert.IsInstanceOf<HubGraphicsPage>(actual: page);
            Assert.AreEqual(expected: "Graphics", actual: page.DisplayName);
            int settingsOrder = -1;
            int graphicsOrder = -1;
            int statisticsOrder = -1;
            foreach ((string pageId, int order) in registry.List())
                if (pageId == HubBuiltInPages.SettingsPageId)
                    settingsOrder = order;
                else if (pageId == HubBuiltInPages.GraphicsPageId)
                    graphicsOrder = order;
                else if (pageId == HubBuiltInPages.StatisticsPageId) statisticsOrder = order;

            Assert.Greater(arg1: graphicsOrder, arg2: settingsOrder);
            Assert.Less(arg1: graphicsOrder, arg2: statisticsOrder);
        }

        private static GraphicsOptionsService NewService(GraphicsQualityPreset platformDefault)
        {
            return new GraphicsOptionsService(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: platformDefault);
        }

        [Test]
        public void Page_ShowsTheFrameRate_WhoeverOwnsRendering()
        {
            HubGraphicsPage page = Build(service: null);

            Assert.IsNotNull(anObject: page.ManagedNote, message: "no options service: the game owns rendering");
            Assert.AreEqual(expected: HubFrameRateMeter.NoReadingText, actual: page.FrameRateValue.text);

            page.SampleFrameRate(frameCount: 100, seconds: 10.0);
            page.SampleFrameRate(frameCount: 130, seconds: 10.5);

            Assert.AreEqual(expected: "60 (16.7 ms a frame)", actual: page.FrameRateValue.text);
        }

        [Test]
        public void FrameRateMeter_WaitsForALongEnoughStretch_AndStartsAgainWhenTheCounterGoesBack()
        {
            HubFrameRateMeter meter = new();

            Assert.IsFalse(condition: meter.Sample(frameCount: 10, seconds: 1.0),
                message: "the first call only sets the start");
            Assert.IsFalse(condition: meter.Sample(frameCount: 12, seconds: 1.1),
                message: "too short a stretch to trust");
            Assert.IsTrue(condition: meter.Sample(frameCount: 40, seconds: 2.0));
            Assert.AreEqual(expected: 30d, actual: meter.FramesPerSecond, delta: 0.001);
            Assert.IsFalse(condition: meter.Sample(frameCount: 5, seconds: 2.5),
                message: "the frame counter went back");
            Assert.IsTrue(condition: meter.Sample(frameCount: 55, seconds: 3.5));
            Assert.AreEqual(expected: 50d, actual: meter.FramesPerSecond, delta: 0.001);
        }

        private static HubGraphicsPage Build(IGraphicsOptionsService service)
        {
            HubGraphicsPage page = new(service: service);
            object content = page.CreatePageContent();
            Assert.IsInstanceOf<VisualElement>(actual: content);
            return page;
        }

        private sealed class RefusingStore : IGraphicsOptionsStore
        {
            public GraphicsOptions Load()
            {
                return GraphicsOptions.Default;
            }

            public bool Save(GraphicsOptions options)
            {
                return false;
            }
        }
    }
}
