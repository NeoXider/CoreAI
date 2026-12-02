using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Vision;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using WorldCameraTool = CoreAI.Infrastructure.World.CameraLlmTool;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The <c>camera</c> tool v2 through its MEAI functions: the action set and schemas, the description limit, the
    /// unchanged capture summary shape, the removed <c>capture_camera</c> alias,
    /// and the replace-with-fake seams (<see cref="ICameraFrameReadback"/>, <see cref="IAgentCameraRig"/>). Captures
    /// use <see cref="FakeCameraFrameReadback"/>, so no render pipeline is needed; the GPU paths are PlayMode tests.
    /// </summary>
    [TestFixture]
    public sealed class CameraToolV2EditModeTests
    {
        private const string Role = "Agent";
        private const float Tolerance = 0.01f;
        private readonly List<GameObject> _created = new();
        private readonly List<AgentCameraService> _services = new();

        [TearDown]
        public void TearDown()
        {
            foreach (AgentCameraService service in _services) service.Dispose();

            foreach (GameObject go in _created)
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(obj: go);

            _services.Clear();
            _created.Clear();
        }

        private AgentCameraService NewService(FakeCameraFrameReadback readback, AgentCameraOptions options = null)
        {
            AgentCameraService service = new(options: options ?? AgentCameraOptions.CreateDefault(), readback: readback,
                rig: null, () => 0.0);
            _services.Add(item: service);
            return service;
        }

        private Camera NewPlayerCamera()
        {
            GameObject go = new(name: "PlayerCameraV2") { tag = "MainCamera" };
            _created.Add(item: go);
            go.transform.SetPositionAndRotation(position: new Vector3(x: 4f, y: 3f, z: -6f),
                rotation: Quaternion.Euler(x: 15f, y: 30f, z: 0f));
            return go.AddComponent<Camera>();
        }

        private Camera NewCamera(string name)
        {
            GameObject go = new(name: name);
            _created.Add(item: go);
            return go.AddComponent<Camera>();
        }

        private static AIFunction Function(IAIFunctionsLlmTool tool, string name)
        {
            AIFunction function = tool.CreateAIFunctions().SingleOrDefault(f => f.Name == name);
            Assert.IsNotNull(anObject: function, message: $"function '{name}' must exist");
            return function;
        }

        private static async Task<object> Invoke(IAIFunctionsLlmTool tool, string name,
            Dictionary<string, object> arguments)
        {
            return await Function(tool: tool, name: name)
                .InvokeAsync(arguments: new AIFunctionArguments(arguments: arguments),
                    cancellationToken: CancellationToken.None);
        }

        private static async Task<JObject> InvokeJson(IAIFunctionsLlmTool tool, string name,
            Dictionary<string, object> arguments)
        {
            object result = await Invoke(tool: tool, name: name, arguments: arguments);
            return JObject.Parse(json: result.ToString());
        }

        [Test]
        public void CreateAIFunctions_ExposesCaptureItsAliasLookOrbitAndList()
        {
            CameraLlmTool tool = new(service: new AgentCameraService(), agentRoleId: Role);

            string[] names = tool.CreateAIFunctions().Select(f => f.Name).ToArray();

            Assert.AreEqual(expected: "camera", actual: tool.Name);
            CollectionAssert.AreEquivalent(
                expected: new[] { "camera_capture", "screenshot", "camera_look", "camera_orbit", "camera_list" },
                actual: names);
        }

        [Test]
        public void EveryCameraToolDescription_FitsTheToolContractLimit()
        {
            int limit = AiToolContractPromptFormatter.ToolDescriptionMaxChars;
            IAIFunctionsLlmTool[] tools = { new CameraLlmTool(service: new AgentCameraService(), agentRoleId: Role) };

            foreach (IAIFunctionsLlmTool tool in tools)
            {
                Assert.LessOrEqual(arg1: tool.Description.Length, arg2: limit, message: tool.Name);
                foreach (AIFunction function in tool.CreateAIFunctions())
                    Assert.LessOrEqual(arg1: function.Description.Length, arg2: limit, message: function.Name);
            }
        }

        [Test]
        public void CameraLook_Schema_KeepsTheOldParameters_AndAddsAPointTargetAndFov()
        {
            string schema = Function(tool: new CameraLlmTool(service: new AgentCameraService(), agentRoleId: Role),
                    name: "camera_look")
                .JsonSchema.ToString();

            foreach (string parameter in new[]
                     {
                         "cameraName", "posX", "posY", "posZ", "rotX", "rotY", "rotZ", "lookAt", "targetX", "targetY",
                         "targetZ", "fov"
                     })
                StringAssert.Contains(expected: "\"" + parameter + "\"", actual: schema, message: parameter);
        }

        [Test]
        public void CameraOrbit_Schema_HasTargetYawPitchDistanceAndFov()
        {
            string schema = Function(tool: new CameraLlmTool(service: new AgentCameraService(), agentRoleId: Role),
                    name: "camera_orbit")
                .JsonSchema.ToString();

            foreach (string parameter in new[]
                     {
                         "cameraName", "target", "targetX", "targetY", "targetZ", "yaw", "pitch", "distance", "fov"
                     })
                StringAssert.Contains(expected: "\"" + parameter + "\"", actual: schema, message: parameter);
        }

        [Test]
        public void CameraCapture_Schema_ListsTheSameDisplayOptionOnBothAliases()
        {
            CameraLlmTool tool = new(service: new AgentCameraService(), agentRoleId: Role);

            foreach (string name in new[] { "camera_capture", "screenshot" })
            {
                string schema = Function(tool: tool, name: name).JsonSchema.ToString();
                StringAssert.Contains(expected: "\"cameraName\"", actual: schema, message: name);
                StringAssert.Contains(expected: "\"maxSize\"", actual: schema, message: name);
                StringAssert.Contains(expected: "\"include_ui\"", actual: schema, message: name);
            }
        }

        [Test]
        public async Task CameraCapture_VisionToggleAppliesToTheNextCallBeforeReadback()
        {
            Camera camera = NewCamera(name: "VisionToggleCamera");
            FakeCameraFrameReadback readback = new();
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.MinCaptureIntervalSeconds = 0;
            bool enabled = false;
            CameraLlmTool tool = new(service: NewService(readback: readback, options: options), agentRoleId: Role,
                rig: null, isVisionEnabled: () => enabled);
            Dictionary<string, object> args = new() { ["cameraName"] = camera.name };

            JObject disabled = await InvokeJson(tool: tool, name: "camera_capture", arguments: args);
            Assert.AreEqual(expected: "vision_disabled", actual: (string)disabled["error"]);
            Assert.AreEqual(expected: 0, actual: readback.Calls);

            enabled = true;
            Assert.IsInstanceOf<LlmToolImageResult>(actual: await Invoke(tool: tool, name: "camera_capture",
                arguments: args));

            enabled = false;
            disabled = await InvokeJson(tool: tool, name: "screenshot", arguments: args);
            Assert.AreEqual(expected: "vision_disabled", actual: (string)disabled["error"]);
            Assert.AreEqual(expected: 1, actual: readback.Calls);
        }

        [Test]
        public async Task CameraCapture_UsesTheServingEndpointCapabilityInsteadOfTheToolDefault()
        {
            Camera camera = NewCamera(name: "EndpointVisionCamera");
            FakeCameraFrameReadback readback = new();
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.MinCaptureIntervalSeconds = 0;
            bool hostAllowsCapture = true;
            CameraLlmTool tool = new(service: NewService(readback: readback, options: options), agentRoleId: Role,
                rig: null, isVisionEnabled: () => hostAllowsCapture);
            LlmEndpointDescriptor descriptor = new() { BaseUrl = "https://example.invalid/v1", Model = "gpt-3.5-turbo" };
            OpenAiHttpOptions endpoint = LlmEndpointClientFactory.BuildHttpOptions(
                descriptor: descriptor,
                sessionApiKey: "", settings: new CoreAISettingsOptions());
            using MeaiOpenAiChatClient provider = new(settings: endpoint);
            MeaiLlmClient client = new(innerClient: provider, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true, endpointSettings: endpoint);
            AIFunctionArguments args = new(arguments: new Dictionary<string, object> { ["cameraName"] = camera.name });

            foreach (bool enabled in new[] { false, true, false })
            {
                descriptor.VisionOverride = enabled;
                AIFunction capture = client.BuildAIFunctions(tools: new[] { tool }, roleId: Role)
                    .Single(function => function.Name == "camera_capture");
                object result = await capture.InvokeAsync(arguments: args, cancellationToken: CancellationToken.None);
                if (enabled)
                    Assert.IsInstanceOf<LlmToolImageResult>(actual: result);
                else
                {
                    JObject error = JObject.Parse(json: result.ToString());
                    Assert.AreEqual(expected: "vision_disabled", actual: (string)error["error"]);
                    StringAssert.Contains(expected: "Detect vision", actual: (string)error["message"]);
                }
            }

            descriptor.VisionOverride = true;
            AIFunction privateCapture = client.BuildAIFunctions(tools: new[] { tool }, roleId: Role)
                .Single(function => function.Name == "camera_capture");
            hostAllowsCapture = false;
            object denied = await privateCapture.InvokeAsync(arguments: args, cancellationToken: CancellationToken.None);
            StringAssert.Contains(expected: "host currently disables", actual: denied.ToString());
            Assert.AreEqual(expected: 1, actual: readback.Calls);
        }

        [Test]
        public void DefaultRouteVisionDeclarationDoesNotFollowAModelSwitch()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.SetModelName(model: "vision-route");
                settings.SetVisionSupport(mode: VisionSupportMode.On);
                Assert.IsTrue(condition: settings.IsVisionEnabled);
                settings.SetModelName(model: "text-only-route");
                Assert.IsFalse(condition: settings.IsVisionEnabled);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void RemovedSceneCameraTool_IsNoLongerATool_AndItsNamesReachTheCameraTool()
        {
            Assert.IsFalse(condition: typeof(ILlmTool).IsAssignableFrom(c: typeof(WorldCameraTool)),
                message: "camera_tool / capture_camera were removed after their release of aliasing");
            Assert.AreEqual(expected: "camera",
                actual: AiOrchestrator.MapRemovedToolName(name: WorldCameraTool.RemovedToolName));
            Assert.AreEqual(expected: "camera_capture",
                actual: AiOrchestrator.MapRemovedToolName(name: WorldCameraTool.RemovedFunctionName));
            Assert.AreEqual(expected: "execute_lua", actual: AiOrchestrator.MapRemovedToolName(name: "execute_lua"));
        }

        [Test]
        public async Task CameraCapture_WithAFakeReadback_ReturnsTheImage_AndTheSameSummaryShape()
        {
            Camera camera = NewCamera(name: "CaptureV2Cam");
            FakeCameraFrameReadback readback = new();
            CameraLlmTool tool = new(service: NewService(readback: readback), agentRoleId: Role);

            object result = await Invoke(tool: tool, name: "camera_capture",
                arguments: new Dictionary<string, object>
                    { [key: "cameraName"] = camera.name, [key: "maxSize"] = 256 });

            LlmToolImageResult image = result as LlmToolImageResult;
            Assert.IsNotNull(anObject: image, message: $"capture returns an image result, got: {result}");
            Assert.AreEqual(expected: 1, actual: readback.Calls);
            Assert.AreSame(expected: camera, actual: readback.LastCamera);
            Assert.AreEqual(expected: 256, actual: Mathf.Max(a: readback.LastWidth, b: readback.LastHeight),
                message: "long edge = maxSize");
            Assert.AreEqual(expected: 1, actual: image.Images.Count);
            Assert.AreEqual(expected: "image/jpeg", actual: image.Images[index: 0].ResolvedMediaType);
            CollectionAssert.AreEqual(expected: FakeCameraFrameReadback.JpegBytes,
                actual: image.Images[index: 0].Memory.ToArray());

            JObject summary = JObject.Parse(json: image.Text);
            foreach (string key in new[]
                     {
                         "ok", "summary", "camera", "isMain", "width", "height", "format", "sizeBytes", "pose",
                         "imageAttached"
                     })
                Assert.IsNotNull(anObject: summary[propertyName: key], message: $"summary keeps '{key}'");

            Assert.IsTrue(condition: (bool)summary[propertyName: "ok"]);
            Assert.IsTrue(condition: (bool)summary[propertyName: "imageAttached"]);
            Assert.AreEqual(expected: camera.name, actual: (string)summary[propertyName: "camera"]);
            Assert.AreEqual(expected: "jpg", actual: (string)summary[propertyName: "format"]);
            Assert.AreEqual(expected: FakeCameraFrameReadback.JpegBytes.Length,
                actual: (int)summary[propertyName: "sizeBytes"]);
            Assert.IsNotNull(anObject: summary[propertyName: "pose"][key: "position"]);
            Assert.IsNotNull(anObject: summary[propertyName: "pose"][key: "fieldOfView"]);
            StringAssert.DoesNotContain(expected: "base64", actual: image.Text,
                message: "no image bytes inside the tool message");
        }

        [Test]
        public async Task CameraCapture_ReadbackFails_ReturnsCaptureFailed_WithoutAnImage()
        {
            Camera camera = NewCamera(name: "CaptureFailCam");
            FakeCameraFrameReadback readback = new() { Failure = new InvalidOperationException(message: "gpu lost") };
            CameraLlmTool tool = new(service: NewService(readback: readback), agentRoleId: Role);

            object result = await Invoke(tool: tool, name: "camera_capture",
                arguments: new Dictionary<string, object> { [key: "cameraName"] = camera.name });

            Assert.IsNotInstanceOf<LlmToolImageResult>(actual: result);
            JObject error = JObject.Parse(json: result.ToString());
            Assert.IsFalse(condition: (bool)error[propertyName: "ok"]);
            Assert.AreEqual(expected: "capture_failed", actual: (string)error[propertyName: "error"]);
            StringAssert.Contains(expected: "gpu lost", actual: (string)error[propertyName: "message"]);
        }

        [Test]
        public async Task CameraCapture_ReportsTheDeadlineWhenASynchronousReadbackReturnsLate()
        {
            Camera camera = NewCamera(name: "LateSyncCamera");
            FakeCameraFrameReadback readback = new() { Mode = CameraReadbackMode.Sync };
            int reads = 0;
            using AgentCameraService service = new(options: null, readback: readback, rig: null,
                clockSeconds: () => reads++ == 0 ? 0d : 10d);

            CameraCaptureResult result = await service.CaptureAsync(camera: camera, isMain: false, maxSize: 128,
                format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1, actual: readback.Calls);
            Assert.AreEqual(expected: "capture_timeout", actual: result.Error);
            Assert.IsNull(anObject: result.Bytes);
        }

        [Test]
        public async Task CameraOrbit_UsesTheInjectedRig()
        {
            FakeCameraFrameReadback readback = new();
            RecordingCameraRig rig = new();
            CameraLlmTool tool = new(service: NewService(readback: readback), agentRoleId: Role, rig: rig);

            JObject json = await InvokeJson(tool: tool, name: "camera_orbit", arguments: new Dictionary<string, object>
            {
                [key: "target"] = "Castle", [key: "yaw"] = 45.0, [key: "pitch"] = 20.0, [key: "distance"] = 12.0
            });

            Assert.IsTrue(condition: (bool)json[propertyName: "ok"], message: json.ToString());
            Assert.AreEqual(expected: 1, actual: rig.Orbits.Count);
            Assert.AreEqual(expected: "Castle", actual: rig.Orbits[index: 0].Target);
            Assert.AreEqual(expected: 45f, actual: rig.Orbits[index: 0].Yaw.Value, delta: Tolerance);
            Assert.AreEqual(expected: 20f, actual: rig.Orbits[index: 0].Pitch.Value, delta: Tolerance);
            Assert.AreEqual(expected: 3.36f, actual: rig.Orbits[index: 0].Distance.Value, delta: Tolerance);
            Assert.AreEqual(expected: 45f, actual: (float)json[propertyName: "yaw"], delta: Tolerance);
        }

        [Test]
        public async Task CameraLook_PassesThePointTargetAndFovToTheRig()
        {
            RecordingCameraRig rig = new();
            CameraLlmTool tool = new(service: NewService(readback: new FakeCameraFrameReadback()), agentRoleId: Role,
                rig: rig);

            JObject json = await InvokeJson(tool: tool, name: "camera_look", arguments: new Dictionary<string, object>
            {
                [key: "targetX"] = 1.0, [key: "targetY"] = 2.0, [key: "targetZ"] = 3.0, [key: "fov"] = 40.0
            });

            Assert.IsTrue(condition: (bool)json[propertyName: "ok"], message: json.ToString());
            Assert.AreEqual(expected: 1, actual: rig.Looks.Count);
            Assert.AreEqual(expected: 0.28f, actual: rig.Looks[index: 0].TargetX.Value, delta: Tolerance);
            Assert.AreEqual(expected: 0.56f, actual: rig.Looks[index: 0].TargetY.Value, delta: Tolerance);
            Assert.AreEqual(expected: -0.84f, actual: rig.Looks[index: 0].TargetZ.Value, delta: Tolerance);
            Assert.AreEqual(expected: 40f, actual: rig.Looks[index: 0].FieldOfView.Value, delta: Tolerance);
        }

        [Test]
        public async Task CameraOrbit_ThroughTheTool_MovesTheFreeCamera_PoseWithinTolerance_PlayerCameraUntouched()
        {
            Camera player = NewPlayerCamera();
            Vector3 playerPosition = player.transform.position;
            Quaternion playerRotation = player.transform.rotation;
            AgentCameraService service = NewService(readback: new FakeCameraFrameReadback());
            CameraLlmTool tool = new(service: service, agentRoleId: Role);

            JObject json = await InvokeJson(tool: tool, name: "camera_orbit", arguments: new Dictionary<string, object>
            {
                [key: "targetX"] = 0.0, [key: "targetY"] = 1.0, [key: "targetZ"] = 0.0, [key: "yaw"] = 30.0,
                [key: "pitch"] = 20.0,
                [key: "distance"] = 10.0
            });

            Assert.IsTrue(condition: (bool)json[propertyName: "ok"], message: json.ToString());
            Assert.AreEqual(expected: 30f, actual: (float)json[propertyName: "yaw"], delta: Tolerance);
            Assert.AreEqual(expected: 20f, actual: (float)json[propertyName: "pitch"], delta: Tolerance);
            Assert.AreEqual(expected: 10f, actual: (float)json[propertyName: "distance"], delta: Tolerance);
            Assert.IsTrue(
                condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out Camera free),
                message: "the orbit created the free camera");
            Assert.AreEqual(expected: free.name, actual: (string)json[propertyName: "camera"]);
            Vector3 pivot = new(x: 0f, y: 0.28f, z: 0f);
            Assert.AreEqual(expected: 2.8f, actual: Vector3.Distance(a: pivot, b: free.transform.position),
                delta: Tolerance);
            CameraAimAssert.LooksAt(camera: free.transform, point: pivot, toleranceDegrees: Tolerance,
                message: "the free camera looks at the pivot");
            Assert.AreEqual(expected: playerPosition, actual: player.transform.position,
                message: "the player's camera never moves");
            Assert.AreEqual(expected: playerRotation, actual: player.transform.rotation);
        }

        [Test]
        public async Task CameraLook_OnMain_IsRefused_AndThePlayerCameraDoesNotMove()
        {
            NewPlayerCamera();
            Camera main = Camera.main;
            Assert.IsNotNull(anObject: main);
            Vector3 before = main.transform.position;
            CameraLlmTool tool = new(service: NewService(readback: new FakeCameraFrameReadback()), agentRoleId: Role);

            JObject look = await InvokeJson(tool: tool, name: "camera_look", arguments: new Dictionary<string, object>
            {
                [key: "cameraName"] = "main", [key: "posX"] = 100.0
            });
            JObject orbit = await InvokeJson(tool: tool, name: "camera_orbit", arguments: new Dictionary<string, object>
            {
                [key: "cameraName"] = "main", [key: "targetX"] = 0.0, [key: "targetY"] = 0.0, [key: "targetZ"] = 0.0,
                [key: "yaw"] = 90.0
            });

            Assert.IsFalse(condition: (bool)look[propertyName: "ok"]);
            Assert.AreEqual(expected: "camera_not_movable", actual: (string)look[propertyName: "error"]);
            Assert.IsFalse(condition: (bool)orbit[propertyName: "ok"]);
            Assert.AreEqual(expected: "camera_not_movable", actual: (string)orbit[propertyName: "error"]);
            Assert.AreEqual(expected: before, actual: main.transform.position,
                message: "the player's camera never moves");
        }

        [Test]
        public async Task CameraLook_EmptyName_MovesTheFreeCamera_NotThePlayerCamera()
        {
            NewPlayerCamera();
            Camera main = Camera.main;
            Vector3 before = main.transform.position;
            AgentCameraService service = NewService(readback: new FakeCameraFrameReadback());
            CameraLlmTool tool = new(service: service, agentRoleId: Role);

            JObject look = await InvokeJson(tool: tool, name: "camera_look", arguments: new Dictionary<string, object>
            {
                [key: "posX"] = 30.0, [key: "posY"] = 32.0, [key: "posZ"] = 66.0
            });

            Assert.IsTrue(condition: (bool)look[propertyName: "ok"], message: look.ToString());
            Assert.IsTrue(
                condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out Camera free));
            Assert.Less(arg1: Vector3.Distance(a: new Vector3(x: 8.4f, y: 8.96f, z: -18.48f),
                b: free.transform.position), arg2: Tolerance);
            JToken pose = look[propertyName: "pose"];
            Assert.AreEqual(expected: 30f, actual: (float)pose[key: "position"][key: "x"], delta: Tolerance);
            Assert.AreEqual(expected: 32f, actual: (float)pose[key: "position"][key: "y"], delta: Tolerance);
            Assert.AreEqual(expected: 66f, actual: (float)pose[key: "position"][key: "z"], delta: Tolerance);
            Assert.AreEqual(expected: before, actual: main.transform.position);
            StringAssert.Contains(expected: "camera_capture", actual: (string)look[propertyName: "summary"],
                message: "the result names the next step");
        }

        [Test]
        public async Task CameraCapture_AfterALook_CapturesTheFreeCamera()
        {
            NewPlayerCamera();
            FakeCameraFrameReadback readback = new();
            AgentCameraService service = NewService(readback: readback);
            CameraLlmTool tool = new(service: service, agentRoleId: Role);
            await InvokeJson(tool: tool, name: "camera_look",
                arguments: new Dictionary<string, object> { [key: "posY"] = 20.0 });

            object result = await Invoke(tool: tool, name: "camera_capture",
                arguments: new Dictionary<string, object>());

            Assert.IsInstanceOf<LlmToolImageResult>(actual: result, message: result?.ToString());
            Assert.IsTrue(
                condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out Camera free));
            Assert.AreSame(expected: free, actual: readback.LastCamera,
                message: "an empty name captures the camera the agent just moved");
        }

        [Test]
        public async Task CameraList_ReportsTheFreeFlag()
        {
            NewPlayerCamera();
            AgentCameraService service = NewService(readback: new FakeCameraFrameReadback());
            CameraLlmTool tool = new(service: service, agentRoleId: Role);
            await InvokeJson(tool: tool, name: "camera_look",
                arguments: new Dictionary<string, object> { [key: "fov"] = 45.0 });

            JObject json = await InvokeJson(tool: tool, name: "camera_list",
                arguments: new Dictionary<string, object>());

            Assert.IsTrue(condition: (bool)json[propertyName: "ok"]);
            JToken free = json[propertyName: "cameras"].FirstOrDefault(c => (bool)c[key: "free"]);
            Assert.IsNotNull(anObject: free, message: json.ToString());
            Assert.IsTrue(condition: (bool)free[key: "movable"]);
            Assert.AreEqual(expected: 45f, actual: (float)free[key: "pose"][key: "fieldOfView"], delta: Tolerance);
        }

        [Test]
        public async Task CameraLook_ResolvesADottedPathAndRejectsUnknownPositionKeys()
        {
            GameObject workspace = new(name: "Workspace");
            GameObject plane = new(name: "Plane");
            _created.Add(item: workspace);
            plane.transform.SetParent(p: workspace.transform);
            plane.transform.position = new Vector3(x: 1.12f, y: 0f, z: -2.8f);
            AgentCameraService service = NewService(readback: new FakeCameraFrameReadback());
            CameraLlmTool tool = new(service: service, agentRoleId: Role);

            JObject error = await InvokeJson(tool: tool, name: "camera_look",
                arguments: new Dictionary<string, object> { [key: "positionX"] = 40d });
            Assert.AreEqual(expected: "invalid_arguments", actual: (string)error[propertyName: "error"]);
            StringAssert.Contains(expected: "posX", actual: (string)error[propertyName: "message"]);
            Assert.IsFalse(condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out _));

            JObject result = await InvokeJson(tool: tool, name: "camera_look",
                arguments: new Dictionary<string, object> { [key: "lookAt"] = "Workspace.Plane" });
            Assert.IsTrue(condition: (bool)result[propertyName: "ok"], message: result.ToString());
            JToken target = result[propertyName: "pose"][key: "lookAt"];
            Assert.AreEqual(expected: 4f, actual: (float)target[key: "x"], delta: Tolerance);
            Assert.AreEqual(expected: 10f, actual: (float)target[key: "z"], delta: Tolerance);
        }

        [Test]
        public async Task CameraTool_WithoutARig_SharesTheServiceRules()
        {
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.MaxFieldOfView = 50f;
            AgentCameraService service = NewService(readback: new FakeCameraFrameReadback(), options: options);
            CameraLlmTool tool = new(service: service, agentRoleId: Role);

            JObject json = await InvokeJson(tool: tool, name: "camera_look",
                arguments: new Dictionary<string, object> { [key: "fov"] = 100.0 });

            Assert.IsTrue(condition: (bool)json[propertyName: "ok"], message: json.ToString());
            Assert.IsTrue(
                condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out Camera free));
            Assert.AreEqual(expected: 50f, actual: free.fieldOfView, delta: Tolerance,
                message: "the tool used the service's rig and its options");
        }

        [TestCase("camera_look", "posX")]
        [TestCase("camera_look", "rotZ")]
        [TestCase("camera_look", "targetY")]
        [TestCase("camera_look", "fov")]
        [TestCase("camera_orbit", "targetZ")]
        [TestCase("camera_orbit", "distance")]
        [TestCase("camera_orbit", "yaw")]
        [TestCase("camera_orbit", "pitch")]
        [TestCase("camera_orbit", "fov")]
        public async Task NonFiniteJsonArgumentIsRejectedBeforeCreatingAFreeCamera(string function, string key)
        {
            AgentCameraService service = NewService(readback: new FakeCameraFrameReadback());
            CameraLlmTool tool = new(service: service, agentRoleId: Role);
            using JsonDocument overflow = JsonDocument.Parse(json: "1e39");

            JObject error = await InvokeJson(tool: tool, name: function,
                arguments: new Dictionary<string, object> { [key] = overflow.RootElement });

            Assert.AreEqual(expected: "invalid_arguments", actual: (string)error[propertyName: "error"]);
            Assert.IsFalse(condition: service.TryGetFreeCamera(agentRoleId: Role, create: false, camera: out _));
        }

        [Test]
        public async Task AsyncGpuReadback_WhenThePlatformCannot_UsesTheFallback()
        {
            Camera camera = NewCamera(name: "FallbackCam");
            FakeCameraFrameReadback fallback = new() { Mode = CameraReadbackMode.Sync };
            AsyncGpuCameraFrameReadback readback = new(fallback: fallback, () => false, maxWaitFrames: 5);

            CameraFrameReadbackResult frame =
                await readback.CaptureAsync(camera: camera, width: 64, height: 48, format: CaptureImageFormat.Jpeg,
                    jpegQuality: 75, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1, actual: fallback.Calls);
            Assert.AreSame(expected: camera, actual: fallback.LastCamera);
            Assert.AreEqual(expected: 64, actual: fallback.LastWidth);
            Assert.AreEqual(expected: 48, actual: fallback.LastHeight);
            Assert.AreEqual(expected: CameraReadbackMode.Sync, actual: frame.Mode);
        }

        [Test]
        public void CameraFrameReadback_Default_IsTheAsyncPath()
        {
            Assert.IsInstanceOf<AsyncGpuCameraFrameReadback>(actual: CameraFrameReadback.CreateDefault());
        }
    }
}
