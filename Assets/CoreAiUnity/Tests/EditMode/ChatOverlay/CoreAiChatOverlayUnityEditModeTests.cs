using System.Collections.Generic;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using VContainer;
#if ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)
using UnityEngine.InputSystem;
#endif

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The Unity layer of the in-world chat: the installer lets earlier registrations win, the key polling opens
    /// and closes the input (and lets keys through while closed), the UI Toolkit view's key handling and tree,
    /// the runtime document, and the default sender over <see cref="CoreAiChatService"/>.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatOverlayUnityEditModeTests
    {
        private sealed class FakeKeyboard : IChatOverlayKeyboard
        {
            public readonly HashSet<KeyCode> Pressed = new();

            public bool IsModifierHeld { get; set; }

            public bool WasPressedThisFrame(KeyCode key)
            {
                return Pressed.Contains(item: key);
            }
        }

        private sealed class FixedGate : IChatOverlayOpenGate
        {
            public bool Allowed { get; set; } = true;

            public bool IsOpenAllowed()
            {
                return Allowed;
            }
        }

        private sealed class RecordingObserver : IChatOverlayTurnObserver
        {
            public readonly List<string> Texts = new();
            public readonly TaskCompletionSource<bool> Ended = new();
            public ChatOverlayTurnFailure? Failure;

            public void OnChunk(LlmStreamChunk chunk)
            {
                if (!string.IsNullOrEmpty(value: chunk.Text)) Texts.Add(item: chunk.Text);
            }

            public void OnCompleted()
            {
                Ended.TrySetResult(result: true);
            }

            public void OnFailed(ChatOverlayTurnFailure failure)
            {
                Failure = failure;
                Ended.TrySetResult(result: false);
            }
        }

        private sealed class ScriptedOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            public readonly List<AiTaskRequest> Requests = new();

            public bool WaitForCancellation { get; set; }
            public Action<AiTaskRequest> OnRequest { get; set; }
            public LlmCompletionResult BufferedResult { get; set; }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Requests.Add(item: task);
                return Task.FromResult(result: "buffered answer");
            }

            public async Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: task);
                OnRequest?.Invoke(obj: task);
                if (WaitForCancellation)
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                return BufferedResult ?? new LlmCompletionResult { Ok = true, Content = "buffered answer" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: task);
                OnRequest?.Invoke(obj: task);
                if (WaitForCancellation)
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);

                yield return new LlmStreamChunk { Text = "Hel" };
                yield return new LlmStreamChunk { Text = "lo" };
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private static CoreAiChatService ServiceOver(ScriptedOrchestrator orchestrator, bool streaming,
            AgentMemoryPolicy policy = null)
        {
            CoreAISettingsOptions settings = new() { EnableStreaming = streaming, LlmRequestTimeoutSeconds = 0f };
            return new CoreAiChatService(orchestrator: orchestrator, memoryPolicy: policy, settings: settings,
                memoryStore: null, logger: null, llmClient: null, cameraService: null,
                actorIdentityProvider: CoreServicesInstaller.DefaultLocalHostIdentityProvider, scopeProvider: null);
        }

        private static async Task<bool> WaitFor(Task<bool> ended)
        {
            Task finished = await Task.WhenAny(ended, Task.Delay(millisecondsDelay: 10000));
            Assert.AreSame(expected: ended, actual: finished, message: "the turn did not end within 10 s");
            return await ended;
        }

        private static (CoreAiChatOverlayEntryPoint EntryPoint, ChatOverlayController Controller,
            CoreAiChatOverlayView View) CreateEntryPoint(FakeKeyboard keyboard, IChatOverlayOpenGate gate,
                CoreAiChatOverlaySettings settings = null)
        {
            CoreAiChatOverlaySettings resolved = settings ?? new CoreAiChatOverlaySettings();
            resolved.HostElement = new VisualElement();
            ChatOverlayOptions options = resolved.ResolveOptions();
            CoreAiChatOverlayView view = new(settings: resolved, options: options);
            ChatAgentSelector agents = new(initialRoleId: BuiltInAgentRoleIds.SmartChat);
            ChatOverlayController controller = new(options: options, view: view, sender: new ScriptedTurnSender(),
                commands: new ChatCommandRegistry(),
                agents: agents, clock: new ManualChatClock());
            CoreAiChatOverlayEntryPoint entryPoint =
                new(controller: controller, view: view, keyboard: keyboard, settings: resolved, agents: agents,
                    models: null, gate: gate);
            entryPoint.Start();
            return (entryPoint, controller, view);
        }

        [Test]
        public void Installer_EarlierRegistrationsWin_AndTheControllerServesEveryPort()
        {
            FakeChatOverlayView view = new();
            ScriptedTurnSender sender = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<IChatOverlayView>(instance: view);
            builder.RegisterInstance<IChatOverlayTurnSender>(instance: sender);
            builder.RegisterCoreAiChatOverlayServices(settings: new CoreAiChatOverlaySettings
                { RoleId = "Agent" });

            using (IObjectResolver container = builder.Build())
            {
                ChatOverlayController controller = container.Resolve<ChatOverlayController>();
                Assert.AreSame(expected: controller, actual: container.Resolve<IChatOverlayInputState>());
                Assert.AreSame(expected: controller, actual: container.Resolve<IChatOverlayMessages>());
                Assert.AreSame(expected: controller, actual: container.Resolve<IChatTurnControl>());
                Assert.AreEqual(expected: "Agent", actual: container.Resolve<IChatAgentSelector>().ActiveRoleId);

                container.Resolve<IChatOverlayMessages>().PostMessage(speaker: "Guard", text: "Halt!");
                controller.Submit(text: "hello");

                Assert.AreEqual(expected: "Halt!", actual: view.Added[index: 0].Text,
                    message: "the replaced view renders the feed");
                Assert.AreEqual(expected: 1, actual: sender.Requests.Count,
                    message: "the replaced sender receives the turn");
                Assert.AreEqual(expected: "Agent", actual: sender.Requests[index: 0].RoleId);
            }
        }

        [Test]
        public void Installer_Disabled_RegistersNothing()
        {
            ContainerBuilder builder = new();

            builder.RegisterCoreAiChatOverlay(settings: new CoreAiChatOverlaySettings { Enabled = false });

            Assert.IsFalse(condition: builder.Exists(type: typeof(ChatOverlayController)));
            Assert.IsFalse(condition: builder.Exists(type: typeof(IChatCommandRegistry), includeInterfaceTypes: true));
            Assert.IsFalse(condition: builder.Exists(type: typeof(CoreAiChatOverlayEntryPoint)));
        }

        [Test]
        public void Installer_WithoutAnLlmPipeline_GivesAnUnavailableSender()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<IChatOverlayView>(instance: new FakeChatOverlayView());
            builder.RegisterCoreAiChatOverlayServices();

            using (IObjectResolver container = builder.Build())
            {
                IChatOverlayTurnSender sender = container.Resolve<IChatOverlayTurnSender>();
                Assert.IsInstanceOf<CoreAiChatServiceTurnSender>(actual: sender);
                Assert.IsFalse(condition: sender.IsAvailable);
            }
        }

        [Test]
        public void Settings_SerializedFieldsApplyOverTheCodeOptions_ButEmptyOnesKeepThem()
        {
            CoreAiChatOverlaySettings settings = new() { FadeDelaySeconds = 4f };
            settings.Options.RoleId = "Builder";
            settings.Options.FadeDelaySeconds = 99d;
            settings.Options.UnknownCommandFormat = "No such command.";

            ChatOverlayOptions resolved = settings.ResolveOptions();

            Assert.AreEqual(expected: "Builder", actual: resolved.RoleId,
                message: "an empty serialized role keeps the code one");
            Assert.AreEqual(expected: 4d, actual: resolved.FadeDelaySeconds);
            Assert.AreEqual(expected: "No such command.", actual: resolved.UnknownCommandFormat);
            Assert.AreNotSame(expected: settings.Options, actual: resolved);
            settings.RoleId = BuiltInAgentRoleIds.Agent;
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: settings.ResolveOptions().RoleId);
        }

        [Test]
        public void KnownRoles_DefaultsToAgentAndAcceptsOnlyExplicitCustomRoles()
        {
            AgentMemoryPolicy policy = new();
            policy.ConfigureRole(roleId: "Mayor", useMemoryTool: false);

            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent },
                actual: CoreAiChatOverlayInstaller.KnownRoles(policy: policy));
            policy.SetPlayerChatRoleOffered(roleId: "Mayor", offered: true);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent, "Mayor" },
                actual: CoreAiChatOverlayInstaller.KnownRoles(policy: policy));
            policy.SetPlayerChatRoleOffered(roleId: "Mayor", offered: false);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent },
                actual: CoreAiChatOverlayInstaller.KnownRoles(policy: policy));
        }

        [Test]
        public void Keys_OpenChatAndCommand_FromTheConfiguredKeys()
        {
            FakeKeyboard keyboard = new();
            (CoreAiChatOverlayEntryPoint entryPoint, ChatOverlayController controller, CoreAiChatOverlayView view) =
                CreateEntryPoint(keyboard: keyboard, gate: null);

            keyboard.Pressed.Add(item: KeyCode.T);
            entryPoint.PollKeys(frame: 1);
            Assert.IsTrue(condition: controller.IsInputOpen);
            Assert.AreEqual(expected: "", actual: view.Input.value);

            keyboard.Pressed.Clear();
            keyboard.Pressed.Add(item: KeyCode.Escape);
            entryPoint.PollKeys(frame: 2);
            Assert.IsFalse(condition: controller.IsInputVisible, message: "Escape closes the input");
            controller.Tick();
            Assert.IsFalse(condition: controller.IsInputOpen);

            keyboard.Pressed.Clear();
            keyboard.Pressed.Add(item: KeyCode.Slash);
            entryPoint.PollKeys(frame: 3);
            Assert.IsTrue(condition: controller.IsInputOpen);
            Assert.AreEqual(expected: "/", actual: view.Input.value, message: "the slash key pre-fills the prefix");

            entryPoint.Dispose();
            controller.Dispose();
        }

        [Test]
        public void Keys_EnterOpensTheInput_ButNotInTheFrameItClosed()
        {
            FakeKeyboard keyboard = new();
            (CoreAiChatOverlayEntryPoint entryPoint, ChatOverlayController controller, _) =
                CreateEntryPoint(keyboard: keyboard, gate: null);
            keyboard.Pressed.Add(item: KeyCode.Return);
            entryPoint.PollKeys(frame: 1);
            Assert.IsTrue(condition: controller.IsInputOpen);

            controller.Submit(text: "");
            entryPoint.PollKeys(frame: 2);

            Assert.IsFalse(condition: controller.IsInputVisible,
                message: "the Enter that closed the input does not reopen it");
            controller.Tick();
            entryPoint.PollKeys(frame: 3);
            Assert.IsTrue(condition: controller.IsInputVisible, message: "a later Enter opens it again");

            entryPoint.Dispose();
            controller.Dispose();
        }

        [Test]
        public void Keys_WhileClosed_WithoutAnOpenKey_PassThrough()
        {
            FakeKeyboard keyboard = new();
            (CoreAiChatOverlayEntryPoint entryPoint, ChatOverlayController controller, CoreAiChatOverlayView view) =
                CreateEntryPoint(keyboard: keyboard, gate: null);
            keyboard.Pressed.Add(item: KeyCode.W);
            keyboard.Pressed.Add(item: KeyCode.Space);
            keyboard.Pressed.Add(item: KeyCode.Escape);

            entryPoint.PollKeys(frame: 1);

            Assert.IsFalse(condition: controller.IsInputOpen, message: "game keys do not open or block anything");
            Assert.IsFalse(condition: view.HandleInputKey(keyCode: KeyCode.W, character: 'w', frame: 1),
                message: "a closed input consumes no key");

            entryPoint.Dispose();
            controller.Dispose();
        }

        [Test]
        public void Keys_IgnoredWithModifiers_OrWhenTheGateRefuses()
        {
            FakeKeyboard keyboard = new();
            FixedGate gate = new() { Allowed = false };
            (CoreAiChatOverlayEntryPoint entryPoint, ChatOverlayController controller, _) =
                CreateEntryPoint(keyboard: keyboard, gate: gate);
            keyboard.Pressed.Add(item: KeyCode.T);

            entryPoint.PollKeys(frame: 1);
            Assert.IsFalse(condition: controller.IsInputOpen, message: "another text field owns the keyboard");

            gate.Allowed = true;
            keyboard.IsModifierHeld = true;
            entryPoint.PollKeys(frame: 2);
            Assert.IsFalse(condition: controller.IsInputOpen, message: "Ctrl+T is not chat");

            keyboard.IsModifierHeld = false;
            entryPoint.PollKeys(frame: 3);
            Assert.IsTrue(condition: controller.IsInputOpen);

            entryPoint.Dispose();
            controller.Dispose();
        }

        [Test]
        public void Keys_WhileOpen_TypingDoesNotReopenOrClose()
        {
            FakeKeyboard keyboard = new();
            (CoreAiChatOverlayEntryPoint entryPoint, ChatOverlayController controller, CoreAiChatOverlayView view) =
                CreateEntryPoint(keyboard: keyboard, gate: null);
            controller.OpenInput(prefill: "tower");
            keyboard.Pressed.Add(item: KeyCode.T);
            keyboard.Pressed.Add(item: KeyCode.Slash);

            entryPoint.PollKeys(frame: 5);

            Assert.IsTrue(condition: controller.IsInputVisible);
            Assert.AreEqual(expected: "tower", actual: view.Input.value,
                message: "an open key typed into the field changes nothing");

            entryPoint.Dispose();
            controller.Dispose();
        }

        [Test]
        public void View_SwallowsTheOpeningKeystroke_OnlyInItsFrame()
        {
            CoreAiChatOverlayView view = new();
            view.SetInputOpen(open: true, prefill: "");
            view.SuppressOpeningKey(key: KeyCode.T, frame: 10);

            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.T, character: '\0', frame: 10));
            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.None, character: 't', frame: 11));
            Assert.IsFalse(condition: view.HandleInputKey(keyCode: KeyCode.None, character: 't', frame: 12),
                message: "a later t is typing");
        }

        [Test]
        public void View_SwallowsTheOpeningKeystroke_OnAnotherKeyboardLayout()
        {
            const char cyrillicOnTheTKey = 'е';
            CoreAiChatOverlayView view = new();
            view.SetInputOpen(open: true, prefill: "");
            view.SuppressOpeningKey(key: KeyCode.T, frame: 10);

            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.T, character: '\0', frame: 10));
            Assert.IsTrue(
                condition: view.HandleInputKey(keyCode: KeyCode.None, character: cyrillicOnTheTKey, frame: 11),
                message: "the opening key's own character, as a Russian layout types it");
            Assert.IsFalse(
                condition: view.HandleInputKey(keyCode: KeyCode.None, character: cyrillicOnTheTKey, frame: 11),
                message: "the next one is typing");

            view.SuppressOpeningKey(key: KeyCode.Slash, frame: 20);
            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.None, character: '.', frame: 20),
                message: "the slash key types a full stop there");
            Assert.IsFalse(condition: view.HandleInputKey(keyCode: KeyCode.None, character: 'a', frame: 20),
                message: "typing after it reaches the field");
        }

        [Test]
        public void View_OpenedByAKeyWithoutACharacter_SwallowsNoTyping()
        {
            CoreAiChatOverlayView view = new();
            view.SetInputOpen(open: true, prefill: "");
            view.SuppressOpeningKey(key: KeyCode.F1, frame: 10);

            Assert.IsFalse(condition: view.HandleInputKey(keyCode: KeyCode.None, character: 'a', frame: 10));
        }

        [Test]
        public void View_DefaultStyle_ShowsAWhiteCaretOnTheDarkField()
        {
            CoreAiChatOverlayView view = new();

            Assert.AreEqual(expected: Color.white, actual: view.Input.textSelection.cursorColor);
            Assert.Greater(arg1: view.Input.textSelection.selectionColor.a, arg2: 0f);
        }

        [Test]
        public void View_EnterSubmitsTheText_EscapeRequestsClose()
        {
            CoreAiChatOverlayView view = new();
            List<string> submitted = new();
            int closes = 0;
            view.Submitted += submitted.Add;
            view.CloseRequested += () => closes++;
            view.SetInputOpen(open: true, prefill: "/agent Agent");

            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.Return, character: '\0', frame: 1));
            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.None, character: '\n', frame: 1),
                message: "the character twin of the same Enter");
            Assert.IsTrue(condition: view.HandleInputKey(keyCode: KeyCode.Escape, character: '\0', frame: 2));
            Assert.IsFalse(condition: view.HandleInputKey(keyCode: KeyCode.A, character: 'a', frame: 2),
                message: "ordinary typing goes to the field");

            CollectionAssert.AreEqual(expected: new[] { "/agent Agent" }, actual: submitted,
                message: "one Enter submits once");
            Assert.AreEqual(expected: 1, actual: closes);
        }

        [Test]
        public void View_InputOpenAndClose_TogglesTheFieldAndThePointer()
        {
            CoreAiChatOverlayView view = new();
            Assert.AreEqual(expected: DisplayStyle.None, actual: view.Input.style.display.value);
            Assert.AreEqual(expected: PickingMode.Ignore, actual: view.Feed.pickingMode,
                message: "a closed overlay never takes the pointer");

            view.SetInputOpen(open: true, prefill: "/");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: view.Input.style.display.value);
            Assert.AreEqual(expected: "/", actual: view.Input.value);
            Assert.AreEqual(expected: PickingMode.Position, actual: view.Feed.pickingMode,
                message: "the wheel scrolls while open");
            Assert.IsTrue(condition: view.Root.ClassListContains(cls: CoreAiChatOverlayView.OpenClassName));

            view.SetInputOpen(open: false, prefill: "");
            Assert.AreEqual(expected: DisplayStyle.None, actual: view.Input.style.display.value);
            Assert.AreEqual(expected: "", actual: view.Input.value);
            Assert.AreEqual(expected: PickingMode.Ignore, actual: view.Feed.pickingMode);
        }

        [Test]
        public void View_RendersLines_FadesThem_AndShowsTheStatus()
        {
            CoreAiChatOverlayView view = new();
            ChatFeed feed = new();
            feed.LineAdded += view.AddLine;
            feed.LineChanged += view.UpdateLine;
            feed.LineRemoved += view.RemoveLine;

            ChatFeedLine line = feed.BeginStreaming(kind: ChatFeedLineKind.Assistant, speaker: "AI", now: 0d);
            feed.Append(line: line, text: "Hello", now: 0d);
            Assert.AreEqual(expected: "Hello", actual: view.GetLineText(lineId: line.Id));
            Assert.IsTrue(condition: view.IsLineShown(lineId: line.Id));

            view.SetLineVisible(line: line, visible: false);
            Assert.IsFalse(condition: view.IsLineShown(lineId: line.Id));

            view.SetStatus(kind: AgentStatusKind.RunningTool, text: "running execute_lua");
            Assert.AreEqual(expected: DisplayStyle.Flex, actual: view.StatusLabel.style.display.value);
            Assert.AreEqual(expected: "running execute_lua", actual: view.StatusLabel.text);
            view.SetStatus(kind: AgentStatusKind.Idle, text: "");
            Assert.AreEqual(expected: DisplayStyle.None, actual: view.StatusLabel.style.display.value);

            feed.Clear();
            Assert.AreEqual(expected: 0, actual: view.LineCount);
        }

        [Test]
        public void View_AttachDetach_MovesTheTreeWithoutStackingIt()
        {
            CoreAiChatOverlayView view = new();
            VisualElement first = new();
            VisualElement second = new();

            view.Attach(host: first);
            view.Attach(host: first);
            Assert.AreEqual(expected: 1, actual: first.childCount);

            view.Attach(host: second);
            Assert.AreEqual(expected: 0, actual: first.childCount);
            Assert.AreSame(expected: second, actual: view.Root.parent);

            view.Detach();
            Assert.IsNull(anObject: view.Root.parent);
            Assert.IsNull(anObject: view.Host);
        }

        [UnityTest]
        public System.Collections.IEnumerator Surface_CreatesADocumentOnARuntimePanel_AndDisposeRemovesIt()
        {
            yield return null;
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                // WHY: PanelRenderer delivers its root through the UI reload callback, which needs a graphics
                // device; -nographics batch runs never get that callback, so Surface.Root stays null.
                Assert.Ignore(message: "A PanelRenderer root needs a graphics device; run without -nographics.");

            CoreAiChatOverlaySurface surface = CoreAiChatOverlaySurface.Create(settings: new CoreAiChatOverlaySettings
            {
                SortingOrder = 77
            });
            // WHY: the root arrives through the reload callback after activation, within a few editor updates.
            for (int frame = 0; frame < 30 && surface.Root == null; frame++) yield return null;
            try
            {
                Component host = surface.Renderer;
                PanelSettings settings = surface.Renderer.panelSettings;
                Assert.IsNotNull(anObject: host);
                Assert.IsTrue(condition: surface.OwnsPanelSettings);
                Assert.AreEqual(expected: PanelScaleMode.ScaleWithScreenSize, actual: settings.scaleMode);
                Assert.AreEqual(expected: 77f, actual: settings.sortingOrder);
                Assert.IsNotNull(anObject: surface.Root);
            }
            finally
            {
                GameObject gameObject = surface.Renderer.gameObject;
                surface.Dispose();
                Assert.IsTrue(condition: gameObject == null, message: "the panel GameObject is destroyed");
                Assert.IsNull(anObject: surface.Root);
            }
        }

        [Test]
        public void Hotkeys_CharacterFor_CoversTheDefaultKeys()
        {
            Assert.AreEqual(expected: 't', actual: ChatOverlayHotkeys.CharacterFor(key: KeyCode.T));
            Assert.AreEqual(expected: '/', actual: ChatOverlayHotkeys.CharacterFor(key: KeyCode.Slash));
            Assert.AreEqual(expected: '\n', actual: ChatOverlayHotkeys.CharacterFor(key: KeyCode.Return));
            Assert.AreEqual(expected: '1', actual: ChatOverlayHotkeys.CharacterFor(key: KeyCode.Alpha1));
            Assert.AreEqual(expected: '\0', actual: ChatOverlayHotkeys.CharacterFor(key: KeyCode.F5));
        }

#if ENABLE_INPUT_SYSTEM && (COREAI_HAS_INPUT_SYSTEM || UNITY_6000_7_OR_NEWER)
        [Test]
        public void Hotkeys_MapLegacyKeysToInputSystemKeys()
        {
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.T, out Key t));
            Assert.AreEqual(Key.T, t);
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.Return, out Key enter));
            Assert.AreEqual(Key.Enter, enter);
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.KeypadEnter, out Key numpadEnter));
            Assert.AreEqual(Key.NumpadEnter, numpadEnter);
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.Slash, out Key slash));
            Assert.AreEqual(Key.Slash, slash);
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.Alpha0, out Key zero));
            Assert.AreEqual(Key.Digit0, zero);
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.Alpha7, out Key seven));
            Assert.AreEqual(Key.Digit7, seven);
            Assert.IsTrue(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.BackQuote, out Key backquote));
            Assert.AreEqual(Key.Backquote, backquote);
            Assert.IsFalse(ChatOverlayHotkeys.TryMapToInputSystemKey(KeyCode.None, out _));
        }
#endif

        [Test]
        public void Sender_UsesTheServiceTrackerAndRuntimeDisplayOptionsWithoutWritingUsage()
        {
            CoreAiChatService service = ServiceOver(orchestrator: new ScriptedOrchestrator(), streaming: true);
            FixedUsageTracker tracker = new();
            service.UsageTracker = tracker;
            using CoreAiChatServiceTurnSender sender = new(service: service);
            service.UsageDisplayOptions.ShowUsage = false;
            Assert.IsEmpty(aString: sender.UsageText);
            service.UsageDisplayOptions.ShowUsage = true;
            // WHY the rows and not "42 in / 7 out - cost unavailable": the chat shows CoreAiChatUsageFormatter.FormatMultiline
            // since 44e32690, a token row and a cost row that says a price is missing.
            StringAssert.Contains(expected: "Tokens: last 42 in / 7 out", actual: sender.UsageText);
            StringAssert.Contains(expected: "Cost: no price set", actual: sender.UsageText);
            tracker.Cost = 0.03;
            StringAssert.Contains(expected: "$0.03 (estimate)", actual: sender.UsageText);
            service.UsageDisplayOptions.ShowCost = false;
            StringAssert.DoesNotContain(expected: "cost", actual: sender.UsageText);
            StringAssert.DoesNotContain(expected: "$", actual: sender.UsageText);
            service.UsageDisplayOptions.ShowCost = true;
            service.UsageDisplayOptions.CurrencySymbol = "USD ";
            StringAssert.Contains(expected: "USD 0.03 (estimate)", actual: sender.UsageText);
            service.UsageDisplayOptions.ShowUsage = false;
            Assert.IsEmpty(aString: sender.UsageText);
            Assert.AreEqual(expected: 42, actual: service.GetUsageSnapshot().LastTurn.Tokens.Input,
                message: "Reading a chat line must never account the provider's usage a second time.");
            service.UsageDisplayOptions.ShowUsage = true;
            int reads = tracker.Reads;
            string unchanged = sender.UsageText;
            Assert.AreEqual(expected: unchanged, actual: sender.UsageText);
            Assert.AreEqual(expected: reads, actual: tracker.Reads,
                message: "Idle frames must not rebuild detached usage snapshots.");
            FixedUsageTracker replacement = new();
            service.UsageDisplayOptions.ShowUsage = false;
            service.UsageTracker = replacement;
            Assert.IsEmpty(aString: sender.UsageText);
            Assert.AreEqual(expected: 0, actual: tracker.Subscribers);
            Assert.AreEqual(expected: 1, actual: replacement.Subscribers);
            service.UsageDisplayOptions.ShowUsage = true;
            StringAssert.Contains(expected: "Cost: no price set", actual: sender.UsageText);
            sender.Dispose();
            Assert.AreEqual(expected: 0, actual: replacement.Subscribers);
            Assert.IsFalse(condition: sender.IsAvailable);
        }

        private sealed class FixedUsageTracker : ICoreAiUsageTracker
        {
            private double? _cost;
            private Action _changed;

            public double? Cost
            {
                get => _cost;
                set
                {
                    _cost = value;
                    _changed?.Invoke();
                }
            }

            public int Reads;
            public int Subscribers => _changed?.GetInvocationList().Length ?? 0;

            public event Action Changed
            {
                add => _changed += value;
                remove => _changed -= value;
            }

            public CoreAiUsageSnapshot GetSnapshot()
            {
                Reads++;
                CoreAiUsageAmount amount = new(tokens: new LlmUsageCounters { Input = 42, Output = 7 },
                    estimatedCost: Cost);
                return new CoreAiUsageSnapshot(lastTurn: amount, session: amount);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task Sender_ReportsTheSameRetryProgress_AndStopClearsItWithoutReplay(bool streaming)
        {
            ScriptedOrchestrator orchestrator = new()
            {
                WaitForCancellation = true,
                OnRequest = task => task.Progress.ReportStatus(status: "Rate limited - retrying in 1s (attempt 2/3)")
            };
            CoreAiChatServiceTurnSender sender =
                new(service: ServiceOver(orchestrator: orchestrator, streaming: streaming), enableCameraTool: false);
            RecordingObserver observer = new();
            ChatOverlayTurnRequest request = new() { Text = "build", RoleId = "SmartChat" };
            IChatOverlayTurn turn = sender.Send(request: request, observer: observer);
            Assert.AreSame(expected: request.Progress, actual: orchestrator.Requests[index: 0].Progress);
            StringAssert.Contains(expected: "attempt 2/3", actual: sender.RequestStatus);
            turn.Cancel();
            Assert.IsEmpty(aString: sender.RequestStatus, message: "Stop hides backoff immediately.");
            Assert.IsFalse(condition: await WaitFor(ended: observer.Ended.Task));
            request.Progress.ReportStatus(status: "Late status from the cancelled request");
            Assert.IsEmpty(aString: sender.RequestStatus);
            Assert.AreEqual(expected: 1, actual: orchestrator.Requests.Count,
                message: "The presentation bridge must not replay a request.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Sender_BuildsTheRequestLikeTheChatPanel(bool isWake)
        {
            CoreAiChatServiceTurnSender sender =
                new(service: ServiceOver(orchestrator: new ScriptedOrchestrator(), streaming: true));

            AiTaskRequest request = sender.BuildTaskRequest(request: new ChatOverlayTurnRequest
            {
                Text = "build a tower",
                RoleId = "Agent",
                TraceId = "trace-1",
                IsSubAgentWake = isWake
            });

            Assert.AreEqual(expected: "Agent", actual: request.RoleId);
            Assert.AreEqual(expected: "build a tower", actual: request.Hint);
            Assert.AreEqual(expected: "Chat", actual: request.SourceTag);
            Assert.AreEqual(expected: "trace-1", actual: request.TraceId);
            Assert.AreEqual(expected: isWake, actual: request.IsSubAgentWake);
            Assert.IsTrue(condition: request.ActorContext.HasValue);
        }

        [Test]
        public void Sender_KeepsKnownRoles_AndLeavesPlayerOffersToTheSelector()
        {
            AgentMemoryPolicy policy = new();
            using CoreAiChatServiceTurnSender sender = new(service: ServiceOver(orchestrator: new ScriptedOrchestrator(),
                streaming: false, policy: policy));
            ChatAgentSelector selector = new(initialRoleId: BuiltInAgentRoleIds.Agent, availableRoles: policy.GetPlayerChatRoles);
            Assert.IsFalse(condition: selector.TrySelect(roleId: BuiltInAgentRoleIds.SmartChat, selectedRoleId: out _));
            ChatOverlayTurnRequest request = new() { Text = "role probe", RoleId = BuiltInAgentRoleIds.SmartChat };
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: sender.BuildTaskRequest(request: request).RoleId,
                message: "A host-configured role can answer a normal player message.");
            request.IsHostTurn = true;
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: sender.BuildTaskRequest(request: request).RoleId);
            policy.SetPlayerChatRoleOffered(roleId: BuiltInAgentRoleIds.SmartChat, offered: true);
            Assert.IsTrue(condition: selector.TrySelect(roleId: BuiltInAgentRoleIds.SmartChat, selectedRoleId: out string selected));
            request.IsHostTurn = false;
            request.RoleId = selected;
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: sender.BuildTaskRequest(request: request).RoleId);
            request.RoleId = "RetiredRole";
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: sender.BuildTaskRequest(request: request).RoleId);
        }

        [Test]
        public async Task Sender_StreamsChunksToTheObserver_WithTheTraceId()
        {
            ScriptedOrchestrator orchestrator = new();
            CoreAiChatServiceTurnSender sender = new(service: ServiceOver(orchestrator: orchestrator, streaming: true),
                enableCameraTool: false);
            RecordingObserver observer = new();

            sender.Send(request: new ChatOverlayTurnRequest { Text = "hi", RoleId = "SmartChat", TraceId = "abc" },
                observer: observer);

            Assert.IsTrue(condition: await WaitFor(ended: observer.Ended.Task));
            CollectionAssert.AreEqual(expected: new[] { "Hel", "lo" }, actual: observer.Texts);
            Assert.AreEqual(expected: "abc", actual: orchestrator.Requests[index: 0].TraceId);
            Assert.AreEqual(expected: "hi", actual: orchestrator.Requests[index: 0].Hint);
        }

        [Test]
        public async Task Sender_Buffered_DeliversTheWholeAnswer()
        {
            ScriptedOrchestrator orchestrator = new();
            CoreAiChatServiceTurnSender sender = new(service: ServiceOver(orchestrator: orchestrator, streaming: true),
                enableCameraTool: false);
            RecordingObserver observer = new();

            sender.Send(
                request: new ChatOverlayTurnRequest { Text = "hi", RoleId = "SmartChat", StreamingOverride = false },
                observer: observer);

            Assert.IsTrue(condition: await WaitFor(ended: observer.Ended.Task));
            CollectionAssert.AreEqual(expected: new[] { "buffered answer" }, actual: observer.Texts);
        }

        [Test]
        public async Task Sender_Buffered_UsesTheSameSafeProviderExplanationAsChat()
        {
            const string reason = "The North endpoint does not accept that model.";
            ScriptedOrchestrator orchestrator = new()
            {
                BufferedResult = new LlmCompletionResult
                {
                    ErrorCode = LlmErrorCode.InvalidRequest,
                    HttpStatus = 400,
                    Error = "HTTP error 400: " + reason
                }
            };
            using CoreAiChatServiceTurnSender sender = new(
                service: ServiceOver(orchestrator: orchestrator, streaming: false), enableCameraTool: false);
            RecordingObserver observer = new();
            sender.Send(request: new ChatOverlayTurnRequest { Text = "hi", RoleId = "SmartChat" },
                observer: observer);

            Assert.IsFalse(condition: await WaitFor(ended: observer.Ended.Task));
            Assert.AreEqual(expected: ChatOverlayTurnFailureKind.Error, actual: observer.Failure.Value.Kind);
            StringAssert.Contains(expected: reason, actual: observer.Failure.Value.Message);
        }

        [Test]
        public async Task Sender_Cancel_EndsTheTurnAsCancelled()
        {
            ScriptedOrchestrator orchestrator = new() { WaitForCancellation = true };
            CoreAiChatServiceTurnSender sender = new(service: ServiceOver(orchestrator: orchestrator, streaming: true),
                enableCameraTool: false);
            RecordingObserver observer = new();
            IChatOverlayTurn turn = sender.Send(
                request: new ChatOverlayTurnRequest { Text = "hi", RoleId = "SmartChat" },
                observer: observer);

            turn.Cancel();

            Assert.IsFalse(condition: await WaitFor(ended: observer.Ended.Task));
            Assert.AreEqual(expected: ChatOverlayTurnFailureKind.Cancelled, actual: observer.Failure.Value.Kind);
            CollectionAssert.IsEmpty(collection: observer.Texts);
        }

        [Test]
        public void Sender_WithoutService_FailsAtOnce()
        {
            CoreAiChatServiceTurnSender sender = new(service: null);
            RecordingObserver observer = new();

            sender.Send(request: new ChatOverlayTurnRequest { Text = "hi" }, observer: observer);

            Assert.IsFalse(condition: sender.IsAvailable);
            Assert.IsTrue(condition: observer.Ended.Task.IsCompleted);
            Assert.AreEqual(expected: ChatOverlayTurnFailureKind.Error, actual: observer.Failure.Value.Kind);
        }
    }
}
