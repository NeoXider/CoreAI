using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The attachment overloads of the Unity facade, the chat service and the chat panel bind the caller's list to
    /// <see cref="AiTaskRequest.Attachments"/> as-is (no copy), a single attachment becomes a one-element list, and a
    /// null attachment or list falls back to the prompt-only path. The panel also accepts an attachments-only
    /// external message (blank text) and still rejects a message with neither.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiAttachmentFacadeEditModeTests
    {
        private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY detached: the facade's buffered paths are awaited from the test thread, and Unity's context would post
        /// their continuations back to that same thread.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            CoreAi.Invalidate();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAi.Invalidate();
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [Test]
        public async Task FacadeAskAsync_BindsTheAttachments_AndNullFallsBackToThePromptOnlyTurn()
        {
            CapturingOrchestrator orchestrator = UseFacadeOrchestrator();
            AiAttachment image = AiAttachment.Image(data: Png);
            AiAttachment[] several = { image, AiAttachment.FromText(fileName: "level.lua", text: "return 1") };

            await CoreAi.AskAsync(userMessage: "one", attachment: image, roleId: "Creator");
            await CoreAi.AskAsync(userMessage: "many", attachments: several);
            await CoreAi.AskAsync(userMessage: "none", attachment: (AiAttachment)null);
            await CoreAi.AskAsync(userMessage: "empty list", attachments: (IReadOnlyList<AiAttachment>)null);
            await CoreAi.AskAsync(userMessage: "plain");

            Assert.AreEqual(expected: 5, actual: orchestrator.Requests.Count);
            Assert.AreEqual(expected: "Creator", actual: orchestrator.Requests[index: 0].RoleId);
            Assert.AreSame(expected: image, actual: Single(attachments: orchestrator.Requests[index: 0].Attachments));
            Assert.AreSame(expected: several, actual: orchestrator.Requests[index: 1].Attachments,
                message: "The caller's list is passed as-is.");
            Assert.IsNull(anObject: orchestrator.Requests[index: 2].Attachments);
            Assert.IsNull(anObject: orchestrator.Requests[index: 3].Attachments);
            Assert.IsNull(anObject: orchestrator.Requests[index: 4].Attachments);
            Assert.AreEqual(expected: "plain", actual: orchestrator.Requests[index: 4].Hint);
        }

        [Test]
        public async Task FacadeStreamAsync_AndStreamChunksAsync_BindTheAttachments()
        {
            CapturingOrchestrator orchestrator = UseFacadeOrchestrator();
            AiAttachment image = AiAttachment.Image(data: Png);
            AiAttachment[] several = { image };

            List<string> text = new();
            await foreach (string chunk in CoreAi.StreamAsync(userMessage: "stream one", attachment: image))
                text.Add(item: chunk);

            await foreach (string _ in CoreAi.StreamAsync(userMessage: "stream many", attachments: several))
            {
            }

            await foreach (LlmStreamChunk _ in CoreAi.StreamChunksAsync(userMessage: "chunks", attachment: image))
            {
            }

            await foreach (LlmStreamChunk _ in CoreAi.StreamChunksAsync(userMessage: "chunks none",
                               attachment: (AiAttachment)null))
            {
            }

            CollectionAssert.AreEqual(expected: new[] { "ok" }, actual: text);
            Assert.AreEqual(expected: 4, actual: orchestrator.StreamRequests.Count);
            Assert.AreSame(expected: image,
                actual: Single(attachments: orchestrator.StreamRequests[index: 0].Attachments));
            Assert.AreSame(expected: several, actual: orchestrator.StreamRequests[index: 1].Attachments);
            Assert.AreSame(expected: image,
                actual: Single(attachments: orchestrator.StreamRequests[index: 2].Attachments));
            Assert.IsNull(anObject: orchestrator.StreamRequests[index: 3].Attachments);
        }

        [Test]
        public async Task FacadeSmartAskAsync_BindsTheAttachments_OnBothPaths()
        {
            CapturingOrchestrator orchestrator = UseFacadeOrchestrator();
            AiAttachment image = AiAttachment.Image(data: Png);
            AiAttachment[] several = { image };

            string buffered =
                await CoreAi.SmartAskAsync(userMessage: "buffered", attachment: image, uiStreamingOverride: false);
            string streamed = await CoreAi.SmartAskAsync(userMessage: "streamed", attachments: several,
                uiStreamingOverride: true);

            Assert.AreEqual(expected: "ok", actual: buffered);
            Assert.AreEqual(expected: "ok", actual: streamed);
            Assert.AreSame(expected: image, actual: Single(attachments: orchestrator.Requests[index: 0].Attachments));
            Assert.AreSame(expected: several, actual: orchestrator.StreamRequests[index: 0].Attachments);
        }

        [Test]
        public async Task ChatServiceOverloads_BindTheCallersList()
        {
            CapturingOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator, settings: new StubSettings(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "attachment-test"));
            AiAttachment[] several =
                { AiAttachment.Image(data: Png), AiAttachment.FromText(fileName: "a.md", text: "# A") };

            await service.SendMessageAsync(userText: "send", attachments: several, roleId: "SmartChat");
            await foreach (LlmStreamChunk _ in service.SendMessageStreamingAsync(userText: "stream",
                               attachments: several, roleId: "SmartChat"))
            {
            }

            await service.SendMessageSmartAsync(userText: "smart", attachments: several, roleId: "SmartChat",
                uiStreamingOverride: false);
            await service.SendMessageAsync(userText: "none", attachments: (IReadOnlyList<AiAttachment>)null,
                roleId: "SmartChat");

            Assert.AreSame(expected: several, actual: orchestrator.Requests[index: 0].Attachments);
            Assert.AreSame(expected: several, actual: orchestrator.StreamRequests[index: 0].Attachments);
            Assert.AreSame(expected: several, actual: orchestrator.Requests[index: 1].Attachments);
            Assert.IsNull(anObject: orchestrator.Requests[index: 2].Attachments);
            Assert.AreEqual(expected: "Chat", actual: orchestrator.Requests[index: 0].SourceTag);
        }

        [Test]
        public async Task ChatPanelExternalSubmit_CarriesAttachments_AndAcceptsAnAttachmentsOnlyMessage()
        {
            GameObject go = new(name: "CoreAiAttachmentFacade_Panel");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetActorIdentityProvider(
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "attachment-panel-test"));
                typeof(CoreAiChatPanel).GetField(name: "_lifecycleActive",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(obj: panel, value: true);
                CapturingOrchestrator orchestrator = new();
                panel.ChatService = new CoreAiChatService(orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = false });
                AiAttachment[] image = { AiAttachment.Image(data: Png, mediaType: "image/png", fileName: "shot.png") };
                List<string> sent = new();
                panel.OnUserMessageSent += sent.Add;

                string withText = await panel.SubmitMessageFromExternalAsync(messageText: "What is this?",
                    options: new CoreAiChatExternalSubmitOptions
                        { Attachments = image, AppendUserMessageToChat = false });
                string imageOnly = await panel.SubmitMessageFromExternalAsync(messageText: "   ",
                    options: new CoreAiChatExternalSubmitOptions { Attachments = image });
                CoreAiChatExternalSubmitResult nothing = await panel.SubmitMessageFromExternalResultAsync(
                    messageText: "  ",
                    options: new CoreAiChatExternalSubmitOptions { Attachments = new AiAttachment[] { null } });

                Assert.AreEqual(expected: "ok", actual: withText);
                Assert.AreEqual(expected: "ok", actual: imageOnly,
                    message: "Blank text with an image is an image-only message.");
                Assert.AreEqual(expected: 2, actual: orchestrator.Requests.Count);
                Assert.AreSame(expected: image, actual: orchestrator.Requests[index: 0].Attachments);
                Assert.AreEqual(expected: "What is this?", actual: orchestrator.Requests[index: 0].Hint);
                Assert.AreSame(expected: image, actual: orchestrator.Requests[index: 1].Attachments);
                Assert.AreEqual(expected: "", actual: orchestrator.Requests[index: 1].Hint);
                CollectionAssert.AreEqual(expected: new[] { "[attachment: shot.png image/png 8 B]" }, actual: sent,
                    message: "An attachments-only bubble shows the history placeholder, never an empty bubble.");
                Assert.AreEqual(expected: CoreAiChatExternalSubmitRejection.EmptyInput, actual: nothing.Rejection,
                    message: "Blank text with no real attachment stays EmptyInput.");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        private static CapturingOrchestrator UseFacadeOrchestrator()
        {
            CapturingOrchestrator orchestrator = new();
            CoreAi.SetResolver(() => orchestrator);
            // WHY: without a CoreAILifetimeScope the resolver supplies only the orchestrator, so the chat service the attachment overloads run through is installed over it the way a scene scope would provide one.
            typeof(CoreAi).GetField(name: "_chatService", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(obj: null, value: new CoreAiChatService(orchestrator: orchestrator,
                    settings: new StubSettings(),
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "attachment-facade-test")));
            return orchestrator;
        }

        private static AiAttachment Single(IReadOnlyList<AiAttachment> attachments)
        {
            Assert.IsNotNull(anObject: attachments);
            Assert.AreEqual(expected: 1, actual: attachments.Count);
            return attachments[index: 0];
        }

        private sealed class CapturingOrchestrator : IAiOrchestrationService
        {
            public List<AiTaskRequest> Requests { get; } = new();
            public List<AiTaskRequest> StreamRequests { get; } = new();

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: "ok");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamRequests.Add(item: request);
                await Task.Yield();
                yield return new LlmStreamChunk { Text = "ok" };
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix { get; set; } = "";
            public float Temperature { get; set; } = 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 0f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming { get; set; } = true;
        }
    }
}
