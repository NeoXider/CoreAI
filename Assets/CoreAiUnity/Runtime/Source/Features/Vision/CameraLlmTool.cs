using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Cysharp.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using UnityEngine;

namespace CoreAI.Vision
{
    /// <summary>
    /// Agent-vision tool: lets an LLM agent SEE the game and move its OWN camera. One <see cref="ILlmTool"/> named
    /// <c>camera</c> expanding to five native MEAI functions:
    /// <list type="bullet">
    /// <item><description><c>camera_capture</c> (alias <c>screenshot</c>) — capture a named camera, the agent's own
    /// camera or the free agent camera; never moves a camera.</description></item>
    /// <item><description><c>camera_look</c> — position, rotation, an object or point to aim at, field of view.</description></item>
    /// <item><description><c>camera_orbit</c> — yaw, pitch and distance around an object or a point.</description></item>
    /// <item><description><c>camera_list</c> — every camera with its pose and whether the agent may move it.</description></item>
    /// </list>
    /// Movement goes through the ownership gate of <see cref="IAgentCameraService"/>: the agent moves a camera marked
    /// for it (<see cref="CoreAiAgentCamera"/>) or its free camera, created on demand; the player's camera never moves.
    /// See <c>Docs/CoreAI/agent-vision.md</c>.
    /// </summary>
    public sealed class CameraLlmTool : IAIFunctionsLlmTool, ILlmToolCallEffects
    {
        private readonly IAgentCameraService _service;
        private readonly IAgentCameraRig _rig;
        private readonly string _agentRoleId;
        private readonly Func<bool> _isVisionEnabled;
        private bool? _routeSupportsVision;
        private Func<CancellationToken, UniTask<bool>> _resolveUnknownVision;

        /// <summary>
        /// The tool for <paramref name="agentRoleId"/> over <paramref name="service"/>. Look and orbit use the service's
        /// own rig when it implements <see cref="IAgentCameraRig"/> (as <see cref="AgentCameraService"/> does), else a
        /// default <see cref="AgentCameraRig"/>.
        /// </summary>
        public CameraLlmTool(IAgentCameraService service, string agentRoleId)
            : this(service: service, agentRoleId: agentRoleId, rig: null)
        {
        }

        /// <summary>The tool with an explicit <paramref name="rig"/>; null picks the default described above.</summary>
        public CameraLlmTool(IAgentCameraService service, string agentRoleId, IAgentCameraRig rig)
            : this(service: service, agentRoleId: agentRoleId, rig: rig, isVisionEnabled: null)
        {
        }

        /// <summary>The tool with an optional per-capture vision capability check.</summary>
        public CameraLlmTool(IAgentCameraService service, string agentRoleId, IAgentCameraRig rig,
            Func<bool> isVisionEnabled)
        {
            _isVisionEnabled = isVisionEnabled;
            _service = service ?? throw new ArgumentNullException(paramName: nameof(service));
            _agentRoleId = agentRoleId;
            _rig = rig ?? service as IAgentCameraRig ?? new AgentCameraRig();
        }

        internal CameraLlmTool ForRoute(bool supportsVision, Func<CancellationToken, UniTask<bool>> resolveUnknownVision) =>
            new(service: _service, agentRoleId: _agentRoleId, rig: _rig, isVisionEnabled: _isVisionEnabled)
            { _routeSupportsVision = supportsVision, _resolveUnknownVision = resolveUnknownVision };

        public string Name => "camera";

        /// <inheritdoc />
        /// <remarks>
        /// <c>camera_look</c> and <c>camera_orbit</c> move the agent's camera, so a capture repeated after them in the
        /// same request takes a new picture; capturing and listing only read.
        /// </remarks>
        public bool ChangesState(string functionName, IDictionary<string, object> arguments)
        {
            return string.Equals(a: functionName, b: "camera_look",
                       comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: functionName, b: "camera_orbit",
                       comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        public string Description =>
            "See the game through a camera: capture a screenshot, aim or orbit your own camera to look around, " +
            "or list available cameras. Coordinates use Roblox studs.";

        public bool AllowDuplicates => false;

        // WHY: the wrapper expands into native MEAI functions, so the aggregate schema stays empty; each
        // AIFunction.JsonSchema (built from the [Description]-annotated parameters) is authoritative.
        public string ParametersSchema => "{}";

        public IEnumerable<AIFunction> CreateAIFunctions()
        {
            yield return Strict(AIFunctionFactory.Create(
                method: (Func<string, int, bool?, CancellationToken, Task<object>>)CaptureCameraAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "camera_capture",
                    Description =
                        "Take a screenshot of a game camera to SEE the scene and check your work; the image is " +
                        "attached for you. Defaults to your own camera, else the main one. " +
                        "Use main to inspect player UI, or agent after camera_look/camera_orbit to inspect the world. " +
                        "Position and look target are in Roblox studs.",
                    MarshalResult = LlmToolImageResult.PreserveResult
                }));

            // WHY: models that search tools by the literal word "screenshot" miss camera_capture, so this
            // alias exposes the identical capture behavior under a name that matches that search intent.
            yield return Strict(AIFunctionFactory.Create(
                method: (Func<string, int, bool?, CancellationToken, Task<object>>)CaptureCameraAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "screenshot",
                    Description =
                        "Take a screenshot like camera_capture, with pose and look target in Roblox studs.",
                    MarshalResult = LlmToolImageResult.PreserveResult
                }));

            yield return Strict(AIFunctionFactory.Create(
                method: (Func<string, float?, float?, float?, float?, float?, float?, string, float?, float?, float?,
                    float?,
                    CancellationToken, Task<string>>)LookAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "camera_look",
                    Description =
                        "Move and aim your own camera. Use posX/posY/posZ and targetX/targetY/targetZ in Roblox studs " +
                        "or aim at an object path with lookAt (Workspace.Plane). Returns position and look target " +
                        "in Roblox studs. Then call camera_capture."
                }));

            yield return Strict(AIFunctionFactory.Create(
                method: (Func<string, string, float?, float?, float?, float?, float?, float?, float?, CancellationToken,
                    Task<string>>)OrbitAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "camera_orbit",
                    Description =
                        "Orbit your own camera around an object path (target, e.g. Workspace.Plane) or point " +
                        "(targetX/targetY/targetZ). Point, distance and returned pose use Roblox studs. " +
                        "Omitted values retain the current orbit. Then call camera_capture."
                }));

            yield return Strict(AIFunctionFactory.Create(
                method: (Func<CancellationToken, Task<string>>)ListAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "camera_list",
                    Description =
                        "List cameras with names, ownership, positions and look targets in Roblox studs."
                }));
        }

        private static AIFunction Strict(AIFunction function) => new StrictCameraFunction(function: function);

        private sealed class StrictCameraFunction : DelegatingAIFunction
        {
            private readonly HashSet<string> _allowed = new(comparer: StringComparer.Ordinal);

            internal StrictCameraFunction(AIFunction function) : base(innerFunction: function)
            {
                if (function.JsonSchema.TryGetProperty(propertyName: "properties", value: out JsonElement properties))
                    foreach (JsonProperty property in properties.EnumerateObject())
                        _allowed.Add(item: property.Name);
            }

            protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments,
                CancellationToken cancellationToken)
            {
                foreach (string key in arguments.Keys)
                    if (!_allowed.Contains(item: key))
                        return Error(code: "invalid_arguments", message: _allowed.Count == 0
                            ? $"Unknown argument '{key}'. {Name} takes no arguments."
                            : $"Unknown argument '{key}'. {Name} accepts {string.Join(separator: ", ", values: _allowed)}.");

                try
                {
                    return await base.InvokeCoreAsync(arguments: arguments, cancellationToken: cancellationToken);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or OverflowException)
                {
                    return Error(code: "invalid_arguments", message: ex.Message);
                }
            }
        }

        private static string CaptureDeniedByHost() => Error(code: "vision_disabled",
            message: "The host currently disables camera captures. Ask the host to enable capture before trying again.");

        private static string CaptureError(CameraCaptureResult result) =>
            Error(code: result.Error ?? "capture_failed",
                message: "Failed to capture the camera frame." +
                         (string.IsNullOrEmpty(value: result.Message) ? "" : " " + result.Message));

        /// <summary>
        /// Captures a frame and returns it as an <see cref="LlmToolImageResult"/>: the JPEG/PNG bytes travel
        /// out-of-band to the model's image channel, the tool message is only the JSON summary. WHY: the former
        /// base64 data URL inside the JSON cost several full-size string copies plus a parse and a decode per
        /// capture before the image reached the model. Failures are plain JSON strings.
        /// </summary>
        private Task<object> CaptureCameraAsync(
            [Description(description: "Empty = yours, else the main one; 'main', 'agent' or a name from camera_list.")]
            string cameraName = "",
            [Description(description: "Long edge in pixels, 64..1024 (default 512).")]
            int maxSize = 512,
            [Description(description: "Include visible player UI. Defaults to true for main and false for other cameras. " +
                                       "For an agent camera, true adds a second image of the composed player display.")]
            bool? include_ui = null,
            CancellationToken cancellationToken = default) =>
            MeaiToolTaskBridge.Publish(body: CaptureCameraCoreAsync(cameraName: cameraName, maxSize: maxSize,
                includeUi: include_ui, cancellationToken: cancellationToken));

        private async Task<object> CaptureCameraCoreAsync(string cameraName, int maxSize, bool? includeUi,
            CancellationToken cancellationToken)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                if (_isVisionEnabled?.Invoke() == false)
                    return CaptureDeniedByHost();

                if (_routeSupportsVision == false)
                {
                    if (_resolveUnknownVision == null || !await _resolveUnknownVision.Invoke(arg: cancellationToken))
                        return Error(code: "vision_disabled",
                            message: "The serving route cannot accept images or its capability is unknown. In Hub, select the endpoint and use Detect vision, or set Image input to On for a verified vision model.");

                    await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
                    if (_isVisionEnabled?.Invoke() == false) return CaptureDeniedByHost();
                }

                if (!_service.IsSceneReady)
                    return Error(code: "scene_loading", message: "The scene is still loading; try again shortly.");

                Camera cam = _service.ResolveCaptureCamera(cameraName: cameraName, agentRoleId: _agentRoleId,
                    isMain: out bool isMain);
                if (cam == null)
                    return Error(code: "no_camera",
                        message: string.IsNullOrWhiteSpace(value: cameraName)
                            ? "No camera found in the scene."
                            : $"No camera named '{cameraName}' and no fallback camera found. Call camera_list.");

                IAgentDisplayCapture displayCapture = _service as IAgentDisplayCapture;
                bool includeDisplay = includeUi ?? (isMain && Application.isPlaying && displayCapture != null &&
                                                      cam.targetDisplay == 0 && cam.targetTexture == null);
                Camera playerCamera = includeDisplay ? (isMain ? cam : Camera.main) : null;
                if (includeDisplay && (playerCamera == null || displayCapture == null))
                    return Error(code: "display_unavailable",
                        message: "The player display is unavailable. Use include_ui=false for a camera-only capture.");

                if (!_service.TryReserveCapture(agentRoleId: _agentRoleId,
                        retryAfterSeconds: out double retryAfterSeconds))
                {
                    int retryMs = Mathf.CeilToInt(f: (float)(retryAfterSeconds * 1000.0));
                    return JsonConvert.SerializeObject(value: new
                    {
                        ok = false,
                        error = "rate_limited",
                        message = "Captures are rate limited; wait before capturing again.",
                        retryAfterMs = retryMs
                    });
                }

                CameraCaptureResult result = includeDisplay && isMain
                    ? await displayCapture.CaptureDisplayAsync(playerCamera: playerCamera, maxSize: maxSize,
                        format: CaptureImageFormat.Jpeg, cancellationToken: cancellationToken)
                    : await _service.CaptureAsync(camera: cam, isMain: isMain, maxSize: maxSize,
                        format: CaptureImageFormat.Jpeg, cancellationToken: cancellationToken);
                if (!result.Ok || result.Bytes == null || result.Bytes.Length == 0)
                    return CaptureError(result: result);

                CameraCaptureResult display = null;
                if (includeDisplay && !isMain)
                {
                    display = await displayCapture.CaptureDisplayAsync(playerCamera: playerCamera, maxSize: maxSize,
                        format: CaptureImageFormat.Jpeg, cancellationToken: cancellationToken);
                    if (!display.Ok || display.Bytes == null || display.Bytes.Length == 0)
                        return CaptureError(result: display);
                }

                string mime = result.Format == "png" ? "image/png" : "image/jpeg";
                float scale = CameraStudScale;
                Vector3 p = ToStuds(position: result.Pose.Position, scale: scale);

                string summaryJson = JsonConvert.SerializeObject(value: new
                {
                    ok = true,
                    summary =
                        $"Captured '{result.CameraName}'{(result.IsMain ? " (main camera)" : " (agent camera)")} " +
                        $"at {result.Width}x{result.Height}, position ({F(v: p.x)}, {F(v: p.y)}, {F(v: p.z)}) studs.",
                    camera = result.CameraName,
                    isMain = result.IsMain,
                    width = result.Width,
                    height = result.Height,
                    format = result.Format,
                    sizeBytes = result.SizeBytes,
                    pose = PoseJson(pose: result.Pose, scale: scale),
                    include_ui = includeDisplay,
                    images = display != null ? "1: requested camera. 2: player display with visible UI."
                        : includeDisplay ? "1: player display with visible UI." : "1: requested camera.",
                    imageAttached = true
                });
                AiAttachment image = AiAttachment.Image(data: result.Bytes, mediaType: mime);
                return display == null
                    ? new LlmToolImageResult(text: summaryJson, image: image)
                    : new LlmToolImageResult(text: summaryJson, images: new[]
                    {
                        image, AiAttachment.Image(data: display.Bytes, mediaType: "image/jpeg")
                    });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Error(code: "exception", message: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                // WHY: WebGL has no ThreadPool, so awaiting SwitchToThreadPool there never resumes and the
                // whole turn hangs until the request timeout.
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private async Task<string> LookAsync(
            [Description(
                description: "Empty or 'agent' = yours, 'free' = your free camera, else a movable camera's name.")]
            string cameraName = "",
            [Description(description: "Roblox position X in studs; omit to keep.")]
            float? posX = null,
            [Description(description: "Roblox position Y in studs; omit to keep.")]
            float? posY = null,
            [Description(description: "Roblox position Z in studs; omit to keep.")]
            float? posZ = null,
            [Description(description: "Roblox CFrame.fromOrientation X in degrees, ignored with a target; omit to keep.")]
            float? rotX = null,
            [Description(description: "Roblox CFrame.fromOrientation Y in degrees, ignored with a target; omit to keep.")]
            float? rotY = null,
            [Description(description: "Roblox CFrame.fromOrientation Z in degrees, ignored with a target; omit to keep.")]
            float? rotZ = null,
            [Description(description: "Object path (Workspace.Plane) or name to aim at; wins over rotation and point.")]
            string lookAt = null,
            [Description(description: "Point to aim at in Roblox studs (give X, Y and Z).")]
            float? targetX = null,
            [Description(description: "Point to aim at, Y.")]
            float? targetY = null,
            [Description(description: "Point to aim at, Z.")]
            float? targetZ = null,
            [Description(description: "Vertical field of view in degrees (10..120); omit to keep.")]
            float? fov = null,
            CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                CameraLookRequest request = new()
                {
                    PositionX = StudsToMeters(studs: posX, metersPerStud: CameraStudScale),
                    PositionY = StudsToMeters(studs: posY, metersPerStud: CameraStudScale),
                    PositionZ = -StudsToMeters(studs: posZ, metersPerStud: CameraStudScale),
                    RotationX = -rotX,
                    RotationY = -rotY,
                    RotationZ = rotZ,
                    LookAt = lookAt,
                    TargetX = StudsToMeters(studs: targetX, metersPerStud: CameraStudScale),
                    TargetY = StudsToMeters(studs: targetY, metersPerStud: CameraStudScale),
                    TargetZ = -StudsToMeters(studs: targetZ, metersPerStud: CameraStudScale),
                    FieldOfView = fov
                };
                if (!request.HasFiniteValues)
                    return Error(code: "invalid_arguments", message: "Position, target, rotation and FOV must be finite.");

                if (!_service.TryResolveMovableCamera(cameraName: cameraName, agentRoleId: _agentRoleId,
                        camera: out Camera cam, denial: out CameraMoveDenial denial))
                    return Denied(denial: denial);

                CameraRigResult result = _rig.Look(camera: cam, request: request);
                if (!result.Ok)
                    return Error(code: result.ErrorCode ?? "look_failed",
                        message: result.Message ?? "Failed to move the camera.");

                CameraPose pose = CameraPose.FromCamera(cam: cam);
                Vector3 p = ToStuds(position: pose.Position, scale: CameraStudScale);
                Vector3 aim = ToStuds(position: result.TargetPoint, scale: CameraStudScale);
                string aimed = result.HasTarget
                    ? result.TargetName != null
                        ? $", looking at '{result.TargetName}'"
                        : $", looking at ({F(v: aim.x)}, {F(v: aim.y)}, {F(v: aim.z)}) studs"
                    : "";
                return JsonConvert.SerializeObject(value: new
                {
                    ok = true,
                    summary = $"Moved '{cam.name}' to ({F(v: p.x)}, {F(v: p.y)}, {F(v: p.z)}) studs, " +
                              $"fov {F(v: pose.FieldOfView)}{aimed}. " +
                              "Call camera_capture to see the new view.",
                    camera = cam.name,
                    pose = PoseJson(pose: pose, scale: CameraStudScale, lookAt: result.HasTarget ? result.TargetPoint : null)
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Error(code: "exception", message: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private async Task<string> OrbitAsync(
            [Description(description: "Empty or 'agent' = yours, 'free' = your free camera.")]
            string cameraName = "",
            [Description(description: "Object path (Workspace.Plane) or name to orbit; wins over the point.")]
            string target = null,
            [Description(description: "Point to orbit in Roblox studs (give X, Y and Z).")]
            float? targetX = null,
            [Description(description: "Point to circle, Y.")]
            float? targetY = null,
            [Description(description: "Point to circle, Z.")]
            float? targetZ = null,
            [Description(description: "Roblox heading in degrees: 0 looks along -Z, 90 along +X; omit to keep.")]
            float? yaw = null,
            [Description(description: "Degrees above the target: 0 level, 89 top-down; omit to keep.")]
            float? pitch = null,
            [Description(description: "Distance in Roblox studs; omit to keep.")]
            float? distance = null,
            [Description(description: "Vertical field of view in degrees (10..120); omit to keep.")]
            float? fov = null,
            CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                CameraOrbitRequest request = new()
                {
                    Target = target,
                    TargetX = StudsToMeters(studs: targetX, metersPerStud: CameraStudScale),
                    TargetY = StudsToMeters(studs: targetY, metersPerStud: CameraStudScale),
                    TargetZ = -StudsToMeters(studs: targetZ, metersPerStud: CameraStudScale),
                    Yaw = yaw,
                    Pitch = pitch,
                    Distance = StudsToMeters(studs: distance, metersPerStud: CameraStudScale),
                    FieldOfView = fov
                };
                if (!request.HasFiniteValues)
                    return Error(code: "invalid_arguments", message: "Target, yaw, pitch, distance and FOV must be finite.");

                if (!_service.TryResolveMovableCamera(cameraName: cameraName, agentRoleId: _agentRoleId,
                        camera: out Camera cam, denial: out CameraMoveDenial denial))
                    return Denied(denial: denial);

                CameraRigResult result = _rig.Orbit(camera: cam, request: request);
                if (!result.Ok)
                    return Error(code: result.ErrorCode ?? "orbit_failed",
                        message: result.Message ?? "Failed to orbit the camera.");

                CameraPose pose = CameraPose.FromCamera(cam: cam);
                Vector3 pivot = ToStuds(position: result.TargetPoint, scale: CameraStudScale);
                float orbitStuds = MetersToStuds(meters: result.Distance, metersPerStud: CameraStudScale);
                string around = result.TargetName != null
                    ? $"'{result.TargetName}'"
                    : $"({F(v: pivot.x)}, {F(v: pivot.y)}, {F(v: pivot.z)})";
                return JsonConvert.SerializeObject(value: new
                {
                    ok = true,
                    summary =
                        $"Orbited '{cam.name}' around {around}: yaw {F(v: result.Yaw)}, pitch {F(v: result.Pitch)}, " +
                        $"distance {F(v: orbitStuds)} studs. Call camera_capture to see the view.",
                    camera = cam.name,
                    target = result.TargetName,
                    pivot = new { x = pivot.x, y = pivot.y, z = pivot.z },
                    yaw = Round(v: result.Yaw),
                    pitch = Round(v: result.Pitch),
                    distance = Round(v: orbitStuds),
                    pose = PoseJson(pose: pose, scale: CameraStudScale, lookAt: result.TargetPoint)
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Error(code: "exception", message: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private async Task<string> ListAsync(CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                IReadOnlyList<AgentCameraInfo> cameras = _service.ListCameras(agentRoleId: _agentRoleId);
                float scale = CameraStudScale;
                List<object> items = new(capacity: cameras.Count);
                foreach (AgentCameraInfo info in cameras)
                    items.Add(item: new
                    {
                        name = info.Name,
                        isMain = info.IsMain,
                        marked = info.IsMarked,
                        movable = info.Movable,
                        free = info.IsFree,
                        pose = PoseJson(pose: info.Pose, scale: scale)
                    });

                return JsonConvert.SerializeObject(value: new { ok = true, count = items.Count, cameras = items });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Error(code: "exception", message: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private static string Error(string code, string message)
        {
            return JsonConvert.SerializeObject(value: new { ok = false, error = code, message });
        }

        private static string Denied(CameraMoveDenial denial)
        {
            return JsonConvert.SerializeObject(value: new
            {
                ok = false,
                error = DenialCode(reason: denial.Reason),
                message = denial.Message
            });
        }

        private static string DenialCode(CameraMoveDenialReason reason)
        {
            return reason switch
            {
                CameraMoveDenialReason.NoCamera => "no_camera",
                _ => "camera_not_movable"
            };
        }

        // WHY this is named for its owner, not MetersPerStud: the camera tools take their scale from the
        // host's ICameraToolSpace, which is a separate seam from RbxSpace's constant. Sharing the name made
        // the conversion lint read this adapter as a second RbxSpace conversion site (MVP1 lint, D2).
        private float CameraStudScale => (_rig as ICameraToolSpace)?.MetersPerStud ??
                                         (_service as ICameraToolSpace)?.MetersPerStud ??
                                         CameraPoseMath.DefaultMetersPerStud;

        // WHY: scalar stud/metre conversions go through CameraPoseMath, the same boundary ToStuds uses, instead of
        // multiplying by a locally aliased MetersPerStud, which the conversion lint refuses as a second conversion site.
        private static float? StudsToMeters(float? studs, float metersPerStud)
        {
            if (!studs.HasValue) return null;
            return CameraPoseMath.StudsToUnity(
                position: new System.Numerics.Vector3(x: studs.Value, y: 0f, z: 0f),
                metersPerStud: metersPerStud).X;
        }

        private static float MetersToStuds(float meters, float metersPerStud)
        {
            return CameraPoseMath.UnityToStuds(
                position: new System.Numerics.Vector3(x: meters, y: 0f, z: 0f),
                metersPerStud: metersPerStud).X;
        }

        private static Vector3 ToStuds(Vector3 position, float scale)
        {
            System.Numerics.Vector3 studs = CameraPoseMath.UnityToStuds(
                position: new System.Numerics.Vector3(x: position.x, y: position.y, z: position.z),
                metersPerStud: scale);
            return new Vector3(x: studs.X, y: studs.Y, z: studs.Z);
        }

        private static object PoseJson(CameraPose pose, float scale, Vector3? lookAt = null)
        {
            Vector3 position = ToStuds(position: pose.Position, scale: scale);
            Vector3 rotation = pose.EulerRotation;
            Vector3 aim = ToStuds(position: lookAt ?? (pose.Position + Quaternion.Euler(euler: rotation) *
                Vector3.forward * scale), scale: scale);
            return new
            {
                position = new { x = position.x, y = position.y, z = position.z },
                lookAt = new { x = aim.x, y = aim.y, z = aim.z },
                rotation = new { x = -rotation.x, y = -rotation.y, z = rotation.z },
                fieldOfView = pose.FieldOfView
            };
        }

        private static float Round(float v)
        {
            return (float)Math.Round(value: v, digits: 2);
        }

        private static string F(float v)
        {
            return v.ToString(format: "0.#", provider: CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Host lift helper: extracts the <c>dataUrl</c> from a successful <c>camera_capture</c> result. Since
        /// OpenAI tool-result messages cannot carry images, the host lifts this into a follow-up user message
        /// so a vision model receives the screenshot as an <c>image_url</c> part. Returns false for
        /// failed/non-image/unparseable results.
        /// </summary>
        public static bool TryGetImageDataUrl(string toolResultJson, out string dataUrl)
        {
            dataUrl = null;
            if (string.IsNullOrWhiteSpace(value: toolResultJson)) return false;

            try
            {
                CaptureResultShape parsed = JsonConvert.DeserializeObject<CaptureResultShape>(value: toolResultJson);
                if (parsed == null || !parsed.ok || string.IsNullOrWhiteSpace(value: parsed.dataUrl)) return false;

                dataUrl = parsed.dataUrl;
                return true;
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// Parses a <c>data:image/&lt;type&gt;;base64,&lt;payload&gt;</c> URL into a MEAI
        /// <see cref="DataContent"/> for attaching to a user message. Returns false for non-image or
        /// malformed data URLs.
        /// </summary>
        public static bool TryParseImageDataUrl(string dataUrl, out DataContent imageContent)
        {
            imageContent = null;
            if (string.IsNullOrWhiteSpace(value: dataUrl) ||
                !dataUrl.StartsWith(value: "data:image/", comparisonType: StringComparison.OrdinalIgnoreCase))
                return false;

            int comma = dataUrl.IndexOf(value: ',');
            int semicolon = dataUrl.IndexOf(value: ';');
            if (comma < 0 || semicolon < 0 || semicolon >= comma) return false;

            // WHY: "data:" is 5 chars and the media type runs up to the first ';'.
            string mediaType = dataUrl.Substring(startIndex: 5, length: semicolon - 5);
            string base64 = dataUrl.Substring(startIndex: comma + 1);
            try
            {
                imageContent = new DataContent(data: Convert.FromBase64String(s: base64), mediaType: mediaType);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // WHY: mirrors only the fields the host image lift needs.
        private sealed class CaptureResultShape
        {
            public bool ok { get; set; }
            public string dataUrl { get; set; }
        }
    }
}
