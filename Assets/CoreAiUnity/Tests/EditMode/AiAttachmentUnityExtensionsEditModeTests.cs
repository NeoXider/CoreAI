using System;
using CoreAI.Ai;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The Unity half of the attachment API (<see cref="AiAttachmentUnityExtensions"/>): textures (direct encode and
    /// the pooled blit path), sprite regions, render textures, camera captures that restore the camera and the active
    /// render texture, the 1024 default long edge, the release of a readback above 4 megapixels, and text assets.
    /// Every image test checks the encoded signature and the decoded size.
    /// </summary>
    [TestFixture]
    public sealed class AiAttachmentUnityExtensionsEditModeTests
    {
        private static readonly byte[] JpegSignature = { 0xFF, 0xD8, 0xFF };
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        [SetUp]
        public void RequireGraphicsDevice()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(
                    message: "No graphics device (batchmode -nographics): textures cannot be rendered or read back.");
        }

        [Test]
        public void ReadableTexture_AtNativeSize_IsEncodedDirectly()
        {
            Texture2D texture = Filled(width: 8, height: 4, format: TextureFormat.RGBA32);
            try
            {
                AiAttachment jpeg = texture.ToAiAttachment(maxSide: 0, fileName: "tile.jpg");
                AiAttachment png = texture.ToAiAttachment(maxSide: 0, format: CaptureImageFormat.Png);

                AssertImage(attachment: jpeg, mediaType: "image/jpeg", signature: JpegSignature, width: 8, height: 4);
                AssertImage(attachment: png, mediaType: "image/png", signature: PngSignature, width: 8, height: 4);
                Assert.AreEqual(expected: "tile.jpg", actual: jpeg.FileName);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: texture);
            }
        }

        [Test]
        public void GpuOnlyTexture_GoesThroughTheBlitPath()
        {
            Texture2D texture = Filled(width: 16, height: 8, format: TextureFormat.RGBA32);
            texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            try
            {
                Assert.IsFalse(condition: texture.isReadable);

                AssertImage(attachment: texture.ToAiAttachment(maxSide: 0), mediaType: "image/jpeg",
                    signature: JpegSignature, width: 16, height: 8);
                AssertImage(attachment: texture.ToAiAttachment(maxSide: 8, format: CaptureImageFormat.Png),
                    mediaType: "image/png",
                    signature: PngSignature, width: 8, height: 4);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: texture);
            }
        }

        [Test]
        public void LargeTexture_IsDownscaledTo1024ByDefault()
        {
            Texture2D texture = Filled(width: 2048, height: 1024, format: TextureFormat.RGBA32);
            try
            {
                Assert.AreEqual(expected: 1024, actual: AiAttachmentUnityExtensions.DefaultMaxSide);
                AssertImage(attachment: texture.ToAiAttachment(), mediaType: "image/jpeg", signature: JpegSignature,
                    width: 1024, height: 512);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: texture);
            }
        }

        [Test]
        public void Sprite_EncodesOnlyItsOwnRegion()
        {
            Texture2D texture = Filled(width: 16, height: 8, format: TextureFormat.RGBA32);
            Sprite sprite = Sprite.Create(texture: texture, rect: new Rect(x: 4, y: 0, width: 8, height: 8),
                pivot: new Vector2(x: 0.5f, y: 0.5f));
            sprite.name = "coin";
            try
            {
                AiAttachment attachment = sprite.ToAiAttachment();

                AssertImage(attachment: attachment, mediaType: "image/png", signature: PngSignature, width: 8,
                    height: 8);
                Assert.AreEqual(expected: "coin", actual: attachment.FileName);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: sprite);
                UnityEngine.Object.DestroyImmediate(obj: texture);
            }
        }

        [Test]
        public void RenderTexture_ReadBackAndDownscale_RestoreTheActiveTarget()
        {
            RenderTexture source = new(width: 32, height: 16, depth: 0, format: RenderTextureFormat.ARGB32);
            RenderTexture other = new(width: 4, height: 4, depth: 0, format: RenderTextureFormat.ARGB32);
            source.Create();
            other.Create();
            RenderTexture previous = RenderTexture.active;
            try
            {
                RenderTexture.active = other;

                AssertImage(attachment: source.ToAiAttachment(maxSide: 0), mediaType: "image/jpeg",
                    signature: JpegSignature, width: 32, height: 16);
                AssertImage(attachment: source.ToAiAttachment(maxSide: 16, format: CaptureImageFormat.Png),
                    mediaType: "image/png",
                    signature: PngSignature, width: 16, height: 8);
                Assert.AreSame(expected: other, actual: RenderTexture.active,
                    message: "The caller's active render texture is restored.");
            }
            finally
            {
                RenderTexture.active = previous;
                source.Release();
                other.Release();
                UnityEngine.Object.DestroyImmediate(obj: source);
                UnityEngine.Object.DestroyImmediate(obj: other);
            }
        }

        [TestCase(arg: CameraClearFlags.SolidColor)]
        [TestCase(arg: CameraClearFlags.Depth)]
        [TestCase(arg: CameraClearFlags.Nothing)]
        public void CameraCapture_RestoresTheCameraTargetAndTheActiveRenderTexture(CameraClearFlags clearFlags)
        {
            GameObject host = new(name: "AiAttachmentUnityExtensions_Camera");
            RenderTexture cameraTarget = new(width: 64, height: 32, depth: 16);
            RenderTexture active = new(width: 4, height: 4, depth: 0);
            RenderTexture previous = RenderTexture.active;
            try
            {
                Camera camera = host.AddComponent<Camera>();
                camera.clearFlags = clearFlags;
                camera.backgroundColor = Color.red;
                camera.targetTexture = cameraTarget;
                RenderTexture.active = active;

                AiAttachment frame = camera.CaptureAiAttachment(maxSide: 32);

                AssertImage(attachment: frame, mediaType: "image/jpeg", signature: JpegSignature, width: 32,
                    height: 16);
                Assert.AreEqual(expected: host.name, actual: frame.FileName);
                Assert.AreSame(expected: cameraTarget, actual: camera.targetTexture,
                    message: "The camera's own target texture is restored.");
                Assert.AreSame(expected: active, actual: RenderTexture.active,
                    message: "The active render texture is restored.");
            }
            finally
            {
                RenderTexture.active = previous;
                UnityEngine.Object.DestroyImmediate(obj: host);
                cameraTarget.Release();
                active.Release();
                UnityEngine.Object.DestroyImmediate(obj: cameraTarget);
                UnityEngine.Object.DestroyImmediate(obj: active);
            }
        }

        [Test]
        public void ReadbackAboveFourMegapixels_IsNotKeptAlive()
        {
            RenderTexture small = new(width: 8, height: 8, depth: 0, format: RenderTextureFormat.ARGB32);
            RenderTexture huge = new(width: 2049, height: 2048, depth: 0, format: RenderTextureFormat.ARGB32);
            small.Create();
            huge.Create();
            try
            {
                small.ToAiAttachment(maxSide: 0);
                Assert.IsTrue(condition: AiAttachmentUnityExtensions.HasCachedReadback,
                    message: "A small readback is cached for reuse.");

                AssertImage(attachment: huge.ToAiAttachment(maxSide: 0), mediaType: "image/jpeg",
                    signature: JpegSignature, width: 2049, height: 2048);
                Assert.IsFalse(condition: AiAttachmentUnityExtensions.HasCachedReadback,
                    message: "A readback above 4 megapixels must be released right after the capture.");
            }
            finally
            {
                small.Release();
                huge.Release();
                UnityEngine.Object.DestroyImmediate(obj: small);
                UnityEngine.Object.DestroyImmediate(obj: huge);
            }
        }

        [Test]
        public void TextAsset_IsATextAttachmentNamedByTheCaller()
        {
            TextAsset asset = new(text: "return 42") { name = "enemy" };
            try
            {
                AiAttachment lua = asset.ToAiAttachment(fileName: "enemy.lua");
                AiAttachment plain = asset.ToAiAttachment();

                Assert.AreEqual(expected: AiAttachmentCategory.Text, actual: lua.Category);
                Assert.AreEqual(expected: "application/x-lua", actual: lua.ResolvedMediaType);
                Assert.AreEqual(expected: "text/plain", actual: plain.ResolvedMediaType,
                    message: "An extension-less asset name is plain text.");
                StringAssert.Contains(expected: "--- attached file: enemy.lua (application/x-lua) ---\nreturn 42",
                    actual: AiUserMessageBuilder.BuildUserMessage(prompt: "review", attachments: new[] { lua }).Text);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: asset);
            }
        }

        private static Texture2D Filled(int width, int height, TextureFormat format)
        {
            Texture2D texture = new(width: width, height: height, textureFormat: format, mipChain: false);
            Color32[] pixels = new Color32[width * height];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color32(r: (byte)(i * 7), g: (byte)(i * 13), b: 200, a: 255);

            texture.SetPixels32(colors: pixels);
            texture.Apply(updateMipmaps: false, makeNoLongerReadable: false);
            return texture;
        }

        private static void AssertImage(AiAttachment attachment, string mediaType, byte[] signature, int width,
            int height)
        {
            Assert.AreEqual(expected: mediaType, actual: attachment.ResolvedMediaType);
            Assert.AreEqual(expected: AiAttachmentCategory.Image, actual: attachment.Category);
            byte[] bytes = attachment.Data;
            Assert.GreaterOrEqual(arg1: bytes.Length, arg2: signature.Length);
            for (int i = 0; i < signature.Length; i++)
                Assert.AreEqual(expected: signature[i], actual: bytes[i],
                    message: $"Signature byte {i} of {mediaType}.");

            Texture2D decoded = new(width: 2, height: 2);
            try
            {
                Assert.IsTrue(condition: decoded.LoadImage(data: bytes), message: "The encoded bytes must decode.");
                Assert.AreEqual(expected: width, actual: decoded.width);
                Assert.AreEqual(expected: height, actual: decoded.height);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: decoded);
            }
        }
    }
}
