using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.ChatMarkdown;
using CoreAI.ChatOverlay;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode.ChatMarkdown
{
    /// <summary>
    /// The chat Markdown seam with a fake backend, so it runs whether or not the renderer package is installed:
    /// without a backend the panel keeps its plain labels; with one, answers become Markdown views, a turn split by a
    /// tool round renders each bubble once with its own text, an unterminated fence never reaches the renderer open,
    /// links are inert by default, copying yields the original Markdown and user messages stay plain.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatMarkdownBubblesEditModeTests
    {
        private ICoreAiMarkdownRenderer _registered;
        private readonly List<string> _clipboard = new();

        [SetUp]
        public void SetUp()
        {
            _registered = CoreAiMarkdownRendererRegistry.Current;
            _clipboard.Clear();
            CoreAiMarkdownClipboard.Writer = text => _clipboard.Add(item: text);
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiMarkdownRendererRegistry.Register(renderer: _registered);
            CoreAiMarkdownClipboard.Writer = null;
        }

        [Test]
        public async Task PackageAbsent_PanelKeepsPlainLabels()
        {
            CoreAiMarkdownRendererRegistry.Register(renderer: null);
            using PanelContext context = NewPanel();
            // WHY: the startup transcript is hydrated on the first submit. Welcome and session rows are decoration,
            // not messages under test, so switch them off to keep the plain-label count strict.
            context.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                WelcomeMessage = "",
                LoadPersistedChatOnStartup = false
            });

            Assert.IsNull(anObject: context.Panel.BubbleRenderer,
                message: "Without a backend the panel must not pick a renderer.");

            context.Panel.ChatService = Service(new LlmStreamChunk { Text = "**bold** answer" },
                new LlmStreamChunk { IsDone = true });
            await context.Panel.SubmitMessageFromExternalAsync(messageText: "hi",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            context.Panel.AddMessage(text: "*buffered*", isUser: false);

            Assert.AreEqual(expected: 0,
                actual: context.Scroll.contentContainer.Query<CoreAiMarkdownView>().ToList().Count);
            List<Label> labels = context.Scroll.contentContainer.Query<Label>().Class(classname: "coreai-ai-message")
                .ToList();
            Assert.AreEqual(expected: 2, actual: labels.Count);
            Assert.AreEqual(expected: "**bold** answer", actual: labels[index: 0].text);
            Assert.AreNotEqual(expected: DisplayStyle.None, actual: labels[index: 0].style.display.value);
            Assert.AreEqual(expected: "*buffered*", actual: labels[index: 1].text);
        }

        [Test]
        public void RestoredHistoryLoadsTheLatestPageAndPrependsOlderPagesBeforeLiveMessages()
        {
            CoreAiMarkdownRendererRegistry.Register(renderer: null);
            using PanelContext context = NewPanel();
            InMemoryAgentMemoryStore store = new();
            for (int i = 0; i < 70; i++)
                store.AppendChatMessage(roleId: "SmartChat", role: "assistant", content: "stored " + i,
                    persistToDisk: false);
            context.Panel.ChatService = new CoreAiChatService(
                orchestrator: new ScriptedStreamingOrchestrator(chunks: Array.Empty<LlmStreamChunk>()),
                memoryStore: store);
            typeof(CoreAiChatPanel).GetMethod(name: "HydrateStartupMessagesFromStore",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(obj: context.Panel, parameters: null);

            string[] Rendered() => context.Scroll.Query<Label>(className: "coreai-chat-message")
                .ToList().Select(selector: label => label.text).ToArray();
            string[] expected = Enumerable.Range(start: 0, count: 70).Select(selector: i => "stored " + i).ToArray();
            HubContractRegressionTests.PanelHost window =
                ScriptableObject.CreateInstance<HubContractRegressionTests.PanelHost>();
            EditorWindowTestShow.Show(window: window);
            try
            {
                window.rootVisualElement.Add(child: context.Scroll);
                CollectionAssert.AreEqual(expected: expected.Skip(count: 38), actual: Rendered());
                context.Panel.AddMessage(text: "live message", isUser: true);
                Button older = context.Scroll.Q<Button>(className: "coreai-chat-history-older");
                HubContractRegressionTests.Submit(control: older);
                CollectionAssert.AreEqual(expected: expected.Skip(count: 6).Append(element: "live message"), actual: Rendered());
                HubContractRegressionTests.Submit(control: older);
                CollectionAssert.AreEqual(expected: expected.Append(element: "live message"), actual: Rendered());
                Assert.IsNull(anObject: older.parent);
            }
            finally
            {
                EditorWindowTestShow.Close(window: window);
            }
        }

        [Test]
        public void PackagePresent_DefaultIsMarkdown_UnlessThePanelTypeRendersItsOwnBubbles()
        {
            CoreAiMarkdownRendererRegistry.Register(renderer: new FakeMarkdownRenderer());
            using PanelContext context = NewPanel();

            Assert.IsInstanceOf<CoreAiChatMarkdownBubbles>(actual: context.Panel.BubbleRenderer);
            Assert.IsFalse(
                condition: CoreAiChatMarkdownBubbles.OverridesBubbleFactory(panelType: typeof(CoreAiChatPanel)));
            Assert.IsTrue(
                condition: CoreAiChatMarkdownBubbles.OverridesBubbleFactory(panelType: typeof(OwnBubblesPanel)),
                message:
                "A host that overrides CreateMessageBubble already renders its bubbles and must not get a second renderer.");
            Assert.IsNull(anObject: CoreAiChatMarkdownBubbles.CreateDefaultFor(panel: null));

            context.Panel.BubbleRenderer = null;
            Assert.IsNull(anObject: context.Panel.BubbleRenderer,
                message: "A host can switch Markdown off for one panel.");
        }

        [Test]
        public async Task SplitTurn_RendersEachBubbleOnce_WithItsOwnSegment()
        {
            FakeMarkdownRenderer backend = new();
            using PanelContext context = NewPanel();
            // WHY: hydration on the first submit renders the welcome and session rows through this bubble renderer
            // too. Suppress them so the view count measures the tool-round segments only.
            context.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                WelcomeMessage = "",
                LoadPersistedChatOnStartup = false
            });
            CoreAiChatMarkdownBubbles bubbles = new(renderer: backend, clock: AdvancingClock());
            context.Panel.BubbleRenderer = bubbles;
            context.Panel.ChatService = Service(
                new LlmStreamChunk { Text = "**Before** the" },
                new LlmStreamChunk { Text = " tools." },
                new LlmStreamChunk
                    { BufferedStreamingNoToolBinding = true, BufferedStreamingUseToolProgressHint = true },
                new LlmStreamChunk { Text = "After *the* tools." },
                new LlmStreamChunk { IsDone = true });

            string response = await context.Panel.SubmitMessageFromExternalAsync(messageText: "go",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.AreEqual(expected: "**Before** the tools.After *the* tools.",
                actual: response.Replace(oldValue: "\n", newValue: ""));
            List<CoreAiMarkdownView> views = context.Scroll.contentContainer.Query<CoreAiMarkdownView>().ToList();
            Assert.AreEqual(expected: 2, actual: views.Count,
                message: "A tool round splits the answer into two bubbles.");
            Assert.AreEqual(expected: "**Before** the tools.", actual: views[index: 0].Markdown);
            Assert.AreEqual(expected: "After *the* tools.", actual: views[index: 1].Markdown);
            foreach (CoreAiMarkdownView view in views)
            {
                Assert.AreEqual(expected: 1, actual: view.FinishedRenderCount,
                    message: "Each bubble gets exactly one finished render.");
                Assert.IsFalse(condition: view.IsStreaming);
                Assert.IsFalse(condition: view.ClassListContains(cls: CoreAiChatPanel.StreamingActiveUssClassName));
            }

            Assert.AreEqual(expected: 0, actual: bubbles.StreamingBubbleCount,
                message: "Completed bubbles must be let go.");
            Assert.IsFalse(
                condition: backend.Rendered.Any(markdown =>
                    markdown.Contains(value: "Before") && markdown.Contains(value: "After")),
                message: "No render may receive the concatenated turn.");
            List<Label> labels = context.Scroll.contentContainer.Query<Label>().Class(classname: "coreai-ai-message")
                .ToList();
            Assert.AreEqual(expected: 2, actual: labels.Count,
                message: "The panel's streaming labels stay in the tree as the text buffer.");
            Assert.AreEqual(expected: "**Before** the tools.", actual: labels[index: 0].text);
            Assert.IsTrue(condition: labels.All(label => label.style.display.value == DisplayStyle.None));
            Assert.AreSame(expected: labels[index: 0].parent, actual: views[index: 0].parent);
            Assert.Less(arg1: labels[index: 0].parent.IndexOf(element: labels[index: 0]),
                arg2: labels[index: 0].parent.IndexOf(element: views[index: 0]),
                message: "The text label stays first, so a plain Q<Label>() on the row still finds the bubble text.");
        }

        [Test]
        public async Task StreamingUnterminatedFence_NeverReachesTheRendererOpen()
        {
            FakeMarkdownRenderer backend = new();
            using PanelContext context = NewPanel();
            context.Panel.BubbleRenderer = new CoreAiChatMarkdownBubbles(renderer: backend, clock: AdvancingClock());
            context.Panel.ChatService = Service(new LlmStreamChunk { Text = "Code:\n\n```lua\nprint(1)" },
                new LlmStreamChunk { IsDone = true });

            await context.Panel.SubmitMessageFromExternalAsync(messageText: "go",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            CollectionAssert.Contains(collection: backend.Rendered, actual: "Code:\n\n",
                message: "The finished paragraph is a stable block rendered on its own.");
            CollectionAssert.Contains(collection: backend.Rendered, actual: "```lua\nprint(1)\n```",
                message: "The streaming tail is closed.");
            Assert.AreEqual(expected: "Code:\n\n```lua\nprint(1)\n```", actual: backend.Rendered.Last(),
                message: "The finished render closes the fence as well.");
        }

        [Test]
        public void BufferedAnswer_IsMarkdown_UserMessage_StaysPlain()
        {
            CoreAiMarkdownRendererRegistry.Register(renderer: new FakeMarkdownRenderer());
            using PanelContext context = NewPanel();

            context.Panel.AddMessage(text: "**me**", isUser: true);
            context.Panel.AddMessage(text: "**answer**", isUser: false);

            Label user = context.Scroll.contentContainer.Query<Label>().Class(classname: "coreai-user-message").First();
            Assert.AreEqual(expected: "**me**", actual: user.text);
            CoreAiMarkdownView view = context.Scroll.contentContainer.Q<CoreAiMarkdownView>();
            Assert.IsNotNull(anObject: view);
            Assert.AreEqual(expected: "**answer**", actual: view.Markdown);
            Label source = context.Scroll.contentContainer.Q<Label>(className: "coreai-ai-message");
            Assert.AreEqual(expected: "**answer**", actual: source.text,
                message: "A Markdown bubble keeps the hidden text label that host code finds bubbles by.");
            Assert.AreEqual(expected: DisplayStyle.None, actual: source.style.display.value);
            Assert.IsTrue(condition: view.ClassListContains(cls: "coreai-chat-message"));
            Assert.IsTrue(condition: view.ClassListContains(cls: "coreai-ai-message"));
            Assert.IsTrue(condition: view.ClassListContains(cls: CoreAiChatMarkdownBubbles.BubbleUssClassName));
        }

        [Test]
        public void Links_AreInertByDefault_AndGoToTheHostHandlerWhenSet()
        {
            FakeMarkdownRenderer backend = new();
            CoreAiMarkdownView view = new(markdown: "[docs](https://example.com)", renderer: backend);
            Assert.IsNull(anObject: view.LinkHandler);
            Assert.IsFalse(condition: view.ActivateLink(target: "https://example.com"),
                message: "Without a handler a link opens nothing.");
            Assert.DoesNotThrow(() => backend.LastLinkCallback(obj: "https://example.com"));

            RecordingLinkHandler handler = new();
            view.LinkHandler = handler;
            backend.LastLinkCallback(obj: "https://example.com");
            CollectionAssert.AreEqual(expected: new[] { "https://example.com" }, actual: handler.Targets);

            CoreAiChatMarkdownBubbles bubbles = new(renderer: backend);
            Assert.IsNull(anObject: bubbles.LinkHandler, message: "Chat links are inert by default too.");
            bubbles.CreateAssistantContent(text: "[answer link](https://example.org)");
            Assert.DoesNotThrow(() => backend.LastLinkCallback(obj: "https://example.org"));
            RecordingLinkHandler late = new();
            bubbles.LinkHandler = late;
            backend.LastLinkCallback(obj: "https://example.org");
            CollectionAssert.AreEqual(expected: new[] { "https://example.org" }, actual: late.Targets,
                message: "A handler set later applies to bubbles already shown.");
        }

        [TestCase(arg1: "https://example.com/a?b=1", arg2: true)]
        [TestCase(arg1: "http://example.com", arg2: true)]
        [TestCase(arg1: "javascript:alert(1)", arg2: false)]
        [TestCase(arg1: "file:///C:/secrets.txt", arg2: false)]
        [TestCase(arg1: "docs/readme.md", arg2: false)]
        [TestCase(arg1: "#heading", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        public void OpenWebLinks_OpensOnlyAbsoluteWebUrls(string target, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: CoreAiMarkdownLinkHandlers.IsWebUrl(target: target));
        }

        [Test]
        public void Copy_YieldsTheOriginalMarkdown()
        {
            const string source = "# Title\n\n**bold** and `code` <size=50>";
            CoreAiMarkdownView view = new(markdown: source, renderer: new FakeMarkdownRenderer());

            Assert.IsTrue(condition: view.CopyMarkdownToClipboard());
            CollectionAssert.AreEqual(expected: new[] { source }, actual: _clipboard);
            Assert.IsTrue(condition: CoreAiMarkdownView.IsCopyShortcut(keyCode: KeyCode.C, actionKey: true));
            Assert.IsFalse(condition: CoreAiMarkdownView.IsCopyShortcut(keyCode: KeyCode.C, actionKey: false));
            Assert.IsFalse(condition: CoreAiMarkdownView.IsCopyShortcut(keyCode: KeyCode.V, actionKey: true));
            Assert.IsFalse(condition: new CoreAiMarkdownView().CopyMarkdownToClipboard(),
                message: "An empty view copies nothing.");
        }

        [Test]
        public void StreamedBubble_CopiesItsOwnMarkdown()
        {
            CoreAiChatMarkdownBubbles bubbles = new(renderer: new FakeMarkdownRenderer(), clock: AdvancingClock());
            VisualElement slot = new();
            Label bubble = new(text: "**part** one");
            slot.Add(child: bubble);

            bubbles.OnStreamingTextChanged(bubble: bubble);
            bubbles.OnStreamingBubbleCompleted(bubble: bubble);

            CoreAiMarkdownView view = slot.Q<CoreAiMarkdownView>();
            Assert.IsTrue(condition: view.CopyMarkdownToClipboard());
            CollectionAssert.AreEqual(expected: new[] { "**part** one" }, actual: _clipboard);
        }

        [Test]
        public void NoBackend_ViewShowsThePlainWords()
        {
            CoreAiMarkdownRendererRegistry.Register(renderer: null);
            CoreAiMarkdownView view = new(markdown: "**Hello** `world`");

            Assert.IsFalse(condition: view.IsRenderedAsMarkdown);
            Label plain = view.Q<Label>(className: CoreAiMarkdownView.PlainUssClassName);
            Assert.AreEqual(expected: "Hello world", actual: plain.text);
            Assert.IsFalse(condition: plain.enableRichText);
        }

        [Test]
        public void Streaming_CompleteBlocksRenderOnce_OnlyTheTailIsRenderedAgain()
        {
            FakeMarkdownRenderer backend = new();
            CoreAiMarkdownView view = new(markdown: null, renderer: backend, clock: AdvancingClock());

            view.UpdateStreaming(text: "One.\n\nTwo.\n");
            view.UpdateStreaming(text: "One.\n\nTwo.\n\nThree.\n");
            view.UpdateStreaming(text: "One.\n\nTwo.\n\nThree.\nFour");

            Assert.AreEqual(expected: 1, actual: backend.Rendered.Count(markdown => markdown.Contains(value: "One.")),
                message: "A block that became stable is never rendered again while the answer streams.");
            Assert.AreEqual(expected: "Three.\nFour", actual: backend.Rendered.Last(),
                message: "Only the open tail is re-rendered.");
            Assert.AreEqual(expected: 3,
                actual: view.Query(className: CoreAiMarkdownView.PartUssClassName).ToList().Count);
        }

        [Test]
        public void Streaming_ThrottlesTheTail_AndFlushRendersTheSkippedUpdate()
        {
            double now = 10d;
            FakeMarkdownRenderer backend = new();
            CoreAiMarkdownView view = new(markdown: null, renderer: backend, () => now);

            view.UpdateStreaming(text: "a");
            view.UpdateStreaming(text: "ab");
            Assert.AreEqual(expected: 1, actual: view.StreamingRenderCount,
                message: "An update inside the pause waits.");
            Assert.AreEqual(expected: "ab", actual: view.Markdown,
                message: "Copy and state already see the newest text.");

            view.FlushStreaming();
            Assert.AreEqual(expected: 2, actual: view.StreamingRenderCount);
            Assert.AreEqual(expected: "ab", actual: backend.Rendered.Last());

            now += 1d;
            view.UpdateStreaming(text: "abc");
            Assert.AreEqual(expected: 3, actual: view.StreamingRenderCount,
                message: "After the pause an update renders at once.");
        }

        [Test]
        public void RendererFailure_ShowsPlainText_WithoutThrowing()
        {
            FakeMarkdownRenderer backend = new() { Throw = true };
            CoreAiMarkdownView view = null;

            Assert.DoesNotThrow(() => view = new CoreAiMarkdownView(markdown: "**x** y", renderer: backend));
            Label plain = view.Q<Label>(className: CoreAiMarkdownView.PlainUssClassName);
            Assert.IsNotNull(anObject: plain);
            Assert.AreEqual(expected: "x y", actual: plain.text);
        }

        [Test]
        public void CompletingABubbleTwice_RendersItOnce()
        {
            CoreAiChatMarkdownBubbles bubbles = new(renderer: new FakeMarkdownRenderer(), clock: AdvancingClock());
            VisualElement slot = new();
            Label bubble = new(text: "text");
            slot.Add(child: bubble);

            bubbles.OnStreamingTextChanged(bubble: bubble);
            bubbles.OnStreamingBubbleCompleted(bubble: bubble);
            bubbles.OnStreamingBubbleCompleted(bubble: bubble);

            Assert.AreEqual(expected: 1, actual: slot.Q<CoreAiMarkdownView>().FinishedRenderCount);
            Assert.AreEqual(expected: DisplayStyle.None, actual: bubble.style.display.value);
        }

        [Test]
        public void BubbleWithoutText_NeverGetsAView()
        {
            CoreAiChatMarkdownBubbles bubbles = new(renderer: new FakeMarkdownRenderer(), clock: AdvancingClock());
            VisualElement slot = new();
            Label bubble = new(text: "");
            slot.Add(child: bubble);

            bubbles.OnStreamingBubbleCompleted(bubble: bubble);

            Assert.IsNull(anObject: slot.Q<CoreAiMarkdownView>());
            Assert.AreNotEqual(expected: DisplayStyle.None, actual: bubble.style.display.value);
        }

        [Test]
        public void Overlay_AnswerAndNpcLinesShowPlainText_PlayerLinesVerbatim()
        {
            ChatFeed feed = new();
            ChatFeedLine answer = feed.Add(kind: ChatFeedLineKind.Assistant, speaker: "AI",
                text: "**Done**, see `build`.", now: 0d);
            ChatFeedLine npc = feed.Add(kind: ChatFeedLineKind.System, speaker: "Guard", text: "*waves* Hello",
                now: 0d);
            ChatFeedLine player = feed.Add(kind: ChatFeedLineKind.Player, speaker: "Me", text: "**literally**",
                now: 0d);

            Assert.AreEqual(expected: "Done, see build.", actual: CoreAiChatOverlayView.DisplayText(line: answer));
            Assert.AreEqual(expected: "waves Hello", actual: CoreAiChatOverlayView.DisplayText(line: npc));
            Assert.AreEqual(expected: "**literally**", actual: CoreAiChatOverlayView.DisplayText(line: player));
        }

        private static Func<double> AdvancingClock()
        {
            double now = 0d;
            return () => now += 1d;
        }

        private static CoreAiChatService Service(params LlmStreamChunk[] chunks)
        {
            return new CoreAiChatService(orchestrator: new ScriptedStreamingOrchestrator(chunks: chunks),
                settings: new CoreAISettingsOptions { EnableStreaming = true, LlmRequestTimeoutSeconds = 0f });
        }

        private static PanelContext NewPanel()
        {
            GameObject go = new(name: "CoreAiChatMarkdownBubbles_Test");
            CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
            panel.SetActorIdentityProvider(
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "chat-markdown-test"));
            panel.SetRuntimeOptions(options: new CoreAiChatOptions { RoleId = "SmartChat" });
            // WHY: plain EditMode tests run no MonoBehaviour lifecycle, so the enabled-panel precondition and a
            // panel-less scroll view are modelled directly.
            SetField(panel: panel, name: "_lifecycleActive", value: true);
            ScrollView scroll = new();
            SetField(panel: panel, name: "MessageScroll", value: scroll);
            SetField(panel: panel, name: "ChatContainer", value: scroll);
            return new PanelContext(go: go, panel: panel, scroll: scroll);
        }

        private static void SetField(CoreAiChatPanel panel, string name, object value)
        {
            typeof(CoreAiChatPanel).GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: panel, value: value);
        }

        private readonly struct PanelContext : IDisposable
        {
            public PanelContext(GameObject go, CoreAiChatPanel panel, ScrollView scroll)
            {
                Go = go;
                Panel = panel;
                Scroll = scroll;
            }

            public GameObject Go { get; }

            public CoreAiChatPanel Panel { get; }

            public ScrollView Scroll { get; }

            public void Dispose()
            {
                UnityEngine.Object.DestroyImmediate(obj: Go);
            }
        }

        private sealed class OwnBubblesPanel : CoreAiChatPanel
        {
            protected override VisualElement CreateMessageBubble(string text, bool isUser)
            {
                return base.CreateMessageBubble(text: text, isUser: isUser);
            }
        }

        private sealed class RecordingLinkHandler : ICoreAiMarkdownLinkHandler
        {
            public List<string> Targets { get; } = new();

            public void OnLinkActivated(string target)
            {
                Targets.Add(item: target);
            }
        }

        private sealed class FakeMarkdownRenderer : ICoreAiMarkdownRenderer
        {
            public List<string> Rendered { get; } = new();

            public Action<string> LastLinkCallback { get; private set; }

            public bool Throw { get; set; }

            public StyleSheet StyleSheet => null;

            public VisualElement Render(string markdown, Action<string> linkActivated)
            {
                if (Throw) throw new InvalidOperationException(message: "The fake renderer failed on purpose.");

                Rendered.Add(item: markdown);
                LastLinkCallback = linkActivated;
                VisualElement root = new();
                root.Add(child: new Label(text: markdown));
                return root;
            }
        }

        private sealed class ScriptedStreamingOrchestrator : IAiOrchestrationService
        {
            private readonly Queue<LlmStreamChunk> _chunks;

            public ScriptedStreamingOrchestrator(IEnumerable<LlmStreamChunk> chunks)
            {
                _chunks = new Queue<LlmStreamChunk>(collection: chunks);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                while (_chunks.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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
