using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The on-disk layout: <see cref="FileAgentMemoryStore"/> keeps the memory document in <c>&lt;key-v2-stem&gt;.json</c>
    /// and the conversation in <c>&lt;key-v2-stem&gt;.history.jsonl</c>. The tests are written from the defect's side: what the
    /// learner loses when the store lies about success, swaps an unread document for an empty one, silently cuts the
    /// history or rewrites everything per message. Each test runs in its own temp directory, writing nothing to the machine.
    /// </summary>
    public sealed class FileAgentMemoryStoreEditModeTests
    {
        private string _roleId;
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _roleId = "EditMode_FileStore_" + Guid.NewGuid().ToString(format: "N");
            _root = Path.Combine(path1: Path.GetTempPath(), path2: "CoreAITestAgentMem_" + Path.GetRandomFileName());
            Directory.CreateDirectory(path: _root);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
            }
            catch
            {
                /* best effort */
            }
        }

        private string MemoryPath =>
            Path.Combine(path1: _root, path2: AgentMemoryFileKey.FileStem(roleId: _roleId) + ".json");

        private string HistoryPath => Path.Combine(path1: _root,
            path2: AgentMemoryFileKey.FileStem(roleId: _roleId) + ".history.jsonl");

        private string LegacyMemoryPath => Path.Combine(path1: _root,
            path2: AgentMemoryFileKey.LegacyFileStem(roleId: _roleId) + ".json");

        [Test]
        public void HistoryByteCeiling_CompactsEscapedRowsBelowTheFileLimit()
        {
            string body = new(c: '\u0001', count: FileAgentMemoryStore.MaxRetainedHistoryBytes / 9);
            using (FileAgentMemoryStore store = NewStore())
            {
                store.AppendChatMessage(roleId: _roleId, role: "user", content: body + "first");
                store.AppendChatMessage(roleId: _roleId, role: "assistant", content: body + "second");
            }

            Assert.LessOrEqual(arg1: new FileInfo(fileName: HistoryPath).Length,
                arg2: (long)FileAgentMemoryStore.MaxRetainedHistoryBytes);
            using FileAgentMemoryStore reopened = NewStore();
            IReadOnlyList<ChatMessage> messages = reopened.GetChatHistory(roleId: _roleId);
            Assert.That(actual: messages, expression: Has.Length.EqualTo(expected: 1));
            StringAssert.EndsWith(expected: "second", actual: messages[index: 0].Content);
        }

        [Test]
        public async Task HistoryByteCeiling_RefusesAnOversizedAppendWithoutReplacingSavedHistory()
        {
            using FileAgentMemoryStore store = NewStore();
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "keep this turn");
            string previous = File.ReadAllText(path: HistoryPath);
            string oversized = new(c: '\u0001', count: FileAgentMemoryStore.MaxRetainedHistoryBytes / 6);

            // WHY: Assert.ThrowsAsync blocks the Unity thread while the awaited store operation needs
            // that same thread to resume; the bounded async helper keeps the runner pumping.
            await CaptureExceptionAsync<IOException>(action: () => store.AppendChatMessageAsync(roleId: _roleId,
                role: "assistant", content: oversized));
            Assert.AreEqual(expected: previous, actual: File.ReadAllText(path: HistoryPath));
            Assert.That(actual: store.GetChatHistory(roleId: _roleId), expression: Has.Length.EqualTo(expected: 1));
            await store.AppendChatMessageAsync(roleId: _roleId, role: "assistant", content: "try a shorter reply");
            Assert.That(actual: store.GetChatHistory(roleId: _roleId), expression: Has.Length.EqualTo(expected: 2));
        }

        private FileAgentMemoryStore NewStore(ILog log = null, int chatCap = 500, int transcriptCap = 2000)
        {
            return new FileAgentMemoryStore(log: log, rootDirectory: _root, maxChatHistoryMessages: chatCap,
                maxTranscriptEntries: transcriptCap);
        }

        [TestCase(arg: "load")]
        [TestCase(arg: "save")]
        [TestCase(arg: "mutate")]
        [TestCase(arg: "clear")]
        [TestCase(arg: "clear history")]
        [TestCase(arg: "append chat")]
        [TestCase(arg: "append transcript")]
        public async Task AsyncStoreOperation_ReleasesLocksWithoutPumpingCallerContext(string operationKind)
        {
            FileAgentMemoryStore store = NewStore();
            store.Save(roleId: _roleId, state: new AgentMemoryState { Memory = "seed" });
            HeldSynchronizationContext context = new();
            TaskCompletionSource<bool> blockerEntered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseBlocker = new(initialState: false);
            Task blocker = Task.Run(() => store.MutateAsync(roleId: _roleId, state =>
            {
                blockerEntered.TrySetResult(result: true);
                if (!releaseBlocker.Wait(timeout: TimeSpan.FromSeconds(value: 10)))
                    throw new TimeoutException(message: "test did not release initial mutation");
                return true;
            }));
            Task operation = null;
            Task synchronousAccess = null;
            bool completedWithoutPump = false;
            try
            {
                Assert.AreSame(expected: blockerEntered.Task,
                    actual: await Task.WhenAny(blockerEntered.Task, Task.Delay(millisecondsDelay: 5000)));
                SynchronizationContext original = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(syncContext: context);
                    operation = operationKind switch
                    {
                        "load" => store.TryLoadAsync(roleId: _roleId),
                        "save" => store.SaveAsync(roleId: _roleId, state: new AgentMemoryState { Memory = "saved" }),
                        "mutate" => store.MutateAsync(roleId: _roleId, state => true),
                        "clear" => store.ClearAsync(roleId: _roleId),
                        "clear history" => store.ClearChatHistoryAsync(roleId: _roleId),
                        "append chat" => store.AppendChatMessageAsync(roleId: _roleId, role: "user",
                            content: "new turn"),
                        "append transcript" => store.AppendTranscriptEntryAsync(roleId: _roleId,
                            entry: new ConversationEntry { Content = "trace" }),
                        _ => throw new ArgumentOutOfRangeException(paramName: nameof(operationKind))
                    };
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(syncContext: original);
                }

                releaseBlocker.Set();
                await blocker;
                // Either IO finished without this context, or its continuation is parked in our
                // deliberately unpumped queue. The initial lock holder forces an actual async wait.
                Task ready = Task.WhenAny(operation, context.FirstPost.Task);
                Assert.AreSame(expected: ready, actual: await Task.WhenAny(ready, Task.Delay(millisecondsDelay: 5000)));
                synchronousAccess = Task.Run(() =>
                {
                    store.TryLoad(roleId: _roleId, state: out _);
                    store.TryLoadDetailed(roleId: _roleId, state: out _);
                    store.GetChatHistory(roleId: _roleId);
                    store.GetTranscriptEntries(roleId: _roleId, maxEntries: 0);
                    store.Save(roleId: _roleId, state: new AgentMemoryState());
                    store.AppendChatMessage(roleId: _roleId, role: "user", content: "sync");
                    store.AppendTranscriptEntry(roleId: _roleId,
                        entry: new ConversationEntry { Content = "sync trace" });
                    store.ClearChatHistory(roleId: _roleId);
                    store.Clear(roleId: _roleId);
                });
                completedWithoutPump = ReferenceEquals(objA: synchronousAccess,
                    objB: await Task.WhenAny(synchronousAccess, Task.Delay(millisecondsDelay: 5000)));
            }
            finally
            {
                // Even a broken implementation is released before the assertion, so the test never
                // leaves a worker or the Unity test runner permanently blocked on a semaphore.
                releaseBlocker.Set();
                context.ReleaseCallbacks();
                await blocker;
                if (operation != null) await operation;
                if (synchronousAccess != null) await synchronousAccess;
            }

            Assert.IsTrue(condition: completedWithoutPump,
                message:
                "Synchronous memory APIs must not wait for the async caller's SynchronizationContext to release storage locks.");
        }

        [Test]
        public void RequestHistory_RetainsUncoveredRowsAcrossReopen_AndMigratesLegacyOrder()
        {
            File.WriteAllText(path: HistoryPath, contents:
                "{\"k\":0,\"r\":\"user\",\"c\":\"legacy\",\"t\":100,\"m\":true}\n");
            long legacySequence;
            using (FileAgentMemoryStore store = NewStore(chatCap: 1, transcriptCap: 1))
            {
                legacySequence = store.GetChatHistory(roleId: _roleId).Single().Sequence;
                store.AppendChatMessage(roleId: _roleId, role: "user", content: "uncovered",
                    persistToDisk: true, coveredThrough: long.MinValue);
            }

            using (FileAgentMemoryStore reopened = NewStore(chatCap: 1, transcriptCap: 1))
            {
                ChatMessage[] before = reopened.GetChatHistory(roleId: _roleId);
                CollectionAssert.AreEqual(expected: new[] { "legacy", "uncovered" },
                    actual: before.Select(message => message.Content).ToArray());
                Assert.AreNotEqual(expected: 0, actual: legacySequence);
                Assert.AreEqual(expected: legacySequence, actual: before[0].Sequence);
                Assert.Less(arg1: legacySequence, arg2: before[1].Sequence);

                reopened.AppendChatMessage(roleId: _roleId, role: "user", content: "new",
                    persistToDisk: true, coveredThrough: legacySequence);
            }

            using FileAgentMemoryStore final = NewStore(chatCap: 1, transcriptCap: 1);
            CollectionAssert.AreEqual(expected: new[] { "uncovered", "new" },
                actual: final.GetChatHistory(roleId: _roleId).Select(message => message.Content).ToArray());
        }

        [Test]
        public async Task AsyncHistoryTrim_MarshalsCallbackToCallerAfterReleasingStorageLocks()
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 1, transcriptCap: 1);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "before");
            HeldSynchronizationContext context = new();
            bool onCallerContext = false;
            store.HistoryTrimmed += _ =>
            {
                onCallerContext = ReferenceEquals(objA: context, objB: SynchronizationContext.Current);
                store.GetChatHistory(roleId: _roleId); // A host callback can safely re-enter synchronous APIs.
            };
            TaskCompletionSource<bool> entered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim release = new(initialState: false);
            Task blocker = Task.Run(() => store.MutateAsync(roleId: _roleId, state =>
            {
                entered.TrySetResult(result: true);
                if (!release.Wait(timeout: TimeSpan.FromSeconds(value: 10)))
                    throw new TimeoutException(message: "test did not release initial mutation");
                return true;
            }));
            Assert.AreSame(expected: entered.Task,
                actual: await Task.WhenAny(entered.Task, Task.Delay(millisecondsDelay: 5000)));
            Task append;
            SynchronizationContext original = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: context);
                append = store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "after");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: original);
                release.Set();
            }

            await blocker;
            Task read = null;
            bool locksReleased = false;
            try
            {
                Assert.AreSame(expected: context.FirstPost.Task,
                    actual: await Task.WhenAny(context.FirstPost.Task, Task.Delay(millisecondsDelay: 5000)));
                read = Task.Run(() => store.GetChatHistory(roleId: _roleId));
                locksReleased = ReferenceEquals(objA: read,
                    objB: await Task.WhenAny(read, Task.Delay(millisecondsDelay: 5000)));
            }
            finally
            {
                context.ReleaseCallbacks();
                await append;
                if (read != null) await read;
            }

            Assert.IsTrue(condition: locksReleased,
                message: "The callback context may be paused, but storage must already be unlocked.");
            Assert.IsTrue(condition: onCallerContext,
                message: "Host callbacks must retain the async caller's context.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void SyncHistoryTrim_DisposeRetainsAdmittedOperationUntilCallbackReturns(bool transcript)
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 1, transcriptCap: 1);
            Action<string> append = transcript
                ? content => store.AppendTranscriptEntry(roleId: _roleId,
                    entry: new ConversationEntry
                        { Kind = ConversationEntryKind.ToolResult, Key = "tool", Content = content })
                : content => store.AppendChatMessage(roleId: _roleId, role: "user", content: content);
            append(obj: "before");
            int notifications = 0;
            int residentDuringDispose = -1;
            bool callReturned = false;
            bool callbackBeforeReturn = false;
            bool newCallRejected = false;
            bool gatesFree = false;
            Exception callbackFailure = null;
            Task<string> reentrantRead = null;
            store.HistoryTrimmed += _ =>
            {
                try
                {
                    notifications++;
                    callbackBeforeReturn = !callReturned;
                    reentrantRead = Task.Run(() => transcript
                        ? store.GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Single().Content
                        : store.GetChatHistory(roleId: _roleId).Single().Content);
                    gatesFree = reentrantRead.Wait(timeout: TimeSpan.FromSeconds(value: 5));
                    store.Dispose();
                    store.Dispose();
                    residentDuringDispose = store.ResidentHistoryCount;
                    try
                    {
                        store.GetChatHistory(roleId: _roleId);
                    }
                    catch (ObjectDisposedException)
                    {
                        newCallRejected = true;
                    }
                }
                catch (Exception ex)
                {
                    callbackFailure = ex;
                }
            };
            try
            {
                append(obj: "after");
                callReturned = true;
            }
            finally
            {
                store.Dispose();
                if (reentrantRead != null && !reentrantRead.IsCompleted)
                    reentrantRead.Wait(timeout: TimeSpan.FromSeconds(value: 5));
            }

            Assert.IsNull(anObject: callbackFailure);
            Assert.AreEqual(expected: 1, actual: notifications);
            Assert.IsTrue(condition: callbackBeforeReturn);
            Assert.IsTrue(condition: gatesFree,
                message: "Both instance and shared path gates must be free during a trim callback.");
            Assert.IsTrue(condition: reentrantRead.IsCompletedSuccessfully);
            Assert.AreEqual(expected: "after", actual: reentrantRead.GetAwaiter().GetResult());
            Assert.AreEqual(expected: 1, actual: residentDuringDispose,
                message:
                "Dispose must retain the admitted synchronous append's resident ownership until its callback returns.");
            Assert.IsTrue(condition: newCallRejected);
            Assert.AreEqual(expected: 0, actual: store.ResidentHistoryCount);
        }

        [Test]
        public async Task AsyncHistoryTrim_DisposeRetainsAdmittedCallbackAndResidentLease()
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 1, transcriptCap: 1);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "before");
            HeldSynchronizationContext context = new();
            int notifications = 0;
            bool onCallerContext = false;
            store.HistoryTrimmed += trimmed =>
            {
                notifications++;
                onCallerContext = ReferenceEquals(objA: context, objB: SynchronizationContext.Current);
                Assert.AreEqual(expected: 1, actual: trimmed.DroppedChatMessages);
                Assert.AreEqual(expected: 1, actual: trimmed.RetainedChatMessages);
            };
            TaskCompletionSource<bool> entered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim release = new(initialState: false);
            Task blocker = Task.Run(() => store.MutateAsync(roleId: _roleId, state =>
            {
                entered.TrySetResult(result: true);
                if (!release.Wait(timeout: TimeSpan.FromSeconds(value: 10)))
                    throw new TimeoutException(message: "The fixture did not release the initial mutation.");
                return true;
            }));
            Task append = null;
            Task peerRead = null;
            try
            {
                Assert.AreSame(expected: entered.Task,
                    actual: await Task.WhenAny(entered.Task, Task.Delay(millisecondsDelay: 5000)));
                SynchronizationContext original = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(syncContext: context);
                    append = store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "after");
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(syncContext: original);
                    release.Set();
                }

                await blocker;
                Assert.AreSame(expected: context.FirstPost.Task,
                    actual: await Task.WhenAny(context.FirstPost.Task, Task.Delay(millisecondsDelay: 5000)));
                Assert.IsFalse(condition: append.IsCompleted);
                Assert.AreEqual(expected: 1, actual: store.ResidentHistoryCount);
                store.Dispose();
                Assert.AreEqual(expected: 1, actual: store.ResidentHistoryCount,
                    message:
                    "An admitted append still owns its resident partition while its caller-context notification is pending.");
                Assert.Throws<ObjectDisposedException>(() => store.GetChatHistory(roleId: _roleId));
                peerRead = Task.Run(() =>
                {
                    using FileAgentMemoryStore peer = NewStore(log: null, chatCap: 1, transcriptCap: 1);
                    Assert.AreEqual(expected: "after", actual: peer.GetChatHistory(roleId: _roleId).Single().Content);
                });
                Assert.AreSame(expected: peerRead,
                    actual: await Task.WhenAny(peerRead, Task.Delay(millisecondsDelay: 5000)),
                    message: "Retaining operation ownership must not keep the shared storage gate locked.");
                await peerRead;
                Assert.IsFalse(condition: append.IsCompleted);
            }
            finally
            {
                release.Set();
                context.ReleaseCallbacks();
                await blocker;
                if (append != null) await append;
                if (peerRead != null) await peerRead;
                store.Dispose();
            }

            Assert.IsTrue(condition: onCallerContext);
            Assert.AreEqual(expected: 1, actual: notifications);
            Assert.AreEqual(expected: 0, actual: store.ResidentHistoryCount,
                message: "Resources are released when the admitted append settles.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task AsyncHistoryTrim_RefusedArmingNotifiesAndAllowsReentryBeforeIOException(bool throwingHandler)
        {
            bool armed = false;
            int confirmations = 0;
            List<string> order = new();
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxChatHistoryMessages: 1,
                maxTranscriptEntries: 1, maxResidentHistories: 128, token =>
                {
                    Assert.IsFalse(condition: token.CanBeCanceled,
                        message: "A completed write must confirm independently of caller cancellation.");
                    confirmations++;
                    order.Add(item: "confirmation");
                    return Task.FromResult(result: armed);
                });
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "before");
            int notifications = 0;
            SynchronizationContext callerContext = SynchronizationContext.Current;
            bool onCallerContext = false;
            int dropped = -1;
            int retained = -1;
            string reenteredHistory = null;
            Exception reentryFailure = null;
            store.HistoryTrimmed += trimmed =>
            {
                order.Add(item: "trim");
                notifications++;
                onCallerContext = ReferenceEquals(objA: callerContext, objB: SynchronizationContext.Current);
                dropped = trimmed.DroppedChatMessages;
                retained = trimmed.RetainedChatMessages;
                try
                {
                    reenteredHistory = store.GetChatHistory(roleId: _roleId).Single().Content;
                }
                catch (Exception ex)
                {
                    reentryFailure = ex;
                }

                if (throwingHandler)
                    throw new InvalidOperationException(message: "Controlled callback failure after notification.");
            };

            IOException refused = await CaptureExceptionAsync<IOException>(() =>
                store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "after"));

            StringAssert.Contains(expected: "no durable storage armed", actual: refused.Message);
            CollectionAssert.AreEqual(expected: new[] { "trim", "confirmation" }, actual: order);
            Assert.AreEqual(expected: 1, actual: notifications);
            Assert.IsTrue(condition: onCallerContext);
            Assert.AreEqual(expected: 1, actual: dropped);
            Assert.AreEqual(expected: 1, actual: retained);
            Assert.IsNull(anObject: reentryFailure);
            Assert.AreEqual(expected: "after", actual: reenteredHistory,
                message: "A real trim callback must reenter the store after both storage gates are released.");
            Assert.AreEqual(expected: 1, actual: confirmations);
            Assert.AreEqual(expected: 1,
                actual: File.ReadLines(path: HistoryPath)
                    .Count(line => JObject.Parse(json: line).Value<string>(key: "c") == "after"));
            armed = true;
            await store.SaveAsync(roleId: _roleId, state: new AgentMemoryState { Memory = "confirmed later" });
            Assert.AreEqual(expected: 2, actual: confirmations);
            Assert.AreEqual(expected: 1, actual: notifications,
                message: "Confirming a later write must not replay the completed trim.");
            using FileAgentMemoryStore peer = NewStore(log: null, chatCap: 1, transcriptCap: 1);
            Assert.AreEqual(expected: "after", actual: peer.GetChatHistory(roleId: _roleId).Single().Content);
            Assert.AreEqual(expected: 1,
                actual: File.ReadLines(path: HistoryPath)
                    .Count(line => JObject.Parse(json: line).Value<string>(key: "c") == "after"));
        }

        [Test]
        public async Task AsyncHistoryTrim_HandlerFailureStillSettlesTheCompletedWrite()
        {
            int confirmations = 0;
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxChatHistoryMessages: 1,
                maxTranscriptEntries: 1, maxResidentHistories: 128, token =>
                {
                    confirmations++;
                    return Task.FromResult(result: true);
                });
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "before");
            InvalidOperationException handlerFailure = new(message: "Controlled trim callback failure.");
            store.HistoryTrimmed += _ => throw handlerFailure;

            InvalidOperationException observed = await CaptureExceptionAsync<InvalidOperationException>(() =>
                store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "after"));

            Assert.AreSame(expected: handlerFailure, actual: observed);
            Assert.AreEqual(expected: 1, actual: confirmations,
                message: "A failed host callback must not skip confirmation of an actual write.");
            Assert.AreEqual(expected: "after", actual: store.GetChatHistory(roleId: _roleId).Single().Content);
            using FileAgentMemoryStore peer = NewStore(log: null, chatCap: 1, transcriptCap: 1);
            Assert.AreEqual(expected: "after", actual: peer.GetChatHistory(roleId: _roleId).Single().Content);
        }

        /// <summary>
        /// PR-MEM-001 on the agent-memory store: a read that migrates a legacy document copies and renames
        /// files, so it must run the host's configured confirmation like a write, and a refused
        /// confirmation must surface instead of a successful load.
        /// </summary>
        [Test]
        public async Task AsyncLoad_LegacyMigrationRunsTheConfiguredConfirmation()
        {
            File.WriteAllText(path: LegacyMemoryPath, contents: "{\"memory\":\"legacy fact\"}");
            int confirmations = 0;
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxChatHistoryMessages: 500,
                maxTranscriptEntries: 2000, maxResidentHistories: 128, token =>
                {
                    confirmations++;
                    return Task.FromResult(result: false);
                });

            IOException refused = await CaptureExceptionAsync<IOException>(() => store.TryLoadAsync(roleId: _roleId));

            Assert.AreEqual(expected: 1, actual: confirmations,
                message: "A read that migrated files must ask the host to confirm the mutation.");
            Assert.IsNotNull(anObject: refused,
                message: "A refused confirmation must surface as a failure, not as a successful load.");
            Assert.IsTrue(condition: File.Exists(path: MemoryPath),
                message: "The migration wrote the canonical document before confirmation.");
        }

        [Test]
        public async Task AsyncMigration_PrimaryStorageFailureSurvivesConfirmationFailure()
        {
            const string original = "{\"memory\":\"legacy fact\"}";
            File.WriteAllText(path: LegacyMemoryPath, contents: original);
            Directory.CreateDirectory(path: LegacyMemoryPath + ".legacy");
            IOException confirmationFailure = new(message: "Controlled confirmation failure.");
            int confirmations = 0;
            bool confirmationCanBeCancelled = true;
            using FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxChatHistoryMessages: 500,
                maxTranscriptEntries: 2000, maxResidentHistories: 128, token =>
                {
                    confirmations++;
                    confirmationCanBeCancelled = token.CanBeCanceled;
                    return Task.FromException<bool>(exception: confirmationFailure);
                });

            Exception observed = await CaptureExceptionAsync<Exception>(() =>
                store.SaveAsync(roleId: _roleId, state: new AgentMemoryState { Memory = "replacement" }));

            Assert.IsTrue(condition: observed is IOException || observed is UnauthorizedAccessException);
            Assert.AreNotSame(expected: confirmationFailure, actual: observed,
                message:
                "Confirmation must run for the successful copy while the original retirement I/O error remains primary.");
            Assert.AreEqual(expected: 1, actual: confirmations);
            Assert.IsFalse(condition: confirmationCanBeCancelled);
            Assert.AreEqual(expected: original, actual: File.ReadAllText(path: MemoryPath));
            Assert.AreEqual(expected: original, actual: File.ReadAllText(path: LegacyMemoryPath));
            Assert.IsTrue(condition: Directory.Exists(path: LegacyMemoryPath + ".legacy"));
            Directory.Delete(path: LegacyMemoryPath + ".legacy");
            using FileAgentMemoryStore peer = NewStore();
            AgentMemoryState recovered = await peer.TryLoadAsync(roleId: _roleId);
            Assert.AreEqual(expected: "legacy fact", actual: recovered.Memory);
            Assert.AreEqual(expected: original, actual: File.ReadAllText(path: LegacyMemoryPath + ".legacy"));
        }

        [Test]
        public async Task AsyncSave_PendingConfirmationRetainsOperationAfterReleasingBothGates()
        {
            TaskCompletionSource<bool> entered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> confirmation =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            FileAgentMemoryStore store = new(log: null, rootDirectory: _root, maxChatHistoryMessages: 500,
                maxTranscriptEntries: 2000, maxResidentHistories: 128, token =>
                {
                    Assert.IsFalse(condition: token.CanBeCanceled);
                    entered.TrySetResult(result: true);
                    return confirmation.Task;
                });
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "retained");
            Task save = store.SaveAsync(roleId: _roleId, state: new AgentMemoryState { Memory = "saved" });
            Task peerRead = null;
            try
            {
                Assert.AreSame(expected: entered.Task,
                    actual: await Task.WhenAny(entered.Task, Task.Delay(millisecondsDelay: 5000)));
                Assert.IsFalse(condition: save.IsCompleted);
                peerRead = Task.Run(() =>
                {
                    using FileAgentMemoryStore peer = NewStore();
                    Assert.IsTrue(condition: peer.TryLoad(roleId: _roleId, state: out AgentMemoryState state));
                    Assert.AreEqual(expected: "saved", actual: state.Memory);
                });
                Assert.AreSame(expected: peerRead,
                    actual: await Task.WhenAny(peerRead, Task.Delay(millisecondsDelay: 5000)));
                await peerRead;
                store.Dispose();
                Assert.AreEqual(expected: 1, actual: store.ResidentHistoryCount);
                Assert.IsFalse(condition: save.IsCompleted);
                Assert.Throws<ObjectDisposedException>(() => store.TryLoad(roleId: _roleId, state: out _));
            }
            finally
            {
                confirmation.TrySetResult(result: true);
                await save;
                if (peerRead != null) await peerRead;
                store.Dispose();
            }

            Assert.AreEqual(expected: 0, actual: store.ResidentHistoryCount);
        }

        private sealed class HeldSynchronizationContext : SynchronizationContext
        {
            private readonly object _gate = new();
            private readonly Queue<(SendOrPostCallback Callback, object State)> _pending = new();
            private bool _released;

            public readonly TaskCompletionSource<bool> FirstPost =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public override void Post(SendOrPostCallback callback, object state)
            {
                lock (_gate)
                {
                    FirstPost.TrySetResult(result: true);
                    if (!_released)
                    {
                        _pending.Enqueue(item: (callback, state));
                        return;
                    }
                }

                Dispatch(callback: callback, state: state);
            }

            public void ReleaseCallbacks()
            {
                lock (_gate)
                {
                    _released = true;
                    while (_pending.Count > 0)
                    {
                        (SendOrPostCallback callback, object state) = _pending.Dequeue();
                        Dispatch(callback: callback, state: state);
                    }
                }
            }

            private void Dispatch(SendOrPostCallback callback, object state)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    SynchronizationContext original = Current;
                    try
                    {
                        SetSynchronizationContext(syncContext: this);
                        callback(state: state);
                    }
                    finally
                    {
                        SetSynchronizationContext(syncContext: original);
                    }
                });
            }
        }

        [Test]
        public async Task PeerStores_ConcurrentAppendsAndRewrite_PreserveEveryCommittedMessage()
        {
            File.WriteAllText(path: HistoryPath, contents: "broken-line\n");
            FileAgentMemoryStore first = NewStore();
            FileAgentMemoryStore second = NewStore();
            first.GetChatHistory(roleId: _roleId);
            second.GetChatHistory(roleId: _roleId);
            Task[] writes = Enumerable.Range(start: 0, count: 32).Select(i =>
                (i % 2 == 0 ? first : second).AppendChatMessageAsync(roleId: _roleId, role: "user",
                    content: "message-" + i)).ToArray();
            await Task.WhenAll(tasks: writes);

            string[] expected = Enumerable.Range(start: 0, count: 32).Select(i => "message-" + i).ToArray();
            CollectionAssert.AreEquivalent(expected: expected,
                actual: NewStore().GetChatHistory(roleId: _roleId).Select(m => m.Content));
            CollectionAssert.AreEquivalent(expected: expected,
                actual: first.GetChatHistory(roleId: _roleId).Select(m => m.Content));
            CollectionAssert.AreEquivalent(expected: expected,
                actual: second.GetChatHistory(roleId: _roleId).Select(m => m.Content));
        }

        [Test]
        public void PeerStore_AppendAndClear_InvalidateCachedHistoryAndSessionOnlyRows()
        {
            FileAgentMemoryStore first = NewStore();
            FileAgentMemoryStore second = NewStore();
            first.AppendChatMessage(roleId: _roleId, role: "user", content: "durable");
            second.GetChatHistory(roleId: _roleId);
            second.AppendChatMessage(roleId: _roleId, role: "user", content: "local only", persistToDisk: false);
            first.AppendChatMessage(roleId: _roleId, role: "user", content: "peer update");
            CollectionAssert.AreEqual(expected: new[] { "durable", "local only", "peer update" },
                actual: second.GetChatHistory(roleId: _roleId).Select(m => m.Content));

            first.ClearChatHistory(roleId: _roleId);
            Assert.IsEmpty(collection: second.GetChatHistory(roleId: _roleId));
            second.AppendChatMessage(roleId: _roleId, role: "user", content: "after clear");
            CollectionAssert.AreEqual(expected: new[] { "after clear" },
                actual: NewStore().GetChatHistory(roleId: _roleId).Select(m => m.Content));
        }

        [Test]
        public async Task FailedConfirmedAppend_DoesNotChangeCachedHistoryOrLeakIntoLaterRewrite()
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 2, transcriptCap: 3);
            await store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "before");
            await store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "second");
            using (FileStream locked = new(path: HistoryPath, mode: FileMode.Open, access: FileAccess.ReadWrite,
                       share: FileShare.None))
            {
                await CaptureExceptionAsync<IOException>(() =>
                    store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "failed"));
                CollectionAssert.AreEqual(expected: new[] { "before", "second" },
                    actual: store.GetChatHistory(roleId: _roleId).Select(m => m.Content));
            }

            await store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "after");
            CollectionAssert.AreEqual(expected: new[] { "second", "after" },
                actual: NewStore(log: null, chatCap: 2, transcriptCap: 3).GetChatHistory(roleId: _roleId)
                    .Select(m => m.Content));
            Assert.That(actual: File.ReadAllText(path: HistoryPath), expression: Does.Not.Contain(expected: "failed"));
        }

        [Test]
        public void FailedBestEffortAppend_IsRecoveredWithoutOverwritingPeerCommits()
        {
            FileAgentMemoryStore first = NewStore();
            FileAgentMemoryStore second = NewStore();
            first.AppendChatMessage(roleId: _roleId, role: "user", content: "before");
            using (FileStream locked = new(path: HistoryPath, mode: FileMode.Open, access: FileAccess.ReadWrite,
                       share: FileShare.None))
            {
                first.AppendChatMessage(roleId: _roleId, role: "user", content: "retry this");
            }

            second.AppendChatMessage(roleId: _roleId, role: "user", content: "peer");
            first.AppendChatMessage(roleId: _roleId, role: "user", content: "after");

            CollectionAssert.AreEqual(expected: new[] { "before", "retry this", "peer", "after" },
                actual: NewStore().GetChatHistory(roleId: _roleId).Select(m => m.Content));
        }

        [Test]
        public void ReopenedHistory_ContinuesSavedOrderAndPreservesLegacyPrefix()
        {
            // On-disk input from an earlier process: no allocator in this process has seen its order.
            File.WriteAllText(path: HistoryPath,
                contents: "{\"k\":0,\"r\":\"user\",\"c\":\"legacy first\",\"m\":true}\n" +
                          "{\"k\":0,\"r\":\"user\",\"c\":\"legacy second\",\"m\":true}\n" +
                          "{\"k\":0,\"r\":\"user\",\"c\":\"saved\",\"m\":true,\"o\":1000}\n");
            FileAgentMemoryStore first = NewStore();
            FileAgentMemoryStore peer = NewStore();
            first.AppendChatMessage(roleId: _roleId, role: "user", content: "local", persistToDisk: false);
            peer.AppendChatMessage(roleId: _roleId, role: "user", content: "peer");

            CollectionAssert.AreEqual(expected: new[] { "legacy first", "legacy second", "saved", "local", "peer" },
                actual: first.GetChatHistory(roleId: _roleId).Select(m => m.Content));
            Assert.That(actual: File.ReadAllText(path: HistoryPath), expression: Does.Not.Contain(expected: "local"));
        }

        [Test]
        public async Task ClearAfterPartialLegacyMigration_DoesNotResurrectLegacyHistory()
        {
            LegacyPersisted legacy = new()
            {
                memory = "keep memory",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[] { new ChatMessage(role: "user", content: "old conversation") }
                })
            };
            File.WriteAllText(path: MemoryPath, contents: JsonUtility.ToJson(obj: legacy));
            FileAgentMemoryStore store = NewStore();
            // A blocked temporary file allows the history migration to finish but prevents the
            // legacy document cleanup, reproducing the actual two-file failure boundary.
            Directory.CreateDirectory(path: MemoryPath + ".tmp");
            Assert.Throws<UnauthorizedAccessException>(() => store.GetChatHistory(roleId: _roleId));
            Assert.IsTrue(condition: File.Exists(path: HistoryPath));
            Directory.Delete(path: MemoryPath + ".tmp");

            await store.ClearChatHistoryAsync(roleId: _roleId);

            Assert.IsEmpty(collection: NewStore().GetChatHistory(roleId: _roleId));
            Assert.IsTrue(condition: NewStore().TryLoad(roleId: _roleId, state: out AgentMemoryState state));
            Assert.AreEqual(expected: "keep memory", actual: state.Memory);
            Assert.AreEqual(expected: _roleId,
                actual: JObject.Parse(json: File.ReadAllText(path: MemoryPath))[propertyName: "roleId"]
                    .Value<string>());
        }

        // ---------------------------------------------------------------------------------------------
        // Defect 1: a corrupted or unread memory document
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void UnreadableMemoryDocument_IsReportedAsFailed_NotAsMissing()
        {
            File.WriteAllText(path: MemoryPath, contents: "{ definitely not json");
            FileAgentMemoryStore store = NewStore();

            AgentMemoryLoadStatus status = store.TryLoadDetailed(roleId: _roleId, state: out AgentMemoryState state);

            Assert.AreEqual(expected: AgentMemoryLoadStatus.Failed, actual: status,
                message:
                "The file is there, but what is inside it is unknown. That is not \"there is no memory\": whoever takes " +
                "the emptiness for truth and saves it wipes the learner's document together with its versions.");
            Assert.IsNull(anObject: state);
            Assert.IsFalse(condition: store.TryLoad(roleId: _roleId, state: out _));
        }

        [Test]
        public async Task MutateAsync_UnreadableDocument_AbortsAndLeavesTheFileUntouched()
        {
            const string corrupt = "{ \"memory\": \"the child likes dragons\", \"versionsJson\": \"[{broken";
            File.WriteAllText(path: MemoryPath, contents: corrupt);
            FileAgentMemoryStore store = NewStore();

            AgentMemoryLoadException thrown = await CaptureExceptionAsync<AgentMemoryLoadException>(() =>
                store.MutateAsync(roleId: _roleId, state =>
                {
                    state.Memory = "brand new";
                    return true;
                }));

            Assert.AreEqual(expected: _roleId, actual: thrown.RoleId);
            Assert.AreEqual(expected: corrupt, actual: File.ReadAllText(path: MemoryPath),
                message:
                "`TryLoadCore(roleId) ?? new AgentMemoryState()` used to apply the mutator to an EMPTY document and " +
                "overwrite the memory and all 30 versions with it: a temporary read failure meant irreversible loss.");
        }

        [Test]
        public async Task ScopedDecorator_OverTheRealFileStore_ForwardsRealLoadDiagnostics()
        {
            // WHY: CoreAuditFindingsEditModeTests checks this protection on a FAKE store that has the capability. While
            // the production file store did not implement it, the decorator honestly returned an optimistic NotFound, and
            // the test gave a false sense of safety.
            File.WriteAllText(path: MemoryPath, contents: "{ definitely not json");
            ScopedAgentMemoryStoreDecorator scoped = new(inner: NewStore(),
                scopeProvider: new DefaultAgentMemoryScopeProvider());

            Assert.AreEqual(expected: AgentMemoryLoadStatus.Failed,
                actual: scoped.TryLoadDetailed(roleId: _roleId, state: out _));
            await CaptureExceptionAsync<AgentMemoryLoadException>(() =>
                scoped.MutateAsync(roleId: _roleId, state => true));
        }

        [Test]
        public void Save_AfterUnreadableDocument_PreservesSourceUntilExplicitClear()
        {
            const string corrupt = "{ definitely not json";
            File.WriteAllText(path: MemoryPath, contents: corrupt);
            FileAgentMemoryStore store = NewStore();

            store.Save(roleId: _roleId, state: new AgentMemoryState { Memory = "recovered" });
            Assert.AreEqual(expected: corrupt, actual: File.ReadAllText(path: MemoryPath),
                message: "Ordinary saves must preserve recoverable source.");
            Assert.AreEqual(expected: AgentMemoryLoadStatus.Failed,
                actual: store.TryLoadDetailed(roleId: _roleId, state: out _));
            store.Clear(roleId: _roleId);
            store.Save(roleId: _roleId, state: new AgentMemoryState { Memory = "recovered" });
            Assert.AreEqual(expected: AgentMemoryLoadStatus.Loaded,
                actual: NewStore().TryLoadDetailed(roleId: _roleId, state: out AgentMemoryState loaded));
            Assert.AreEqual(expected: "recovered", actual: loaded.Memory);
        }

        [Test]
        public void AppendChatMessage_WithUnreadableMemoryDocument_StillPersistsTheConversation()
        {
            File.WriteAllText(path: MemoryPath, contents: "{ definitely not json");
            NewStore().AppendChatMessage(roleId: _roleId, role: "user", content: "still here", persistToDisk: true);

            ChatMessage[] reloaded = NewStore().GetChatHistory(roleId: _roleId);

            Assert.AreEqual(expected: 1, actual: reloaded.Length,
                message:
                "The conversation lives in its own file: a corrupted memory document must not stop lessons being written.");
            Assert.AreEqual(expected: "still here", actual: reloaded[0].Content);
        }

        [Test]
        public async Task MemoryTool_WriteThatDidNotReachDisk_IsReportedAsFailure()
        {
            // WHY: a directory named like the memory file: File.Exists(path) = false (it is not a file), and the
            // tmp -> path swap fails. A deterministic write failure with no hooks inside the store.
            Directory.CreateDirectory(path: MemoryPath);
            MemoryTool tool = new(store: NewStore(), roleId: _roleId, settings: QuietSettings());

            string result = await tool.ExecuteAsync(action: "write", content: "the child likes dragons");

            Assert.That(actual: result, expression: Does.Contain(expected: "\"Success\":false"),
                message:
                "The \"saved\" answer used to be assembled INSIDE the mutator, before the write, and the store swallowed " +
                "the exception: the model and the child saw that the teacher had remembered, while the disk was empty.");
            Assert.That(actual: result, expression: Does.Not.Contain(expected: "DONE"));
        }

        [Test]
        public async Task MemoryTool_Read_UnreadableDocument_DoesNotPretendMemoryIsEmpty()
        {
            File.WriteAllText(path: MemoryPath, contents: "{ definitely not json");
            MemoryTool tool = new(store: NewStore(), roleId: _roleId, settings: QuietSettings());

            string result = await tool.ExecuteAsync(action: "read");

            Assert.That(actual: result, expression: Does.Contain(expected: "\"Success\":false"));
            Assert.That(actual: result, expression: Does.Not.Contain(expected: "Memory is empty"),
                message:
                "\"Memory is empty\" on an unreadable document is an invitation for the model to overwrite what it never saw.");
        }

        [Test]
        public async Task MemoryTool_Append_Succeeds_OnlyAfterTheDocumentIsOnDisk()
        {
            MemoryTool tool = new(store: NewStore(), roleId: _roleId, settings: QuietSettings());

            string result = await tool.ExecuteAsync(action: "append", content: "likes dragons");

            Assert.That(actual: result, expression: Does.Contain(expected: "\"Success\":true"));
            Assert.IsTrue(condition: NewStore().TryLoad(roleId: _roleId, state: out AgentMemoryState loaded),
                message:
                "A \"DONE\" answer must mean the document is already on disk (the IAtomicAgentMemoryStore contract).");
            Assert.AreEqual(expected: "likes dragons", actual: loaded.Memory);
        }

        [Test]
        public void TornHistoryLine_IsSkipped_AndRepairedOnTheNextWrite()
        {
            NewStore().AppendChatMessage(roleId: _roleId, role: "user", content: "first", persistToDisk: true);
            File.AppendAllText(path: HistoryPath,
                contents: "{\"k\":0,\"r\":\"user\",\"c\":\"torn by an interrupted sy");
            CapturingLog log = new();
            FileAgentMemoryStore store = NewStore(log: log);

            ChatMessage[] beforeRepair = store.GetChatHistory(roleId: _roleId);
            store.AppendChatMessage(roleId: _roleId, role: "assistant", content: "second", persistToDisk: true);

            Assert.AreEqual(expected: 1, actual: beforeRepair.Length,
                message: "A truncated tail is skipped and the rest is read.");
            Assert.That(actual: string.Join(separator: "\n", values: log.Messages),
                expression: Does.Contain(expected: "unreadable line"));
            string[] lines = File.ReadAllLines(path: HistoryPath).Where(l => !string.IsNullOrWhiteSpace(value: l))
                .ToArray();
            Assert.AreEqual(expected: 2, actual: lines.Length,
                message: "The next write rewrites the file without the garbage.");
            Assert.IsFalse(condition: lines.Any(l => l.Contains(value: "torn by")));
            CollectionAssert.AreEqual(expected: new[] { "first", "second" },
                actual: NewStore().GetChatHistory(roleId: _roleId).Select(m => m.Content).ToArray());
        }

        // ---------------------------------------------------------------------------------------------
        // Defect 4: truncation is visible and configurable
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void Trim_IsVisible_ThroughEventAndLog()
        {
            CapturingLog log = new();
            FileAgentMemoryStore store = NewStore(log: log, chatCap: 2, transcriptCap: 3);
            List<AgentHistoryTrimmedEventArgs> events = new();
            store.HistoryTrimmed += events.Add;

            store.AppendChatMessage(roleId: _roleId, role: "user", content: "turn 1", persistToDisk: true);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "turn 2", persistToDisk: true);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "turn 3", persistToDisk: true);

            Assert.AreEqual(expected: 1, actual: events.Count,
                message: "The first message past the ceiling raises an event for the host.");
            Assert.AreEqual(expected: 1, actual: events[index: 0].DroppedChatMessages);
            Assert.AreEqual(expected: 2, actual: events[index: 0].RetainedChatMessages);
            Assert.AreEqual(expected: 2, actual: events[index: 0].MaxChatHistoryMessages);
            Assert.That(actual: string.Join(separator: "\n", values: log.Messages),
                expression: Does.Contain(expected: "reached its cap"),
                message:
                "500/2000 used to be cut silently: past the ceiling the start of the conversation disappeared on every " +
                "new message, and nobody ever found out.");
            Assert.AreEqual(expected: 2, actual: store.MaxChatHistoryMessages);
            Assert.AreEqual(expected: 3, actual: store.MaxTranscriptEntries);
        }

        [Test]
        public void Trim_LogsTheFirstDrop_EvenForSessionOnlyHistory()
        {
            CapturingLog log = new();
            FileAgentMemoryStore store = NewStore(log: log, chatCap: 1, transcriptCap: 5);

            store.AppendChatMessage(roleId: _roleId, role: "user", content: "turn 1", persistToDisk: false);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "turn 2", persistToDisk: false);

            Assert.That(actual: string.Join(separator: "\n", values: log.Messages),
                expression: Does.Contain(expected: "reached its cap"));
        }

        // ---------------------------------------------------------------------------------------------
        // Defect 5: the cost is one line per message, with no duplication and no full rewrite
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void AppendChatMessage_AppendsOneLine_AndDoesNotTouchTheMemoryDocument()
        {
            FileAgentMemoryStore store = NewStore();

            for (int i = 0; i < 20; i++)
                store.AppendChatMessage(roleId: _roleId, role: i % 2 == 0 ? "user" : "assistant", content: $"turn {i}",
                    persistToDisk: true);

            Assert.IsFalse(condition: File.Exists(path: MemoryPath),
                message: "A chat message must not rewrite the memory document (text, 30 versions, prompt snapshot).");
            string[] lines = File.ReadAllLines(path: HistoryPath).Where(l => !string.IsNullOrWhiteSpace(value: l))
                .ToArray();
            Assert.AreEqual(expected: 20, actual: lines.Length, message: "One line per message.");
            string text = File.ReadAllText(path: HistoryPath);
            Assert.AreEqual(expected: 1, actual: CountOccurrences(text: text, needle: "turn 7"),
                message: "History and transcript used to store the very same text twice, with indentation.");
        }

        [Test]
        public void HistoryFile_IsCompactedOnlyOnceStaleHeadExceedsSlack_NotOnEveryMessage()
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 2, transcriptCap: 4);
            int slack = store.CompactionSlack;

            // WHY: after four lines every message leaves one "dead" line at the head of the file; compaction happens
            // once slack of them have piled up, that is on message number (4 + slack + 1).
            for (int i = 0; i < 4 + slack; i++)
                store.AppendChatMessage(roleId: _roleId, role: "user", content: $"turn {i}", persistToDisk: true);

            int linesBeforeCompaction =
                File.ReadAllLines(path: HistoryPath).Count(l => !string.IsNullOrWhiteSpace(value: l));
            Assert.Greater(arg1: linesBeforeCompaction, arg2: 4,
                message: "The cut lines stay at the head of the file until compaction; readers never see them.");
            Assert.AreEqual(expected: 2, actual: store.GetChatHistory(roleId: _roleId).Length);
            Assert.AreEqual(expected: 4, actual: store.GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Count);

            store.AppendChatMessage(roleId: _roleId, role: "user", content: "the one that compacts",
                persistToDisk: true);

            int linesAfterCompaction =
                File.ReadAllLines(path: HistoryPath).Count(l => !string.IsNullOrWhiteSpace(value: l));
            Assert.AreEqual(expected: 4, actual: linesAfterCompaction,
                message: "Compaction leaves exactly the transcript window.");
            Assert.AreEqual(expected: 4,
                actual: NewStore(log: null, chatCap: 2, transcriptCap: 4)
                    .GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Count);
        }

        [Test]
        public void LegacyV1Document_IsMigrated_WithoutLosingChatTranscriptOrMemory()
        {
            const long ms = 1_700_000_000_123L;
            LegacyPersisted legacy = new()
            {
                memory = "PLAYER_QUEST:rescue_dog",
                lastSystemPrompt = "npc",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[]
                    {
                        new ChatMessage { Role = "user", Content = "hello", Timestamp = ms },
                        new ChatMessage { Role = "assistant", Content = "hi", Timestamp = ms + 1000 }
                    }
                }),
                transcriptEntriesJson = JsonConvert.SerializeObject(value: new List<ConversationEntry>
                {
                    new() { Kind = ConversationEntryKind.User, Key = "user", Content = "hello", Timestamp = ms },
                    new()
                    {
                        Kind = ConversationEntryKind.ToolResult, Key = "lookup", Content = "tool row", CallId = "c1"
                    },
                    new()
                    {
                        Kind = ConversationEntryKind.Assistant, Key = "assistant", Content = "hi", Timestamp = ms + 1000
                    }
                }, formatting: Formatting.Indented),
                versionsJson = JsonConvert.SerializeObject(value: new[]
                {
                    new AgentMemoryVersionSnapshot
                        { Version = 1, Action = "write", ContentAfter = "PLAYER_QUEST:rescue_dog" }
                }),
                maxMemoryVersions = 30
            };
            File.WriteAllText(path: LegacyMemoryPath, contents: JsonUtility.ToJson(obj: legacy, prettyPrint: true));
            byte[] originalBytes = File.ReadAllBytes(path: LegacyMemoryPath);

            FileAgentMemoryStore store = NewStore();
            ChatMessage[] chat = store.GetChatHistory(roleId: _roleId);
            IReadOnlyList<ConversationEntry> transcript = store.GetTranscriptEntries(roleId: _roleId, maxEntries: 0);

            CollectionAssert.AreEqual(expected: new[] { "hello", "hi" }, actual: chat.Select(m => m.Content).ToArray());
            Assert.AreEqual(expected: ms / 1000, actual: chat[0].Timestamp,
                message: "Milliseconds from the v1 format are converted to seconds.");
            CollectionAssert.AreEqual(expected: new[] { "hello", "tool row", "hi" },
                actual: transcript.Select(e => e.Content).ToArray());
            Assert.AreEqual(expected: "c1", actual: transcript[index: 1].CallId);
            Assert.IsTrue(condition: store.TryLoad(roleId: _roleId, state: out AgentMemoryState state));
            Assert.AreEqual(expected: "PLAYER_QUEST:rescue_dog", actual: state.Memory);
            Assert.AreEqual(expected: 1, actual: state.Versions.Length);

            Assert.IsTrue(condition: File.Exists(path: HistoryPath),
                message: "The conversation is moved out into its own file.");
            Assert.IsFalse(condition: File.Exists(path: LegacyMemoryPath));
            CollectionAssert.AreEqual(expected: originalBytes,
                actual: File.ReadAllBytes(path: LegacyMemoryPath + ".legacy"),
                message: "Canonical migration must retain the exact original legacy bytes.");
            Assert.AreEqual(expected: _roleId,
                actual: JObject.Parse(json: File.ReadAllText(path: MemoryPath))[propertyName: "roleId"].Value<string>(),
                message: "A rewritten untagged legacy document must retain its proven requested identity.");
            LegacyPersisted rewritten = JsonUtility.FromJson<LegacyPersisted>(json: File.ReadAllText(path: MemoryPath));
            Assert.IsTrue(
                condition: string.IsNullOrEmpty(value: rewritten.chatHistoryJson) &&
                           string.IsNullOrEmpty(value: rewritten.transcriptEntriesJson),
                message:
                "The memory document no longer carries the conversation, so the migration does not run twice.");
            FileAgentMemoryStore reloaded = NewStore();
            Assert.AreEqual(expected: 2, actual: reloaded.GetChatHistory(roleId: _roleId).Length);
            Assert.AreEqual(expected: 3, actual: reloaded.GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Count);
        }

        [Test]
        public async Task TryLoadAsync_LegacyV1Document_MigratesConversationAndMemory()
        {
            LegacyPersisted legacy = new()
            {
                memory = "legacy memory",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[] { new ChatMessage { Role = "user", Content = "legacy turn", Timestamp = 1 } }
                })
            };
            File.WriteAllText(path: LegacyMemoryPath, contents: JsonUtility.ToJson(obj: legacy));
            byte[] originalBytes = File.ReadAllBytes(path: LegacyMemoryPath);

            using FileAgentMemoryStore store = NewStore();
            AgentMemoryState state = await store.TryLoadAsync(roleId: _roleId);

            Assert.IsNotNull(anObject: state);
            Assert.AreEqual(expected: "legacy memory", actual: state.Memory);
            Assert.AreEqual(expected: "legacy turn",
                actual: NewStore().GetChatHistory(roleId: _roleId).Single().Content);
            Assert.IsTrue(condition: File.Exists(path: HistoryPath));
            Assert.IsFalse(condition: File.Exists(path: LegacyMemoryPath));
            CollectionAssert.AreEqual(expected: originalBytes,
                actual: File.ReadAllBytes(path: LegacyMemoryPath + ".legacy"),
                message: "Read-triggered migration must retain the exact original bytes.");
            LegacyPersisted rewritten = JsonUtility.FromJson<LegacyPersisted>(json: File.ReadAllText(path: MemoryPath));
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: rewritten.chatHistoryJson),
                message: "Migrated history must not stay embedded.");
        }

        [Test]
        public void SessionOnlyAppend_OnLegacyV1Document_MigratesFilesAndKeepsTheNewRowTransient()
        {
            LegacyPersisted legacy = new()
            {
                memory = "legacy memory",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[] { new ChatMessage { Role = "user", Content = "legacy turn", Timestamp = 1 } }
                })
            };
            File.WriteAllText(path: LegacyMemoryPath, contents: JsonUtility.ToJson(obj: legacy));
            byte[] originalBytes = File.ReadAllBytes(path: LegacyMemoryPath);

            using FileAgentMemoryStore store = NewStore();
            store.AppendChatMessage(roleId: _roleId, role: "assistant", content: "session turn", persistToDisk: false);

            CollectionAssert.AreEqual(expected: new[] { "legacy turn", "session turn" },
                actual: store.GetChatHistory(roleId: _roleId).Select(message => message.Content).ToArray());
            string history = File.ReadAllText(path: HistoryPath);
            StringAssert.Contains(expected: "legacy turn", actual: history);
            Assert.That(actual: history, expression: Does.Not.Contain(expected: "session turn"),
                message: "A transient append must not make its own row durable, even when the migration itself is.");
            Assert.IsFalse(condition: File.Exists(path: LegacyMemoryPath));
            CollectionAssert.AreEqual(expected: originalBytes,
                actual: File.ReadAllBytes(path: LegacyMemoryPath + ".legacy"),
                message: "The legacy source backup remains available.");
        }

        [TestCase(arg1: false, arg2: "")]
        [TestCase(arg1: false, arg2: "another-role")]
        [TestCase(arg1: false, arg2: null)]
        [TestCase(arg1: true, arg2: "")]
        [TestCase(arg1: true, arg2: "another-role")]
        [TestCase(arg1: true, arg2: null)]
        public void LegacyConversation_ExplicitInvalidIdentity_IsRejectedBeforeMutation(bool legacyFilename,
            string storedIdentity)
        {
            LegacyPersisted legacy = new()
            {
                memory = "preserve memory",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[] { new ChatMessage(role: "user", content: "preserve conversation") }
                })
            };
            JObject document = JObject.Parse(json: JsonUtility.ToJson(obj: legacy));
            document[propertyName: "roleId"] =
                storedIdentity == null ? JValue.CreateNull() : new JValue(value: storedIdentity);
            string path = legacyFilename ? LegacyMemoryPath : MemoryPath;
            File.WriteAllText(path: path, contents: document.ToString(formatting: Formatting.None));
            byte[] originalBytes = File.ReadAllBytes(path: path);
            using FileAgentMemoryStore store = NewStore();

            Assert.AreEqual(expected: AgentMemoryLoadStatus.Failed,
                actual: store.TryLoadDetailed(roleId: _roleId, state: out _));
            Assert.Throws<InvalidDataException>(() => store.GetChatHistory(roleId: _roleId));

            CollectionAssert.AreEqual(expected: originalBytes, actual: File.ReadAllBytes(path: path));
            Assert.IsFalse(condition: File.Exists(path: HistoryPath));
            Assert.IsFalse(condition: File.Exists(path: LegacyMemoryPath + ".legacy"));
            if (legacyFilename) Assert.IsFalse(condition: File.Exists(path: MemoryPath));
        }

        [Test]
        public void LegacyV1Document_ChatOnly_WithoutTranscript_BecomesChatLines()
        {
            LegacyPersisted legacy = new()
            {
                memory = "",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[]
                    {
                        new ChatMessage { Role = "user", Content = "old one", Timestamp = 1_700_000_000L },
                        new ChatMessage { Role = "assistant", Content = "old two", Timestamp = 1_700_000_001L }
                    }
                })
            };
            File.WriteAllText(path: MemoryPath, contents: JsonUtility.ToJson(obj: legacy));

            FileAgentMemoryStore store = NewStore();

            CollectionAssert.AreEqual(expected: new[] { "old one", "old two" },
                actual: store.GetChatHistory(roleId: _roleId).Select(m => m.Content).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "old one", "old two" },
                actual: store.GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Select(e => e.Content).ToArray());
        }

        [Test]
        public void Save_OnLegacyV1Document_MigratesTheConversationBeforeRewriting()
        {
            LegacyPersisted legacy = new()
            {
                memory = "old memory",
                chatHistoryJson = JsonUtility.ToJson(obj: new LegacyChatWrapper
                {
                    Items = new[] { new ChatMessage { Role = "user", Content = "must survive", Timestamp = 1 } }
                })
            };
            File.WriteAllText(path: MemoryPath, contents: JsonUtility.ToJson(obj: legacy));

            NewStore().Save(roleId: _roleId, state: new AgentMemoryState { Memory = "new memory" });

            FileAgentMemoryStore reloaded = NewStore();
            Assert.AreEqual(expected: "must survive", actual: reloaded.GetChatHistory(roleId: _roleId).Single().Content,
                message:
                "Save rewrites the whole document; a v1-format conversation has to move to its own file BEFORE that.");
            Assert.IsTrue(condition: reloaded.TryLoad(roleId: _roleId, state: out AgentMemoryState state));
            Assert.AreEqual(expected: "new memory", actual: state.Memory);
        }

        // ---------------------------------------------------------------------------------------------
        // Defect 6: persistToDisk=false means this process only, with no ambiguity
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void SessionOnlyAppend_NeverReachesDisk_EvenThroughLaterPersistedWritesAndCompaction()
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 3, transcriptCap: 3);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "secret", persistToDisk: false);
            store.AppendChatMessage(roleId: _roleId, role: "assistant", content: "public 1", persistToDisk: true);
            for (int i = 0; i < store.CompactionSlack + 8; i++)
                store.AppendChatMessage(roleId: _roleId, role: "assistant", content: $"public {i + 2}",
                    persistToDisk: true);

            store.AppendChatMessage(roleId: _roleId, role: "user", content: "secret 2", persistToDisk: false);
            store.AppendChatMessage(roleId: _roleId, role: "assistant", content: "public last", persistToDisk: true);

            Assert.That(actual: File.ReadAllText(path: HistoryPath), expression: Does.Not.Contain(expected: "secret"),
                message:
                "\"Without writing to disk\" used to reach the disk on the next append that did write, so it was neither " +
                "honestly deferred nor honestly kept inside the process.");
            ChatMessage[] inProcess = store.GetChatHistory(roleId: _roleId);
            Assert.IsTrue(condition: inProcess.Any(m => m.Content == "secret 2"),
                message: "Inside this process the message is visible.");
            Assert.IsFalse(
                condition: NewStore(log: null, chatCap: 3, transcriptCap: 3).GetChatHistory(roleId: _roleId)
                    .Any(m => m.Content.StartsWith(value: "secret")),
                message: "After a restart it is gone, exactly as a role with PersistChatHistory=false promises.");
        }

        [Test]
        public void SessionOnlyAppend_WithoutAnyPersistedWrite_CreatesNoFiles()
        {
            FileAgentMemoryStore store = NewStore();
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "session only", persistToDisk: false);
            store.AppendTranscriptEntry(roleId: _roleId, entry: new ConversationEntry { Content = "session only row" },
                persistToDisk: false);

            Assert.AreEqual(expected: 1, actual: store.GetChatHistory(roleId: _roleId).Length);
            Assert.AreEqual(expected: 0, actual: Directory.GetFiles(path: _root).Length);
        }

        // ---------------------------------------------------------------------------------------------
        // Defect 8: the unit of the timestamp
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void ChatTimestamps_AreUnixSeconds_LikeTheChatMessageConstructor()
        {
            long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            FileAgentMemoryStore store = NewStore();
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "when", persistToDisk: true);
            long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            ChatMessage message = NewStore().GetChatHistory(roleId: _roleId).Single();
            ConversationEntry row = NewStore().GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Single();

            Assert.That(actual: message.Timestamp, expression: Is.InRange(from: before, to: after),
                message:
                "The file store used to write milliseconds while the ChatMessage constructor and InMemoryAgentMemoryStore " +
                "wrote seconds: the unit depended on the implementation.");
            Assert.AreEqual(expected: message.Timestamp, actual: row.Timestamp);
        }

        // ---------------------------------------------------------------------------------------------
        // Defect 3: durability - in the editor the confirmation is instant, so we check the contract of the async paths
        // ---------------------------------------------------------------------------------------------

        [Test]
        public async Task AsyncWrites_ReturnOnlyAfterTheWriteIsDurable_AndFlushConfirms()
        {
            FileAgentMemoryStore store = NewStore();

            await store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: "durable", persistToDisk: true);
            await store.SaveAsync(roleId: _roleId, state: new AgentMemoryState { Memory = "durable memory" });
            bool flushed = await store.FlushAsync();

            Assert.IsTrue(condition: flushed);
            Assert.AreEqual(expected: "durable", actual: NewStore().GetChatHistory(roleId: _roleId).Single().Content);
            Assert.IsTrue(condition: NewStore().TryLoad(roleId: _roleId, state: out AgentMemoryState state));
            Assert.AreEqual(expected: "durable memory", actual: state.Memory);
        }

        [Test]
        public async Task SaveAsync_WriteFailure_Throws_InsteadOfLoggingSuccess()
        {
            Directory.CreateDirectory(path: MemoryPath);
            FileAgentMemoryStore store = NewStore();

            await CaptureExceptionAsync<IOException>(() =>
                store.SaveAsync(roleId: _roleId, state: new AgentMemoryState { Memory = "lost?" }));
        }

        // ---------------------------------------------------------------------------------------------
        // The Clear / ClearChatHistory contracts with separate files
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void ClearChatHistory_OnDisk_Preserves_MemoryTool_Field()
        {
            FileAgentMemoryStore store = NewStore();
            store.Save(roleId: _roleId, state: new AgentMemoryState
            {
                Memory = "PLAYER_QUEST:rescue_dog",
                LastSystemPrompt = "npc"
            });
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "Hello merchant", persistToDisk: true);
            store.AppendChatMessage(roleId: _roleId, role: "assistant", content: "Welcome.", persistToDisk: true);

            store.ClearChatHistory(roleId: _roleId);

            Assert.IsTrue(condition: store.TryLoad(roleId: _roleId, state: out AgentMemoryState mem));
            Assert.That(actual: mem.Memory, expression: Does.Contain(expected: "PLAYER_QUEST:rescue_dog"));
            Assert.AreEqual(expected: 0, actual: store.GetChatHistory(roleId: _roleId).Length,
                message: "Chat history should be empty after ClearChatHistory");

            // Second process / new store instance reads the same files from disk
            FileAgentMemoryStore store2 = NewStore();
            Assert.IsTrue(condition: store2.TryLoad(roleId: _roleId, state: out AgentMemoryState mem2));
            Assert.That(actual: mem2.Memory, expression: Does.Contain(expected: "PLAYER_QUEST:rescue_dog"));
            Assert.AreEqual(expected: 0, actual: store2.GetChatHistory(roleId: _roleId).Length);
            Assert.IsFalse(condition: File.Exists(path: HistoryPath));
        }

        [Test]
        public void ClearChatHistory_SameStoreInstance_GetChatHistory_IsSafe()
        {
            FileAgentMemoryStore store = NewStore();
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "one", persistToDisk: true);
            store.ClearChatHistory(roleId: _roleId);

            Assert.AreEqual(expected: 0, actual: store.GetChatHistory(roleId: _roleId).Length,
                message: "After ClearChatHistory, same store must reload empty history without throwing");
        }

        [Test]
        public async Task MemoryTool_Clear_OnDisk_Preserves_History_Transcripts_And_Versions()
        {
            FileAgentMemoryStore store = NewStore();
            AgentMemoryState state = new() { Memory = "will_clear", LastSystemPrompt = "s" };
            state.RecordVersion(action: "write", contentAfter: state.Memory);
            store.Save(roleId: _roleId, state: state);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "line1", persistToDisk: true);
            store.AppendTranscriptEntry(roleId: _roleId, entry: new ConversationEntry
            {
                Kind = ConversationEntryKind.ToolResult,
                Key = "lookup",
                Content = "tool transcript"
            }, persistToDisk: true);

            MemoryTool tool = new(store: store, roleId: _roleId, settings: QuietSettings());
            string result = await tool.ExecuteAsync(action: "clear");

            Assert.That(actual: result, expression: Does.Contain(expected: "\"Success\":true"));
            FileAgentMemoryStore reloaded = NewStore();
            Assert.IsTrue(condition: reloaded.TryLoad(roleId: _roleId, state: out AgentMemoryState loaded));
            Assert.AreEqual(expected: "", actual: loaded.Memory);
            Assert.GreaterOrEqual(arg1: loaded.Versions.Length, arg2: 2);
            Assert.AreEqual(expected: "line1", actual: reloaded.GetChatHistory(roleId: _roleId).Single().Content);
            Assert.IsTrue(condition: reloaded.GetTranscriptEntries(roleId: _roleId, maxEntries: 0)
                .Any(entry => entry.Content == "tool transcript"));
        }

        [Test]
        public void Clear_WithoutPersistedConversation_RemovesTheRoleKey()
        {
            // Regression (PlayMode MemoryTool_ClearsMemory): Clear must remove the key entirely instead of
            // leaving an empty row behind (contract from a883db00, broken by the audit-wave rewrite).
            FileAgentMemoryStore store = NewStore();
            AgentMemoryState state = new() { Memory = "only_memory", LastSystemPrompt = "s" };
            state.RecordVersion(action: "write", contentAfter: state.Memory);
            store.Save(roleId: _roleId, state: state);

            store.Clear(roleId: _roleId);

            Assert.IsFalse(condition: NewStore().TryLoad(roleId: _roleId, state: out _),
                message: "Clear must remove the role key when no persisted conversation exists.");
        }

        [Test]
        public void Clear_AfterChatHistoryCleared_RemovesTheRoleKey()
        {
            FileAgentMemoryStore store = NewStore();
            store.Save(roleId: _roleId, state: new AgentMemoryState { Memory = "only_memory" });
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "temp", persistToDisk: true);
            store.ClearChatHistory(roleId: _roleId);

            store.Clear(roleId: _roleId);

            Assert.IsFalse(condition: NewStore().TryLoad(roleId: _roleId, state: out _));
        }

        [Test]
        public void Clear_WithPersistedConversation_RemovesTheMemoryDocument_AndKeepsTheConversation()
        {
            // WHY: the document and the conversation used to share one file, so Clear with a conversation present only
            // zeroed the memory fields and "bumped" the prompt version. Now the conversation has its own file: Clear is
            // an honest deletion of the role document, and TryLoadDetailed answers NotFound, not "empty memory".
            FileAgentMemoryStore store = NewStore();
            AgentMemoryState state = new()
            {
                Memory = "clear_directly",
                SystemPromptMemorySnapshot = "clear_directly",
                SystemPromptMemoryVersion = 4
            };
            state.RecordVersion(action: "write", contentAfter: state.Memory);
            store.Save(roleId: _roleId, state: state);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "preserved", persistToDisk: true);

            store.Clear(roleId: _roleId);

            FileAgentMemoryStore reloaded = NewStore();
            Assert.AreEqual(expected: AgentMemoryLoadStatus.NotFound,
                actual: reloaded.TryLoadDetailed(roleId: _roleId, state: out _));
            Assert.AreEqual(expected: "preserved", actual: reloaded.GetChatHistory(roleId: _roleId).Single().Content);
        }

        [Test]
        public async Task Clear_UnreadableMemoryDocument_RestoresAWritableRole()
        {
            File.WriteAllText(path: MemoryPath, contents: "{ definitely not json");
            CapturingLog log = new();
            FileAgentMemoryStore store = NewStore(log: log);

            store.Clear(roleId: _roleId);

            Assert.AreEqual(expected: AgentMemoryLoadStatus.NotFound,
                actual: store.TryLoadDetailed(roleId: _roleId, state: out _),
                message:
                "After an explicit clear the role is written again: Failed becomes NotFound, not \"empty memory\".");
            Assert.That(actual: string.Join(separator: "\n", values: log.Messages),
                expression: Does.Contain(expected: "unreadable memory document"));
            await store.MutateAsync(roleId: _roleId, s =>
            {
                s.Memory = "after clear";
                return true;
            });
            Assert.IsTrue(condition: NewStore().TryLoad(roleId: _roleId, state: out AgentMemoryState loaded));
            Assert.AreEqual(expected: "after clear", actual: loaded.Memory);
        }

        [Test]
        public void ClearChatHistory_WhenHistoryFileDeleteFails_KeepsHistoryReadable()
        {
            if (Path.DirectorySeparatorChar != '\\')
                Assert.Ignore(message: "Deleting a file opened with FileShare.None fails only on Windows.");

            CapturingLog log = new();
            FileAgentMemoryStore store = NewStore(log: log);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "keep-me", persistToDisk: true);
            Assert.IsTrue(condition: File.Exists(path: HistoryPath));

            using (File.Open(path: HistoryPath, mode: FileMode.Open, access: FileAccess.Read, share: FileShare.None))
            {
                // WHY: the void contract does not throw, the failure goes into the log. But a reset that did not happen
                // must stay un-happened in memory as well, otherwise reads return emptiness while the undeleted file
                // resurrects the history on the next load.
                store.ClearChatHistory(roleId: _roleId);
                Assert.AreEqual(expected: 1, actual: store.GetChatHistory(roleId: _roleId).Length,
                    message: "The file delete failed, so the reset did not happen; reads must still see the turns.");
                Assert.AreEqual(expected: "keep-me", actual: store.GetChatHistory(roleId: _roleId)[0].Content);
            }

            Assert.That(actual: string.Join(separator: "\n", values: log.Messages),
                expression: Does.Contain(expected: "clear chat history"));

            store.ClearChatHistory(roleId: _roleId);
            Assert.IsEmpty(collection: store.GetChatHistory(roleId: _roleId));
            Assert.IsFalse(condition: File.Exists(path: HistoryPath));
        }

        [Test]
        public async Task AppendChatMessage_EmptyOrNullRoleId_WritesNoFiles()
        {
            FileAgentMemoryStore store = NewStore();
            store.AppendChatMessage(roleId: "", role: "user", content: "orphan", persistToDisk: true);
            store.AppendChatMessage(roleId: null, role: "user", content: "orphan", persistToDisk: true);
            await store.AppendChatMessageAsync(roleId: "   ", role: "user", content: "orphan", persistToDisk: true);

            Assert.AreEqual(expected: 0, actual: Directory.GetFiles(path: _root).Length,
                message:
                "An empty role id must not create a shared junk stem; like AppendTranscriptEntry, the call is a no-op.");
            Assert.IsEmpty(collection: store.GetChatHistory(roleId: ""));
        }

        // ---------------------------------------------------------------------------------------------
        // Ceilings, round-trips, concurrency
        // ---------------------------------------------------------------------------------------------

        [Test]
        public void DefaultWriteBackstop_RetainsHistoryBeyondRoleWindowDefaults()
        {
            FileAgentMemoryStore store = NewStore();
            for (int i = 0; i < 130; i++)
                store.AppendChatMessage(roleId: _roleId, role: "user", content: $"chat_{i}", persistToDisk: true);

            FileAgentMemoryStore reloaded = NewStore();
            Assert.AreEqual(expected: 130, actual: reloaded.GetChatHistory(roleId: _roleId).Length);
            Assert.GreaterOrEqual(arg1: reloaded.GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Count, arg2: 130);
        }

        [Test]
        public void AppendWrites_TrimHistoryAndTranscripts_ToConfiguredCaps()
        {
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 2, transcriptCap: 3);
            for (int i = 0; i < 5; i++)
                store.AppendChatMessage(roleId: _roleId, role: "user", content: $"chat_{i}", persistToDisk: true);

            for (int i = 0; i < 5; i++)
                store.AppendTranscriptEntry(roleId: _roleId, entry: new ConversationEntry
                {
                    Kind = ConversationEntryKind.ToolResult,
                    Key = "tool",
                    Content = $"transcript_{i}"
                }, persistToDisk: true);

            FileAgentMemoryStore reloaded = NewStore(log: null, chatCap: 2, transcriptCap: 3);
            CollectionAssert.AreEqual(expected: new[] { "chat_3", "chat_4" },
                actual: reloaded.GetChatHistory(roleId: _roleId).Select(message => message.Content).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "transcript_2", "transcript_3", "transcript_4" },
                actual: reloaded.GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Select(entry => entry.Content)
                    .ToArray());
        }

        [Test]
        public void TranscriptCap_DoesNotEvictTheChatWindow()
        {
            // WHY: chat and transcript used to be two lists with independent ceilings; with one write per message the
            // chat window must survive a flood of tool lines exactly as it did before.
            FileAgentMemoryStore store = NewStore(log: null, chatCap: 2, transcriptCap: 3);
            store.AppendChatMessage(roleId: _roleId, role: "user", content: "chat_a", persistToDisk: true);
            store.AppendChatMessage(roleId: _roleId, role: "assistant", content: "chat_b", persistToDisk: true);
            for (int i = 0; i < 6; i++)
                store.AppendTranscriptEntry(roleId: _roleId,
                    entry: new ConversationEntry { Key = "tool", Content = $"tool_{i}" },
                    persistToDisk: true);

            CollectionAssert.AreEqual(expected: new[] { "chat_a", "chat_b" },
                actual: NewStore(log: null, chatCap: 2, transcriptCap: 3).GetChatHistory(roleId: _roleId)
                    .Select(m => m.Content).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "tool_3", "tool_4", "tool_5" },
                actual: NewStore(log: null, chatCap: 2, transcriptCap: 3)
                    .GetTranscriptEntries(roleId: _roleId, maxEntries: 0).Select(e => e.Content).ToArray());
        }

        [Test]
        public async Task SaveAsync_Then_TryLoadAsync_RoundTrips_WrittenData()
        {
            FileAgentMemoryStore store = NewStore();
            await store.SaveAsync(roleId: _roleId, state: new AgentMemoryState
            {
                Memory = "ASYNC_FACT:dragon_slain",
                LastSystemPrompt = "npc"
            });

            AgentMemoryState loaded = await store.TryLoadAsync(roleId: _roleId);
            Assert.IsNotNull(anObject: loaded, message: "TryLoadAsync should return the state written by SaveAsync");
            Assert.AreEqual(expected: "ASYNC_FACT:dragon_slain", actual: loaded.Memory);
            Assert.AreEqual(expected: "npc", actual: loaded.LastSystemPrompt);

            Assert.IsTrue(condition: store.TryLoad(roleId: _roleId, state: out AgentMemoryState syncLoaded));
            Assert.AreEqual(expected: "ASYNC_FACT:dragon_slain", actual: syncLoaded.Memory);
        }

        [Test]
        public void Save_Then_Load_RoundTrips_MemoryVersions_And_Snapshot()
        {
            FileAgentMemoryStore store = NewStore();

            AgentMemoryState state = new() { LastSystemPrompt = "npc", Memory = "v2-content" };
            state.RecordVersion(action: "write", contentAfter: "v1-content");
            state.RecordVersion(action: "write", contentAfter: "v2-content");
            state.SystemPromptMemorySnapshot = "v1-content";
            state.SystemPromptMemoryVersion = 1;
            store.Save(roleId: _roleId, state: state);

            FileAgentMemoryStore reloaded = NewStore();
            Assert.IsTrue(condition: reloaded.TryLoad(roleId: _roleId, state: out AgentMemoryState loaded));

            Assert.IsNotNull(anObject: loaded.Versions,
                message: "Memory versions must survive a disk round-trip (rollback feature).");
            Assert.AreEqual(expected: 2, actual: loaded.Versions.Length,
                message: "Both recorded versions must persist.");
            Assert.AreEqual(expected: "v1-content", actual: loaded.Versions[0].ContentAfter);
            Assert.AreEqual(expected: "v2-content", actual: loaded.Versions[1].ContentAfter);
            Assert.AreEqual(expected: "v1-content", actual: loaded.SystemPromptMemorySnapshot,
                message: "System-prompt memory snapshot must persist (tail-update prompt-cache optimization).");
            Assert.AreEqual(expected: 1, actual: loaded.SystemPromptMemoryVersion);
        }

        [Test]
        public async Task SaveAsync_ConcurrentWrites_FinalFileIsValidJsonOfOneWrite()
        {
            FileAgentMemoryStore store = NewStore();
            const int writers = 24;
            string[] values = Enumerable.Range(start: 0, count: writers).Select(i => $"memory_payload_{i}").ToArray();

            Task[] tasks = values
                .Select(v => Task.Run(() => store.SaveAsync(roleId: _roleId,
                    state: new AgentMemoryState { Memory = v, LastSystemPrompt = "p_" + v })))
                .ToArray();
            await AwaitAllWithDeadline(tasks: tasks, label: "concurrent saves");

            Assert.IsTrue(condition: File.Exists(path: MemoryPath),
                message: "Memory file should exist after concurrent writes");
            Assert.IsFalse(condition: File.Exists(path: MemoryPath + ".tmp"),
                message: "No leftover tmp file after atomic writes");

            PersistedProbe probe = JsonUtility.FromJson<PersistedProbe>(json: File.ReadAllText(path: MemoryPath));
            Assert.IsNotNull(anObject: probe, message: "Final file must be valid JSON");
            Assert.That(actual: values, expression: Does.Contain(expected: probe.memory),
                message: "Final memory must be exactly one of the concurrently written values");
            Assert.AreEqual(expected: "p_" + probe.memory, actual: probe.lastSystemPrompt,
                message: "Memory and prompt must come from the same (non-torn) write");
        }

        [Test]
        public async Task AppendChatMessageAsync_ConcurrentAppends_AllMessagesSurvive()
        {
            FileAgentMemoryStore store = NewStore();
            const int writers = 16;

            Task[] tasks = Enumerable.Range(start: 0, count: writers)
                .Select(i => Task.Run(() =>
                    store.AppendChatMessageAsync(roleId: _roleId, role: "user", content: $"msg_{i}",
                        persistToDisk: true)))
                .ToArray();
            await AwaitAllWithDeadline(tasks: tasks, label: "concurrent appends");

            ChatMessage[] history = NewStore().GetChatHistory(roleId: _roleId);
            Assert.AreEqual(expected: writers, actual: history.Length,
                message: "All concurrently appended chat messages must be persisted");
            for (int i = 0; i < writers; i++)
            {
                string expected = $"msg_{i}";
                Assert.IsTrue(condition: history.Any(m => m.Content == expected), message: $"Missing {expected}");
            }
        }

        // ---------------------------------------------------------------------------------------------
        // helpers
        // ---------------------------------------------------------------------------------------------

        private static ICoreAISettings QuietSettings()
        {
            return new CoreAISettingsOptions
            {
                LogToolCalls = false,
                LogToolCallArguments = false,
                LogToolCallResults = false
            };
        }

        /// <summary>
        /// WHY: the concurrent cases used Task.WaitAll with no timeout. A blocked gate or a confirmation
        /// awaiting the Unity thread then blocks the test thread forever and the whole fixture produces no
        /// result. A bounded WhenAny fails the test instead of hanging the runner.
        /// </summary>
        private static async Task AwaitAllWithDeadline(Task[] tasks, string label)
        {
            Task all = Task.WhenAll(tasks: tasks);
            Task settled = await Task.WhenAny(all, Task.Delay(millisecondsDelay: 30000));
            if (!ReferenceEquals(objA: all, objB: settled))
            {
                // WHY: observe a late failure before the assertion throws, so a timed-out task
                // never surfaces as an unobserved task exception later in the runner.
                _ = all.ContinueWith(continuationAction: completed => { _ = completed.Exception; },
                    continuationOptions: TaskContinuationOptions.OnlyOnFaulted);
            }
            Assert.AreSame(expected: all, actual: settled,
                message: $"{label} did not settle within 30 s.");
            await all;
        }

        private static async Task<TException> CaptureExceptionAsync<TException>(Func<Task> action)
            where TException : Exception
        {
            // WHY: Assert.ThrowsAsync blocks the Unity thread while a captured-context continuation
            // needs that same thread. Awaiting keeps the Unity Task test runner pumping normally.
            try
            {
                await action();
            }
            catch (TException exception)
            {
                return exception;
            }

            Assert.Fail(message: "Expected exception was not thrown.");
            return null;
        }

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(value: needle, startIndex: index, comparisonType: StringComparison.Ordinal)) >=
                   0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        [Serializable]
        private sealed class PersistedProbe
        {
            public string lastSystemPrompt;
            public string memory;
        }

        /// <summary>Format v1: the conversation inside the memory document. The field names are the contract of the old file.</summary>
        [Serializable]
        private sealed class LegacyPersisted
        {
            public string lastSystemPrompt;
            public string memory;
            public string chatHistoryJson;
            public string transcriptEntriesJson;
            public string versionsJson;
            public string systemPromptMemorySnapshot;
            public int systemPromptMemoryVersion;
            public int maxMemoryVersions;
        }

        [Serializable]
        private struct LegacyChatWrapper
        {
            public ChatMessage[] Items;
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
    }
}
