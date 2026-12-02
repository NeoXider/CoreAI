using System.Collections;
using System.Collections.Generic;
using System.IO;
using CoreAI.Look;
using CoreAI.Look.Urp;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Rendered proof that the default look reaches the frame: with post-processing on, an HDR surface
    /// (what Neon renders as) blooms into a halo; with it off, the same ring of pixels stays dark. The
    /// metric is the mean luminance of a ring masked around the sphere's silhouette, never a whole-frame
    /// mean. Every frame is also written to <c>artifacts/look/</c> for a person to look at.
    /// </summary>
    /// <remarks>
    /// WHY an HDR target: URP gives a camera that renders into a texture an intermediate colour buffer in
    /// that texture's own format. An 8-bit target clamps the 6.0 sphere to 1.0 before bloom runs, so only
    /// the soft knee below the threshold (about 6% of a clamped pixel) can bloom; on screen the buffer is
    /// HDR, and the half-float target here is that screen path.
    /// </remarks>
    public sealed class UrpLookBloomPlayModeTests
    {
        private const int Size = 128;
        private const float RingInnerPixels = 38f;
        private const float RingOuterPixels = 56f;
        private const float CoreRadiusPixels = 12f;
        private const float SphereBrightness = 6f;

        private readonly List<Object> _created = new();
        private readonly List<LifetimeScope> _scopes = new();
        private string _outputFolder;

        [SetUp]
        public void SetUp()
        {
            string projectRoot = Directory.GetParent(path: Application.dataPath)?.FullName
                                 ?? Directory.GetCurrentDirectory();
            _outputFolder = Path.Combine(path1: projectRoot, path2: "artifacts", path3: "look");
            Directory.CreateDirectory(path: _outputFolder);
        }

        [TearDown]
        public void TearDown()
        {
            // WHY disposed now and not left to Destroy: a destroyed scope reverts its look only at the end
            // of the frame, and until then its applier still writes its options into every camera that
            // begins rendering, including the next test's.
            foreach (LifetimeScope scope in _scopes)
                if (scope != null)
                    scope.Dispose();

            _scopes.Clear();
            foreach (Object created in _created)
                if (created != null)
                    Object.Destroy(obj: created);

            _created.Clear();
        }

        [Test]
        public void CameraCapture_ExcludesStackedHudAndRefusesAnOverlaySource()
        {
            Shader unlit = RequireRendering();
            GameObject baseObject = new(name: "Capture Base");
            GameObject overlayObject = new(name: "Capture HUD");
            _created.Add(item: baseObject);
            _created.Add(item: overlayObject);
            Camera baseCamera = baseObject.AddComponent<Camera>();
            baseCamera.enabled = false;
            baseCamera.cullingMask = 0;
            baseCamera.clearFlags = CameraClearFlags.SolidColor;
            baseCamera.backgroundColor = Color.red;
            baseCamera.allowHDR = false;
            Camera overlay = overlayObject.AddComponent<Camera>();
            overlay.enabled = true;
            overlay.cullingMask = 1 << 30;
            overlay.GetUniversalAdditionalCameraData().renderType = CameraRenderType.Overlay;
            baseCamera.GetUniversalAdditionalCameraData().cameraStack.Add(item: overlay);

            GameObject hud = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
            _created.Add(item: hud);
            hud.layer = 30;
            hud.transform.position = Vector3.forward * 2;
            Material blue = new(shader: unlit) { color = Color.blue };
            _created.Add(item: blue);
            hud.GetComponent<MeshRenderer>().sharedMaterial = blue;

            Texture2D decoded = new(width: 2, height: 2);
            _created.Add(item: decoded);
            CoreAI.Ai.AiAttachment photo = baseCamera.CaptureAiAttachment(maxSide: 128);
            Assert.IsTrue(condition: decoded.LoadImage(data: photo.Memory.ToArray()));
            Color center = decoded.GetPixel(x: decoded.width / 2, y: decoded.height / 2);
            Assert.Greater(arg1: center.r, arg2: center.b + 0.5f);
            System.NotSupportedException error = Assert.Throws<System.NotSupportedException>(
                code: () => overlay.CaptureAiAttachment(maxSide: 128));
            StringAssert.Contains(expected: "Overlay cameras", actual: error.Message);
            Assert.IsNull(anObject: baseCamera.targetTexture);
            Assert.AreSame(expected: overlay, actual: baseCamera.GetUniversalAdditionalCameraData().cameraStack[index: 0]);
        }

        [Test]
        public void PostProcessingSwitch_DecidesWhetherAnHdrSurfaceBlooms()
        {
            Shader unlit = RequireRendering();
            Camera camera = BuildRig(unlit: unlit);
            RenderTexture target = CreateHdrTarget();
            CoreAiLookProfile profile = CoreAiLookProfile.CreateDefault();
            profile.RealtimeReflectionProbe = false;
            _created.Add(item: profile);
            UrpLookApplier applier = new();
            try
            {
                applier.Apply(profile: profile, options: Options(postProcessing: true), mode: LookMode.Apply);
                Assert.IsTrue(condition: camera.GetUniversalAdditionalCameraData().renderPostProcessing,
                    message: "the look switches post-processing on for the game camera");
                Texture2D withPostImage = Render(camera: camera, target: target, fileName: "bloom_applier_post_on.png");

                applier.Apply(profile: profile, options: Options(postProcessing: false), mode: LookMode.Apply);
                Assert.IsFalse(condition: camera.GetUniversalAdditionalCameraData().renderPostProcessing,
                    message: "the option switches post-processing off for the same camera");
                Texture2D withoutPostImage =
                    Render(camera: camera, target: target, fileName: "bloom_applier_post_off.png");

                AssertBloomOnlyWithPost(withPostImage: withPostImage, withoutPostImage: withoutPostImage);
            }
            finally
            {
                applier.Revert();
            }
        }

        [UnityTest]
        public IEnumerator DefaultLookOfAScope_ReachesTheFrame_AndTheGraphicsOptionTurnsPostOff()
        {
            Shader unlit = RequireRendering();
            Camera camera = BuildRig(unlit: unlit);
            RenderTexture target = CreateHdrTarget();
            CoreAiLookProfile profile = CoreAiLookProfile.CreateDefault();
            profile.RealtimeReflectionProbe = false;
            _created.Add(item: profile);
            CoreAiLookSettings settings = new()
            {
                Profile = profile,
                // WHY no preset: the platform default preset must carry post-processing on by itself; fog
                // and sky are off only so the ring around the sphere has a black background.
                StoreOverride = new InMemoryGraphicsOptionsStore(initial: new GraphicsOptions(fog: false, sky: false))
            };
            LifetimeScope scope = LifetimeScope.Create(builder => builder.RegisterCoreAiLook(settings: settings),
                name: "Look Bloom Scope");
            _scopes.Add(item: scope);
            _created.Add(item: scope.gameObject);
            yield return null;
            yield return null;

            ICoreAiLookApplier applier = scope.Container.Resolve<ICoreAiLookApplier>();
            Assert.IsInstanceOf<UrpLookApplier>(actual: applier,
                message: "with URP active the scope applies the URP look");
            Volume volume = ((UrpLookApplier)applier).Volume;
            Assert.IsNotNull(anObject: volume, message: "the URP look builds its global Volume");
            Assert.IsTrue(
                condition: volume.sharedProfile.TryGet(component: out Bloom bloom) && bloom.active &&
                           bloom.intensity.value > 0f,
                message: "the default Volume carries an active bloom");
            Assert.IsTrue(condition: volume.sharedProfile.TryGet(component: out Tonemapping tonemapping) &&
                                     tonemapping.mode.value != TonemappingMode.None,
                message: "the default Volume tonemaps");
            UniversalAdditionalCameraData data = camera.GetComponent<UniversalAdditionalCameraData>();
            Assert.IsNotNull(anObject: data, message: "the look gives the scene camera URP camera data");
            Assert.IsTrue(condition: data.renderPostProcessing,
                message: "the platform default preset renders post-processing");
            Assert.AreNotEqual(expected: AntialiasingMode.None, actual: data.antialiasing,
                message: "the default preset anti-aliases");
            Texture2D withPostImage = Render(camera: camera, target: target, fileName: "bloom_scope_post_on.png");

            IGraphicsOptionsService options = scope.Container.Resolve<IGraphicsOptionsService>();
            options.SetOptions(options: options.Options.WithPostProcessing(value: false));
            Assert.IsFalse(condition: data.renderPostProcessing,
                message: "the Graphics page option switches post-processing off");
            Texture2D withoutPostImage = Render(camera: camera, target: target, fileName: "bloom_scope_post_off.png");

            AssertBloomOnlyWithPost(withPostImage: withPostImage, withoutPostImage: withoutPostImage);
        }

        private static Shader RequireRendering()
        {
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset))
                Assert.Ignore(message: "URP is not the active render pipeline.");

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore(message: "Rendering needs a graphics device.");

            if (!SystemInfo.SupportsRenderTextureFormat(format: RenderTextureFormat.DefaultHDR))
                Assert.Ignore(message: "This device has no HDR render texture format.");

            Shader unlit = Shader.Find(name: "Universal Render Pipeline/Unlit");
            if (unlit == null) Assert.Ignore(message: "The URP Unlit shader is not available.");

            return unlit;
        }

        private static void AssertBloomOnlyWithPost(Texture2D withPostImage, Texture2D withoutPostImage)
        {
            float withCore = DiscLuminance(image: withPostImage, innerRadius: 0f, outerRadius: CoreRadiusPixels);
            float withoutCore = DiscLuminance(image: withoutPostImage, innerRadius: 0f, outerRadius: CoreRadiusPixels);
            float withRing = DiscLuminance(image: withPostImage, innerRadius: RingInnerPixels,
                outerRadius: RingOuterPixels);
            float withoutRing = DiscLuminance(image: withoutPostImage, innerRadius: RingInnerPixels,
                outerRadius: RingOuterPixels);
            string numbers = "core with " + withCore + ", core without " + withoutCore + ", ring with " + withRing +
                             ", ring without " + withoutRing;
            TestContext.WriteLine(value: "[Look] " + numbers);
            Assert.Greater(arg1: withoutCore, arg2: 1f,
                message: "without post-processing the sphere keeps its HDR value (" +
                         numbers + ")");
            Assert.Greater(arg1: withCore, arg2: 0.5f,
                message: "with post-processing the tonemapped sphere is still bright (" +
                         numbers + ")");
            Assert.Less(arg1: withCore, arg2: withoutCore,
                message: "tonemapping compresses the HDR sphere (" + numbers + ")");
            Assert.Greater(arg1: withRing, arg2: withoutRing + 0.01f,
                message: "bloom must light the ring around the HDR sphere only while post-processing is on (" +
                         numbers + ")");
        }

        private static ResolvedGraphicsOptions Options(bool postProcessing)
        {
            return GraphicsOptionsResolver.Resolve(
                options: new GraphicsOptions(preset: GraphicsQualityPreset.High, postProcessing: postProcessing,
                    fog: false, sky: false),
                platformDefault: GraphicsQualityPreset.High);
        }

        private RenderTexture CreateHdrTarget()
        {
            RenderTexture target = new(width: Size, height: Size, depth: 24, format: RenderTextureFormat.DefaultHDR);
            _created.Add(item: target);
            return target;
        }

        private Camera BuildRig(Shader unlit)
        {
            GameObject cameraObject = new(name: "Look Bloom Camera");
            _created.Add(item: cameraObject);
            cameraObject.transform.position = new Vector3(x: 0f, y: 0f, z: -4f);
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.fieldOfView = 30f;
            camera.allowHDR = true;

            GameObject sphere = GameObject.CreatePrimitive(type: PrimitiveType.Sphere);
            _created.Add(item: sphere);
            Material material = new(shader: unlit);
            _created.Add(item: material);
            material.SetColor(name: "_BaseColor",
                value: new Color(r: SphereBrightness, g: SphereBrightness, b: SphereBrightness, a: 1f));
            sphere.GetComponent<Renderer>().sharedMaterial = material;
            return camera;
        }

        private Texture2D Render(Camera camera, RenderTexture target, string fileName)
        {
            RenderPipeline.StandardRequest request = new() { destination = target };
            RenderTexture previous = RenderTexture.active;
            if (RenderPipeline.SupportsRenderRequest(camera: camera, data: request))
            {
                RenderPipeline.SubmitRenderRequest(camera: camera, data: request);
            }
            else
            {
                camera.targetTexture = target;
                camera.Render();
                camera.targetTexture = null;
            }

            Texture2D image = new(width: Size, height: Size, textureFormat: TextureFormat.RGBAFloat, mipChain: false,
                linear: true);
            _created.Add(item: image);
            RenderTexture.active = target;
            image.ReadPixels(source: new Rect(x: 0, y: 0, width: Size, height: Size), destX: 0, destY: 0);
            image.Apply();
            RenderTexture.active = previous;
            WritePng(linearImage: image, fileName: fileName);
            return image;
        }

        private void WritePng(Texture2D linearImage, string fileName)
        {
            Texture2D png = new(width: Size, height: Size, textureFormat: TextureFormat.RGBA32, mipChain: false);
            try
            {
                Color[] pixels = linearImage.GetPixels();
                for (int index = 0; index < pixels.Length; index++)
                {
                    Color linear = pixels[index];
                    pixels[index] = new Color(r: Mathf.Clamp01(value: linear.r), g: Mathf.Clamp01(value: linear.g),
                        b: Mathf.Clamp01(value: linear.b), a: 1f).gamma;
                }

                png.SetPixels(colors: pixels);
                png.Apply();
                File.WriteAllBytes(path: Path.Combine(path1: _outputFolder, path2: fileName), bytes: png.EncodeToPNG());
            }
            finally
            {
                Object.Destroy(obj: png);
            }
        }

        /// <summary>Mean linear luminance of the annulus between the two radii around the frame centre.</summary>
        private static float DiscLuminance(Texture2D image, float innerRadius, float outerRadius)
        {
            float centre = (Size - 1) * 0.5f;
            float sum = 0f;
            int count = 0;
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                float dx = x - centre;
                float dy = y - centre;
                float distance = Mathf.Sqrt(f: dx * dx + dy * dy);
                if (distance < innerRadius || distance > outerRadius) continue;

                Color pixel = image.GetPixel(x: x, y: y);
                sum += 0.2126f * pixel.r + 0.7152f * pixel.g + 0.0722f * pixel.b;
                count++;
            }

            return count == 0 ? 0f : sum / count;
        }
    }
}
