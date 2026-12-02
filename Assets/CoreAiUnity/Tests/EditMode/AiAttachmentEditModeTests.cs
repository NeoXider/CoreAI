#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using Microsoft.Extensions.AI;
using NUnit.Framework;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Verifies the universal attachment API (<see cref="AiAttachment"/> / <see cref="AiUserMessageBuilder"/>):
    /// image routing to multimodal parts, text-like files inlined into the prompt, unsupported binary rejected
    /// loudly, media-type inference, size caps, and the byte-identical no-attachment regression. Image parts
    /// are asserted end-to-end through <see cref="MeaiOpenAiChatClient.BuildOpenAiMessageContent"/>, the same
    /// wire builder used by both the streaming and non-streaming provider paths.
    /// </summary>
    public sealed class AiAttachmentEditModeTests
    {
        private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private static object WireContentFor(ChatMessage message)
        {
            return MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: message.Text, contents: message.Contents);
        }

        // (a) One PNG attachment produces a multimodal parts array with the correct data: URL.
        [Test]
        public void SinglePngAttachment_ProducesMultimodalImagePart()
        {
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(
                prompt: "describe this",
                attachments: new List<AiAttachment>
                    { AiAttachment.Image(data: Png, mediaType: "image/png", fileName: "hero.png") });

            object content = WireContentFor(message: msg);

            List<object> parts = content as List<object>;
            Assert.IsNotNull(anObject: parts,
                message: "Image attachment must produce a multimodal parts array, not a string.");
            Assert.AreEqual(expected: 2, actual: parts.Count);

            Dictionary<string, object> textPart = (Dictionary<string, object>)parts[index: 0];
            Assert.AreEqual(expected: "text", actual: textPart[key: "type"]);
            Assert.AreEqual(expected: "describe this", actual: textPart[key: "text"]);

            Dictionary<string, object> imagePart = (Dictionary<string, object>)parts[index: 1];
            Assert.AreEqual(expected: "image_url", actual: imagePart[key: "type"]);
            Dictionary<string, object> imageUrl = (Dictionary<string, object>)imagePart[key: "image_url"];
            StringAssert.StartsWith(expected: "data:image/png;base64,", actual: (string)imageUrl[key: "url"]);
            StringAssert.Contains(expected: Convert.ToBase64String(inArray: Png), actual: (string)imageUrl[key: "url"]);
        }

        // (a') Media type inferred from the file extension when MediaType is not provided.
        [Test]
        public void ImageMediaType_InferredFromExtension()
        {
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(
                prompt: "",
                attachments: new List<AiAttachment> { AiAttachment.FromFile(fileName: "shot.jpeg", data: Png) });

            List<object> parts = (List<object>)WireContentFor(message: msg);
            Assert.AreEqual(expected: 1, actual: parts.Count, message: "Empty prompt must not emit a text part.");
            Dictionary<string, object> imagePart = (Dictionary<string, object>)parts[index: 0];
            Dictionary<string, object> imageUrl = (Dictionary<string, object>)imagePart[key: "image_url"];
            StringAssert.StartsWith(expected: "data:image/jpeg;base64,", actual: (string)imageUrl[key: "url"]);
        }

        // (b) Unsupported media type throws with the supported list.
        [Test]
        public void UnsupportedBinary_ThrowsWithSupportedCategories()
        {
            AiAttachment audio = AiAttachment.FromFile(fileName: "clip.wav", data: new byte[] { 1, 2, 3 },
                mediaType: "audio/wav");

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "hi", attachments: new List<AiAttachment> { audio }));

            StringAssert.Contains(expected: "audio/wav", actual: ex.Message);
            StringAssert.Contains(expected: "image/png", actual: ex.Message);
            StringAssert.Contains(expected: "text/*", actual: ex.Message);
        }

        // (b') Unknown extension with no explicit media type is a loud error, never a silent drop.
        [Test]
        public void UnknownExtension_NoMediaType_ThrowsLoudly()
        {
            AiAttachment unknown = AiAttachment.FromFile(fileName: "mystery.fbx", data: new byte[] { 1, 2, 3 });

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "hi", attachments: new List<AiAttachment> { unknown }));

            StringAssert.Contains(expected: "mystery.fbx", actual: ex.Message);
        }

        // (c) Null/empty attachments keep the plain-string content path byte-identical (regression).
        [Test]
        public void NoAttachments_KeepsPlainStringContent()
        {
            ChatMessage nullCase = AiUserMessageBuilder.BuildUserMessage(prompt: "just text", attachments: null);
            ChatMessage emptyCase =
                AiUserMessageBuilder.BuildUserMessage(prompt: "just text", attachments: new List<AiAttachment>());

            Assert.AreEqual(expected: "just text", actual: WireContentFor(message: nullCase));
            Assert.AreEqual(expected: "just text", actual: WireContentFor(message: emptyCase));
            // Same wire content as constructing a plain MEAI text message directly.
            Assert.AreEqual(
                expected: MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "just text",
                    contents: new ChatMessage(role: ChatRole.User, content: "just text").Contents),
                actual: WireContentFor(message: nullCase));
        }

        // (d) A Lua file is inlined with delimiters and its filename; content stays a plain string (any model).
        [Test]
        public void LuaFile_InlinedWithDelimitersAndFilename()
        {
            byte[] lua = Encoding.UTF8.GetBytes(s: "function main() return 42 end");
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(
                prompt: "fix this",
                attachments: new List<AiAttachment> { AiAttachment.FromFile(fileName: "level.lua", data: lua) });

            object content = WireContentFor(message: msg);
            Assert.IsInstanceOf<string>(actual: content,
                message: "Text-only attachment must stay a plain string, not multimodal parts.");
            string text = (string)content;
            StringAssert.Contains(expected: "fix this", actual: text);
            StringAssert.Contains(expected: "--- attached file: level.lua (application/x-lua) ---", actual: text);
            StringAssert.Contains(expected: "function main() return 42 end", actual: text);
            StringAssert.Contains(expected: "--- end of level.lua ---", actual: text);
        }

        // (d') Markdown file inlined, and a UTF-8 BOM is stripped from the decoded content.
        [Test]
        public void MarkdownFile_Inlined_BomStripped()
        {
            byte[] withBom = new byte[] { 0xEF, 0xBB, 0xBF };
            byte[] body = Encoding.UTF8.GetBytes(s: "# Title");
            byte[] md = new byte[withBom.Length + body.Length];
            Buffer.BlockCopy(src: withBom, srcOffset: 0, dst: md, dstOffset: 0, count: withBom.Length);
            Buffer.BlockCopy(src: body, srcOffset: 0, dst: md, dstOffset: withBom.Length, count: body.Length);

            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(
                prompt: "",
                attachments: new List<AiAttachment> { AiAttachment.FromFile(fileName: "notes.md", data: md) });

            string text = (string)WireContentFor(message: msg);
            StringAssert.Contains(expected: "(text/markdown)", actual: text);
            StringAssert.Contains(expected: "# Title", actual: text);
            Assert.IsFalse(condition: text.Contains(value: "﻿"),
                message: "UTF-8 BOM must be stripped from inlined text.");
        }

        // (e) Mixed prompt + PNG + Lua: multimodal parts where the text part contains the inlined file.
        [Test]
        public void MixedPromptImageAndText_TextPartCarriesInlinedFile()
        {
            byte[] lua = Encoding.UTF8.GetBytes(s: "print('hi')");
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(
                prompt: "use these",
                attachments: new List<AiAttachment>
                {
                    AiAttachment.Image(data: Png, mediaType: "image/png", fileName: "sprite.png"),
                    AiAttachment.FromFile(fileName: "mod.lua", data: lua)
                });

            List<object> parts = (List<object>)WireContentFor(message: msg);
            Assert.AreEqual(expected: 2, actual: parts.Count,
                message: "One text part (prompt + inlined lua) and one image part.");

            Dictionary<string, object> textPart = (Dictionary<string, object>)parts[index: 0];
            Assert.AreEqual(expected: "text", actual: textPart[key: "type"]);
            string text = (string)textPart[key: "text"];
            StringAssert.Contains(expected: "use these", actual: text);
            StringAssert.Contains(expected: "--- attached file: mod.lua (application/x-lua) ---", actual: text);
            StringAssert.Contains(expected: "print('hi')", actual: text);

            Dictionary<string, object> imagePart = (Dictionary<string, object>)parts[index: 1];
            Assert.AreEqual(expected: "image_url", actual: imagePart[key: "type"]);
        }

        // (f) Extension inference and classification for representative types.
        [TestCase(arg1: "a.png", arg2: "image/png", arg3: AiAttachmentCategory.Image)]
        [TestCase(arg1: "a.jpg", arg2: "image/jpeg", arg3: AiAttachmentCategory.Image)]
        [TestCase(arg1: "a.webp", arg2: "image/webp", arg3: AiAttachmentCategory.Image)]
        [TestCase(arg1: "a.gif", arg2: "image/gif", arg3: AiAttachmentCategory.Image)]
        [TestCase(arg1: "a.lua", arg2: "application/x-lua", arg3: AiAttachmentCategory.Text)]
        [TestCase(arg1: "a.json", arg2: "application/json", arg3: AiAttachmentCategory.Text)]
        [TestCase(arg1: "a.md", arg2: "text/markdown", arg3: AiAttachmentCategory.Text)]
        [TestCase(arg1: "a.txt", arg2: "text/plain", arg3: AiAttachmentCategory.Text)]
        [TestCase(arg1: "a.cs", arg2: "text/x-csharp", arg3: AiAttachmentCategory.Text)]
        [TestCase(arg1: "a.wav", arg2: "", arg3: AiAttachmentCategory.Unsupported)]
        public void ExtensionInference_ResolvesMediaTypeAndCategory(
            string fileName, string expectedMediaType, AiAttachmentCategory expectedCategory)
        {
            AiAttachment attachment = AiAttachment.FromFile(fileName: fileName, data: new byte[] { 1 });
            Assert.AreEqual(expected: expectedMediaType, actual: attachment.ResolvedMediaType);
            Assert.AreEqual(expected: expectedCategory, actual: attachment.Category);
        }

        // (g) Per-file size cap throws loudly.
        [Test]
        public void OversizedTextAttachment_ThrowsWithSizeLimit()
        {
            byte[] big = new byte[AiAttachment.MaxInlineTextBytes + 1];
            AiAttachment attachment = AiAttachment.FromFile(fileName: "huge.txt", data: big);

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "hi",
                    attachments: new List<AiAttachment> { attachment }));

            StringAssert.Contains(expected: "per-file inline limit", actual: ex.Message);
        }

        // (g') Total inline size cap across multiple text files throws loudly.
        [Test]
        public void TotalInlineSizeCap_ThrowsWhenExceeded()
        {
            int half = AiAttachment.MaxInlineTextBytes; // 256 KB each; 5 files = 1.25 MB > 1 MB total.
            List<AiAttachment> many = new();
            for (int i = 0; i < 5; i++)
                many.Add(item: AiAttachment.FromFile(fileName: $"part{i}.txt", data: new byte[half]));

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "hi", attachments: many));

            StringAssert.Contains(expected: "total limit", actual: ex.Message);
        }

        // (h) History placeholder is compact and byte-free (never raw bytes).
        [Test]
        public void DescribeForHistory_IsCompactPlaceholder()
        {
            string desc = AiAttachment.Image(data: new byte[12 * 1024], mediaType: "image/png", fileName: "hero.png")
                .DescribeForHistory();
            Assert.AreEqual(expected: "[attachment: hero.png image/png 12 KB]", actual: desc);

            string luaDesc = AiAttachment.FromFile(fileName: "mod.lua", data: Encoding.UTF8.GetBytes(s: "x"))
                .DescribeForHistory();
            StringAssert.StartsWith(expected: "[attachment: mod.lua application/x-lua", actual: luaDesc);
        }

        // ===== Convenience factories (engine-free) =====

        [Test]
        public void EmptyPrompt_ImageOnly_CarriesOnlyTheImagePart()
        {
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(prompt: "",
                attachments: new[] { AiAttachment.Image(data: Png, mediaType: "image/png") });

            Assert.AreEqual(expected: 1, actual: msg.Contents.Count,
                message: "An image-only turn must not carry an empty text part.");
            Assert.IsInstanceOf<DataContent>(actual: msg.Contents[index: 0]);
        }

        [Test]
        public void ImageFromMemorySlice_IsWrappedWithoutACopy()
        {
            byte[] buffer = new byte[64];
            Png.CopyTo(array: buffer, index: 16);
            AiAttachment image =
                AiAttachment.Image(data: new ReadOnlyMemory<byte>(array: buffer, start: 16, length: Png.Length),
                    mediaType: "image/png");

            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(prompt: "look", attachments: new[] { image });

            DataContent data = (DataContent)msg.Contents[index: 1];
            Assert.IsTrue(condition: System.Runtime.InteropServices.MemoryMarshal.TryGetArray(memory: data.Data,
                segment: out ArraySegment<byte> segment));
            Assert.AreSame(expected: buffer, actual: segment.Array,
                message: "The provider part must reference the caller's buffer.");
            Assert.AreEqual(expected: 16, actual: segment.Offset);
            Assert.AreEqual(expected: Png.Length, actual: segment.Count);
        }

        [Test]
        public void ImageFromArray_KeepsTheCallersArray()
        {
            AiAttachment image = AiAttachment.Image(data: Png, mediaType: "image/png");

            Assert.AreSame(expected: Png, actual: image.Data);
            DataContent data = (DataContent)AiUserMessageBuilder
                .BuildUserMessage(prompt: "x", attachments: new[] { image }).Contents[index: 1];
            Assert.IsTrue(condition: System.Runtime.InteropServices.MemoryMarshal.TryGetArray(memory: data.Data,
                segment: out ArraySegment<byte> segment));
            Assert.AreSame(expected: Png, actual: segment.Array);
        }

        [Test]
        public void FromText_InlinesTheStringAsIs_AndMatchesTheByteForm()
        {
            const string lua = "﻿local hp = 10\nreturn hp";
            ChatMessage fromText = AiUserMessageBuilder.BuildUserMessage(prompt: "review",
                attachments: new[] { AiAttachment.FromText(fileName: "enemy.lua", text: lua) });
            ChatMessage fromBytes = AiUserMessageBuilder.BuildUserMessage(prompt: "review",
                attachments: new[]
                    { AiAttachment.FromFile(fileName: "enemy.lua", data: Encoding.UTF8.GetBytes(s: lua)) });

            Assert.AreEqual(expected: fromBytes.Text, actual: fromText.Text,
                message: "A string and its UTF-8 bytes must compose identically.");
            StringAssert.Contains(expected: "--- attached file: enemy.lua (application/x-lua) ---\nlocal hp = 10",
                actual: fromText.Text);
            Assert.AreEqual(expected: -1, actual: fromText.Text.IndexOf(value: '﻿'),
                message: "The BOM must be stripped (ordinal check).");
        }

        [Test]
        public void FromText_DefaultsToPlainText_AndRejectsANonTextMediaType()
        {
            Assert.AreEqual(expected: "text/plain",
                actual: AiAttachment.FromText(fileName: "notes", text: "hi").ResolvedMediaType);
            Assert.AreEqual(expected: "text/plain",
                actual: AiAttachment.FromText(fileName: "hero.png", text: "hi").ResolvedMediaType,
                message: "A string is never routed as an image, whatever its name says.");
            Assert.Throws<ArgumentException>(() =>
                AiAttachment.FromText(fileName: "a", text: "hi", mediaType: "image/png"));
        }

        [TestCase(arg: 0)]
        [TestCase(arg: 1)]
        [TestCase(arg: 2)]
        [TestCase(arg: 3)]
        [TestCase(arg: 1000)]
        public void FromBase64_AndFromDataUrl_DecodeExactly(int length)
        {
            byte[] bytes = new byte[length + 1];
            new Random(Seed: length).NextBytes(buffer: bytes);
            string base64 = Convert.ToBase64String(inArray: bytes);

            AiAttachment fromBase64 = AiAttachment.FromBase64(base64: base64, mediaType: "image/png");
            AiAttachment fromDataUrl =
                AiAttachment.FromDataUrl(dataUrl: "data:image/PNG;base64," + base64, fileName: "a.png");

            CollectionAssert.AreEqual(expected: bytes, actual: fromBase64.Memory.ToArray());
            CollectionAssert.AreEqual(expected: bytes, actual: fromDataUrl.Data);
            Assert.AreEqual(expected: bytes.Length, actual: fromDataUrl.Data.Length,
                message: "Whitespace-free base64 decodes into an exact array.");
            Assert.AreEqual(expected: "image/png", actual: fromDataUrl.ResolvedMediaType);
            Assert.AreEqual(expected: "a.png", actual: fromDataUrl.FileName);
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "image/png;base64,AAAA")]
        [TestCase(arg: "data:image/png,AAAA")]
        [TestCase(arg: "data:image/png;base64,@@@@")]
        [TestCase(arg: "data:image/png;base64,")]
        public void TryFromDataUrl_RejectsMalformedInput(string dataUrl)
        {
            Assert.IsFalse(
                condition: AiAttachment.TryFromDataUrl(dataUrl: dataUrl, attachment: out AiAttachment attachment));
            Assert.IsNull(anObject: attachment);
            Assert.Throws<FormatException>(() => AiAttachment.FromDataUrl(dataUrl: dataUrl));
        }

        [Test]
        public void FromDataUrl_TextTypeIsInlined()
        {
            AiAttachment json = AiAttachment.FromDataUrl(
                dataUrl: "data:application/json;base64," +
                         Convert.ToBase64String(inArray: Encoding.UTF8.GetBytes(s: "{\"a\":1}")),
                fileName: "cfg.json");

            Assert.AreEqual(expected: AiAttachmentCategory.Text, actual: json.Category);
            StringAssert.Contains(expected: "{\"a\":1}",
                actual: AiUserMessageBuilder.BuildUserMessage(prompt: "", attachments: new[] { json }).Text);
        }

        [Test]
        public void FromStream_MemoryStreamIsReferenced_OtherStreamsAreReadExactly()
        {
            MemoryStream memory = new();
            memory.Write(buffer: new byte[] { 1, 2, 3 }, offset: 0, count: 3);
            memory.Write(buffer: Png, offset: 0, count: Png.Length);
            memory.Position = 3;

            AiAttachment fromMemory = AiAttachment.FromStream(stream: memory, mediaType: "image/png");
            Assert.IsTrue(condition: System.Runtime.InteropServices.MemoryMarshal.TryGetArray(memory: fromMemory.Memory,
                segment: out ArraySegment<byte> segment));
            Assert.AreSame(expected: memory.GetBuffer(), actual: segment.Array,
                message: "A MemoryStream buffer is not copied.");
            CollectionAssert.AreEqual(expected: Png, actual: fromMemory.Memory.ToArray());

            using BufferedStream buffered = new(stream: new MemoryStream(buffer: Png));
            AiAttachment fromBuffered = AiAttachment.FromStream(stream: buffered, mediaType: "image/png");
            CollectionAssert.AreEqual(expected: Png, actual: fromBuffered.Data);
        }

        [Test]
        public async Task FromFile_ReadsThePathAndInfersTheType()
        {
            string path = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai_attachment_" + Guid.NewGuid().ToString(format: "N") + ".png");
            File.WriteAllBytes(path: path, bytes: Png);
            try
            {
                AiAttachment sync = AiAttachment.FromFile(path: path);
                AiAttachment async = await AiAttachment.FromFileAsync(path: path);

                Assert.AreEqual(expected: Path.GetFileName(path: path), actual: sync.FileName);
                Assert.AreEqual(expected: AiAttachmentCategory.Image, actual: sync.Category);
                CollectionAssert.AreEqual(expected: Png, actual: sync.Data);
                CollectionAssert.AreEqual(expected: Png, actual: async.Data);
            }
            finally
            {
                File.Delete(path: path);
            }
        }

        [TestCase(arg: 0)]
        [TestCase(arg: 1)]
        [TestCase(arg: 2)]
        [TestCase(arg: 3)]
        [TestCase(arg: 4097)]
        public void WireDataUrl_EqualsTheClassicConcatenation(int length)
        {
            byte[] bytes = new byte[length];
            new Random(Seed: length + 7).NextBytes(buffer: bytes);

            Assert.AreEqual(expected: "data:image/webp;base64," + Convert.ToBase64String(inArray: bytes),
                actual: MeaiOpenAiChatClient.BuildBase64DataUrl(mediaType: "image/webp", data: bytes));
        }

        // ===== Core orchestration one-liners =====

        [Test]
        public async Task OrchestratorExtensions_BuildOneRequestPerShape()
        {
            CapturingOrchestrator orchestrator = new();
            AiAttachment image = AiAttachment.Image(data: Png, mediaType: "image/png");
            AiAttachment[] several = { image, AiAttachment.FromText(fileName: "a.lua", text: "return 1") };

            await orchestrator.RunTaskAsync(prompt: "plain");
            await orchestrator.RunTaskAsync(prompt: "one", attachment: image, roleId: "Creator");
            await orchestrator.RunTaskAsync(prompt: "many", attachments: several);
            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(prompt: "stream", attachment: image))
            {
            }

            Assert.AreEqual(expected: 4, actual: orchestrator.Requests.Count);
            Assert.AreEqual(expected: "plain", actual: orchestrator.Requests[index: 0].Hint);
            Assert.IsNull(anObject: orchestrator.Requests[index: 0].Attachments);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: orchestrator.Requests[index: 0].RoleId);
            Assert.AreEqual(expected: "Creator", actual: orchestrator.Requests[index: 1].RoleId);
            Assert.AreSame(expected: image, actual: orchestrator.Requests[index: 1].Attachments.Single());
            Assert.AreSame(expected: several, actual: orchestrator.Requests[index: 2].Attachments,
                message: "A caller's list is passed through as-is.");
            Assert.AreSame(expected: image, actual: orchestrator.Requests[index: 3].Attachments.Single());
        }

        // ===== Allocation contract =====

        [Test]
        public void Allocation_PromptOnly_IsExactlyTheLegacyMessage()
        {
            RequireAllocationCounter();
            const string prompt = "Describe the scene.";
            long legacy = AllocatedPerCall(() => new ChatMessage(role: ChatRole.User, content: prompt));
            long built =
                AllocatedPerCall(() => AiUserMessageBuilder.BuildUserMessage(prompt: prompt, attachments: null));
            long builtEmpty = AllocatedPerCall(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: prompt, attachments: Array.Empty<AiAttachment>()));

            Assert.AreEqual(expected: legacy, actual: built);
            Assert.AreEqual(expected: legacy, actual: builtEmpty);
        }

        [Test]
        public void Allocation_SeveralImages_NeverCopyTheImageBytes()
        {
            RequireAllocationCounter();
            byte[] image = new byte[1024 * 1024];
            AiAttachment[] images =
            {
                AiAttachment.Image(data: image, mediaType: "image/jpeg"),
                AiAttachment.Image(data: image, mediaType: "image/png"),
                AiAttachment.Image(data: image, mediaType: "image/webp"),
                AiAttachment.Image(data: image, mediaType: "image/gif")
            };

            long perCall = AllocatedPerCall(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "compare", attachments: images));

            TestContext.WriteLine(value: $"prompt + 4 x 1 MB images: {perCall} B per call");
            Assert.Less(arg1: perCall, arg2: 4096, message: "Four 1 MB images must be wrapped, not copied.");
        }

        [Test]
        public void Allocation_TextFiles_AreWrittenOnceIntoTheFinalString()
        {
            RequireAllocationCounter();
            AiAttachment[] files =
            {
                AiAttachment.FromFile(fileName: "a.lua",
                    data: Encoding.UTF8.GetBytes(s: new string(c: 'x', count: 32 * 1024))),
                AiAttachment.FromText(fileName: "b.md", text: new string(c: 'y', count: 32 * 1024))
            };
            int finalLength = AiUserMessageBuilder.BuildUserMessage(prompt: "review", attachments: files).Text.Length;

            long perCall = AllocatedPerCall(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "review", attachments: files));

            TestContext.WriteLine(
                value: $"prompt + 2 x 32 KB text: {perCall} B per call, final text {finalLength} chars");
            Assert.Less(arg1: perCall, arg2: finalLength * 2L + 2048,
                message: "One string of the final length, nothing more.");
        }

        [Test]
        public void Allocation_WireImagePart_IsOneDataUrlString()
        {
            RequireAllocationCounter();
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(prompt: "look",
                attachments: new[] { AiAttachment.Image(data: new byte[256 * 1024], mediaType: "image/jpeg") });
            int dataUrlChars = "data:image/jpeg;base64,".Length + 256 * 1024 / 3 * 4 + 4;

            long perCall =
                AllocatedPerCall(() =>
                    MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: msg.Text, contents: msg.Contents));

            TestContext.WriteLine(value: $"wire content for a 256 KB image: {perCall} B per call");
            Assert.Less(arg1: perCall, arg2: dataUrlChars * 2L + 4096,
                message: "No byte copy and no second base64 copy per request.");
        }

        // ===== Text decoding (BOM, charset, fail loud) =====

        [TestCase(arg: "utf-16le")]
        [TestCase(arg: "utf-16be")]
        [TestCase(arg: "utf-32le")]
        [TestCase(arg: "utf-32be")]
        [TestCase(arg: "utf-8")]
        public void TextWithByteOrderMark_IsDecodedByTheMark(string encodingName)
        {
            Encoding encoding = EncodingFor(name: encodingName);
            const string lua = "local name = \"Château\" -- héros";
            byte[] preamble = encoding.GetPreamble();
            byte[] body = encoding.GetBytes(s: lua);
            byte[] file = new byte[preamble.Length + body.Length];
            Buffer.BlockCopy(src: preamble, srcOffset: 0, dst: file, dstOffset: 0, count: preamble.Length);
            Buffer.BlockCopy(src: body, srcOffset: 0, dst: file, dstOffset: preamble.Length, count: body.Length);

            string text = AiUserMessageBuilder.BuildUserMessage(prompt: "",
                    attachments: new[] { AiAttachment.FromFile(fileName: "hero.lua", data: file) })
                .Text;

            StringAssert.Contains(expected: "\n" + lua + "\n", actual: text);
            Assert.AreEqual(expected: -1, actual: text.IndexOf(value: '﻿'),
                message: "The byte-order mark must not reach the prompt.");
            Assert.AreEqual(expected: -1, actual: text.IndexOf(value: '\0'));
        }

        [TestCase(arg1: "text/plain; charset=utf-16", arg2: "utf-16le")]
        [TestCase(arg1: "text/plain;charset=\"UTF-16BE\"", arg2: "utf-16be")]
        [TestCase(arg1: "text/plain; charset=utf-16", arg2: "utf-16be")]
        [TestCase(arg1: "application/json; charset=utf-32", arg2: "utf-32le")]
        [TestCase(arg1: "text/plain; charset=iso-8859-1", arg2: "iso-8859-1")]
        public void TextWithoutByteOrderMark_IsDecodedByTheDeclaredCharset(string mediaType, string encodingName)
        {
            const string json = "{\"name\":\"Château\",\"hp\":10}";
            byte[] file = EncodingFor(name: encodingName).GetBytes(s: json);

            AiAttachment attachment = AiAttachment.FromFile(fileName: "config", data: file, mediaType: mediaType);
            string text = AiUserMessageBuilder.BuildUserMessage(prompt: "", attachments: new[] { attachment }).Text;

            Assert.AreEqual(expected: AiAttachmentCategory.Text, actual: attachment.Category);
            Assert.AreEqual(expected: mediaType, actual: attachment.MediaType,
                message: "The charset parameter stays on MediaType.");
            StringAssert.Contains(expected: "\n" + json + "\n", actual: text);
        }

        [Test]
        public void MediaTypeParameters_AreDroppedForRouting_AndJsonWithCharsetIsText()
        {
            Assert.AreEqual(expected: "application/json",
                actual: AiAttachment.NormalizeMediaType(mediaType: "Application/JSON; charset=utf-8"));
            Assert.AreEqual(expected: "text/plain",
                actual: AiAttachment.NormalizeMediaType(mediaType: "text/plain;charset=utf-16"));
            Assert.AreEqual(expected: "image/jpeg",
                actual: AiAttachment.NormalizeMediaType(mediaType: "image/jpg; quality=90"));
            Assert.AreEqual(expected: AiAttachmentCategory.Text,
                actual: AiAttachment.Classify(mediaType: "application/json; charset=utf-8"));
            Assert.AreEqual(expected: AiAttachmentCategory.Image,
                actual: AiAttachment.Classify(mediaType: "image/png;name=a.png"));
            const string canonical = "text/plain";
            Assert.AreSame(expected: canonical, actual: AiAttachment.NormalizeMediaType(mediaType: canonical));

            AiAttachment json = AiAttachment.FromFile(fileName: "cfg", data: Encoding.UTF8.GetBytes(s: "{\"a\":1}"),
                mediaType: "application/json; charset=utf-8");
            StringAssert.Contains(expected: "(application/json) ---\n{\"a\":1}",
                actual: AiUserMessageBuilder.BuildUserMessage(prompt: "", attachments: new[] { json }).Text);
        }

        [Test]
        public void Utf16WithoutMarkOrCharset_FailsLoudNamingTheFile()
        {
            byte[] file = Encoding.Unicode.GetBytes(s: "print('hi')");

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "",
                    attachments: new[] { AiAttachment.FromFile(fileName: "mod.lua", data: file) }));

            StringAssert.Contains(expected: "mod.lua", actual: ex.Message);
            StringAssert.Contains(expected: "NUL", actual: ex.Message);
        }

        [Test]
        public void BinaryPayloadNamedLikeText_FailsLoudNamingTheFile()
        {
            byte[] binary = new byte[4096];
            new Random(Seed: 5).NextBytes(buffer: binary);
            for (int i = 0; i < binary.Length; i++) binary[i] = (byte)(binary[i] | 0x80);

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "",
                    attachments: new[] { AiAttachment.FromFile(fileName: "crash.log", data: binary) }));

            StringAssert.Contains(expected: "crash.log", actual: ex.Message);
            StringAssert.Contains(expected: "cannot be decoded", actual: ex.Message);
        }

        [Test]
        public void OneStrayInvalidByte_InALargeTextFile_StillPasses()
        {
            byte[] file = Encoding.UTF8.GetBytes(s: new string(c: 'a', count: 1000));
            file[500] = 0xFF;

            string text = AiUserMessageBuilder.BuildUserMessage(prompt: "",
                attachments: new[] { AiAttachment.FromFile(fileName: "notes.txt", data: file) }).Text;

            StringAssert.Contains(expected: "�", actual: text);
        }

        [Test]
        public void UnknownCharset_FailsLoudNamingTheFileAndCharset()
        {
            AiAttachment attachment = AiAttachment.FromFile(fileName: "a.txt", data: Encoding.UTF8.GetBytes(s: "hi"),
                mediaType: "text/plain; charset=x-no-such-charset");

            ArgumentException ex = Assert.Throws<ArgumentException>(() =>
                AiUserMessageBuilder.BuildUserMessage(prompt: "", attachments: new[] { attachment }));

            StringAssert.Contains(expected: "a.txt", actual: ex.Message);
            StringAssert.Contains(expected: "x-no-such-charset", actual: ex.Message);
        }

        // ===== Data URLs, streams, image factories =====

        [Test]
        public void DataUrlWithParameters_IsDecoded_AndKeepsItsCharset()
        {
            string payload = Convert.ToBase64String(inArray: Encoding.Unicode.GetBytes(s: "hello"));
            AiAttachment text = AiAttachment.FromDataUrl(dataUrl: "data:text/plain;charset=utf-16le;base64," + payload,
                fileName: "a.txt");
            AiAttachment image = AiAttachment.FromDataUrl(
                dataUrl: "data:image/png;name=hero.png;base64," + Convert.ToBase64String(inArray: Png));

            Assert.AreEqual(expected: "text/plain;charset=utf-16le", actual: text.MediaType);
            Assert.AreEqual(expected: "text/plain", actual: text.ResolvedMediaType);
            StringAssert.Contains(expected: "\nhello\n",
                actual: AiUserMessageBuilder.BuildUserMessage(prompt: "", attachments: new[] { text }).Text);
            Assert.AreEqual(expected: "image/png", actual: image.MediaType);
            CollectionAssert.AreEqual(expected: Png, actual: image.Data);
        }

        [TestCase(arg: "data:;base64,AAAA")]
        [TestCase(arg: "data:text/plain;charset=utf-8,hello")]
        [TestCase(arg: "data:image/png;base64;x=1,AAAA")]
        public void DataUrlWithoutBase64RightBeforeTheComma_IsRejected(string dataUrl)
        {
            Assert.IsFalse(condition: AiAttachment.TryFromDataUrl(dataUrl: dataUrl, attachment: out _));
        }

        [Test]
        public void Base64WithLineBreaks_DecodesToTheExactBytes_EvenAtTheSizeCap()
        {
            byte[] bytes = new byte[300];
            new Random(Seed: 9).NextBytes(buffer: bytes);
            string wrapped = Convert.ToBase64String(inArray: bytes, options: Base64FormattingOptions.InsertLineBreaks) +
                             "\r\n";

            Assert.IsTrue(condition: AiAttachment.TryDecodeBase64(base64: wrapped.AsSpan(),
                maxDecodedBytes: bytes.Length,
                bytes: out ReadOnlyMemory<byte> decoded));
            CollectionAssert.AreEqual(expected: bytes, actual: decoded.ToArray());
            Assert.IsFalse(condition: AiAttachment.TryDecodeBase64(base64: wrapped.AsSpan(),
                maxDecodedBytes: bytes.Length - 1, bytes: out _));
        }

        [Test]
        public void FromStream_PositionPastTheEnd_GivesAnEmptyAttachment()
        {
            MemoryStream memory = new();
            memory.Write(buffer: Png, offset: 0, count: Png.Length);
            memory.Position = 100;
            using BufferedStream buffered = new(stream: new MemoryStream(buffer: Png));
            buffered.Position = 100;

            Assert.AreEqual(expected: 0,
                actual: AiAttachment.FromStream(stream: memory, mediaType: "image/png").Memory.Length);
            Assert.AreEqual(expected: 0,
                actual: AiAttachment.FromStream(stream: buffered, mediaType: "image/png").Memory.Length);
        }

        [Test]
        public void Image_WithoutAType_SniffsTheSignature()
        {
            byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2 };
            byte[] gif = Encoding.ASCII.GetBytes(s: "GIF89a....");
            byte[] webp = Encoding.ASCII.GetBytes(s: "RIFF\0\0\0\0WEBPVP8 ");

            Assert.AreEqual(expected: "image/png", actual: AiAttachment.Image(data: Png).ResolvedMediaType);
            Assert.AreEqual(expected: "image/jpeg", actual: AiAttachment.Image(data: jpeg).ResolvedMediaType);
            Assert.AreEqual(expected: "image/gif",
                actual: AiAttachment.Image(data: new ReadOnlyMemory<byte>(array: gif)).ResolvedMediaType);
            Assert.AreEqual(expected: "image/webp", actual: AiAttachment.Image(data: webp).ResolvedMediaType);
            Assert.AreEqual(expected: "image/png",
                actual: AiAttachment.Image(data: new byte[] { 1, 2 }, mediaType: "", fileName: "hero.png")
                    .ResolvedMediaType,
                message: "Unrecognised bytes fall back to an image file name.");
        }

        [Test]
        public void Image_RejectsNonImageTypesAndUndetectableBytes()
        {
            ArgumentException textType = Assert.Throws<ArgumentException>(() =>
                AiAttachment.Image(data: Png, mediaType: "text/plain"));
            StringAssert.Contains(expected: "text/plain", actual: textType.Message);
            Assert.Throws<ArgumentException>(() => AiAttachment.Image(data: new byte[] { 1, 2, 3 }));
            Assert.Throws<ArgumentException>(() =>
                AiAttachment.Image(data: new byte[] { 1, 2, 3 }, mediaType: "", fileName: "notes.txt"));
            Assert.Throws<ArgumentException>(() =>
                AiAttachment.ImageUri(uri: new Uri(uriString: "https://example.com/a"), mediaType: "application/json"));
            Assert.AreEqual(expected: AiAttachmentCategory.Image,
                actual: AiAttachment.Image(data: Png, mediaType: "image/jpg").Category);
        }

        [Test]
        public void SupportedMediaTypeLists_AreReadOnly()
        {
            Assert.IsNotInstanceOf<string[]>(actual: AiAttachment.SupportedImageMediaTypes);
            Assert.IsNotInstanceOf<string[]>(actual: AiAttachment.SupportedTextMediaTypes);
            Assert.IsTrue(condition: ((ICollection<string>)AiAttachment.SupportedImageMediaTypes).IsReadOnly);
            Assert.Throws<NotSupportedException>(() =>
                ((IList<string>)AiAttachment.SupportedTextMediaTypes)[index: 0] = "application/octet-stream");
            CollectionAssert.Contains(collection: AiAttachment.SupportedImageMediaTypes, actual: "image/png");
        }

        // ===== Null attachments, budgeting, wire cache =====

        [Test]
        public void ListOfOnlyNulls_IsTheLegacyTextTurn()
        {
            AiAttachment[] nulls = { null, null };

            Assert.IsFalse(condition: AiUserMessageBuilder.HasAttachments(attachments: nulls));
            Assert.IsFalse(condition: AiUserMessageBuilder.HasAttachments(attachments: null));
            Assert.IsTrue(
                condition: AiUserMessageBuilder.HasAttachments(attachments: new[]
                    { null, AiAttachment.Image(data: Png) }));
            Assert.AreEqual(expected: "hi",
                actual: WireContentFor(
                    message: AiUserMessageBuilder.BuildUserMessage(prompt: "hi", attachments: nulls)));
        }

        [Test]
        public void InlinedTextTokens_CountTextFilesOnly_AndShrinkTheHistoryBudget()
        {
            AiAttachment[] attachments =
            {
                AiAttachment.FromText(fileName: "a.lua", text: new string(c: 'x', count: 4000)),
                AiAttachment.FromFile(fileName: "b.md", data: new byte[400]),
                AiAttachment.Image(data: new byte[100_000], mediaType: "image/png"),
                null
            };

            Assert.AreEqual(expected: 1100,
                actual: AiUserMessageBuilder.EstimateInlinedTextTokens(attachments: attachments));
            Assert.AreEqual(expected: 0, actual: AiUserMessageBuilder.EstimateInlinedTextTokens(attachments: null));

            DefaultContextBudgetPolicy policy = new();
            ContextBudgetRequest plain = new() { MaxContextTokens = 32768, SystemPrompt = "sys", UserPayload = "hi" };
            ContextBudgetRequest withFiles = new()
            {
                MaxContextTokens = 32768, SystemPrompt = "sys", UserPayload = "hi", InlinedAttachmentTokens = 1100
            };
            HeuristicTokenEstimator estimator = new();
            Assert.AreEqual(expected: policy.Compute(request: plain, estimator: estimator).HistoryTokenBudget - 1100,
                actual: policy.Compute(request: withFiles, estimator: estimator).HistoryTokenBudget);
        }

        [Test]
        public void WireImagePart_IsEncodedOncePerTurn_AndACallersOwnPartIsNeverCached()
        {
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(prompt: "look",
                attachments: new[] { AiAttachment.Image(data: new byte[4096], mediaType: "image/jpeg") });
            string first =
                ImageUrlOf(wireContent: MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: msg.Text,
                    contents: msg.Contents));
            string second =
                ImageUrlOf(wireContent: MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: msg.Text,
                    contents: msg.Contents));
            Assert.AreSame(expected: first, actual: second,
                message: "Every request of the turn reuses the one encoded data URL.");

            byte[] callerBuffer = new byte[16];
            DataContent callerPart = new(data: callerBuffer, mediaType: "image/png");
            List<AIContent> callerContents = new() { callerPart };
            string before =
                ImageUrlOf(wireContent: MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "",
                    contents: callerContents));
            callerBuffer[0] = 0xFF;
            string after =
                ImageUrlOf(wireContent: MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: "",
                    contents: callerContents));
            Assert.AreNotEqual(expected: before, actual: after,
                message: "A caller-built part is encoded fresh, so it never serves stale bytes.");
        }

        [Test]
        public void Allocation_RepeatedRequestsOfOneTurn_DoNotReencodeTheImages()
        {
            RequireAllocationCounter();
            AiAttachment[] images =
            {
                AiAttachment.Image(data: new byte[1024 * 1024], mediaType: "image/jpeg"),
                AiAttachment.Image(data: new byte[1024 * 1024], mediaType: "image/png"),
                AiAttachment.Image(data: new byte[1024 * 1024], mediaType: "image/webp"),
                AiAttachment.Image(data: new byte[1024 * 1024], mediaType: "image/gif")
            };
            ChatMessage msg = AiUserMessageBuilder.BuildUserMessage(prompt: "compare", attachments: images);
            GC.KeepAlive(obj: MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: msg.Text, contents: msg.Contents));

            long perRequest =
                AllocatedPerCall(() =>
                    MeaiOpenAiChatClient.BuildOpenAiMessageContent(text: msg.Text, contents: msg.Contents));

            TestContext.WriteLine(
                value: $"wire content for 4 x 1 MB images after the first request: {perRequest} B per request");
            Assert.Less(arg1: perRequest, arg2: 8192,
                message: "Later requests of the turn reuse the encoded data URLs (about 11 MB of strings before).");
        }

        private static string ImageUrlOf(object wireContent)
        {
            foreach (object part in (List<object>)wireContent)
            {
                Dictionary<string, object> dictionary = (Dictionary<string, object>)part;
                if (Equals(objA: dictionary[key: "type"], objB: "image_url"))
                    return (string)((Dictionary<string, object>)dictionary[key: "image_url"])[key: "url"];
            }

            return null;
        }

        private static Encoding EncodingFor(string name)
        {
            return name switch
            {
                "utf-16le" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
                "utf-16be" => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
                "utf-32le" => new UTF32Encoding(bigEndian: false, byteOrderMark: true),
                "utf-32be" => new UTF32Encoding(bigEndian: true, byteOrderMark: true),
                "utf-8" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
                _ => Encoding.GetEncoding(name: name)
            };
        }

        private static void RequireAllocationCounter()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(obj: new byte[1024]);
            if (GC.GetAllocatedBytesForCurrentThread() - before < 1024)
                Assert.Ignore(message: "This runtime does not report per-thread allocations.");
        }

        private static long AllocatedPerCall(Func<object> action)
        {
            const int calls = 16;
            for (int i = 0; i < 3; i++) GC.KeepAlive(obj: action());

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < calls; i++) GC.KeepAlive(obj: action());

            return (GC.GetAllocatedBytesForCurrentThread() - before) / calls;
        }

        private sealed class CapturingOrchestrator : IAiOrchestrationService
        {
            public List<AiTaskRequest> Requests { get; } = new();

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Requests.Add(item: task);
                return Task.FromResult(result: "ok");
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
#endif
