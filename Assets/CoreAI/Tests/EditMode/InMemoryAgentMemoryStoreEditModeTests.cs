using System;
using System.Collections.Generic;
using System.Threading;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Contract tests for the process-only memory/chat/transcript backing.</summary>
    public sealed class InMemoryAgentMemoryStoreEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread. Under
        /// Unity's SynchronizationContext that task's continuation is posted back to the very thread
        /// the wait is blocking, and the whole EditMode run hangs with no results file.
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

        [Test]
        public void SaveAndLoad_CloneMutableMemoryState()
        {
            InMemoryAgentMemoryStore store = new();
            AgentMemoryState input = new()
            {
                Memory = "original",
                Versions = new[]
                {
                    new AgentMemoryVersionSnapshot { Version = 1, ContentAfter = "original" }
                }
            };

            store.Save(roleId: "role", state: input);
            input.Memory = "mutated caller";
            input.Versions[0].ContentAfter = "mutated caller version";

            Assert.IsTrue(condition: store.TryLoad(roleId: "role", state: out AgentMemoryState first));
            Assert.AreEqual(expected: "original", actual: first.Memory);
            Assert.AreEqual(expected: "original", actual: first.Versions[0].ContentAfter);

            first.Memory = "mutated loaded copy";
            first.Versions[0].ContentAfter = "mutated loaded version";
            Assert.IsTrue(condition: store.TryLoad(roleId: "role", state: out AgentMemoryState second));
            Assert.AreEqual(expected: "original", actual: second.Memory);
            Assert.AreEqual(expected: "original", actual: second.Versions[0].ContentAfter);
        }

        [Test]
        public void ChatAndTranscript_AreBoundedChronological_AndClearedTogether()
        {
            InMemoryAgentMemoryStore store = new(maxChatHistoryMessages: 2, maxTranscriptEntries: 2);
            for (int i = 1; i <= 3; i++)
            {
                store.AppendChatMessage(roleId: "role", role: "user", content: $"chat-{i}", persistToDisk: true);
                store.AppendTranscriptEntry(roleId: "role", entry: new ConversationEntry
                {
                    Kind = ConversationEntryKind.User,
                    Key = "user",
                    Content = $"transcript-{i}"
                }, persistToDisk: true);
            }

            ChatMessage[] chat = store.GetChatHistory(roleId: "role");
            Assert.AreEqual(expected: 2, actual: chat.Length);
            Assert.AreEqual(expected: "chat-2", actual: chat[0].Content);
            Assert.AreEqual(expected: "chat-3", actual: chat[1].Content);
            Assert.AreEqual(expected: "chat-3",
                actual: store.GetChatHistory(roleId: "role", maxMessages: 1)[0].Content);

            IReadOnlyList<ConversationEntry> transcript = store.GetTranscriptEntries(roleId: "role", maxEntries: 0);
            Assert.AreEqual(expected: 2, actual: transcript.Count);
            Assert.AreEqual(expected: "transcript-2", actual: transcript[index: 0].Content);
            Assert.AreEqual(expected: "transcript-3", actual: transcript[index: 1].Content);
            transcript[index: 0].Content = "mutated caller";
            Assert.AreEqual(expected: "transcript-2",
                actual: store.GetTranscriptEntries(roleId: "role", maxEntries: 0)[index: 0].Content);

            store.ClearChatHistory(roleId: "role");
            Assert.AreEqual(expected: 0, actual: store.GetChatHistory(roleId: "role").Length);
            Assert.AreEqual(expected: 0, actual: store.GetTranscriptEntries(roleId: "role", maxEntries: 0).Count);
        }

        [Test]
        public void Clear_PreservesConversation_AndAtomicMutationPersistsMemory()
        {
            InMemoryAgentMemoryStore store = new();
            store.AppendChatMessage(roleId: "role", role: "user", content: "keep chat");
            store.AppendTranscriptEntry(roleId: "role", entry: new ConversationEntry { Content = "keep transcript" });
            store.Save(roleId: "role", state: new AgentMemoryState { Memory = "clear me" });

            store.Clear(roleId: "role");

            Assert.AreEqual(expected: AgentMemoryLoadStatus.NotFound,
                actual: store.TryLoadDetailed(roleId: "role", state: out AgentMemoryState cleared));
            Assert.IsNull(anObject: cleared);
            Assert.AreEqual(expected: "keep chat", actual: store.GetChatHistory(roleId: "role")[0].Content);
            Assert.AreEqual(expected: "keep transcript",
                actual: store.GetTranscriptEntries(roleId: "role", maxEntries: 0)[index: 0].Content);

            int result = store.MutateAsync(roleId: "role", state =>
                    {
                        state.Memory = "atomic";
                        return 42;
                    },
                    cancellationToken: CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.AreEqual(expected: 42, actual: result);
            Assert.IsTrue(condition: store.TryLoad(roleId: "role", state: out AgentMemoryState mutated));
            Assert.AreEqual(expected: "atomic", actual: mutated.Memory);
            Assert.Throws<OperationCanceledException>(() => store.MutateAsync(
                    roleId: "role",
                    _ => 0,
                    cancellationToken: new CancellationToken(canceled: true))
                .GetAwaiter()
                .GetResult());
        }
    }
}
