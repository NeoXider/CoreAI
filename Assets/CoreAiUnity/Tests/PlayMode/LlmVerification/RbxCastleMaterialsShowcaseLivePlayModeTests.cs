using System;
using System.Collections;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Live materials-and-shapes benchmark: one natural-language prompt makes the built-in Agent
    /// build a medieval castle through the Rbx API (<c>Instance.new("Part")</c>, <c>Material</c>,
    /// <c>Shape</c>), and the scene is then measured through Lua — distinct <c>Enum.Material</c> values,
    /// all five <c>Enum.PartType</c> shapes, part count — and photographed to
    /// <c>artifacts/castle-showcase-&lt;model&gt;.png</c> for a human verdict on the materials.
    /// Self-skips when no live backend is configured (see RUNNING_LIVE_TESTS.md).
    /// </summary>
    public sealed class RbxCastleMaterialsShowcaseLivePlayModeTests
    {
        private const string CastlePrefix = "Castle";
        private const int MinParts = 40;
        private const int MinDistinctMaterials = 12;
        private const int RequiredShapes = 5;

        // WHY: the 3000 s run budget plus harness build, the 60 s Lua measurement and the screenshot;
        // LiveTestRequestScope caps the run wait so the test's own cancelling wait fires first.
        private const int TestTimeoutMs = 3_600_000;

        // WHY: one giant execute_lua call asks a small local model for ~10k tokens in a single
        // generation, which is where ling-3.0-tiny wedged for the whole 1800s transport budget. Section
        // by section is also how the G6 benchmark phrases it, so both graders exercise the same shape.
        private const string Prompt =
            "Build a medieval castle with the Roblox API, SECTION BY SECTION. Make one execute_lua call " +
            "per section and keep calling until the castle is finished; each call should be SHORT (about " +
            "8-14 parts) so it never runs long. Sections, in order: (1) grass ground plate and a sand path, " +
            "(2) the four outer walls in Cobblestone, (3) four round Cylinder towers in Limestone or " +
            "Granite, (4) their conical roofs from CornerWedge quadrants plus a Ball finial on each, " +
            "(5) the gatehouse with a Metal portcullis and a WoodPlanks drawbridge, (6) the keep with a " +
            "Wedge gable roof in Slate or ClayRoofTiles, (7) courtyard props on Marble - a well, crates, " +
            "barrels, benches, (8) Fabric banners, Neon torches, Glass windows and Wood beams.\n\n" +
            "Rules for every part: Instance.new('Part'), a distinct Name starting with 'Castle', explicit " +
            "Size (Vector3) and CFrame, Anchored = true, Parent = workspace. One unit is one stud; keep the " +
            "whole castle inside x/z of -64..64 and y of 0..96, footprint about 40 x 40 studs. A vertical " +
            "Cylinder needs CFrame.Angles(0, 0, math.rad(90)) because a Cylinder runs along X.\n\n" +
            "The scene is graded on at least 40 parts, at least 12 DIFFERENT Enum.Material values, and all " +
            "five Enum.PartType shapes (Block, Cylinder, Wedge, CornerWedge, Ball). Pick the material each " +
            "surface would really be made of and give it a natural Color3.fromRGB tint that keeps the " +
            "texture visible. Lua 5.2 syntax only: no '+=', no 'continue', no type annotations.\n\n" +
            "BEFORE YOU FINISH: run one more execute_lua that walks workspace:GetDescendants() and " +
            "returns the set of Enum.PartType and Enum.Material values you actually used. If any of " +
            "the five shapes is missing, add parts that use it - CornerWedge is the one most often " +
            "forgotten, so put it in conical roof quadrants or corner braces - and check again.";

        private const string MeasureLua =
            "local parts, mats, shapes = 0, {}, {}\n" +
            "for _, inst in ipairs(workspace:GetDescendants()) do\n" +
            "  if inst:IsA('Part') and string.sub(inst.Name, 1, 6) == 'Castle' then\n" +
            "    parts = parts + 1\n" +
            "    mats[(string.gsub(tostring(inst.Material), '^Enum%.%w+%.', ''))] = true\n" +
            "    shapes[(string.gsub(tostring(inst.Shape), '^Enum%.%w+%.', ''))] = true\n" +
            "  end\n" +
            "end\n" +
            "local m, s = {}, {}\n" +
            "for k in pairs(mats) do table.insert(m, k) end\n" +
            "for k in pairs(shapes) do table.insert(s, k) end\n" +
            "table.sort(m); table.sort(s)\n" +
            "return parts .. '|' .. table.concat(m, ',') .. '|' .. table.concat(s, ',')";

        private LiveTestRequestScope _requests;
        private PlayModeProductionLikeLlmHandle _handle;
        private AgentLiveHarness.Setup _setup;
        private GameObject _rig;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: TestTimeoutMs);
            LogAssert.ignoreFailingMessages = true;
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            // WHY: a framework timeout skips the test body's cleanup, and Dispose alone does not cancel, so
            // the abandoned castle turn is cancelled here and allowed to unwind before the setup and client
            // are disposed.
            if (_requests != null)
            {
                yield return _requests.CancelAllAndDrain();
                _requests = null;
            }

            if (_rig != null)
            {
                UnityEngine.Object.Destroy(obj: _rig);
                _rig = null;
            }

            _setup?.Dispose();
            _setup = null;
            _handle?.Dispose();
            _handle = null;

            LogAssert.ignoreFailingMessages = false;
            yield return null;
        }

        [UnityTest]
        [Timeout(timeout: TestTimeoutMs)]
        public IEnumerator Agent_BuildsCastle_WithTwelveMaterialsAndAllFiveShapes()
        {
            // WHY: yield before any skip, and this live showcase photographs the built castle.
            yield return null;
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(message: "The live castle showcase needs a graphics device to verify the build.");
            // WHY: [UnitySetUp] runs in a different LogAssert scope than the [UnityTest] body in PlayMode.
            LogAssert.ignoreFailingMessages = true;
            TestContext.WriteLine(value: "[CastleShowcase] === TEST START ===");

            // WHY: per-request, not per-run. A section takes a small local model a couple of minutes;
            // 600s aborts a wedged generation while the 3000s run budget still allows eight sections.
            if (!PlayModeProductionLikeLlmFactory.TryCreate(explicitPreference: null, openAiTemperature: 0.2f,
                    openAiTimeoutSeconds: 600,
                    handle: out PlayModeProductionLikeLlmHandle handle, ignoreReason: out string ignore))
                Assert.Ignore(message: ignore);

            // WHY: handle, setup and camera rig are released in [UnityTearDown] after the request drain, never
            // under a still-running turn.
            _handle = handle;
            CancellationTokenSource cts = _requests.CreateCancellation();
            TestContext.WriteLine(value: $"[CastleShowcase] Backend: {handle.ResolvedBackend}");
            AgentLiveHarness.Setup setup =
                AgentLiveHarness.Build(handle: handle, orchestratorTimeoutSeconds: 3000);
            _setup = setup;

            TestContext.WriteLine(value: $"[CastleShowcase] Prompt: {Prompt}");
            Task task = _requests.Track(task: setup.Orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = Prompt
            }, cancellationToken: cts.Token));
            yield return PlayModeTestAwait.WaitTask(task: task, timeoutSeconds: _requests.Cap(desiredSeconds: 3000f),
                operationName: "Agent castle showcase", cancellationOnTimeout: cts);

            AgentLiveHarness.LogToolCallTranscript(label: "CastleShowcase");
            AgentLiveHarness.AssertModelActuallyCalledTools(label: "CastleShowcase");
            // WHY: A tool-only build can finish with no assistant text (EmptyResponse), so only that
            // outcome is tolerated; HTTP 5xx, a timeout, or a client exception the orchestrator swallowed
            // (no completion captured) still fails. The scene readback below determines whether the
            // requested castle actually materialized.
            Assert.IsTrue(condition: setup.Capturing.LastIsOkOrEmptyFinalText,
                message: $"Agent run failed: {setup.Capturing.DescribeLastOutcome()}");

            // Let the binder materialize every part and the texture provider bind its materials.
            yield return null;
            yield return null;

            Task<LuaTool.LuaResult> measure = _requests.Track(
                task: setup.Stack.ToolExecutor.ExecuteAsync(code: MeasureLua, actorContext: setup.ActorContext,
                    cancellationToken: cts.Token));
            yield return PlayModeTestAwait.WaitTask(task: measure, timeoutSeconds: _requests.Cap(desiredSeconds: 60f),
                operationName: "Castle measurement", cancellationOnTimeout: cts);
            Assert.IsTrue(condition: measure.Result.Success,
                message: $"Measurement Lua failed: {measure.Result.Error}");

            string[] fields = (measure.Result.Output ?? "").Split(separator: '|');
            Assert.AreEqual(expected: 3, actual: fields.Length,
                message: $"Unexpected measurement output: {measure.Result.Output}");
            int parts = int.Parse(s: fields[0]);
            string[] materials =
                fields[1].Split(separator: new[] { ',' }, options: StringSplitOptions.RemoveEmptyEntries);
            string[] shapes = fields[2].Split(separator: new[] { ',' }, options: StringSplitOptions.RemoveEmptyEntries);
            TestContext.WriteLine(value: $"[CastleShowcase] parts={parts} materials({materials.Length})=" +
                                         $"{string.Join(separator: ",", value: materials)} shapes({shapes.Length})={string.Join(separator: ",", value: shapes)}");

            // WHY: the model picks its own footprint and height, so a hard-coded camera either cuts
            // the castle off or photographs empty sky. Framing the built geometry keeps the hero shot
            // usable whatever the model builds.
            Bounds built = MeasureBuiltBounds(setup: setup);
            GameObject rig = BuildCameraRig(bounds: built);
            _rig = rig;
            Camera camera = rig.GetComponentInChildren<Camera>();
            string modelName = SafeModelName(handle: handle);
            PlayModeCameraShot.Capture(camera: camera,
                path: PlayModeCameraShot.ArtifactPath(fileName: "castle-showcase-" + modelName + ".png"));

            // WHY: the establishing shot fits the whole castle, and at that distance one texture tile
            // is a few pixels wide - it cannot show whether the materials carry real relief. The
            // second frame walks the camera up to the wall, which is where normals and tiling read.
            MoveToDetailView(camera: camera, bounds: built);
            PlayModeCameraShot.Capture(camera: camera,
                path: PlayModeCameraShot.ArtifactPath(fileName: "castle-showcase-" + modelName + "-detail.png"));

            Assert.GreaterOrEqual(arg1: parts, arg2: MinParts,
                message: "the castle must be built from at least " + MinParts + " Castle* parts");
            Assert.GreaterOrEqual(arg1: materials.Length, arg2: MinDistinctMaterials,
                message:
                $"expected at least {MinDistinctMaterials} distinct Enum.Material values, got: {string.Join(separator: ",", value: materials)}");
            Assert.AreEqual(expected: RequiredShapes, actual: shapes.Length,
                message: $"expected all five Enum.PartType shapes, got: {string.Join(separator: ",", value: shapes)}");
            TestContext.WriteLine(value: "[CastleShowcase] TEST PASSED");
        }

        /// <summary>Model id reduced to a file-name-safe token for the screenshot name.</summary>
        private static string SafeModelName(PlayModeProductionLikeLlmHandle handle)
        {
            string model = handle.ResolvedConfig?.Model ?? "asset-model";
            foreach (char c in Path.GetInvalidFileNameChars()) model = model.Replace(oldChar: c, newChar: '_');

            return model.Replace(oldChar: '/', newChar: '_');
        }

        /// <summary>Walks the camera up to the south-west corner for a texel-level look at the surfaces.</summary>
        private static void MoveToDetailView(Camera camera, Bounds bounds)
        {
            // Aim at the middle of the south-west face at mid-height, and stand back by the castle's own
            // height: close enough for texels, far enough not to end up inside a tower.
            Vector3 target = new(
                x: bounds.center.x - bounds.extents.x * 0.45f,
                y: bounds.min.y + bounds.size.y * 0.45f,
                z: bounds.center.z - bounds.extents.z * 0.45f);
            Vector3 eye = target + new Vector3(x: -1f, y: 0.32f, z: -1f).normalized
                * Mathf.Max(a: bounds.size.y * 1.35f, b: 2.5f);
            camera.transform.position = eye;
            camera.transform.LookAt(worldPosition: target);
        }

        /// <summary>World-space bounds of everything the model materialized, or a small default.</summary>
        private static Bounds MeasureBuiltBounds(AgentLiveHarness.Setup setup)
        {
            Renderer[] renderers = setup.WorldHostObject != null
                ? setup.WorldHostObject.GetComponentsInChildren<Renderer>()
                : Array.Empty<Renderer>();
            Bounds bounds = default;
            bool any = false;
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null) continue;

                if (!any)
                {
                    bounds = renderer.bounds;
                    any = true;
                    continue;
                }

                bounds.Encapsulate(bounds: renderer.bounds);
            }

            TestContext.WriteLine(value: any
                ? $"[CastleShowcase] built bounds center={bounds.center} size={bounds.size}"
                : "[CastleShowcase] nothing materialized; framing the origin");
            return any ? bounds : new Bounds(center: Vector3.zero, size: new Vector3(x: 12f, y: 6f, z: 12f));
        }

        /// <summary>A camera and a key light framing <paramref name="bounds"/> from the south-west.</summary>
        private static GameObject BuildCameraRig(Bounds bounds)
        {
            GameObject rig = new(name: "CastleShowcaseRig");
            GameObject cameraObject = new(name: "CastleShowcaseCamera");
            cameraObject.transform.SetParent(p: rig.transform);
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.fieldOfView = 42f;
            // WHY: a code-built PlayMode scene has no skybox, so CameraClearFlags.Skybox paints the flat
            // ambient grey the first hero shots came out on. An explicit sky colour reads as daylight.
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(r: 0.55f, g: 0.71f, b: 0.87f);

            float radius = Mathf.Max(a: bounds.extents.magnitude, b: 1f);
            float distance = radius / Mathf.Sin(f: camera.fieldOfView * 0.5f * Mathf.Deg2Rad) * 0.82f;
            Vector3 direction = new Vector3(x: -0.66f, y: 0.38f, z: -0.66f).normalized;
            Vector3 target = bounds.center;
            camera.nearClipPlane = Mathf.Max(a: 0.05f, b: distance * 0.01f);
            camera.farClipPlane = distance * 6f;
            camera.transform.position = target + direction * distance;
            camera.transform.LookAt(worldPosition: target);
            cameraObject.tag = "MainCamera";

            GameObject lightObject = new(name: "CastleShowcaseSun");
            lightObject.transform.SetParent(p: rig.transform);
            Light sun = lightObject.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.6f;
            sun.color = new Color(r: 1f, g: 0.96f, b: 0.9f);
            sun.shadows = LightShadows.Soft;
            lightObject.transform.rotation = Quaternion.Euler(x: 42f, y: -38f, z: 0f);

            // WHY: without a skybox the scene also has no ambient probe, so every surface facing away
            // from the key light went black and the materials read as flat grey. A sky/equator/ground
            // gradient plus a soft fill is what makes the normal maps visible in the shot.
            GameObject fillObject = new(name: "CastleShowcaseFill");
            fillObject.transform.SetParent(p: rig.transform);
            Light fill = fillObject.AddComponent<Light>();
            fill.type = LightType.Directional;
            fill.intensity = 0.5f;
            fill.color = new Color(r: 0.72f, g: 0.79f, b: 0.95f);
            fill.shadows = LightShadows.None;
            fillObject.transform.rotation = Quaternion.Euler(x: 18f, y: 150f, z: 0f);

            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(r: 0.58f, g: 0.66f, b: 0.78f);
            RenderSettings.ambientEquatorColor = new Color(r: 0.42f, g: 0.44f, b: 0.46f);
            RenderSettings.ambientGroundColor = new Color(r: 0.24f, g: 0.22f, b: 0.2f);
            RenderSettings.ambientIntensity = 1f;
            return rig;
        }
    }
}
