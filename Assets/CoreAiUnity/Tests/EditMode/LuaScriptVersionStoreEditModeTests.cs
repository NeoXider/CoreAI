using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Lua;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    // WHY no [NonParallelizable]: Unity ships a stripped NUnit (com.unity.ext.nunit,
    // net40/unity-custom) that does not contain the parallel-execution attributes, so the attribute
    // fails to compile and takes down every player build, not just the test run. The Unity test
    // runner executes edit-mode tests sequentially anyway, so there is nothing to opt out of.
    public sealed class LuaScriptVersionStoreEditModeTests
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

        private const string Key = "test_slot";

        [Test]
        public void Memory_FirstSuccess_SetsOriginalAndCurrent()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "a = 1");
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: Key, snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "a = 1", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "a = 1", actual: snap.CurrentLua);
            Assert.AreEqual(expected: 1, actual: snap.History.Count);
        }

        [Test]
        public void Memory_SecondSuccess_PreservesOriginal_UpdatesCurrent()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "v1");
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "v2");
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: Key, snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "v1", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "v2", actual: snap.CurrentLua);
            Assert.AreEqual(expected: 2, actual: snap.History.Count);
        }

        [Test]
        public void Memory_Reset_RestoresCurrentToOriginal()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "v1");
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "v2");
            s.ResetToOriginal(scriptKey: Key);
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: Key, snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "v1", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "v1", actual: snap.CurrentLua);
            Assert.AreEqual(expected: 1, actual: snap.History.Count);
        }

        [Test]
        public void Memory_SeedThenRecord_KeepsOriginalFromSeed()
        {
            MemoryLuaScriptVersionStore s = new();
            s.SeedOriginal(scriptKey: Key, originalLuaSource: "seed", overwriteExistingOriginal: false);
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "edited");
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: Key, snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "seed", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "edited", actual: snap.CurrentLua);
        }

        [Test]
        public void Memory_BuildAgentPromptSection_ContainsBaseline()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "alpha");
            s.RecordSuccessfulExecution(scriptKey: Key, executedLuaSource: "beta");
            string section = s.BuildAgentPromptSection(scriptKey: Key);
            StringAssert.Contains(expected: "Lua_script_versioning", actual: section);
            StringAssert.Contains(expected: Key, actual: section);
            StringAssert.Contains(expected: "alpha", actual: section);
            StringAssert.Contains(expected: "beta", actual: section);
        }

        [Test]
        public void AiPromptComposer_AgentWithKey_AppendsVersionSection()
        {
            MemoryLuaScriptVersionStore versions = new();
            versions.RecordSuccessfulExecution(scriptKey: "ui_logic", executedLuaSource: "print(1)");
            versions.RecordSuccessfulExecution(scriptKey: "ui_logic", executedLuaSource: "print(2)");
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: versions);
            string u = composer.BuildUserPayload(snap: new GameSessionSnapshot(), task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "h",
                LuaScriptVersionKey = "ui_logic"
            });
            StringAssert.Contains(expected: "Mutation_state", actual: u);
            StringAssert.Contains(expected: "print(1)", actual: u);
            StringAssert.Contains(expected: "print(2)", actual: u);
        }

        [Test]
        public void Memory_ResetToRevision_RollsBackCurrentAndTrimsHistory()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: "rev", executedLuaSource: "v0");
            s.RecordSuccessfulExecution(scriptKey: "rev", executedLuaSource: "v1");
            s.RecordSuccessfulExecution(scriptKey: "rev", executedLuaSource: "v2");
            s.ResetToRevision(scriptKey: "rev", revisionIndex: 1);
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "rev", snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "v1", actual: snap.CurrentLua);
            Assert.AreEqual(expected: 2, actual: snap.History.Count);
        }

        [Test]
        public void Memory_ResetAll_RestoresEveryKeyToBaseline()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: "a", executedLuaSource: "a1");
            s.RecordSuccessfulExecution(scriptKey: "a", executedLuaSource: "a2");
            s.RecordSuccessfulExecution(scriptKey: "b", executedLuaSource: "b1");
            s.RecordSuccessfulExecution(scriptKey: "b", executedLuaSource: "b2");
            s.ResetAllToOriginal();
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "a", snapshot: out LuaScriptVersionRecord sa));
            Assert.AreEqual(expected: "a1", actual: sa.OriginalLua);
            Assert.AreEqual(expected: "a1", actual: sa.CurrentLua);
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "b", snapshot: out LuaScriptVersionRecord sb));
            Assert.AreEqual(expected: "b1", actual: sb.CurrentLua);
        }

        [Test]
        public void Memory_GetKnownKeys_IsSorted()
        {
            MemoryLuaScriptVersionStore s = new();
            s.RecordSuccessfulExecution(scriptKey: "z", executedLuaSource: "1");
            s.RecordSuccessfulExecution(scriptKey: "a", executedLuaSource: "1");
            IReadOnlyList<string> keys = s.GetKnownKeys();
            Assert.AreEqual(expected: 2, actual: keys.Count);
            Assert.AreEqual(expected: "a", actual: keys[index: 0]);
            Assert.AreEqual(expected: "z", actual: keys[index: 1]);
        }

        [Test]
        public void FileStore_RoundTrip_PersistsAcrossInstances()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestLuaVersions",
                path3: "v.json");
            if (File.Exists(path: path)) File.Delete(path: path);

            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && Directory.Exists(path: dir))
                Directory.Delete(path: dir, recursive: true);

            {
                FileLuaScriptVersionStore a = new(logger: new NullGameLogger(), jsonFilePath: path);
                a.RecordSuccessfulExecution(key: "k", source: "one");
                a.RecordSuccessfulExecution(key: "k", source: "two");
            }

            FileLuaScriptVersionStore b = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: b.TryGetSnapshot(key: "k", snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "one", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "two", actual: snap.CurrentLua);
            b.ResetToOriginal(key: "k");

            FileLuaScriptVersionStore c = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: c.TryGetSnapshot(key: "k", snapshot: out LuaScriptVersionRecord snap2));
            Assert.AreEqual(expected: "one", actual: snap2.CurrentLua);
        }

        [Test]
        public void FileStore_ResetAll_Persists()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestLuaVersions",
                path3: "reset_all.json");
            if (File.Exists(path: path)) File.Delete(path: path);

            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && Directory.Exists(path: dir))
                Directory.Delete(path: dir, recursive: true);

            {
                FileLuaScriptVersionStore a = new(logger: new NullGameLogger(), jsonFilePath: path);
                a.RecordSuccessfulExecution(key: "x", source: "v1");
                a.RecordSuccessfulExecution(key: "x", source: "v2");
                a.RecordSuccessfulExecution(key: "y", source: "y0");
                a.ResetAllToOriginal();
            }

            FileLuaScriptVersionStore b = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: b.TryGetSnapshot(key: "x", snapshot: out LuaScriptVersionRecord sx));
            Assert.AreEqual(expected: "v1", actual: sx.CurrentLua);
            Assert.IsTrue(condition: b.TryGetSnapshot(key: "y", snapshot: out LuaScriptVersionRecord sy));
            Assert.AreEqual(expected: "y0", actual: sy.CurrentLua);
        }

        // ==================== F-11: retention policy (bounded history) ====================

        [Test]
        public void Memory_RetentionPolicy_100Revisions_BoundedHistory_OriginalAndCurrentIntact()
        {
            MemoryLuaScriptVersionStore s = new(maxIntermediateRevisions: 20);
            for (int i = 0; i < 100; i++) s.RecordSuccessfulExecution(scriptKey: "k", executedLuaSource: "v" + i);

            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "k", snapshot: out LuaScriptVersionRecord snap));
            Assert.LessOrEqual(arg1: snap.History.Count, arg2: 22,
                message: "original + 20 intermediate + current at most.");
            Assert.AreEqual(expected: "v0", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "v99", actual: snap.CurrentLua);
            Assert.AreEqual(expected: 0, actual: snap.History[index: 0].Index,
                message: "Original keeps its original stable index.");
            Assert.AreEqual(expected: 99, actual: snap.History[index: snap.History.Count - 1].Index,
                message: "Current keeps its original stable index.");

            s.ResetToOriginal(scriptKey: "k");
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "k", snapshot: out LuaScriptVersionRecord afterReset));
            Assert.AreEqual(expected: "v0", actual: afterReset.CurrentLua,
                message: "Revert-to-original still works after eviction.");
        }

        [Test]
        public void Memory_RetentionPolicy_ByteBudget_EvictsMiddleButKeepsOriginalAndCurrent()
        {
            // maxIntermediateRevisions is large so only the byte budget drives eviction; each 11-char
            // revision is 11 UTF-8 bytes, and a 15-byte budget cannot hold any intermediate revision
            // alongside original+current, so eviction converges to exactly those two entries.
            MemoryLuaScriptVersionStore s = new(maxIntermediateRevisions: 1000, maxTotalBytes: 15);
            for (int i = 0; i < 5; i++)
                s.RecordSuccessfulExecution(scriptKey: "k", executedLuaSource: "0123456789" + i);

            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "k", snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: 2, actual: snap.History.Count,
                message: "Byte budget evicts every middle revision, never original/current.");
            Assert.AreEqual(expected: 0, actual: snap.History[index: 0].Index);
            Assert.AreEqual(expected: 4, actual: snap.History[index: 1].Index);
        }

        [Test]
        public void Memory_RetentionPolicy_RevertToEvictedRevision_ReturnsNoChange()
        {
            MemoryLuaScriptVersionStore s = new(maxIntermediateRevisions: 2);
            for (int i = 0; i < 10; i++) s.RecordSuccessfulExecution(scriptKey: "k", executedLuaSource: "v" + i);

            // Revision index 1 was evicted (only original(0) + last 2 intermediate + current(9) remain).
            Assert.IsFalse(condition: s.ResetToRevisionChanged(scriptKey: "k", revisionIndex: 1),
                message: "Reverting to an evicted revision is a no-op.");
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "k", snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "v9", actual: snap.CurrentLua,
                message: "State is unchanged after a no-op revert.");
        }

        [Test]
        public void Memory_RetentionPolicy_RevertToStillKeptRevision_UsesStableIndexNotPosition()
        {
            MemoryLuaScriptVersionStore s = new(maxIntermediateRevisions: 2);
            for (int i = 0; i < 10; i++) s.RecordSuccessfulExecution(scriptKey: "k", executedLuaSource: "v" + i);

            // Original (index 0) is always kept regardless of position shifts caused by eviction.
            Assert.IsTrue(condition: s.ResetToRevisionChanged(scriptKey: "k", revisionIndex: 0));
            Assert.IsTrue(condition: s.TryGetSnapshot(scriptKey: "k", snapshot: out LuaScriptVersionRecord snap));
            Assert.AreEqual(expected: "v0", actual: snap.CurrentLua);
        }

        [Test]
        public void FileStore_RetentionPolicy_BoundedAcrossManyRevisions_RoundTrips()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestLuaVersions",
                path3: "retention.json");
            if (File.Exists(path: path)) File.Delete(path: path);

            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && Directory.Exists(path: dir))
                Directory.Delete(path: dir, recursive: true);

            {
                FileLuaScriptVersionStore a = new(logger: new NullGameLogger(), jsonFilePath: path,
                    maxIntermediateRevisions: 5);
                for (int i = 0; i < 50; i++) a.RecordSuccessfulExecution(key: "k", source: "v" + i);
            }

            FileLuaScriptVersionStore b = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: b.TryGetSnapshot(key: "k", snapshot: out LuaScriptVersionRecord snap));
            Assert.LessOrEqual(arg1: snap.History.Count, arg2: 7,
                message: "original + 5 intermediate + current at most.");
            Assert.AreEqual(expected: "v0", actual: snap.OriginalLua);
            Assert.AreEqual(expected: "v49", actual: snap.CurrentLua);
        }

        [Test]
        public void FileStore_InterruptedAtomicWrite_PreservesLiveRevisionHistory()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestLuaVersions",
                path3: "atomic.json");
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: path));
            File.Delete(path: path);
            File.Delete(path: path + ".tmp");
            FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path);
            store.RecordSuccessfulExecution(key: "k", source: "v1");

            try
            {
                FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting =
                    () => throw new IOException(message: "simulated crash");
                Assert.Throws<IOException>(() => store.RecordSuccessfulExecution(key: "k", source: "v2"));
            }
            finally
            {
                FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting = null;
            }

            FileLuaScriptVersionStore reopened = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: reopened.TryGetSnapshot(key: "k", snapshot: out LuaScriptVersionRecord snapshot));
            Assert.AreEqual(expected: "v1", actual: snapshot.CurrentLua);
            Assert.IsEmpty(collection: Directory.GetFiles(path: Path.GetDirectoryName(path: path),
                searchPattern: "atomic.json.*.tmp"));
        }

        [Test]
        public void FileStore_ConstructorDoesNotCreateDirectoriesOrReadCorruptFiles()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-lazy-" + Guid.NewGuid().ToString(format: "N"));
            try
            {
                string path = Path.Combine(path1: root, path2: "versions.json");
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path);
                Assert.IsFalse(condition: Directory.Exists(path: root),
                    message: "Construction must not perform filesystem work.");
                Directory.CreateDirectory(path: root);
                File.WriteAllText(path: path, contents: "{corrupt");
                Assert.DoesNotThrow(() =>
                    new FileLuaScriptVersionStore(logger: new NullGameLogger(), jsonFilePath: path));
                Assert.Throws<InvalidDataException>(() => store.GetKnownKeys());
                Assert.AreEqual(expected: "{corrupt", actual: File.ReadAllText(path: path));
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileStore_AsyncFailedFlushRemainsPendingAcrossInstances_AndRetryDoesNotAddRevision()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-flush-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            bool confirmed = false;
            try
            {
                FileLuaScriptVersionStore writer = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance,
                    confirmDurabilityAsync: _ => Task.FromResult(result: confirmed));
                Assert.ThrowsAsync<IOException>(async () =>
                    await writer.RecordSuccessfulExecutionAsync(key: "key", source: "source"));
                FileLuaScriptVersionStore reader = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                Assert.Throws<InvalidOperationException>(() => reader.GetKnownKeys());
                Assert.ThrowsAsync<IOException>(async () => await reader.GetSnapshotAsync(key: "key"));
                confirmed = true;
                LuaScriptVersionRecord record = await reader.GetSnapshotAsync(key: "key");
                Assert.AreEqual(expected: "source", actual: record.CurrentLua);
                Assert.AreEqual(expected: 1, actual: record.History.Count);
                await reader.RecordSuccessfulExecutionAsync(key: "key", source: "source");
                Assert.AreEqual(expected: 1, actual: (await reader.GetSnapshotAsync(key: "key")).History.Count);
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileStore_AsyncCancellationAfterWriteSettlesBeforeAliasWriterCanStart()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-order-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            TaskCompletionSource<bool> entered = new();
            TaskCompletionSource<bool> flush = new();
            Task write = null;
            Task later = null;
            using CancellationTokenSource cancellation = new();
            try
            {
                FileLuaScriptVersionStore first = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance,
                    confirmDurabilityAsync: token =>
                    {
                        Assert.IsFalse(condition: token.CanBeCanceled);
                        entered.TrySetResult(result: true);
                        return flush.Task;
                    });
                string aliasPath = Path.Combine(path1: root, path2: ".", path3: "versions.json");
                if (Path.DirectorySeparatorChar == '\\') aliasPath = aliasPath.ToUpperInvariant();
                FileLuaScriptVersionStore second = new(logger: new NullGameLogger(), jsonFilePath: aliasPath,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                write = first.RecordSuccessfulExecutionAsync(key: "key", source: "first",
                    cancellationToken: cancellation.Token);
                Assert.AreSame(expected: entered.Task,
                    actual: await Task.WhenAny(entered.Task, Task.Delay(millisecondsDelay: 5000)));
                cancellation.Cancel();
                Assert.IsFalse(condition: write.IsCompleted);
                Task sync = Task.Run(() => Assert.Throws<InvalidOperationException>(() => second.GetKnownKeys()));
                Assert.AreSame(expected: sync, actual: await Task.WhenAny(sync, Task.Delay(millisecondsDelay: 5000)));
                await sync;
                later = second.RecordSuccessfulExecutionAsync(key: "key", source: "second");
                Assert.IsFalse(condition: later.IsCompleted);
                flush.TrySetResult(result: true);
                await write;
                await later;
                LuaScriptVersionRecord result = await second.GetSnapshotAsync(key: "key");
                Assert.AreEqual(expected: "first", actual: result.OriginalLua);
                Assert.AreEqual(expected: "second", actual: result.CurrentLua);
                Assert.AreEqual(expected: 2, actual: result.History.Count);
            }
            finally
            {
                flush.TrySetResult(result: true);
                if (write != null) await write;
                if (later != null) await later;
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileStore_AsyncCancellationAtSwapAndParseFailurePreservePreviousBytes()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-failure-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            try
            {
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                await store.RecordSuccessfulExecutionAsync(key: "key", source: "old");
                string original = File.ReadAllText(path: path);
                using CancellationTokenSource cancellation = new();
                FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting = cancellation.Cancel;
                try
                {
                    Assert.CatchAsync<OperationCanceledException>(async () =>
                        await store.RecordSuccessfulExecutionAsync(key: "key", source: "new",
                            cancellationToken: cancellation.Token));
                }
                finally
                {
                    FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting = null;
                }

                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: path));
                File.WriteAllText(path: path, contents: "{corrupt");
                Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetSnapshotAsync(key: "key"));
                Assert.ThrowsAsync<InvalidDataException>(async () =>
                    await store.RecordSuccessfulExecutionAsync(key: "key", source: "replacement"));
                Assert.AreEqual(expected: "{corrupt", actual: File.ReadAllText(path: path));
                File.WriteAllText(path: path, contents: original);
                Assert.AreEqual(expected: "old", actual: (await store.GetSnapshotAsync(key: "key")).CurrentLua);
            }
            finally
            {
                FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting = null;
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileStore_LegacyJsonUtilityPayloadAndStableRevisionIndicesSurviveAsyncRewrite()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-legacy-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            try
            {
                Directory.CreateDirectory(path: root);
                File.WriteAllText(path: path,
                    contents:
                    "{\"slots\":[{\"scriptKey\":\"legacy\",\"originalLua\":\"first\",\"currentLua\":\"second\",\"history\":[" +
                    "{\"index\":0,\"source\":\"first\",\"utcTicks\":638935920000000001}," +
                    "{\"index\":7,\"source\":\"second\",\"utcTicks\":638935920000000002}]}]}");
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                LuaScriptVersionRecord before = await store.GetSnapshotAsync(key: "legacy");
                Assert.AreEqual(expected: "first", actual: before.OriginalLua);
                Assert.AreEqual(expected: "second", actual: before.CurrentLua);
                Assert.AreEqual(expected: 638935920000000002L, actual: before.History[index: 1].UtcTicks);
                await store.RecordSuccessfulExecutionAsync(key: "legacy", source: "third");
                FileLuaScriptVersionStore reopened = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                LuaScriptVersionRecord after = await reopened.GetSnapshotAsync(key: "legacy");
                Assert.AreEqual(expected: before.OriginalLua, actual: after.OriginalLua);
                Assert.AreEqual(expected: before.History[index: 1].UtcTicks, actual: after.History[index: 1].UtcTicks);
                Assert.AreEqual(expected: before.History[index: 1].Index + 1, actual: after.History[index: 2].Index);
                Assert.AreEqual(expected: "third", actual: after.CurrentLua);
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileStore_DesktopAtomicWorkDoesNotHoldTheCallingThread()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-worker-" + Guid.NewGuid().ToString(format: "N"));
            TaskCompletionSource<bool> entered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim release = new(initialState: false);
            int callerThread = Thread.CurrentThread.ManagedThreadId;
            int fileThread = callerThread;
            Task write = null;
            try
            {
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(),
                    jsonFilePath: Path.Combine(path1: root, path2: "versions.json"),
                    host: PassThroughLlmAsyncMarshaler.Instance);
                FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting = () =>
                {
                    fileThread = Thread.CurrentThread.ManagedThreadId;
                    entered.TrySetResult(result: true);
                    if (!release.Wait(timeout: TimeSpan.FromSeconds(value: 5)))
                        throw new TimeoutException(message: "The test must release pending filesystem work.");
                };
                write = store.RecordSuccessfulExecutionAsync(key: "key", source: "source");
                Assert.AreSame(expected: entered.Task,
                    actual: await Task.WhenAny(entered.Task, Task.Delay(millisecondsDelay: 5000)));
                await Task.Yield();
                Assert.IsFalse(condition: write.IsCompleted,
                    message: "The caller can continue while private filesystem work is pending.");
                Assert.AreNotEqual(expected: callerThread, actual: fileThread,
                    message: "Desktop filesystem work must not run inline on the caller.");
            }
            finally
            {
                release.Set();
                FileLuaScriptVersionStore.BeforeAtomicReplaceForTesting = null;
                if (write != null) await write;
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [TestCase(arg: "{}")]
        [TestCase(arg: "{\"slots\":null}")]
        public async Task FileStore_MissingSlotCollectionCannotBecomeAnEmptySuccessfulLoad(string invalidJson)
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-schema-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            try
            {
                Directory.CreateDirectory(path: root);
                File.WriteAllText(path: path, contents: invalidJson);
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetKnownKeysAsync());
                Assert.AreEqual(expected: invalidJson, actual: File.ReadAllText(path: path));
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public async Task FileStore_OversizedVersionDoesNotReplaceThePreviousHistory()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-limit-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            try
            {
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                await store.RecordSuccessfulExecutionAsync(key: "key", source: "old");
                string oldBytes = File.ReadAllText(path: path);
                Assert.ThrowsAsync<InvalidDataException>(async () =>
                    await store.RecordSuccessfulExecutionAsync(key: "key",
                        source: new string(c: 'x', count: FileLuaScriptVersionStore.MaxStoreBytes)));
                Assert.AreEqual(expected: oldBytes, actual: File.ReadAllText(path: path));
                Assert.AreEqual(expected: "old", actual: (await store.GetSnapshotAsync(key: "key")).CurrentLua);
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        // WHY: the browser build poisoned itself here. The synchronous Mutate() used to park a pending
        // durability confirmation under "#if UNITY_WEBGL && !UNITY_EDITOR", but only the async entry
        // points can clear one and the production callers of this API are synchronous
        // (LuaCsModRuntime.RecordRevision and friends). The first mod that recorded a revision
        // succeeded and every later synchronous call threw "Version durability is unconfirmed" - two
        // red errors per mod load in the player.
        [Test]
        public void FileStore_RepeatedSyncWrites_LeaveTheSyncApiUsable()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-sync-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            try
            {
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                store.SeedOriginal(key: "mod_a", source: "print('a')");
                Assert.DoesNotThrow(() => store.RecordSuccessfulExecution(key: "mod_a", source: "print('a2')"));
                Assert.DoesNotThrow(() => store.SeedOriginal(key: "mod_b", source: "print('b')"));
                Assert.DoesNotThrow(() => store.GetKnownKeys());
                Assert.IsTrue(condition: store.TryGetSnapshot(key: "mod_a",
                    snapshot: out LuaScriptVersionRecord snapshot));
                Assert.AreEqual(expected: "print('a2')", actual: snapshot.CurrentLua);
                Assert.AreEqual(expected: 2, actual: store.GetKnownKeys().Count);
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public void FileStore_SyncWrite_WithoutDurableStorage_FailsVisiblyAndKeepsReading()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-versions-nodurable-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "versions.json");
            try
            {
                FileLuaScriptVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path,
                    host: PassThroughLlmAsyncMarshaler.Instance);
                store.SeedOriginal(key: "mod_a", source: "print('a')");
                store.FlushDurabilityForTesting = () => false;

                Assert.Throws<IOException>(() => store.RecordSuccessfulExecution(key: "mod_a", source: "print('a2')"),
                    message: "A page with no durable storage must fail the write visibly, not report success.");

                store.FlushDurabilityForTesting = null;
                Assert.DoesNotThrow(() => store.GetKnownKeys(),
                    message: "A refused flush must not leave the store unusable for every later call.");
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }
    }
}
