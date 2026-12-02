using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using CoreAI.Look;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The pipeline-independent look: sky, ambient, fog and directional-light shadows follow the profile
    /// and the options under <see cref="LookMode.Apply"/>, a scene-authored sky and fog survive
    /// <see cref="LookMode.FillMissing"/>, <see cref="LookMode.Off"/> changes nothing,
    /// <see cref="RenderSettingsLookApplier.Revert"/> puts the scene back exactly, an ambient another
    /// system claims (<see cref="LookAmbientOwnership"/>) is left to it until the claim is released, and with the
    /// procedural sky the colour below the horizon and the fog follow the haze of the sun's position (twins: the
    /// profile's fixed colours when switched off, and a scene's own fog under FillMissing).
    /// </summary>
    public sealed class RenderSettingsLookApplierEditModeTests
    {
        private readonly List<Object> _created = new();
        private CoreAiLookProfile _profile;
        private RenderSettingsLookApplier _applier;
        private Material _originalSkybox;
        private bool _originalFog;
        private Color _originalFogColor;
        private AmbientMode _originalAmbientMode;
        private Color _originalAmbientSky;
        private Color _originalAmbientEquator;
        private Color _originalAmbientGround;
        private LookAmbientOwnership _ownership;

        [SetUp]
        public void SetUp()
        {
            _originalSkybox = RenderSettings.skybox;
            _originalFog = RenderSettings.fog;
            _originalFogColor = RenderSettings.fogColor;
            _originalAmbientMode = RenderSettings.ambientMode;
            _originalAmbientSky = RenderSettings.ambientSkyColor;
            _originalAmbientEquator = RenderSettings.ambientEquatorColor;
            _originalAmbientGround = RenderSettings.ambientGroundColor;
            _profile = CoreAiLookProfile.CreateDefault();
            _profile.RealtimeReflectionProbe = false;
            _created.Add(item: _profile);
            // WHY a private ownership record: a claim another test left on the shared one must not change
            // what these tests see.
            _ownership = new LookAmbientOwnership();
            _applier = new RenderSettingsLookApplier(logger: new SilentLogger(), ambientOwnership: _ownership);
        }

        [TearDown]
        public void TearDown()
        {
            _applier.Revert();
            RenderSettings.skybox = _originalSkybox;
            RenderSettings.fog = _originalFog;
            RenderSettings.fogColor = _originalFogColor;
            RenderSettings.ambientMode = _originalAmbientMode;
            RenderSettings.ambientSkyColor = _originalAmbientSky;
            RenderSettings.ambientEquatorColor = _originalAmbientEquator;
            RenderSettings.ambientGroundColor = _originalAmbientGround;
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
        }

        [Test]
        public void Apply_BuildsTheProceduralSkyAndFog_AndRevertRestoresTheScene()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;
            RenderSettings.fog = false;
            // WHY the haze off: this test checks the profile's own fog colour; following the haze is tested below.
            _profile.FogFollowsHaze = false;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            Assert.IsNotNull(anObject: _applier.ProceduralSkyMaterial);
            Assert.AreSame(expected: _applier.ProceduralSkyMaterial, actual: RenderSettings.skybox);
            Assert.AreEqual(expected: RenderSettingsLookApplier.ProceduralSkyShaderName,
                actual: RenderSettings.skybox.shader.name);
            Assert.AreEqual(expected: AmbientMode.Skybox, actual: RenderSettings.ambientMode);
            Assert.IsTrue(condition: RenderSettings.fog);
            Assert.AreEqual(expected: _profile.FogColor, actual: RenderSettings.fogColor);

            _applier.Revert();

            Assert.IsNull(anObject: RenderSettings.skybox);
            Assert.IsFalse(condition: RenderSettings.fog);
            Assert.IsNull(anObject: _applier.ProceduralSkyMaterial, message: "the owned sky material is destroyed");
        }

        [Test]
        public void SkyOff_ReplacesTheSkyWithFlatAmbient()
        {
            _applier.Apply(profile: _profile, options: Options(options: GraphicsOptions.Default.WithSky(value: false)),
                mode: LookMode.Apply);

            Assert.IsNull(anObject: RenderSettings.skybox);
            Assert.AreEqual(expected: AmbientMode.Trilight, actual: RenderSettings.ambientMode);
            Assert.AreEqual(expected: _profile.FlatAmbientSky, actual: RenderSettings.ambientSkyColor);
        }

        [Test]
        public void FogOff_TurnsFogOff()
        {
            RenderSettings.fog = true;

            _applier.Apply(profile: _profile, options: Options(options: GraphicsOptions.Default.WithFog(value: false)),
                mode: LookMode.Apply);

            Assert.IsFalse(condition: RenderSettings.fog);
        }

        [Test]
        public void Apply_KeepsASceneAuthoredSky_UntilTheSkyIsSwitchedOff()
        {
            Material sceneSky = NewMaterial(name: "Scene Sky");
            RenderSettings.skybox = sceneSky;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            Assert.AreSame(expected: sceneSky, actual: RenderSettings.skybox,
                message: "an authored sky wins, like a scene Volume");
            Assert.IsNull(anObject: _applier.ProceduralSkyMaterial);

            _applier.Apply(profile: _profile, options: Options(options: GraphicsOptions.Default.WithSky(value: false)),
                mode: LookMode.Apply);
            Assert.IsNull(anObject: RenderSettings.skybox);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            Assert.AreSame(expected: sceneSky, actual: RenderSettings.skybox,
                message: "switching the sky back on restores the scene's");
        }

        [Test]
        public void ProfileSkybox_ReplacesASceneAuthoredSky()
        {
            RenderSettings.skybox = NewMaterial(name: "Scene Sky");
            Material profileSky = NewMaterial(name: "Profile Sky");
            _profile.SkyboxMaterial = profileSky;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            Assert.AreSame(expected: profileSky, actual: RenderSettings.skybox);
        }

        [Test]
        public void FillMissing_KeepsASceneAuthoredSkyAndFog()
        {
            Material sceneSky = NewMaterial(name: "Scene Sky");
            RenderSettings.skybox = sceneSky;
            RenderSettings.fog = true;
            RenderSettings.fogColor = Color.red;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.FillMissing);

            Assert.AreSame(expected: sceneSky, actual: RenderSettings.skybox);
            Assert.IsTrue(condition: RenderSettings.fog);
            Assert.AreEqual(expected: Color.red, actual: RenderSettings.fogColor);
        }

        [Test]
        public void FillMissing_ReplacesTheBuiltInDefaultSky_AndAddsFog()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = NewMaterial(name: "Default-Skybox");
            RenderSettings.fog = false;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.FillMissing);

            Assert.AreSame(expected: _applier.ProceduralSkyMaterial, actual: RenderSettings.skybox);
            Assert.IsTrue(condition: RenderSettings.fog);
        }

        [Test]
        public void Off_ChangesNothing()
        {
            Material sceneSky = NewMaterial(name: "Scene Sky");
            RenderSettings.skybox = sceneSky;
            RenderSettings.fog = false;
            Light sun = NewDirectionalLight(shadows: LightShadows.Soft);

            _applier.Apply(profile: _profile,
                options: Options(options: new GraphicsOptions(shadows: GraphicsShadowQuality.Off)), mode: LookMode.Off);

            Assert.AreSame(expected: sceneSky, actual: RenderSettings.skybox);
            Assert.IsFalse(condition: RenderSettings.fog);
            Assert.AreEqual(expected: LightShadows.Soft, actual: sun.shadows);
            Assert.IsNull(anObject: _applier.ProceduralSkyMaterial);
        }

        [Test]
        public void Shadows_FollowTheOption_AndRevertRestoresEachLight()
        {
            Light sun = NewDirectionalLight(shadows: LightShadows.Soft);
            Light fill = NewDirectionalLight(shadows: LightShadows.None);

            _applier.Apply(profile: _profile,
                options: Options(options: new GraphicsOptions(shadows: GraphicsShadowQuality.Hard)),
                mode: LookMode.Apply);
            Assert.AreEqual(expected: LightShadows.Hard, actual: sun.shadows);
            Assert.AreEqual(expected: LightShadows.None, actual: fill.shadows,
                message: "a light authored without shadows stays without");

            _applier.Apply(profile: _profile,
                options: Options(options: new GraphicsOptions(shadows: GraphicsShadowQuality.Off)),
                mode: LookMode.Apply);
            Assert.AreEqual(expected: LightShadows.None, actual: sun.shadows);

            _applier.Revert();
            Assert.AreEqual(expected: LightShadows.Soft, actual: sun.shadows);
            Assert.AreEqual(expected: LightShadows.None, actual: fill.shadows);
        }

        [Test]
        public void FillMissing_LeavesLightsAlone()
        {
            Light sun = NewDirectionalLight(shadows: LightShadows.Soft);

            _applier.Apply(profile: _profile,
                options: Options(options: new GraphicsOptions(shadows: GraphicsShadowQuality.Off)),
                mode: LookMode.FillMissing);

            Assert.AreEqual(expected: LightShadows.Soft, actual: sun.shadows);
        }

        [Test]
        public void StartupSkyProbe_SpreadsFacesAcrossFramesInWebGl()
        {
            Assert.AreEqual(expected: ReflectionProbeTimeSlicingMode.IndividualFaces,
                actual: CoreAiGraphicsPlatform.SkyProbeTimeSlicingFor(platform: RuntimePlatform.WebGLPlayer));
        }

        [Test]
        public void SkyOnlyReflectionProbe_IsCreatedAndRemoved()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore(message: "Rendering a reflection probe needs a graphics device.");

            RequireProceduralSkyShader();
            _profile.RealtimeReflectionProbe = true;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            Assert.IsNotNull(anObject: _applier.ReflectionProbe);
            Assert.AreEqual(expected: 0, actual: _applier.ReflectionProbe.cullingMask,
                message: "the probe renders the sky only");
            Assert.AreEqual(expected: ReflectionProbeMode.Realtime, actual: _applier.ReflectionProbe.mode);

            _applier.Revert();

            Assert.IsTrue(condition: _applier.ReflectionProbe == null);
        }

        [Test]
        public void ClaimedAmbient_IsLeftToItsOwner_WhileTheSkyAndFogStillFollowTheLook()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;
            RenderSettings.fog = false;
            using (_ownership.Claim(owner: "day cycle"))
            {
                WriteOwnersAmbient();

                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

                AssertOwnersAmbient(when: "with the sky on");
                Assert.AreSame(expected: _applier.ProceduralSkyMaterial, actual: RenderSettings.skybox,
                    message: "the sky still follows the look");
                Assert.IsTrue(condition: RenderSettings.fog, message: "fog still follows the look");

                _applier.Apply(profile: _profile,
                    options: Options(options: GraphicsOptions.Default.WithSky(value: false)), mode: LookMode.Apply);

                AssertOwnersAmbient(when: "with the sky off");
                Assert.IsNull(anObject: RenderSettings.skybox);
            }
        }

        [Test]
        public void ReleasingTheLastClaim_GivesTheAmbientBackToTheLook()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;
            System.IDisposable first = _ownership.Claim(owner: "day cycle");
            System.IDisposable second = _ownership.Claim(owner: "weather");
            WriteOwnersAmbient();
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            first.Dispose();
            AssertOwnersAmbient(when: "while one claim is still held");

            second.Dispose();
            Assert.IsFalse(condition: _ownership.IsClaimed);
            Assert.AreEqual(expected: AmbientMode.Skybox, actual: RenderSettings.ambientMode,
                message: "the look's sky ambient is back");
            Assert.AreEqual(expected: _profile.AmbientIntensity, actual: RenderSettings.ambientIntensity);
        }

        [Test]
        public void SkyReflectionScale_ScalesTheLooksSkyReflections_AndFollowsLaterChanges()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;
            _ownership.SetSkyReflectionScale(scale: 0.5f);

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            Assert.AreEqual(expected: _profile.ReflectionIntensity * 0.5f, actual: RenderSettings.reflectionIntensity,
                delta: 1e-5f);
            if (_applier.ReflectionProbe != null)
                Assert.AreEqual(expected: 0.5f, actual: _applier.ReflectionProbe.intensity, delta: 1e-5f,
                    message: "the sky probe is scaled too");

            _ownership.SetSkyReflectionScale(scale: 0f);
            Assert.AreEqual(expected: 0f, actual: RenderSettings.reflectionIntensity, delta: 1e-5f,
                message: "a change after the apply reaches the scene");

            _applier.Revert();
            float restored = RenderSettings.reflectionIntensity;
            _ownership.SetSkyReflectionScale(scale: 1f);
            Assert.AreEqual(expected: restored, actual: RenderSettings.reflectionIntensity, delta: 1e-5f,
                message: "a reverted look no longer listens");
        }

        [Test]
        public void Revert_WhileTheAmbientIsClaimed_LeavesTheOwnersAmbient_AndRestoresTheRest()
        {
            RenderSettings.skybox = null;
            RenderSettings.fog = false;
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            System.IDisposable claim = _ownership.Claim(owner: "day cycle");
            WriteOwnersAmbient();

            _applier.Revert();

            AssertOwnersAmbient(when: "after the look reverted");
            Assert.IsNull(anObject: RenderSettings.skybox, message: "the sky the scene had is restored");
            Assert.IsFalse(condition: RenderSettings.fog, message: "the fog the scene had is restored");
            claim.Dispose();
            Assert.AreEqual(expected: AmbientMode.Trilight, actual: RenderSettings.ambientMode,
                message: "a reverted look does not take the ambient back when the claim ends");
        }

        [Test]
        public void TheSkyBelowTheHorizon_AndTheFog_FollowTheHazeOfTheSun()
        {
            RequireProceduralSkyShader();
            Light savedSun = RenderSettings.sun;
            try
            {
                RenderSettings.skybox = null;
                Light sun = NewDirectionalLight(shadows: LightShadows.None);
                RenderSettings.sun = sun;
                sun.transform.rotation = Quaternion.Euler(x: 50f, y: 30f, z: 0f);

                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

                Assert.IsTrue(condition: _applier.TryGetHazeColors(groundLinear: out Color ground,
                    fogLinear: out Color fog));
                Vector3 towardSun = -sun.transform.forward;
                Color tint = _profile.SkyTint;
                ProceduralSkyHaze.GroundColorMatchingHaze(sunX: towardSun.x, sunY: towardSun.y, sunZ: towardSun.z,
                    tintR: tint.r, tintG: tint.g, tintB: tint.b,
                    atmosphereThickness: _profile.SkyAtmosphereThickness, red: out float red, green: out float green,
                    blue: out float blue);
                AssertColor(expected: new Color(r: red, g: green, b: blue), actual: ground, tolerance: 0.01f,
                    message: "the ground colour continues the haze");
                ProceduralSkyHaze.HorizonHaze(sunX: towardSun.x, sunY: towardSun.y, sunZ: towardSun.z, tintR: tint.r,
                    tintG: tint.g, tintB: tint.b,
                    atmosphereThickness: _profile.SkyAtmosphereThickness, red: out float hazeR, green: out float hazeG,
                    blue: out float hazeB);
                float exposure = _profile.SkyExposure;
                AssertColor(expected: new Color(r: Mathf.Clamp01(value: hazeR * exposure),
                        g: Mathf.Clamp01(value: hazeG * exposure),
                        b: Mathf.Clamp01(value: hazeB * exposure)), actual: fog, tolerance: 0.01f,
                    message: "the fog is the haze");
                Assert.Greater(arg1: ground.b, arg2: _profile.SkyGroundColor.linear.b * 2f,
                    message: "not the brown floor any more");

                sun.transform.rotation = Quaternion.Euler(x: 3f, y: 30f, z: 0f);
                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
                Assert.IsTrue(condition: _applier.TryGetHazeColors(groundLinear: out Color _,
                    fogLinear: out Color duskFog));
                Assert.Greater(arg1: duskFog.r / Mathf.Max(a: duskFog.b, b: 1e-4f),
                    arg2: fog.r / Mathf.Max(a: fog.b, b: 1e-4f),
                    message: "the fog warms as the sun sets");

                _applier.Revert();
                Assert.IsFalse(condition: _applier.TryGetHazeColors(groundLinear: out Color _, fogLinear: out Color _),
                    message: "a reverted look follows nothing");
            }
            finally
            {
                RenderSettings.sun = savedSun;
            }
        }

        [Test]
        public void AfterSunset_TheSkyTurnsToTwilight_TheGroundFollowsIt_AndTheFogKeepsTheWarmHaze()
        {
            RequireProceduralSkyShader();
            Light savedSun = RenderSettings.sun;
            try
            {
                RenderSettings.skybox = null;
                Light sun = NewDirectionalLight(shadows: LightShadows.None);
                RenderSettings.sun = sun;
                sun.transform.rotation = Quaternion.Euler(x: 50f, y: 30f, z: 0f);
                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
                Material sky = _applier.ProceduralSkyMaterial;
                AssertColor(expected: _profile.SkyTint, actual: sky.GetColor(name: "_SkyTint"), tolerance: 1e-4f,
                    message: "by day the authored tint");
                Assert.AreEqual(expected: _profile.SkyAtmosphereThickness,
                    actual: sky.GetFloat(name: "_AtmosphereThickness"), delta: 1e-4f,
                    message: "by day the authored thickness");

                sun.transform.rotation = Quaternion.Euler(x: -7f, y: 30f, z: 0f);
                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
                Vector3 towardSun = -sun.transform.forward;
                Color tint = _profile.SkyTint;
                ProceduralSkyHaze.TwilightSky(sunY: towardSun.y, tintR: tint.r, tintG: tint.g, tintB: tint.b,
                    atmosphereThickness: _profile.SkyAtmosphereThickness,
                    skyTintR: out float twilightR, skyTintG: out float twilightG, skyTintB: out float twilightB,
                    skyThickness: out float twilightThickness);
                AssertColor(expected: new Color(r: twilightR, g: twilightG, b: twilightB),
                    actual: sky.GetColor(name: "_SkyTint"), tolerance: 1e-4f,
                    message: "the twilight tint");
                Assert.AreEqual(expected: twilightThickness, actual: sky.GetFloat(name: "_AtmosphereThickness"),
                    delta: 1e-4f,
                    message: "the twilight thickness");
                Assert.Greater(arg1: twilightB, arg2: tint.b, message: "bluer than the day tint");

                Assert.IsTrue(condition: _applier.TryGetHazeColors(groundLinear: out Color ground,
                    fogLinear: out Color fog));
                ProceduralSkyHaze.GroundColorMatchingHaze(sunX: towardSun.x, sunY: towardSun.y, sunZ: towardSun.z,
                    tintR: twilightR, tintG: twilightG,
                    tintB: twilightB, atmosphereThickness: twilightThickness, red: out float red,
                    green: out float green, blue: out float blue);
                AssertColor(expected: new Color(r: red, g: green, b: blue), actual: ground, tolerance: 0.01f,
                    message: "the ground continues the twilight sky");
                ProceduralSkyHaze.HorizonHaze(sunX: towardSun.x, sunY: towardSun.y, sunZ: towardSun.z, tintR: tint.r,
                    tintG: tint.g, tintB: tint.b,
                    atmosphereThickness: _profile.SkyAtmosphereThickness, red: out float hazeR, green: out float hazeG,
                    blue: out float hazeB);
                float exposure = _profile.SkyExposure;
                AssertColor(expected: new Color(r: Mathf.Clamp01(value: hazeR * exposure),
                        g: Mathf.Clamp01(value: hazeG * exposure),
                        b: Mathf.Clamp01(value: hazeB * exposure)), actual: fog, tolerance: 0.01f,
                    message: "the fog keeps the authored sky's warm haze");
            }
            finally
            {
                RenderSettings.sun = savedSun;
            }
        }

        [Test]
        public void WithTheTwilightSkyOff_TheSkyKeepsTheProfilesTintAfterSunset_NegativeTwin()
        {
            RequireProceduralSkyShader();
            Light savedSun = RenderSettings.sun;
            try
            {
                RenderSettings.skybox = null;
                Light sun = NewDirectionalLight(shadows: LightShadows.None);
                RenderSettings.sun = sun;
                sun.transform.rotation = Quaternion.Euler(x: -7f, y: 30f, z: 0f);
                _profile.TwilightSky = false;

                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

                AssertColor(expected: _profile.SkyTint,
                    actual: _applier.ProceduralSkyMaterial.GetColor(name: "_SkyTint"), tolerance: 1e-4f,
                    message: "the profile's tint");
                Assert.AreEqual(expected: _profile.SkyAtmosphereThickness,
                    actual: _applier.ProceduralSkyMaterial.GetFloat(name: "_AtmosphereThickness"), delta: 1e-4f,
                    message: "the profile's thickness");
            }
            finally
            {
                RenderSettings.sun = savedSun;
            }
        }

        [Test]
        public void WithTheHazeOff_TheSkyAndFogKeepTheProfilesColours_NegativeTwin()
        {
            RequireProceduralSkyShader();
            Light savedSun = RenderSettings.sun;
            try
            {
                RenderSettings.skybox = null;
                Light sun = NewDirectionalLight(shadows: LightShadows.None);
                RenderSettings.sun = sun;
                sun.transform.rotation = Quaternion.Euler(x: 50f, y: 30f, z: 0f);
                _profile.SkyGroundFollowsHaze = false;
                _profile.FogFollowsHaze = false;

                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

                AssertColor(expected: _profile.SkyGroundColor,
                    actual: _applier.ProceduralSkyMaterial.GetColor(name: "_GroundColor"), tolerance: 1e-4f,
                    message: "the profile's ground colour");
                AssertColor(expected: _profile.FogColor, actual: RenderSettings.fogColor, tolerance: 1e-4f,
                    message: "the profile's fog colour");
            }
            finally
            {
                RenderSettings.sun = savedSun;
            }
        }

        [Test]
        public void FillMissing_KeepsTheScenesOwnFog_EvenWhenTheSkyFollowsTheHaze_NegativeTwin()
        {
            RequireProceduralSkyShader();
            Light savedSun = RenderSettings.sun;
            try
            {
                RenderSettings.skybox = NewMaterial(name: "Default-Skybox");
                RenderSettings.fog = true;
                RenderSettings.fogColor = Color.red;
                Light sun = NewDirectionalLight(shadows: LightShadows.None);
                RenderSettings.sun = sun;
                sun.transform.rotation = Quaternion.Euler(x: 50f, y: 30f, z: 0f);

                _applier.Apply(profile: _profile, options: Options(), mode: LookMode.FillMissing);

                Assert.AreSame(expected: _applier.ProceduralSkyMaterial, actual: RenderSettings.skybox);
                Assert.IsTrue(
                    condition: _applier.TryGetHazeColors(groundLinear: out Color ground, fogLinear: out Color _));
                Assert.Greater(arg1: ground.b, arg2: 0.2f, message: "the look's own sky still follows the haze");
                Assert.AreEqual(expected: Color.red, actual: RenderSettings.fogColor,
                    message: "the scene's fog is the scene's");
            }
            finally
            {
                RenderSettings.sun = savedSun;
            }
        }

        [Test]
        public void AClaimedFog_IsLeftToItsOwner_AndTheLooksFogReturnsOnRelease()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;
            RenderSettings.fog = false;
            _profile.FogFollowsHaze = false;
            System.IDisposable claim = _ownership.ClaimFog(owner: "world fog");
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = Color.red;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            Assert.AreEqual(expected: Color.red, actual: RenderSettings.fogColor,
                message: "the world's fog colour stays");
            Assert.AreEqual(expected: FogMode.Linear, actual: RenderSettings.fogMode, message: "and its mode");

            claim.Dispose();

            Assert.AreEqual(expected: _profile.FogColor, actual: RenderSettings.fogColor,
                message: "the look's fog is back");
            Assert.AreEqual(expected: _profile.FogMode, actual: RenderSettings.fogMode);
        }

        [Test]
        public void Revert_WhileTheFogIsClaimed_LeavesTheOwnersFog_NegativeTwin()
        {
            RenderSettings.skybox = null;
            RenderSettings.fog = false;
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            System.IDisposable claim = _ownership.ClaimFog(owner: "world fog");
            RenderSettings.fogColor = Color.green;

            _applier.Revert();

            Assert.AreEqual(expected: Color.green, actual: RenderSettings.fogColor,
                message: "a reverted look does not write over a claimed fog");
            Assert.IsTrue(condition: RenderSettings.fog);
            claim.Dispose();
            Assert.AreEqual(expected: Color.green, actual: RenderSettings.fogColor,
                message: "nor takes it back when the claim ends");
        }

        [Test]
        public void WithFogOn_AHorizonDomePaintsTheFogColour_AndARevertRemovesIt()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;
            RenderSettings.fog = false;

            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);

            GameObject dome = _applier.HorizonObject;
            Assert.IsNotNull(anObject: dome, message: "fog on and a sky drawn: the horizon takes the fog colour");
            Material material = dome.GetComponent<MeshRenderer>().sharedMaterial;
            Assert.AreEqual(expected: "CoreAI/Look/Horizon Fog", actual: material.shader.name);
            Assert.Greater(arg1: dome.GetComponent<MeshFilter>().sharedMesh.bounds.size.x, arg2: 1e6f,
                message: "never culled");

            _applier.Revert();
            Assert.IsNull(anObject: _applier.HorizonObject);
            Assert.IsTrue(condition: GameObject.Find(name: RenderSettingsLookApplier.HorizonObjectName) == null,
                message: "the dome is destroyed");
        }

        [Test]
        public void WithFogOff_OrTheSwitchOff_ThereIsNoHorizonDome_NegativeTwin()
        {
            RequireProceduralSkyShader();
            RenderSettings.skybox = null;

            _applier.Apply(profile: _profile, options: Options(options: GraphicsOptions.Default.WithFog(value: false)),
                mode: LookMode.Apply);
            Assert.IsNull(anObject: _applier.HorizonObject, message: "no fog, nothing to match");

            _profile.HorizonFollowsFog = false;
            _applier.Apply(profile: _profile, options: Options(), mode: LookMode.Apply);
            Assert.IsNull(anObject: _applier.HorizonObject, message: "the profile switched it off");
        }

        private static void AssertColor(Color expected, Color actual, float tolerance, string message)
        {
            Assert.AreEqual(expected: expected.r, actual: actual.r, delta: tolerance, message: message + " (red)");
            Assert.AreEqual(expected: expected.g, actual: actual.g, delta: tolerance, message: message + " (green)");
            Assert.AreEqual(expected: expected.b, actual: actual.b, delta: tolerance, message: message + " (blue)");
        }

        private static void WriteOwnersAmbient()
        {
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(r: 0.02f, g: 0.03f, b: 0.05f, a: 1f);
            RenderSettings.ambientEquatorColor = new Color(r: 0.02f, g: 0.03f, b: 0.05f, a: 1f);
            RenderSettings.ambientGroundColor = new Color(r: 0.01f, g: 0.01f, b: 0.01f, a: 1f);
        }

        private static void AssertOwnersAmbient(string when)
        {
            Assert.AreEqual(expected: AmbientMode.Trilight, actual: RenderSettings.ambientMode,
                message: "the owner's ambient mode stays " + when);
            Assert.AreEqual(expected: new Color(r: 0.02f, g: 0.03f, b: 0.05f, a: 1f),
                actual: RenderSettings.ambientSkyColor,
                message: "the owner's sky ambient stays " + when);
            Assert.AreEqual(expected: new Color(r: 0.01f, g: 0.01f, b: 0.01f, a: 1f),
                actual: RenderSettings.ambientGroundColor,
                message: "the owner's ground ambient stays " + when);
        }

        private static ResolvedGraphicsOptions Options(GraphicsOptions options = null)
        {
            return GraphicsOptionsResolver.Resolve(options: options ?? GraphicsOptions.Default,
                platformDefault: GraphicsQualityPreset.High);
        }

        private static void RequireProceduralSkyShader()
        {
            if (Shader.Find(name: RenderSettingsLookApplier.ProceduralSkyShaderName) == null)
                Assert.Ignore(message: "The built-in procedural sky shader is not available in this Editor.");
        }

        private Material NewMaterial(string name)
        {
            Shader shader = Shader.Find(name: RenderSettingsLookApplier.ProceduralSkyShaderName) ??
                            Shader.Find(name: "Hidden/InternalErrorShader");
            Material material = new(shader: shader) { name = name };
            _created.Add(item: material);
            return material;
        }

        private Light NewDirectionalLight(LightShadows shadows)
        {
            GameObject owner = new(name: "Look Test Light");
            _created.Add(item: owner);
            Light light = owner.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = shadows;
            return light;
        }

        private sealed class SilentLogger : IGameLogger
        {
            public void LogDebug(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogError(GameLogFeature feature, string message, Object context = null)
            {
            }
        }
    }
}
