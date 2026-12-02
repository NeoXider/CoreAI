#if COREAI_LLM
using System.Collections.Generic;
using CoreAI.Infrastructure.Llm;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Verifies that the OpenAI message-payload builder serializes image content as multimodal
    /// <c>image_url</c> parts (so vision-capable models receive the image) while keeping text-only
    /// messages as plain strings.
    /// </summary>
    public sealed class MeaiOpenAiVisionEditModeTests
    {
        [Test]
        public void BuildOpenAiMessageContent_TextOnly_ReturnsPlainString()
        {
            object content = MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "hello", contents: null);
            Assert.AreEqual(expected: "hello", actual: content);
        }

        [Test]
        public void BuildOpenAiMessageContent_NonImageContent_StaysPlainString()
        {
            List<AIContent> contents = new() { new DataContent(data: new byte[] { 1, 2, 3 }, mediaType: "text/plain") };
            object content = MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "hi", contents: contents);
            Assert.AreEqual(expected: "hi", actual: content);
        }

        [Test]
        public void BuildOpenAiMessageContent_TextPlusImage_ProducesMultimodalParts()
        {
            byte[] jpg = { 0xFF, 0xD8, 0xFF, 0xD9 };
            List<AIContent> contents = new() { new DataContent(data: jpg, mediaType: "image/jpeg") };

            object content = MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "look at this", contents: contents);

            List<object> parts = content as List<object>;
            Assert.IsNotNull(anObject: parts,
                message: "Image content must produce a multimodal parts array, not a string.");
            Assert.AreEqual(expected: 2, actual: parts.Count);

            Dictionary<string, object> textPart = (Dictionary<string, object>)parts[index: 0];
            Assert.AreEqual(expected: "text", actual: textPart[key: "type"]);
            Assert.AreEqual(expected: "look at this", actual: textPart[key: "text"]);

            Dictionary<string, object> imagePart = (Dictionary<string, object>)parts[index: 1];
            Assert.AreEqual(expected: "image_url", actual: imagePart[key: "type"]);
            Dictionary<string, object> imageUrl = (Dictionary<string, object>)imagePart[key: "image_url"];
            StringAssert.StartsWith(expected: "data:image/jpeg;base64,", actual: (string)imageUrl[key: "url"]);
        }

        [Test]
        public void BuildOpenAiMessageContent_ImageOnly_OmitsEmptyTextPart()
        {
            List<AIContent> contents = new()
                { new DataContent(data: new byte[] { 0x89, 0x50 }, mediaType: "image/png") };

            object content = MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "", contents: contents);

            List<object> parts = content as List<object>;
            Assert.IsNotNull(anObject: parts);
            Assert.AreEqual(expected: 1, actual: parts.Count, message: "Empty text must not add a text part.");
            Dictionary<string, object> imagePart = (Dictionary<string, object>)parts[index: 0];
            Assert.AreEqual(expected: "image_url", actual: imagePart[key: "type"]);
            Dictionary<string, object> imageUrl = (Dictionary<string, object>)imagePart[key: "image_url"];
            StringAssert.StartsWith(expected: "data:image/png;base64,", actual: (string)imageUrl[key: "url"]);
        }
    }

    /// <summary>
    /// Covers the vision capability gate (<see cref="VisionCapability"/>) and the autonomous tool-result
    /// image lift (<see cref="CoreAI.Infrastructure.World.CameraLlmTool.TryExtractImageContentFromResult"/> /
    /// <see cref="CoreAI.Infrastructure.World.CameraLlmTool.TryParseImageDataUri"/>).
    /// </summary>
    public sealed class VisionCapabilityGateEditModeTests
    {
        [TestCase(arg1: "gpt-4o", arg2: true)]
        [TestCase(arg1: "gpt-4o-mini", arg2: true)]
        [TestCase(arg1: "qwen2-vl-7b", arg2: true)]
        [TestCase(arg1: "gemini-1.5-pro", arg2: true)]
        [TestCase(arg1: "claude-sonnet-4", arg2: true)]
        [TestCase(arg1: "llava-1.6", arg2: true)]
        [TestCase(arg1: "gpt-3.5-turbo", arg2: false)]
        [TestCase(arg1: "qwen3-4b", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        [TestCase(arg1: null, arg2: false)]
        public void ModelLooksVisionCapable_MatchesKnownVisionModels(string model, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: VisionCapability.ModelLooksVisionCapable(modelName: model));
        }

        [Test]
        public void IsEnabled_OnForcesVision_EvenForTextOnlyModel()
        {
            Assert.IsTrue(
                condition: VisionCapability.IsEnabled(mode: VisionSupportMode.On, modelName: "gpt-3.5-turbo"));
        }

        [Test]
        public void IsEnabled_OffDisablesVision_EvenForVisionModel()
        {
            Assert.IsFalse(condition: VisionCapability.IsEnabled(mode: VisionSupportMode.Off, modelName: "gpt-4o"));
        }

        [Test]
        public void IsEnabled_AutoWithoutRouteEvidenceIsTextOnly()
        {
            foreach (string model in new[] { "gpt-4o", "gpt-3.5-turbo", "qwen3.5-4b-mtp", "" })
                Assert.IsFalse(condition: VisionCapability.IsEnabled(mode: VisionSupportMode.Auto, modelName: model));
        }

        [Test]
        public void TryParseImageDataUri_ValidPngDataUri_ParsesBytesAndMediaType()
        {
            string b64 = System.Convert.ToBase64String(inArray: new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            bool ok = Infrastructure.World.CameraLlmTool.TryParseImageDataUri(
                dataUri: "data:image/png;base64," + b64, imageContent: out DataContent image);

            Assert.IsTrue(condition: ok);
            Assert.IsNotNull(anObject: image);
            Assert.AreEqual(expected: "image/png", actual: image.MediaType);
        }

        [TestCase(arg: "data:text/plain;base64,aGk=")] // not an image
        [TestCase(arg: "data:image/png;base64,!!notbase64!!")]
        [TestCase(arg: "data:image/png,nodelimiters")] // no ';'
        [TestCase(arg: "plainstring")]
        [TestCase(arg: "")]
        public void TryParseImageDataUri_InvalidInputs_ReturnFalse(string dataUri)
        {
            Assert.IsFalse(condition: Infrastructure.World.CameraLlmTool.TryParseImageDataUri(dataUri: dataUri,
                imageContent: out DataContent image));
            Assert.IsNull(anObject: image);
        }

        [Test]
        public void TryExtractImageContentFromResult_SuccessWithDataUri_ReturnsImage()
        {
            string b64 = System.Convert.ToBase64String(inArray: new byte[] { 1, 2, 3 });
            string json = "{\"success\":true,\"dataUri\":\"data:image/jpeg;base64," + b64 + "\"}";

            bool ok = Infrastructure.World.CameraLlmTool.TryExtractImageContentFromResult(
                toolResultJson: json, imageContent: out DataContent image);

            Assert.IsTrue(condition: ok);
            Assert.AreEqual(expected: "image/jpeg", actual: image.MediaType);
        }

        [TestCase(arg: "{\"success\":false,\"dataUri\":\"data:image/jpeg;base64,AQID\"}")] // failed capture
        [TestCase(arg: "{\"success\":true}")] // missing dataUri
        [TestCase(arg: "not json at all")]
        [TestCase(arg: "")]
        public void TryExtractImageContentFromResult_NonImageOrFailed_ReturnsFalse(string json)
        {
            Assert.IsFalse(condition: Infrastructure.World.CameraLlmTool.TryExtractImageContentFromResult(
                toolResultJson: json, imageContent: out DataContent image));
            Assert.IsNull(anObject: image);
        }
    }
}
#endif
