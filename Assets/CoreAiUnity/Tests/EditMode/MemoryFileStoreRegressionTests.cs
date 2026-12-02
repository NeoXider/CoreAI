using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.AiMemory;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class MemoryFileStoreRegressionTests
    {
        private string _root;
        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-memory-contract-" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _root);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
            if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
        }

        [TestCase(arg: "versionsJson")]
        [TestCase(arg: "chatHistoryJson")]
        [TestCase(arg: "transcriptEntriesJson")]
        public async Task CorruptEmbeddedJson_ReadAndMutation_PreserveOriginalBytes(string field)
        {
            string path = Path.Combine(path1: _root, path2: AgentMemoryFileKey.FileStem(roleId: "role") + ".json");
            string encoded = JsonConvert.SerializeObject(
                value: new System.Collections.Generic.Dictionary<string, object>
                    { [key: "memory"] = "recoverable fact", [key: field] = "{unfinished" });
            File.WriteAllText(path: path, contents: encoded);
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root);
            Assert.AreEqual(expected: AgentMemoryLoadStatus.Failed,
                actual: store.TryLoadDetailed(roleId: "role", state: out _));
            Exception fault = await Capture(task: store.MutateAsync(roleId: "role", state =>
            {
                state.Memory = "replacement";
                return true;
            }));
            Assert.IsNotNull(anObject: fault);
            Assert.AreEqual(expected: encoded, actual: File.ReadAllText(path: path));
            Assert.IsFalse(condition: Directory.EnumerateFiles(path: _root, searchPattern: "*.history.jsonl").Any());
        }

        [TestCase(arg1: "Math", arg2: "math")]
        [TestCase(arg1: "a/b", arg2: "a_b_3a8e75c1")]
        public async Task LogicalRoles_WithLegacyAliases_RemainIndependent(string firstRole, string secondRole)
        {
            if (firstRole == "a/b") secondRole = AgentMemoryFileKey.LegacyFileStem(roleId: firstRole);
            using FileAgentMemoryStore first = new(log: null, rootDirectory: _root);
            using FileAgentMemoryStore peer = new(log: null, rootDirectory: _root);
            await first.SaveAsync(roleId: firstRole, state: new AgentMemoryState { Memory = "first fact" });
            await peer.SaveAsync(roleId: secondRole, state: new AgentMemoryState { Memory = "second fact" });
            await first.AppendChatMessageAsync(roleId: firstRole, role: "user", content: "first history");
            await peer.AppendChatMessageAsync(roleId: secondRole, role: "user", content: "second history");
            Assert.IsTrue(condition: peer.TryLoad(roleId: firstRole, state: out AgentMemoryState a));
            Assert.IsTrue(condition: first.TryLoad(roleId: secondRole, state: out AgentMemoryState b));
            Assert.AreEqual(expected: "first fact", actual: a.Memory);
            Assert.AreEqual(expected: "second fact", actual: b.Memory);
            Assert.AreEqual(expected: "first history", actual: peer.GetChatHistory(roleId: firstRole).Single().Content);
            Assert.AreEqual(expected: "second history",
                actual: first.GetChatHistory(roleId: secondRole).Single().Content);
            await first.ClearChatHistoryAsync(roleId: firstRole);
            Assert.IsEmpty(collection: first.GetChatHistory(roleId: firstRole));
            Assert.AreEqual(expected: "second history",
                actual: peer.GetChatHistory(roleId: secondRole).Single().Content);
        }

        [Test]
        public void LegacyMigration_UnambiguousIdentity_PreservesSourceBackup()
        {
            string legacy = Path.Combine(path1: _root, path2: "teacher.json");
            string bytes = "{\"memory\":\"legacy fact\"}";
            File.WriteAllText(path: legacy, contents: bytes);
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root);
            Assert.IsTrue(condition: store.TryLoad(roleId: "teacher", state: out AgentMemoryState state));
            Assert.AreEqual(expected: "legacy fact", actual: state.Memory);
            Assert.AreEqual(expected: bytes, actual: File.ReadAllText(path: legacy + ".legacy"));
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: _root,
                path2: AgentMemoryFileKey.FileStem(roleId: "teacher") + ".json")));
        }

        [Test]
        public async Task LegacyMigration_AmbiguousSanitizedIdentity_RejectsWithoutWriting()
        {
            const string role = "a/b";
            string legacy = Path.Combine(path1: _root,
                path2: AgentMemoryFileKey.LegacyFileStem(roleId: role) + ".json");
            string bytes = "{\"memory\":\"owner unknown\"}";
            File.WriteAllText(path: legacy, contents: bytes);
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root);
            Assert.IsNotNull(anObject: await Capture(task: store.SaveAsync(roleId: role,
                state: new AgentMemoryState { Memory = "replacement" })));
            Assert.AreEqual(expected: bytes, actual: File.ReadAllText(path: legacy));
            Assert.AreEqual(expected: 1, actual: Directory.EnumerateFiles(path: _root).Count());
        }

        [Test]
        public async Task LegacyMigration_RoleResemblingCanonicalStem_CannotAdoptAnotherHistory()
        {
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root);
            await store.AppendChatMessageAsync(roleId: "owner", role: "user", content: "private fact");
            string alias = AgentMemoryFileKey.FileStem(roleId: "owner");
            Assert.Throws<InvalidDataException>(() => store.GetChatHistory(roleId: alias));
            Assert.AreEqual(expected: "private fact", actual: store.GetChatHistory(roleId: "owner").Single().Content);
            Assert.AreEqual(expected: 1, actual: Directory.EnumerateFiles(path: _root).Count());
        }

        [Test]
        public async Task ResidentCache_ScopeChurn_IsBoundedAndDisposalReleasesPathLeases()
        {
            int before = FileAgentMemoryStore.SharedPathStateCount;
            FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxResidentHistories: 2);
            for (int index = 0; index < 24; index++)
            {
                await store.AppendChatMessageAsync(roleId: "role-" + index, role: "user", content: "fact-" + index);
                Assert.LessOrEqual(arg1: store.ResidentHistoryCount, arg2: 2);
            }

            Assert.AreEqual(expected: "fact-0", actual: store.GetChatHistory(roleId: "role-0").Single().Content);
            store.Dispose();
            Assert.AreEqual(expected: 0, actual: store.ResidentHistoryCount);
            Assert.LessOrEqual(arg1: FileAgentMemoryStore.SharedPathStateCount, arg2: before);
        }

        [Test]
        public void ResidentCache_TransientPartitions_AreRefusedInsteadOfSilentlyEvicted()
        {
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxResidentHistories: 1);
            store.AppendChatMessage(roleId: "first", role: "user", content: "transient fact", persistToDisk: false);
            Assert.Throws<InvalidOperationException>(() => store.GetChatHistory(roleId: "second"));
            Assert.AreEqual(expected: "transient fact", actual: store.GetChatHistory(roleId: "first").Single().Content);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task DisposedReader_CannotStrandHealthyPeerGate(bool transcript)
        {
            FileAgentMemoryStore old = new(log: null, rootDirectory: _root);
            old.Dispose();
            if (transcript)
                Assert.Throws<ObjectDisposedException>(() => old.GetTranscriptEntries(roleId: "role", maxEntries: 10));
            else Assert.Throws<ObjectDisposedException>(() => old.GetChatHistory(roleId: "role"));
            using FileAgentMemoryStore peer = new(log: null, rootDirectory: _root);
            Task mutation = peer.AppendChatMessageAsync(roleId: "role", role: "user", content: "healthy");
            Assert.AreSame(expected: mutation,
                actual: await Task.WhenAny(mutation, Task.Delay(millisecondsDelay: 5000)));
            await mutation;
            Assert.AreEqual(expected: "healthy", actual: peer.GetChatHistory(roleId: "role").Single().Content);
        }

        [Test]
        public async Task Disposal_WithAdmittedMutatorAndPeerWaiter_DoesNotCreateTwoGates()
        {
            FileAgentMemoryStore old = new(log: null, rootDirectory: _root);
            using FileAgentMemoryStore peer = new(log: null, rootDirectory: _root);
            using ManualResetEventSlim release = new(initialState: false);
            TaskCompletionSource<bool> entered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            Task first = Task.Run(() => old.MutateAsync(roleId: "role", state =>
            {
                entered.TrySetResult(result: true);
                if (!release.Wait(timeout: TimeSpan.FromSeconds(value: 5)))
                    throw new TimeoutException(message: "Mutator was not released.");
                state.Memory = "first";
                return true;
            }));
            Assert.AreSame(expected: entered.Task,
                actual: await Task.WhenAny(entered.Task, Task.Delay(millisecondsDelay: 5000)));
            Task second = peer.MutateAsync(roleId: "role", state =>
            {
                state.Memory += " second";
                return true;
            });
            Assert.IsFalse(condition: second.IsCompleted);
            old.Dispose();
            release.Set();
            Task joined = Task.WhenAll(first, second);
            Assert.AreSame(expected: joined, actual: await Task.WhenAny(joined, Task.Delay(millisecondsDelay: 5000)));
            await joined;
            Assert.IsTrue(condition: peer.TryLoad(roleId: "role", state: out AgentMemoryState result));
            Assert.AreEqual(expected: "first second", actual: result.Memory);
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
    }
}
