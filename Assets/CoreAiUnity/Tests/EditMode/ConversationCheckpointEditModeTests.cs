using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The append-only history with checkpoints (<see cref="CheckpointConversationContextManager"/>): the anchor survives
    /// restarts, repeated identical messages and a bounded store's eviction; a compaction writes one frozen summary;
    /// the window is only the fallback when no summary can be written; and the checkpoint goes through the summary
    /// store's compare-and-save like the rolling summary did.
    /// </summary>
    [TestFixture]
    public sealed class ConversationCheckpointEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY detached: the async assertions below block the calling thread until the awaited delegate finishes;
        /// under Unity's SynchronizationContext the continuation would be posted back to that blocked thread.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        // ---------------------------------------------------------------- the stored form

        [Test]
        public void Checkpoint_EncodeDecode_RoundTripsEveryField()
        {
            ChatMessage[] history = Messages(count: 12, stamp: 1000);
            ConversationCheckpoint written = ConversationCheckpoint.Capture(summary: "1. Task: build a tower.",
                history: history, anchorMessages: 10, unsummarizedMessages: 3, createdAtUnixSeconds: 42,
                lastCompactionError: "HTTP 503; retry ] later");

            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: written.Encode(),
                checkpoint: out ConversationCheckpoint read));
            Assert.AreEqual(expected: "1. Task: build a tower.", actual: read.Summary);
            Assert.AreEqual(expected: 10, actual: read.AnchorMessages);
            Assert.AreEqual(expected: 3, actual: read.UnsummarizedMessages);
            Assert.AreEqual(expected: 42, actual: read.CreatedAtUnixSeconds);
            Assert.AreEqual(expected: "HTTP 503; retry ] later", actual: read.LastCompactionError);
            CollectionAssert.AreEqual(expected: written.TailHashes, actual: read.TailHashes);
            Assert.AreEqual(expected: "1. Task: build a tower.",
                actual: ConversationCheckpoint.StripMarker(stored: written.Encode()));
        }

        [Test]
        public void Checkpoint_LegacyAndMalformedText_IsNotACheckpoint()
        {
            Assert.IsFalse(condition: ConversationCheckpoint.TryDecode(stored: "", checkpoint: out _));
            Assert.IsFalse(condition: ConversationCheckpoint.TryDecode(stored: "plain summary", checkpoint: out _));
            Assert.IsTrue(condition: ConversationCheckpoint.IsLegacySummary(stored: "plain summary"));
            Assert.IsFalse(condition: ConversationCheckpoint.TryDecode(
                stored: "x\n[checkpoint:v2:n=1;h=XYZ;t=1;c=1;u=0;at=1;e=]", checkpoint: out _),
                message: "A hash that is not 12 lowercase hex digits is not an anchor.");
            Assert.AreEqual(expected: "old prose",
                actual: ConversationCheckpoint.StripMarker(stored: "old prose\n[fold:v1:0123456789ab]"));
        }

        // ---------------------------------------------------------------- the anchor

        [Test]
        public void Anchor_RepeatedIdenticalMessages_StaysAtItsPosition()
        {
            List<ChatMessage> history = new();
            for (int i = 0; i < 10; i++)
            {
                history.Add(item: Message(role: "user", content: "ok", stamp: 500));
                history.Add(item: Message(role: "assistant", content: "done", stamp: 500));
            }

            ConversationCheckpoint checkpoint = ConversationCheckpoint.Capture(summary: "s",
                history: history.ToArray(), anchorMessages: 12, unsummarizedMessages: 0, createdAtUnixSeconds: 1);
            for (int i = 0; i < 4; i++) history.Add(item: Message(role: "user", content: "ok", stamp: 500));

            ConversationCheckpointPosition position =
                ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: history.ToArray());

            Assert.AreEqual(expected: 12, actual: position.WindowStart,
                message: "The same eight messages repeat everywhere; only the position tells the anchor apart, and " +
                         "nothing was evicted, so it holds.");
            Assert.AreEqual(expected: ConversationAnchorMatch.Position, actual: position.Match);
        }

        [Test]
        public void Anchor_BoundedStoreEvictsTheOldest_TheAnchorMovesWithThem()
        {
            List<ChatMessage> history = new(collection: Messages(count: 14, stamp: 1000));
            ConversationCheckpoint checkpoint = ConversationCheckpoint.Capture(summary: "s",
                history: history.ToArray(), anchorMessages: 12, unsummarizedMessages: 0, createdAtUnixSeconds: 1);
            history.RemoveRange(index: 0, count: 5);
            history.Add(item: Message(role: "user", content: "after-1", stamp: 2000));
            history.Add(item: Message(role: "user", content: "after-2", stamp: 2000));

            ConversationCheckpointPosition position =
                ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: history.ToArray());

            Assert.AreEqual(expected: 7, actual: position.WindowStart);
            Assert.AreEqual(expected: ConversationAnchorMatch.Timestamp, actual: position.Match);
            Assert.AreEqual(expected: "m12", actual: history[index: position.WindowStart].Content);
        }

        [Test]
        public void Anchor_EvictionAndRepetitionInOneSecond_UsesTheTieCount()
        {
            List<ChatMessage> history = new();
            for (int i = 0; i < 4; i++) history.Add(item: Message(role: "user", content: "early-" + i, stamp: 10));
            for (int i = 0; i < 6; i++) history.Add(item: Message(role: "user", content: "ok", stamp: 20));
            ConversationCheckpoint checkpoint = ConversationCheckpoint.Capture(summary: "s",
                history: history.ToArray(), anchorMessages: 10, unsummarizedMessages: 0, createdAtUnixSeconds: 1);
            for (int i = 0; i < 4; i++) history.Add(item: Message(role: "user", content: "ok", stamp: 20));
            history.RemoveRange(index: 0, count: 2);

            ConversationCheckpointPosition position =
                ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: history.ToArray());

            Assert.AreEqual(expected: 8, actual: position.WindowStart,
                message: "Older messages survive, so the six identical ones of the anchor's second are all still there.");
        }

        [Test]
        public void Anchor_EveryCoveredMessageEvicted_SendsEverything()
        {
            ChatMessage[] history = { Message(role: "user", content: "later", stamp: 9000) };
            ConversationCheckpoint checkpoint = ConversationCheckpoint.Capture(summary: "s",
                history: Messages(count: 5, stamp: 1000), anchorMessages: 5, unsummarizedMessages: 0,
                createdAtUnixSeconds: 1);

            ConversationCheckpointPosition position =
                ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: history);

            Assert.AreEqual(expected: 0, actual: position.WindowStart);
            Assert.AreEqual(expected: ConversationAnchorMatch.Evicted, actual: position.Match);
        }

        [Test]
        public void Anchor_FallbackWindow_CoveredEndIsBeforeTheWindow()
        {
            ChatMessage[] history = Messages(count: 10, stamp: 1000);
            ConversationCheckpoint checkpoint = ConversationCheckpoint.Capture(summary: "s", history: history,
                anchorMessages: 7, unsummarizedMessages: 3, createdAtUnixSeconds: 1);

            ConversationCheckpointPosition position =
                ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: history);

            Assert.AreEqual(expected: 7, actual: position.WindowStart);
            Assert.AreEqual(expected: 4, actual: position.CoveredEnd);
        }

        // ---------------------------------------------------------------- compaction

        [Test]
        public async Task BelowThreshold_SendsEverything_WritesNothing()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ConversationContextSnapshot snapshot = await Build(store: store, history: Messages(count: 6, stamp: 1000),
                args: Args(summarizer: summarizer));

            Assert.AreEqual(expected: ConversationCompactionOutcome.None, actual: snapshot.CompactionOutcome);
            Assert.AreEqual(expected: 6, actual: snapshot.RecentMessages.Length);
            Assert.AreEqual(expected: 0, actual: summarizer.Calls);
            Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "r"));
        }

        [Test]
        public async Task Threshold_CompactsOnce_TheSummaryIsFrozen_AndTheHistoryOnlyGrowsAfterIt()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            List<ChatMessage> history = new(collection: Messages(count: 30, stamp: 1000));

            ConversationContextSnapshot first = await Build(store: store, history: history.ToArray(),
                args: Args(summarizer: summarizer, window: 1000));
            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: first.CompactionOutcome);
            Assert.AreEqual(expected: ConversationCompactionReason.Threshold, actual: first.CompactionReason);
            Assert.AreEqual(expected: 30, actual: first.CompactedMessageCount);
            Assert.AreEqual(expected: 0, actual: first.RecentMessages.Length);
            string summary = first.Summary;
            StringAssert.StartsWith(expected: "SUMMARY 1", actual: summary);
            StringAssert.Contains(expected: ConversationCompactionPrompts.LastRequestHeading + "\nm28",
                actual: summary, message: "The last user request is kept verbatim by the harness, not the model.");

            for (int turn = 0; turn < 5; turn++)
            {
                history.Add(item: Message(role: "user", content: "next-" + turn, stamp: 2000 + turn));
                ConversationContextSnapshot later = await Build(store: store, history: history.ToArray(),
                    args: Args(summarizer: summarizer, window: 1000));
                Assert.AreEqual(expected: ConversationCompactionOutcome.None, actual: later.CompactionOutcome);
                Assert.AreEqual(expected: summary, actual: later.Summary,
                    message: "The summary is written once and sent byte for byte until the next compaction.");
                CollectionAssert.AreEqual(expected: history.Skip(count: 30).Select(m => m.Content),
                    actual: later.RecentMessages.Select(m => m.Content));
            }

            Assert.AreEqual(expected: 1, actual: summarizer.Calls);
        }

        [Test]
        public async Task SecondCompaction_ReplacesTheSummaryTogetherWithWhatFollowed()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            List<ChatMessage> history = new(collection: Messages(count: 30, stamp: 1000));
            await Build(store: store, history: history.ToArray(), args: Args(summarizer: summarizer, window: 1000));
            history.AddRange(collection: Messages(count: 30, stamp: 3000, prefix: "n"));

            ConversationContextSnapshot second = await Build(store: store, history: history.ToArray(),
                args: Args(summarizer: summarizer, window: 1000));

            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: second.CompactionOutcome);
            Assert.AreEqual(expected: 30, actual: second.CompactedMessageCount);
            StringAssert.StartsWith(expected: "SUMMARY 2", actual: second.Summary);
            StringAssert.StartsWith(expected: "SUMMARY 1", actual: summarizer.LastInput.PriorSummary,
                message: "The summarizer sees the previous summary at the head of the conversation it replaces.");
            Assert.AreEqual(expected: 30, actual: summarizer.LastInput.PromptMessages.Count);
        }

        [Test]
        public async Task MessageLimit_CompactsWithoutReachingTheTokenThreshold()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ConversationContextBuildArgs args = Args(summarizer: summarizer);
            args.MaxMessagesBeforeCompaction = 4;

            ConversationContextSnapshot snapshot = await Build(store: store, history: Messages(count: 5, stamp: 1000),
                args: args);

            Assert.AreEqual(expected: ConversationCompactionReason.MessageCount, actual: snapshot.CompactionReason);
            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: snapshot.CompactionOutcome);
        }

        [Test]
        public async Task SummaryFails_TheWindowIsTheFallback_AnchoredUntilTheNextAttempt_WhichSummarizesItsGap()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new() { FailNext = 1 };
            List<ChatMessage> history = new(collection: Messages(count: 30, stamp: 1000));

            ConversationContextSnapshot fallback = await Build(store: store, history: history.ToArray(),
                args: Args(summarizer: summarizer, window: 1000));
            Assert.AreEqual(expected: ConversationCompactionOutcome.FallbackWindow, actual: fallback.CompactionOutcome);
            Assert.Greater(arg1: fallback.FallbackDroppedMessageCount, arg2: 1, message: "One large step.");
            Assert.AreEqual(expected: "the model is down", actual: fallback.CompactionError);
            Assert.IsTrue(condition: fallback.Notes.Any(note => note.Contains(value: "fallback window")),
                message: "Recorded, never silent.");
            int windowStart = 30 - fallback.RecentMessages.Length;

            history.Add(item: Message(role: "user", content: "after", stamp: 5000));
            ConversationContextSnapshot next = await Build(store: store, history: history.ToArray(),
                args: Args(summarizer: summarizer, window: 1000));
            Assert.AreEqual(expected: ConversationCompactionOutcome.None, actual: next.CompactionOutcome);
            Assert.AreEqual(expected: history[index: windowStart].Content, actual: next.RecentMessages[0].Content,
                message: "The window stays put until the next attempt.");
            Assert.AreEqual(expected: windowStart, actual: next.UnsummarizedMessageCount);

            history.AddRange(collection: Messages(count: 20, stamp: 6000, prefix: "z"));
            ConversationContextSnapshot retried = await Build(store: store, history: history.ToArray(),
                args: Args(summarizer: summarizer, window: 1000));
            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: retried.CompactionOutcome);
            Assert.AreEqual(expected: windowStart, actual: summarizer.LastInput.UnsummarizedMessages.Count,
                message: "The compaction after a fallback window summarizes the messages the window skipped.");
            Assert.AreEqual(expected: 0, actual: retried.UnsummarizedMessageCount);
        }

        [Test]
        public async Task Fallback_KeepsHalfOfTheConversationsRoom_NotHalfOfTheWholeThreshold()
        {
            // 1,000-token window, threshold 800, fixed part 250: the conversation's room is 550, half of it 275 (13
            // messages of 20). Half of the whole threshold minus the fixed part would have kept only 7.
            RecordingSummarizer summarizer = new() { FailNext = 1 };

            ConversationContextSnapshot fallback = await Build(store: new InMemoryConversationSummaryStore(),
                history: Messages(count: 30, stamp: 1000), args: Args(summarizer: summarizer, window: 1000));

            Assert.AreEqual(expected: ConversationCompactionOutcome.FallbackWindow, actual: fallback.CompactionOutcome);
            Assert.AreEqual(expected: 13, actual: fallback.RecentMessages.Length);
        }

        [Test]
        public async Task TinyRoom_AfterTheFirstSummary_CompactionsWaitForASummarysWorthOfConversation()
        {
            // 300-token window, threshold 240, fixed part 250: no room at all, so every request is over the threshold.
            // The first compaction still shrinks the history; after it, compacting every turn would only rewrite the
            // prefix, so the next one waits for the summary budget (100 tokens = 5 messages) of new conversation.
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ConversationContextBuildArgs args = Args(summarizer: summarizer, window: 300);
            args.MaxSummaryTokens = 100;
            List<ChatMessage> history = new(collection: Messages(count: 3, stamp: 1000));
            List<ConversationCompactionOutcome> outcomes = new();

            outcomes.Add(item: (await Build(store: store, history: history.ToArray(), args: args)).CompactionOutcome);
            for (int turn = 0; turn < 6; turn++)
            {
                history.Add(item: Message(role: "user", content: "next-" + turn, stamp: 2000 + turn));
                outcomes.Add(item: (await Build(store: store, history: history.ToArray(), args: args)).CompactionOutcome);
            }

            CollectionAssert.AreEqual(expected: new[]
            {
                ConversationCompactionOutcome.Compacted, ConversationCompactionOutcome.None,
                ConversationCompactionOutcome.None, ConversationCompactionOutcome.None,
                ConversationCompactionOutcome.None, ConversationCompactionOutcome.Compacted,
                ConversationCompactionOutcome.None
            }, actual: outcomes);
            Assert.AreEqual(expected: 2, actual: summarizer.Calls);
        }

        [Test]
        public async Task AutomaticCompactionOff_TakesTheFallback_AndFallbackNone_SendsEverything()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ConversationContextBuildArgs off = Args(summarizer: summarizer, window: 1000);
            off.AutoCompaction = false;

            ConversationContextSnapshot window = await Build(store: store, history: Messages(count: 30, stamp: 1000),
                args: off);
            Assert.AreEqual(expected: ConversationCompactionOutcome.FallbackWindow, actual: window.CompactionOutcome);
            Assert.AreEqual(expected: "automatic compaction is off", actual: window.CompactionError);

            InMemoryConversationSummaryStore other = new();
            off.Fallback = ConversationCompactionFallback.None;
            ConversationContextSnapshot whole = await Build(store: other, history: Messages(count: 30, stamp: 1000),
                args: off);
            Assert.AreEqual(expected: ConversationCompactionOutcome.NotCompacted, actual: whole.CompactionOutcome);
            Assert.AreEqual(expected: 30, actual: whole.RecentMessages.Length);
            Assert.AreEqual(expected: 0, actual: summarizer.Calls);
            Assert.AreEqual(expected: "", actual: other.LoadSummary(roleId: "r"), message: "Nothing to persist.");
        }

        [Test]
        public async Task Requested_CompactsBelowTheThreshold_WithTheInstruction_AndWithAutomaticCompactionOff()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ConversationContextBuildArgs args = Args(summarizer: summarizer);
            args.AutoCompaction = false;
            args.ForceCompaction = true;
            args.CompactionInstruction = "keep the build plan";

            ConversationContextSnapshot snapshot = await Build(store: store, history: Messages(count: 4, stamp: 1000),
                args: args);

            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: snapshot.CompactionOutcome);
            Assert.AreEqual(expected: "keep the build plan", actual: summarizer.LastInput.Instruction);
            StringAssert.Contains(expected: "keep the build plan",
                actual: ConversationCompactionPrompts.BuildInstruction(input: summarizer.LastInput));

            ConversationContextSnapshot again = await Build(store: store, history: Messages(count: 4, stamp: 1000),
                args: args);
            Assert.AreEqual(expected: ConversationCompactionOutcome.NothingToCompact, actual: again.CompactionOutcome);
        }

        [Test]
        public async Task ContextOverflow_DropsWithoutASummary()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            // WHY 300: the orchestrator bounds a retry's window by the refusal (here below the fixed part), so the
            // conversation loses a quarter in one step.
            ConversationContextBuildArgs args = Args(summarizer: summarizer, window: 300);
            args.ContextRetryLevel = 1;

            ConversationContextSnapshot snapshot = await Build(store: store, history: Messages(count: 10, stamp: 1000),
                args: args);

            Assert.AreEqual(expected: ConversationCompactionReason.ContextOverflow, actual: snapshot.CompactionReason);
            Assert.AreEqual(expected: ConversationCompactionOutcome.FallbackWindow, actual: snapshot.CompactionOutcome);
            Assert.AreEqual(expected: 0, actual: summarizer.Calls,
                message: "The summarizing request would repeat the prefix the provider just refused.");
        }

        [Test]
        public async Task LiveResendTail_StaysOutOfTheSummary_AndInThePrompt()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ChatMessage[] history = Messages(count: 30, stamp: 1000)
                .Concat(second: new[] { Message(role: "user", content: "the resent question", stamp: 3000) }).ToArray();
            ConversationContextBuildArgs args = Args(summarizer: summarizer, window: 1000);
            args.HistoryEndsWithLivePayload = true;

            ConversationContextSnapshot snapshot = await Build(store: store, history: history, args: args);

            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: snapshot.CompactionOutcome);
            Assert.IsFalse(condition: summarizer.LastInput.PromptMessages.Any(m => m.Content == "the resent question"));
            StringAssert.DoesNotContain(expected: "the resent question", actual: snapshot.Summary);
            Assert.AreEqual(expected: "the resent question", actual: snapshot.RecentMessages.Single().Content);
        }

        [Test]
        public async Task LiveResendWithPruning_KeepsFirstOfIdenticalRowsInSummary()
        {
            InMemoryConversationSummaryStore store = new();
            RecordingSummarizer summarizer = new();
            ChatMessage[] history =
            {
                Message(role: "user", content: "same request", stamp: 100),
                Message(role: "user", content: "same request", stamp: 100)
            };
            ConversationContextBuildArgs args = Args(summarizer: summarizer);
            args.HistoryEndsWithLivePayload = true;
            args.EnableContextPruning = true;
            args.ForceCompaction = true;

            await Build(store: store, history: history, args: args);

            Assert.AreEqual(expected: "same request", actual: summarizer.LastInput.PromptMessages.Single().Content);
        }

        [Test]
        public async Task OversizedFallbackGap_LeavesUnsubmittedRowsPending()
        {
            InMemoryConversationSummaryStore store = new();
            ChatMessage[] history = Messages(count: 12, stamp: 100);
            for (int i = 0; i < 10; i++)
                history[i].Content = $"Unique constraint {i}: " + new string(c: 'x', count: 750);
            store.SaveSummary(roleId: "r", summary: ConversationCheckpoint.Capture(summary: "",
                history: history, anchorMessages: 10, unsummarizedMessages: 10, createdAtUnixSeconds: 200).Encode());
            RecordingSummarizer summarizer = new();
            ConversationContextBuildArgs args = Args(summarizer: summarizer, window: 280);
            args.ForceCompaction = true;

            ConversationContextSnapshot snapshot = await Build(store: store, history: history, args: args);

            Assert.Less(arg1: snapshot.CompactedMessageCount, arg2: history.Length);
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: store.LoadSummary(roleId: "r"),
                checkpoint: out ConversationCheckpoint checkpoint));
            StringAssert.Contains(expected: "Unique constraint 0",
                actual: ConversationCompactionPrompts.BuildInstruction(input: summarizer.LastInput));
            Assert.Greater(arg1: checkpoint.UnsummarizedMessages, arg2: 0);
        }

        [Test]
        public void FallbackGapInstruction_StripsLegacyAssistantReasoning()
        {
            ConversationSummaryInput input = new()
            {
                UnsummarizedMessages = new[] { Message(role: "assistant",
                    content: "<think>private old reasoning</think>public old answer", stamp: 100) },
                UnsummarizedBudgetTokens = 100
            };
            string instruction = ConversationCompactionPrompts.BuildInstruction(input: input);
            StringAssert.DoesNotContain(expected: "private old reasoning", actual: instruction);
            StringAssert.Contains(expected: "public old answer", actual: instruction);
        }

        [Test]
        public async Task CompatibilityAsyncStore_CompetingCheckpointReportsTheWinner()
        {
            AsyncOnlySummaryStore store = new();
            store.LoadGate.SetResult(result: "");
            store.SaveGate.SetResult(result: true);
            ConversationContextBuildArgs args = Args(summarizer: new RecordingSummarizer());
            args.DeferSummaryPersistence = true;
            args.ForceCompaction = true;
            ChatMessage[] history = Messages(count: 5, stamp: 10);
            using ConversationContextSnapshot first = await Build(store: store, history: history, args: args);
            using ConversationContextSnapshot second = await Build(store: store, history: history, args: args);
            await second.CommitAsync();
            Assert.IsFalse(condition: await first.TryCommitAsync());

            Assert.AreEqual(expected: 1, actual: store.Saves);
            Assert.AreEqual(expected: ConversationCompactionOutcome.Compacted, actual: second.CompactionOutcome);
            Assert.AreEqual(expected: ConversationCompactionOutcome.NotCompacted, actual: first.CompactionOutcome);
        }

        [Test]
        public void LegacyAnchor_AmbiguousSameSecondRows_AreReplayed()
        {
            ChatMessage[] old = Enumerable.Repeat(element: Message(role: "user", content: "identical", stamp: 10),
                count: 8).ToArray();
            ConversationCheckpoint checkpoint = ConversationCheckpoint.Capture(summary: "s", history: old,
                anchorMessages: old.Length, unsummarizedMessages: 0, createdAtUnixSeconds: 100);
            for (int i = 0; i < old.Length; i++) old[i].Sequence = i + 3;

            Assert.AreEqual(expected: 0, actual: ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint,
                history: old).CoveredEnd);
        }

        [Test]
        public void SameSecondEviction_AfterCheckpointRoundTrip_KeepsNewIdenticalRows()
        {
            InMemoryAgentMemoryStore memory = new(maxChatHistoryMessages: 8);
            for (int i = 0; i < 8; i++)
                memory.AppendChatMessage(roleId: "r", role: "user", content: "identical");
            ChatMessage[] initial = memory.GetChatHistory(roleId: "r");
            for (int i = 0; i < initial.Length; i++) initial[i].Timestamp = 100;
            string checkpoint = ConversationCheckpoint.Capture(summary: "summary", history: initial,
                anchorMessages: 8, unsummarizedMessages: 0, createdAtUnixSeconds: 100).Encode();
            for (int i = 0; i < 2; i++)
                memory.AppendChatMessage(roleId: "r", role: "user", content: "identical");
            ChatMessage[] current = memory.GetChatHistory(roleId: "r");
            for (int i = 0; i < current.Length; i++) current[i].Timestamp = 100;

            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: checkpoint,
                checkpoint: out ConversationCheckpoint decoded));
            Assert.AreEqual(expected: 6, actual: ConversationCheckpointAnchor.Resolve(checkpoint: decoded,
                history: current).CoveredEnd);
        }

        [Test]
        public async Task Pruning_LeavesExactConsecutiveDuplicatesOut_AppendStable()
        {
            InMemoryConversationSummaryStore store = new();
            ConversationContextBuildArgs args = Args(summarizer: new RecordingSummarizer());
            args.EnableContextPruning = true;
            ChatMessage[] history =
            {
                Message(role: "user", content: "hi", stamp: 1), Message(role: "user", content: "hi", stamp: 1),
                Message(role: "assistant", content: "yes", stamp: 2)
            };

            ConversationContextSnapshot snapshot = await Build(store: store, history: history, args: args);

            Assert.AreEqual(expected: 2, actual: snapshot.RecentMessages.Length);
            Assert.AreEqual(expected: 1, actual: snapshot.PrunedMessageCount);
        }

        [Test]
        public async Task LegacyRollingSummary_IsMigratedOnceAtItsFoldPoint()
        {
            InMemoryConversationSummaryStore store = new();
            ChatMessage[] history = Messages(count: 8, stamp: 1000);
            store.SaveSummary(roleId: "r",
                summary: ConversationFoldMarker.Stamp(cleanSummary: "Previous conversation summary:\n- user: m0",
                    history: history, splitExclusive: 5));

            ConversationContextSnapshot snapshot = await Build(store: store, history: history,
                args: Args(summarizer: new RecordingSummarizer()));

            Assert.AreEqual(expected: "Previous conversation summary:\n- user: m0", actual: snapshot.Summary);
            CollectionAssert.AreEqual(expected: new[] { "m5", "m6", "m7" },
                actual: snapshot.RecentMessages.Select(m => m.Content));
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: store.LoadSummary(roleId: "r"),
                checkpoint: out ConversationCheckpoint migrated), message: "The migration writes a checkpoint once.");
            Assert.AreEqual(expected: 5, actual: migrated.AnchorMessages);
        }

        /// <summary>
        /// TODO 5153: an earlier version's rolling summary over the summary budget is migrated without its fold
        /// marker and stored within the budget, the line that says how much was cut included.
        /// </summary>
        [Test]
        public async Task LegacyRollingSummary_OverTheBudget_IsStoredWithinItWithoutTheFoldMarker()
        {
            InMemoryConversationSummaryStore store = new();
            ChatMessage[] history = Messages(count: 8, stamp: 1000);
            string longSummary = "Previous conversation summary:\n" +
                                 string.Join(separator: "\n", values: Enumerable.Range(start: 0, count: 80)
                                     .Select(i => "- user asked about item " + i));
            store.SaveSummary(roleId: "r",
                summary: ConversationFoldMarker.Stamp(cleanSummary: longSummary, history: history, splitExclusive: 5));
            ConversationContextBuildArgs args = Args(summarizer: new RecordingSummarizer());
            args.MaxSummaryTokens = 50;
            HeuristicTokenEstimator estimator = new();

            using ConversationContextSnapshot snapshot = await new CheckpointConversationContextManager(
                    summaryStore: store, tokenEstimator: estimator)
                .BuildSnapshotAsync(roleId: "r", history: history, roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(),
                    buildArgs: args, orchestrationTraceId: "t", cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: store.LoadSummary(roleId: "r"),
                checkpoint: out ConversationCheckpoint migrated), message: "The migration writes a checkpoint.");
            StringAssert.DoesNotContain(expected: "[fold:v1:", actual: migrated.Summary);
            StringAssert.Contains(expected: "item 79", actual: migrated.Summary, message: "the newest facts are kept");
            Assert.LessOrEqual(arg1: estimator.EstimateText(text: migrated.Summary), arg2: 50,
                message: "the stored summary, its cut line included, fits the summary budget");

            InMemoryConversationSummaryStore tiny = new();
            tiny.SaveSummary(roleId: "r",
                summary: ConversationFoldMarker.Stamp(cleanSummary: longSummary, history: history, splitExclusive: 5));
            args.MaxSummaryTokens = 1;
            using ConversationContextSnapshot oneToken = await new CheckpointConversationContextManager(
                    summaryStore: tiny, tokenEstimator: estimator)
                .BuildSnapshotAsync(roleId: "r", history: history, roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(),
                    buildArgs: args, orchestrationTraceId: "t", cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: tiny.LoadSummary(roleId: "r"),
                checkpoint: out ConversationCheckpoint smallest));
            Assert.LessOrEqual(arg1: estimator.EstimateText(text: smallest.Summary), arg2: 1,
                message: "a one-token budget is kept as well, without a cut line that alone would overrun it");
        }

        [Test]
        public void SynchronousPath_CannotSummarize_TakesTheFallback()
        {
            InMemoryConversationSummaryStore store = new();
            CheckpointConversationContextManager manager = new(summaryStore: store,
                tokenEstimator: new FlatTokenEstimator(perMessage: 20));

            using ConversationContextSnapshot snapshot = manager.BuildSnapshot(roleId: "r",
                history: Messages(count: 30, stamp: 1000), roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(),
                buildArgs: Args(summarizer: new RecordingSummarizer(), window: 1000));

            Assert.AreEqual(expected: ConversationCompactionOutcome.FallbackWindow, actual: snapshot.CompactionOutcome);
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: store.LoadSummary(roleId: "r"),
                checkpoint: out ConversationCheckpoint checkpoint));
            Assert.IsTrue(condition: checkpoint.HasFallbackWindow);
        }

        // ---------------------------------------------------------------- the store contract

        [Test]
        public async Task Commit_DeferredToTheOwner_AndConcurrentCommitsWriteOnce()
        {
            AsyncOnlySummaryStore store = new();
            store.LoadGate.SetResult(result: "");
            ConversationContextBuildArgs args = Args(summarizer: new RecordingSummarizer(), window: 1000);
            args.DeferSummaryPersistence = true;
            ConversationContextSnapshot snapshot = await new CheckpointConversationContextManager(summaryStore: store,
                    tokenEstimator: new FlatTokenEstimator(perMessage: 20))
                .BuildSnapshotAsync(roleId: "r", history: Messages(count: 30, stamp: 1000),
                    roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(), buildArgs: args, orchestrationTraceId: "t",
                    cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 0, actual: store.Saves);

            Task first = snapshot.CommitAsync();
            Task second = snapshot.CommitAsync();
            store.SaveGate.TrySetResult(result: true);
            await Task.WhenAll(first, second);
            await snapshot.CommitAsync();

            Assert.AreEqual(expected: 1, actual: store.Saves);
            Assert.AreEqual(expected: 0, actual: store.SyncCalls);
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: store.Saved, checkpoint: out _));
        }

        [Test]
        public async Task SyncOnlyBackend_RequiresTheExplicitAdapter()
        {
            RecordingSummaryStore store = new();
            CheckpointConversationContextManager strict = new(summaryStore: store);
            Exception failure = null;
            try
            {
                await strict.BuildSnapshotAsync(roleId: "r", history: Messages(count: 3, stamp: 1000),
                    roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(), buildArgs: Args(summarizer: null),
                    orchestrationTraceId: "t", cancellationToken: CancellationToken.None);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Assert.IsInstanceOf<NotSupportedException>(actual: failure);
            ConversationContextBuildArgs args = Args(summarizer: new RecordingSummarizer(), window: 1000);
            using ConversationContextSnapshot snapshot = await new CheckpointConversationContextManager(
                    summaryStore: new BlockingSyncSummaryStoreAsyncAdapter(inner: store),
                    tokenEstimator: new FlatTokenEstimator(perMessage: 20))
                .BuildSnapshotAsync(roleId: "r", history: Messages(count: 30, stamp: 1000),
                    roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(), buildArgs: args, orchestrationTraceId: "t",
                    cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 1, actual: store.SaveSummaryCalls);
        }

        // ---------------------------------------------------------------- the legacy fold-point probes

        [Test]
        public void FindFoldStart_LegacyFinalLineWatermark_StillMatches()
        {
            ChatMessage[] history =
            {
                Message(role: "user", content: "a", stamp: 1), Message(role: "assistant", content: "b", stamp: 1),
                Message(role: "user", content: "c", stamp: 1)
            };

            Assert.AreEqual(expected: 2, actual: ConversationBulletSummary.FindFoldStart(
                existingSummary: "Previous conversation summary:\n- user: a\n- assistant: b", history: history,
                splitExclusive: 3));
        }

        [Test]
        public void TruncationMarker_ClipPrefix_NamesTheDroppedCount_AndNeverSplitsASurrogatePair()
        {
            Assert.AreEqual(expected: "abc…[+3 chars]",
                actual: TruncationMarker.ClipPrefix(text: "abcdef", maxChars: 3, droppedChars: out int dropped));
            Assert.AreEqual(expected: 3, actual: dropped);
            Assert.AreEqual(expected: "abc", actual: TruncationMarker.ClipPrefix(text: "abc", maxChars: 10,
                droppedChars: out _));
            string clipped = TruncationMarker.ClipPrefix(text: "a😀b", maxChars: 2, droppedChars: out _);
            Assert.IsFalse(condition: char.IsHighSurrogate(c: clipped[index: 1]));
            Assert.LessOrEqual(arg1: TruncationMarker.ClipToFit(text: new string(c: 'x', count: 100), maxChars: 30,
                droppedChars: out _).Length, arg2: 30);
        }

        // ---------------------------------------------------------------- fixtures

        private static Task<ConversationContextSnapshot> Build(IConversationSummaryStore store, ChatMessage[] history,
            ConversationContextBuildArgs args)
        {
            return new CheckpointConversationContextManager(summaryStore: store,
                    tokenEstimator: new FlatTokenEstimator(perMessage: 20))
                .BuildSnapshotAsync(roleId: "r", history: history, roleConfig: new AgentMemoryPolicy.RoleMemoryConfig(),
                    buildArgs: args, orchestrationTraceId: "t", cancellationToken: CancellationToken.None);
        }

        /// <summary>
        /// Args for a 1,000-token window with 250 fixed tokens (20 tokens per message: thirty messages pass the 0.8
        /// threshold, ten do not), or no window at all.
        /// </summary>
        private static ConversationContextBuildArgs Args(RecordingSummarizer summarizer, int window = 0)
        {
            return new ConversationContextBuildArgs
            {
                ContextWindowTokens = window,
                FixedPromptTokens = 250,
                CompactionTriggerRatio = 0.8f,
                AutoCompaction = true,
                Fallback = ConversationCompactionFallback.DropOldest,
                Summarizer = summarizer == null ? null : summarizer.Summarize
            };
        }

        private static ChatMessage[] Messages(int count, long stamp, string prefix = "m")
        {
            return Enumerable.Range(start: 0, count: count)
                .Select(i => Message(role: i % 2 == 0 ? "user" : "assistant", content: prefix + i, stamp: stamp + i))
                .ToArray();
        }

        private static ChatMessage Message(string role, string content, long stamp)
        {
            return new ChatMessage { Role = role, Content = content, Timestamp = stamp };
        }

        private sealed class RecordingSummarizer
        {
            internal int Calls;
            internal int FailNext;
            internal ConversationSummaryInput LastInput;

            internal Task<ConversationSummaryOutput> Summarize(ConversationSummaryInput input,
                CancellationToken cancellationToken)
            {
                Calls++;
                LastInput = input;
                if (FailNext > 0)
                {
                    FailNext--;
                    return Task.FromResult(result: ConversationSummaryOutput.Failed(error: "the model is down"));
                }

                return Task.FromResult(result: new ConversationSummaryOutput
                    { Ok = true, Summary = "SUMMARY " + Calls, InputTokens = 900, CachedInputTokens = 800, OutputTokens = 40 });
            }
        }

        private sealed class FlatTokenEstimator : ITokenEstimator
        {
            private readonly int _perMessage;

            public FlatTokenEstimator(int perMessage)
            {
                _perMessage = Math.Max(val1: 1, val2: perMessage);
            }

            public int EstimateText(string text)
            {
                return string.IsNullOrEmpty(value: text) ? 0 : _perMessage;
            }
        }

        private sealed class RecordingSummaryStore : IConversationSummaryStore
        {
            private readonly Dictionary<string, string> _summaries = new(comparer: StringComparer.Ordinal);

            public int SaveSummaryCalls { get; private set; }

            public string LoadSummary(string roleId)
            {
                return _summaries.TryGetValue(key: roleId, value: out string summary) ? summary : "";
            }

            public void SaveSummary(string roleId, string summary)
            {
                SaveSummaryCalls++;
                _summaries[key: roleId] = summary;
            }

            public void ClearSummary(string roleId)
            {
                _summaries.Remove(key: roleId);
            }
        }

        private sealed class AsyncOnlySummaryStore : IConversationSummaryStore, IAsyncConversationSummaryStore
        {
            internal readonly TaskCompletionSource<string> LoadGate = new();
            internal readonly TaskCompletionSource<bool> SaveGate = new();
            internal int Saves;
            internal int SyncCalls;
            internal string Saved;

            public string LoadSummary(string roleId)
            {
                SyncCalls++;
                throw new InvalidOperationException(message: "Synchronous read was called.");
            }

            public void SaveSummary(string roleId, string summary)
            {
                SyncCalls++;
                throw new InvalidOperationException(message: "Synchronous write was called.");
            }

            public void ClearSummary(string roleId)
            {
                SyncCalls++;
                throw new InvalidOperationException(message: "Synchronous clear was called.");
            }

            public async Task<string> LoadSummaryAsync(string roleId, CancellationToken cancellationToken = default)
            {
                return Saved ?? await LoadGate.Task;
            }

            public async Task SaveSummaryAsync(string roleId, string summary,
                CancellationToken cancellationToken = default)
            {
                Saves++;
                await SaveGate.Task;
                Saved = summary;
            }

            public Task ClearSummaryAsync(string roleId, CancellationToken cancellationToken = default)
            {
                return Task.CompletedTask;
            }
        }
    }
}
