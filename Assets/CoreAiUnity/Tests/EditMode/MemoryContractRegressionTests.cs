using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class MemoryContractRegressionTests
    {
        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [TestCase(arg: "local")]
        [TestCase(arg: "learner")]
        public void BoundActor_ProviderChanges_DoNotMoveMemoryPartition(string actorId)
        {
            MutableProvider provider = new()
            {
                Scope = new AgentMemoryScope(tenantId: "tenant", userId: "A", sessionId: "lesson", topicId: "topic")
            };
            ActorContext actor = new LocalActorIdentityProvider(actorId: actorId).GetActorContext(roleId: "teacher");
            ActorContext bound =
                AgentMemoryActorScope.Bind(actorContext: actor, scopeProvider: provider, roleId: "teacher");
            InMemoryAgentMemoryStore backing = new();
            ScopedAgentMemoryStoreDecorator store = new(inner: backing, scopeProvider: provider);
            using (AgentMemoryActorScope.Enter(actorContext: bound))
            {
                store.Save(roleId: "teacher", state: new AgentMemoryState { Memory = "A" });
            }

            provider.Scope =
                new AgentMemoryScope(tenantId: "tenant", userId: "B", sessionId: "lesson", topicId: "topic");
            using (AgentMemoryActorScope.Enter(actorContext: bound))
            {
                Assert.IsTrue(condition: store.TryLoad(roleId: "teacher", state: out AgentMemoryState state));
                Assert.AreEqual(expected: "A", actual: state.Memory);
            }

            Assert.AreEqual(expected: 1, actual: provider.Calls,
                message: "An admitted actor resolves a fallback provider once.");
            using (AgentMemoryActorScope.Enter(actorContext: actor, scopeProvider: provider, roleId: "teacher"))
            {
                Assert.IsFalse(condition: store.TryLoad(roleId: "teacher", state: out _));
            }
        }

        [Test]
        public void BoundEmptyScope_ProviderLaterBecomesNonempty_RemainsLegacyPartition()
        {
            MutableProvider provider = new();
            ActorContext actor = new LocalActorIdentityProvider().GetActorContext(roleId: "teacher");
            ActorContext bound =
                AgentMemoryActorScope.Bind(actorContext: actor, scopeProvider: provider, roleId: "teacher");
            provider.Scope = new AgentMemoryScope(tenantId: "tenant", userId: "B", sessionId: "", topicId: "");
            InMemoryAgentMemoryStore backing = new();
            using (AgentMemoryActorScope.Enter(actorContext: bound))
            {
                new ScopedAgentMemoryStoreDecorator(inner: backing, scopeProvider: provider).Save(roleId: "teacher",
                    state: new AgentMemoryState { Memory = "legacy" });
            }

            Assert.IsTrue(condition: backing.TryLoad(roleId: "teacher", state: out AgentMemoryState state));
            Assert.AreEqual(expected: "legacy", actual: state.Memory);
            Assert.AreEqual(expected: 1, actual: provider.Calls);
        }

        [Test]
        public void MemoryRead_PreCancelled_DoesNotLoadOrDiscloseStorage()
        {
            AtomicStore store = new();
            using CancellationTokenSource stop = new();
            stop.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await new MemoryTool(store: store, roleId: "role")
                .ExecuteAsync(action: "read", cancellationToken: stop.Token));
            Assert.AreEqual(expected: 0, actual: store.Loads);
        }

        [Test]
        public async Task MemoryRead_ReturnsTheWholeDocumentForTheToolPolicy()
        {
            InMemoryAgentMemoryStore store = new();
            string document = "HEAD\n" + new string(c: 'm', count: 40_000) + "\nTAIL";
            store.Save(roleId: "role", state: new AgentMemoryState { Memory = document });
            MemoryTool tool = new(store: store, roleId: "role",
                settings: new CoreAISettingsOptions { MaxToolResultChars = 8000 });

            JObject result = JObject.Parse(json: await tool.ExecuteAsync(action: "read"));

            Assert.AreEqual(expected: document, actual: result.Value<string>(key: "Memory"));
            Assert.AreEqual(expected: document.Length, actual: result.Value<int>(key: "MemoryLength"));
        }

        [Test]
        public async Task MemoryMutation_PendingCancellation_EscapesToolBoundary()
        {
            AtomicStore store = new() { Block = true };
            using CancellationTokenSource stop = new();
            Task<string> pending =
                new MemoryTool(store: store, roleId: "role").ExecuteAsync(action: "append", content: "fact",
                    cancellationToken: stop.Token);
            Assert.IsFalse(condition: pending.IsCompleted);
            stop.Cancel();
            store.Release.TrySetResult(result: true);
            Exception fault = await Capture(task: pending);
            Assert.IsInstanceOf<OperationCanceledException>(actual: fault);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: store.State.Memory));
        }

        [Test]
        public async Task MemoryMutation_CancellationAfterCommit_ReturnsCommittedSuccess()
        {
            using CancellationTokenSource stop = new();
            AtomicStore store = new() { AfterCommit = stop.Cancel };
            string result =
                await new MemoryTool(store: store, roleId: "role").ExecuteAsync(action: "append", content: "fact",
                    cancellationToken: stop.Token);
            StringAssert.Contains(expected: "fact", actual: store.State.Memory);
            StringAssert.Contains(expected: "true", actual: result.ToLowerInvariant());
            Assert.IsTrue(condition: stop.IsCancellationRequested);
        }

#if COREAI_LLM
        [Test]
        public async Task MemoryMutation_PolicyInvocation_PreservesCallerCancellation()
        {
            AtomicStore store = new() { Block = true };
            Microsoft.Extensions.AI.AIFunction function =
                new MemoryTool(store: store, roleId: "role").CreateAIFunction();
            Infrastructure.Llm.ToolExecutionPolicy policy = new(logger: null,
                settings: new CoreAISettingsOptions { DefaultToolTimeoutMs = 0 },
                originalTools: new ILlmTool[] { new AgentMemory.MemoryLlmTool() }, allowDuplicateToolCalls: false,
                roleId: "role");
            Microsoft.Extensions.AI.ChatOptions options = new()
                { Tools = new List<Microsoft.Extensions.AI.AITool> { function } };
            Microsoft.Extensions.AI.FunctionCallContent call = new(callId: "call-1", name: "memory",
                arguments: new Dictionary<string, object> { [key: "action"] = "append", [key: "content"] = "fact" });
            using CancellationTokenSource stop = new();
            Task pending = policy.ExecuteSingleAsync(fc: call, chatOptions: options, cancellationToken: stop.Token);
            Assert.IsFalse(condition: pending.IsCompleted);
            stop.Cancel();
            store.Release.TrySetResult(result: true);
            Assert.IsInstanceOf<OperationCanceledException>(actual: await Capture(task: pending));
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: store.State.Memory));
        }
#endif

        [Test]
        public async Task Inventory_PendingCancellation_EscapesToolBoundary()
        {
            PendingInventory provider = new();
            using CancellationTokenSource stop = new();
            Task<string> pending = new InventoryTool(provider: provider).ExecuteAsync(cancellationToken: stop.Token);
            stop.Cancel();
            provider.Release.TrySetCanceled();
            Assert.IsInstanceOf<OperationCanceledException>(actual: await Capture(task: pending));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void Summary_DeferredSnapshotAfterClear_CannotResurrectFacts(bool fileStore)
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-contract-" + Guid.NewGuid().ToString(format: "N"));
            IConversationSummaryStore store =
                fileStore
                    ? new FileConversationSummaryStore(rootDirectory: root)
                    : new InMemoryConversationSummaryStore();
            try
            {
                store.SaveSummary(roleId: "role", summary: "erased fact");
                ConversationContextSnapshot snapshot = Snapshot(store: store, count: 4);
                store.ClearSummary(roleId: "role");
                Assert.Throws<InvalidOperationException>(() => snapshot.Commit());
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "role"));
            }
            finally
            {
                (store as IDisposable)?.Dispose();
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void Summary_ReverseCommitOrder_RejectsOlderSnapshot(bool fileStore)
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-order-" + Guid.NewGuid().ToString(format: "N"));
            IConversationSummaryStore store =
                fileStore
                    ? new FileConversationSummaryStore(rootDirectory: root)
                    : new InMemoryConversationSummaryStore();
            try
            {
                ConversationContextSnapshot older = Snapshot(store: store, count: 4);
                ConversationContextSnapshot newer = Snapshot(store: store, count: 7);
                newer.Commit();
                string accepted = store.LoadSummary(roleId: "role");
                Assert.Throws<InvalidOperationException>(() => older.Commit());
                Assert.AreEqual(expected: accepted, actual: store.LoadSummary(roleId: "role"));
                Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: accepted,
                    checkpoint: out ConversationCheckpoint checkpoint));
                Assert.AreEqual(expected: 6, actual: checkpoint.AnchorMessages,
                    message: "The newer snapshot's window (seven messages, one kept) is the one stored.");
            }
            finally
            {
                (store as IDisposable)?.Dispose();
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task Summary_ClearDuringAuxiliaryCompletion_InvalidatesPreparedCommit()
        {
            InMemoryConversationSummaryStore store = new();
            store.SaveSummary(roleId: "role", summary: "old lesson");
            PendingSummarizer llm = new();
            CheckpointConversationContextManager manager = new(summaryStore: store,
                tokenEstimator: new HeuristicTokenEstimator());
            Task<ConversationContextSnapshot> building = manager.BuildSnapshotAsync(roleId: "role",
                history: History(count: 6),
                roleConfig: SummaryRole(),
                buildArgs: DeferredSummary(summarizer: llm.Summarize),
                orchestrationTraceId: "trace",
                cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: llm.Entered);
            store.ClearSummary(roleId: "role");
            llm.Release.SetResult(result: new ConversationSummaryOutput { Ok = true, Summary = "old lesson recap" });
            ConversationContextSnapshot snapshot = await building;
            Assert.CatchAsync<InvalidOperationException>(async () => await snapshot.CommitAsync());
            Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "role"));
        }

        [Test]
        public async Task SharedPathLease_QueuedWaiter_RetainsTheSameGateUntilItSettles()
        {
            SharedPathStateRegistry<GateState> registry = new();
            SharedPathStateRegistry<GateState>.Lease holder = registry.Acquire(path: "gate");
            SharedPathStateRegistry<GateState>.Lease waiter = registry.Acquire(path: "gate");
            await holder.State.Gate.WaitAsync();
            Task waiting = waiter.State.Gate.WaitAsync();
            holder.State.Gate.Release();
            holder.Dispose();
            await waiting;
            using (SharedPathStateRegistry<GateState>.Lease peer = registry.Acquire(path: "gate"))
            {
                Assert.AreSame(expected: waiter.State, actual: peer.State);
                Assert.IsFalse(condition: peer.State.Gate.Wait(millisecondsTimeout: 0));
            }

            waiter.State.Gate.Release();
            waiter.Dispose();
            Assert.AreEqual(expected: 0, actual: registry.Count);
        }

        [Test]
        public async Task FileSummary_ScopeChurn_ReclaimsSettledPathStates()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-retention-" + Guid.NewGuid().ToString(format: "N"));
            int before = FileConversationSummaryStore.SharedPathStateCount;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                for (int index = 0; index < 32; index++)
                {
                    string role = "role-" + index;
                    await store.SaveSummaryAsync(roleId: role, summary: "fact");
                    Assert.AreEqual(expected: "fact", actual: await store.LoadSummaryAsync(roleId: role));
                    await store.ClearSummaryAsync(roleId: role);
                }

                Assert.LessOrEqual(arg1: FileConversationSummaryStore.SharedPathStateCount, arg2: before);
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileSummary_FailedConfirmation_IsObservableAndRecoverableAcrossInstances()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-confirmation-" + Guid.NewGuid().ToString(format: "N"));
            int before = FileConversationSummaryStore.PendingConfirmationCount;
            bool confirmed = false;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root,
                    afterWriteAsync: _ => Task.FromResult(result: confirmed));
                Assert.IsInstanceOf<IOException>(
                    actual: await Capture(task: store.SaveSummaryAsync(roleId: "role", summary: "fact")));
                Assert.GreaterOrEqual(arg1: FileConversationSummaryStore.PendingConfirmationCount, arg2: before + 1);
                confirmed = true;
                using FileConversationSummaryStore peer = new(rootDirectory: root);
                Assert.AreEqual(expected: "fact", actual: await peer.LoadSummaryAsync(roleId: "role"));
                Assert.LessOrEqual(arg1: FileConversationSummaryStore.PendingConfirmationCount, arg2: before);
            }
            finally
            {
                confirmed = true;
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public void ScopeEncoding_PreservesWhitespaceAndRejectsMalformedUnicode()
        {
            string first = AgentMemoryScopeKey.Resolve(
                scope: new AgentMemoryScope(tenantId: "tenant", userId: "alice", sessionId: "lesson", topicId: ""),
                roleId: "role");
            string second =
                AgentMemoryScopeKey.Resolve(
                    scope: new AgentMemoryScope(tenantId: "tenant", userId: " alice ", sessionId: "lesson",
                        topicId: ""), roleId: "role");
            Assert.AreNotEqual(expected: first, actual: second);
            Assert.Throws<System.Text.EncoderFallbackException>(() => AgentMemoryScopeKey.Resolve(
                scope: new AgentMemoryScope(tenantId: "tenant", userId: "\ud800", sessionId: "lesson", topicId: ""),
                roleId: "role"));
            Assert.Throws<System.Text.EncoderFallbackException>(() => AgentMemoryFileKey.FileStem(roleId: "\ud800"));
        }

        [TestCase(arg1: "Math", arg2: "math")]
        [TestCase(arg1: "a/b", arg2: "a_b_3a8e75c1")]
        public async Task FileSummary_LogicalRoleAliases_RemainIndependent(string first, string second)
        {
            if (first == "a/b") second = AgentMemoryFileKey.LegacyFileStem(roleId: first);
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-keys-" + Guid.NewGuid().ToString(format: "N"));
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                using FileConversationSummaryStore peer = new(rootDirectory: root);
                await Task.WhenAll(store.SaveSummaryAsync(roleId: first, summary: "first fact"),
                    peer.SaveSummaryAsync(roleId: second, summary: "second fact"));
                Assert.AreEqual(expected: "first fact", actual: await peer.LoadSummaryAsync(roleId: first));
                Assert.AreEqual(expected: "second fact", actual: await store.LoadSummaryAsync(roleId: second));
                await store.ClearSummaryAsync(roleId: first);
                Assert.AreEqual(expected: "", actual: await store.LoadSummaryAsync(roleId: first));
                Assert.AreEqual(expected: "second fact", actual: await peer.LoadSummaryAsync(roleId: second));
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileSummary_LegacyMigration_PreservesBackupAndRejectsConflictingCopies()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-legacy-" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: root);
            string legacy = Path.Combine(path1: root, path2: "teacher.json");
            const string bytes = "{\"Summary\":\"legacy fact\"}";
            File.WriteAllText(path: legacy, contents: bytes);
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                Assert.AreEqual(expected: "legacy fact", actual: await store.LoadSummaryAsync(roleId: "teacher"));
                Assert.AreEqual(expected: bytes, actual: File.ReadAllText(path: legacy + ".legacy"));
                await store.SaveSummaryAsync(roleId: "teacher", summary: "new fact");
                File.WriteAllText(path: legacy, contents: "{\"Summary\":\"conflicting fact\"}");
                Assert.IsInstanceOf<InvalidDataException>(
                    actual: await Capture(task: store.ClearSummaryAsync(roleId: "teacher")));
                Assert.IsTrue(condition: File.Exists(path: legacy));
                Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: root,
                    path2: AgentMemoryFileKey.FileStem(roleId: "teacher") + ".json")));
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryPreparation_ProjectionException_ReleasesGenerationImmediately(bool asynchronous)
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                store.SaveSummary(roleId: "role", summary: "retained fact");
                CheckpointConversationContextManager manager = new(summaryStore: store,
                    tokenEstimator: new ThrowingEstimator());
                if (asynchronous)
                    Assert.IsInstanceOf<InvalidOperationException>(actual: await Capture(
                        task: manager.BuildSnapshotAsync(roleId: "role",
                            history: History(count: 6),
                            roleConfig: SummaryRole(), buildArgs: DeferredSummary(), orchestrationTraceId: "trace",
                            cancellationToken: CancellationToken.None)));
                else
                    Assert.Throws<InvalidOperationException>(() =>
                        manager.BuildSnapshot(roleId: "role", history: History(count: 6), roleConfig: SummaryRole(),
                            buildArgs: DeferredSummary()));
                Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount);
                Assert.AreEqual(expected: "retained fact", actual: store.LoadSummary(roleId: "role"));
            }
            finally
            {
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryPreparation_CancelledAfterOpen_ReleasesGenerationImmediately(bool assisted)
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            try
            {
                using FileConversationSummaryStore file = new(rootDirectory: root);
                file.SaveSummary(roleId: "role", summary: "retained fact");
                using CancellationTokenSource stop = new();
                ControlledSummaryStore store = new(inner: file) { AfterOpen = stop.Cancel };
                IAsyncConversationContextManager manager = new CheckpointConversationContextManager(summaryStore: store);
                Assert.IsInstanceOf<OperationCanceledException>(actual: await Capture(task: manager.BuildSnapshotAsync(
                    roleId: "role",
                    history: History(count: 6),
                    roleConfig: SummaryRole(),
                    buildArgs: DeferredSummary(summarizer: assisted ? FaultingSummarizer : null),
                    orchestrationTraceId: "trace",
                    cancellationToken: stop.Token)));
                Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount);
                Assert.AreEqual(expected: "retained fact", actual: file.LoadSummary(roleId: "role"));
            }
            finally
            {
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [Test]
        public async Task SummaryPreparation_RepeatedAuxiliaryCancellation_DoesNotRetainAbortedPaths()
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                for (int index = 0; index < 8; index++)
                {
                    PendingSummarizer llm = new();
                    CheckpointConversationContextManager manager = new(summaryStore: store,
                        tokenEstimator: new HeuristicTokenEstimator());
                    using CancellationTokenSource stop = new();
                    Task<ConversationContextSnapshot> pending = manager.BuildSnapshotAsync(roleId: "cancelled-" + index,
                        history: History(count: 6),
                        roleConfig: SummaryRole(), buildArgs: DeferredSummary(summarizer: llm.Summarize),
                        orchestrationTraceId: "trace",
                        cancellationToken: stop.Token);
                    Assert.AreSame(expected: llm.EnteredTask,
                        actual: await Task.WhenAny(llm.EnteredTask, pending, Task.Delay(millisecondsDelay: 5000)),
                        message: "The controlled auxiliary boundary must be reached before cancellation.");
                    stop.Cancel();
                    llm.Release.TrySetCanceled();
                    Assert.IsInstanceOf<OperationCanceledException>(actual: await Capture(task: pending));
                    Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount,
                        message: "Each aborted preparation must release its path without a garbage collection.");
                }
            }
            finally
            {
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [Test]
        public async Task SummaryPreparation_AuxiliaryFailure_FallbackSnapshotCanBeDiscardedWithoutWriting()
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                store.SaveSummary(roleId: "role", summary: "retained fact");
                CheckpointConversationContextManager manager = new(summaryStore: store,
                    tokenEstimator: new HeuristicTokenEstimator());
                using ConversationContextSnapshot snapshot = await manager.BuildSnapshotAsync(roleId: "role",
                    history: History(count: 6),
                    roleConfig: SummaryRole(), buildArgs: DeferredSummary(summarizer: FaultingSummarizer),
                    orchestrationTraceId: "trace",
                    cancellationToken: CancellationToken.None);
                Assert.AreEqual(expected: ConversationCompactionOutcome.FallbackWindow,
                    actual: snapshot.CompactionOutcome, message: "A failed summary takes the fallback window.");
                Assert.AreEqual(expected: before + 1, actual: FileConversationSummaryStore.SharedPathStateCount);
                string projection = snapshot.Summary;
                ChatMessage[] recent = snapshot.RecentMessages;
                snapshot.Dispose();
                snapshot.Dispose();
                Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount);
                Assert.AreEqual(expected: "retained fact", actual: store.LoadSummary(roleId: "role"));
                Assert.AreEqual(expected: projection, actual: snapshot.Summary);
                Assert.AreSame(expected: recent, actual: snapshot.RecentMessages);
                Assert.CatchAsync<ObjectDisposedException>(async () => await snapshot.CommitAsync());
            }
            finally
            {
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummarySnapshot_CancelledCommit_RetainsGenerationForRetryOrExplicitDiscard(bool retry)
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root);
                store.SaveSummary(roleId: "role", summary: "retained fact");
                using ConversationContextSnapshot snapshot =
                    await new CheckpointConversationContextManager(summaryStore: store)
                        .BuildSnapshotAsync(roleId: "role", history: History(count: 6), roleConfig: SummaryRole(),
                            buildArgs: DeferredSummary(), orchestrationTraceId: "trace",
                            cancellationToken: CancellationToken.None);
                using CancellationTokenSource stop = new();
                stop.Cancel();
                Assert.IsInstanceOf<OperationCanceledException>(
                    actual: await Capture(task: snapshot.CommitAsync(cancellationToken: stop.Token)));
                Assert.AreEqual(expected: before + 1, actual: FileConversationSummaryStore.SharedPathStateCount);
                if (retry)
                {
                    await snapshot.CommitAsync();
                    StringAssert.Contains(expected: "fact-4", actual: store.LoadSummary(roleId: "role"));
                }

                snapshot.Dispose();
                Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount);
                if (!retry) Assert.AreEqual(expected: "retained fact", actual: store.LoadSummary(roleId: "role"));
            }
            finally
            {
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [Test]
        public async Task SummarySnapshot_FailedConfirmation_RetryConfirmsCommittedBytesWithoutRewriting()
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            bool confirmed = true;
            try
            {
                using FileConversationSummaryStore store = new(rootDirectory: root,
                    afterWriteAsync: _ => Task.FromResult(result: confirmed));
                await store.SaveSummaryAsync(roleId: "role", summary: "retained fact");
                using ConversationContextSnapshot snapshot =
                    await new CheckpointConversationContextManager(summaryStore: store)
                        .BuildSnapshotAsync(roleId: "role", history: History(count: 6), roleConfig: SummaryRole(),
                            buildArgs: DeferredSummary(), orchestrationTraceId: "trace",
                            cancellationToken: CancellationToken.None);
                confirmed = false;
                Assert.IsInstanceOf<IOException>(actual: await Capture(task: snapshot.CommitAsync()));
                Assert.AreEqual(expected: before + 1, actual: FileConversationSummaryStore.SharedPathStateCount);
                string path = Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: "role") + ".json");
                byte[] committed = File.ReadAllBytes(path: path);
                confirmed = true;
                await snapshot.CommitAsync();
                CollectionAssert.AreEqual(expected: committed, actual: File.ReadAllBytes(path: path));
                snapshot.Dispose();
                Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount);
                StringAssert.Contains(expected: "fact-4", actual: await store.LoadSummaryAsync(roleId: "role"));
            }
            finally
            {
                confirmed = true;
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [Test]
        public async Task SummarySnapshot_DisposeDuringCommit_RetainsLeaseUntilActiveAndQueuedCommitsSettle()
        {
            string root = SummaryLifetimeRoot();
            int before = FileConversationSummaryStore.SharedPathStateCount;
            ControlledSummaryStore store = null;
            Task active = null;
            Task queued = null;
            try
            {
                using FileConversationSummaryStore file = new(rootDirectory: root);
                file.SaveSummary(roleId: "role", summary: "retained fact");
                store = new ControlledSummaryStore(inner: file) { GateCommit = true };
                using ConversationContextSnapshot snapshot =
                    await new CheckpointConversationContextManager(summaryStore: store)
                        .BuildSnapshotAsync(roleId: "role", history: History(count: 6), roleConfig: SummaryRole(),
                            buildArgs: DeferredSummary(), orchestrationTraceId: "trace",
                            cancellationToken: CancellationToken.None);
                active = snapshot.CommitAsync();
                Assert.AreSame(expected: store.CommitEntered.Task,
                    actual: await Task.WhenAny(store.CommitEntered.Task, Task.Delay(millisecondsDelay: 5000)));
                queued = snapshot.CommitAsync();
                snapshot.Dispose();
                Assert.IsFalse(condition: active.IsCompleted);
                Assert.IsFalse(condition: queued.IsCompleted);
                Assert.AreEqual(expected: before + 1, actual: FileConversationSummaryStore.SharedPathStateCount,
                    message: "Disposal must not release the generation while an admitted commit may still use it.");
                file.ClearSummary(roleId: "role");
                store.ReleaseCommit.TrySetResult(result: true);
                Assert.IsInstanceOf<InvalidOperationException>(actual: await Capture(task: active));
                Assert.IsInstanceOf<ObjectDisposedException>(actual: await Capture(task: queued));
                Assert.AreEqual(expected: before, actual: FileConversationSummaryStore.SharedPathStateCount);
                Assert.AreEqual(expected: "", actual: file.LoadSummary(roleId: "role"),
                    message: "The intervening reset must still invalidate the admitted commit.");
            }
            finally
            {
                store?.ReleaseCommit.TrySetResult(result: true);
                if (active != null) await Capture(task: active);
                if (queued != null) await Capture(task: queued);
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
#if !UNITY_5_3_OR_NEWER
        // WHY: Portable NUnit supports this attribute; Unity's stripped NUnit runs EditMode tests sequentially.
        [NonParallelizable]
#endif
        public void InMemorySummary_ChangingWorkingDirectory_DoesNotChangeGenerationIdentity(bool clear)
        {
            string original = Environment.CurrentDirectory;
            string root = SummaryLifetimeRoot();
            string first = Path.Combine(path1: root, path2: "first");
            string second = Path.Combine(path1: root, path2: "second");
            Directory.CreateDirectory(path: first);
            Directory.CreateDirectory(path: second);
            ConversationContextSnapshot snapshot = null;
            try
            {
                InMemoryConversationSummaryStore store = new();
                store.SaveSummary(roleId: "role", summary: "retained fact");
                Environment.CurrentDirectory = first;
                snapshot = Snapshot(store: store, count: 6);
                Environment.CurrentDirectory = second;
                if (clear) store.ClearSummary(roleId: "role");
                else store.SaveSummary(roleId: "role", summary: "newer fact");
                Assert.Throws<InvalidOperationException>(() => snapshot.Commit());
                Assert.AreEqual(expected: clear ? "" : "newer fact", actual: store.LoadSummary(roleId: "role"));
            }
            finally
            {
                snapshot?.Dispose();
                Environment.CurrentDirectory = original;
                DeleteSummaryLifetimeRoot(root: root);
            }
        }

        private static ConversationContextSnapshot Snapshot(IConversationSummaryStore store, int count)
        {
            // WHY the synchronous path: it cannot run a summarizing request, so a due compaction takes the fallback
            // window, which is a checkpoint like any other and goes through the same compare-and-save.
            return new CheckpointConversationContextManager(summaryStore: store).BuildSnapshot(roleId: "role",
                history: History(count: count),
                roleConfig: SummaryRole(),
                buildArgs: DeferredSummary());
        }

        private static ChatMessage[] History(int count)
        {
            return Enumerable.Range(start: 0, count: count)
                .Select(i => new ChatMessage(role: "user", content: "fact-" + i)).ToArray();
        }

        private static AgentMemoryPolicy.RoleMemoryConfig SummaryRole()
        {
            return new AgentMemoryPolicy.RoleMemoryConfig { MaxChatHistoryMessages = 1 };
        }

        /// <summary>One message over the role's limit of one makes a compaction due; the summarizer folds every fact.</summary>
        private static ConversationContextBuildArgs DeferredSummary(ConversationSummarizer summarizer = null)
        {
            return new ConversationContextBuildArgs
            {
                DeferSummaryPersistence = true, MaxMessagesBeforeCompaction = 1,
                Summarizer = summarizer ?? FoldingSummarizer
            };
        }

        private static Task<ConversationSummaryOutput> FoldingSummarizer(ConversationSummaryInput input,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(result: new ConversationSummaryOutput
            {
                Ok = true,
                Summary = "recap: " + string.Join(separator: ", ",
                    values: input.PromptMessages.Select(message => message.Content))
            });
        }

        private static Task<ConversationSummaryOutput> FaultingSummarizer(ConversationSummaryInput input,
            CancellationToken cancellationToken)
        {
            return Task.FromException<ConversationSummaryOutput>(
                exception: new InvalidOperationException(message: "Controlled auxiliary failure."));
        }

        private static string SummaryLifetimeRoot()
        {
            return Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-summary-lifetime-" + Guid.NewGuid().ToString(format: "N"));
        }

        private static void DeleteSummaryLifetimeRoot(string root)
        {
            if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
        }

        private static async Task<Exception> Capture(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private sealed class MutableProvider : IAgentMemoryScopeProvider
        {
            internal AgentMemoryScope Scope;
            internal int Calls;

            public AgentMemoryScope GetScope(string roleId)
            {
                Calls++;
                return Scope;
            }
        }

        private sealed class GateState
        {
            public GateState()
            {
            }

            internal readonly SemaphoreSlim Gate = new(initialCount: 1, maxCount: 1);
        }

        private sealed class PendingInventory : InventoryTool.IInventoryProvider
        {
            internal readonly TaskCompletionSource<List<InventoryTool.InventoryItem>> Release = new();

            public Task<List<InventoryTool.InventoryItem>> GetInventoryAsync(CancellationToken cancellationToken)
            {
                return Release.Task;
            }
        }

        private sealed class PendingSummarizer
        {
            internal bool Entered;
            internal readonly TaskCompletionSource<bool> EnteredSignal = new();
            internal Task EnteredTask => EnteredSignal.Task;
            internal readonly TaskCompletionSource<ConversationSummaryOutput> Release = new();

            internal async Task<ConversationSummaryOutput> Summarize(ConversationSummaryInput input,
                CancellationToken cancellationToken)
            {
                Entered = true;
                EnteredSignal.TrySetResult(result: true);
                using (cancellationToken.Register(callback: () => Release.TrySetCanceled()))
                {
                    return await Release.Task;
                }
            }
        }

        private sealed class ThrowingEstimator : ITokenEstimator
        {
            public int EstimateText(string text)
            {
                throw new InvalidOperationException(message: "Controlled projection failure.");
            }
        }

        private sealed class ControlledSummaryStore : IConversationSummaryStore, IAsyncConversationSummaryStore,
            ITransactionalConversationSummaryStore
        {
            private readonly FileConversationSummaryStore _inner;
            internal Action AfterOpen;
            internal bool GateCommit;
            internal readonly TaskCompletionSource<bool> CommitEntered = new();
            internal readonly TaskCompletionSource<bool> ReleaseCommit = new();

            internal ControlledSummaryStore(FileConversationSummaryStore inner)
            {
                _inner = inner;
            }

            public string LoadSummary(string roleId)
            {
                return _inner.LoadSummary(roleId: roleId);
            }

            public void SaveSummary(string roleId, string summary)
            {
                _inner.SaveSummary(roleId: roleId, summary: summary);
            }

            public void ClearSummary(string roleId)
            {
                _inner.ClearSummary(roleId: roleId);
            }

            public Task<string> LoadSummaryAsync(string roleId, CancellationToken cancellationToken = default)
            {
                return _inner.LoadSummaryAsync(roleId: roleId, cancellationToken: cancellationToken);
            }

            public Task SaveSummaryAsync(string roleId, string summary, CancellationToken cancellationToken = default)
            {
                return _inner.SaveSummaryAsync(roleId: roleId, summary: summary, cancellationToken: cancellationToken);
            }

            public Task ClearSummaryAsync(string roleId, CancellationToken cancellationToken = default)
            {
                return _inner.ClearSummaryAsync(roleId: roleId, cancellationToken: cancellationToken);
            }

            public ConversationSummaryTransaction OpenSummaryTransaction(string roleId)
            {
                return Wrap(inner: _inner.OpenSummaryTransaction(roleId: roleId));
            }

            public async Task<ConversationSummaryTransaction> OpenSummaryTransactionAsync(string roleId,
                CancellationToken cancellationToken = default)
            {
                return Wrap(inner: await _inner.OpenSummaryTransactionAsync(roleId: roleId,
                    cancellationToken: cancellationToken));
            }

            private ConversationSummaryTransaction Wrap(ConversationSummaryTransaction inner)
            {
                AfterOpen?.Invoke();
                if (!GateCommit) return inner;
                return new ConversationSummaryTransaction(summary: inner.Summary, commit: null, async (value, token) =>
                {
                    CommitEntered.TrySetResult(result: true);
                    await ReleaseCommit.Task;
                    await inner.CommitAsync(summary: value, cancellationToken: token);
                    return true;
                }, lease: inner);
            }
        }

        private sealed class AtomicStore : IAgentMemoryStore, IAtomicAgentMemoryStore
        {
            internal int Loads;
            internal bool Block;
            internal Action AfterCommit;
            internal readonly TaskCompletionSource<bool> Release = new();
            internal AgentMemoryState State = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                Loads++;
                state = State;
                return true;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                State = state;
            }

            public void Clear(string roleId)
            {
                State = new AgentMemoryState();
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

            public async Task<TResult> MutateAsync<TResult>(string roleId, Func<AgentMemoryState, TResult> mutator,
                CancellationToken cancellationToken = default)
            {
                if (Block) await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
                TResult result = mutator(arg: State);
                AfterCommit?.Invoke();
                return result;
            }
        }
    }
}
