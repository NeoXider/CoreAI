using System.Collections;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.LuaCs;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Mods.Rbx.Binding;
using CoreAI.Scripting;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using VContainer;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Proves a script-authored <c>MaterialVariant</c> actually reaches the screen. The EditMode
    /// rendering tests run a fake texture loader, so they prove the plumbing and nothing about
    /// pixels; this photographs three slabs — plain Brick, Brick wearing a grass-albedo variant,
    /// and plain Grass — and asserts the variant slab moved away from brick and towards grass.
    /// </summary>
    public sealed class RbxMaterialVariantRenderPlayModeTests
    {
        private const string GrassColor = "CoreAIRbxTextures/Grass001_1K-JPG_Color";
        private const string GrassNormal = "CoreAIRbxTextures/Grass001_1K-JPG_NormalGL";
        private const string GrassRough = "CoreAIRbxTextures/Grass001_1K-JPG_Roughness";

        [UnityTest]
        [Timeout(timeout: 300000)]
        public IEnumerator ScriptAuthoredVariant_RepaintsThePartOnScreen()
        {
            // WHY the device check comes first: this test proves the variant REPAINTS the part, and it
            // proves it by rendering into a RenderTexture and reading pixels back. On a batchmode run
            // started with -nographics there is no device, RenderTexture.Create fails, and BOTH readbacks
            // return the same default colour — which reads exactly like "the override never reached the
            // shader" while proving nothing about the material pipeline. This failure was invisible until
            // 2026-09-10, because the whole PlayMode run aborted before reaching this fixture.
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(message: "No graphics device (batchmode -nographics): a RenderTexture cannot be created, "
                                       + "so a rendered-pixel comparison cannot say anything about the variant.");

            LogAssert.ignoreFailingMessages = true;

            GameObject rig = BuildRig();
            GameObject worldObject = new(name: "VariantWorld");
            RbxWorldHost world = worldObject.AddComponent<RbxWorldHost>();
            world.Initialize();

            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();
            IObjectResolver container = builder.Build();
            ActorContext actor = container.Resolve<IActorIdentityProvider>()
                .GetActorContext(roleId: BuiltInAgentRoleIds.Agent);

            LuaCsModStack stack = LuaCsModRuntimeFactory.Create(options: new LuaCsModStackOptions
            {
                Logger = GameLoggerUnscopedFallback.Instance,
                CommandSink = new NullSink(),
                ModStore = null,
                Log = Log.Instance,
                Capabilities = LuaCapabilities.All,
                OneOffCapabilities = LuaCapabilities.All & ~LuaCapabilities.Full,
                RbxApi = new LuaCsRbxApiBindings(
                    registry: world.Registry,
                    game: world.Game,
                    partSink: world.Binder,
                    cameraRig: world.CameraRig,
                    pickSource: world.PickSource)
            });

            try
            {
                Task<LuaTool.LuaResult> build =
                    stack.ToolExecutor.ExecuteAsync(code: BuildLua(), actorContext: actor,
                        cancellationToken: CancellationToken.None);
                yield return PlayModeTestAwait.WaitTask(task: build, timeoutSeconds: 120f,
                    operationName: "variant build", cancellationOnTimeout: null);
                Assert.IsTrue(condition: build.Result.Success, message: "variant Lua failed: " + build.Result.Error);

                int stable = 0;
                int last = -1;
                for (int frame = 0; frame < 600 && stable < 20; frame++)
                {
                    int now = Object.FindObjectsByType<MeshRenderer>(sortMode: FindObjectsSortMode.None).Length;
                    stable = now == last ? stable + 1 : 0;
                    last = now;
                    yield return null;
                }

                Camera camera = rig.GetComponentInChildren<Camera>();
                camera.aspect = 16f / 9f;
                // WHY: the sun travels towards -z, so the lit faces of the slabs are the +z ones.
                // Shooting from -z photographed their shadowed backs and every slab came out a
                // near-black blue, which is unmeasurable.
                camera.transform.position = new Vector3(x: 0f, y: 1.4f, z: 8.5f);
                camera.transform.LookAt(worldPosition: new Vector3(x: 0f, y: 1.4f, z: 0f));
                yield return null;

                Texture2D shot = Capture(camera: camera);
                try
                {
                    File.WriteAllBytes(path: ArtifactPath(fileName: "materialvariant-render.png"),
                        bytes: shot.EncodeToPNG());

                    Color plainBrick = MeanOf(image: shot, camera: camera, partName: "PlainBrick");
                    Color variant = MeanOf(image: shot, camera: camera, partName: "VariantBrick");
                    Color plainGrass = MeanOf(image: shot, camera: camera, partName: "PlainGrass");

                    TestContext.WriteLine(value: "[Variant] plainBrick=" + Describe(color: plainBrick) +
                                                 " variant=" + Describe(color: variant) + " plainGrass=" +
                                                 Describe(color: plainGrass));

                    float toBrick = Distance(left: variant, right: plainBrick);
                    float toGrass = Distance(left: variant, right: plainGrass);

                    Assert.Greater(arg1: toBrick, arg2: 0.12f,
                        message: "the variant slab still renders like plain Brick, so the ColorMap override " +
                                 "never reached the shader (brick=" + Describe(color: plainBrick) +
                                 " variant=" + Describe(color: variant) + ")");
                    Assert.Less(arg1: toGrass, arg2: toBrick,
                        message: "the variant slab must sit closer to the grass albedo it was given than to " +
                                 "its base Brick (toGrass=" + toGrass.ToString(format: "0.###") +
                                 " toBrick=" + toBrick.ToString(format: "0.###") + ")");
                }
                finally
                {
                    Object.DestroyImmediate(obj: shot);
                }
            }
            finally
            {
                container?.Dispose();
                if (worldObject != null) Object.Destroy(obj: worldObject);

                if (rig != null) Object.Destroy(obj: rig);

                LogAssert.ignoreFailingMessages = false;
            }
        }

        /// <summary>Three slabs in a row: plain Brick, Brick wearing the variant, plain Grass.</summary>
        private static string BuildLua()
        {
            StringBuilder lua = new();
            lua.AppendLine(value: "local mv = Instance.new(\"MaterialVariant\")");
            lua.AppendLine(value: "mv.Name = \"GrassyBrick\"");
            lua.AppendLine(value: "mv.BaseMaterial = Enum.Material.Brick");
            lua.AppendLine(value: "mv.ColorMap = \"" + GrassColor + "\"");
            lua.AppendLine(value: "mv.NormalMap = \"" + GrassNormal + "\"");
            lua.AppendLine(value: "mv.RoughnessMap = \"" + GrassRough + "\"");
            lua.AppendLine(value: "mv.StudsPerTile = 8");
            lua.AppendLine(value: "mv.Parent = game:GetService(\"MaterialService\")");
            lua.AppendLine(value: "local function slab(name, x, material, variant)");
            lua.AppendLine(value: "  local p = Instance.new(\"Part\")");
            lua.AppendLine(value: "  p.Name = name");
            lua.AppendLine(value: "  p.Size = Vector3.new(9, 9, 1)");
            lua.AppendLine(value: "  p.CFrame = CFrame.new(x, 5, 0)");
            lua.AppendLine(value: "  p.Material = material");
            lua.AppendLine(value: "  if variant then p.MaterialVariant = variant end");
            lua.AppendLine(value: "  p.Anchored = true");
            lua.AppendLine(value: "  p.Parent = workspace");
            lua.AppendLine(value: "end");
            lua.AppendLine(value: "slab(\"PlainBrick\", -11, Enum.Material.Brick, nil)");
            lua.AppendLine(value: "slab(\"VariantBrick\", 0, Enum.Material.Brick, \"GrassyBrick\")");
            lua.AppendLine(value: "slab(\"PlainGrass\", 11, Enum.Material.Grass, nil)");
            lua.AppendLine(value: "return \"ok\"");
            return lua.ToString();
        }

        private static Texture2D Capture(Camera camera)
        {
            RenderTexture target = new(width: 1600, height: 900, depth: 24, format: RenderTextureFormat.ARGB32)
                { antiAliasing = 4 };
            Texture2D image = new(width: 1600, height: 900, textureFormat: TextureFormat.RGB24, mipChain: false);
            RenderTexture previousActive = RenderTexture.active;
            RenderTexture previousTarget = camera.targetTexture;
            try
            {
                camera.targetTexture = target;
                UnityEngine.Rendering.RenderPipeline.StandardRequest request =
                    new() { destination = target };
                if (UnityEngine.Rendering.RenderPipeline.SupportsRenderRequest(camera: camera, data: request))
                    UnityEngine.Rendering.RenderPipeline.SubmitRenderRequest(camera: camera, data: request);
                else
                    camera.Render();

                RenderTexture.active = target;
                image.ReadPixels(source: new Rect(x: 0, y: 0, width: 1600, height: 900), destX: 0, destY: 0);
                image.Apply();
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                target.Release();
                Object.DestroyImmediate(obj: target);
            }

            return image;
        }

        /// <summary>
        /// Mean colour of the middle of the named part as it actually landed on screen.
        /// WHY: sampling guessed fractions of the frame put the outer two bands on the sky, so the
        /// measurement compared background against background. The renderer's own projected bounds
        /// cannot drift out of the sample the way a hand-picked band can.
        /// </summary>
        private static Color MeanOf(Texture2D image, Camera camera, string partName)
        {
            MeshRenderer renderer = FindRenderer(partName: partName);
            Assert.IsNotNull(anObject: renderer, message: "no renderer materialized for part '" + partName + "'");

            // WHY: WorldToScreenPoint answers in the camera's own pixel rect, which in batchmode is
            // the tiny offscreen window, not the 1600x900 RenderTexture this shot is taken into. Every
            // sample then landed near the bottom-left corner and measured sky. Viewport coordinates
            // are resolution-independent, so they survive the mismatch.
            Bounds bounds = renderer.bounds;
            Vector3 min = camera.WorldToViewportPoint(position: bounds.min);
            Vector3 max = camera.WorldToViewportPoint(position: bounds.max);
            float centreX = (min.x + max.x) * 0.5f * image.width;
            float centreY = (min.y + max.y) * 0.5f * image.height;
            // Half the projected extent keeps the sample well inside the slab, away from its edges
            // and from whatever stands behind them.
            float halfX = Mathf.Abs(f: max.x - min.x) * 0.25f * image.width;
            float halfY = Mathf.Abs(f: max.y - min.y) * 0.25f * image.height;

            int x0 = Mathf.Clamp(value: Mathf.RoundToInt(f: centreX - halfX), min: 0, max: image.width - 1);
            int x1 = Mathf.Clamp(value: Mathf.RoundToInt(f: centreX + halfX), min: 0, max: image.width - 1);
            int y0 = Mathf.Clamp(value: Mathf.RoundToInt(f: centreY - halfY), min: 0, max: image.height - 1);
            int y1 = Mathf.Clamp(value: Mathf.RoundToInt(f: centreY + halfY), min: 0, max: image.height - 1);
            Assert.Greater(arg1: x1 - x0, arg2: 4,
                message: "part '" + partName + "' is not on screen wide enough to sample");
            Assert.Greater(arg1: y1 - y0, arg2: 4,
                message: "part '" + partName + "' is not on screen tall enough to sample");

            double r = 0d;
            double g = 0d;
            double b = 0d;
            int count = 0;
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                Color pixel = image.GetPixel(x: x, y: y);
                r += pixel.r;
                g += pixel.g;
                b += pixel.b;
                count++;
            }

            return count == 0
                ? Color.black
                : new Color(r: (float)(r / count), g: (float)(g / count), b: (float)(b / count));
        }

        /// <summary>The renderer under the GameObject the binder named after this part.</summary>
        private static MeshRenderer FindRenderer(string partName)
        {
            foreach (MeshRenderer renderer in
                     Object.FindObjectsByType<MeshRenderer>(sortMode: FindObjectsSortMode.None))
                for (Transform node = renderer.transform; node != null; node = node.parent)
                    if (node.name == partName)
                        return renderer;

            return null;
        }

        private static float Distance(Color left, Color right)
        {
            float dr = left.r - right.r;
            float dg = left.g - right.g;
            float db = left.b - right.b;
            return Mathf.Sqrt(f: dr * dr + dg * dg + db * db);
        }

        private static string Describe(Color color)
        {
            return "(" + Mathf.RoundToInt(f: color.r * 255f) + "," +
                   Mathf.RoundToInt(f: color.g * 255f) + "," + Mathf.RoundToInt(f: color.b * 255f) + ")";
        }

        private static string ArtifactPath(string fileName)
        {
            string projectRoot = Directory.GetParent(path: Application.dataPath)?.FullName
                                 ?? Directory.GetCurrentDirectory();
            string folder = Path.Combine(path1: projectRoot, path2: "artifacts");
            Directory.CreateDirectory(path: folder);
            return Path.Combine(path1: folder, path2: fileName);
        }

        private static GameObject BuildRig()
        {
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(r: 0.34f, g: 0.39f, b: 0.47f);
            RenderSettings.ambientEquatorColor = new Color(r: 0.25f, g: 0.26f, b: 0.28f);
            RenderSettings.ambientGroundColor = new Color(r: 0.15f, g: 0.14f, b: 0.13f);
            RenderSettings.ambientIntensity = 1f;

            GameObject rig = new(name: "VariantRig");
            GameObject cameraObject = new(name: "VariantCamera");
            cameraObject.transform.SetParent(p: rig.transform);
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.fieldOfView = 60f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 600f;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(r: 0.55f, g: 0.71f, b: 0.87f);
            cameraObject.tag = "MainCamera";

            GameObject lightObject = new(name: "VariantSun");
            lightObject.transform.SetParent(p: rig.transform);
            Light sun = lightObject.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.15f;
            sun.shadows = LightShadows.Soft;
            lightObject.transform.rotation = Quaternion.Euler(x: 40f, y: 205f, z: 0f);
            RenderSettings.sun = sun;
            return rig;
        }

        private sealed class NullSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
