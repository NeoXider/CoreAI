using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using CoreAI.Vision;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Timing evidence for the P16 readback (DoD: "with async readback on, a capture adds no frame over the budget").
    /// Captures a busy scene repeatedly through <see cref="AsyncGpuCameraFrameReadback"/> and then through
    /// <see cref="SyncCameraFrameReadback"/>, logs the main-thread cost of each capture and the longest frame seen
    /// while capturing, and fails when an async capture blocks the main thread longer than the budget.
    /// <para>
    /// Explicit because timing depends on the machine: run it by name on a GPU machine, and once in a built player
    /// (Test Runner: Run in player) for the recorded run. The budget is <c>COREAI_CAMERA_CAPTURE_BUDGET_MS</c>
    /// (default 16.7 ms, one frame at 60 fps); the capture size is <c>COREAI_CAMERA_CAPTURE_SIZE</c> (default 512).
    /// </para>
    /// </summary>
    [Explicit(reason: "Machine-dependent timing; run by name on a GPU machine and in a built player.")]
    public sealed class CameraCaptureFrameBudgetPlayModeTests
    {
        private const int Captures = 12;
        private const int WarmupFrames = 10;
        private const int ComparisonSamples = 10;
        private const int ComparisonWidth = AgentCameraService.DefaultMaxSize;
        private const int ComparisonHeight = ComparisonWidth * 9 / 16;
        private const double WebGlDisplayBudgetMs = 120d;
        private const double WebGlCameraBudgetMs = 60d;
        private readonly List<GameObject> _created = new();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _created)
                if (go != null)
                    UnityEngine.Object.Destroy(obj: go);

            _created.Clear();
        }

        [UnityTest]
        [Explicit(reason: "Requires a WebGL test player at 1280x720 or 1920x1080 and a GPU timing run.")]
        public IEnumerator WebGl_DirectDisplayAndCameraStayUnderStallBudgets()
        {
            if (Application.platform != RuntimePlatform.WebGLPlayer)
                Assert.Ignore(message: "Run the comparison in a WebGL test player.");

            Camera camera = BuildBusyScene();
            camera.depth = 1000f;
            AddComparisonOverlay();
            using AgentCameraService service = new();
            for (int i = 0; i < WarmupFrames; i++) yield return null;

            int width = Screen.width;
            int height = Screen.height;
            Assert.IsTrue(condition: (width == 1280 && height == 720) || (width == 1920 && height == 1080),
                message: $"Set the WebGL test player's canvas to 1280x720 or 1920x1080. Actual {width}x{height}.");

            double[] screenshots = new double[ComparisonSamples];
            double[] cameras = new double[ComparisonSamples];
            double maxDisplayStallMs = 0d;
            double maxCameraStallMs = 0d;
            for (int sample = -1; sample < ComparisonSamples; sample++)
            {
                yield return null;
                int index = sample;
                yield return UniTask.ToCoroutine(async () =>
                {
                    long started = Stopwatch.GetTimestamp();
                    CameraCaptureResult result = await service.CaptureDisplayAsync(playerCamera: camera,
                        maxSize: ComparisonWidth, format: CaptureImageFormat.Jpeg,
                        cancellationToken: CancellationToken.None);
                    double elapsed = CameraFrameReadback.ElapsedMilliseconds(startTimestamp: started);
                    Assert.IsTrue(condition: result.Ok, message: result.Message ?? result.Error);
                    Assert.AreEqual(expected: CameraReadbackMode.Sync, actual: result.ReadbackMode);
                    CheckComparisonImage(jpeg: result.Bytes, overlay: true);
                    if (index >= 0)
                    {
                        screenshots[index] = elapsed;
                        maxDisplayStallMs = Math.Max(val1: maxDisplayStallMs, val2: result.MainThreadMilliseconds);
                    }

                    await UniTask.NextFrame();
                    started = Stopwatch.GetTimestamp();
                    result = await service.CaptureAsync(camera: camera, isMain: true, maxSize: ComparisonWidth,
                        format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                    elapsed = CameraFrameReadback.ElapsedMilliseconds(startTimestamp: started);
                    Assert.IsTrue(condition: result.Ok, message: result.Message ?? result.Error);
                    Assert.AreEqual(expected: CameraReadbackMode.Sync, actual: result.ReadbackMode);
                    CheckComparisonImage(jpeg: result.Bytes, overlay: false);
                    if (index >= 0)
                    {
                        cameras[index] = elapsed;
                        maxCameraStallMs = Math.Max(val1: maxCameraStallMs, val2: result.MainThreadMilliseconds);
                    }
                });
            }

            Debug.Log(message: string.Format(provider: CultureInfo.InvariantCulture,
                format: "[CameraCaptureComparison] {0}x{1} to {2}x{3}, n={4}, capture median: composed {5:F2} ms, " +
                        "camera-only {6:F2} ms. Maximum main-thread stall: composed {7:F2} ms, camera-only {8:F2} ms.",
                width, height, ComparisonWidth, ComparisonHeight, ComparisonSamples,
                Median(samples: screenshots), Median(samples: cameras), maxDisplayStallMs, maxCameraStallMs));
            Assert.Less(arg1: maxDisplayStallMs, arg2: WebGlDisplayBudgetMs,
                message: "Maximum composed capture main-thread stall.");
            Assert.Less(arg1: maxCameraStallMs, arg2: WebGlCameraBudgetMs,
                message: "Maximum camera-only capture main-thread stall.");
        }

        private void AddComparisonOverlay()
        {
            GameObject root = new(name: "Capture Comparison Canvas");
            _created.Add(item: root);
            Canvas canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = short.MaxValue;
            GameObject swatch = new(name: "Capture Comparison Swatch", components: new[] { typeof(RectTransform),
                typeof(UnityEngine.UI.Image) });
            RectTransform rect = swatch.GetComponent<RectTransform>();
            rect.SetParent(parent: canvas.transform, worldPositionStays: false);
            rect.anchorMin = new Vector2(x: 0f, y: 0.75f);
            rect.anchorMax = new Vector2(x: 0.25f, y: 1f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            swatch.GetComponent<UnityEngine.UI.Image>().color = Color.magenta;
        }

        private static void CheckComparisonImage(byte[] jpeg, bool overlay)
        {
            Assert.IsNotNull(anObject: jpeg, message: "The capture returned no image bytes.");
            Texture2D frame = new(width: 2, height: 2);
            try
            {
                Assert.IsTrue(condition: ImageConversion.LoadImage(tex: frame, data: jpeg));
                Assert.AreEqual(expected: ComparisonWidth, actual: frame.width);
                Assert.AreEqual(expected: ComparisonHeight, actual: frame.height);
                Color pixel = frame.GetPixel(x: frame.width / 8, y: frame.height * 7 / 8);
                Assert.AreEqual(expected: overlay, actual: pixel.r > 0.75f && pixel.g < 0.25f && pixel.b > 0.75f,
                    message: "The Screen Space Overlay swatch must be present only in composed images.");
            }
            finally
            {
                UnityEngine.Object.Destroy(obj: frame);
            }
        }

        private static double Median(double[] samples)
        {
            Array.Sort(array: samples);
            return (samples[samples.Length / 2 - 1] + samples[samples.Length / 2]) / 2.0;
        }

        [UnityTest]
        public IEnumerator AsyncCapture_StaysUnderTheFrameBudget_WhileTheSyncPathIsMeasuredForComparison()
        {
            return UniTask.ToCoroutine(async () =>
            {
                if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                    Assert.Ignore(message: "No graphics device.");

                if (!SystemInfo.supportsAsyncGPUReadback)
                    Assert.Ignore(message: "This device has no AsyncGPUReadback; only the sync path exists here.");

                double budgetMs = ReadDouble(name: "COREAI_CAMERA_CAPTURE_BUDGET_MS", fallback: 1000.0 / 60.0);
                int size = (int)ReadDouble(name: "COREAI_CAMERA_CAPTURE_SIZE",
                    fallback: AgentCameraService.DefaultMaxSize);
                Camera camera = BuildBusyScene();
                int width = size;
                int height = Math.Max(val1: 1, val2: size * 9 / 16);

                for (int i = 0; i < WarmupFrames; i++) await UniTask.Yield(timing: PlayerLoopTiming.Update);

                Measurement asyncPath = await MeasureAsync(readback: new AsyncGpuCameraFrameReadback(), camera: camera,
                    width: width, height: height);
                Measurement syncPath = await MeasureAsync(readback: new SyncCameraFrameReadback(), camera: camera,
                    width: width, height: height);

                Debug.Log(message: string.Format(provider: CultureInfo.InvariantCulture,
                    format:
                    "[CameraCaptureFrameBudget] {0}x{1} on {2} ({3}): async main-thread max {4:0.00} ms / avg {5:0.00} " +
                    "ms, longest frame {6:0.00} ms, readback waited {7} frames; sync main-thread max {8:0.00} ms / " +
                    "avg {9:0.00} ms, longest frame {10:0.00} ms; budget {11:0.00} ms.",
                    width, height, SystemInfo.graphicsDeviceType, Application.isEditor ? "editor" : "player",
                    asyncPath.MaxMainThreadMs, asyncPath.AverageMainThreadMs, asyncPath.LongestFrameMs,
                    asyncPath.FramesWaited,
                    syncPath.MaxMainThreadMs, syncPath.AverageMainThreadMs, syncPath.LongestFrameMs, budgetMs));

                Assert.AreEqual(expected: Captures, actual: asyncPath.AsyncCaptures,
                    message: "every capture took the async path on this device");
                Assert.LessOrEqual(arg1: asyncPath.MaxMainThreadMs, arg2: budgetMs,
                    message: "an async capture must not block the main thread for more than one frame budget");
            });
        }

        private Camera BuildBusyScene()
        {
            GameObject cameraObject = new(name: "FrameBudgetCamera");
            _created.Add(item: cameraObject);
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.transform.SetPositionAndRotation(position: new Vector3(x: 0f, y: 12f, z: -24f),
                rotation: Quaternion.Euler(x: 25f, y: 0f, z: 0f));
            GameObject lightObject = new(name: "FrameBudgetLight");
            _created.Add(item: lightObject);
            Light light = lightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = LightShadows.Soft;
            lightObject.transform.rotation = Quaternion.Euler(x: 50f, y: -30f, z: 0f);
            for (int x = -10; x <= 10; x++)
            for (int z = -10; z <= 10; z++)
            {
                GameObject block = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
                block.transform.position = new Vector3(x: x * 1.2f, y: (x + z) % 3, z: z * 1.2f);
                _created.Add(item: block);
            }

            return camera;
        }

        private static async UniTask<Measurement> MeasureAsync(ICameraFrameReadback readback, Camera camera,
            int width, int height)
        {
            Measurement measurement = new();
            for (int i = 0; i < Captures; i++)
            {
                float frameBefore = Time.unscaledDeltaTime;
                CameraFrameReadbackResult frame = await readback.CaptureAsync(camera: camera, width: width,
                    height: height,
                    format: CaptureImageFormat.Jpeg, jpegQuality: 75, cancellationToken: CancellationToken.None);
                await UniTask.Yield(timing: PlayerLoopTiming.Update);
                measurement.Add(frame: frame,
                    frameMs: Math.Max(val1: frameBefore, val2: Time.unscaledDeltaTime) * 1000.0);
            }

            return measurement;
        }

        private static double ReadDouble(string name, double fallback)
        {
            string raw = Environment.GetEnvironmentVariable(variable: name);
            return double.TryParse(s: raw, style: NumberStyles.Float, provider: CultureInfo.InvariantCulture,
                       result: out double value) &&
                   value > 0
                ? value
                : fallback;
        }

        private sealed class Measurement
        {
            private double _sum;
            private int _count;

            public double MaxMainThreadMs { get; private set; }
            public double LongestFrameMs { get; private set; }
            public int FramesWaited { get; private set; }
            public int AsyncCaptures { get; private set; }
            public double AverageMainThreadMs => _count == 0 ? 0 : _sum / _count;

            public void Add(CameraFrameReadbackResult frame, double frameMs)
            {
                _sum += frame.MainThreadMilliseconds;
                _count++;
                MaxMainThreadMs = Math.Max(val1: MaxMainThreadMs, val2: frame.MainThreadMilliseconds);
                LongestFrameMs = Math.Max(val1: LongestFrameMs, val2: frameMs);
                FramesWaited = Math.Max(val1: FramesWaited, val2: frame.FramesWaited);
                if (frame.Mode == CameraReadbackMode.AsyncGpu) AsyncCaptures++;
            }
        }
    }
}
