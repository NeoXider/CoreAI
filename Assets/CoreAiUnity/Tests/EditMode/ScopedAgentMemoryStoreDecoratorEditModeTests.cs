using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Logging;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The decorator maps role ids to scoped keys. The encoding must be injective: distinct scope tuples
    /// must never collide on the same key, or one user/session would read another's durable memory.
    /// </summary>
    public sealed class ScopedAgentMemoryStoreDecoratorEditModeTests
    {
        private sealed class KeyCapturingStore : IAgentMemoryStore
        {
            public readonly List<string> SavedKeys = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                SavedKeys.Add(item: roleId);
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<ChatMessage>();
            }
        }

        private sealed class CapturingLog : ILog
        {
            public readonly List<string> Messages = new();

            public void Debug(string message, string tag = null)
            {
                Messages.Add(item: message ?? "");
            }

            public void Info(string message, string tag = null)
            {
                Messages.Add(item: message ?? "");
            }

            public void Warn(string message, string tag = null)
            {
                Messages.Add(item: message ?? "");
            }

            public void Error(string message, string tag = null)
            {
                Messages.Add(item: message ?? "");
            }
        }

        private sealed class FixedScopeProvider : IAgentMemoryScopeProvider
        {
            private readonly AgentMemoryScope _scope;

            public FixedScopeProvider(AgentMemoryScope scope)
            {
                _scope = scope;
            }

            public AgentMemoryScope GetScope(string roleId)
            {
                return _scope;
            }
        }

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            public string UserId { get; set; } = "";

            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "host-app", userId: UserId, sessionId: "", topicId: "");
            }
        }

        private sealed class InMemoryCapabilityStore : IAgentMemoryStore, IConversationTranscriptStore
        {
            private readonly Dictionary<string, AgentMemoryState> _states = new(comparer: StringComparer.Ordinal);
            private readonly Dictionary<string, List<ChatMessage>> _history = new(comparer: StringComparer.Ordinal);

            private readonly Dictionary<string, List<ConversationEntry>> _transcripts =
                new(comparer: StringComparer.Ordinal);

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return _states.TryGetValue(key: roleId ?? "", value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                _states[key: roleId ?? ""] = state;
            }

            public void Clear(string roleId)
            {
                _states.Remove(key: roleId ?? "");
            }

            public void ClearChatHistory(string roleId)
            {
                _history.Remove(key: roleId ?? "");
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                string key = roleId ?? "";
                if (!_history.TryGetValue(key: key, value: out List<ChatMessage> messages))
                {
                    messages = new List<ChatMessage>();
                    _history[key: key] = messages;
                }

                messages.Add(item: new ChatMessage(role: role, content: content));
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return _history.TryGetValue(key: roleId ?? "", value: out List<ChatMessage> messages)
                    ? messages.ToArray()
                    : Array.Empty<ChatMessage>();
            }

            public void AppendTranscriptEntry(string roleId, ConversationEntry entry, bool persistToDisk = true)
            {
                string key = roleId ?? "";
                if (!_transcripts.TryGetValue(key: key, value: out List<ConversationEntry> entries))
                {
                    entries = new List<ConversationEntry>();
                    _transcripts[key: key] = entries;
                }

                entries.Add(item: entry);
            }

            public IReadOnlyList<ConversationEntry> GetTranscriptEntries(string roleId, int maxEntries)
            {
                return _transcripts.TryGetValue(key: roleId ?? "", value: out List<ConversationEntry> entries)
                    ? entries.ToArray()
                    : Array.Empty<ConversationEntry>();
            }
        }

        private sealed class KeyCapturingConversationStore : IConversationTranscriptStore, IConversationSummaryStore
        {
            public string TranscriptKey { get; private set; } = "";
            public string SummaryKey { get; private set; } = "";

            public void AppendTranscriptEntry(string roleId, ConversationEntry entry, bool persistToDisk = true)
            {
                TranscriptKey = roleId;
            }

            public IReadOnlyList<ConversationEntry> GetTranscriptEntries(string roleId, int maxEntries)
            {
                TranscriptKey = roleId;
                return Array.Empty<ConversationEntry>();
            }

            public string LoadSummary(string roleId)
            {
                SummaryKey = roleId;
                return "";
            }

            public void SaveSummary(string roleId, string summary)
            {
                SummaryKey = roleId;
            }

            public void ClearSummary(string roleId)
            {
                SummaryKey = roleId;
            }
        }

        private static string ScopedKeyFor(AgentMemoryScope scope, string roleId)
        {
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store,
                scopeProvider: new FixedScopeProvider(scope: scope));
            decorator.Save(roleId: roleId, state: new AgentMemoryState());
            return store.SavedKeys[index: 0];
        }

        [Test]
        public void ScopedKeys_AmbiguousUnderscorePlacement_DoNotCollide()
        {
            // Without an injective encoding these two distinct tuples both produced "...a___b...".
            string keyA =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: "a_", sessionId: "b", topicId: ""),
                    roleId: "role");
            string keyB =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: "a", sessionId: "_b", topicId: ""),
                    roleId: "role");

            Assert.AreNotEqual(expected: keyA, actual: keyB,
                message: "Distinct user/session tuples must map to distinct memory keys (isolation).");
        }

        [Test]
        public void EmptyScope_PreservesBareRoleKey()
        {
            string key = ScopedKeyFor(scope: AgentMemoryScope.Empty, roleId: "merchant");
            Assert.AreEqual(expected: "merchant", actual: key,
                message: "An empty scope must preserve the bare role id (unchanged default behavior).");
        }

        [Test]
        public void DistinctUsers_ProduceDistinctKeys()
        {
            string keyUser1 =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "t", userId: "user1", sessionId: "s", topicId: ""),
                    roleId: "role");
            string keyUser2 =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "t", userId: "user2", sessionId: "s", topicId: ""),
                    roleId: "role");
            Assert.AreNotEqual(expected: keyUser1, actual: keyUser2);
        }

        [Test]
        public void ScopedKeys_DifferentLossyValuesWithSameSanitizedText_DoNotCollide()
        {
            string dotted =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: "a.b", sessionId: "", topicId: ""),
                    roleId: "role");
            string slashed =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: "a/b", sessionId: "", topicId: ""),
                    roleId: "role");

            Assert.AreNotEqual(expected: dotted, actual: slashed);
        }

        [Test]
        public void ScopedKeys_PaddedAndUnpaddedOpaqueValues_ProduceDistinctKeys()
        {
            string padded =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: " user@x ", sessionId: "", topicId: ""),
                    roleId: "role");
            string unpadded =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: "user@x", sessionId: "", topicId: ""),
                    roleId: "role");

            Assert.AreNotEqual(expected: unpadded, actual: padded,
                message: "Scope values are exact host identities; whitespace must not merge distinct principals.");
        }

        [Test]
        public void ScopedKeys_AreOpaqueFullSha256Values()
        {
            string key =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "t", userId: "user1", sessionId: "s", topicId: ""),
                    roleId: "role");

            StringAssert.IsMatch(pattern: "^scope-v1-[0-9a-f]{64}$", actual: key);
            Assert.That(actual: key, expression: Does.Not.Contain(expected: "user1"));
            Assert.That(actual: key, expression: Does.Not.Contain(expected: "role"));
        }

        [Test]
        public void ScopedKeys_LowercaseGuid_IsNotPersistedInPlaintext()
        {
            const string userId = "01234567-89ab-cdef-0123-456789abcdef";
            string key = ScopedKeyFor(
                scope: new AgentMemoryScope(tenantId: "", userId: userId, sessionId: "", topicId: ""),
                roleId: "role");

            StringAssert.IsMatch(pattern: "^scope-v1-[0-9a-f]{64}$", actual: key);
            Assert.That(actual: key, expression: Does.Not.Contain(expected: userId));
        }

        [Test]
        public void ScopedKeys_LossyValueAndLiteralHashedValue_DoNotCollide()
        {
            string victim =
                ScopedKeyFor(scope: new AgentMemoryScope(tenantId: "", userId: "userX!", sessionId: "", topicId: ""),
                    roleId: "role");
            string attacker =
                ScopedKeyFor(
                    scope: new AgentMemoryScope(tenantId: "", userId: "userX_-c4a7037cc0ec", sessionId: "",
                        topicId: ""), roleId: "role");

            Assert.AreNotEqual(expected: victim, actual: attacker);
        }

        [Test]
        public void ScopedKeys_CaseOnlyUserIds_ProduceDifferentLowercaseFileSafeKeys()
        {
            string upper =
                ScopedKeyFor(
                    scope: new AgentMemoryScope(tenantId: "tenant", userId: "Student", sessionId: "session",
                        topicId: ""), roleId: "role");
            string lower =
                ScopedKeyFor(
                    scope: new AgentMemoryScope(tenantId: "tenant", userId: "student", sessionId: "session",
                        topicId: ""), roleId: "role");

            Assert.AreNotEqual(expected: upper, actual: lower);
            Assert.AreEqual(expected: upper.ToLowerInvariant(), actual: upper);
            Assert.AreEqual(expected: lower.ToLowerInvariant(), actual: lower);
        }

        [Test]
        public void FilePersistence_CaseOnlyUsers_CreateDistinctOpaqueFiles()
        {
            string directory = CreateTemporaryDirectory();
            try
            {
                MutableScopeProvider provider = new();
                using FileAgentMemoryStore fileStore = new(rootDirectory: directory);
                ScopedAgentMemoryStoreDecorator scoped = new(inner: fileStore, scopeProvider: provider);

                provider.UserId = "Student";
                scoped.Save(roleId: "Teacher", state: new AgentMemoryState { Memory = "upper" });
                provider.UserId = "student";
                scoped.Save(roleId: "Teacher", state: new AgentMemoryState { Memory = "lower" });

                string[] names = Directory.GetFiles(path: directory, searchPattern: "*.json")
                    .Select(selector: Path.GetFileName)
                    .OrderBy(value => value, comparer: StringComparer.Ordinal)
                    .ToArray();
                Assert.AreEqual(expected: 2, actual: names.Length,
                    message: "Case-only identities must not share one filename on case-insensitive filesystems.");
                foreach (string name in names)
                    StringAssert.IsMatch(pattern: "^key-v2-[0-9a-f]{64}\\.json$", actual: name);

                provider.UserId = "Student";
                Assert.IsTrue(condition: scoped.TryLoad(roleId: "Teacher", state: out AgentMemoryState upper));
                provider.UserId = "student";
                Assert.IsTrue(condition: scoped.TryLoad(roleId: "Teacher", state: out AgentMemoryState lower));
                Assert.AreEqual(expected: "upper", actual: upper.Memory);
                Assert.AreEqual(expected: "lower", actual: lower.Memory);
            }
            finally
            {
                Directory.Delete(path: directory, recursive: true);
            }
        }

        [Test]
        public void ScopedPersistence_DoesNotAutomaticallyClaimLegacyBareRoleData()
        {
            InMemoryCapabilityStore backing = new();
            backing.Save(roleId: "Teacher", state: new AgentMemoryState { Memory = "legacy-shared" });
            ScopedAgentMemoryStoreDecorator scoped = new(inner: backing, scopeProvider: new FixedScopeProvider(
                scope: new AgentMemoryScope(tenantId: "tenant", userId: "student", sessionId: "session", topicId: "")));

            Assert.IsFalse(condition: scoped.TryLoad(roleId: "Teacher", state: out _),
                message: "Legacy bare-role data needs an explicit host migration into a chosen scope.");
        }

        [Test]
        public void FileStores_ForcedWriteErrors_DoNotLogScopedKeyOrPii()
        {
            const string sentinel = "SENTINEL_STUDENT_PII_447188";
            string directory = CreateTemporaryDirectory();
            try
            {
                string blockingPath = Path.Combine(path1: directory, path2: "not-a-directory");
                File.WriteAllText(path: blockingPath, contents: "block directory creation");
                CapturingLog log = new();
                FixedScopeProvider provider = new(scope: new AgentMemoryScope(tenantId: "tenant", userId: sentinel,
                    sessionId: "session", topicId: "topic"));

                using (FileAgentMemoryStore memory = new(log: log, rootDirectory: blockingPath))
                {
                    new ScopedAgentMemoryStoreDecorator(inner: memory, scopeProvider: provider)
                        .Save(roleId: "Teacher", state: new AgentMemoryState { Memory = "value" });
                }

                using (FileConversationSummaryStore summaries = new(rootDirectory: blockingPath, log: log))
                {
                    // WHY a throw is expected here and not from the memory store: the summary store's
                    // contract is log-then-rethrow, so its caller decides whether a lost summary is
                    // fatal. What this test is about is the LOG — that it names a failure and carries
                    // neither the learner's id nor the derived scope key.
                    Assert.Catch<Exception>(() =>
                        new ScopedConversationSummaryStoreDecorator(inner: summaries, scopeProvider: provider)
                            .SaveSummary(roleId: "Teacher", summary: "summary"));
                }

                string joined = string.Join(separator: "\n", values: log.Messages);
                Assert.That(actual: joined, expression: Does.Contain(expected: "failed").IgnoreCase);
                Assert.That(actual: joined, expression: Does.Not.Contain(expected: sentinel));
                Assert.That(actual: joined, expression: Does.Not.Contain(expected: "scope-v1-"));
            }
            finally
            {
                // WHY: without this, an assertion failure above skips cleanup and leaks the blocking
                // file, so a machine with one aborted run dies in setup on every run after.
                if (Directory.Exists(path: directory)) Directory.Delete(path: directory, recursive: true);
            }
        }

        [Test]
        public void TranscriptEntries_DistinctUsersWithSameRole_AreIsolated()
        {
            MutableScopeProvider provider = new();
            IConversationTranscriptStore transcript = new ScopedConversationTranscriptStoreDecorator(
                inner: new InMemoryCapabilityStore(), scopeProvider: provider);

            provider.UserId = "student-a";
            transcript.AppendTranscriptEntry(roleId: "Teacher", entry: new ConversationEntry { Content = "a" },
                persistToDisk: false);
            provider.UserId = "student-b";
            Assert.AreEqual(expected: 0,
                actual: transcript.GetTranscriptEntries(roleId: "Teacher", maxEntries: 0).Count);
            transcript.AppendTranscriptEntry(roleId: "Teacher", entry: new ConversationEntry { Content = "b" },
                persistToDisk: false);

            provider.UserId = "student-a";
            Assert.AreEqual(expected: "a",
                actual: transcript.GetTranscriptEntries(roleId: "Teacher", maxEntries: 0)[index: 0].Content);
            provider.UserId = "student-b";
            Assert.AreEqual(expected: "b",
                actual: transcript.GetTranscriptEntries(roleId: "Teacher", maxEntries: 0)[index: 0].Content);
        }

        [Test]
        public async Task AtomicMutation_SerializesSameScopedKey_AndKeepsScopesIndependent()
        {
            MutableScopeProvider provider = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: new InMemoryCapabilityStore(),
                scopeProvider: provider);
            Assert.IsInstanceOf<IAtomicAgentMemoryStore>(actual: decorator);
            IAtomicAgentMemoryStore atomic = decorator;

            provider.UserId = "student-a";
            await IncrementConcurrently(atomic: atomic, roleId: "Teacher", count: 24);
            provider.UserId = "student-b";
            await IncrementConcurrently(atomic: atomic, roleId: "Teacher", count: 11);

            provider.UserId = "student-a";
            Assert.IsTrue(condition: decorator.TryLoad(roleId: "Teacher", state: out AgentMemoryState studentA));
            provider.UserId = "student-b";
            Assert.IsTrue(condition: decorator.TryLoad(roleId: "Teacher", state: out AgentMemoryState studentB));
            Assert.AreEqual(expected: "24", actual: studentA.Memory);
            Assert.AreEqual(expected: "11", actual: studentB.Memory);
        }

        [Test]
        public void ConversationSummary_DistinctUsersWithSameRole_AreIsolated()
        {
            MutableScopeProvider provider = new();
            InMemoryConversationSummaryStore backing = new();
            IConversationSummaryStore summaries =
                new ScopedConversationSummaryStoreDecorator(inner: backing, scopeProvider: provider);

            provider.UserId = "student-a";
            summaries.SaveSummary(roleId: "Teacher", summary: "summary-a");
            provider.UserId = "student-b";
            Assert.AreEqual(expected: "", actual: summaries.LoadSummary(roleId: "Teacher"));
            summaries.SaveSummary(roleId: "Teacher", summary: "summary-b");

            provider.UserId = "student-a";
            Assert.AreEqual(expected: "summary-a", actual: summaries.LoadSummary(roleId: "Teacher"));
            provider.UserId = "student-b";
            Assert.AreEqual(expected: "summary-b", actual: summaries.LoadSummary(roleId: "Teacher"));
        }

        [Test]
        public void ConversationSummary_EmptyScope_PreservesLegacyRoleKey()
        {
            InMemoryConversationSummaryStore backing = new();
            IConversationSummaryStore summaries = new ScopedConversationSummaryStoreDecorator(
                inner: backing, scopeProvider: new DefaultAgentMemoryScopeProvider());

            summaries.SaveSummary(roleId: "Teacher", summary: "legacy-summary");

            Assert.AreEqual(expected: "legacy-summary", actual: backing.LoadSummary(roleId: "Teacher"));
        }

        /// <summary>
        /// The anonymous local default actor ("local", empty scope) is what every host gets for free.
        /// It names nobody, so it must never redirect memory away from the scope the host declared:
        /// when it did, writes made inside a turn went to the bare-role file while reads outside the turn
        /// used the learner's scoped file, and the lesson silently vanished from that learner's history.
        /// </summary>
        [Test]
        public void AmbientDefaultLocalActor_DoesNotOverrideHostDeclaredScope()
        {
            AgentMemoryScope hostScope = new(tenantId: "host-app", userId: "student-42", sessionId: "lesson-1",
                topicId: "");
            FixedScopeProvider provider = new(scope: hostScope);
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store, scopeProvider: provider);

            decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            using (AgentMemoryScopeExecutionContext.Push(actorContext: DefaultLocalActorContext(roleId: "Teacher")))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            Assert.AreEqual(expected: store.SavedKeys[index: 0], actual: store.SavedKeys[index: 1],
                message: "Inside a turn the anonymous local actor must resolve the same key as outside it.");
            Assert.AreNotEqual(expected: "Teacher", actual: store.SavedKeys[index: 1],
                message: "A host-declared scope must survive the anonymous local actor default.");
        }

        [Test]
        public void AmbientDefaultLocalActor_WritesInsideTurn_StayInTheLearnerHistory()
        {
            FixedScopeProvider provider = new(scope: new AgentMemoryScope(tenantId: "host-app", userId: "student-42",
                sessionId: "lesson-1", topicId: ""));
            InMemoryCapabilityStore backing = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: backing, scopeProvider: provider);

            using (AgentMemoryScopeExecutionContext.Push(actorContext: DefaultLocalActorContext(roleId: "Teacher")))
            {
                decorator.AppendChatMessage(roleId: "Teacher", role: "assistant", content: "lesson turn",
                    persistToDisk: false);
            }

            ChatMessage[] history = decorator.GetChatHistory(roleId: "Teacher");
            Assert.AreEqual(expected: 1, actual: history.Length,
                message: "A turn written under the anonymous local actor must be readable from the learner scope.");
            Assert.AreEqual(expected: "lesson turn", actual: history[0].Content);
        }

        [Test]
        public void AmbientNamedActor_StillOwnsItsDurableKey_RegardlessOfHostScope()
        {
            FixedScopeProvider provider = new(scope: new AgentMemoryScope(tenantId: "host-app", userId: "student-42",
                sessionId: "lesson-1", topicId: ""));
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store, scopeProvider: provider);
            LocalActorIdentityProvider named = new(
                actorId: "durable-actor",
                sessionId: "connection-1",
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);

            using (AgentMemoryScopeExecutionContext.Push(actorContext: named.GetActorContext(roleId: "Teacher")))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            StringAssert.IsMatch(pattern: "^actor-v1-[0-9a-f]{64}$", actual: store.SavedKeys[index: 0]);
        }

        [Test]
        public void AmbientDefaultLocalActor_CarryingItsOwnScope_UsesThatScope()
        {
            AgentMemoryScope turnScope = new(tenantId: "host-app", userId: "student-7", sessionId: "lesson-9",
                topicId: "");
            FixedScopeProvider provider = new(scope: new AgentMemoryScope(tenantId: "host-app",
                userId: "other-student", sessionId: "", topicId: ""));
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store, scopeProvider: provider);
            LocalActorIdentityProvider local = new(
                actorId: LocalActorIdentityProvider.DefaultActorId,
                sessionId: "connection-1",
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: turnScope);

            using (AgentMemoryScopeExecutionContext.Push(actorContext: local.GetActorContext(roleId: "Teacher")))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            Assert.AreEqual(expected: ScopedKeyFor(scope: turnScope, roleId: "Teacher"),
                actual: store.SavedKeys[index: 0],
                message: "A scope captured for the turn must win over the ambient host provider.");
        }

        [Test]
        public void AmbientDefaultLocalActor_WithoutAnyScope_KeepsLegacyBareRoleKey()
        {
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store,
                scopeProvider: new DefaultAgentMemoryScopeProvider());

            using (AgentMemoryScopeExecutionContext.Push(actorContext: DefaultLocalActorContext(roleId: "Teacher")))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            Assert.AreEqual(expected: "Teacher", actual: store.SavedKeys[index: 0],
                message: "With no scope anywhere the legacy bare-role file must still be the target.");
        }

        private static ActorContext DefaultLocalActorContext(string roleId)
        {
            LocalActorIdentityProvider provider = new(
                actorId: LocalActorIdentityProvider.DefaultActorId,
                sessionId: "connection-1",
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);
            return provider.GetActorContext(roleId: roleId);
        }

        [Test]
        public void MemoryTranscriptAndSummary_UseSameCanonicalScopedKey()
        {
            AgentMemoryScope scope = new(tenantId: "tenant", userId: "student/a", sessionId: "lesson-1",
                topicId: "topic");
            FixedScopeProvider provider = new(scope: scope);
            string memoryKey = ScopedKeyFor(scope: scope, roleId: "Teacher");
            KeyCapturingConversationStore backing = new();
            IConversationTranscriptStore transcript =
                new ScopedConversationTranscriptStoreDecorator(inner: backing, scopeProvider: provider);
            IConversationSummaryStore summary =
                new ScopedConversationSummaryStoreDecorator(inner: backing, scopeProvider: provider);

            transcript.AppendTranscriptEntry(roleId: "Teacher", entry: new ConversationEntry(), persistToDisk: false);
            summary.SaveSummary(roleId: "Teacher", summary: "summary");

            Assert.AreEqual(expected: memoryKey, actual: backing.TranscriptKey);
            Assert.AreEqual(expected: memoryKey, actual: backing.SummaryKey);
        }

        private static async Task IncrementConcurrently(
            IAtomicAgentMemoryStore atomic,
            string roleId,
            int count)
        {
            Task<int>[] mutations = Enumerable.Range(start: 0, count: count)
                .Select(_ => atomic.MutateAsync(roleId: roleId, state =>
                {
                    int current = int.TryParse(s: state.Memory, result: out int value) ? value : 0;
                    Thread.SpinWait(iterations: 4000);
                    int next = current + 1;
                    state.Memory = next.ToString();
                    return next;
                }))
                .ToArray();
            await Task.WhenAll(tasks: mutations);
        }

        private static string CreateTemporaryDirectory()
        {
            string path = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAI-ScopedPersistence-" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: path);
            return path;
        }
    }

    /// <summary>Regression coverage for role-key normalization in <see cref="AgentMemoryPolicy"/>.</summary>
    public sealed class AgentMemoryPolicyEditModeTests
    {
        [Test]
        public void AddToolForRole_PaddedRoleId_AddsToTrimmedRole()
        {
            AgentMemoryPolicy policy = new();
            AgentMemory.MemoryLlmTool tool = new();

            policy.AddToolForRole(roleId: " trader ", tool: tool);

            CollectionAssert.Contains(collection: policy.GetToolsForRole(roleId: "trader"), actual: tool);
        }

        [Test]
        public void SetToolsForRole_PaddedRoleId_ReassertsRegisteredSkillMetaTools()
        {
            AgentMemoryPolicy policy = new();
            policy.AddSkillForRole(roleId: " trader ",
                skill: SkillSet.FromTextContent(name: "trade", description: "Trade",
                    instructionsContent: "instructions"));

            policy.SetToolsForRole(roleId: " trader ", tools: Array.Empty<ILlmTool>());

            string[] names = policy.GetToolsForRole(roleId: "trader").Select(tool => tool.Name).ToArray();
            CollectionAssert.Contains(collection: names, actual: "read_skill");
            CollectionAssert.DoesNotContain(collection: names, actual: "call_skill_tool",
                message: "an instruction-only skill gives call_skill_tool nothing to call, so it is not offered");
        }
    }
}
