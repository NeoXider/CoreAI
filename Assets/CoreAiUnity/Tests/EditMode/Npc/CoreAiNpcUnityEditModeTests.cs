using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.ChatOverlay;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;
using VContainer;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode.Npc
{
    /// <summary>
    /// The Unity layer of the NPC block: the installer (earlier registrations win, a scope without a model still
    /// speaks fallback lines), the chat-feed and bubble sinks behind it, the UI Toolkit bubble view (shown over an
    /// anchor in front of the camera, hidden otherwise), the runtime document, and the entry point hearing the chat.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiNpcUnityEditModeTests
    {
        private SynchronizationContext _previousContext;
        private readonly List<Object> _created = new();

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [Test]
        public void Installer_PostsAnAddressedNpcLine_ToTheChatFeedAndTheBubbleBoard()
        {
            RecordingMessages messages = new();
            ReplyingOrchestrator orchestrator = new(reply: "Fresh bread today.");
            ContainerBuilder builder = new();
            builder.RegisterInstance<IChatOverlayMessages>(instance: messages);
            builder.RegisterInstance<IAiOrchestrationService>(instance: orchestrator);
            builder.RegisterCoreAiNpcServices(settings: new CoreAiNpcSettings());

            using (IObjectResolver container = builder.Build())
            {
                INpcDirector director = container.Resolve<INpcDirector>();
                director.Add(definition: Bob());
                director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, any bread?"));

                CollectionAssert.AreEqual(expected: new[] { "Bob|Fresh bread today." }, actual: messages.Lines);
                NpcSpeechBubbleBoard board = container.Resolve<NpcSpeechBubbleBoard>();
                Assert.IsTrue(condition: board.TryGet(npcId: "bob", bubble: out NpcSpeechBubble bubble));
                Assert.AreEqual(expected: "Fresh bread today.", actual: bubble.Text);
                Assert.AreEqual(expected: BuiltInAgentRoleIds.AiNpc, actual: orchestrator.Requests[index: 0].RoleId);
            }
        }

        [Test]
        public void Installer_EarlierRegistrationsWin()
        {
            RecordingSink sink = new();
            AlwaysNobody arbiter = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<INpcSpeechSink>(instance: sink);
            builder.RegisterInstance<INpcAddressArbiter>(instance: arbiter);
            builder.RegisterInstance<IAiOrchestrationService>(instance: new ReplyingOrchestrator(reply: "Hi."));
            builder.RegisterCoreAiNpcServices(settings: new CoreAiNpcSettings());

            using (IObjectResolver container = builder.Build())
            {
                INpcDirector director = container.Resolve<INpcDirector>();
                director.Add(definition: Bob());
                NpcHearResult heard =
                    director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?"));
                director.Ask(npcId: "bob",
                    line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "direct"));

                Assert.AreSame(expected: sink, actual: container.Resolve<INpcSpeechSink>());
                Assert.AreEqual(expected: 1, actual: arbiter.Calls,
                    message: "The replaced arbiter decided the heard line.");
                Assert.IsFalse(condition: heard.IsTaken);
                CollectionAssert.AreEqual(expected: new[] { "bob:Hi." }, actual: sink.Completed,
                    message: "The replaced sink got the line.");
            }
        }

        [Test]
        public void Installer_WithoutAModelPipeline_NpcsSpeakTheirFallbackLines()
        {
            RecordingSink sink = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<INpcSpeechSink>(instance: sink);
            builder.RegisterCoreAiNpcServices(settings: new CoreAiNpcSettings());

            using (IObjectResolver container = builder.Build())
            {
                INpcDirector director = container.Resolve<INpcDirector>();
                NpcAgentDefinition bob = Bob();
                bob.Persona.FallbackLines = new[] { "Not now, the wheat needs me." };
                director.Add(definition: bob);
                director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?"));

                CollectionAssert.AreEqual(expected: new[] { "bob:Not now, the wheat needs me." },
                    actual: sink.Completed);
            }
        }

        [Test]
        public void Installer_Disabled_RegistersNothing()
        {
            ContainerBuilder builder = new();
            builder.RegisterCoreAiNpcs(settings: new CoreAiNpcSettings { Enabled = false });

            using (IObjectResolver container = builder.Build())
            {
                Assert.IsNull(anObject: container.ResolveOrDefault<INpcDirector>());
                Assert.IsNull(anObject: container.ResolveOrDefault<CoreAiNpcEntryPoint>());
            }
        }

        [Test]
        public void BubbleView_ShowsABubbleOverAnAnchorInFrontOfTheCamera_AndHidesItOtherwise()
        {
            ManualClock clock = new();
            NpcSpeechBubbleBoard board = new(options: null, clock: clock);
            NpcSpeechAnchorRegistry anchors = new();
            NpcPosition anchor = new(x: 0d, y: 2d, z: 10d);
            anchors.Register(npcId: "bob", () => anchor);
            NpcSpeechBubbleView view = new(board: board, anchors: anchors, maxDistance: 40f);
            Camera camera = CreateCamera();
            NpcSpeech speech = new(npcId: "bob", npcName: "Bob", speakerId: "p1", speakerName: "Steve", turnId: 1,
                originTag: "");

            board.SpeechStarted(speech: speech);
            view.Render(camera: camera);
            Assert.IsTrue(condition: view.TryGetElement(npcId: "bob", element: out VisualElement element));
            Assert.AreEqual(expected: 1, actual: view.VisibleCount);
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: element.style.display.value);
            Assert.IsTrue(condition: element.ClassListContains(cls: NpcSpeechBubbleView.ThinkingClass));
            Assert.AreEqual(expected: "Bob", actual: element.Q<Label>(className: NpcSpeechBubbleView.NameClass).text);

            board.SpeechGrew(speech: speech, textSoFar: "Fresh bread");
            view.Render(camera: camera);
            Assert.IsFalse(condition: element.ClassListContains(cls: NpcSpeechBubbleView.ThinkingClass));
            Assert.AreEqual(expected: "Fresh bread",
                actual: element.Q<Label>(className: NpcSpeechBubbleView.TextClass).text);

            anchor = new NpcPosition(x: 0d, y: 2d, z: -10d);
            view.Render(camera: camera);
            Assert.AreEqual(expected: DisplayStyle.None, actual: element.style.display.value,
                message: "Behind the camera: hidden.");

            anchor = new NpcPosition(x: 0d, y: 2d, z: 100d);
            view.Render(camera: camera);
            Assert.AreEqual(expected: 0, actual: view.VisibleCount, message: "Beyond the distance limit: hidden.");

            anchor = new NpcPosition(x: 0d, y: 2d, z: 10d);
            view.Render(camera: null);
            Assert.AreEqual(expected: 0, actual: view.VisibleCount, message: "No camera: hidden.");

            anchors.Unregister(npcId: "bob");
            view.Render(camera: camera);
            Assert.AreEqual(expected: 0, actual: view.VisibleCount, message: "No anchor: hidden.");
        }

        [Test]
        public void BubbleView_MarksAFallbackLine_AndHidesAFinishedLineAfterItsHoldTime()
        {
            ManualClock clock = new() { Now = 5d };
            NpcSpeechBubbleBoard board =
                new(options: new NpcSpeechBubbleOptions { MinHoldSeconds = 1d, HoldSecondsPerCharacter = 0d },
                    clock: clock);
            NpcSpeechAnchorRegistry anchors = new();
            anchors.Register(npcId: "bob", () => new NpcPosition(x: 0d, y: 0d, z: 5d));
            NpcSpeechBubbleView view = new(board: board, anchors: anchors);
            Camera camera = CreateCamera();
            NpcSpeech speech = new(npcId: "bob", npcName: "Bob", speakerId: "p1", speakerName: "Steve", turnId: 1,
                originTag: "");

            board.SpeechStarted(speech: speech);
            board.SpeechCompleted(speech: speech, text: "Ask me later.", isFallback: true);
            view.Render(camera: camera);
            view.TryGetElement(npcId: "bob", element: out VisualElement element);
            Assert.IsTrue(condition: element.ClassListContains(cls: NpcSpeechBubbleView.FallbackClass));
            Assert.AreEqual(expected: 1, actual: view.VisibleCount);

            clock.Now = 6.5d;
            board.Tick();
            view.Render(camera: camera);
            Assert.AreEqual(expected: 0, actual: view.VisibleCount);
        }

        [Test]
        public void BubbleView_AttachesToAndDetachesFromItsHost()
        {
            NpcSpeechBubbleView view = new(board: new NpcSpeechBubbleBoard(), anchors: new NpcSpeechAnchorRegistry());
            VisualElement host = new();

            view.Attach(host: host);
            Assert.AreSame(expected: host, actual: view.Root.parent);
            view.Detach();
            Assert.IsNull(anObject: view.Root.parent);
        }

        [Test]
        public void Surface_GivesThePanelItMakes_TheDefaultRuntimeTheme()
        {
            NpcSpeechBubbleSurface surface = NpcSpeechBubbleSurface.Create(settings: new CoreAiNpcSettings());
            _created.Add(item: GameObject.Find(name: NpcSpeechBubbleSurface.GameObjectName));
            ThemeStyleSheet theme =
                Resources.Load<ThemeStyleSheet>(path: CoreAiChatOverlaySettings.DefaultThemeResourcePath);

            Assert.IsNotNull(anObject: theme, message: "the runtime theme ships in Resources");
            Assert.AreSame(expected: theme, actual: surface.Panel.themeStyleSheet,
                message: "a panel with a theme logs no 'No Theme Style Sheet set' warning");
            surface.Dispose();
        }

        [Test]
        public void Surface_KeepsAGamesOwnPanelSettingsAsTheyAre_NegativeTwin()
        {
            // WHY a theme of the game's own: the Editor fills a theme-less panel with the project's first runtime
            // theme when a document uses it, so "still null" would test the Editor, not the surface.
            ThemeStyleSheet gameTheme = ScriptableObject.CreateInstance<ThemeStyleSheet>();
            PanelSettings own = ScriptableObject.CreateInstance<PanelSettings>();
            own.themeStyleSheet = gameTheme;
            _created.Add(item: own);
            _created.Add(item: gameTheme);
            NpcSpeechBubbleSurface surface =
                NpcSpeechBubbleSurface.Create(settings: new CoreAiNpcSettings { PanelSettings = own });
            _created.Add(item: GameObject.Find(name: NpcSpeechBubbleSurface.GameObjectName));

            Assert.AreSame(expected: own, actual: surface.Panel, message: "the game's panel is used");
            Assert.AreSame(expected: gameTheme, actual: own.themeStyleSheet,
                message: "and the surface does not restyle it");
            surface.Dispose();
        }

        [Test]
        public void Surface_CreatesARuntimeDocument_AndDisposeDestroysIt()
        {
            NpcSpeechBubbleSurface surface = NpcSpeechBubbleSurface.Create(settings: new CoreAiNpcSettings());
            GameObject created = GameObject.Find(name: NpcSpeechBubbleSurface.GameObjectName);
            _created.Add(item: created);

            Assert.IsNotNull(anObject: created);
            Assert.IsNotNull(anObject: created.GetComponent<PanelRenderer>());
            Assert.IsNotNull(anObject: created.GetComponent<PanelRenderer>().panelSettings);
            surface.Dispose();
            Assert.IsTrue(condition: created == null, message: "Dispose destroys the document it created.");
        }

        [Test]
        public void EntryPoint_LetsNpcsHearThePlayersChatLine_AndTicksTheDirector()
        {
            RecordingSink sink = new();
            ReplyingOrchestrator orchestrator = new(reply: "Hello, Steve.");
            NpcDirector director = new(orchestrator: orchestrator, sink: sink, options: new NpcDirectorOptions(),
                clock: new ManualClock());
            director.Add(definition: Bob());
            NpcSpeechBubbleBoard board = new();
            ChatOverlayController overlay = new(options: new ChatOverlayOptions(), view: new SilentView(),
                sender: new IdleSender(),
                commands: new ChatCommandRegistry(),
                agents: new ChatAgentSelector(initialRoleId: BuiltInAgentRoleIds.SmartChat), clock: new ChatClock());
            CoreAiNpcSettings settings = new() { ShowBubbles = false, PlayerName = "Steve" };
            using CoreAiNpcEntryPoint entry = new(director: director, board: board,
                view: new NpcSpeechBubbleView(board: board, anchors: null), settings: settings,
                overlay: overlay);

            entry.Start();
            overlay.Submit(text: "Bob, good morning!");
            entry.Tick();

            Assert.IsNotNull(anObject: entry.Hearing);
            Assert.AreEqual(expected: "Steve: Bob, good morning!", actual: orchestrator.Requests[index: 0].Hint);
            CollectionAssert.AreEqual(expected: new[] { "bob:Hello, Steve." }, actual: sink.Completed);
            overlay.Dispose();
            director.Dispose();
        }

        private Camera CreateCamera()
        {
            GameObject gameObject = new(name: "NpcBubbleTestCamera");
            _created.Add(item: gameObject);
            Camera camera = gameObject.AddComponent<Camera>();
            camera.transform.position = Vector3.zero;
            camera.transform.rotation = Quaternion.identity;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 1000f;
            return camera;
        }

        private static NpcAgentDefinition Bob()
        {
            return new NpcAgentDefinition
            {
                Persona = new NpcPersona { Id = "bob", DisplayName = "Bob" },
                Budget = new NpcBudget { CooldownSeconds = 0d }
            };
        }

        private sealed class ManualClock : INpcClock
        {
            public double Now;

            public double NowSeconds => Now;
        }

        private sealed class RecordingMessages : IChatOverlayMessages
        {
            public readonly List<string> Lines = new();

            public void PostSystemMessage(string text)
            {
                Lines.Add(item: "|" + text);
            }

            public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System)
            {
                Lines.Add(item: speaker + "|" + text);
            }
        }

        private sealed class RecordingSink : INpcSpeechSink
        {
            public readonly List<string> Completed = new();

            public void SpeechStarted(NpcSpeech speech)
            {
            }

            public void SpeechGrew(NpcSpeech speech, string textSoFar)
            {
            }

            public void SpeechCompleted(NpcSpeech speech, string text, bool isFallback)
            {
                Completed.Add(item: speech.NpcId + ":" + text);
            }

            public void SpeechCancelled(NpcSpeech speech)
            {
            }
        }

        private sealed class AlwaysNobody : INpcAddressArbiter
        {
            public int Calls;

            public NpcAddressDecision Decide(NpcHeardLine line, IReadOnlyList<NpcAddressCandidate> candidates,
                double nowSeconds, INpcLineOfSight lineOfSight)
            {
                Calls++;
                return NpcAddressDecision.Ignored(reason: NpcIgnoreReason.NotAddressed);
            }
        }

        private sealed class ReplyingOrchestrator : IAiOrchestrationService
        {
            private readonly string _reply;

            public ReplyingOrchestrator(string reply)
            {
                _reply = reply;
            }

            public readonly List<AiTaskRequest> Requests = new();

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Requests.Add(item: task);
                return Task.FromResult(result: _reply);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: task);
                await Task.CompletedTask;
                yield return new LlmStreamChunk { Text = _reply };
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class ChatClock : IChatOverlayClock
        {
            public double NowSeconds => 0d;
        }

        private sealed class SilentView : IChatOverlayView
        {
            public event Action<string> Submitted
            {
                add { }
                remove { }
            }

            public event Action CloseRequested
            {
                add { }
                remove { }
            }

            public void SetInputOpen(bool open, string prefill)
            {
            }

            public void AddLine(ChatFeedLine line)
            {
            }

            public void UpdateLine(ChatFeedLine line)
            {
            }

            public void RemoveLine(ChatFeedLine line)
            {
            }

            public void SetLineVisible(ChatFeedLine line, bool visible)
            {
            }

            public void SetStatus(AgentStatusKind kind, string text)
            {
            }
        }

        private sealed class IdleSender : IChatOverlayTurnSender, IChatOverlayTurn
        {
            public bool IsAvailable => true;

            public IChatOverlayTurn Send(ChatOverlayTurnRequest request, IChatOverlayTurnObserver observer)
            {
                return this;
            }

            public void StopAgent(string roleId)
            {
            }

            public void Cancel()
            {
            }
        }
    }
}
