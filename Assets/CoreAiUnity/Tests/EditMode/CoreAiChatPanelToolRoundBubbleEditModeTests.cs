using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pins the streaming-bubble behaviour across a tool round: assistant prose that streams
    /// before tools, then resumes after the tools, must be split into TWO distinct bubbles with
    /// the tool-call bubble(s) in between (claude/cursor behaviour) — the answer must not be
    /// appended back into the bubble opened before the tools (which would leave the tool calls
    /// below the answer, forcing the user to scroll up).
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatPanelToolRoundBubbleEditModeTests
    {
        [Test]
        public async Task Streaming_WithToolRound_SplitsProseIntoSeparateBubbles()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                WelcomeMessage = "",
                LoadPersistedChatOnStartup = false,
                ShowToolCallsInChat = true
            });

            // Give the panel a real (panel-less) ScrollView so streaming bubbles are actually
            // created and inspectable. The scheduler is safe to enqueue against without a panel.
            ScrollView scroll = new();
            SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);
            SetField(panel: ctx.Panel, fieldName: "ChatContainer", value: scroll);

            // Production mimics: when the tool round starts mid-stream, the executed tool
            // appends its own bubble. We do it synchronously off ToolRoundStarted so the
            // ordering is deterministic relative to the post-tool prose bubble.
            ctx.Panel.ToolRoundStarted += (_, _) =>
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "AppendToolCallBubble",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "Tool call completed: my_tool" });
            };

            ctx.Panel.ChatService = new CoreAiChatService(
                orchestrator: new FakeStreamingOrchestrator(chunks: new[]
                {
                    new LlmStreamChunk { Text = "before tools" },
                    new LlmStreamChunk
                    {
                        BufferedStreamingNoToolBinding = true,
                        BufferedStreamingUseToolProgressHint = true
                    },
                    new LlmStreamChunk { Text = " after tools" },
                    new LlmStreamChunk { IsDone = true }
                }),
                settings: new StubSettings { EnableStreaming = true });

            string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                messageText: "hello",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            // Full transcript is unchanged: both parts concatenated exactly once.
            Assert.AreEqual(expected: "before tools after tools", actual: response);

            List<VisualElement> rows = scroll.contentContainer.Children().ToList();

            // AI-message labels live inside CoreAiChatMessageBubbleElement's content slot
            // (a grandchild of the row, not a direct child), so they must be found via a
            // recursive descendant query rather than r.Children() — matches the convention
            // in CoreAiChatMessageBubbleElementEditModeTests (bubble.Q<Label>(...)).
            List<Label> aiLabels = rows
                .SelectMany(r => r.Query<Label>().Class(classname: "coreai-ai-message").ToList())
                .ToList();
            List<Label> toolLabels = rows
                .SelectMany(r => r.Query<Label>().Class(classname: "coreai-tool-call-message").ToList())
                .ToList();

            Assert.AreEqual(expected: 2, actual: aiLabels.Count,
                message: "A tool round must split the assistant prose into two bubbles.");
            Assert.AreEqual(expected: 1, actual: toolLabels.Count, message: "One tool-call bubble expected.");

            int beforeIdx = rows.IndexOf(item: RowOf(rows: rows, element: aiLabels[index: 0]));
            int toolIdx = rows.IndexOf(item: RowOf(rows: rows, element: toolLabels[index: 0]));
            int afterIdx = rows.IndexOf(item: RowOf(rows: rows, element: aiLabels[index: 1]));

            Assert.Less(arg1: beforeIdx, arg2: toolIdx, message: "Pre-tool prose bubble must precede the tool bubble.");
            Assert.Less(arg1: toolIdx, arg2: afterIdx, message: "Tool bubble must precede the post-tool prose bubble.");
            Assert.AreEqual(expected: "before tools", actual: aiLabels[index: 0].text);
            Assert.AreEqual(expected: " after tools", actual: aiLabels[index: 1].text);
        }

        [Test]
        public async Task Streaming_WithoutToolRound_KeepsSingleProseBubble()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                WelcomeMessage = "",
                LoadPersistedChatOnStartup = false,
                ShowToolCallsInChat = true
            });

            ScrollView scroll = new();
            SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);
            SetField(panel: ctx.Panel, fieldName: "ChatContainer", value: scroll);

            ctx.Panel.ChatService = new CoreAiChatService(
                orchestrator: new FakeStreamingOrchestrator(chunks: new[]
                {
                    new LlmStreamChunk { Text = "hello " },
                    new LlmStreamChunk { Text = "world" },
                    new LlmStreamChunk { IsDone = true }
                }),
                settings: new StubSettings { EnableStreaming = true });

            string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                messageText: "hi",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.AreEqual(expected: "hello world", actual: response);

            int aiBubbles = scroll.contentContainer
                .Query<Label>().Class(classname: "coreai-ai-message").ToList()
                .Count;

            Assert.AreEqual(expected: 1, actual: aiBubbles,
                message: "Plain streaming with no tool round must stay in a single bubble.");
        }

        /// <summary>
        /// An explicit message boundary coming from the client opens a NEW bubble and puts a blank line into
        /// the full turn response. The boundary used to be caught only by a heuristic over the tool-progress
        /// hint, which native tool-calling does not send: in production two replies were glued into one line
        /// and the learner read "Проверь себя:**Ход завершён — ждём ответ ученика на карточке.**".
        /// </summary>
        [Test]
        public async Task Streaming_ChunkStartsNewMessage_OpensSecondBubbleAndSeparatesFullResponse()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                WelcomeMessage = "",
                LoadPersistedChatOnStartup = false
            });

            ScrollView scroll = new();
            SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);
            SetField(panel: ctx.Panel, fieldName: "ChatContainer", value: scroll);

            ctx.Panel.ChatService = new CoreAiChatService(
                orchestrator: new FakeStreamingOrchestrator(chunks: new[]
                {
                    new LlmStreamChunk { Text = "Проверь себя:" },
                    new LlmStreamChunk { Text = "**Ход завершён.**", StartsNewMessage = true },
                    new LlmStreamChunk { IsDone = true }
                }),
                settings: new StubSettings { EnableStreaming = true });

            string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                messageText: "hi",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.AreEqual(expected: "Проверь себя:\n\n**Ход завершён.**", actual: response,
                message:
                "The full turn response goes into history as one string, so the boundary has to survive inside it.");

            List<Label> aiLabels = scroll.contentContainer
                .Query<Label>().Class(classname: "coreai-ai-message").ToList();

            Assert.AreEqual(expected: 2, actual: aiLabels.Count,
                message: "The new-message flag must open a separate bubble.");
            Assert.AreEqual(expected: "Проверь себя:", actual: aiLabels[index: 0].text);
            Assert.AreEqual(expected: "**Ход завершён.**", actual: aiLabels[index: 1].text,
                message: "The separator lives in the full response, not in the text of the new bubble.");
        }

        /// <summary>
        /// A reply that already ends with a paragraph break does not get a third blank line, and the flag on the
        /// very first chunk does not push a separator to the front of the response.
        /// </summary>
        [Test]
        public void AppendStreamedMessage_AddsOnlyTheMissingBlankLine()
        {
            Assert.AreEqual(expected: "a\n\nb",
                actual: CoreAiChatPanel.AppendStreamedMessage(fullResponse: "a", formatted: "b",
                    startsNewMessage: true));
            Assert.AreEqual(expected: "a\n\nb",
                actual: CoreAiChatPanel.AppendStreamedMessage(fullResponse: "a\n", formatted: "b",
                    startsNewMessage: true));
            Assert.AreEqual(expected: "a\n\nb",
                actual: CoreAiChatPanel.AppendStreamedMessage(fullResponse: "a\n\n", formatted: "b",
                    startsNewMessage: true));
            Assert.AreEqual(expected: "ab",
                actual: CoreAiChatPanel.AppendStreamedMessage(fullResponse: "a", formatted: "b",
                    startsNewMessage: false));
            Assert.AreEqual(expected: "b",
                actual: CoreAiChatPanel.AppendStreamedMessage(fullResponse: "", formatted: "b",
                    startsNewMessage: true));
        }

        // ---------- helpers ----------

        /// <summary>
        /// AI-message labels are nested inside CoreAiChatMessageBubbleElement's content slot,
        /// so a label's direct .parent is not its row; walk up until we hit a known row.
        /// </summary>
        private static VisualElement RowOf(List<VisualElement> rows, VisualElement element)
        {
            for (VisualElement current = element; current != null; current = current.parent)
                if (rows.Contains(item: current))
                    return current;

            return null;
        }

        private readonly struct PanelCtx : System.IDisposable
        {
            public readonly GameObject Go;
            public readonly CoreAiChatPanel Panel;

            public PanelCtx(GameObject go, CoreAiChatPanel panel)
            {
                Go = go;
                Panel = panel;
            }

            public void Dispose()
            {
                Object.DestroyImmediate(obj: Go);
            }
        }

        private static PanelCtx NewPanel()
        {
            GameObject go = new(name: "CoreAiChatPanel_ToolRoundBubble_Test");
            CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
            panel.SetActorIdentityProvider(
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "tool-round-panel-test"));
            // WHY: Plain EditMode tests do not invoke MonoBehaviour lifecycle callbacks, so model the
            // enabled panel precondition explicitly instead of weakening the production lifecycle guard.
            SetField(panel: panel, fieldName: "_lifecycleActive", value: true);
            return new PanelCtx(go: go, panel: panel);
        }

        private static void SetField(CoreAiChatPanel panel, string fieldName, object? value)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: panel, value: value);
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix { get; set; } = string.Empty;
            public float Temperature { get; set; } = 0.3f;
            public int ContextWindowTokens => 8192;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float? LlmRequestTimeoutSecondsOverride { get; set; }
            public float LlmRequestTimeoutSeconds => LlmRequestTimeoutSecondsOverride ?? 15f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming { get; set; } = true;
        }

        private sealed class FakeStreamingOrchestrator : IAiOrchestrationService
        {
            private readonly Queue<LlmStreamChunk> _chunks;

            public FakeStreamingOrchestrator(IEnumerable<LlmStreamChunk> chunks)
            {
                _chunks = new Queue<LlmStreamChunk>(collection: chunks);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                while (_chunks.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return _chunks.Dequeue();
                    await Task.Yield();
                }
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
