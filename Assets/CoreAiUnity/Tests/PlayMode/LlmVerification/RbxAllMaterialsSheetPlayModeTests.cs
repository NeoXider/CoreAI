using System.Collections;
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
    /// Photographs EVERY catalogued <c>Enum.Material</c> as a contact sheet, so a human can spot a
    /// defective set — a wrong texture, an inverted normal, a stretched tile — instead of trusting
    /// that the files merely exist.
    /// <para>
    /// WHY: the castle scene only exercises the dozen or so materials it happens to use, so a broken
    /// entry anywhere else in the catalog stayed invisible. Slabs keep the default white
    /// <c>Part.Color</c> on purpose: a tint would hide exactly the defects this sheet exists to find.
    /// </para>
    /// </summary>
    public sealed class RbxAllMaterialsSheetPlayModeTests
    {
        // WHY: one material per frame, and the file named after it. Three per frame framed the middle
        // group correctly but still let half of each neighbour into the edges of the picture, and a
        // reviewer then cannot tell which of the five things on screen is the one being judged.
        private const int Columns = 1;

        // A material's pieces span about twenty studs; at forty apart the neighbours fall outside the
        // frame instead of leaking into its edges.
        private const float Spacing = 40f;

        private static readonly string[] Materials =
        {
            "Cobblestone", "Brick", "Slate", "Limestone", "Sandstone", "Granite",
            "Basalt", "Rock", "Concrete", "Marble", "Plaster", "Pavement",
            "Pebble", "CeramicTiles", "ClayRoofTiles", "RoofShingles", "Wood", "WoodPlanks",
            "Metal", "CorrodedMetal", "DiamondPlate", "Foil", "Grass", "LeafyGrass",
            "Ground", "Mud", "Sand", "Snow", "Ice", "CrackedLava",
            "Asphalt", "Fabric", "Carpet", "Leather", "Cardboard", "Rubber"
        };

        [UnityTest]
        [Timeout(timeout: 600000)]
        public IEnumerator EveryCataloguedMaterial_IsPhotographedForInspection()
        {
            LogAssert.ignoreFailingMessages = true;

            GameObject rig = BuildRig();
            GameObject worldObject = new(name: "MaterialSheetWorld");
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
                    operationName: "material sheet build", cancellationOnTimeout: null);
                Assert.IsTrue(condition: build.Result.Success, message: $"sheet Lua failed: {build.Result.Error}");

                // The binder materializes over several frames; wait until the count stops growing.
                int stable = 0;
                int last = -1;
                for (int frame = 0; frame < 600 && stable < 20; frame++)
                {
                    int now = Object.FindObjectsByType<MeshRenderer>(sortMode: FindObjectsSortMode.None).Length;
                    stable = now == last ? stable + 1 : 0;
                    last = now;
                    yield return null;
                }

                Assert.GreaterOrEqual(arg1: last, arg2: Materials.Length * 3,
                    message: "every material must materialize as slab, cylinder and ball before the sheet is shot");

                Camera camera = rig.GetComponentInChildren<Camera>();

                // WHY: the slabs stand in ONE row facing +z, so nothing occludes anything, and the
                // camera sits square in front of each group. A grid photographed from a corner put
                // every slab at an angle and at a different distance — useless for judging a texture.
                int sheet = 0;
                for (int first = 0; first < Materials.Length; first += Columns)
                {
                    int count = Mathf.Min(a: Columns, b: Materials.Length - first);
                    // WHY: two traps here. camera.aspect still reports the screen's ratio, because
                    // PlayModeCameraShot only binds its RenderTexture inside Capture. And Lua places
                    // parts in STUDS while the camera lives in metres, so deriving the distance from
                    // Spacing framed a view three and a half times too wide. Measure what actually
                    // rendered instead, and the units take care of themselves.
                    camera.aspect = (float)PlayModeCameraShot.Width / PlayModeCameraShot.Height;
                    Bounds group = GroupBounds(first: first, count: count);
                    float horizontalHalfAngle = Mathf.Atan(
                        f: Mathf.Tan(f: camera.fieldOfView * 0.5f * Mathf.Deg2Rad) * camera.aspect);
                    // The 1.15 is margin: framing the bounds exactly puts the outer pieces on the
                    // frame edge, where perspective clips them.
                    float distance = group.extents.x * 1.15f
                                     / Mathf.Max(a: Mathf.Tan(f: horizontalHalfAngle), b: 0.01f);
                    camera.transform.position = new Vector3(
                        x: group.center.x, y: group.center.y, z: group.max.z + distance + group.extents.z);
                    camera.transform.LookAt(worldPosition: group.center);
                    yield return null;
                    sheet++;
                    // WHY: the material's own name is the filename. An unlabelled contact sheet shows
                    // that something is wrong but not which material it is, which is most of its value.
                    PlayModeCameraShot.Capture(camera: camera,
                        path: PlayModeCameraShot.ArtifactPath(fileName: "material-" + Materials[first] + ".png"));
                    TestContext.WriteLine(value: "[MaterialSheet] sheet " + sheet + ": " +
                                                 string.Join(separator: ", ", value: Materials, startIndex: first,
                                                     count: count));
                }

                TestContext.WriteLine(value: "[MaterialSheet] " + Materials.Length + " materials, " +
                                             sheet + " sheets, " + last + " renderers");
            }
            finally
            {
                container?.Dispose();
                if (worldObject != null) Object.Destroy(obj: worldObject);

                if (rig != null) Object.Destroy(obj: rig);

                LogAssert.ignoreFailingMessages = false;
            }
        }

        /// <summary>World bounds of the pieces belonging to one group of materials.</summary>
        private static Bounds GroupBounds(int first, int count)
        {
            Bounds bounds = new();
            bool started = false;
            foreach (MeshRenderer renderer in
                     Object.FindObjectsByType<MeshRenderer>(sortMode: FindObjectsSortMode.None))
                for (int i = first; i < first + count; i++)
                {
                    if (!BelongsTo(renderer: renderer, material: Materials[i])) continue;

                    if (started)
                    {
                        bounds.Encapsulate(bounds: renderer.bounds);
                    }
                    else
                    {
                        bounds = renderer.bounds;
                        started = true;
                    }

                    break;
                }

            return started ? bounds : new Bounds(center: Vector3.zero, size: Vector3.one * 10f);
        }

        /// <summary>The suffix each shape's part name carries, so a name match can be exact.</summary>
        private static readonly string[] PieceSuffixes = { "Flat", "Round", "Ball" };

        /// <summary>Whether a renderer is one of the pieces built for <paramref name="material"/>.</summary>
        private static bool BelongsTo(MeshRenderer renderer, string material)
        {
            // WHY: matching on the "Mat_<material>" PREFIX made Sand swallow Sandstone and Wood swallow
            // WoodPlanks, so a group's bounds stretched across the whole row and the sheet photographed
            // all 36 materials at once. The name must match a piece exactly.
            for (Transform node = renderer.transform; node != null; node = node.parent)
            for (int i = 0; i < PieceSuffixes.Length; i++)
                if (node.name == "Mat_" + material + PieceSuffixes[i])
                    return true;

            return false;
        }

        /// <summary>Lua that lays every material out as an upright slab on a neutral plinth.</summary>
        private static string BuildLua()
        {
            StringBuilder lua = new();
            // WHY: a flat slab alone hides the two defects that matter most — box projection smearing
            // and a tile that is too fine or too coarse. Both are obvious on a curved surface, so every
            // material also gets a cylinder and a ball.
            lua.AppendLine(value: "local function piece(name, suffix, size, cframe, shape)");
            lua.AppendLine(value: "  local p = Instance.new(\"Part\")");
            lua.AppendLine(value: "  p.Name = \"Mat_\" .. name .. suffix");
            lua.AppendLine(value: "  p.Size = size");
            lua.AppendLine(value: "  p.CFrame = cframe");
            lua.AppendLine(value: "  p.Material = Enum.Material[name]");
            lua.AppendLine(value: "  p.Shape = shape");
            lua.AppendLine(value: "  p.Anchored = true");
            lua.AppendLine(value: "  p.Parent = workspace");
            lua.AppendLine(value: "end");
            lua.AppendLine(value: "local function slab(name, x, z)");
            lua.AppendLine(
                value: "  piece(name, \"Flat\", Vector3.new(9, 9, 1), CFrame.new(x - 5.5, 5, z), Enum.PartType.Block)");
            // A Cylinder runs along X, so a standing drum needs the quarter turn about Z.
            lua.AppendLine(
                value:
                "  piece(name, \"Round\", Vector3.new(9, 5, 5), CFrame.new(x + 1.5, 5, z) * CFrame.Angles(0, 0, math.rad(90)), Enum.PartType.Cylinder)");
            lua.AppendLine(
                value: "  piece(name, \"Ball\", Vector3.new(6, 6, 6), CFrame.new(x + 7.5, 3, z), Enum.PartType.Ball)");
            lua.AppendLine(value: "  local base = Instance.new(\"Part\")");
            lua.AppendLine(value: "  base.Name = \"Base_\" .. name");
            lua.AppendLine(value: "  base.Size = Vector3.new(18, 1, 8)");
            lua.AppendLine(value: "  base.CFrame = CFrame.new(x, 0.5, z)");
            lua.AppendLine(value: "  base.Material = Enum.Material.SmoothPlastic");
            lua.AppendLine(value: "  base.Color = Color3.fromRGB(70, 70, 74)");
            lua.AppendLine(value: "  base.Anchored = true");
            lua.AppendLine(value: "  base.Parent = workspace");
            lua.AppendLine(value: "end");
            for (int i = 0; i < Materials.Length; i++)
            {
                float x = i * Spacing;
                const float z = 0f;
                lua.AppendLine(value: $"slab(\"{Materials[i]}\", {x:0.##}, {z:0.##})");
            }

            lua.AppendLine(value: "return \"ok\"");
            return lua.ToString();
        }

        private static GameObject BuildRig()
        {
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(r: 0.34f, g: 0.39f, b: 0.47f);
            RenderSettings.ambientEquatorColor = new Color(r: 0.25f, g: 0.26f, b: 0.28f);
            RenderSettings.ambientGroundColor = new Color(r: 0.15f, g: 0.14f, b: 0.13f);
            RenderSettings.ambientIntensity = 1f;

            GameObject rig = new(name: "MaterialSheetRig");
            GameObject cameraObject = new(name: "MaterialSheetCamera");
            cameraObject.transform.SetParent(p: rig.transform);
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.fieldOfView = 60f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 600f;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(r: 0.55f, g: 0.71f, b: 0.87f);
            cameraObject.tag = "MainCamera";

            GameObject lightObject = new(name: "MaterialSheetSun");
            lightObject.transform.SetParent(p: rig.transform);
            Light sun = lightObject.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.15f;
            sun.color = new Color(r: 1f, g: 0.96f, b: 0.9f);
            sun.shadows = LightShadows.Soft;
            // WHY: under SRP the pipeline picks the main light from RenderSettings.sun when it is set,
            // and a light built at runtime is not registered there. Without this the sheet was lit by
            // ambient alone — every material photographed at about 42% of its own albedo, which made
            // several perfectly good sets look "too dark" and nearly got them replaced.
            RenderSettings.sun = sun;
            // WHY: the slabs face +z and the camera sits at +z, so a sun aimed along +z lights their
            // BACK and every material is photographed on ambient alone — which read as "everything is
            // too dark" and nearly cost several sets a replacement they did not need. Aim it back
            // along -z, high and slightly to the right, so the face being judged is the face that is lit.
            lightObject.transform.rotation = Quaternion.Euler(x: 40f, y: 205f, z: 0f);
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
