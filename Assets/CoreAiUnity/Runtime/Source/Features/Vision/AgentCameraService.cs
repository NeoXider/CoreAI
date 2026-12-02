using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Vision
{
    /// <summary>Encoding for a captured camera frame.</summary>
    public enum CaptureImageFormat
    {
        /// <summary>Lossy JPEG (default) — best for photographic 3D frames / low token cost.</summary>
        Jpeg,

        /// <summary>Lossless PNG — best for crisp UI / pixel-art captures.</summary>
        Png
    }

    /// <summary>Why an agent may not move a camera.</summary>
    public enum CameraMoveDenialReason
    {
        /// <summary>Movement is permitted (no denial).</summary>
        None,

        /// <summary>No camera resolved for the request.</summary>
        NoCamera,

        /// <summary>The camera has no <see cref="CoreAiAgentCamera"/> marker (player cameras are protected).</summary>
        NotMarked,

        /// <summary>The camera is marked but <see cref="CoreAiAgentCamera.AllowMove"/> is false.</summary>
        MovementDisabled,

        /// <summary>The camera is reserved for a different agent role.</summary>
        WrongRole,

        /// <summary>The free agent camera was asked for, but <see cref="AgentCameraOptions.AllowFreeCamera"/> is off.</summary>
        FreeCameraDisabled
    }

    /// <summary>A camera pose snapshot (world position, Euler rotation, vertical FOV).</summary>
    public readonly struct CameraPose
    {
        public CameraPose(Vector3 position, Vector3 eulerRotation, float fieldOfView)
        {
            Position = position;
            EulerRotation = eulerRotation;
            FieldOfView = fieldOfView;
        }

        public Vector3 Position { get; }
        public Vector3 EulerRotation { get; }
        public float FieldOfView { get; }

        public static CameraPose FromCamera(Camera cam)
        {
            Transform t = cam.transform;
            return new CameraPose(position: t.position, eulerRotation: t.eulerAngles, fieldOfView: cam.fieldOfView);
        }
    }

    /// <summary>Result of a movement gate check (denial reason + a human-readable message).</summary>
    public readonly struct CameraMoveDenial
    {
        public CameraMoveDenial(CameraMoveDenialReason reason, string message)
        {
            Reason = reason;
            Message = message;
        }

        public CameraMoveDenialReason Reason { get; }
        public string Message { get; }

        public static CameraMoveDenial Allowed => new(reason: CameraMoveDenialReason.None, message: null);
    }

    /// <summary>Descriptor for one scene camera, evaluated for a specific agent role.</summary>
    public sealed class AgentCameraInfo
    {
        public string Name { get; set; }
        public bool IsMain { get; set; }
        public bool IsMarked { get; set; }
        public bool Movable { get; set; }
        public CameraPose Pose { get; set; }

        /// <summary>True for a free agent camera the service created on demand.</summary>
        public bool IsFree { get; set; }
    }

    /// <summary>Outcome of a camera capture.</summary>
    public sealed class CameraCaptureResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public string CameraName { get; set; }
        public bool IsMain { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int SizeBytes { get; set; }
        public string Format { get; set; }
        public byte[] Bytes { get; set; }
        public CameraPose Pose { get; set; }

        /// <summary>Which readback path produced <see cref="Bytes"/>.</summary>
        public CameraReadbackMode ReadbackMode { get; set; }

        /// <summary>Main-thread render, readback and encoding time in milliseconds.</summary>
        public double MainThreadMilliseconds { get; set; }

        /// <summary>Failure detail when <see cref="Ok"/> is false; null otherwise.</summary>
        public string Message { get; set; }
    }

    /// <summary>
    /// Resolves cameras for agents, enforces the opt-in ownership/movement model, rate-limits captures, and
    /// renders camera frames to image bytes. See <c>Docs/CoreAI/agent-vision.md</c>.
    /// </summary>
    public interface IAgentCameraService
    {
        /// <summary>True when the active scene has finished loading (no capture mid scene-load).</summary>
        bool IsSceneReady { get; }

        /// <summary>Lists every active scene camera, evaluating <c>Movable</c> for <paramref name="agentRoleId"/>.</summary>
        IReadOnlyList<AgentCameraInfo> ListCameras(string agentRoleId);

        /// <summary>
        /// Read-only capture-target resolution: explicit <paramref name="cameraName"/> →
        /// the agent's own marked camera → <see cref="Camera.main"/> → first active camera. Returns null
        /// when no camera exists. Capture never moves the camera, so this is always safe.
        /// <see cref="AgentCameraService"/> also understands the reserved names <c>main</c>, <c>agent</c> and
        /// <c>free</c>.
        /// </summary>
        Camera ResolveCaptureCamera(string cameraName, string agentRoleId, out bool isMain);

        /// <summary>
        /// Movement gate: outputs the camera the agent may move, or a typed <paramref name="denial"/>
        /// explaining why not (unmarked / movement disabled / wrong role / no camera).
        /// </summary>
        bool TryResolveMovableCamera(string cameraName, string agentRoleId, out Camera camera,
            out CameraMoveDenial denial);

        /// <summary>
        /// Applies a move/rotate/look-at to an already-gated camera. <paramref name="errorCode"/> is null on
        /// success; otherwise <c>no_change</c> or <c>target_not_found</c>.
        /// </summary>
        bool TryApplyLook(Camera camera, float? px, float? py, float? pz, float? rx, float? ry, float? rz,
            string lookAtTarget, out string errorCode);

        /// <summary>
        /// Rate limit: reserves a capture slot for <paramref name="agentRoleId"/>. Returns false and the
        /// seconds until the next allowed capture when called too soon after the previous one.
        /// </summary>
        bool TryReserveCapture(string agentRoleId, out double retryAfterSeconds);

        /// <summary>Renders <paramref name="camera"/> to image bytes on the Unity main thread.</summary>
        UniTask<CameraCaptureResult> CaptureAsync(Camera camera, bool isMain, int maxSize, CaptureImageFormat format,
            CancellationToken cancellationToken);
    }

    /// <summary>A camera service that can capture the final display, including visible overlays.</summary>
    public interface IAgentDisplayCapture : IAgentCameraService
    {
        /// <summary>Captures the composed player display with its visible UI.</summary>
        UniTask<CameraCaptureResult> CaptureDisplayAsync(Camera playerCamera, int maxSize, CaptureImageFormat format,
            CancellationToken cancellationToken);
    }

    /// <inheritdoc cref="IAgentCameraService"/>
    /// <remarks>
    /// <para>
    /// <b>Whose camera.</b> An agent's own camera is a camera a designer marked for it with
    /// <see cref="CoreAiAgentCamera"/>, else its free camera: a camera this service creates on demand the first time
    /// the agent asks to move its own camera (or names <c>agent</c>/<c>free</c>). The free camera starts at the main
    /// camera's pose and settings, stays disabled so it never draws to the screen and never becomes
    /// <see cref="Camera.main"/>, is scoped to the role, and is destroyed by <see cref="Dispose"/>. A camera nobody
    /// marked, the player's included, can be captured but never moved.
    /// </para>
    /// <para>
    /// <b>Reserved names.</b> <c>main</c> is <see cref="Camera.main"/>; <c>agent</c> is the agent's own camera
    /// (a marked one, else the free camera); <c>free</c> is always the free camera. An empty name means the own
    /// camera when one exists, else the main camera for a capture and the free camera for a move.
    /// </para>
    /// <para>
    /// Frames go through <see cref="ICameraFrameReadback"/> (async GPU readback where the platform has it), and
    /// look/orbit go through <see cref="IAgentCameraRig"/>; both are replaceable through the constructor.
    /// </para>
    /// </remarks>
    public sealed class AgentCameraService : IAgentDisplayCapture, IAgentCameraRig, ICameraToolSpace, IDisposable
    {
        /// <summary>Default long-edge capture size in pixels.</summary>
        public const int DefaultMaxSize = 512;

        /// <summary>Minimum long-edge capture size in pixels.</summary>
        public const int MinSize = 64;

        /// <summary>Maximum long-edge capture size in pixels (memory + token cap).</summary>
        public const int MaxSize = 1024;

        /// <summary>Default minimum seconds between captures per agent.</summary>
        public const double DefaultMinCaptureIntervalSeconds = 1.0;

        /// <summary>Reserved camera name for <see cref="Camera.main"/>.</summary>
        public const string MainCameraAlias = "main";

        /// <summary>Reserved camera name for the agent's own camera (a marked camera, else the free camera).</summary>
        public const string AgentCameraAlias = "agent";

        /// <summary>Reserved camera name for the free agent camera, created on demand.</summary>
        public const string FreeCameraAlias = "free";

        private const int JpegQuality = 75;
#if UNITY_WEBGL && !UNITY_EDITOR
        private static bool _captureInProgress;
#endif

        private readonly Func<double> _clockSeconds;
        private readonly AgentCameraOptions _options;
        private readonly ICameraFrameReadback _readback;
        private readonly IAgentCameraRig _rig;
        private readonly object _lock = new();
        private readonly Dictionary<string, double> _lastCaptureAtSeconds = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, Camera> _freeCameras = new(comparer: StringComparer.OrdinalIgnoreCase);

        /// <summary>Production constructor: monotonic <see cref="System.Diagnostics.Stopwatch"/> clock, 1s rate limit.</summary>
        public AgentCameraService()
            : this(options: null, readback: null, rig: null, clockSeconds: null)
        {
        }

        /// <summary>Test/config constructor: inject a clock (seconds) and rate-limit interval.</summary>
        public AgentCameraService(Func<double> clockSeconds, double minCaptureIntervalSeconds)
            : this(options: new AgentCameraOptions { MinCaptureIntervalSeconds = minCaptureIntervalSeconds },
                readback: null, rig: null,
                clockSeconds: clockSeconds)
        {
        }

        /// <summary>The given rules with the default readback, rig and clock.</summary>
        public AgentCameraService(AgentCameraOptions options)
            : this(options: options, readback: null, rig: null, clockSeconds: null)
        {
        }

        /// <summary>
        /// Every block injectable; null picks the default: <see cref="AgentCameraOptions.CreateDefault"/>,
        /// <see cref="CameraFrameReadback.CreateDefault"/>, an <see cref="AgentCameraRig"/> over the same options,
        /// and a monotonic clock in seconds.
        /// </summary>
        public AgentCameraService(AgentCameraOptions options, ICameraFrameReadback readback, IAgentCameraRig rig,
            Func<double> clockSeconds)
        {
            _options = options ?? AgentCameraOptions.CreateDefault();
            _readback = readback ?? CameraFrameReadback.CreateDefault();
            _rig = rig ?? new AgentCameraRig(options: _options, targets: new SceneCameraTargetResolver());
            _clockSeconds = clockSeconds ?? DefaultStopwatchClock;
        }

        /// <summary>The rules this service applies; changes take effect on the next call.</summary>
        public AgentCameraOptions Options => _options;

        /// <inheritdoc />
        public float MetersPerStud => (_rig as ICameraToolSpace)?.MetersPerStud ?? CameraPoseMath.DefaultMetersPerStud;

        private static double DefaultStopwatchClock()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        }

        public bool IsSceneReady => SceneManager.GetActiveScene().isLoaded;

        public IReadOnlyList<AgentCameraInfo> ListCameras(string agentRoleId)
        {
            Camera main = Camera.main;
            Camera[] cameras = UnityEngine.Object.FindObjectsByType<Camera>(
                findObjectsInactive: FindObjectsInactive.Exclude, sortMode: FindObjectsSortMode.None);

            List<AgentCameraInfo> list = new(capacity: cameras.Length + _freeCameras.Count);
            HashSet<Camera> listed = new();
            foreach (Camera cam in cameras)
                if (cam != null && listed.Add(item: cam))
                    list.Add(item: Describe(cam: cam, main: main, agentRoleId: agentRoleId));

            // WHY: an edit-mode free camera is DontSave, which object searches can skip, so the tracked ones are added explicitly.
            foreach (Camera free in _freeCameras.Values)
                if (free != null && free.gameObject.activeInHierarchy && listed.Add(item: free))
                    list.Add(item: Describe(cam: free, main: main, agentRoleId: agentRoleId));

            return list;
        }

        public Camera ResolveCaptureCamera(string cameraName, string agentRoleId, out bool isMain)
        {
            Camera cam = ResolveCaptureCandidate(cameraName: cameraName, agentRoleId: agentRoleId);
            isMain = cam != null && cam == Camera.main;
            return cam;
        }

        public bool TryResolveMovableCamera(string cameraName, string agentRoleId, out Camera camera,
            out CameraMoveDenial denial)
        {
            camera = null;
            string trimmed = cameraName?.Trim();
            if (IsReserved(trimmed: trimmed, reservedName: FreeCameraAlias) && !_options.AllowFreeCamera)
            {
                denial = new CameraMoveDenial(reason: CameraMoveDenialReason.FreeCameraDisabled,
                    message:
                    "This game does not give agents a free camera. Call camera_list and move a camera marked " +
                    "movable, if there is one.");
                return false;
            }

            Camera candidate = ResolveMovableCandidate(trimmed: trimmed, agentRoleId: agentRoleId);
            if (candidate == null)
            {
                denial = new CameraMoveDenial(reason: CameraMoveDenialReason.NoCamera,
                    message: string.IsNullOrWhiteSpace(value: cameraName)
                        ? "No camera found to move. Call camera_list to see the cameras."
                        : $"No camera named '{cameraName}' found. Call camera_list to see the cameras, or leave " +
                          "cameraName empty to move your own camera.");
                return false;
            }

            CoreAiAgentCamera marker = candidate.GetComponent<CoreAiAgentCamera>();
            if (marker == null)
            {
                denial = new CameraMoveDenial(reason: CameraMoveDenialReason.NotMarked,
                    message:
                    $"Camera '{candidate.name}' is not agent-controllable, so it cannot be moved (the player's " +
                    "camera is protected). Leave cameraName empty or use 'agent' to move your own camera instead. " +
                    "A designer can make a scene camera movable by adding a CoreAiAgentCamera component with " +
                    "allowMove=true.");
                return false;
            }

            if (!marker.AllowMove)
            {
                denial = new CameraMoveDenial(reason: CameraMoveDenialReason.MovementDisabled,
                    message: $"Camera '{candidate.name}' is marked but has allowMove=false, so it is capture-only." +
                             (_options.AllowFreeCamera
                                 ? " Use cameraName 'free' to move a free camera of your own."
                                 : ""));
                return false;
            }

            if (!marker.AppliesToRole(roleId: agentRoleId))
            {
                denial = new CameraMoveDenial(reason: CameraMoveDenialReason.WrongRole,
                    message:
                    $"Camera '{candidate.name}' is reserved for a different agent role. Leave cameraName empty to " +
                    "move your own camera.");
                return false;
            }

            camera = candidate;
            denial = CameraMoveDenial.Allowed;
            return true;
        }

        public bool TryApplyLook(Camera camera, float? px, float? py, float? pz, float? rx, float? ry, float? rz,
            string lookAtTarget, out string errorCode)
        {
            CameraRigResult result = _rig.Look(camera: camera, request: new CameraLookRequest
            {
                PositionX = px,
                PositionY = py,
                PositionZ = pz,
                RotationX = rx,
                RotationY = ry,
                RotationZ = rz,
                LookAt = lookAtTarget
            });
            errorCode = result.Ok ? null : result.ErrorCode;
            return result.Ok;
        }

        /// <inheritdoc/>
        public CameraRigResult Look(Camera camera, CameraLookRequest request)
        {
            return _rig.Look(camera: camera, request: request);
        }

        /// <inheritdoc/>
        public CameraRigResult Orbit(Camera camera, CameraOrbitRequest request)
        {
            return _rig.Orbit(camera: camera, request: request);
        }

        public bool TryReserveCapture(string agentRoleId, out double retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            double interval = _options.MinCaptureIntervalSeconds;
            if (interval <= 0) return true;

            string key = NormalizeRole(agentRoleId: agentRoleId);
            double now = _clockSeconds();
            lock (_lock)
            {
                if (_lastCaptureAtSeconds.TryGetValue(key: key, value: out double last))
                {
                    double elapsed = now - last;
                    if (elapsed < interval)
                    {
                        retryAfterSeconds = interval - elapsed;
                        return false;
                    }
                }

                _lastCaptureAtSeconds[key: key] = now;
                return true;
            }
        }

        public UniTask<CameraCaptureResult> CaptureAsync(Camera camera, bool isMain, int maxSize,
            CaptureImageFormat format, CancellationToken cancellationToken) =>
            CaptureAsync(camera: camera, isMain: isMain, maxSize: maxSize, format: format, includeDisplay: false,
                cancellationToken: cancellationToken);

        /// <inheritdoc/>
        public UniTask<CameraCaptureResult> CaptureDisplayAsync(Camera playerCamera, int maxSize,
            CaptureImageFormat format, CancellationToken cancellationToken) =>
            CaptureAsync(camera: playerCamera, isMain: true, maxSize: maxSize, format: format, includeDisplay: true,
                cancellationToken: cancellationToken);

        private async UniTask<CameraCaptureResult> CaptureAsync(Camera camera, bool isMain, int maxSize,
            CaptureImageFormat format, bool includeDisplay, CancellationToken cancellationToken)
        {
            if (camera == null) return new CameraCaptureResult { Ok = false, Error = "no_camera" };

            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            if (camera == null) return new CameraCaptureResult { Ok = false, Error = "no_camera" };
            cancellationToken.ThrowIfCancellationRequested();

            string cameraName = camera.name;
            if (includeDisplay && SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return new CameraCaptureResult
                {
                    Ok = false, Error = "display_unavailable", CameraName = cameraName,
                    Message = "Composed display capture requires a graphics device."
                };

            if (includeDisplay && (!Application.isPlaying || !camera.isActiveAndEnabled || camera.targetDisplay != 0 || camera.targetTexture != null))
                return new CameraCaptureResult
                {
                    Ok = false, Error = "display_unavailable", CameraName = cameraName,
                    Message = "The composed display requires Play Mode and a player camera rendering to display 0. " +
                              "Use include_ui=false for a camera-only capture."
                };

            int longEdge = Mathf.Clamp(value: maxSize <= 0 ? DefaultMaxSize : maxSize, min: MinSize, max: MaxSize);
            ComputeSize(pixelWidth: includeDisplay ? Screen.width : camera.pixelWidth,
                pixelHeight: includeDisplay ? Screen.height : camera.pixelHeight, longEdge: longEdge,
                width: out int width, height: out int height);
            CameraPose pose = CameraPose.FromCamera(cam: camera);

            CameraFrameReadbackResult frame;
            TimeSpan timeout = _options.CaptureTimeout;
            double startedAt = _clockSeconds();
#if UNITY_WEBGL && !UNITY_EDITOR
            if (_captureInProgress)
                return new CameraCaptureResult
                {
                    Ok = false, Error = "capture_failed", CameraName = cameraName,
                    Message = "A camera capture is already in progress. Retry when it finishes."
                };

            _captureInProgress = true;
#endif
            try
            {
                using CancellationTokenSource deadline = cancellationToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(
                        token1: cancellationToken, token2: CancellationToken.None)
                    : new CancellationTokenSource();
                using IDisposable timer =
#if UNITY_WEBGL && !UNITY_EDITOR
                    // WHY: the composed watchdog checks the realtime deadline without UniTask's injected Update runner.
                    includeDisplay ? null :
#endif
                    deadline.CancelAfterSlim(delayTimeSpan: timeout,
                    delayType: DelayType.Realtime, delayTiming: PlayerLoopTiming.Update);
                UniTask<CameraFrameReadbackResult> capture = includeDisplay
                    ? CameraFrameReadback.CaptureScreenAsync(width: width, height: height,
                        format: format, jpegQuality: JpegQuality, deadline: startedAt + timeout.TotalSeconds,
                        clockSeconds: _clockSeconds, cancellationToken: deadline.Token)
                    : _readback.CaptureAsync(camera: camera, width: width, height: height,
                        format: format, jpegQuality: JpegQuality, cancellationToken: deadline.Token);
                frame =
#if UNITY_WEBGL && !UNITY_EDITOR
                    // WHY: release the capture slot only after the watchdog has removed the display request.
                    includeDisplay ? await capture :
#endif
                    await CameraCaptureDeadline.AwaitAsync(capture: capture, deadline: deadline.Token,
                        caller: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested || (includeDisplay && frame == null) ||
                    _clockSeconds() - startedAt >= timeout.TotalSeconds)
                    return CaptureTimedOut(cameraName: cameraName, message: frame?.Mode == CameraReadbackMode.Sync
                        ? "Synchronous readback and encoding finished after the capture deadline."
                        : null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_clockSeconds() - startedAt >= timeout.TotalSeconds)
                    return CaptureTimedOut(cameraName: cameraName,
                        message: "The camera capture failed after the capture deadline. " + ex.Message);

                return new CameraCaptureResult
                {
                    Ok = false, Error = "capture_failed", CameraName = cameraName, Message = ex.Message
                };
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            finally
            {
                _captureInProgress = false;
            }
#endif

            byte[] bytes = frame?.Bytes;
            if (bytes == null || bytes.Length == 0)
                return new CameraCaptureResult { Ok = false, Error = "capture_failed", CameraName = cameraName };

            return new CameraCaptureResult
            {
                Ok = true,
                CameraName = cameraName,
                IsMain = isMain,
                Width = width,
                Height = height,
                SizeBytes = bytes.Length,
                Format = format == CaptureImageFormat.Png ? "png" : "jpg",
                Bytes = bytes,
                Pose = pose,
                ReadbackMode = frame.Mode,
                MainThreadMilliseconds = frame.MainThreadMilliseconds
            };
        }

        private static CameraCaptureResult CaptureTimedOut(string cameraName, string message = null)
        {
            return new CameraCaptureResult
            {
                Ok = false, Error = "capture_timeout", CameraName = cameraName,
                Message = message ?? ("The camera did not return a frame before the capture deadline. " +
                                      "Check that the player is rendering and try again.")
            };
        }

        /// <summary>
        /// The free agent camera of <paramref name="agentRoleId"/>. With <paramref name="create"/> it is created on
        /// demand when <see cref="AgentCameraOptions.AllowFreeCamera"/> is on; otherwise only an existing one is
        /// returned. Must run on the Unity main thread.
        /// </summary>
        public bool TryGetFreeCamera(string agentRoleId, bool create, out Camera camera)
        {
            string key = NormalizeRole(agentRoleId: agentRoleId);
            if (_freeCameras.TryGetValue(key: key, value: out camera) && camera != null) return true;

            camera = null;
            if (!create || !_options.AllowFreeCamera) return false;

            camera = CreateFreeCamera(agentRoleId: agentRoleId);
            _freeCameras[key: key] = camera;
            return true;
        }

        /// <summary>True when <paramref name="camera"/> is a free agent camera this service created.</summary>
        public bool IsFreeCamera(Camera camera)
        {
            if (camera == null) return false;

            foreach (Camera free in _freeCameras.Values)
                if (free == camera)
                    return true;

            return false;
        }

        /// <summary>Destroys every free agent camera this service created. Must run on the Unity main thread.</summary>
        public void Dispose()
        {
            foreach (Camera free in _freeCameras.Values)
            {
                if (free == null) continue;

                if (Application.isPlaying)
                    UnityEngine.Object.Destroy(obj: free.gameObject);
                else
                    UnityEngine.Object.DestroyImmediate(obj: free.gameObject);
            }

            _freeCameras.Clear();
        }

        /// <summary>
        /// Renders <paramref name="camera"/> to an offscreen target sized so its long edge is
        /// <paramref name="maxSize"/> (clamped to <see cref="MinSize"/>..<see cref="MaxSize"/>), preserving
        /// aspect ratio, and returns the encoded bytes. Restores the camera target texture and the active
        /// render texture. Must run on the Unity main thread. Synchronous: <see cref="CaptureAsync"/> uses the
        /// non-blocking readback instead.
        /// </summary>
        public static byte[] CaptureToBytes(Camera camera, int maxSize, CaptureImageFormat format,
            out int width, out int height)
        {
            if (camera == null) throw new ArgumentNullException(paramName: nameof(camera));

            int longEdge = Mathf.Clamp(value: maxSize <= 0 ? DefaultMaxSize : maxSize, min: MinSize, max: MaxSize);
            ComputeSize(pixelWidth: camera.pixelWidth, pixelHeight: camera.pixelHeight, longEdge: longEdge,
                width: out width, height: out height);

            // WHY: pooled render target + one cached readback texture instead of a new pair per capture.
            return AiAttachmentUnityExtensions.CaptureCamera(camera: camera, width: width, height: height,
                format: format, jpegQuality: JpegQuality);
        }

        private static void ComputeSize(int pixelWidth, int pixelHeight, int longEdge, out int width, out int height)
        {
            int pw = pixelWidth;
            int ph = pixelHeight;
            if (pw <= 0 || ph <= 0)
            {
                // WHY: an off-display or uninitialized camera reports 0x0 pixels; assume 16:9.
                pw = 1600;
                ph = 900;
            }

            float aspect = pw / (float)ph;
            if (aspect >= 1f)
            {
                width = longEdge;
                height = Mathf.Max(a: 1, b: Mathf.RoundToInt(f: longEdge / aspect));
            }
            else
            {
                height = longEdge;
                width = Mathf.Max(a: 1, b: Mathf.RoundToInt(f: longEdge * aspect));
            }
        }

        private AgentCameraInfo Describe(Camera cam, Camera main, string agentRoleId)
        {
            CoreAiAgentCamera marker = cam.GetComponent<CoreAiAgentCamera>();
            return new AgentCameraInfo
            {
                Name = cam.name,
                IsMain = cam == main,
                IsMarked = marker != null,
                Movable = marker != null && marker.IsMovableBy(roleId: agentRoleId),
                Pose = CameraPose.FromCamera(cam: cam),
                IsFree = IsFreeCamera(camera: cam)
            };
        }

        /// <summary>Read-only resolution for capture. Unknown names fall back to the defaults rather than failing.</summary>
        private Camera ResolveCaptureCandidate(string cameraName, string agentRoleId)
        {
            string trimmed = cameraName?.Trim();
            if (IsReserved(trimmed: trimmed, reservedName: AgentCameraAlias))
            {
                Camera own = FindMarkedOwnCamera(agentRoleId: agentRoleId) ??
                             GetFreeCamera(agentRoleId: agentRoleId, create: true);
                if (own != null) return own;
            }
            else if (IsReserved(trimmed: trimmed, reservedName: FreeCameraAlias))
            {
                Camera free = GetFreeCamera(agentRoleId: agentRoleId, create: true);
                if (free != null) return free;
            }
            else if (string.IsNullOrEmpty(value: trimmed))
            {
                Camera own = FindMarkedOwnCamera(agentRoleId: agentRoleId) ??
                             GetFreeCamera(agentRoleId: agentRoleId, create: false);
                if (own != null) return own;
            }
            else if (!IsReserved(trimmed: trimmed, reservedName: MainCameraAlias))
            {
                Camera named = FindActiveCameraByName(cameraName: trimmed);
                if (named != null) return named;
            }

            Camera main = Camera.main;
            if (main != null) return main;

            return UnityEngine.Object.FindAnyObjectByType<Camera>(findObjectsInactive: FindObjectsInactive.Exclude);
        }

        /// <summary>
        /// Resolution for movement: <c>main</c> → the main camera (so it can be denied); <c>free</c> → the free camera;
        /// a name → that camera; empty or <c>agent</c> → the own marked camera, else the free camera, else the main
        /// camera (denied).
        /// </summary>
        private Camera ResolveMovableCandidate(string trimmed, string agentRoleId)
        {
            if (IsReserved(trimmed: trimmed, reservedName: MainCameraAlias)) return Camera.main;

            if (IsReserved(trimmed: trimmed, reservedName: FreeCameraAlias))
                return GetFreeCamera(agentRoleId: agentRoleId, create: true);

            if (!string.IsNullOrEmpty(value: trimmed) && !IsReserved(trimmed: trimmed, reservedName: AgentCameraAlias))
                return FindActiveCameraByName(cameraName: trimmed);

            return FindMarkedOwnCamera(agentRoleId: agentRoleId) ??
                   GetFreeCamera(agentRoleId: agentRoleId, create: true) ?? Camera.main;
        }

        private Camera GetFreeCamera(string agentRoleId, bool create)
        {
            return TryGetFreeCamera(agentRoleId: agentRoleId, create: create, camera: out Camera camera)
                ? camera
                : null;
        }

        private Camera CreateFreeCamera(string agentRoleId)
        {
            string role = string.IsNullOrWhiteSpace(value: agentRoleId) ? null : agentRoleId.Trim();
            string baseName = string.IsNullOrWhiteSpace(value: _options.FreeCameraName)
                ? AgentCameraOptions.DefaultFreeCameraName
                : _options.FreeCameraName.Trim();
            GameObject go = new(name: role == null ? baseName : $"{baseName} ({role})");
            if (!Application.isPlaying)
                // WHY: an edit-mode agent must not leave its camera in a scene the user later saves.
                go.hideFlags = HideFlags.DontSave;

            Camera camera = go.AddComponent<Camera>();
            Camera main = Camera.main;
            if (main != null)
            {
                // WHY: CopyFrom copies camera settings. The transform is copied separately so the first frame starts at the player's pose.
                camera.CopyFrom(other: main);
                go.transform.SetPositionAndRotation(position: main.transform.position, rotation: main.transform.rotation);
                camera.targetTexture = null;
            }
            else
            {
                go.transform.SetPositionAndRotation(position: new Vector3(x: 0f, y: 10f, z: -10f),
                    rotation: Quaternion.Euler(x: 45f, y: 0f, z: 0f));
            }

            // WHY: disabled, the camera never draws to the screen and never becomes Camera.main; captures call Render() on it explicitly.
            camera.enabled = false;
            go.tag = "Untagged";
            CoreAiAgentCamera marker = go.AddComponent<CoreAiAgentCamera>();
            marker.Configure(role: role, move: true);
            return camera;
        }

        private Camera FindActiveCameraByName(string cameraName)
        {
            Camera[] cameras = UnityEngine.Object.FindObjectsByType<Camera>(
                findObjectsInactive: FindObjectsInactive.Exclude, sortMode: FindObjectsSortMode.None);
            foreach (Camera camera in cameras)
                if (camera != null &&
                    string.Equals(a: camera.name, b: cameraName, comparisonType: StringComparison.Ordinal))
                    return camera;

            foreach (Camera free in _freeCameras.Values)
                if (free != null && free.gameObject.activeInHierarchy &&
                    string.Equals(a: free.name, b: cameraName, comparisonType: StringComparison.Ordinal))
                    return free;

            return null;
        }

        /// <summary>The first active designer-marked camera (not a free camera) that applies to <paramref name="agentRoleId"/>.</summary>
        private Camera FindMarkedOwnCamera(string agentRoleId)
        {
            CoreAiAgentCamera[] markers = UnityEngine.Object.FindObjectsByType<CoreAiAgentCamera>(
                findObjectsInactive: FindObjectsInactive.Exclude, sortMode: FindObjectsSortMode.None);
            foreach (CoreAiAgentCamera marker in markers)
                if (marker != null && marker.AppliesToRole(roleId: agentRoleId) && marker.TargetCamera != null &&
                    !IsFreeCamera(camera: marker.TargetCamera))
                    return marker.TargetCamera;

            return null;
        }

        private static bool IsReserved(string trimmed, string reservedName)
        {
            return string.Equals(a: trimmed, b: reservedName, comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeRole(string agentRoleId)
        {
            return string.IsNullOrWhiteSpace(value: agentRoleId) ? "*" : agentRoleId.Trim();
        }
    }
}
