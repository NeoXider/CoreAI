using System.Collections.Generic;
using CoreAI.Look;
using CoreAI.Look.Urp;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The URP look: one global Volume below priority 0 built from the profile's plain data, camera data
    /// with post-processing and anti-aliasing on every base game camera, the pipeline render scale, and
    /// the negative twins (a scene Volume and authored camera data survive FillMissing, Off changes
    /// nothing, Revert restores everything).
    /// </summary>
    public sealed class UrpLookApplierEditModeTests
    {
        private readonly List<Object> _created = new();
        private CoreAiLookProfile _profile;
        private UrpLookApplier _applier;

        [SetUp]
        public void SetUp()
        {
            _profile = CoreAiLookProfile.CreateDefault();
            _profile.RealtimeReflectionProbe = false;
            _created.Add(item: _profile);
            _applier = new UrpLookApplier();
        }

        [TearDown]
        public void TearDown()
        {
            _applier.Revert();
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
        }

        [Test]
        public void Apply_CreatesOneGlobalVolumeBelowSceneVolumes()
        {
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            Volume volume = _applier.Volume;
            Assert.IsNotNull(anObject: volume);
            Assert.IsTrue(condition: volume.isGlobal);
            Assert.Less(arg1: volume.priority, arg2: 0f);
            Assert.AreEqual(expected: UrpLookApplier.VolumePriority, actual: volume.priority);
            Assert.AreEqual(expected: 1, actual: CountObjectsNamed(name: UrpLookApplier.VolumeObjectName),
                message: "applying twice reuses it");
        }

        [Test]
        public void Volume_IsBuiltFromTheProfilesPlainData()
        {
            _profile.Tonemapping = CoreAiLookTonemapping.Neutral;
            _profile.BloomThreshold = 1.3f;
            _profile.Saturation = 12f;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            VolumeProfile volumeProfile = _applier.Volume.sharedProfile;
            Assert.IsTrue(condition: volumeProfile.TryGet(component: out Tonemapping tonemapping));
            Assert.IsTrue(condition: tonemapping.mode.overrideState);
            Assert.AreEqual(expected: TonemappingMode.Neutral, actual: tonemapping.mode.value);
            Assert.IsTrue(condition: volumeProfile.TryGet(component: out Bloom bloom));
            Assert.AreEqual(expected: 1.3f, actual: bloom.threshold.value);
            Assert.GreaterOrEqual(arg1: bloom.threshold.value, arg2: 1f,
                message: "only HDR surfaces such as Neon bloom");
            Assert.IsTrue(condition: volumeProfile.TryGet(component: out ColorAdjustments colorAdjustments));
            Assert.AreEqual(expected: 12f, actual: colorAdjustments.saturation.value);
        }

        [Test]
        public void Camera_GetsPostProcessingAndAntiAliasing()
        {
            Camera camera = NewCamera(withUrpData: false);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            UniversalAdditionalCameraData data = camera.GetComponent<UniversalAdditionalCameraData>();
            Assert.IsNotNull(anObject: data);
            Assert.IsTrue(condition: data.renderPostProcessing);
            Assert.AreEqual(expected: AntialiasingMode.SubpixelMorphologicalAntiAliasing, actual: data.antialiasing);
        }

        [Test]
        public void Camera_FollowsLaterOptionChanges()
        {
            Camera camera = NewCamera(withUrpData: true, postProcessing: false);
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            _applier.Apply(profile: _profile, options: Options(options: new GraphicsOptions(postProcessing: false,
                antiAliasing: GraphicsAntiAliasing.Fxaa)), mode: LookMode.Apply);

            UniversalAdditionalCameraData data = camera.GetComponent<UniversalAdditionalCameraData>();
            Assert.IsFalse(condition: data.renderPostProcessing);
            Assert.AreEqual(expected: AntialiasingMode.FastApproximateAntialiasing, actual: data.antialiasing);
        }

        [Test]
        public void Apply_OverridesAuthoredCameraData_AndRevertRestoresIt()
        {
            Camera camera = NewCamera(withUrpData: true, postProcessing: false);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            Assert.IsTrue(condition: camera.GetComponent<UniversalAdditionalCameraData>().renderPostProcessing);

            _applier.Revert();

            UniversalAdditionalCameraData data = camera.GetComponent<UniversalAdditionalCameraData>();
            Assert.IsFalse(condition: data.renderPostProcessing);
            Assert.AreEqual(expected: AntialiasingMode.None, actual: data.antialiasing);
            Assert.IsNull(anObject: _applier.Volume);
            Assert.AreEqual(expected: 0, actual: CountObjectsNamed(name: UrpLookApplier.VolumeObjectName));
        }

        [Test]
        public void FillMissing_KeepsASceneVolumeAndAuthoredCameraData()
        {
            GameObject sceneVolumeObject = new(name: "Scene Volume");
            _created.Add(item: sceneVolumeObject);
            Volume sceneVolume = sceneVolumeObject.AddComponent<Volume>();
            sceneVolume.isGlobal = true;
            VolumeProfile sceneProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            _created.Add(item: sceneProfile);
            sceneVolume.sharedProfile = sceneProfile;
            Camera camera = NewCamera(withUrpData: true, postProcessing: false);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.FillMissing);

            Assert.IsNull(anObject: _applier.Volume, message: "the scene authored a global Volume");
            Assert.IsFalse(condition: camera.GetComponent<UniversalAdditionalCameraData>().renderPostProcessing);
            Assert.AreSame(expected: sceneProfile, actual: sceneVolume.sharedProfile);
        }

        [Test]
        public void FillMissing_FillsACameraWithoutUrpData()
        {
            Camera camera = NewCamera(withUrpData: false);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.FillMissing);

            Assert.IsTrue(condition: camera.GetComponent<UniversalAdditionalCameraData>().renderPostProcessing);
        }

        [Test]
        public void Off_ChangesNothing()
        {
            Camera camera = NewCamera(withUrpData: false);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Off);

            Assert.IsNull(anObject: _applier.Volume);
            Assert.IsNull(anObject: camera.GetComponent<UniversalAdditionalCameraData>());
        }

        [Test]
        public void RenderScale_IsAppliedToTheActivePipeline_AndRestored()
        {
            UniversalRenderPipelineAsset pipeline =
                GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null) Assert.Ignore(message: "URP is not the active render pipeline in this project.");

            float original = pipeline.renderScale;

            _applier.Apply(profile: _profile, options: Options(options: new GraphicsOptions(renderScale: 0.6f)),
                mode: LookMode.Apply);
            Assert.AreEqual(expected: 0.6f, actual: pipeline.renderScale, delta: 0.0001f);

            _applier.Revert();
            Assert.AreEqual(expected: original, actual: pipeline.renderScale, delta: 0.0001f);
        }

        [Test]
        public void RenderScale_IsNotTouchedUnderFillMissing()
        {
            UniversalRenderPipelineAsset pipeline =
                GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null) Assert.Ignore(message: "URP is not the active render pipeline in this project.");

            float original = pipeline.renderScale;

            _applier.Apply(profile: _profile, options: Options(options: new GraphicsOptions(renderScale: 0.6f)),
                mode: LookMode.FillMissing);

            Assert.AreEqual(expected: original, actual: pipeline.renderScale, delta: 0.0001f);
        }

        [Test]
        public void Shadows_SoftSelectsACapableQualityLevel_AndHardOrRevertRestoresTheOriginal()
        {
            int original = QualitySettings.GetQualityLevel();
            int hardOnly = -1;
            int softCapable = -1;
            for (int level = 0; level < QualitySettings.names.Length; level++)
            {
                RenderPipelineAsset asset = QualitySettings.GetRenderPipelineAssetAt(index: level)
                                            ?? GraphicsSettings.defaultRenderPipeline;
                if (asset is UniversalRenderPipelineAsset urp)
                {
                    if (urp.supportsSoftShadows)
                        softCapable = level;
                    else
                        hardOnly = level;
                }
            }

            if (hardOnly < 0 || softCapable < 0)
                Assert.Ignore(message: "This project has no pair of URP quality levels with and without soft shadows.");

            try
            {
                QualitySettings.SetQualityLevel(index: hardOnly, applyExpensiveChanges: true);
                ResolvedGraphicsOptions soft =
                    Options(options: new GraphicsOptions(shadows: GraphicsShadowQuality.Soft));
                ResolvedGraphicsOptions hard =
                    Options(options: new GraphicsOptions(shadows: GraphicsShadowQuality.Hard));
                _applier.AllowSoftShadowQualityFallback = false;
                _applier.Apply(profile: _profile, options: soft, mode: LookMode.Apply);
                Assert.AreEqual(expected: hardOnly, actual: QualitySettings.GetQualityLevel());

                _applier.AllowSoftShadowQualityFallback = true;
                Assert.IsTrue(
                    condition: ((UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline)
                    .supportsSoftShadows);
                _applier.AllowSoftShadowQualityFallback = false;
                Assert.AreEqual(expected: hardOnly, actual: QualitySettings.GetQualityLevel());

                _applier.AllowSoftShadowQualityFallback = true;
                _applier.Apply(profile: _profile, options: hard, mode: LookMode.Apply);
                Assert.AreEqual(expected: hardOnly, actual: QualitySettings.GetQualityLevel());

                _applier.Apply(profile: _profile, options: soft, mode: LookMode.Apply);
                Assert.IsTrue(
                    condition: ((UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline)
                    .supportsSoftShadows);
                _applier.Revert();
                Assert.AreEqual(expected: hardOnly, actual: QualitySettings.GetQualityLevel());
            }
            finally
            {
                _applier.Revert();
                QualitySettings.SetQualityLevel(index: original, applyExpensiveChanges: true);
            }
        }

        [Test]
        public void Registration_OffersTheUrpApplierWhileUrpIsActive()
        {
            ICoreAiLookApplier applier = UrpLookRegistration.CreateWhenUrpActive();

            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset)
                Assert.IsInstanceOf<UrpLookApplier>(actual: applier);
            else
                Assert.IsNull(anObject: applier, message: "another pipeline keeps the render-settings default");
        }

        private static ResolvedGraphicsOptions Options(GraphicsOptions options = null)
        {
            return GraphicsOptionsResolver.Resolve(options: options ?? GraphicsOptions.Default,
                platformDefault: GraphicsQualityPreset.High);
        }

        private Camera NewCamera(bool withUrpData, bool postProcessing = false)
        {
            GameObject owner = new(name: "Look Test Camera");
            _created.Add(item: owner);
            Camera camera = owner.AddComponent<Camera>();
            if (withUrpData)
            {
                UniversalAdditionalCameraData data = owner.AddComponent<UniversalAdditionalCameraData>();
                data.renderPostProcessing = postProcessing;
                data.antialiasing = AntialiasingMode.None;
            }

            return camera;
        }

        private static int CountObjectsNamed(string name)
        {
            int count = 0;
            // WHY: the default Volume is a DontSave object, which FindObjectsByType does not return.
            foreach (GameObject candidate in Resources.FindObjectsOfTypeAll<GameObject>())
                if (candidate.name == name)
                    count++;

            return count;
        }
    }
}
