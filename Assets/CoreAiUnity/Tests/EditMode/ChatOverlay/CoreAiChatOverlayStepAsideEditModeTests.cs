using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The overlay stepping aside for a chat drawn elsewhere (a Lua mod) through <see cref="IChatOverlaySurfaceSwitch"/>:
    /// while claimed its view is detached, no key opens it, an open input closes and its built-in command names are
    /// free for the claimant; releasing the claim brings all of it back. The controller keeps ticking.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatOverlayStepAsideEditModeTests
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

        private FakeKeyboard _keyboard;
        private ChatCommandRegistry _registry;
        private ChatOverlaySurfaceSwitch _switch;
        private ChatOverlayController _controller;
        private CoreAiChatOverlayView _view;
        private VisualElement _host;
        private CoreAiChatOverlayEntryPoint _entryPoint;

        private void Create(bool claimFirst = false)
        {
            CoreAiChatOverlaySettings settings = new();
            _host = new VisualElement();
            settings.HostElement = _host;
            ChatOverlayOptions options = settings.ResolveOptions();
            _view = new CoreAiChatOverlayView(settings: settings, options: options);
            _keyboard = new FakeKeyboard();
            _registry = new ChatCommandRegistry();
            _switch = new ChatOverlaySurfaceSwitch();
            ChatAgentSelector agents = new(initialRoleId: BuiltInAgentRoleIds.SmartChat);
            _controller = new ChatOverlayController(options: options, view: _view, sender: new ScriptedTurnSender(),
                commands: _registry, agents: agents,
                clock: new ManualChatClock());
            if (claimFirst) _switch.Claim(owner: "lua chat");

            _entryPoint = new CoreAiChatOverlayEntryPoint(controller: _controller, view: _view, keyboard: _keyboard,
                settings: settings, agents: agents, models: null, gate: null,
                logger: null, surfaceSwitch: _switch);
            _entryPoint.Start();
        }

        [TearDown]
        public void TearDown()
        {
            _entryPoint?.Dispose();
            _controller?.Dispose();
        }

        [Test]
        public void AClaim_HidesTheOverlay_FreesTheBuiltInNames_AndAReleaseBringsThemBack()
        {
            Create();
            Assert.AreSame(expected: _host, actual: _view.Root.parent);
            Assert.IsTrue(condition: _registry.TryResolve(nameOrAlias: "help", command: out _));

            using (_switch.Claim(owner: "lua chat"))
            {
                Assert.IsTrue(condition: _entryPoint.IsSteppedAside);
                Assert.IsNull(anObject: _view.Root.parent, message: "the view is detached at once");
                Assert.IsFalse(condition: _registry.TryResolve(nameOrAlias: "help", command: out _),
                    message: "the claimant may register /help itself");
                Assert.IsFalse(condition: _registry.TryResolve(nameOrAlias: "stop", command: out _));

                _keyboard.Pressed.Add(item: KeyCode.T);
                _entryPoint.Tick();
                Assert.IsFalse(condition: _controller.IsInputOpen, message: "no key opens a stepped-aside overlay");
                _keyboard.Pressed.Clear();
            }

            Assert.IsFalse(condition: _entryPoint.IsSteppedAside);
            Assert.AreSame(expected: _host, actual: _view.Root.parent);
            Assert.IsTrue(condition: _registry.TryResolve(nameOrAlias: "help", command: out _));
        }

        [Test]
        public void AClaim_ClosesAnOpenInput()
        {
            Create();
            _controller.OpenInput(prefill: "half a line");

            _switch.Claim(owner: "lua chat");

            Assert.IsFalse(condition: _controller.IsInputVisible);
        }

        [Test]
        public void Negative_ClaimedBeforeStart_TheOverlayNeverShows_UntilReleased()
        {
            Create(claimFirst: true);

            Assert.IsTrue(condition: _entryPoint.IsSteppedAside);
            Assert.IsNull(anObject: _view.Root.parent);
            Assert.IsFalse(condition: _registry.TryResolve(nameOrAlias: "help", command: out _));
        }

        [Test]
        public void SteppedAside_TheControllerStillTicks_SoPostedLinesAreKept()
        {
            Create();
            _switch.Claim(owner: "lua chat");

            _controller.PostSystemMessage(text: "Autopilot off.");
            _entryPoint.Tick();

            Assert.AreEqual(expected: "Autopilot off.",
                actual: _controller.Feed.Lines[index: _controller.Feed.Lines.Count - 1].Text);
        }
    }
}
