using System;
using CoreAI.Ai;
using CoreAI.Vision;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace CoreAI
{
    /// <summary>
    /// Turns Unity objects into <see cref="AiAttachment"/>s for <c>CoreAi.AskAsync</c> / <c>StreamAsync</c> /
    /// <c>SmartAskAsync</c> and <see cref="AiTaskRequest.Attachments"/>. Everything else (files, bytes, base64,
    /// data URLs, text) is engine-free on <see cref="AiAttachment"/> itself.
    /// <code>
    /// string a = await CoreAi.AskAsync("What is on screen?", Camera.main.CaptureAiAttachment());
    /// string b = await CoreAi.AskAsync("Name this item", itemIcon.ToAiAttachment());          // Sprite
    /// string c = await CoreAi.AskAsync("Compare", new[] { before.ToAiAttachment(), after.ToAiAttachment() });
    /// string d = await CoreAi.AskAsync("Review", levelScript.ToAiAttachment("level.lua"));   // TextAsset
    /// </code>
    /// <para>
    /// Must run on the Unity main thread. Allocations are what the engine forces — one encoded
    /// <c>byte[]</c> per image, wrapped by the attachment without a copy (CoreAI reads it on every provider request
    /// of the turn, so do not reuse it before the request's task completes): a readable, uncompressed
    /// <see cref="Texture2D"/> at its own size is encoded directly; anything else (a GPU-only or compressed
    /// texture, a sprite region, a render texture, a camera, a downscale) goes through a pooled
    /// <see cref="RenderTexture.GetTemporary(int, int, int)"/> and one cached readback texture that is only
    /// reinitialized when the size or format changes. A readback above <see cref="MaxCachedReadbackPixels"/> is
    /// released right after the capture, so one huge capture never stays pinned in memory.
    /// </para>
    /// <para>
    /// Textures and render textures are downscaled to a long edge of <see cref="DefaultMaxSide"/> by default (what
    /// vision models use anyway); pass <c>maxSide: 0</c> for the native size. Cameras default to 512.
    /// </para>
    /// </summary>
    public static class AiAttachmentUnityExtensions
    {
        /// <summary>Default JPEG quality (1..100) for every helper here.</summary>
        public const int DefaultJpegQuality = 75;

        /// <summary>Default long edge (pixels) for texture, sprite and render-texture attachments; 0 = native size.</summary>
        public const int DefaultMaxSide = 1024;

        /// <summary>The largest readback (4 megapixels) that stays cached between captures.</summary>
        public const int MaxCachedReadbackPixels = 4 * 1024 * 1024;

        private static Texture2D _readback;

        /// <summary>
        /// Encodes a texture as an image attachment. <paramref name="maxSide"/> &gt; 0 downscales so the long
        /// edge fits (default <see cref="DefaultMaxSide"/>; vision models rarely use more); 0 keeps the native size,
        /// which for a 4096² texture means a 64 MB GPU readback. Works for GPU-only and compressed textures too.
        /// </summary>
        public static AiAttachment ToAiAttachment(
            this Texture2D texture,
            int maxSide = DefaultMaxSide,
            CaptureImageFormat format = CaptureImageFormat.Jpeg,
            int jpegQuality = DefaultJpegQuality,
            string fileName = "")
        {
            if (texture == null) throw new ArgumentNullException(paramName: nameof(texture));

            Fit(sourceWidth: texture.width, sourceHeight: texture.height, maxSide: maxSide, width: out int width,
                height: out int height);
            if (width == texture.width && height == texture.height && texture.isReadable &&
                IsDirectlyEncodable(format: texture.format))
                return Wrap(bytes: Encode(texture: texture, format: format, jpegQuality: jpegQuality), format: format,
                    fileName: fileName);

            return Wrap(
                bytes: BlitAndEncode(source: texture, region: null, width: width, height: height, format: format,
                    jpegQuality: jpegQuality), format: format, fileName: fileName);
        }

        /// <summary>
        /// Encodes the sprite's own region (not the whole atlas) as an image attachment; PNG by default so
        /// transparency survives. <paramref name="maxSide"/> as in <see cref="ToAiAttachment(Texture2D, int, CaptureImageFormat, int, string)"/>.
        /// </summary>
        public static AiAttachment ToAiAttachment(
            this Sprite sprite,
            int maxSide = DefaultMaxSide,
            CaptureImageFormat format = CaptureImageFormat.Png,
            int jpegQuality = DefaultJpegQuality,
            string fileName = "")
        {
            if (sprite == null) throw new ArgumentNullException(paramName: nameof(sprite));

            Texture2D texture = sprite.texture;
            Rect region;
            try
            {
                region = sprite.textureRect;
            }
            catch (UnityException)
            {
                // WHY: a tightly packed atlas sprite has no rectangular region; send the whole texture.
                region = new Rect(x: 0, y: 0, width: texture.width, height: texture.height);
            }

            Fit(sourceWidth: Mathf.RoundToInt(f: region.width), sourceHeight: Mathf.RoundToInt(f: region.height),
                maxSide: maxSide,
                width: out int width, height: out int height);
            return Wrap(
                bytes: BlitAndEncode(source: texture, region: region, width: width, height: height, format: format,
                    jpegQuality: jpegQuality), format: format,
                fileName: string.IsNullOrEmpty(value: fileName) ? sprite.name : fileName);
        }

        /// <summary>
        /// Encodes the current content of a render texture as an image attachment. <paramref name="maxSide"/> as in
        /// <see cref="ToAiAttachment(Texture2D, int, CaptureImageFormat, int, string)"/> (default
        /// <see cref="DefaultMaxSide"/>, 0 = native size).
        /// </summary>
        public static AiAttachment ToAiAttachment(
            this RenderTexture renderTexture,
            int maxSide = DefaultMaxSide,
            CaptureImageFormat format = CaptureImageFormat.Jpeg,
            int jpegQuality = DefaultJpegQuality,
            string fileName = "")
        {
            if (renderTexture == null) throw new ArgumentNullException(paramName: nameof(renderTexture));

            Fit(sourceWidth: renderTexture.width, sourceHeight: renderTexture.height, maxSide: maxSide,
                width: out int width, height: out int height);
            byte[] bytes = width == renderTexture.width && height == renderTexture.height
                ? ReadBackAndEncode(source: renderTexture, width: width, height: height, format: format,
                    jpegQuality: jpegQuality, keepAlpha: format == CaptureImageFormat.Png)
                : BlitAndEncode(source: renderTexture, region: null, width: width, height: height, format: format,
                    jpegQuality: jpegQuality);
            return Wrap(bytes: bytes, format: format, fileName: fileName);
        }

        /// <summary>
        /// Renders <paramref name="camera"/> offscreen (the world as that camera sees it; screen-space overlay UI
        /// is not part of a camera render) and returns the frame as an image attachment. The long edge is
        /// <paramref name="maxSide"/> (default 512; 0 = the camera's pixel size), aspect ratio kept. The camera's
        /// target texture and the active render texture are restored.
        /// </summary>
        public static AiAttachment CaptureAiAttachment(
            this Camera camera,
            int maxSide = 512,
            CaptureImageFormat format = CaptureImageFormat.Jpeg,
            int jpegQuality = DefaultJpegQuality,
            string fileName = "")
        {
            if (camera == null) throw new ArgumentNullException(paramName: nameof(camera));

            int pixelWidth = camera.pixelWidth > 0 ? camera.pixelWidth : 1600;
            int pixelHeight = camera.pixelHeight > 0 ? camera.pixelHeight : 900;
            Fit(sourceWidth: pixelWidth, sourceHeight: pixelHeight, maxSide: maxSide, width: out int width,
                height: out int height);
            return Wrap(
                bytes: CaptureCamera(camera: camera, width: width, height: height, format: format,
                    jpegQuality: jpegQuality), format: format,
                fileName: string.IsNullOrEmpty(value: fileName) ? camera.name : fileName);
        }

        /// <summary>
        /// A text attachment from a <see cref="TextAsset"/> (Lua, JSON, Markdown, ...), inlined into the prompt for
        /// every model. <paramref name="fileName"/> (default: the asset name) drives the media type; Unity strips
        /// the extension from asset names, so pass e.g. <c>"enemy.lua"</c> to label it precisely.
        /// </summary>
        public static AiAttachment ToAiAttachment(this TextAsset textAsset, string fileName = "", string mediaType = "")
        {
            if (textAsset == null) throw new ArgumentNullException(paramName: nameof(textAsset));

            return AiAttachment.FromText(fileName: string.IsNullOrEmpty(value: fileName) ? textAsset.name : fileName,
                text: textAsset.text,
                mediaType: mediaType);
        }

        /// <summary>
        /// Renders <paramref name="camera"/> into a pooled render texture of exactly
        /// <paramref name="width"/>×<paramref name="height"/> and returns the encoded frame (RGB, no alpha).
        /// Shared by the camera tools so every capture reuses the same pooled targets.
        /// </summary>
        internal static byte[] CaptureCamera(Camera camera, int width, int height, CaptureImageFormat format,
            int jpegQuality)
        {
            // WHY: an HDR render target - URP renders a camera that draws into a texture in that texture's own
            // format, so an 8-bit target clipped every HDR value before post-processing and the AI never saw
            // bloom; the HDR frame is converted into the 8-bit sRGB texture the encoder reads.
            bool hdr = camera.allowHDR &&
                       SystemInfo.SupportsRenderTextureFormat(format: RenderTextureFormat.DefaultHDR);
            RenderTexture target = RentCaptureTarget(width: width, height: height, depthBuffer: 24,
                format: hdr ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.ARGB32);
            RenderTexture encoded = target;
            RenderTexture previousTarget = camera.targetTexture;
            RenderTexture previousActive = RenderTexture.active;
            try
            {
                if (hdr)
                    encoded = RentCaptureTarget(width: width, height: height, depthBuffer: 0,
                        format: RenderTextureFormat.ARGB32, readWrite: RenderTextureReadWrite.sRGB);


                if (camera.clearFlags != CameraClearFlags.Skybox && camera.clearFlags != CameraClearFlags.SolidColor)
                {
                    // WHY: a pooled target keeps whatever the last user drew into it, and a camera that clears only depth or nothing would composite its frame over that stale image.
                    RenderTexture.active = target;
                    GL.Clear(clearDepth: true, clearColor: true, backgroundColor: Color.clear);
                }

                RenderCamera(camera: camera, target: target);
                if (hdr) Graphics.Blit(source: target, dest: encoded);

                return ReadBackAndEncode(source: encoded, width: width, height: height, format: format,
                    jpegQuality: jpegQuality, keepAlpha: false);
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                if (encoded != target) RenderTexture.ReleaseTemporary(temp: encoded);

                RenderTexture.ReleaseTemporary(temp: target);
            }
        }

        private static Func<Camera, RenderTexture, bool> _singleCameraRenderer;

        /// <summary>Registers a render-pipeline adapter that renders exactly one camera into the supplied target.</summary>
        public static void RegisterSingleCameraRenderer(Func<Camera, RenderTexture, bool> renderer) =>
            _singleCameraRenderer = renderer;

        internal static RenderTexture RentCaptureTarget(int width, int height, int depthBuffer,
            RenderTextureFormat format, RenderTextureReadWrite readWrite = RenderTextureReadWrite.Default)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new NotSupportedException(message: "Camera capture requires a graphics device.");

            RenderTexture target = RenderTexture.GetTemporary(width: width, height: height, depthBuffer: depthBuffer,
                format: format, readWrite: readWrite);
            try
            {
                EnsureCaptureTargetCreated(target: target);
                return target;
            }
            catch
            {
                RenderTexture.ReleaseTemporary(temp: target);
                throw;
            }
        }

        private static void EnsureCaptureTargetCreated(RenderTexture target)
        {
            if (target.IsCreated()) return;

            // WHY: temporary targets can be lazy or lose their GPU backing after a context reset.
            RenderTexture previous = RenderTexture.active;
            try
            {
                if (!target.Create())
                    throw new InvalidOperationException(message: $"Could not create a {target.width}x{target.height} capture target.");
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        internal static void RenderCamera(Camera camera, RenderTexture target)
        {
            EnsureCaptureTargetCreated(target: target);

            camera.targetTexture = target;
            if (!camera.TryGetCullingParameters(cullingParameters: out _))
                throw new InvalidOperationException(message: "This camera has an invalid view. Check its projection or select another camera.");

            if (GraphicsSettings.currentRenderPipeline == null)
            {
                camera.Render();
                return;
            }

            if (_singleCameraRenderer?.Invoke(arg1: camera, arg2: target) != true)
                throw new NotSupportedException(message: "The active render pipeline has no single-camera capture adapter.");
        }

        internal static byte[] CaptureScreen(int width, int height, CaptureImageFormat format, int jpegQuality)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Screen.width <= 0 || Screen.height <= 0)
                throw new NotSupportedException(message: "Display capture requires a visible game surface.");

            RenderTexture previousActive = RenderTexture.active;
            RenderTexture screen = RentCaptureTarget(width: Screen.width, height: Screen.height,
                depthBuffer: 0, format: RenderTextureFormat.ARGB32, readWrite: RenderTextureReadWrite.sRGB);
            try
            {
                // WHY: keep the full display on the GPU and read only the requested image size.
                ScreenCapture.CaptureScreenshotIntoRenderTexture(renderTexture: screen);
                // WHY: on graphics APIs whose texture origin is at the top (Direct3D, Vulkan, Metal) the display lands
                // in the render texture upside down; the Editor's agent capture came out mirrored top to bottom.
                bool flip = SystemInfo.graphicsUVStartsAtTop;
#if !UNITY_WEBGL || UNITY_EDITOR
                if (!flip && screen.width == width && screen.height == height)
                    return ReadBackAndEncode(source: screen, width: width, height: height, format: format,
                        jpegQuality: jpegQuality, keepAlpha: false);
#endif

                return BlitAndEncode(source: screen, region: null, width: width, height: height, format: format,
                    jpegQuality: jpegQuality, keepAlpha: false, flipVertically: flip);
            }
            finally
            {
                RenderTexture.active = previousActive;
                RenderTexture.ReleaseTemporary(temp: screen);
            }
        }

        private static byte[] BlitAndEncode(Texture source, Rect? region, int width, int height,
            CaptureImageFormat format, int jpegQuality, bool? keepAlpha = null, bool flipVertically = false)
        {
            RenderTexture target = RentCaptureTarget(width: width, height: height, depthBuffer: 0,
                format: RenderTextureFormat.ARGB32,
                readWrite: RenderTextureReadWrite.sRGB);
            RenderTexture previousActive = RenderTexture.active;
            try
            {
                if (region.HasValue)
                {
                    Rect r = region.Value;
                    Graphics.Blit(source: source, dest: target,
                        scale: new Vector2(x: r.width / source.width, y: r.height / source.height),
                        offset: new Vector2(x: r.x / source.width, y: r.y / source.height));
                }
                else if (flipVertically)
                {
                    Graphics.Blit(source: source, dest: target, scale: new Vector2(x: 1f, y: -1f),
                        offset: new Vector2(x: 0f, y: 1f));
                }
                else
                {
                    Graphics.Blit(source: source, dest: target);
                }

                return ReadBackAndEncode(source: target, width: width, height: height, format: format,
                    jpegQuality: jpegQuality, keepAlpha: keepAlpha ?? format == CaptureImageFormat.Png);
            }
            finally
            {
                RenderTexture.active = previousActive;
                RenderTexture.ReleaseTemporary(temp: target);
            }
        }

        private static byte[] ReadBackAndEncode(RenderTexture source, int width, int height,
            CaptureImageFormat format, int jpegQuality, bool keepAlpha)
        {
            Texture2D readback = GetReadback(width: width, height: height, graphicsFormat: source.graphicsFormat);
            RenderTexture previousActive = RenderTexture.active;
            try
            {
                RenderTexture.active = source;
                readback.ReadPixels(source: new Rect(x: 0, y: 0, width: width, height: height), destX: 0, destY: 0,
                    recalculateMipMaps: false);
                // WHY: matching the render target format lets WebGL read it. Camera PNGs need opaque CPU pixels.
                if (!keepAlpha && format == CaptureImageFormat.Png)
                {
                    NativeArray<byte> pixels = readback.GetRawTextureData<byte>();
                    for (int i = 3; i < pixels.Length; i += 4) pixels[index: i] = 255;
                }

                // WHY: the encoder reads CPU pixels directly, so no GPU upload is needed.
                return Encode(texture: readback, format: format, jpegQuality: jpegQuality);
            }
            finally
            {
                RenderTexture.active = previousActive;
                if ((long)width * height > MaxCachedReadbackPixels) ReleaseReadback();
            }
        }

        /// <summary>Whether a readback texture is currently cached (test hook for the release-above-4-megapixels rule).</summary>
        internal static bool HasCachedReadback => _readback != null;

        private static Texture2D GetReadback(int width, int height, GraphicsFormat graphicsFormat)
        {
            if (_readback == null)
            {
                _readback = new Texture2D(width: width, height: height, format: graphicsFormat, flags: TextureCreationFlags.None)
                {
                    name = "CoreAI attachment readback",
                    hideFlags = HideFlags.HideAndDontSave
                };
                Application.quitting += ReleaseReadback;
#if UNITY_EDITOR
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += ReleaseReadback;
#endif
            }
            else if (_readback.width != width || _readback.height != height || _readback.graphicsFormat != graphicsFormat)
            {
                _readback.Reinitialize(width: width, height: height, format: graphicsFormat, hasMipMap: false);
            }

            return _readback;
        }

        private static void ReleaseReadback()
        {
            Application.quitting -= ReleaseReadback;
#if UNITY_EDITOR
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= ReleaseReadback;
#endif
            if (_readback == null) return;

            if (Application.isPlaying)
                UnityEngine.Object.Destroy(obj: _readback);
            else
                UnityEngine.Object.DestroyImmediate(obj: _readback);

            _readback = null;
        }

        private static byte[] Encode(Texture2D texture, CaptureImageFormat format, int jpegQuality)
        {
            return format == CaptureImageFormat.Png
                ? texture.EncodeToPNG()
                : texture.EncodeToJPG(quality: Mathf.Clamp(value: jpegQuality, min: 1, max: 100));
        }

        private static AiAttachment Wrap(byte[] bytes, CaptureImageFormat format, string fileName)
        {
            return AiAttachment.Image(data: bytes,
                mediaType: format == CaptureImageFormat.Png ? "image/png" : "image/jpeg",
                fileName: fileName ?? "");
        }

        private static bool IsDirectlyEncodable(TextureFormat format)
        {
            return format == TextureFormat.RGBA32 || format == TextureFormat.ARGB32 ||
                   format == TextureFormat.RGB24 || format == TextureFormat.BGRA32;
        }

        private static void Fit(int sourceWidth, int sourceHeight, int maxSide, out int width, out int height)
        {
            width = Mathf.Max(a: 1, b: sourceWidth);
            height = Mathf.Max(a: 1, b: sourceHeight);
            int longEdge = Mathf.Max(a: width, b: height);
            if (maxSide <= 0 || longEdge <= maxSide) return;

            float scale = maxSide / (float)longEdge;
            width = Mathf.Max(a: 1, b: Mathf.RoundToInt(f: width * scale));
            height = Mathf.Max(a: 1, b: Mathf.RoundToInt(f: height * scale));
        }
    }
}
