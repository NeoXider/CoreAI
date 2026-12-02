using System.Threading;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Npc
{
    /// <summary>
    /// The engine-free halves of the speech sinks (the chat-feed poster and the bubble model), the chat hearing
    /// adapter, and the text rules that turn a model reply into a spoken line.
    /// </summary>
    [TestFixture]
    public sealed class NpcSpeechAndTextEditModeTests
    {
        private static readonly NpcSpeech BobTurn1 = new(npcId: "bob", npcName: "Bob", speakerId: "p1",
            speakerName: "Steve", turnId: 1, originTag: "ai:village");

        private SynchronizationContext _previousContext;

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [Test]
        public void TheChatSink_PostsOneFinishedLine_WithTheNpcAsSpeaker()
        {
            RecordingChatMessages messages = new();
            ChatOverlayNpcSpeechSink sink = new(messages: messages);

            sink.SpeechStarted(speech: BobTurn1);
            sink.SpeechGrew(speech: BobTurn1, textSoFar: "Fresh");
            sink.SpeechGrew(speech: BobTurn1, textSoFar: "Fresh bread");
            sink.SpeechCompleted(speech: BobTurn1, text: "Fresh bread today.", isFallback: false);
            sink.SpeechCancelled(speech: BobTurn1);

            CollectionAssert.AreEqual(expected: new[] { "Bob|Fresh bread today.|System" }, actual: messages.Lines);
        }

        [Test]
        public void TheChatSink_SkipsAnEmptyLine()
        {
            RecordingChatMessages messages = new();
            new ChatOverlayNpcSpeechSink(messages: messages).SpeechCompleted(speech: BobTurn1, text: "  ",
                isFallback: false);

            Assert.AreEqual(expected: 0, actual: messages.Lines.Count);
        }

        [Test]
        public void TheBubble_ThinksGrowsAndHolds_ThenHides()
        {
            ManualNpcClock clock = new() { Now = 10d };
            NpcSpeechBubbleBoard board = new(options: new NpcSpeechBubbleOptions
            {
                MinHoldSeconds = 2d,
                HoldSecondsPerCharacter = 0.1d,
                MaxHoldSeconds = 10d
            }, clock: clock);

            board.SpeechStarted(speech: BobTurn1);
            Assert.IsTrue(condition: board.TryGet(npcId: "bob", bubble: out NpcSpeechBubble bubble));
            Assert.IsTrue(condition: bubble.IsThinking && bubble.IsVisible);
            Assert.AreEqual(expected: "...", actual: bubble.Text);

            board.SpeechGrew(speech: BobTurn1, textSoFar: "Fresh");
            Assert.IsFalse(condition: bubble.IsThinking);
            Assert.AreEqual(expected: "Fresh", actual: bubble.Text);
            board.SpeechGrew(speech: BobTurn1, textSoFar: "Fresh bread");
            Assert.AreEqual(expected: "Fresh bread", actual: bubble.Text, message: "The bubble grows with the stream.");

            board.SpeechCompleted(speech: BobTurn1, text: "Fresh bread today.", isFallback: false);
            Assert.IsFalse(condition: bubble.IsStreaming);
            Assert.AreEqual(expected: 10d + 2d + 18 * 0.1d, actual: bubble.HideAt, delta: 1e-9);

            clock.Now = bubble.HideAt - 0.01d;
            board.Tick();
            Assert.IsTrue(condition: bubble.IsVisible);
            clock.Now = bubble.HideAt;
            board.Tick();
            Assert.IsFalse(condition: bubble.IsVisible);
        }

        [Test]
        public void TheBubble_IgnoresAStaleTurn_AndHidesOnCancel()
        {
            NpcSpeechBubbleBoard board = new(options: null, clock: new ManualNpcClock());
            NpcSpeech turn2 = new(npcId: "bob", npcName: "Bob", speakerId: "p1", speakerName: "Steve", turnId: 2,
                originTag: "");

            board.SpeechStarted(speech: BobTurn1);
            board.SpeechStarted(speech: turn2);
            board.SpeechGrew(speech: BobTurn1, textSoFar: "old text");
            board.TryGet(npcId: "bob", bubble: out NpcSpeechBubble bubble);

            Assert.AreEqual(expected: "...", actual: bubble.Text,
                message: "A superseded turn cannot write into the newer bubble.");
            board.SpeechCancelled(speech: BobTurn1);
            Assert.IsTrue(condition: bubble.IsVisible, message: "Cancelling the stale turn leaves the current one.");
            board.SpeechCancelled(speech: turn2);
            Assert.IsFalse(condition: bubble.IsVisible);
        }

        [Test]
        public void TheBubble_AScriptedLineTakesOverAndALongLineKeepsItsEnd()
        {
            NpcSpeechBubbleBoard board = new(options: new NpcSpeechBubbleOptions { MaxCharacters = 10 },
                clock: new ManualNpcClock());
            NpcSpeech scripted = new(npcId: "bob", npcName: "Bob", speakerId: "", speakerName: "", turnId: 0,
                originTag: "");

            board.SpeechStarted(speech: BobTurn1);
            board.SpeechCompleted(speech: scripted, text: "0123456789ABCDEF", isFallback: false);
            board.TryGet(npcId: "bob", bubble: out NpcSpeechBubble bubble);

            Assert.AreEqual(expected: 0, actual: bubble.TurnId);
            Assert.AreEqual(expected: "…789ABCDEF", actual: bubble.Text);
            Assert.AreEqual(expected: 10, actual: bubble.Text.Length);
        }

        [Test]
        public void TheBubbleVersion_ChangesOnEveryUpdate()
        {
            NpcSpeechBubbleBoard board = new(options: null, clock: new ManualNpcClock());
            int changes = 0;
            board.BubbleChanged += _ => changes++;

            board.SpeechStarted(speech: BobTurn1);
            board.SpeechGrew(speech: BobTurn1, textSoFar: "a");
            board.SpeechCompleted(speech: BobTurn1, text: "ab", isFallback: false);
            board.TryGet(npcId: "bob", bubble: out NpcSpeechBubble bubble);

            Assert.AreEqual(expected: 3, actual: changes);
            Assert.AreEqual(expected: 3, actual: bubble.Version);
            Assert.IsTrue(condition: board.Forget(npcId: "bob"));
            Assert.IsFalse(condition: board.TryGet(npcId: "bob", bubble: out _));
        }

        [Test]
        public void ChatHearing_RoutesPlayerLines_AndIgnoresEveryOtherKind()
        {
            ScriptedNpcOrchestrator orchestrator = new();
            RecordingNpcSink sink = new();
            using NpcDirector director = new(orchestrator: orchestrator, sink: sink, options: new NpcDirectorOptions(),
                clock: new ManualNpcClock());
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            ChatFeed feed = new();
            using NpcChatHearing hearing = new(director: director, playerId: "steve-id", playerName: "Steve");
            hearing.AttachTo(feed: feed);

            feed.Add(kind: ChatFeedLineKind.Assistant, speaker: "AI", text: "Bob is a villager.", now: 0d);
            feed.Add(kind: ChatFeedLineKind.System, speaker: "Bob", text: "Bob says hello.", now: 0d);
            feed.Add(kind: ChatFeedLineKind.Player, speaker: "You", text: "Bob, hello!", now: 0d);
            hearing.Detach();
            feed.Add(kind: ChatFeedLineKind.Player, speaker: "You", text: "Bob, again!", now: 0d);

            Assert.AreEqual(expected: 1, actual: orchestrator.Requests.Count,
                message: "Only the player's own line reaches the NPCs.");
            Assert.AreEqual(expected: "Steve: Bob, hello!", actual: orchestrator.Requests[index: 0].Hint);
            Assert.AreEqual(expected: "steve-id", actual: orchestrator.Requests[index: 0].ActorContext.Value.ActorId);
        }

        [Test]
        public void ChatHearing_ReportsWhetherAnNpcTookTheLine()
        {
            using NpcDirector director = new(orchestrator: new ScriptedNpcOrchestrator(), sink: null, options: null,
                clock: new ManualNpcClock());
            NpcAgentDefinition bob = NpcTestWorld.Npc(id: "bob", name: "Bob");
            bob.Addressing.FollowUpSeconds = 0d;
            director.Add(definition: bob);
            NpcChatHearing hearing = new(director: director);

            Assert.IsTrue(condition: hearing.HearPlayerLine(speakerName: "Steve", text: "Bob?"));
            Assert.IsFalse(condition: hearing.HearPlayerLine(speakerName: "Steve", text: "build me a house"));
            Assert.IsFalse(condition: hearing.HearPlayerLine(speakerName: "Steve", text: ""));
        }

        [TestCase(arg1: "Bob: Hello.", arg2: "Bob", arg3: "Hello.")]
        [TestCase(arg1: "bob : Hello.", arg2: "Bob", arg3: "Hello.")]
        [TestCase(arg1: "Bobcat: Hello.", arg2: "Bob", arg3: "Bobcat: Hello.")]
        [TestCase(arg1: "\"Quoted line.\"", arg2: "Bob", arg3: "Quoted line.")]
        [TestCase(arg1: "*nods* Sure thing.", arg2: "Bob", arg3: "Sure thing.")]
        [TestCase(arg1: "*nods*", arg2: "Bob", arg3: "nods")]
        [TestCase(arg1: "One.\n\nTwo.   Three.", arg2: "Bob", arg3: "One. Two. Three.")]
        public void CleanReply_MakesOneSpokenLine(string raw, string name, string expected)
        {
            Assert.AreEqual(expected: expected, actual: NpcText.CleanReply(raw: raw, npcName: name, maxCharacters: 0));
        }

        [Test]
        public void CleanReply_CutsALongReplyOnAWord_WithAnEllipsis()
        {
            string cleaned = NpcText.CleanReply(raw: "The quick brown fox jumps over the lazy dog", npcName: "Bob",
                maxCharacters: 20);

            Assert.LessOrEqual(arg1: cleaned.Length, arg2: 20);
            Assert.AreEqual(expected: "The quick brown fox…", actual: cleaned);
        }

        [TestCase(arg1: "hey @Bob!", arg2: "Bob", arg3: 5)]
        [TestCase(arg1: "BOB?", arg2: "Bob", arg3: 0)]
        [TestCase(arg1: "Bobby", arg2: "Bob", arg3: -1)]
        [TestCase(arg1: "old bob the farmer", arg2: "Old Bob", arg3: 0)]
        [TestCase(arg1: "", arg2: "Bob", arg3: -1)]
        public void IndexOfName_MatchesWholeWordsOnly(string text, string name, int expected)
        {
            Assert.AreEqual(expected: expected, actual: NpcText.IndexOfName(text: text, name: name));
        }

        [Test]
        public void MemoryTopics_AreNpcPrefixed_AndAnEmptyKeyIsRefused()
        {
            AgentMemoryScope scoped = NpcMemoryScopes.ScopeFor(
                baseScope: new AgentMemoryScope(tenantId: "t", userId: "u", sessionId: "s", topicId: "quest"),
                memoryKey: "bob");

            Assert.AreEqual(expected: "npc:bob", actual: scoped.TopicId);
            Assert.AreEqual(expected: "t", actual: scoped.TenantId);
            Assert.AreEqual(expected: "npc:bob", actual: NpcMemoryScopes.CancellationScopeFor(npcId: "bob"));
            Assert.Throws<System.ArgumentException>(() => NpcMemoryScopes.TopicFor(memoryKey: "  "));
        }

        [Test]
        public void ThePersona_AnswersToItsNameAndAliases_WithoutDuplicates()
        {
            NpcPersona persona = new()
            {
                Id = "bob",
                DisplayName = "Bob",
                Aliases = new[] { "farmer", "BOB", " ", null }
            };

            CollectionAssert.AreEqual(expected: new[] { "Bob", "farmer" }, actual: persona.NamesToAnswer());
            Assert.AreEqual(expected: "bob", actual: new NpcPersona { Id = "bob" }.EffectiveName);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.AiNpc,
                actual: new NpcPersona { RoleId = "" }.EffectiveRoleId);
        }
    }
}
