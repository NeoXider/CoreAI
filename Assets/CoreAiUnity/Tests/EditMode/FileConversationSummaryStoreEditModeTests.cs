using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class FileConversationSummaryStoreEditModeTests
    {
        private static string NewTempRoot()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAITestSummary_" + Path.GetRandomFileName());
            Directory.CreateDirectory(path: root);
            return root;
        }

        private static void DeleteRoot(string root)
        {
            try
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
            catch
            {
                /* best effort */
            }
        }

        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(continueOnCapturedContext: false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private sealed class RecordingSynchronizationContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
                SynchronizationContext previous = Current;
                SetSynchronizationContext(syncContext: this);
                try
                {
                    d(state: state);
                }
                finally
                {
                    SetSynchronizationContext(syncContext: previous);
                }
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                SynchronizationContext previous = Current;
                SetSynchronizationContext(syncContext: this);
                try
                {
                    d(state: state);
                }
                finally
                {
                    SetSynchronizationContext(syncContext: previous);
                }
            }
        }

        [Test]
        public void FileConversationSummaryStore_PersistsPerRole()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null);
                const string role = "SmartChat";
                store.SaveSummary(roleId: role, summary: "line a");
                Assert.AreEqual(expected: "line a", actual: store.LoadSummary(roleId: role));
                store.SaveSummary(roleId: role, summary: "line b");
                Assert.AreEqual(expected: "line b", actual: store.LoadSummary(roleId: role));
                store.ClearSummary(roleId: role);
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: role));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task SaveAsync_Then_LoadAsync_RoundTrips()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null);
                await store.SaveSummaryAsync(roleId: "RoleA", summary: "async summary");
                Assert.AreEqual(expected: "async summary", actual: await store.LoadSummaryAsync(roleId: "RoleA"));
                Assert.AreEqual(expected: "async summary", actual: store.LoadSummary(roleId: "RoleA"));

                await store.ClearSummaryAsync(roleId: "RoleA");
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "RoleA"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task SaveAsync_ConcurrentWrites_FinalFileIsValidJsonOfOneWrite()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore storeA = new(rootDirectory: root, log: null);
                FileConversationSummaryStore storeB = new(rootDirectory: Path.Combine(path1: root, path2: "."),
                    log: null);
                const string role = "ConcurrentRole";
                string[] values = Enumerable.Range(start: 0, count: 24).Select(i => "summary_" + i).ToArray();

                List<Task> tasks = new();
                for (int i = 0; i < values.Length; i++)
                {
                    FileConversationSummaryStore target = i % 2 == 0 ? storeA : storeB;
                    tasks.Add(item: target.SaveSummaryAsync(roleId: role, summary: values[i]));
                }

                await Task.WhenAll(tasks: tasks);

                string path = Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: role) + ".json");
                Assert.IsTrue(condition: File.Exists(path: path));
                Assert.AreEqual(expected: 0, actual: Directory.GetFiles(path: root, searchPattern: "*.tmp").Length,
                    message: "No leftover tmp files");

                string json = File.ReadAllText(path: path);
                Assert.DoesNotThrow(() => JsonConvert.DeserializeObject<object>(value: json));
                FileConversationSummaryStore reader = new(rootDirectory: root, log: null);
                Assert.That(actual: values, expression: Does.Contain(expected: reader.LoadSummary(roleId: role)));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task RootIsFile_SaveFailsHonestlyInsteadOfSilentSuccess()
        {
            string file = Path.GetTempFileName();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: file, log: null);

                Exception syncFailure = null;
                try
                {
                    store.SaveSummary(roleId: "Role", summary: "v");
                }
                catch (Exception ex)
                {
                    syncFailure = ex;
                }

                Assert.IsNotNull(anObject: syncFailure, message: "Sync save against a file root must throw.");

                Exception asyncFailure = await CaptureAsync(() => store.SaveSummaryAsync(roleId: "Role", summary: "v"));
                Assert.IsNotNull(anObject: asyncFailure, message: "Async save against a file root must throw.");

                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "Role"));
                Exception loadFailure = await CaptureAsync(() => store.LoadSummaryAsync(roleId: "Role"));
                Assert.That(actual: loadFailure, expression: Is.InstanceOf<IOException>(),
                    message: "An invalid parent is not an absent summary.");
                Exception clearFailure = await CaptureAsync(() => store.ClearSummaryAsync(roleId: "Role"));
                Assert.That(actual: clearFailure, expression: Is.InstanceOf<IOException>());
            }
            finally
            {
                try
                {
                    File.Delete(path: file);
                }
                catch
                {
                    /* best effort */
                }
            }
        }

        [Test]
        public async Task LockedFile_FailedPrecommitWrite_PreservesOldSummary()
        {
            // WHY Windows only: the premise is a lock that blocks the commit. FileShare.None is a mandatory lock
            // on Windows, where File.Replace fails against it; on Unix it is advisory and the commit is a
            // rename(2), which ignores it, so the new summary lands and there is no failure to preserve from.
            if (!RuntimeInformation.IsOSPlatform(osPlatform: OSPlatform.Windows))
                Assert.Ignore(message: "An exclusive FileShare.None lock blocks a commit only on Windows.");

            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null);
                await store.SaveSummaryAsync(roleId: "Role", summary: "old");

                string path = Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: "Role") + ".json");
                using (FileStream exclusive = new(path: path, mode: FileMode.Open, access: FileAccess.ReadWrite,
                           share: FileShare.None))
                {
                    Exception asyncFailure =
                        await CaptureAsync(() => store.SaveSummaryAsync(roleId: "Role", summary: "new"));

                    Exception syncFailure = null;
                    try
                    {
                        store.SaveSummary(roleId: "Role", summary: "new");
                    }
                    catch (Exception ex)
                    {
                        syncFailure = ex;
                    }

                    Assert.IsNotNull(anObject: asyncFailure, message: "Locked write must surface failure.");
                    Assert.IsNotNull(anObject: syncFailure, message: "Locked sync write must surface failure.");
                }

                Assert.AreEqual(expected: "old", actual: await store.LoadSummaryAsync(roleId: "Role"));
                Assert.AreEqual(expected: "old", actual: store.LoadSummary(roleId: "Role"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task DurabilityFalse_ThrowsHonestIOExceptionAfterVfsCommit()
        {
            string root = NewTempRoot();
            try
            {
                bool confirmed = false;
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, afterWrite: null,
                    _ => Task.FromResult(result: confirmed));
                Exception failure = await CaptureAsync(() => store.SaveSummaryAsync(roleId: "Role", summary: "v"));
                Assert.That(actual: failure, expression: Is.InstanceOf<IOException>());

                string path = Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: "Role") + ".json");
                Assert.IsTrue(condition: File.Exists(path: path),
                    message: "VFS write happened; only durability is unconfirmed.");
                FileConversationSummaryStore reopened = new(rootDirectory: root, log: null);
                Assert.That(actual: await CaptureAsync(() => reopened.LoadSummaryAsync(roleId: "Role")),
                    expression: Is.InstanceOf<IOException>(),
                    message: "A new reader cannot treat the VFS fold marker as durable after a failed flush.");
                confirmed = true;
                Assert.AreEqual(expected: "v", actual: await reopened.LoadSummaryAsync(roleId: "Role"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public void SyncRead_LegacyMigration_ConfirmsThroughTheSyncPortBeforeReturning()
        {
            string root = NewTempRoot();
            try
            {
                const string role = "teacher";
                const string original = "{\"Summary\":\"legacy fact\"}";
                string legacy = Path.Combine(path1: root, path2: role + ".json");
                string canonical =
                    Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: role) + ".json");
                File.WriteAllText(path: legacy, contents: original);
                int confirmations = 0;
                FileConversationSummaryStore store = new(rootDirectory: root, afterWrite: () =>
                {
                    confirmations++;
                    return true;
                });

                Assert.AreEqual(expected: "legacy fact", actual: store.LoadSummary(roleId: role));

                Assert.AreEqual(expected: 1, actual: confirmations,
                    message: "Read-triggered migration must settle through the configured sync port.");
                Assert.IsFalse(condition: File.Exists(path: legacy));
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: legacy + ".legacy"));
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: canonical));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public void SyncRead_AsyncOnlyConfirmation_RefusesMigrationBeforeAnyEffect()
        {
            string root = NewTempRoot();
            try
            {
                const string role = "teacher";
                string legacy = Path.Combine(path1: root, path2: role + ".json");
                string canonical =
                    Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: role) + ".json");
                File.WriteAllText(path: legacy, contents: "{\"Summary\":\"legacy fact\"}");
                int confirmations = 0;
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, afterWrite: null, _ =>
                {
                    confirmations++;
                    return Task.FromResult(result: true);
                });

                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: role));
                Assert.AreEqual(expected: 0, actual: confirmations,
                    message: "A sync read must not wait for the async-only hook.");
                Assert.IsTrue(condition: File.Exists(path: legacy));
                Assert.IsFalse(condition: File.Exists(path: canonical));
                Assert.IsFalse(condition: File.Exists(path: legacy + ".legacy"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task LegacySyncHookFalse_ThrowsOnBothPaths()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, () => false);

                Exception syncFailure = null;
                try
                {
                    store.SaveSummary(roleId: "Role", summary: "v");
                }
                catch (Exception ex)
                {
                    syncFailure = ex;
                }

                Assert.That(actual: syncFailure, expression: Is.InstanceOf<IOException>());

                Exception asyncFailure = await CaptureAsync(() => store.SaveSummaryAsync(roleId: "Role", summary: "v"));
                Assert.That(actual: asyncFailure, expression: Is.InstanceOf<IOException>());
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task FailedClear_NewReaderMustConfirmDeletionBeforeReturningEmpty()
        {
            string root = NewTempRoot();
            try
            {
                bool confirmed = true;
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, afterWrite: null,
                    _ => Task.FromResult(result: confirmed));
                await store.SaveSummaryAsync(roleId: "Role", summary: "old");
                confirmed = false;
                Assert.That(actual: await CaptureAsync(() => store.ClearSummaryAsync(roleId: "Role")),
                    expression: Is.InstanceOf<IOException>());
                Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: root,
                    path2: AgentMemoryFileKey.FileStem(roleId: "Role") + ".json")));
                FileConversationSummaryStore reopened = new(rootDirectory: root);
                Assert.That(actual: await CaptureAsync(() => reopened.LoadSummaryAsync(roleId: "Role")),
                    expression: Is.InstanceOf<IOException>());
                confirmed = true;
                Assert.AreEqual(expected: "", actual: await reopened.LoadSummaryAsync(roleId: "Role"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task OlderSuccessfulFlush_CannotAcknowledgeANewerFailedWrite()
        {
            string root = NewTempRoot();
            TaskCompletionSource<bool> firstEntered = new();
            TaskCompletionSource<bool> secondEntered = new();
            TaskCompletionSource<bool> firstGate = new();
            TaskCompletionSource<bool> secondGate = new();
            bool recovered = false;
            Task first = null;
            Task second = null;
            try
            {
                FileConversationSummaryStore firstStore = new(rootDirectory: root, log: null, afterWrite: null, _ =>
                {
                    firstEntered.TrySetResult(result: true);
                    return firstGate.Task;
                });
                FileConversationSummaryStore secondStore = new(rootDirectory: Path.Combine(path1: root, path2: "."),
                    log: null, afterWrite: null, _ =>
                    {
                        secondEntered.TrySetResult(result: true);
                        return recovered ? Task.FromResult(result: true) : secondGate.Task;
                    });
                first = firstStore.SaveSummaryAsync(roleId: "Role", summary: "older");
                Assert.AreSame(expected: firstEntered.Task,
                    actual: await Task.WhenAny(firstEntered.Task, Task.Delay(millisecondsDelay: 3000)));
                second = secondStore.SaveSummaryAsync(roleId: "Role", summary: "newer");
                Assert.AreSame(expected: secondEntered.Task,
                    actual: await Task.WhenAny(secondEntered.Task, Task.Delay(millisecondsDelay: 3000)));
                firstGate.SetResult(result: true);
                await first;
                FileConversationSummaryStore reopened = new(rootDirectory: root);
                Task<string> read = reopened.LoadSummaryAsync(roleId: "Role");
                Assert.IsFalse(condition: read.IsCompleted,
                    message: "The newer generation still needs its own host confirmation.");
                secondGate.SetResult(result: false);
                Assert.That(actual: await CaptureAsync(() => second), expression: Is.InstanceOf<IOException>());
                Assert.That(actual: await CaptureAsync(() => read), expression: Is.InstanceOf<IOException>());
                recovered = true;
                Assert.AreEqual(expected: "newer", actual: await reopened.LoadSummaryAsync(roleId: "Role"));
            }
            finally
            {
                firstGate.TrySetResult(result: true);
                secondGate.TrySetResult(result: true);
                if (first != null) await CaptureAsync(() => first);
                if (second != null) await CaptureAsync(() => second);
                DeleteRoot(root: root);
            }
        }

        // WHY this replaced its own opposite: an earlier test asserted that a SUCCESSFUL synchronous
        // hook must leave the durability mark parked whenever an async hook exists too, and it enshrined
        // the resulting throw as correct. That rested on the two hooks being different mechanisms - the
        // async one carrying a manual FS.syncfs handshake. That channel is gone; both hooks now return
        // the same immediate engine answer, and CoreAILifetimeScope registers exactly that pair
        // (CoreAiWebGlPersistence.Sync + SyncAsync). Nothing could clear the mark any more, so the first
        // synchronous save poisoned the file and the next synchronous read threw - on chat-history reset
        // and in the session inspector.
        [Test]
        public async Task SyncSave_WithBothHooksConfigured_LeavesTheSyncApiUsable()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, () => true,
                    _ => Task.FromResult(result: true));

                store.SaveSummary(roleId: "Role", summary: "queued");
                Assert.AreEqual(expected: "queued", actual: store.LoadSummary(roleId: "Role"),
                    message: "A confirmed synchronous save must not leave the file unreadable through the sync API.");
                Assert.AreEqual(expected: "queued", actual: await store.LoadSummaryAsync(roleId: "Role"));

                store.ClearSummary(roleId: "Role");
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "Role"),
                    message: "A confirmed synchronous clear must not leave the file unreadable through the sync API.");
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task SyncSave_WithBothHooksConfigured_AndRefusedSyncAnswer_StillBlocksTheSyncApi()
        {
            string root = NewTempRoot();
            try
            {
                bool durable = false;
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, () => durable,
                    _ => Task.FromResult(result: true));

                Assert.Throws<IOException>(() => store.SaveSummary(roleId: "Role", summary: "queued"),
                    message: "A page with no durable storage must fail the write visibly.");
                Assert.Throws<InvalidOperationException>(() => store.LoadSummary(roleId: "Role"),
                    message: "An unconfirmed write must not be readable as a durable fold marker.");

                durable = true;
                Assert.AreEqual(expected: "queued", actual: await store.LoadSummaryAsync(roleId: "Role"),
                    message: "Once durability is confirmed the committed write is readable again.");
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task DurabilityCallback_ReentrantSameFileReadFailsWithoutRecursion()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore reader = new(rootDirectory: root);
                FileConversationSummaryStore writer = new(rootDirectory: root, log: null, afterWrite: null, async _ =>
                {
                    await reader.LoadSummaryAsync(roleId: "Role");
                    return true;
                });
                Exception failure = await CaptureAsync(() => writer.SaveSummaryAsync(roleId: "Role", summary: "v"));
                Assert.That(actual: failure, expression: Is.InstanceOf<IOException>());
                Assert.That(actual: failure.InnerException, expression: Is.InstanceOf<InvalidOperationException>());
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task DurabilityThrow_SurfacesAndSuccessfulRetryWorks()
        {
            string root = NewTempRoot();
            try
            {
                InvalidOperationException boom = new(message: "boom");
                FileConversationSummaryStore failing = new(rootDirectory: root, log: null, afterWrite: null,
                    _ => Task.FromException<bool>(exception: boom));
                Exception failure = await CaptureAsync(() => failing.SaveSummaryAsync(roleId: "Role", summary: "v"));
                Assert.That(actual: failure, expression: Is.InstanceOf<IOException>());
                Assert.AreSame(expected: boom, actual: failure.InnerException);

                FileConversationSummaryStore retry = new(rootDirectory: root, log: null, afterWrite: null,
                    _ => Task.FromResult(result: true));
                await retry.SaveSummaryAsync(roleId: "Role", summary: "v");
                Assert.AreEqual(expected: "v", actual: await retry.LoadSummaryAsync(roleId: "Role"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task CancelledBeforeCommit_PreventsMutation()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null);
                using (CancellationTokenSource cts = new())
                {
                    cts.Cancel();
                    Exception failure = await CaptureAsync(() =>
                        store.SaveSummaryAsync(roleId: "Role", summary: "v", cancellationToken: cts.Token));
                    Assert.That(actual: failure, expression: Is.InstanceOf<OperationCanceledException>());
                }

                Assert.AreEqual(expected: 0, actual: Directory.GetFiles(path: root).Length,
                    message: "Cancelled save must not mutate storage.");
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task SaveAsync_HostCallbackRunsOnCallerContext()
        {
            string root = NewTempRoot();
            RecordingSynchronizationContext entry = new();
            SynchronizationContext previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: entry);
            try
            {
                SynchronizationContext observed = null;
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, afterWrite: null, async ct =>
                {
                    observed = SynchronizationContext.Current;
                    await Task.Yield();
                    return true;
                });

                await store.SaveSummaryAsync(roleId: "Role", summary: "v");
                Assert.AreSame(expected: entry, actual: observed);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: previous);
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task SyncSave_FailFastWhileAsyncBusy()
        {
            string root = NewTempRoot();
            try
            {
                string big = new(c: 'x', count: 3 * 1024 * 1024);
                FileConversationSummaryStore store = new(rootDirectory: root, log: null);
                Task bigSave = store.SaveSummaryAsync(roleId: "Role", summary: big);

                int failFastCount = 0;
                for (int attempt = 0; attempt < 32 && !bigSave.IsCompleted; attempt++)
                {
                    try
                    {
                        store.SaveSummary(roleId: "Role", summary: "tiny");
                    }
                    catch (InvalidOperationException)
                    {
                        failFastCount++;
                    }

                    await Task.Yield();
                }

                await bigSave;
                Assert.Greater(arg1: failFastCount, arg2: 0,
                    message: "Sync path must fail fast instead of blocking on async I/O.");

                string path = Path.Combine(path1: root, path2: AgentMemoryFileKey.FileStem(roleId: "Role") + ".json");
                Assert.DoesNotThrow(() => JsonConvert.DeserializeObject<object>(value: File.ReadAllText(path: path)));
                Assert.AreEqual(expected: 0, actual: Directory.GetFiles(path: root, searchPattern: "*.tmp").Length,
                    message: "No leftover tmp files");
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task DisposeDuringPending_AcceptedFinishes_NewRejected()
        {
            string root = NewTempRoot();
            try
            {
                TaskCompletionSource<bool> durabilityGate =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<bool> callbackEntered =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                FileConversationSummaryStore store = new(rootDirectory: root, log: null, afterWrite: null, async _ =>
                {
                    callbackEntered.TrySetResult(result: true);
                    return await durabilityGate.Task.ConfigureAwait(continueOnCapturedContext: false);
                });

                Task pending = store.SaveSummaryAsync(roleId: "Role", summary: "v");
                Assert.AreSame(expected: callbackEntered.Task,
                    actual: await Task.WhenAny(callbackEntered.Task,
                        Task.Delay(delay: TimeSpan.FromSeconds(value: 10))),
                    message: "Durability callback not reached.");

                store.Dispose();

                Exception rejected = await CaptureAsync(() => store.SaveSummaryAsync(roleId: "Role", summary: "v2"));
                Assert.That(actual: rejected, expression: Is.InstanceOf<ObjectDisposedException>());

                Exception syncRejected = null;
                try
                {
                    store.SaveSummary(roleId: "Role", summary: "v2");
                }
                catch (Exception ex)
                {
                    syncRejected = ex;
                }

                Assert.That(actual: syncRejected, expression: Is.InstanceOf<ObjectDisposedException>());

                durabilityGate.SetResult(result: true);
                await pending;

                Assert.AreEqual(expected: "v",
                    actual: await new FileConversationSummaryStore(rootDirectory: root, log: null).LoadSummaryAsync(
                        roleId: "Role"));
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }

        [Test]
        public async Task StrictRead_CorruptThrowsAndPreservesFile_MissingStaysEmpty()
        {
            string root = NewTempRoot();
            try
            {
                FileConversationSummaryStore store = new(rootDirectory: root, log: null);
                Assert.AreEqual(expected: "", actual: await store.LoadSummaryAsync(roleId: "Missing"));
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "Missing"));

                string path = Path.Combine(path1: root, path2: "Corrupt.json");
                File.WriteAllText(path: path, contents: "{not valid json");

                Exception failure = await CaptureAsync(() => store.LoadSummaryAsync(roleId: "Corrupt"));
                Assert.IsNotNull(anObject: failure, message: "Strict async read must propagate corrupt storage.");

                Assert.AreEqual(expected: "{not valid json", actual: File.ReadAllText(path: path),
                    message: "Corrupt data must not be overwritten.");
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "Corrupt"),
                    message: "Sync read keeps legacy empty fallback.");
            }
            finally
            {
                DeleteRoot(root: root);
            }
        }
    }
}
