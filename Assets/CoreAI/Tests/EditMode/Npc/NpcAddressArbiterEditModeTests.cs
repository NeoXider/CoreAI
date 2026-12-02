using System.Collections.Generic;
using CoreAI.Ai.Npc;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Npc
{
    /// <summary>
    /// The default "who answers" arbiter: exactly one NPC or none for every heard line, by name, interaction,
    /// follow-up or proximity, with range and line-of-sight refusals as negative twins.
    /// </summary>
    [TestFixture]
    public sealed class NpcAddressArbiterEditModeTests
    {
        private static readonly NpcPosition Origin = new(x: 0d, y: 0d, z: 0d);

        private readonly NpcAddressArbiter _arbiter = new();

        [Test]
        public void ALineNamingOneNpc_IsAnsweredByThatNpcOnly()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Hi Bob, any bread?",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: Origin),
                Candidate(id: "alice", name: "Alice", position: Origin));

            Assert.AreEqual(expected: NpcAddressReason.Name, actual: decision.Reason);
            Assert.AreEqual(expected: "bob", actual: decision.NpcId);
        }

        [Test]
        public void ALineNamingNobody_IsIgnored()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Nice weather today.",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: Origin),
                Candidate(id: "alice", name: "Alice", position: Origin));

            Assert.IsFalse(condition: decision.IsAddressed);
            Assert.AreEqual(expected: NpcIgnoreReason.NotAddressed, actual: decision.IgnoreReason);
        }

        [Test]
        public void ALineNamingTwoNpcs_GoesToTheOneNamedFirst()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Alice, tell Bob I said hi",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: Origin),
                Candidate(id: "alice", name: "Alice", position: Origin));

            Assert.AreEqual(expected: "alice", actual: decision.NpcId);
        }

        [Test]
        public void TwoNpcsWithTheSameName_TheNearerOneAnswers()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?", speakerPosition: Origin),
                Candidate(id: "bob-far", name: "Bob", position: new NpcPosition(x: 10d, y: 0d, z: 0d)),
                Candidate(id: "bob-near", name: "Bob", position: new NpcPosition(x: 2d, y: 0d, z: 0d)));

            Assert.AreEqual(expected: "bob-near", actual: decision.NpcId);
        }

        [Test]
        public void ANameInsideAnotherWord_DoesNotAddressTheNpc()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bobby went home",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: Origin));

            Assert.IsFalse(condition: decision.IsAddressed);
        }

        [Test]
        public void AnAliasAddressesTheNpc_CaseInsensitively()
        {
            NpcAddressCandidate farmer = new(npcId: "bob", names: new[] { "Bob", "farmer" },
                rules: new NpcAddressingRules(), position: Origin, conversationPartnerId: "",
                conversationAtSeconds: 0d);

            NpcAddressDecision decision =
                Decide(
                    line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Hey FARMER!",
                        speakerPosition: Origin), farmer);

            Assert.AreEqual(expected: "bob", actual: decision.NpcId);
        }

        [Test]
        public void ANamedNpcOutOfHearingRange_DoesNotAnswer()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob!", speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: new NpcPosition(x: 100d, y: 0d, z: 0d)));

            Assert.IsFalse(condition: decision.IsAddressed);
            Assert.AreEqual(expected: NpcIgnoreReason.OutOfRange, actual: decision.IgnoreReason);
            Assert.AreEqual(expected: "bob", actual: decision.NpcId,
                message: "The refusal names the NPC that was out of reach.");
        }

        [Test]
        public void ANamedNpcWithoutKnownPositions_AnswersWhateverTheDistanceRule()
        {
            NpcAddressDecision decision = Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob!"),
                Candidate(id: "bob", name: "Bob", position: new NpcPosition(x: 100d, y: 0d, z: 0d)));

            Assert.AreEqual(expected: "bob", actual: decision.NpcId);
        }

        [Test]
        public void LineOfSight_BlocksANamedNpc_WhenTheRuleRequiresIt()
        {
            NpcAddressingRules rules = new() { RequireLineOfSight = true };
            NpcAddressCandidate bob = new(npcId: "bob", names: new[] { "Bob" }, rules: rules,
                position: new NpcPosition(x: 3d, y: 0d, z: 0d), conversationPartnerId: "", conversationAtSeconds: 0d);

            NpcAddressDecision blocked = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "Bob?", speakerPosition: Origin),
                candidates: new[] { bob }, nowSeconds: 0d, lineOfSight: new WallLineOfSight());
            NpcAddressDecision open = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "Bob?", speakerPosition: Origin),
                candidates: new[] { bob }, nowSeconds: 0d, lineOfSight: OpenNpcLineOfSight.Instance);

            Assert.AreEqual(expected: NpcIgnoreReason.NoLineOfSight, actual: blocked.IgnoreReason);
            Assert.AreEqual(expected: "bob", actual: open.NpcId);
        }

        [Test]
        public void AFollowUpWithoutAName_GoesToTheConversationPartner_WithinTheWindow()
        {
            NpcAddressCandidate bob = new(npcId: "bob", names: new[] { "Bob" },
                rules: new NpcAddressingRules { FollowUpSeconds = 20d },
                position: Origin, conversationPartnerId: "p1", conversationAtSeconds: 100d);

            NpcAddressDecision inWindow = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "and the price?",
                    speakerPosition: Origin),
                candidates: new[] { bob }, nowSeconds: 110d, lineOfSight: null);
            NpcAddressDecision expired = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "and the price?",
                    speakerPosition: Origin),
                candidates: new[] { bob }, nowSeconds: 130d, lineOfSight: null);
            NpcAddressDecision otherSpeaker = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p2", speakerName: "A", text: "and the price?",
                    speakerPosition: Origin),
                candidates: new[] { bob }, nowSeconds: 110d, lineOfSight: null);

            Assert.AreEqual(expected: NpcAddressReason.FollowUp, actual: inWindow.Reason);
            Assert.IsFalse(condition: expired.IsAddressed, message: "The follow-up window closed.");
            Assert.IsFalse(condition: otherSpeaker.IsAddressed,
                message: "Somebody else's conversation is not a follow-up.");
        }

        [Test]
        public void NamingAnotherNpc_WinsOverAFollowUp()
        {
            NpcAddressCandidate bob = new(npcId: "bob", names: new[] { "Bob" }, rules: new NpcAddressingRules(),
                position: Origin, conversationPartnerId: "p1", conversationAtSeconds: 100d);
            NpcAddressCandidate alice = Candidate(id: "alice", name: "Alice", position: Origin);

            NpcAddressDecision decision = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "Alice, hi", speakerPosition: Origin),
                candidates: new[] { bob, alice }, nowSeconds: 101d, lineOfSight: null);

            Assert.AreEqual(expected: "alice", actual: decision.NpcId);
        }

        [Test]
        public void AnInteraction_GoesToItsTarget_InsideTheInteractionRadius()
        {
            NpcAddressDecision near = Decide(
                line: NpcHeardLine.Interaction(npcId: "bob", speakerId: "p1", speakerName: "S", text: "hello",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: new NpcPosition(x: 2d, y: 0d, z: 0d)));
            NpcAddressDecision far = Decide(
                line: NpcHeardLine.Interaction(npcId: "bob", speakerId: "p1", speakerName: "S", text: "hello",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: new NpcPosition(x: 50d, y: 0d, z: 0d)));
            NpcAddressDecision unknown = Decide(
                line: NpcHeardLine.Interaction(npcId: "ghost", speakerId: "p1", speakerName: "S", text: "hello",
                    speakerPosition: Origin),
                Candidate(id: "bob", name: "Bob", position: Origin));

            Assert.AreEqual(expected: NpcAddressReason.Interaction, actual: near.Reason);
            Assert.AreEqual(expected: NpcIgnoreReason.OutOfRange, actual: far.IgnoreReason);
            Assert.AreEqual(expected: NpcIgnoreReason.UnknownNpc, actual: unknown.IgnoreReason);
        }

        [Test]
        public void AnUnaddressedLine_GoesToTheNearestListener_OnlyWhenTheRuleIsOn()
        {
            NpcAddressingRules listening = new() { AnswerUnaddressedWithin = 5d };
            NpcAddressCandidate near = new(npcId: "near", names: new[] { "Near" }, rules: listening,
                position: new NpcPosition(x: 2d, y: 0d, z: 0d), conversationPartnerId: "", conversationAtSeconds: 0d);
            NpcAddressCandidate nearer = new(npcId: "nearer", names: new[] { "Nearer" }, rules: listening,
                position: new NpcPosition(x: 1d, y: 0d, z: 0d), conversationPartnerId: "",
                conversationAtSeconds: 0d);
            NpcAddressCandidate deaf = Candidate(id: "deaf", name: "Deaf",
                position: new NpcPosition(x: 0.5d, y: 0d, z: 0d));

            NpcAddressDecision decision = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "anyone here?",
                    speakerPosition: Origin),
                candidates: new[] { near, nearer, deaf }, nowSeconds: 0d, lineOfSight: null);
            NpcAddressDecision tooFar = _arbiter.Decide(
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "anyone here?",
                    speakerPosition: new NpcPosition(x: 40d, y: 0d, z: 0d)),
                candidates: new[] { near, nearer, deaf }, nowSeconds: 0d, lineOfSight: null);

            Assert.AreEqual(expected: NpcAddressReason.Proximity, actual: decision.Reason);
            Assert.AreEqual(expected: "nearer", actual: decision.NpcId);
            Assert.IsFalse(condition: tooFar.IsAddressed);
        }

        [Test]
        public void AnEmptyLine_IsIgnored()
        {
            NpcAddressDecision decision =
                Decide(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "S", text: "   "),
                    Candidate(id: "bob", name: "Bob", position: Origin));

            Assert.AreEqual(expected: NpcIgnoreReason.EmptyLine, actual: decision.IgnoreReason);
        }

        private NpcAddressDecision Decide(NpcHeardLine line, params NpcAddressCandidate[] candidates)
        {
            return _arbiter.Decide(line: line, candidates: new List<NpcAddressCandidate>(collection: candidates),
                nowSeconds: 0d, lineOfSight: null);
        }

        private static NpcAddressCandidate Candidate(string id, string name, NpcPosition? position)
        {
            return new NpcAddressCandidate(npcId: id, names: new[] { name }, rules: new NpcAddressingRules(),
                position: position, conversationPartnerId: "", conversationAtSeconds: 0d);
        }

        private sealed class WallLineOfSight : INpcLineOfSight
        {
            public bool CanSee(NpcPosition from, NpcPosition to)
            {
                return false;
            }
        }
    }
}
