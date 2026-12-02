using System;
using System.Diagnostics;
using System.Threading;
using Cysharp.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace CoreAI.Vision
{
    /// <summary>How a camera frame was read back from the GPU.</summary>
    public enum CameraReadbackMode
    {
        /// <summary>Synchronous <c>ReadPixels</c> on the main thread (stalls until the GPU finishes the frame).</summary>
        Sync,

        /// <summary><see cref="AsyncGPUReadback"/>: the frame arrives a few frames later without stalling.</summary>
        AsyncGpu
    }

    /// <summary>One encoded camera frame and what producing it cost the main thread.</summary>
    public sealed class CameraFrameReadbackResult
    {
        public CameraFrameReadbackResult(byte[] bytes, CameraReadbackMode mode, int framesWaited,
            double mainThreadMilliseconds)
        {
            Bytes = bytes;
            Mode = mode;
            FramesWaited = framesWaited;
            MainThreadMilliseconds = mainThreadMilliseconds;
        }

        /// <summary>The encoded JPEG or PNG.</summary>
        public byte[] Bytes { get; }

        /// <summary>Which path produced the frame.</summary>
        public CameraReadbackMode Mode { get; }

        /// <summary>Frames between the render and the moment the pixels were available (0 for the sync path).</summary>
        public int FramesWaited { get; }

        /// <summary>
        /// Main-thread time the capture blocked, in milliseconds: render submission, readback (the whole GPU stall on
        /// the sync path) and encoding. Waiting frames do not count; they never block.
        /// </summary>
        public double MainThreadMilliseconds { get; }
    }

    /// <summary>
    /// Renders a camera into a pooled offscreen target and returns the encoded frame. The camera's own target
    /// texture and the active render texture are restored, and its transform is never touched. Every camera tool
    /// captures through this one seam: <see cref="AgentCameraService"/> (<c>camera_capture</c>). Replace it to
    /// change how frames are read back; the default is <see cref="CameraFrameReadback.CreateDefault"/>.
    /// </summary>
    public interface ICameraFrameReadback
    {
        /// <summary>
        /// Captures <paramref name="camera"/> at exactly <paramref name="width"/>x<paramref name="height"/> pixels after
        /// the current frame has finished drawing. Call from the Unity main thread; the task may complete frames later.
        /// Throws <see cref="OperationCanceledException"/> on cancellation.
        /// </summary>
        UniTask<CameraFrameReadbackResult> CaptureAsync(Camera camera, int width, int height,
            CaptureImageFormat format, int jpegQuality, CancellationToken cancellationToken);
    }

    /// <summary>Factory for the shipped readback strategy.</summary>
    public static class CameraFrameReadback
    {
        /// <summary>
        /// Native players use <see cref="AsyncGpuCameraFrameReadback"/> with a per-capture synchronous fallback.
        /// WebGL uses synchronous readback at the requested capture resolution.
        /// </summary>
        public static ICameraFrameReadback CreateDefault()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return CreateDefault(isWebGl: true);
#else
            return CreateDefault(isWebGl: false);
#endif
        }

        internal static ICameraFrameReadback CreateDefault(bool isWebGl) =>
            isWebGl ? new SyncCameraFrameReadback() : new AsyncGpuCameraFrameReadback();

        internal static async UniTask<CameraFrameReadbackResult> CaptureScreenAsync(int width, int height,
            CaptureImageFormat format, int jpegQuality, double deadline, Func<double> clockSeconds,
            CancellationToken cancellationToken)
        {
            bool ready = await ComposedFrameCapture.WaitForDrawAsync(cancellationToken: cancellationToken,
                deadline: deadline, clockSeconds: clockSeconds);
            if (!ready) return null;
#if UNITY_EDITOR
            // WHY: in the Editor the back buffer at FinishFrameRendering is the Game view window's (its toolbar, upside
            // down, at the docked size), so an agent saw a black frame with a tiny flipped game; the game image is
            // only in place at the end of the frame. Players keep capturing at the hook.
            await ComposedFrameCapture.WaitForEndOfFrameAsync(cancellationToken: cancellationToken);
#endif
            cancellationToken.ThrowIfCancellationRequested();
            if (clockSeconds() >= deadline) return null;
            long started = Stopwatch.GetTimestamp();
            byte[] bytes = AiAttachmentUnityExtensions.CaptureScreen(width: width, height: height, format: format,
                jpegQuality: jpegQuality);
            return new CameraFrameReadbackResult(bytes: bytes, mode: CameraReadbackMode.Sync, framesWaited: 0,
                mainThreadMilliseconds: ElapsedMilliseconds(startTimestamp: started));
        }

        internal static double ElapsedMilliseconds(long startTimestamp)
        {
            return (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        }
    }

    /// <summary>
    /// The synchronous path: renders into a pooled target, <c>ReadPixels</c> into one cached readback texture and
    /// encodes, all in one main-thread step (the same pipeline as <c>Camera.CaptureAiAttachment</c>). Works on every
    /// platform, WebGL included; the cost is a GPU stall on the capture frame.
    /// </summary>
    public sealed class SyncCameraFrameReadback : ICameraFrameReadback
    {
        /// <inheritdoc/>
        public async UniTask<CameraFrameReadbackResult> CaptureAsync(Camera camera, int width, int height,
            CaptureImageFormat format, int jpegQuality, CancellationToken cancellationToken)
        {
            if (camera == null) throw new ArgumentNullException(paramName: nameof(camera));

            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            // WHY: the offscreen render is explicit and does not need a frame to reach presentation.
            cancellationToken.ThrowIfCancellationRequested();
            return CaptureNow(camera: camera, width: width, height: height, format: format, jpegQuality: jpegQuality);
        }

        internal static CameraFrameReadbackResult CaptureNow(Camera camera, int width, int height,
            CaptureImageFormat format, int jpegQuality)
        {
            if (camera == null)
                throw new InvalidOperationException(message: "The camera was destroyed before its frame was captured.");

            long started = Stopwatch.GetTimestamp();
            byte[] bytes = AiAttachmentUnityExtensions.CaptureCamera(camera: camera,
                width: Math.Max(val1: 1, val2: width), height: Math.Max(val1: 1, val2: height),
                format: format, jpegQuality: jpegQuality);
            return new CameraFrameReadbackResult(bytes: bytes, mode: CameraReadbackMode.Sync, framesWaited: 0,
                mainThreadMilliseconds: CameraFrameReadback.ElapsedMilliseconds(startTimestamp: started));
        }
    }

    /// <summary>
    /// The asynchronous path: renders into a pooled target (<see cref="RenderTexture.GetTemporary(int, int, int, RenderTextureFormat, RenderTextureReadWrite)"/>),
    /// requests an <see cref="AsyncGPUReadback"/>, waits for it frame by frame without blocking, then encodes the
    /// raw pixels straight from native memory. The main thread pays for the render submission and the encode, never
    /// for a GPU readback stall. Falls back to <see cref="SyncCameraFrameReadback"/> when the platform has no async
    /// readback, the request fails, the target format cannot be encoded, or the request is not done within
    /// <see cref="MaxWaitFrames"/> frames. The renderer and synchronous fallback can still stall the main thread.
    /// </summary>
    public sealed class AsyncGpuCameraFrameReadback : ICameraFrameReadback
    {
        /// <summary>Default number of frames to wait for a readback before falling back to the sync path.</summary>
        public const int DefaultMaxWaitFrames = 30;

        private readonly ICameraFrameReadback _fallback;
        private readonly Func<bool> _isSupported;

        /// <summary>Platform detection through <see cref="SystemInfo.supportsAsyncGPUReadback"/>, sync fallback.</summary>
        public AsyncGpuCameraFrameReadback()
            : this(fallback: null, isSupported: null, maxWaitFrames: DefaultMaxWaitFrames)
        {
        }

        /// <summary>
        /// <paramref name="fallback"/> captures when async readback cannot (null = <see cref="SyncCameraFrameReadback"/>);
        /// <paramref name="isSupported"/> replaces the platform check (null = <see cref="SystemInfo.supportsAsyncGPUReadback"/>).
        /// </summary>
        public AsyncGpuCameraFrameReadback(ICameraFrameReadback fallback, Func<bool> isSupported, int maxWaitFrames)
        {
            _fallback = fallback ?? new SyncCameraFrameReadback();
            _isSupported = isSupported ?? (() => SystemInfo.supportsAsyncGPUReadback);
            MaxWaitFrames = Math.Max(val1: 1, val2: maxWaitFrames);
        }

        /// <summary>Frames to wait for a pending readback before the frame is captured through the fallback instead.</summary>
        public int MaxWaitFrames { get; }

        /// <inheritdoc/>
        public async UniTask<CameraFrameReadbackResult> CaptureAsync(Camera camera, int width, int height,
            CaptureImageFormat format, int jpegQuality, CancellationToken cancellationToken)
        {
            if (camera == null) throw new ArgumentNullException(paramName: nameof(camera));

            if (!_isSupported())
                return await _fallback.CaptureAsync(camera: camera, width: width, height: height, format: format,
                    jpegQuality: jpegQuality, cancellationToken: cancellationToken);

            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (camera == null)
                throw new InvalidOperationException(message: "The camera was destroyed before its frame was captured.");

            width = Math.Max(val1: 1, val2: width);
            height = Math.Max(val1: 1, val2: height);
            RenderTexture target = AiAttachmentUnityExtensions.RentCaptureTarget(width: width, height: height, depthBuffer: 24,
                format: RenderTextureFormat.ARGB32,
                readWrite: RenderTextureReadWrite.Default);
            try
            {
                GraphicsFormat graphicsFormat = target.graphicsFormat;
                if (!IsEncodable(format: graphicsFormat))
                    return await _fallback.CaptureAsync(camera: camera, width: width, height: height, format: format,
                        jpegQuality: jpegQuality,
                        cancellationToken: cancellationToken);

                long started = Stopwatch.GetTimestamp();
                Render(camera: camera, target: target);
                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(src: target, mipIndex: 0);
                double mainThreadMs = CameraFrameReadback.ElapsedMilliseconds(startTimestamp: started);
                int framesWaited = 0;
                while (!request.done && framesWaited < MaxWaitFrames)
                {
                    await UniTask.Yield(timing: PlayerLoopTiming.Update, cancellationToken: cancellationToken);
                    framesWaited++;
                    request.Update();
                }

                if (!request.done || request.hasError)
                    return await _fallback.CaptureAsync(camera: camera, width: width, height: height, format: format,
                        jpegQuality: jpegQuality,
                        cancellationToken: cancellationToken);

                long encodeStarted = Stopwatch.GetTimestamp();
                NativeArray<byte> pixels = request.GetData<byte>();
                if (pixels.Length < width * height * 4)
                    return await _fallback.CaptureAsync(camera: camera, width: width, height: height, format: format,
                        jpegQuality: jpegQuality,
                        cancellationToken: cancellationToken);

                byte[] bytes;
                try
                {
                    bytes = Encode(pixels: pixels, graphicsFormat: graphicsFormat, width: width, height: height,
                        format: format, jpegQuality: jpegQuality);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                                           ex is UnityException)
                {
                    // WHY: an encoder that rejects this platform's readback layout must cost one slower frame, not the capture.
                    return await _fallback.CaptureAsync(camera: camera, width: width, height: height, format: format,
                        jpegQuality: jpegQuality,
                        cancellationToken: cancellationToken);
                }

                mainThreadMs += CameraFrameReadback.ElapsedMilliseconds(startTimestamp: encodeStarted);
                return new CameraFrameReadbackResult(bytes: bytes, mode: CameraReadbackMode.AsyncGpu,
                    framesWaited: framesWaited, mainThreadMilliseconds: mainThreadMs);
            }
            finally
            {
                RenderTexture.ReleaseTemporary(temp: target);
            }
        }

        /// <summary>True for the 8-bit four-channel layouts the encoder reads straight from a readback buffer.</summary>
        internal static bool IsEncodable(GraphicsFormat format)
        {
            return format == GraphicsFormat.R8G8B8A8_SRGB || format == GraphicsFormat.R8G8B8A8_UNorm ||
                   format == GraphicsFormat.B8G8R8A8_SRGB || format == GraphicsFormat.B8G8R8A8_UNorm;
        }

        private static void Render(Camera camera, RenderTexture target)
        {
            // WHY: an HDR render target - see AiAttachmentUnityExtensions.CaptureCamera; the readback target stays
            // the 8-bit sRGB texture the encoder reads, and the HDR frame is converted into it.
            bool hdr = camera.allowHDR &&
                       SystemInfo.SupportsRenderTextureFormat(format: RenderTextureFormat.DefaultHDR);
            RenderTexture rendered = hdr
                ? AiAttachmentUnityExtensions.RentCaptureTarget(width: target.width, height: target.height, depthBuffer: 24,
                    format: RenderTextureFormat.DefaultHDR)
                : target;
            RenderTexture previousTarget = camera.targetTexture;
            RenderTexture previousActive = RenderTexture.active;
            try
            {
                if (camera.clearFlags != CameraClearFlags.Skybox && camera.clearFlags != CameraClearFlags.SolidColor)
                {
                    // WHY: a pooled target keeps whatever the last user drew into it, and a camera that clears only depth or nothing would composite its frame over that stale image.
                    RenderTexture.active = rendered;
                    GL.Clear(clearDepth: true, clearColor: true, backgroundColor: Color.clear);
                }

                AiAttachmentUnityExtensions.RenderCamera(camera: camera, target: rendered);
                if (hdr) Graphics.Blit(source: rendered, dest: target);
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                if (hdr) RenderTexture.ReleaseTemporary(temp: rendered);
            }
        }

        private static byte[] Encode(NativeArray<byte> pixels, GraphicsFormat graphicsFormat, int width, int height,
            CaptureImageFormat format, int jpegQuality)
        {
            if (format == CaptureImageFormat.Png)
            {
                // WHY: a camera's background alpha is whatever its clear colour says (often near zero); the sync path reads RGB only, so the PNG is made opaque to match it.
                NativeArray<byte> opaque = new(length: pixels.Length, allocator: Allocator.TempJob,
                    options: NativeArrayOptions.UninitializedMemory);
                try
                {
                    NativeArray<byte>.Copy(src: pixels, dst: opaque);
                    for (int i = 3; i < opaque.Length; i += 4) opaque[index: i] = 255;

                    NativeArray<byte> png = ImageConversion.EncodeNativeArrayToPNG(input: opaque,
                        format: graphicsFormat,
                        width: (uint)width, height: (uint)height);
                    try
                    {
                        return png.ToArray();
                    }
                    finally
                    {
                        png.Dispose();
                    }
                }
                finally
                {
                    opaque.Dispose();
                }
            }

            NativeArray<byte> jpg = ImageConversion.EncodeNativeArrayToJPG(input: pixels, format: graphicsFormat,
                width: (uint)width,
                height: (uint)height, rowBytes: 0, quality: Mathf.Clamp(value: jpegQuality, min: 1, max: 100));
            try
            {
                return jpg.ToArray();
            }
            finally
            {
                jpg.Dispose();
            }
        }
    }
}
