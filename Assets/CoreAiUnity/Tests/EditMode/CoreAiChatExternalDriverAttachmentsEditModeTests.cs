using System;
using CoreAI.Ai;
using CoreAI.Chat;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers the JSON contract of <see cref="CoreAiChatExternalDriver.SubmitPromptWithAttachments"/>, the
    /// opt-in WebGL harness entry that sends images and text files through the chat panel.
    /// </summary>
    public sealed class CoreAiChatExternalDriverAttachmentsEditModeTests
    {
        private static readonly string PngDataUrl =
            "data:image/png;base64," +
            Convert.ToBase64String(inArray: new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        [Test]
        public void TextImagesAndFiles_ParseInOrderWithGeneratedNames()
        {
            string json = "{\"text\":\"look\",\"images\":[\"" + PngDataUrl + "\",{\"name\":\"b.png\",\"dataUrl\":\"" +
                          PngDataUrl + "\"}],\"files\":[{\"name\":\"notes.txt\",\"text\":\"KIWI-42\"}]}";

            Assert.IsTrue(condition: CoreAiChatExternalDriver.TryParseAttachmentRequest(
                json: json, request: out CoreAiChatExternalDriver.ExternalAttachmentRequest request,
                error: out string error), message: error);

            Assert.AreEqual(expected: "look", actual: request.Text);
            Assert.AreEqual(expected: 2, actual: request.ImageCount);
            Assert.AreEqual(expected: 1, actual: request.FileCount);
            Assert.AreEqual(expected: 3, actual: request.Attachments.Count);
            Assert.AreEqual(expected: "image-1.png", actual: request.Attachments[index: 0].FileName);
            Assert.AreEqual(expected: AiAttachmentCategory.Image, actual: request.Attachments[index: 0].Category);
            Assert.AreEqual(expected: "b.png", actual: request.Attachments[index: 1].FileName);
            Assert.AreEqual(expected: AiAttachmentCategory.Text, actual: request.Attachments[index: 2].Category);
            Assert.AreEqual(expected: "notes.txt", actual: request.Attachments[index: 2].FileName);
        }

        [Test]
        public void ImageOnly_WithBlankText_IsAccepted()
        {
            string json = "{\"text\":\"  \",\"images\":[\"" + PngDataUrl + "\"]}";

            Assert.IsTrue(condition: CoreAiChatExternalDriver.TryParseAttachmentRequest(
                json: json, request: out CoreAiChatExternalDriver.ExternalAttachmentRequest request,
                error: out string error), message: error);

            Assert.AreEqual(expected: 1, actual: request.ImageCount);
            Assert.AreEqual(expected: 0, actual: request.FileCount);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "{\"text\":\"\"}")]
        [TestCase(arg: "not json")]
        [TestCase(arg: "{\"images\":[\"data:text/plain;base64,QQ==\"]}")]
        [TestCase(arg: "{\"images\":[\"https://example.com/a.png\"]}")]
        [TestCase(arg: "{\"images\":[42]}")]
        [TestCase(arg: "{\"files\":[{\"name\":\"a.txt\"}]}")]
        public void MalformedOrEmptyRequests_AreRejectedWithAReason(string json)
        {
            Assert.IsFalse(condition: CoreAiChatExternalDriver.TryParseAttachmentRequest(
                json: json, request: out CoreAiChatExternalDriver.ExternalAttachmentRequest request,
                error: out string error));
            Assert.IsNull(anObject: request);
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: error));
        }
    }
}
