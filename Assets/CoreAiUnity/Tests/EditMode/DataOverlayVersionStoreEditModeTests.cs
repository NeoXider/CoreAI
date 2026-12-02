using System;
using System.IO;
using CoreAI.Ai;
using CoreAI.Ai.LuaCs;
using CoreAI.Authority;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Lua;
using CoreAI.Session;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class DataOverlayVersionStoreEditModeTests
    {
        [Test]
        public void Memory_ApplyThenReset_RestoresBaseline()
        {
            MemoryDataOverlayVersionStore s = new();
            s.RecordSuccessfulApply(overlayKey: "prog.baseline", jsonOrTextPayload: "{\"lvl\":1}");
            s.RecordSuccessfulApply(overlayKey: "prog.baseline", jsonOrTextPayload: "{\"lvl\":2}");
            s.ResetToOriginal(overlayKey: "prog.baseline");
            Assert.IsTrue(
                condition: s.TryGetCurrentPayload(overlayKey: "prog.baseline", currentPayload: out string cur));
            Assert.AreEqual(expected: "{\"lvl\":1}", actual: cur);
        }

        [Test]
        public void Memory_ResetAll_AllKeys()
        {
            MemoryDataOverlayVersionStore s = new();
            s.RecordSuccessfulApply(overlayKey: "a", jsonOrTextPayload: "1");
            s.RecordSuccessfulApply(overlayKey: "a", jsonOrTextPayload: "2");
            s.RecordSuccessfulApply(overlayKey: "b", jsonOrTextPayload: "x");
            s.RecordSuccessfulApply(overlayKey: "b", jsonOrTextPayload: "y");
            s.ResetAllToOriginal();
            Assert.IsTrue(condition: s.TryGetCurrentPayload(overlayKey: "a", currentPayload: out string ca));
            Assert.AreEqual(expected: "1", actual: ca);
            Assert.IsTrue(condition: s.TryGetCurrentPayload(overlayKey: "b", currentPayload: out string cb));
            Assert.AreEqual(expected: "x", actual: cb);
        }

        [Test]
        public void FileStore_RoundTrip()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestDataOverlays",
                path3: "d.json");
            if (File.Exists(path: path)) File.Delete(path: path);

            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && Directory.Exists(path: dir))
                Directory.Delete(path: dir, recursive: true);

            {
                FileDataOverlayVersionStore a = new(logger: new NullGameLogger(), jsonFilePath: path);
                a.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "{\"n\":1}");
                a.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "{\"n\":2}");
            }

            FileDataOverlayVersionStore b = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: b.TryGetSnapshot(overlayKey: "k", snapshot: out DataOverlayVersionRecord snap));
            Assert.AreEqual(expected: "{\"n\":1}", actual: snap.OriginalPayload);
            Assert.AreEqual(expected: "{\"n\":2}", actual: snap.CurrentPayload);
        }

        [Test]
        public void AiPromptComposer_AgentWithOverlayCsv_AppendsSections()
        {
            MemoryDataOverlayVersionStore data = new();
            data.RecordSuccessfulApply(overlayKey: "arena.meta", jsonOrTextPayload: "{\"xp\":0}");
            data.RecordSuccessfulApply(overlayKey: "arena.meta", jsonOrTextPayload: "{\"xp\":10}");
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(),
                dataOverlayVersions: data);
            string u = composer.BuildUserPayload(snap: new GameSessionSnapshot(), task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "h",
                DataOverlayVersionKeysCsv = "arena.meta"
            });
            StringAssert.Contains(expected: "Mutation_state", actual: u);
            StringAssert.Contains(expected: "arena.meta", actual: u);
            StringAssert.Contains(expected: "\"xp\":0", actual: u);
            StringAssert.Contains(expected: "\"xp\":10", actual: u);
        }

        [Test]
        public void Memory_ResetToRevision_RollsBackCurrentAndTrimsHistory()
        {
            MemoryDataOverlayVersionStore s = new();
            s.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "{\"n\":1}");
            s.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "{\"n\":2}");
            s.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "{\"n\":3}");
            s.ResetToRevision(overlayKey: "k", revisionIndex: 1);
            Assert.IsTrue(condition: s.TryGetSnapshot(overlayKey: "k", snapshot: out DataOverlayVersionRecord snap));
            Assert.AreEqual(expected: "{\"n\":2}", actual: snap.CurrentPayload);
            Assert.AreEqual(expected: 2, actual: snap.History.Count);
        }

        // ==================== F-11: retention policy (bounded history) ====================

        [Test]
        public void Memory_RetentionPolicy_100Revisions_BoundedHistory_OriginalAndCurrentIntact()
        {
            MemoryDataOverlayVersionStore s = new(maxIntermediateRevisions: 20);
            for (int i = 0; i < 100; i++) s.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "p" + i);

            Assert.IsTrue(condition: s.TryGetSnapshot(overlayKey: "k", snapshot: out DataOverlayVersionRecord snap));
            Assert.LessOrEqual(arg1: snap.History.Count, arg2: 22,
                message: "original + 20 intermediate + current at most.");
            Assert.AreEqual(expected: "p0", actual: snap.OriginalPayload);
            Assert.AreEqual(expected: "p99", actual: snap.CurrentPayload);
            Assert.AreEqual(expected: 0, actual: snap.History[index: 0].Index);
            Assert.AreEqual(expected: 99, actual: snap.History[index: snap.History.Count - 1].Index);

            s.ResetToOriginal(overlayKey: "k");
            Assert.IsTrue(condition: s.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string afterReset));
            Assert.AreEqual(expected: "p0", actual: afterReset,
                message: "Revert-to-original still works after eviction.");
        }

        [Test]
        public void Memory_RetentionPolicy_ByteBudget_EvictsMiddleButKeepsOriginalAndCurrent()
        {
            MemoryDataOverlayVersionStore s = new(maxIntermediateRevisions: 1000, maxTotalBytes: 15);
            for (int i = 0; i < 5; i++) s.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "0123456789" + i);

            Assert.IsTrue(condition: s.TryGetSnapshot(overlayKey: "k", snapshot: out DataOverlayVersionRecord snap));
            Assert.AreEqual(expected: 2, actual: snap.History.Count,
                message: "Byte budget evicts every middle revision, never original/current.");
            Assert.AreEqual(expected: 0, actual: snap.History[index: 0].Index);
            Assert.AreEqual(expected: 4, actual: snap.History[index: 1].Index);
        }

        [Test]
        public void Memory_RetentionPolicy_RevertToEvictedRevision_ReturnsNoChange()
        {
            MemoryDataOverlayVersionStore s = new(maxIntermediateRevisions: 2);
            for (int i = 0; i < 10; i++) s.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "p" + i);

            Assert.IsFalse(condition: s.ResetToRevisionChanged(overlayKey: "k", revisionIndex: 1),
                message: "Reverting to an evicted revision is a no-op.");
            Assert.IsTrue(condition: s.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string cur));
            Assert.AreEqual(expected: "p9", actual: cur, message: "State is unchanged after a no-op revert.");
        }

        [Test]
        public void FileStore_RetentionPolicy_BoundedAcrossManyRevisions_RoundTrips()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestDataOverlays",
                path3: "retention.json");
            if (File.Exists(path: path)) File.Delete(path: path);

            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && Directory.Exists(path: dir))
                Directory.Delete(path: dir, recursive: true);

            {
                FileDataOverlayVersionStore a = new(logger: new NullGameLogger(), jsonFilePath: path,
                    maxIntermediateRevisions: 5);
                for (int i = 0; i < 50; i++) a.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "p" + i);
            }

            FileDataOverlayVersionStore b = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: b.TryGetSnapshot(overlayKey: "k", snapshot: out DataOverlayVersionRecord snap));
            Assert.LessOrEqual(arg1: snap.History.Count, arg2: 7,
                message: "original + 5 intermediate + current at most.");
            Assert.AreEqual(expected: "p0", actual: snap.OriginalPayload);
            Assert.AreEqual(expected: "p49", actual: snap.CurrentPayload);
        }

        [Test]
        public void FileStore_InterruptedAtomicWrite_PreservesLiveRevisionHistory()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestDataOverlays",
                path3: "atomic.json");
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: path));
            File.Delete(path: path);
            File.Delete(path: path + ".tmp");
            FileDataOverlayVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path);
            store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "p1");

            try
            {
                FileDataOverlayVersionStore.BeforeAtomicReplaceForTesting =
                    () => throw new IOException(message: "simulated crash");
                DataOverlayPersistenceException error = Assert.Throws<DataOverlayPersistenceException>(() =>
                    store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "p2"));
                Assert.IsFalse(condition: error.LocalCommitCompleted);
                Assert.IsTrue(condition: store.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string live));
                Assert.AreEqual(expected: "p1", actual: live);
            }
            finally
            {
                FileDataOverlayVersionStore.BeforeAtomicReplaceForTesting = null;
            }

            FileDataOverlayVersionStore reopened = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: reopened.TryGetSnapshot(overlayKey: "k",
                snapshot: out DataOverlayVersionRecord snapshot));
            Assert.AreEqual(expected: "p1", actual: snapshot.CurrentPayload);
            Assert.IsFalse(condition: File.Exists(path: path + ".tmp"));
            store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "p2");
            FileDataOverlayVersionStore retried = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(
                condition: retried.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string persisted));
            Assert.AreEqual(expected: "p2", actual: persisted);
        }

        [Test]
        public void MOD010_EmptyOriginalSurvivesSeedResetAllAndFileReopen()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestDataOverlays",
                path3: "empty-baseline.json");
            File.Delete(path: path);
            FileDataOverlayVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path);
            store.RecordSuccessfulApply(overlayKey: "empty", jsonOrTextPayload: "");
            store.RecordSuccessfulApply(overlayKey: "empty", jsonOrTextPayload: "{}");
            store.SeedOriginal(overlayKey: "empty", originalPayload: "replacement");
            Assert.IsTrue(condition: store.TryGetSnapshot(overlayKey: "empty",
                snapshot: out DataOverlayVersionRecord snapshot));
            Assert.AreEqual(expected: "", actual: snapshot.OriginalPayload);
            Assert.AreEqual(expected: "{}", actual: snapshot.CurrentPayload);
            Assert.AreEqual(expected: 2, actual: snapshot.History.Count);
            FileDataOverlayVersionStore reopened = new(logger: new NullGameLogger(), jsonFilePath: path);
            reopened.ResetToOriginal(overlayKey: "empty");
            Assert.IsTrue(
                condition: reopened.TryGetCurrentPayload(overlayKey: "empty", currentPayload: out string empty));
            Assert.AreEqual(expected: "", actual: empty);
            reopened.RecordSuccessfulApply(overlayKey: "empty", jsonOrTextPayload: "{\"edit\":true}");
            reopened.ResetAllToOriginal();
            FileDataOverlayVersionStore final = new(logger: new NullGameLogger(), jsonFilePath: path);
            Assert.IsTrue(condition: final.TryGetSnapshot(overlayKey: "empty",
                snapshot: out DataOverlayVersionRecord finalSnapshot));
            Assert.AreEqual(expected: "", actual: finalSnapshot.CurrentPayload);
            Assert.AreEqual(expected: "", actual: finalSnapshot.OriginalPayload);
            Assert.AreEqual(expected: 1, actual: finalSnapshot.History.Count);
        }

        private sealed class OverlayWritePolicy : ILuaVersioningWritePolicy
        {
            public bool CanWrite(string ownerModId, ActorContext? actorContext, string key, bool luaHistory)
            {
                return ownerModId == "writer" && key == "k" && !luaHistory;
            }
        }

        private sealed class OverlaySink : IAiGameCommandSink
        {
            public int Count;

            public void Publish(ApplyAiGameCommand command)
            {
                Count++;
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void MOD002_FailedLuaApplyDoesNotPublishAndAnIdenticalRetryPersists(bool refuseArming)
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestDataOverlays",
                path3: "retry-" + refuseArming + ".json");
            File.Delete(path: path);
            FileDataOverlayVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path);
            store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "{\"initial\":true}");
            OverlaySink sink = new();
            LuaCsModStack stack = LuaCsModRuntimeFactory.Create(options: new LuaCsModStackOptions
            {
                DataOverlayVersions = store, CommandSink = sink, VersioningWritePolicy = new OverlayWritePolicy()
            });
            ActorContext actor = new LocalActorIdentityProvider(actorId: "overlay-writer")
                .GetActorContext(roleId: BuiltInAgentRoleIds.Agent);
            System.Threading.SynchronizationContext context = System.Threading.SynchronizationContext.Current;
            System.Threading.SynchronizationContext.SetSynchronizationContext(syncContext: null);
            try
            {
                if (refuseArming)
                    FileDataOverlayVersionStore.PersistenceArmingForTesting = () => false;
                else
                    FileDataOverlayVersionStore.BeforeAtomicReplaceForTesting =
                        () => throw new IOException(message: "injected write failure");
                Assert.Catch(() => stack.Runtime.LoadMod(caller: actor, id: "writer",
                    luaCode: "coreai_data_apply('k','{}')",
                    capabilities: LuaCapabilities.Read | LuaCapabilities.WorldEdit, persistToStore: false));
                Assert.AreEqual(expected: 0, actual: sink.Count);
                Assert.IsFalse(condition: stack.Runtime.IsLoaded(caller: actor, id: "writer"));
                Assert.IsTrue(
                    condition: store.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string current));
                Assert.AreEqual(expected: "{\"initial\":true}", actual: current);
                FileDataOverlayVersionStore.PersistenceArmingForTesting = null;
                FileDataOverlayVersionStore.BeforeAtomicReplaceForTesting = null;
                stack.Runtime.LoadMod(caller: actor, id: "writer", luaCode: "coreai_data_apply('k','{}')",
                    capabilities: LuaCapabilities.Read | LuaCapabilities.WorldEdit, persistToStore: false);
                Assert.AreEqual(expected: 1, actual: sink.Count);
                FileDataOverlayVersionStore reopened = new(logger: new NullGameLogger(), jsonFilePath: path);
                Assert.IsTrue(condition: reopened.TryGetCurrentPayload(overlayKey: "k",
                    currentPayload: out string persisted));
                Assert.AreEqual(expected: "{}", actual: persisted);
            }
            finally
            {
                FileDataOverlayVersionStore.PersistenceArmingForTesting = null;
                FileDataOverlayVersionStore.BeforeAtomicReplaceForTesting = null;
                if (stack.Runtime.IsLoaded(caller: actor, id: "writer"))
                    stack.Runtime.UnloadMod(caller: actor, id: "writer");
                System.Threading.SynchronizationContext.SetSynchronizationContext(syncContext: context);
            }
        }

        [Test]
        public void MOD002_RefusedArmingReportsLocalCommitAndKeepsTheLiveBaseline()
        {
            string path = Path.Combine(path1: Application.temporaryCachePath, path2: "CoreAI_TestDataOverlays",
                path3: "arming.json");
            File.Delete(path: path);
            FileDataOverlayVersionStore store = new(logger: new NullGameLogger(), jsonFilePath: path);
            store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "old");
            try
            {
                FileDataOverlayVersionStore.PersistenceArmingForTesting = () => false;
                DataOverlayPersistenceException error =
                    Assert.Throws<DataOverlayPersistenceException>(() =>
                        store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "new"));
                Assert.IsTrue(condition: error.LocalCommitCompleted);
                Assert.IsTrue(
                    condition: store.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string current));
                Assert.AreEqual(expected: "old", actual: current);
                FileDataOverlayVersionStore reopened = new(logger: new NullGameLogger(), jsonFilePath: path);
                Assert.IsTrue(
                    condition: reopened.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string local));
                Assert.AreEqual(expected: "new", actual: local);
            }
            finally
            {
                FileDataOverlayVersionStore.PersistenceArmingForTesting = null;
            }

            store.RecordSuccessfulApply(overlayKey: "k", jsonOrTextPayload: "new");
            Assert.IsTrue(condition: store.TryGetCurrentPayload(overlayKey: "k", currentPayload: out string retried));
            Assert.AreEqual(expected: "new", actual: retried);
        }
    }
}
