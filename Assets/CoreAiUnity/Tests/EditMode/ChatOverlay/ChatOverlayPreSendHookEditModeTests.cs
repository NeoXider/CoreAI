using System;
using System.Collections.Generic;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The overlay's pre-send hooks: a plain line the player types is offered to them before the agent, a line a hook
    /// takes never reaches the agent, a line no hook takes reaches it exactly as before, and commands never reach a
    /// hook.
    /// </summary>
    [TestFixture]
    public sealed class ChatOverlayPreSendHookEditModeTests
    {
        private sealed class RecordingHook : IChatOverlayPreSendHook
        {
            public readonly List<ChatOverlayPlayerLine> Offered = new();

            public Func<ChatOverlayPlayerLine, bool> Take = _ => false;

            public bool TryTake(ChatOverlayPlayerLine line)
            {
                Offered.Add(item: line);
                return Take(arg: line);
            }
        }

        private static List<ChatFeedLine> LinesOf(ChatOverlayHarness harness, ChatFeedLineKind kind)
        {
            List<ChatFeedLine> lines = new();
            foreach (ChatFeedLine line in harness.Controller.Feed.Lines)
                if (line.Kind == kind)
                    lines.Add(item: line);

            return lines;
        }

        [Test]
        public void TakenLine_IsShownOnce_AndNeverReachesTheAgent()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook hook = new() { Take = _ => true };
            harness.Controller.AddPreSendHook(hook: hook);

            harness.Controller.Submit(text: "  Bob, any bread today?  ");

            Assert.AreEqual(expected: 1, actual: hook.Offered.Count);
            Assert.AreEqual(expected: "Bob, any bread today?", actual: hook.Offered[index: 0].Text);
            Assert.AreEqual(expected: "You", actual: hook.Offered[index: 0].SpeakerName);
            Assert.AreEqual(expected: 100d, actual: hook.Offered[index: 0].AtSeconds);
            CollectionAssert.IsEmpty(collection: harness.Sender.Requests,
                message: "a line a hook took must not reach the agent");
            List<ChatFeedLine> player = LinesOf(harness: harness, kind: ChatFeedLineKind.Player);
            Assert.AreEqual(expected: 1, actual: player.Count);
            Assert.AreEqual(expected: "Bob, any bread today?", actual: player[index: 0].Text);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void DeclinedLine_ReachesTheAgent_AndIsShownOnce()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook hook = new();
            harness.Controller.AddPreSendHook(hook: hook);

            harness.Controller.Submit(text: "build me a house");

            Assert.AreEqual(expected: 1, actual: hook.Offered.Count);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: "build me a house", actual: harness.Sender.Requests[index: 0].Text);
            Assert.AreEqual(expected: 1, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Player).Count,
                message: "the line is not shown twice");
            Assert.IsTrue(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void Commands_NeverReachAHook_EvenOneThatSendsTextToTheModel()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook hook = new() { Take = _ => true };
            harness.Controller.AddPreSendHook(hook: hook);
            harness.Registry.Register(command: new ChatCommand(name: "ask", description: "Ask the AI.",
                context => ChatCommandResult.SendToModel(text: context.Invocation.ArgumentText)));

            harness.Controller.Submit(text: "/help");
            harness.Controller.Submit(text: "/ask Bob, hello");

            CollectionAssert.IsEmpty(collection: hook.Offered);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: "Bob, hello", actual: harness.Sender.Requests[index: 0].Text);
        }

        [Test]
        public void EscapedSlashLine_IsPlainText_AndIsOffered()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook hook = new() { Take = _ => true };
            harness.Controller.AddPreSendHook(hook: hook);

            harness.Controller.Submit(text: "//Bob look");

            Assert.AreEqual(expected: 1, actual: hook.Offered.Count);
            Assert.AreEqual(expected: "/Bob look", actual: hook.Offered[index: 0].Text);
            CollectionAssert.IsEmpty(collection: harness.Sender.Requests);
        }

        [Test]
        public void TheFirstHookThatTakesTheLine_EndsTheRound()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook first = new();
            RecordingHook second = new() { Take = _ => true };
            RecordingHook third = new() { Take = _ => true };
            harness.Controller.AddPreSendHook(hook: first);
            harness.Controller.AddPreSendHook(hook: second);
            harness.Controller.AddPreSendHook(hook: third);

            harness.Controller.Submit(text: "Alice, hi");

            Assert.AreEqual(expected: 1, actual: first.Offered.Count);
            Assert.AreEqual(expected: 1, actual: second.Offered.Count);
            CollectionAssert.IsEmpty(collection: third.Offered);
            CollectionAssert.IsEmpty(collection: harness.Sender.Requests);
        }

        [Test]
        public void AThrowingHook_IsSkipped_AndTheLineStillReachesTheAgent()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook broken = new() { Take = _ => throw new InvalidOperationException(message: "hook bug") };
            RecordingHook declining = new();
            harness.Controller.AddPreSendHook(hook: broken);
            harness.Controller.AddPreSendHook(hook: declining);

            Assert.DoesNotThrow(() => harness.Controller.Submit(text: "hello world"));

            Assert.AreEqual(expected: 1, actual: declining.Offered.Count);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "a broken hook must never swallow the player's line");
        }

        [Test]
        public void DisposedHook_IsNoLongerAsked()
        {
            using ChatOverlayHarness harness = new();
            RecordingHook hook = new() { Take = _ => true };
            IDisposable registration = harness.Controller.AddPreSendHook(hook: hook);

            registration.Dispose();
            registration.Dispose();
            harness.Controller.Submit(text: "Bob, hello");

            CollectionAssert.IsEmpty(collection: hook.Offered);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
        }

        [Test]
        public void AHookThatRemovesItselfWhileAsked_DoesNotBreakTheRound()
        {
            using ChatOverlayHarness harness = new();
            IDisposable registration = null;
            RecordingHook self = new();
            self.Take = _ =>
            {
                registration.Dispose();
                return false;
            };
            RecordingHook next = new() { Take = _ => true };
            registration = harness.Controller.AddPreSendHook(hook: self);
            harness.Controller.AddPreSendHook(hook: next);

            harness.Controller.Submit(text: "Bob?");
            harness.Controller.Submit(text: "Bob again?");

            Assert.AreEqual(expected: 1, actual: self.Offered.Count);
            Assert.AreEqual(expected: 2, actual: next.Offered.Count);
        }

        [Test]
        public void TakenLine_GoesThrough_WhileTheAgentIsStillAnswering()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build me a house");
            Assert.IsTrue(condition: harness.Controller.IsTurnActive);
            RecordingHook hook = new()
                { Take = line => line.Text.StartsWith(value: "Bob", comparisonType: StringComparison.Ordinal) };
            harness.Controller.AddPreSendHook(hook: hook);

            harness.Controller.Submit(text: "Bob, hello");

            CollectionAssert.IsEmpty(collection: LinesOf(harness: harness, kind: ChatFeedLineKind.Error),
                message: "no busy refusal for an NPC line");
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
        }

        [Test]
        public void DeclinedLine_WhileTheAgentIsAnswering_IsShownOnce_AndGoesToTheRunningTurn()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build me a house");
            harness.Controller.AddPreSendHook(hook: new RecordingHook());

            harness.Controller.Submit(text: "and a tower");

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "the running turn is not interrupted");
            CollectionAssert.IsEmpty(collection: LinesOf(harness: harness, kind: ChatFeedLineKind.Error),
                message: "no busy refusal");
            List<ChatFeedLine> player = LinesOf(harness: harness, kind: ChatFeedLineKind.Player);
            Assert.AreEqual(expected: 2, actual: player.Count,
                message: "with a hook the line is shown once, before the hooks run");
            Assert.AreEqual(expected: "and a tower", actual: player[index: 1].Text);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests[index: 0].Inbox.PendingCount,
                message: "the turn's inbox holds the line");
        }

        [Test]
        public void WithoutHooks_ALineWhileTheAgentAnswers_IsShownAtOnce_AndPostedToTheTurn()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build me a house");

            harness.Controller.Submit(text: "and a tower");

            Assert.AreEqual(expected: 2, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Player).Count);
            CollectionAssert.IsEmpty(collection: LinesOf(harness: harness, kind: ChatFeedLineKind.Error));
            CollectionAssert.AreEqual(expected: new[] { "and a tower" },
                actual: harness.Sender.Requests[index: 0].Inbox.TakeForDelivery());
        }

        [Test]
        public void DeclinedLine_WithoutAnAgent_IsShownOnceWithTheUnavailableLine()
        {
            using ChatOverlayHarness harness = new();
            harness.Sender.IsAvailable = false;
            harness.Controller.AddPreSendHook(hook: new RecordingHook());

            harness.Controller.Submit(text: "hello");

            Assert.AreEqual(expected: 1, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Player).Count);
            Assert.AreEqual(expected: harness.Options.ServiceUnavailableText, actual: harness.LastLine.Text);
        }

        [Test]
        public void TakenLine_WithoutAnAgent_IsAnsweredByTheHookAlone()
        {
            using ChatOverlayHarness harness = new();
            harness.Sender.IsAvailable = false;
            harness.Controller.AddPreSendHook(hook: new RecordingHook { Take = _ => true });

            harness.Controller.Submit(text: "Bob, hello");

            CollectionAssert.IsEmpty(collection: LinesOf(harness: harness, kind: ChatFeedLineKind.Error));
            Assert.AreEqual(expected: 1, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Player).Count);
        }

        [Test]
        public void AnImmediateAnswerFromTheHook_IsShownAfterThePlayersLine()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.AddPreSendHook(hook: new RecordingHook
            {
                Take = _ =>
                {
                    harness.Controller.PostMessage(speaker: "Bob", text: "Not now, lad, the oven!");
                    return true;
                }
            });

            harness.Controller.Submit(text: "Bob, bread?");

            IReadOnlyList<ChatFeedLine> lines = harness.Controller.Feed.Lines;
            Assert.AreEqual(expected: 2, actual: lines.Count);
            Assert.AreEqual(expected: ChatFeedLineKind.Player, actual: lines[index: 0].Kind);
            Assert.AreEqual(expected: "Bob", actual: lines[index: 1].Speaker);
        }

        [Test]
        public void DisposedController_DropsItsHooks()
        {
            ChatOverlayHarness harness = new();
            RecordingHook hook = new() { Take = _ => true };
            harness.Controller.AddPreSendHook(hook: hook);

            harness.Dispose();
            harness.Controller.Submit(text: "Bob, hello");

            CollectionAssert.IsEmpty(collection: hook.Offered);
        }

        [Test]
        public void NullHook_IsRefused()
        {
            using ChatOverlayHarness harness = new();

            Assert.Throws<ArgumentNullException>(() => harness.Controller.AddPreSendHook(hook: null));
        }
    }
}
