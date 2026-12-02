using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Lua;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class FileSkillStoreAsyncEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread
        /// (Assert.ThrowsAsync/CatchAsync does exactly that). Under Unity's SynchronizationContext the
        /// awaited continuation is posted back to the very thread the wait is holding, and the whole
        /// EditMode run hangs at this fixture with no results file - not a failure, silence.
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

        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-skills-async-" + Guid.NewGuid().ToString(format: "N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
        }

        private static SkillRecord Record(string text = "main")
        {
            return new SkillRecord(id: "Skill", description: "description", instructions: text,
                toolNames: Array.Empty<string>());
        }

        private static Task<int> Save(FileSkillStore store, SkillRecord record, ILlmAsyncMarshaler host = null,
            Func<int, CancellationToken, Task> publish = null, CancellationToken token = default)
        {
            return store.MutateAndPublishAsync(id: record.Id,
                _ => SkillStoreMutation<int>.SaveRecord(record: record, result: 1), publish: publish,
                callbackContext: host ?? PassThroughLlmAsyncMarshaler.Instance, cancellationToken: token);
        }

        [TestCase(arg1: "create", arg2: false)]
        [TestCase(arg1: "create", arg2: true)]
        [TestCase(arg1: "update", arg2: false)]
        [TestCase(arg1: "update", arg2: true)]
        [TestCase(arg1: "delete", arg2: false)]
        [TestCase(arg1: "delete", arg2: true)]
        public async Task SynchronousAuthoring_CustomAsyncConfirmation_RejectsBeforeEffects(string action, bool pending)
        {
            bool seed = true;
            int confirmations = 0;
            TaskCompletionSource<bool> confirmation = new();
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: _ =>
                {
                    confirmations++;
                    return seed ? Task.FromResult(result: true) :
                        pending ? confirmation.Task : Task.FromResult(result: false);
                });
            await Save(store: store, record: Record(text: "original"));
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: null, _ => null);
            await coordinator.RehydrateFromStoreAsync();
            seed = false;
            int before = confirmations;
            Assert.Throws<NotSupportedException>(() =>
            {
                if (action == "create")
                    coordinator.Create(id: "new", description: "d", instructions: "new body",
                        toolNames: Array.Empty<string>());
                else if (action == "update")
                    coordinator.Update(id: "Skill", description: null, instructions: "replacement", toolNames: null);
                else coordinator.Delete(id: "Skill");
            });
            Assert.AreEqual(expected: before, actual: confirmations,
                message: "The rejected operation must not start confirmation or commit.");
            Assert.IsNull(anObject: catalog.Get(name: "new"));
            Assert.AreEqual(expected: "original", actual: catalog.Get(name: "Skill").Instructions);
            Assert.AreEqual(expected: "original", actual: (await store.LoadAsync(id: "Skill")).Instructions);
            Assert.IsNull(anObject: await store.LoadAsync(id: "new"));
        }

        [Test]
        public async Task DirectoryState_DisposalWithQueuedPeer_RetainsGateAndReleasesAfterSettlement()
        {
            int before = FileSkillStore.SharedDirectoryStateCount;
            TaskCompletionSource<bool> entered = new();
            TaskCompletionSource<bool> release = new();
            FileSkillStore first = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: async _ =>
                {
                    entered.TrySetResult(result: true);
                    return await release.Task;
                });
            FileSkillStore peer = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            Task write = Save(store: first, record: Record());
            await Entered(signal: entered.Task);
            Task<SkillRecord> queued = peer.LoadAsync(id: "Skill");
            first.Dispose();
            Assert.IsFalse(condition: queued.IsCompleted);
            release.SetResult(result: true);
            await write;
            Assert.AreEqual(expected: "main", actual: (await queued).Instructions);
            peer.Dispose();
            Assert.LessOrEqual(arg1: FileSkillStore.SharedDirectoryStateCount, arg2: before);
        }

        private static async Task Entered(Task signal)
        {
            Assert.AreSame(expected: signal, actual: await Task.WhenAny(signal, Task.Delay(millisecondsDelay: 5000)),
                message: "The controlled boundary must be reached.");
            await signal;
        }

        private sealed class Host : ILlmAsyncMarshaler
        {
            private SynchronizationContext _previousSynchronizationContext;

            /// <summary>
            /// WHY: a test here waits on a Task from the calling thread (Assert.ThrowsAsync/CatchAsync, or
            /// a blocking read of a Task local). Under Unity's SynchronizationContext the awaited
            /// continuation is posted back to the very thread the wait is holding, and the EditMode batch
            /// stops with no results file - silence, not a failure.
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

            private readonly AsyncLocal<bool> _inside = new();
            internal bool Inside => _inside.Value;

            public async Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                bool previous = _inside.Value;
                _inside.Value = true;
                try
                {
                    return await factory();
                }
                finally
                {
                    _inside.Value = previous;
                }
            }
        }

        [Test]
        public async Task AsyncWrite_HoldsAliasOrderingThroughFlushAndPublication_WithoutBlockingSyncCaller()
        {
            Host host = new();
            TaskCompletionSource<bool> entered = new();
            TaskCompletionSource<bool> flush = new();
            TaskCompletionSource<bool> published = new();
            TaskCompletionSource<bool> releasePublication = new();
            using FileSkillStore first = new(rootDirectory: _root, host: host, confirmDurabilityAsync: token =>
            {
                Assert.IsTrue(condition: host.Inside);
                Assert.IsFalse(condition: token.CanBeCanceled);
                entered.TrySetResult(result: true);
                return flush.Task;
            });
            string aliasRoot = Path.Combine(path1: _root, path2: ".");
            if (Path.DirectorySeparatorChar == '\\') aliasRoot = aliasRoot.ToUpperInvariant();
            using FileSkillStore second = new(rootDirectory: aliasRoot, host: host);
            Task<int> write = first.MutateAndPublishAsync(id: "Skill", current =>
            {
                Assert.IsTrue(condition: host.Inside);
                return SkillStoreMutation<int>.SaveRecord(record: Record(), result: 1);
            }, async (value, token) =>
            {
                Assert.IsTrue(condition: host.Inside);
                published.TrySetResult(result: true);
                await releasePublication.Task;
            }, callbackContext: host);
            Task<int> later = null;
            try
            {
                await Entered(signal: entered.Task);
                Task sync = Task.Run(() => Assert.Throws<InvalidOperationException>(() => second.List()));
                await Entered(signal: sync);
                later = second.MutateAndPublishAsync(id: "skill", current =>
                        SkillStoreMutation<int>.SaveRecord(
                            record: new SkillRecord(id: current.Id, description: "new", instructions: "second",
                                toolNames: Array.Empty<string>(), version: 1), result: 2), publish: null,
                    callbackContext: host);
                Assert.IsFalse(condition: later.IsCompleted);
                flush.SetResult(result: true);
                await Entered(signal: published.Task);
                Assert.AreNotSame(expected: later,
                    actual: await Task.WhenAny(later, Task.Delay(millisecondsDelay: 200)),
                    message:
                    "The next writer cannot overtake catalog publication while its controlled callback is still pending.");
            }
            finally
            {
                flush.TrySetResult(result: true);
                releasePublication.TrySetResult(result: true);
                await write;
                if (later != null) await later;
            }

            Assert.AreEqual(expected: "second", actual: (await second.LoadAsync(id: "SKILL")).Instructions);
            Assert.AreEqual(expected: 1, actual: (await second.ListAsync()).Count);
        }

        [Test]
        public async Task FailedFlush_NewInstanceMustConfirmBeforeReading_AndDoesNotReplayMutation()
        {
            bool confirmed = false;
            int preparations = 0;
            int publications = 0;
            using FileSkillStore writer = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: _ => Task.FromResult(result: confirmed));
            Assert.ThrowsAsync<SkillStoreDurabilityException>(async () => await writer.MutateAndPublishAsync(
                id: "Skill",
                _ =>
                {
                    preparations++;
                    return SkillStoreMutation<int>.SaveRecord(record: Record(), result: 1);
                },
                (_, token) =>
                {
                    publications++;
                    return Task.CompletedTask;
                }, callbackContext: PassThroughLlmAsyncMarshaler.Instance));
            using FileSkillStore reader = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            Assert.Throws<InvalidOperationException>(() => reader.TryLoad(id: "Skill", record: out _));
            Assert.ThrowsAsync<SkillStoreDurabilityException>(async () => await reader.ListAsync());
            confirmed = true;
            Assert.AreEqual(expected: "main", actual: (await reader.LoadAsync(id: "Skill")).Instructions);
            Assert.AreEqual(expected: 1, actual: preparations);
            Assert.AreEqual(expected: 0, actual: publications,
                message: "Read-time recovery confirms storage; rehydration owns later catalog publication.");
        }

        [Test]
        public async Task CancellationBeforeWritePreservesBytesAndCatalog()
        {
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            await Save(store: store, record: Record(text: "old"));
            using CancellationTokenSource cancellation = new();
            int published = 0;
            Assert.CatchAsync<OperationCanceledException>(async () => await store.MutateAndPublishAsync(id: "Skill",
                _ =>
                {
                    cancellation.Cancel();
                    return SkillStoreMutation<int>.SaveRecord(record: Record(text: "new"), result: 1);
                },
                (_, token) =>
                {
                    published++;
                    return Task.CompletedTask;
                }, callbackContext: PassThroughLlmAsyncMarshaler.Instance, cancellationToken: cancellation.Token));
            Assert.AreEqual(expected: "old", actual: (await store.LoadAsync(id: "Skill")).Instructions);
            Assert.AreEqual(expected: 0, actual: published);
        }

        [Test]
        public async Task CancellationAfterWriteSettlesFlushAndPublishesOnce()
        {
            TaskCompletionSource<bool> entered = new();
            TaskCompletionSource<bool> flush = new();
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: token =>
                {
                    Assert.IsFalse(condition: token.CanBeCanceled);
                    entered.TrySetResult(result: true);
                    return flush.Task;
                });
            using CancellationTokenSource cancellation = new();
            int publications = 0;
            Task<int> write = Save(store: store, record: Record(), publish: (_, token) =>
            {
                Assert.IsFalse(condition: token.CanBeCanceled);
                publications++;
                return Task.CompletedTask;
            }, token: cancellation.Token);
            try
            {
                await Entered(signal: entered.Task);
                cancellation.Cancel();
                Assert.IsFalse(condition: write.IsCompleted);
            }
            finally
            {
                flush.TrySetResult(result: true);
            }

            Assert.AreEqual(expected: 1, actual: await write);
            Assert.AreEqual(expected: 1, actual: publications);
            Assert.AreEqual(expected: "main", actual: (await store.LoadAsync(id: "Skill")).Instructions);
        }

        [Test]
        public async Task CorruptExistingRecordAndOversizeWriteNeverOverwriteCommittedSkill()
        {
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            await Save(store: store, record: Record());
            string path = Directory.GetFiles(path: _root, searchPattern: "*.json")[0];
            string original = File.ReadAllText(path: path);
            Assert.ThrowsAsync<InvalidDataException>(async () =>
                await Save(store: store,
                    record: Record(text: new string(c: 'x', count: FileSkillStore.MaxRecordBytes))));
            Assert.AreEqual(expected: original, actual: File.ReadAllText(path: path));
            File.WriteAllText(path: path, contents: "{broken");
            Assert.ThrowsAsync<InvalidDataException>(async () => await store.ListAsync());
            Assert.ThrowsAsync<InvalidDataException>(async () =>
                await Save(store: store, record: Record(text: "replacement")));
            Assert.AreEqual(expected: "{broken", actual: File.ReadAllText(path: path));
        }

        [Test]
        public async Task RevisionWriteFailureReportsWarningWhileCommittedSkillRemainsAvailable()
        {
            string versionsPath = Path.Combine(path1: _root, path2: "blocked-versions.json");
            Directory.CreateDirectory(path: versionsPath);
            using FileSkillStore store = new(rootDirectory: Path.Combine(path1: _root, path2: "skills"),
                host: PassThroughLlmAsyncMarshaler.Instance);
            FileLuaScriptVersionStore revisions = new(logger: new NullGameLogger(), jsonFilePath: versionsPath,
                host: PassThroughLlmAsyncMarshaler.Instance);
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: revisions,
                _ => null,
                callbackContext: PassThroughLlmAsyncMarshaler.Instance);
            SkillAuthoringResult result =
                await coordinator.CreateAsync(id: "skill", description: "description", instructions: "instructions",
                    toolNames: Array.Empty<string>());
            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: false, actual: result.RevisionRecorded,
                message: "A failed revision file write cannot be reported as recorded.");
            Assert.AreEqual(expected: "instructions", actual: (await store.LoadAsync(id: "Skill")).Instructions);
            Assert.IsNotNull(anObject: catalog.Get(name: "Skill"));
        }

        [Test]
        public async Task PublicationFailureIsAnExplicitCommittedOutcome()
        {
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            Assert.ThrowsAsync<SkillStorePublicationException>(async () => await Save(store: store, record: Record(),
                publish: (_, token) => throw new InvalidOperationException(message: "publication failed")));
            Assert.AreEqual(expected: "main", actual: (await store.LoadAsync(id: "Skill")).Instructions);
        }

        [Test]
        public async Task MultifileLegacyReadMigrationAndMainUpdatePreserveReferenceDocuments()
        {
            Directory.CreateDirectory(path: _root);
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "Skill.json"),
                contents:
                "{\"Id\":\"Skill\",\"Description\":\"legacy\",\"Instructions\":\"main\",\"ToolNames\":[],\"Version\":0," +
                "\"Sections\":[{\"Name\":\"SKILL.md\",\"Content\":\"main\"},{\"Name\":\"reference.md\",\"Content\":\"reference facts\"}]}");
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            SkillRecord loaded = await store.LoadAsync(id: "skill");
            Assert.AreEqual(expected: 2, actual: loaded.Sections.Count);
            Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: _root, path2: "Skill.json")),
                message: "A successful async load migrates the legacy path.");
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(), _ => null,
                callbackContext: PassThroughLlmAsyncMarshaler.Instance);
            await coordinator.RehydrateFromStoreAsync();
            SkillAuthoringResult updated = await coordinator.UpdateAsync(id: "skill", description: null,
                instructions: "new main", toolNames: null);
            Assert.IsTrue(condition: updated.Success);
            using FileSkillStore reopened = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            SkillRecord result = await reopened.LoadAsync(id: "SKILL");
            Assert.AreEqual(expected: "new main", actual: result.Sections[index: 0].Content);
            Assert.AreEqual(expected: "reference facts", actual: result.Sections[index: 1].Content);
        }

        [Test]
        public async Task FailedLegacyMigrationFlushCannotExposeUnconfirmedRecords()
        {
            Directory.CreateDirectory(path: _root);
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "Skill.json"),
                contents: "{\"Id\":\"Skill\",\"Instructions\":\"legacy\",\"Version\":0}");
            bool confirmed = false;
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: _ => Task.FromResult(result: confirmed));
            Assert.ThrowsAsync<SkillStoreDurabilityException>(async () => await store.LoadAsync(id: "Skill"));
            Assert.Throws<InvalidOperationException>(() => store.List());
            confirmed = true;
            Assert.AreEqual(expected: "legacy", actual: (await store.LoadAsync(id: "Skill")).Instructions);
            Assert.AreEqual(expected: 1, actual: Directory.GetFiles(path: _root, searchPattern: "*.json").Length);
        }

        [Test]
        public async Task ReentrantAsyncFlushFailsExplicitlyInsteadOfWaitingOnItsOwnGate()
        {
            using FileSkillStore reader = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            using FileSkillStore writer = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: async _ =>
                {
                    await reader.ListAsync();
                    return true;
                });
            Task write = Save(store: writer, record: Record());
            Assert.AreSame(expected: write, actual: await Task.WhenAny(write, Task.Delay(millisecondsDelay: 5000)),
                message: "Reentrant confirmation must not deadlock.");
            Assert.ThrowsAsync<SkillStoreDurabilityException>(async () => await write);
        }

        [Test]
        public async Task SynchronousMigrationCannotReturnARecordBeforeItsRequiredAsyncConfirmation()
        {
            Directory.CreateDirectory(path: _root);
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "Skill.json"),
                contents: "{\"Id\":\"Skill\",\"Instructions\":\"legacy\",\"Version\":0}");
            bool confirmed = false;
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance,
                confirmDurabilityAsync: _ => Task.FromResult(result: confirmed));
            Assert.Throws<InvalidOperationException>(() => store.TryLoad(id: "Skill", record: out _));
            Assert.ThrowsAsync<SkillStoreDurabilityException>(async () => await store.LoadAsync(id: "Skill"));
            confirmed = true;
            Assert.AreEqual(expected: "legacy", actual: (await store.LoadAsync(id: "Skill")).Instructions);
        }

        // WHY these three: the browser build poisoned itself here. QueueDurability used to park a
        // pending durability confirmation UNCONDITIONALLY under "#if UNITY_WEBGL && !UNITY_EDITOR",
        // but only the async entry points can clear one, and the live callers of the synchronous API
        // are synchronous themselves (SkillAuthoringCoordinator, AgentBuilder). The first skill
        // written in the player succeeded and every later synchronous call threw "Skill durability is
        // unconfirmed"; one skill file left under a legacy name turned even a plain read into that
        // exception, because the read migrates and the migration parked the mark. The editor saw none
        // of it - the "#else" branch already carried the condition. The two behaviour tests pin the
        // contract for every platform, and the third pins that the branch which broke it stays gone.
        // The same correction lives in FileLuaScriptVersionStore.Mutate.
        [Test]
        public void SyncWrites_WithEngineOwnedDurability_LeaveTheSyncApiUsable()
        {
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);

            store.Save(record: Record(text: "first"));
            Assert.DoesNotThrow(() => store.Save(record: Record(text: "second")),
                message: "A second synchronous write must not be blocked by the first one's durability.");
            Assert.DoesNotThrow(() => store.List());
            Assert.IsTrue(condition: store.TryLoad(id: "Skill", record: out SkillRecord loaded));
            Assert.AreEqual(expected: "second", actual: loaded.Instructions);
            Assert.DoesNotThrow(() => store.Delete(id: "Skill"));
            Assert.IsEmpty(collection: store.List());
        }

        [Test]
        public void SyncLoad_OfALegacyFileName_MigratesAndLeavesTheStoreUsable()
        {
            Directory.CreateDirectory(path: _root);
            File.WriteAllText(path: Path.Combine(path1: _root, path2: "Skill.json"),
                contents: "{\"Id\":\"Skill\",\"Instructions\":\"legacy\",\"Version\":0}");
            using FileSkillStore store = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);

            Assert.IsTrue(condition: store.TryLoad(id: "skill", record: out SkillRecord loaded),
                message: "A read must return the record it just migrated, not throw over its own durability.");
            Assert.AreEqual(expected: "legacy", actual: loaded.Instructions);
            Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: _root, path2: "Skill.json")),
                message: "The synchronous read migrates the legacy path.");
            Assert.DoesNotThrow(() => store.List(),
                message: "A migration the engine already made durable must not block every later call.");
        }

        [Test]
        public void DurabilityMark_IsNeverParkedFromAWebGlOnlyBranch_InEitherFileBackedStore()
        {
            string assets = UnityEngine.Application.dataPath;
            string[] guarded =
            {
                Path.Combine(path1: assets,
                    path2: "CoreAiUnity/Runtime/Source/Features/Llm/Infrastructure/FileSkillStore.cs"),
                Path.Combine(path1: assets,
                    path2: "CoreAiUnity/Runtime/Source/Features/Lua/Infrastructure/FileLuaScriptVersionStore.cs")
            };
            foreach (string path in guarded)
            {
                Assert.IsTrue(condition: File.Exists(path: path), message: $"Guarded source not found: {path}");
                string name = Path.GetFileName(path: path);
                bool insideWebGlOnly = false;
                bool queuesForHook = false;
                foreach (string raw in File.ReadAllLines(path: path))
                {
                    string line = raw.Trim();
                    if (line.StartsWith(value: "#if", comparisonType: StringComparison.Ordinal))
                    {
                        insideWebGlOnly = line.Contains(value: "UNITY_WEBGL") && line.Contains(value: "!UNITY_EDITOR");
                        continue;
                    }

                    if (line.StartsWith(value: "#else", comparisonType: StringComparison.Ordinal) ||
                        line.StartsWith(value: "#endif", comparisonType: StringComparison.Ordinal))
                    {
                        insideWebGlOnly = false;
                        continue;
                    }

                    if (line.StartsWith(value: "//", comparisonType: StringComparison.Ordinal) ||
                        !line.Contains(value: "RecordPending(")) continue;

                    Assert.IsFalse(condition: insideWebGlOnly,
                        message: $"{name}: a pending durability confirmation must never be parked from a WebGL-only " +
                                 "branch. Only the async entry points can clear one, the live synchronous callers " +
                                 "cannot, and the editor never runs that branch - so the poisoned store shipped.");
                    queuesForHook |= line.Contains(value: "_customConfirmation");
                }

                Assert.IsTrue(condition: queuesForHook,
                    message:
                    $"{name}: the synchronous path must still queue a confirmation for a CALLER-SUPPLIED hook.");
            }
        }
    }
}
