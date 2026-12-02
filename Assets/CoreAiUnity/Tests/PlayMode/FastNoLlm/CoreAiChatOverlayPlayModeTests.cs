using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// The in-world chat overlay on a real runtime panel in Play Mode, with no Hub, no model and no input device:
    /// a scripted keyboard opens it with T, Enter and the slash, a scripted model streams one answer into one
    /// feed line, and the status line names the running tool one tick after the tool event.
    /// </summary>
    public sealed class CoreAiChatOverlayPlayModeTests
    {
        private sealed class ScriptedKeyboard : IChatOverlayKeyboard
        {
            public readonly HashSet<KeyCode> Pressed = new();

            public bool IsModifierHeld => false;

            public bool WasPressedThisFrame(KeyCode key)
            {
                return Pressed.Contains(item: key);
            }
        }

        private sealed class ScriptedSender : IChatOverlayTurnSender, IChatOverlayTurn
        {
            public IChatOverlayTurnObserver Observer;
            public ChatOverlayTurnRequest Request;

            public bool IsAvailable => true;

            public IChatOverlayTurn Send(ChatOverlayTurnRequest request, IChatOverlayTurnObserver observer)
            {
                Request = request;
                Observer = observer;
                return this;
            }

            public void StopAgent(string roleId)
            {
            }

            public void Cancel()
            {
            }
        }

        private sealed class ScriptedTools : IAgentToolEventSource
        {
            public event Action<LlmToolCallStarted> ToolCallStarted;

            public event Action<LlmToolCallCompleted> ToolCallCompleted;

            public event Action<LlmToolCallFailed> ToolCallFailed;

            public void Start(string traceId, string tool)
            {
                ToolCallStarted?.Invoke(obj: new LlmToolCallStarted(traceId: traceId, roleId: "Agent",
                    toolName: tool, argumentsJson: "{}"));
            }

            public void Complete(string traceId, string tool)
            {
                ToolCallCompleted?.Invoke(obj: new LlmToolCallCompleted(traceId: traceId, roleId: "Agent",
                    toolName: tool, argumentsJson: "{}", resultJson: "{}", durationMs: 1d));
            }

            public void Fail(string traceId, string tool)
            {
                ToolCallFailed?.Invoke(obj: new LlmToolCallFailed(traceId: traceId, roleId: "Agent",
                    toolName: tool, argumentsJson: "{}", error: "error", durationMs: 1d));
            }
        }

        private ScriptedKeyboard _keyboard;
        private ScriptedSender _sender;
        private ScriptedTools _tools;
        private ChatOverlayController _controller;
        private CoreAiChatOverlayView _view;
        private CoreAiChatOverlayEntryPoint _entryPoint;

        [SetUp]
        public void SetUp()
        {
            CoreAiChatOverlaySettings settings = new() { DontDestroyOnLoad = false };
            ChatOverlayOptions options = settings.ResolveOptions();
            _keyboard = new ScriptedKeyboard();
            _sender = new ScriptedSender();
            _tools = new ScriptedTools();
            _view = new CoreAiChatOverlayView(settings: settings, options: options);
            ChatAgentSelector agents = new(initialRoleId: BuiltInAgentRoleIds.Agent);
            ChatCommandRegistry registry = new();
            _controller = new ChatOverlayController(options: options, view: _view, sender: _sender, commands: registry,
                agents: agents,
                clock: new UnityChatOverlayClock(), toolEvents: _tools);
            _entryPoint = new CoreAiChatOverlayEntryPoint(controller: _controller, view: _view, keyboard: _keyboard,
                settings: settings, agents: agents);
            _entryPoint.Start();
        }

        [TearDown]
        public void TearDown()
        {
            _entryPoint?.Dispose();
            _controller?.Dispose();
        }

        private IEnumerator PressFor(KeyCode key)
        {
            _keyboard.Pressed.Add(item: key);
            _entryPoint.Tick();
            _keyboard.Pressed.Clear();
            yield return null;
        }

        [UnityTest]
        public IEnumerator AskUserQuestionButtonTakesComposerFocusWithoutDeclining()
        {
            yield return null;
            yield return PressFor(key: KeyCode.T);
            using CancellationTokenSource cancellation = new();
            AskUserTool tool = new(session: _view.Questions);
            Task<object> answer = tool.InvokeJsonAsync(argumentsJson:
                "{\"questions\":[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]}",
                cancellationToken: cancellation.Token);
            try
            {
                yield return null;
                AskUserBatch batch = _view.Questions.Current;
                Button choice = _view.Root.Q<Button>(className: "coreai-ask-user__option");
                Assert.IsNotNull(anObject: choice);
                _view.Input.Focus();
                choice.Focus();
                yield return null;

                Assert.AreSame(expected: choice, actual: choice.focusController.focusedElement);
                Assert.AreSame(expected: batch, actual: _view.Questions.Current);
                Assert.IsFalse(condition: answer.IsCompleted);
                using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
                {
                    submit.target = choice;
                    choice.SendEvent(e: submit);
                }
                yield return null;

                Assert.IsTrue(condition: answer.IsCompletedSuccessfully);
                Assert.IsFalse(condition: batch.Declined);
                Assert.AreEqual(expected: "Solo", actual: batch.GetAnswer(questionIndex: 0).Selected[0]);
            }
            finally
            {
                cancellation.Cancel();
            }
        }

        [UnityTest]
        public IEnumerator LongStatus_UsesEllipsisInsideTheChatColumn()
        {
            yield return null;
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(message: "Resolved USS styles need a live panel and graphics device.");
            // WHY: the PanelRenderer hands over its root after activation and the entry point attaches the view on
            // its tick, which the player loop runs every frame; this fixture drives the tick by hand.
            _entryPoint.Tick();
            _view.SetStatus(kind: AgentStatusKind.Thinking, text: new string(c: 'W', count: 600));
            yield return null;

            Label status = _view.StatusLabel;
            VisualElement column = _view.Root.Q(className: CoreAiChatOverlayView.ColumnClassName);
            Assert.AreEqual(expected: WhiteSpace.NoWrap, actual: status.resolvedStyle.whiteSpace);
            Assert.AreEqual(expected: TextOverflow.Ellipsis, actual: status.resolvedStyle.textOverflow);
            Assert.LessOrEqual(arg1: status.worldBound.xMax, arg2: column.worldBound.xMax + 1f);
            Assert.IsTrue(condition: status.isElided);
        }

        [UnityTest]
        public IEnumerator TaskStatusRow_CanExpandInTheOpenOverlayAndKeepsItsUpdatedReason()
        {
            yield return null;
            _controller.UpsertTaskStatus(key: "tower", speaker: "builder", text: "paused",
                details: "Paused after the first pass.\nAdd the roof.");
            Button button = _view.Feed.Q<Button>(className: CoreAiChatOverlayView.TextClassName);
            Assert.IsFalse(condition: button.focusable);
            Assert.AreEqual(expected: PickingMode.Ignore, actual: button.pickingMode);

            yield return PressFor(key: KeyCode.T);
            Assert.IsTrue(condition: button.focusable);
            using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button;
                button.SendEvent(e: submit);
            }
            yield return null;
            StringAssert.Contains(expected: "\nAdd the roof.", actual: button.text);

            _controller.UpsertTaskStatus(key: "tower", speaker: "builder", text: "finished",
                details: "The roof is on.\nThe tower is ready.");
            _entryPoint.Tick();
            Assert.AreEqual(expected: 1, actual: _view.LineCount);
            StringAssert.Contains(expected: "\nThe tower is ready.", actual: button.text);

            _controller.CloseInput();
            Assert.IsFalse(condition: button.focusable);
            Assert.AreEqual(expected: PickingMode.Ignore, actual: button.pickingMode);
        }

        [UnityTest]
        public IEnumerator OpenKeys_OpenTheInputOnTheRuntimePanel_WithoutAHub()
        {
            yield return null;
            // WHY: see LongStatus_UsesEllipsisInsideTheChatColumn - the view attaches on the first tick.
            _entryPoint.Tick();
            Assert.IsNotNull(anObject: _entryPoint.Surface, message: "the overlay creates its own document");
            bool hasPanel = SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null;
            if (hasPanel)
                Assert.IsNotNull(anObject: _view.Root.panel, message: "the overlay is on a live panel");

            yield return PressFor(key: KeyCode.T);
            Assert.IsTrue(condition: _controller.IsInputOpen);
            if (hasPanel)
                Assert.AreEqual(expected: DisplayStyle.Flex, actual: _view.Input.resolvedStyle.display);
            Assert.AreEqual(expected: "", actual: _view.Input.value, message: "the chat key opens an empty input");

            _controller.CloseInput();
            _entryPoint.Tick();
            Assert.IsFalse(condition: _controller.IsInputOpen);

            yield return PressFor(key: KeyCode.Return);
            Assert.IsTrue(condition: _controller.IsInputOpen);
            _controller.CloseInput();
            _entryPoint.Tick();

            yield return PressFor(key: KeyCode.Slash);
            Assert.IsTrue(condition: _controller.IsInputOpen);
            Assert.AreEqual(expected: "/", actual: _view.Input.value);
        }

        [UnityTest]
        public IEnumerator ScriptedModel_StreamsIntoOneLine_AndTheStatusFollowsTheTool()
        {
            yield return null;
            _controller.Submit(text: "put a red block in front of me");
            Assert.IsNotNull(anObject: _sender.Request);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: _sender.Request.RoleId);
            string trace = _sender.Request.TraceId;

            _tools.Start(traceId: trace, tool: "execute_lua");
            _entryPoint.Tick();
            Assert.AreEqual(expected: "running execute_lua", actual: _view.StatusLabel.text,
                message: "the tool shows on the first tick");
            yield return null;

            _tools.Complete(traceId: trace, tool: "execute_lua");
            _sender.Observer.OnChunk(chunk: new LlmStreamChunk { Text = "Placed a red " });
            _entryPoint.Tick();
            yield return null;
            _sender.Observer.OnChunk(chunk: new LlmStreamChunk { Text = "block." });
            _entryPoint.Tick();
            yield return null;

            ChatFeedLine answer = null;
            int assistantLines = 0;
            foreach (ChatFeedLine line in _controller.Feed.Lines)
                if (line.Kind == ChatFeedLineKind.Assistant)
                {
                    answer = line;
                    assistantLines++;
                }

            Assert.AreEqual(expected: 1, actual: assistantLines);
            Assert.AreEqual(expected: "Placed a red block.", actual: _view.GetLineText(lineId: answer.Id));

            _sender.Observer.OnCompleted();
            _entryPoint.Tick();
            yield return null;
            Assert.AreEqual(expected: DisplayStyle.None, actual: _view.StatusLabel.resolvedStyle.display,
                message: "the status clears when done");
        }
    }
}
