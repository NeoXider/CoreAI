using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
#if !UNITY_WEBGL
using System.Threading.Tasks;
#endif
using CoreAI.Audit;
using CoreAI.Features.Audit;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode.Audit
{
    [Category(name: "Audit")]
#if !UNITY_5_3_OR_NEWER
    // WHY: Portable NUnit supports this attribute; Unity's stripped NUnit runs EditMode tests sequentially.
    [NonParallelizable]
#endif
    public sealed class AuditLogWriterResilienceEditModeTests
    {
        private string _folder;
        private readonly List<AuditLogWriter> _writers = new();
        private readonly List<(string Folder, byte[] Bytes, bool Existed)> _recoveryBackups = new();

        [SetUp]
        public void SetUp()
        {
            _folder = Path.Combine(path1: Application.temporaryCachePath,
                path2: "AuditResilience_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _folder);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (AuditLogWriter writer in _writers)
            {
                writer.SimulateWriteFailureForTesting = null;
                writer.AfterFirstLineFlushedForTesting = null;
                writer.BeforeRollbackForTesting = null;
                writer.PersistenceArmedForTesting = null;
                writer.Dispose();
            }

            RestoreRememberedQuarantines();
            _writers.Clear();
            _recoveryBackups.Clear();
            if (Directory.Exists(path: _folder)) Directory.Delete(path: _folder, recursive: true);
        }

        [Test]
        public void LockedFileBeforeAppend_RequeuesWithoutQuarantine_ThenRetriesAfterUnlock()
        {
            AuditLogWriter writer = CreateWriter(options: QuietOptions());
            writer.Record(entry: Entry(trace: "seed"));
            writer.FlushForTesting();
            byte[] original = File.ReadAllBytes(path: writer.FilePath);
            int rollbackAttempts = 0;
            writer.BeforeRollbackForTesting = () => Interlocked.Increment(location: ref rollbackAttempts);
            using (FileStream locked = new(path: writer.FilePath, mode: FileMode.Open, access: FileAccess.Read,
                       share: FileShare.Read))
            {
                writer.Record(entry: Entry(trace: "first"));
                writer.Record(entry: Entry(trace: "second"));
                writer.FlushForTesting(drainDiagnostics: false);
                Assert.Greater(arg1: writer.PendingDiagnosticCount, arg2: 0,
                    message: "The locked append must exercise the real pre-write failure path.");
                CollectionAssert.AreEqual(expected: original, actual: File.ReadAllBytes(path: writer.FilePath));
                using AuditPathStateRegistry.Lease operation =
                    AuditPathStateRegistry.TryAcquireExisting(path: writer.FilePath);
                lock (operation.SharedState.Gate)
                {
                    Assert.IsFalse(condition: operation.SharedState.Quarantined);
                }

                Assert.AreEqual(expected: 0, actual: rollbackAttempts,
                    message: "An append that never attempted a write needs no rollback.");
            }

            writer.BeforeRollbackForTesting = null;
            writer.FlushForTesting();
            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: writer.FilePath);
            CollectionAssert.AreEqual(expected: new[] { "seed", "first", "second" },
                actual: entries.Select(entry => entry.TraceId).ToArray());
            CollectionAssert.AreEqual(expected: new long[] { 1, 2, 3 },
                actual: entries.Select(entry => entry.Seq).ToArray());
            AssertVerified(path: writer.FilePath);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void PartialAppend_RollsBackExactBytesIncludingMissingNewline_ThenRetriesOnce(bool removeNewline)
        {
            AuditLogWriter writer = CreateWriter(options: QuietOptions());
            writer.Record(entry: Entry(trace: "seed"));
            writer.FlushForTesting();
            byte[] original = File.ReadAllBytes(path: writer.FilePath);
            if (removeNewline)
            {
                int length = original.Length;
                while (length > 0 && (original[length - 1] == '\r' || original[length - 1] == '\n')) length--;

                Array.Resize(array: ref original, newSize: length);
                File.WriteAllBytes(path: writer.FilePath, bytes: original);
            }

            long persistedLength = 0;
            writer.AfterFirstLineFlushedForTesting = () =>
            {
                Interlocked.Exchange(location1: ref persistedLength,
                    value: new FileInfo(fileName: writer.FilePath).Length);
                throw new IOException(message: "Partial append fault.");
            };
            writer.Record(entry: Entry(trace: "first"));
            writer.Record(entry: Entry(trace: "second"));
            writer.FlushForTesting(drainDiagnostics: false);
            using (AuditPathStateRegistry.Lease operation =
                   AuditPathStateRegistry.TryAcquireExisting(path: writer.FilePath))
            {
                lock (operation.SharedState.Gate)
                {
                    Assert.Greater(arg1: Interlocked.Read(location: ref persistedLength), arg2: original.Length,
                        message: "The fault must occur after an actual persisted prefix, not before the write.");
                    CollectionAssert.AreEqual(expected: original, actual: File.ReadAllBytes(path: writer.FilePath));
                    Assert.IsFalse(condition: operation.SharedState.Quarantined);
                    writer.AfterFirstLineFlushedForTesting = null;
                }
            }

            writer.FlushForTesting();
            CollectionAssert.AreEqual(expected: new[] { "seed", "first", "second" },
                actual: AuditLogVerifier.ReadAll(filePath: writer.FilePath).Select(entry => entry.TraceId).ToArray());
            AssertVerified(path: writer.FilePath);
            writer.Dispose();
            AuditLogWriter resumed = CreateWriter(options: QuietOptions());
            resumed.Record(entry: Entry(trace: "reopened"));
            resumed.FlushForTesting();
            CollectionAssert.AreEqual(expected: new long[] { 1, 2, 3, 4 },
                actual: AuditLogVerifier.ReadAll(filePath: resumed.FilePath).Select(entry => entry.Seq).ToArray());
            AssertVerified(path: resumed.FilePath);
        }

        [Test]
        public void PartialRotationMarkerAppend_RollsBackBeforeSharedWriterRetries()
        {
            AuditLogWriter writer = CreateWriter(options: QuietOptions());
            AuditLogWriter peer = CreateWriter(options: QuietOptions());
            writer.Record(entry: Entry(trace: "seed"));
            writer.FlushForTesting();
            byte[] original = File.ReadAllBytes(path: writer.FilePath);
            writer.AfterFirstLineFlushedForTesting = () => throw new IOException(message: "Partial marker fault.");
            Assert.Catch(() => writer.RotateForTesting());
            CollectionAssert.AreEqual(expected: original, actual: File.ReadAllBytes(path: writer.FilePath));
            writer.AfterFirstLineFlushedForTesting = null;
            peer.RotateForTesting();
            peer.Record(entry: Entry(trace: "after-rotation"));
            peer.FlushForTesting();
            string rotated = Path.Combine(path1: _folder, path2: "audit_0001.jsonl");
            Assert.AreEqual(expected: 1, actual: AuditLogVerifier.ReadAll(filePath: rotated)
                .Count(entry => entry.Kind == AuditEntryKind.RotationMarker));
            AuditVerifyResult result =
                AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[] { rotated, peer.FilePath });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

        [Test]
        public void RollbackFailure_QuarantinesPeersAndNewWriters_UntilExactVerifiedRepair()
        {
            int baseline = AuditPathStateRegistry.Count;
            AuditLogWriter writer = CreateWriter(options: QuietOptions());
            AuditLogWriter peer = CreateWriter(options: QuietOptions());
            writer.Record(entry: Entry(trace: "seed"));
            writer.FlushForTesting();
            byte[] original = RememberOriginalBytes(writer: writer);
            int appendFaults = 0;
            writer.AfterFirstLineFlushedForTesting = () =>
            {
                Interlocked.Increment(location: ref appendFaults);
                throw new IOException(message: "Partial append fault.");
            };
            writer.BeforeRollbackForTesting = () => throw new IOException(message: "Rollback fault.");
            writer.Record(entry: Entry(trace: "first"));
            writer.Record(entry: Entry(trace: "second"));
            writer.FlushForTesting(drainDiagnostics: false);
            byte[] partial = File.ReadAllBytes(path: writer.FilePath);
            Assert.Greater(arg1: partial.Length, arg2: original.Length);
            peer.Record(entry: Entry(trace: "peer"));
            peer.FlushForTesting(drainDiagnostics: false);
            writer.FlushForTesting(drainDiagnostics: false);
            Assert.Catch<InvalidOperationException>(() => peer.RotateForTesting());
            Assert.Catch<InvalidOperationException>(() => new AuditLogWriter(folder: _folder, options: QuietOptions()));
            CollectionAssert.AreEqual(expected: partial, actual: File.ReadAllBytes(path: writer.FilePath));
            Assert.AreEqual(expected: 1, actual: appendFaults,
                message: "Quarantine must prevent further append attempts.");
            Assert.AreEqual(expected: baseline + 1, actual: AuditPathStateRegistry.Count);

#if !UNITY_WEBGL
            bool recoveredOnWorker = false;
            string workerError = "";
            Assert.IsTrue(Task.Run(() => recoveredOnWorker =
 AuditLogWriter.TryRecoverQuarantinedPath(_folder, out workerError))
                .Wait(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(recoveredOnWorker);
            StringAssert.Contains("main thread", workerError);
            CollectionAssert.AreEqual(partial, File.ReadAllBytes(writer.FilePath));
#endif

            Assert.IsFalse(
                condition: AuditLogWriter.TryRecoverQuarantinedPath(folder: _folder, error: out string lengthError));
            StringAssert.Contains(expected: "Partial append fault.", actual: lengthError);
            StringAssert.Contains(expected: "Rollback fault.", actual: lengthError);
            CollectionAssert.AreEqual(expected: partial, actual: File.ReadAllBytes(path: writer.FilePath));

            byte[] corrupt = (byte[])original.Clone();
            int seedOffset = Encoding.UTF8.GetString(bytes: corrupt)
                .IndexOf(value: "seed", comparisonType: StringComparison.Ordinal);
            Assert.GreaterOrEqual(arg1: seedOffset, arg2: 0);
            corrupt[seedOffset] = (byte)'f';
            File.WriteAllBytes(path: writer.FilePath, bytes: corrupt);
            Assert.IsFalse(
                condition: AuditLogWriter.TryRecoverQuarantinedPath(folder: _folder, error: out string corruptError));
            StringAssert.Contains(expected: "verification failed", actual: corruptError);
            CollectionAssert.AreEqual(expected: corrupt, actual: File.ReadAllBytes(path: writer.FilePath));

            byte[] alternate = AlternateValidSeed(originalBytes: original);
            Assert.AreEqual(expected: original.Length, actual: alternate.Length);
            File.WriteAllBytes(path: writer.FilePath, bytes: alternate);
            AssertVerified(path: writer.FilePath);
            Assert.IsFalse(
                condition: AuditLogWriter.TryRecoverQuarantinedPath(folder: _folder, error: out string headError));
            StringAssert.Contains(expected: "saved pre-append sequence and hash", actual: headError);
            CollectionAssert.AreEqual(expected: alternate, actual: File.ReadAllBytes(path: writer.FilePath));

            File.WriteAllBytes(path: writer.FilePath, bytes: original);
            writer.AfterFirstLineFlushedForTesting = null;
            writer.BeforeRollbackForTesting = null;
            using (AuditPathStateRegistry.Lease operation =
                   AuditPathStateRegistry.TryAcquireExisting(path: writer.FilePath))
            {
                lock (operation.SharedState.Gate)
                {
                    Assert.IsTrue(
                        condition: AuditLogWriter.TryRecoverQuarantinedPath(folder: _folder, error: out string error),
                        message: error);
                    CollectionAssert.AreEqual(expected: original, actual: File.ReadAllBytes(path: writer.FilePath));
                }
            }

            writer.FlushForTesting();
            peer.FlushForTesting();
            AuditLogWriter replacement = CreateWriter(options: QuietOptions());
            replacement.Record(entry: Entry(trace: "replacement"));
            replacement.FlushForTesting();
            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: writer.FilePath);
            CollectionAssert.AreEquivalent(expected: new[] { "seed", "first", "second", "peer", "replacement" },
                actual: entries.Select(entry => entry.TraceId).ToArray());
            Assert.Less(arg1: entries.FindIndex(entry => entry.TraceId == "first"),
                arg2: entries.FindIndex(entry => entry.TraceId == "second"));
            CollectionAssert.AreEqual(expected: new long[] { 1, 2, 3, 4, 5 },
                actual: entries.Select(entry => entry.Seq).ToArray());
            AssertVerified(path: writer.FilePath);
        }

        [Test]
        public void QuarantineAfterLastOwner_IsRetainedWithinValidatedProcessCapacity()
        {
            int baseline = AuditPathStateRegistry.Count;
            int previousCapacity = AuditLogWriter.SharedPathCapacity;
            AuditLogWriter.SharedPathCapacity = baseline + 2;
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    string folder = Path.Combine(path1: _folder, path2: "quarantine-" + i);
                    AuditLogWriter writer = new(folder: folder, options: QuietOptions());
                    _writers.Add(item: writer);
                    RememberOriginalBytes(writer: writer);
                    writer.AfterFirstLineFlushedForTesting =
                        () => throw new IOException(message: "Partial append fault.");
                    writer.BeforeRollbackForTesting = () => throw new IOException(message: "Rollback fault.");
                    writer.Record(entry: Entry(trace: "quarantined"));
                    writer.FlushForTesting(drainDiagnostics: false);
                    writer.Dispose();
                    Assert.Catch<InvalidOperationException>(() =>
                        new AuditLogWriter(folder: folder, options: QuietOptions()));
                }

                Assert.AreEqual(expected: baseline + 2, actual: AuditPathStateRegistry.Count);
                Assert.Throws<ArgumentOutOfRangeException>(() => AuditLogWriter.SharedPathCapacity = 0);
                Assert.Throws<InvalidOperationException>(() => AuditLogWriter.SharedPathCapacity = baseline + 1);
                string overflowFolder = Path.Combine(path1: _folder, path2: "over-capacity");
                Assert.Throws<InvalidOperationException>(() =>
                    new AuditLogWriter(folder: overflowFolder, options: QuietOptions()));
                Assert.IsFalse(condition: Directory.Exists(path: overflowFolder));
                Assert.AreEqual(expected: baseline + 2, actual: AuditPathStateRegistry.Count);
                RestoreRememberedQuarantines();
                Assert.AreEqual(expected: baseline, actual: AuditPathStateRegistry.Count);
            }
            finally
            {
                foreach (AuditLogWriter writer in _writers) writer.Dispose();

                RestoreRememberedQuarantines();
                AuditLogWriter.SharedPathCapacity = previousCapacity;
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void PersistenceArmingRefusalAfterCommit_DoesNotReplayAppendOrRotation(bool throwOnCheck)
        {
            AuditLogWriter writer = CreateWriter(options: QuietOptions());
            writer.PersistenceArmedForTesting = () =>
            {
                if (throwOnCheck) throw new IOException(message: "Persistence check fault.");

                return false;
            };
            writer.Record(entry: Entry(trace: "first"));
            writer.Record(entry: Entry(trace: "second"));
            writer.FlushForTesting(drainDiagnostics: false);
            writer.FlushForTesting(drainDiagnostics: false);
            writer.RotateForTesting();
            writer.Record(entry: Entry(trace: "third"));
            writer.FlushForTesting(drainDiagnostics: false);
            writer.FlushForTesting(drainDiagnostics: false);
            Assert.Greater(arg1: writer.PendingDiagnosticCount, arg2: 0);
            string rotated = Path.Combine(path1: _folder, path2: "audit_0001.jsonl");
            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: rotated);
            entries.AddRange(collection: AuditLogVerifier.ReadAll(filePath: writer.FilePath));
            CollectionAssert.AreEqual(expected: new[] { "first", "second", "third" },
                actual: entries.Where(entry => entry.Kind == AuditEntryKind.ToolCall)
                    .Select(entry => entry.TraceId).ToArray());
            AuditVerifyResult result =
                AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[] { rotated, writer.FilePath });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            writer.Dispose();
            AuditLogWriter resumed = CreateWriter(options: QuietOptions());
            resumed.Record(entry: Entry(trace: "fourth"));
            resumed.FlushForTesting();
            CollectionAssert.AreEqual(expected: new long[] { 0, 1, 2 },
                actual: AuditLogVerifier.ReadAll(filePath: resumed.FilePath).Select(entry => entry.Seq).ToArray());
            AssertVerified(path: resumed.FilePath);
        }

        [TestCase(arg: "DiagnosticQueueCapacity")]
        [TestCase(arg: "MaxDiagnosticsPerPump")]
        [TestCase(arg: "MaxFileSizeBytes")]
        [TestCase(arg: "MaxRetainedRotatedFiles")]
        public void NonpositiveOptions_RejectBeforeRetainingPath(string property)
        {
            int baseline = AuditPathStateRegistry.Count;
            AuditLogWriterOptions options = QuietOptions();
            switch (property)
            {
                case "DiagnosticQueueCapacity": options.DiagnosticQueueCapacity = 0; break;
                case "MaxDiagnosticsPerPump": options.MaxDiagnosticsPerPump = 0; break;
                case "MaxFileSizeBytes": options.MaxFileSizeBytes = 0; break;
                case "MaxRetainedRotatedFiles": options.MaxRetainedRotatedFiles = 0; break;
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => new AuditLogWriter(folder: _folder, options: options));
            Assert.AreEqual(expected: baseline, actual: AuditPathStateRegistry.Count);
        }

        [Test]
        public void RepeatedAppendFaults_BoundDiagnosticsAndRetainEntriesForRecovery()
        {
            List<string> delivered = new();
            AuditLogWriterOptions options = QuietOptions();
            options.DiagnosticQueueCapacity = 3;
            options.MaxDiagnosticsPerPump = 2;
            options.DiagnosticSink = (level, message) => delivered.Add(item: message);
            AuditLogWriter writer = CreateWriter(options: options);
            int failures = 0;
            writer.SimulateWriteFailureForTesting = () =>
            {
                Interlocked.Increment(location: ref failures);
                return true;
            };
            writer.Record(entry: Entry(trace: "first"));
            writer.Record(entry: Entry(trace: "second"));
            for (int i = 0; i < 64; i++) writer.FlushForTesting(drainDiagnostics: false);

            writer.SimulateWriteFailureForTesting = null;
            writer.FlushForTesting(drainDiagnostics: false);
            Assert.AreEqual(expected: 3, actual: writer.PendingDiagnosticCount);
            Assert.AreEqual(expected: failures - 3, actual: writer.DroppedDiagnosticCount);
            Assert.IsEmpty(collection: delivered, message: "File flushing must only enqueue diagnostics.");

            Assert.IsTrue(condition: writer.DiagnosticPumpForTesting.MoveNext());
            Assert.AreEqual(expected: 2, actual: delivered.Count);
            Assert.AreEqual(expected: 1, actual: writer.PendingDiagnosticCount);
            writer.DiagnosticPumpForTesting.MoveNext();
            Assert.AreEqual(expected: 3, actual: delivered.Count);
            Assert.AreEqual(expected: 0, actual: writer.PendingDiagnosticCount);
            CollectionAssert.AreEqual(expected: new[] { "first", "second" },
                actual: AuditLogVerifier.ReadAll(filePath: writer.FilePath).Select(entry => entry.TraceId).ToArray());
            AssertVerified(path: writer.FilePath);
        }

        [Test]
        public void DiagnosticOverflow_DropsOldestAndReentrantDrainHonorsTickBudget()
        {
            List<string> delivered = new();
            AuditDiagnosticBuffer buffer = null;
            AuditLogWriterOptions options = QuietOptions();
            options.DiagnosticQueueCapacity = 3;
            options.MaxDiagnosticsPerPump = 2;
            options.DiagnosticSink = (level, message) =>
            {
                delivered.Add(item: message);
                if (message == "second")
                {
                    buffer.Enqueue(level: LogType.Warning, message: "reentrant");
                    buffer.Drain();
                }
            };
            buffer = new AuditDiagnosticBuffer(options: options);
            buffer.Enqueue(level: LogType.Warning, message: "first");
            buffer.Enqueue(level: LogType.Warning, message: "second");
            buffer.Enqueue(level: LogType.Warning, message: "third");
            buffer.Enqueue(level: LogType.Warning, message: "fourth");
            buffer.Drain();

            CollectionAssert.AreEqual(expected: new[] { "second", "third" }, actual: delivered);
            Assert.AreEqual(expected: 1, actual: buffer.DroppedCount);
            Assert.AreEqual(expected: 2, actual: buffer.Count);
            buffer.Drain();
            CollectionAssert.AreEqual(expected: new[] { "second", "third", "fourth", "reentrant" }, actual: delivered);
            buffer.Close();
        }

        [UnityTest]
        public IEnumerator PendingDiagnostics_AreDeliveredByOwnedPlayerLoopOnMainThread()
        {
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            List<int> callbackThreads = new();
            AuditLogWriterOptions options = QuietOptions();
            options.DiagnosticSink =
                (level, message) => callbackThreads.Add(item: Thread.CurrentThread.ManagedThreadId);
            AuditLogWriter writer = CreateWriter(options: options);
            writer.SimulateWriteFailureForTesting = () => true;
            writer.Record(entry: Entry(trace: "pump"));
            writer.FlushForTesting(drainDiagnostics: false);
            writer.SimulateWriteFailureForTesting = null;
            writer.FlushForTesting(drainDiagnostics: false);

            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(value: 3);
            while (callbackThreads.Count == 0 && DateTime.UtcNow < deadline) yield return null;

            Assert.IsNotEmpty(collection: callbackThreads,
                message: "The registered production pump must deliver without a test drain.");
            Assert.IsTrue(condition: callbackThreads.All(thread => thread == mainThread));
            writer.Dispose();
            Assert.IsFalse(condition: writer.DiagnosticPumpForTesting.MoveNext());
        }

        [Test]
        public void ThrowingSink_DisposeIsBoundedAndAccountsUndeliveredDiagnostics()
        {
            int baseline = AuditPathStateRegistry.Count;
            AuditLogWriterOptions options = QuietOptions();
            options.DiagnosticQueueCapacity = 8;
            options.MaxDiagnosticsPerPump = 2;
            options.DiagnosticSink = (level, message) =>
                throw new InvalidOperationException(message: "Rejected diagnostic.");
            AuditLogWriter writer = CreateWriter(options: options);
            int failures = 0;
            writer.SimulateWriteFailureForTesting = () =>
            {
                Interlocked.Increment(location: ref failures);
                return true;
            };
            writer.Record(entry: Entry(trace: "throwing-sink"));
            for (int i = 0; i < 6; i++) writer.FlushForTesting(drainDiagnostics: false);

            writer.SimulateWriteFailureForTesting = null;
            writer.FlushForTesting(drainDiagnostics: false);
            Assert.DoesNotThrow(code: writer.Dispose);
            Assert.AreEqual(expected: 2, actual: writer.DiagnosticDeliveryFailureCount);
            Assert.AreEqual(expected: failures - 2, actual: writer.DroppedDiagnosticCount);
            Assert.AreEqual(expected: 0, actual: writer.PendingDiagnosticCount);
            Assert.IsFalse(condition: writer.DiagnosticPumpForTesting.IsAttached);
            Assert.AreEqual(expected: baseline, actual: AuditPathStateRegistry.Count);
            Assert.DoesNotThrow(code: writer.Dispose);
        }

        [Test]
        public void SinkReenteringDisposeAndThrowing_DetachesPumpAndReleasesPath()
        {
            int baseline = AuditPathStateRegistry.Count;
            int deliveries = 0;
            AuditLogWriter writer = null;
            AuditLogWriterOptions options = QuietOptions();
            options.DiagnosticSink = (level, message) =>
            {
                deliveries++;
                writer.Dispose();
                throw new InvalidOperationException(message: "Rejected after disposal.");
            };
            writer = CreateWriter(options: options);
            writer.SimulateWriteFailureForTesting = () => true;
            writer.Record(entry: Entry(trace: "reentrant-sink"));
            writer.FlushForTesting(drainDiagnostics: false);
            writer.SimulateWriteFailureForTesting = null;
            writer.FlushForTesting(drainDiagnostics: false);

            Assert.IsFalse(condition: writer.DiagnosticPumpForTesting.MoveNext());
            Assert.AreEqual(expected: 1, actual: deliveries);
            Assert.AreEqual(expected: 1, actual: writer.DiagnosticDeliveryFailureCount);
            Assert.AreEqual(expected: 0, actual: writer.PendingDiagnosticCount);
            Assert.AreEqual(expected: baseline, actual: AuditPathStateRegistry.Count);
            Assert.IsFalse(condition: writer.DiagnosticPumpForTesting.MoveNext());
            Assert.AreEqual(expected: 1, actual: deliveries);

            AuditLogWriterOptions replacementOptions = QuietOptions();
            replacementOptions.MaxRetainedRotatedFiles = 1;
            AuditLogWriter replacement = CreateWriter(options: replacementOptions);
            replacement.Record(entry: Entry(trace: "replacement"));
            replacement.FlushForTesting();
            AssertVerified(path: replacement.FilePath);
        }

        [Test]
        public void ConflictingSharedStorageLimits_RejectWithoutRetainingAnotherOwner()
        {
            int baseline = AuditPathStateRegistry.Count;
            AuditLogWriter first = CreateWriter(options: QuietOptions());
            AuditLogWriterOptions incompatible = QuietOptions();
            incompatible.MaxRetainedRotatedFiles = 1;
            Assert.Throws<InvalidOperationException>(() => new AuditLogWriter(folder: _folder, options: incompatible));
            Assert.AreEqual(expected: baseline + 1, actual: AuditPathStateRegistry.Count);
            first.Record(entry: Entry(trace: "still-usable"));
            first.FlushForTesting();
            first.Dispose();
            Assert.AreEqual(expected: baseline, actual: AuditPathStateRegistry.Count);
        }

        [Test]
        public void Rotation_PrunesOnlyOwnedFilesAndContinuesSequenceAcrossRestart()
        {
            string[] unrelatedNames =
            {
                "audit_1.jsonl", "audit_00001.jsonl", "audit_-001.jsonl", "audit_0000.jsonl",
                "audit_0001.jsonl.backup", "AUDIT_0500.JSONL", "audit_0042.jsonl"
            };
            foreach (string name in unrelatedNames)
                File.WriteAllText(path: Path.Combine(path1: _folder, path2: name),
                    contents: "Unrelated bytes: " + name);

            string reservedDirectory = Path.Combine(path1: _folder, path2: "audit_0043.jsonl");
            Directory.CreateDirectory(path: reservedDirectory);
            string nestedFile = Path.Combine(path1: reservedDirectory, path2: "audit_0001.jsonl");
            File.WriteAllText(path: nestedFile, contents: "Nested unrelated bytes.");

            AuditLogWriterOptions options = QuietOptions();
            options.MaxRetainedRotatedFiles = 2;
            AuditLogWriter writer = CreateWriter(options: options);
            for (int i = 0; i < 5; i++)
            {
                writer.Record(entry: Entry(trace: "rotation-" + i));
                writer.FlushForTesting();
                writer.RotateForTesting();
            }

            Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0044.jsonl")));
            Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0045.jsonl")));
            Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0046.jsonl")));
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0047.jsonl")));
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0048.jsonl")));
            writer.Record(entry: Entry(trace: "before-restart"));
            writer.FlushForTesting();
            writer.Dispose();

            AuditLogWriter resumed = CreateWriter(options: options);
            resumed.Record(entry: Entry(trace: "after-restart"));
            resumed.FlushForTesting();
            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: resumed.FilePath);
            CollectionAssert.AreEqual(expected: new long[] { 0, 1, 2 },
                actual: entries.Select(entry => entry.Seq).ToArray(),
                message: "Resume must use the stored tail sequence, excluding the anchor from line-count arithmetic.");
            resumed.RotateForTesting();
            Assert.IsFalse(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0047.jsonl")));
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: _folder, path2: "audit_0049.jsonl")));
            AuditVerifyResult result = AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[]
            {
                Path.Combine(path1: _folder, path2: "audit_0048.jsonl"),
                Path.Combine(path1: _folder, path2: "audit_0049.jsonl"), resumed.FilePath
            });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            foreach (string name in unrelatedNames)
                Assert.AreEqual(expected: "Unrelated bytes: " + name,
                    actual: File.ReadAllText(path: Path.Combine(path1: _folder, path2: name)));

            Assert.AreEqual(expected: "Nested unrelated bytes.", actual: File.ReadAllText(path: nestedFile));
        }

        [Test]
        public void ConfiguredFileSize_RotatesBeforeNextNonemptyFlush()
        {
            AuditLogWriterOptions options = QuietOptions();
            options.MaxFileSizeBytes = 1;
            AuditLogWriter writer = CreateWriter(options: options);
            writer.Record(entry: Entry(trace: "first"));
            writer.FlushForTesting();
            writer.Record(entry: Entry(trace: "second"));
            writer.FlushForTesting();
            string rotatedPath = Path.Combine(path1: _folder, path2: "audit_0001.jsonl");
            Assert.IsTrue(condition: File.Exists(path: rotatedPath));
            AuditVerifyResult result =
                AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[]
                    { rotatedPath, writer.FilePath });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: "second",
                actual: AuditLogVerifier.ReadAll(filePath: writer.FilePath).Last().TraceId);
        }

        [Test]
        public void SharedPathRotation_UpdatesBothWritersAndPreservesCrossFileLink()
        {
            AuditLogWriterOptions options = QuietOptions();
            options.MaxRetainedRotatedFiles = 1;
            AuditLogWriter first = CreateWriter(options: options);
            AuditLogWriter second = CreateWriter(options: options);
            first.Record(entry: Entry(trace: "before-rotation"));
            first.FlushForTesting();
            second.RotateForTesting();
            second.Record(entry: Entry(trace: "second-after-rotation"));
            second.FlushForTesting();
            first.Record(entry: Entry(trace: "first-after-rotation"));
            first.FlushForTesting();
            CollectionAssert.AreEqual(expected: new long[] { 0, 1, 2 },
                actual: AuditLogVerifier.ReadAll(filePath: first.FilePath).Select(entry => entry.Seq).ToArray());
            AuditVerifyResult result = AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[]
            {
                Path.Combine(path1: _folder, path2: "audit_0001.jsonl"), first.FilePath
            });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

        [Test]
        public void RotationReplacementFailure_SharedWriterRetriesOneMarkerAndRequeuesBatch()
        {
            AuditLogWriter first = CreateWriter(options: QuietOptions());
            AuditLogWriter second = CreateWriter(options: QuietOptions());
            first.Record(entry: Entry(trace: "before-failed-rotation"));
            first.FlushForTesting();
            string blockedAnchor = first.FilePath + ".rotation.tmp";
            Directory.CreateDirectory(path: blockedAnchor);
            Assert.Catch(() => first.RotateForTesting());
            second.Record(entry: Entry(trace: "after-failed-rotation"));
            second.FlushForTesting(drainDiagnostics: false);
            Assert.AreEqual(expected: 1, actual: AuditLogVerifier.ReadAll(filePath: first.FilePath)
                .Count(entry => entry.Kind == AuditEntryKind.RotationMarker));
            Directory.Delete(path: blockedAnchor);
            second.FlushForTesting();
            first.Record(entry: Entry(trace: "after-recovery"));
            first.FlushForTesting();

            string rotated = Path.Combine(path1: _folder, path2: "audit_0001.jsonl");
            Assert.AreEqual(expected: 1, actual: AuditLogVerifier.ReadAll(filePath: rotated)
                .Count(entry => entry.Kind == AuditEntryKind.RotationMarker));
            CollectionAssert.AreEqual(expected: new[] { "after-failed-rotation", "after-recovery" },
                actual: AuditLogVerifier.ReadAll(filePath: first.FilePath)
                    .Where(entry => entry.Kind == AuditEntryKind.ToolCall)
                    .Select(entry => entry.TraceId).ToArray());
            AuditVerifyResult result =
                AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[] { rotated, first.FilePath });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

        [Test]
        public void RestartAfterRotationReplacementFailure_ReusesPersistedMarker()
        {
            AuditLogWriter first = CreateWriter(options: QuietOptions());
            first.Record(entry: Entry(trace: "before-restart"));
            first.FlushForTesting();
            string blockedAnchor = first.FilePath + ".rotation.tmp";
            Directory.CreateDirectory(path: blockedAnchor);
            Assert.Catch(() => first.RotateForTesting());
            first.Dispose();
            Directory.Delete(path: blockedAnchor);

            AuditLogWriter resumed = CreateWriter(options: QuietOptions());
            resumed.Record(entry: Entry(trace: "after-restart"));
            resumed.FlushForTesting();
            string rotated = Path.Combine(path1: _folder, path2: "audit_0001.jsonl");
            Assert.AreEqual(expected: 1, actual: AuditLogVerifier.ReadAll(filePath: rotated)
                .Count(entry => entry.Kind == AuditEntryKind.RotationMarker));
            CollectionAssert.AreEqual(expected: new long[] { 0, 1 },
                actual: AuditLogVerifier.ReadAll(filePath: resumed.FilePath).Select(entry => entry.Seq).ToArray());
            AuditVerifyResult result =
                AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[] { rotated, resumed.FilePath });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

#if !UNITY_WEBGL
        [Test]
        public void OffMainThreadFlushPumpAndDispose_NeverInvokeDiagnosticSink()
        {
            int callbacks = 0;
            AuditLogWriterOptions options = QuietOptions();
            options.DiagnosticSink = (level, message) => Interlocked.Increment(ref callbacks);
            AuditLogWriter writer = CreateWriter(options);
            writer.SimulateWriteFailureForTesting = () => true;
            writer.Record(Entry("background"));
            Assert.IsTrue(Task.Run(writer.FlushForTesting).Wait(TimeSpan.FromSeconds(5)));
            writer.SimulateWriteFailureForTesting = null;
            Assert.IsTrue(Task.Run(() => writer.FlushForTesting(false)).Wait(TimeSpan.FromSeconds(5)));
            Assert.Greater(writer.PendingDiagnosticCount, 0);
            Assert.IsTrue(Task.Run(() => writer.DiagnosticPumpForTesting.MoveNext()).Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, callbacks);
            Assert.IsTrue(Task.Run(writer.Dispose).Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, callbacks);
            Assert.Greater(writer.DroppedDiagnosticCount, 0);
            Assert.AreEqual(0, writer.PendingDiagnosticCount);
            Assert.IsFalse(writer.DiagnosticPumpForTesting.IsAttached);
        }

        [Test]
        public void CanonicalPathWriters_ConcurrentFlushAndOwnerRetirement_PreserveOneChain()
        {
            int baseline = AuditPathStateRegistry.Count;
            AuditLogWriter first = CreateWriter(QuietOptions());
            string alias = Path.Combine(_folder, "alias", "..");
            AuditLogWriter second = new(alias, QuietOptions());
            _writers.Add(second);
            Assert.AreEqual(baseline + 1, AuditPathStateRegistry.Count);
            for (int i = 0; i < 100; i++)
            {
                first.Record(Entry("first-" + i));
                second.Record(Entry("second-" + i));
            }

            Task.WaitAll(Task.Run(() => first.FlushForTesting(false)),
                Task.Run(() => second.FlushForTesting(false)));
            first.Dispose();
            second.Record(Entry("after-owner-retired"));
            second.FlushForTesting();
            List<AuditEntry> entries = AuditLogVerifier.ReadAll(second.FilePath);
            Assert.AreEqual(201, entries.Count);
            CollectionAssert.AreEqual(Enumerable.Range(1, 201).Select(value => (long)value).ToArray(),
                entries.Select(entry => entry.Seq).ToArray());
            Assert.AreEqual(201, entries.Select(entry => entry.TraceId).Distinct().Count());
            AssertVerified(second.FilePath);
            second.Dispose();
            Assert.AreEqual(baseline, AuditPathStateRegistry.Count);
        }

        [Test]
        public void PathRegistry_RetainsQueuedWaiterAfterOwnerReleaseAndReclaimsAfterLastOperation()
        {
            int baseline = AuditPathStateRegistry.Count;
            string path = Path.Combine(_folder, "audit.jsonl");
            AuditPathStateRegistry.Lease owner = AuditPathStateRegistry.Acquire(path, 1024, 2);
            AuditPathStateRegistry.State state = owner.SharedState;
            AuditPathStateRegistry.Lease operation = owner.Retain();
            using ManualResetEventSlim waiting = new();
            using ManualResetEventSlim entered = new();
            Task waiter = null;
            Monitor.Enter(state.Gate);
            try
            {
                waiter = Task.Run(() =>
                {
                    using (operation)
                    {
                        waiting.Set();
                        lock (state.Gate)
                        {
                            entered.Set();
                        }
                    }
                });
                Assert.IsTrue(waiting.Wait(TimeSpan.FromSeconds(2)));
                owner.Dispose();
                using AuditPathStateRegistry.Lease replacement = AuditPathStateRegistry.Acquire(path, 1024, 2);
                Assert.AreSame(state, replacement.SharedState,
                    "A queued operation must prevent creating a second lock for the same path.");
                Assert.IsFalse(entered.IsSet);
                Assert.AreEqual(baseline + 1, AuditPathStateRegistry.Count);
            }
            finally
            {
                Monitor.Exit(state.Gate);
                owner.Dispose();
                if (waiter != null)
                {
                    Assert.IsTrue(waiter.Wait(TimeSpan.FromSeconds(2)));
                }
                else
                {
                    operation.Dispose();
                }
            }

            Assert.IsTrue(entered.IsSet);
            Assert.AreEqual(baseline, AuditPathStateRegistry.Count);
            Assert.IsNull(owner.Retain());
        }

        [Test]
        public void DisposedWriters_KeepActiveAndWaitingAppendsOnOnePathState()
        {
            int baseline = AuditPathStateRegistry.Count;
            AuditLogWriter first = CreateWriter(QuietOptions());
            AuditLogWriter second = CreateWriter(QuietOptions());
            AuditPathStateRegistry.State state;
            using (AuditPathStateRegistry.Lease probe = AuditPathStateRegistry.Acquire(first.FilePath,
                50L * 1024 * 1024, 8))
            {
                state = probe.SharedState;
            }

            using ManualResetEventSlim appendEntered = new();
            using ManualResetEventSlim releaseAppend = new();
            using ManualResetEventSlim waiterStarted = new();
            Task firstFlush = null;
            Task secondFlush = null;
            Task[] disposals = Array.Empty<Task>();
            first.SimulateWriteFailureForTesting = () =>
            {
                appendEntered.Set();
                if (!releaseAppend.Wait(TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("The test did not release the active append.");
                }

                return false;
            };
            try
            {
                first.Record(Entry("active-append"));
                firstFlush = Task.Run(() => first.FlushForTesting(false));
                Assert.IsTrue(appendEntered.Wait(TimeSpan.FromSeconds(2)));
                second.Record(Entry("waiting-append"));
                secondFlush = Task.Run(() =>
                {
                    waiterStarted.Set();
                    second.FlushForTesting(false);
                });
                Assert.IsTrue(waiterStarted.Wait(TimeSpan.FromSeconds(2)));
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref state.Users) >= 4,
                    TimeSpan.FromSeconds(2)));
                disposals = new[] { Task.Run(first.Dispose), Task.Run(second.Dispose) };
                Assert.IsTrue(Task.WaitAll(disposals, TimeSpan.FromSeconds(4)),
                    "Disposal must not wait indefinitely for a shared-path operation.");
                Assert.AreEqual(baseline + 1, AuditPathStateRegistry.Count);
                using (AuditPathStateRegistry.Lease replacement = AuditPathStateRegistry.Acquire(first.FilePath,
                    50L * 1024 * 1024, 8))
                {
                    Assert.AreSame(state, replacement.SharedState);
                    releaseAppend.Set();
                    Assert.IsTrue(Task.WaitAll(new[] { firstFlush, secondFlush }, TimeSpan.FromSeconds(4)));
                }
            }
            finally
            {
                releaseAppend.Set();
                first.SimulateWriteFailureForTesting = null;
                Task[] pending = new[] { firstFlush, secondFlush }.Where(task => task != null)
                    .Concat(disposals).ToArray();
                if (pending.Length > 0)
                {
                    Assert.IsTrue(Task.WaitAll(pending, TimeSpan.FromSeconds(4)));
                }
            }

            CollectionAssert.AreEquivalent(new[] { "active-append", "waiting-append" },
                AuditLogVerifier.ReadAll(first.FilePath).Select(entry => entry.TraceId).ToArray());
            AssertVerified(first.FilePath);
            Assert.AreEqual(baseline, AuditPathStateRegistry.Count);
        }
#endif

        [Test]
        public void UnpairedSurrogateDiagnostic_DoesNotPoisonFlush()
        {
            AuditLogWriter writer = CreateWriter(options: QuietOptions());
            string poisonResult = "prefix" + "\ud83d" + "suffix";
            AuditEntry poison = AuditEntry.ForToolCall(seq: 0, traceId: "surrogate", actor: "actor", model: "model",
                promptHash: "prompt", toolName: "tool", args: "{}",
                policyDecision: "allowed", result: "ok", resultDetail: poisonResult, durationMs: 1);
            writer.Record(entry: poison);
            writer.Record(entry: Entry(trace: "healthy"));
            writer.FlushForTesting();
            List<AuditEntry> persisted = AuditLogVerifier.ReadAll(filePath: writer.FilePath);
            CollectionAssert.AreEqual(expected: new[] { "surrogate", "healthy" },
                actual: persisted.Select(entry => entry.TraceId).ToArray());
            Assert.IsTrue(
                condition: IsWellFormedUnicode(
                    text: persisted.First(entry => entry.TraceId == "surrogate").ResultDetail));
            AssertVerified(path: writer.FilePath);
        }

        private static bool IsWellFormedUnicode(string text)
        {
            if (text == null) return true;

            for (int index = 0; index < text.Length; index++)
            {
                if (char.IsLowSurrogate(c: text[index: index])) return false;

                if (!char.IsHighSurrogate(c: text[index: index])) continue;

                if (index + 1 >= text.Length || !char.IsLowSurrogate(c: text[index: ++index])) return false;
            }

            return true;
        }

        private AuditLogWriter CreateWriter(AuditLogWriterOptions options)
        {
            AuditLogWriter writer = new(folder: _folder, options: options);
            _writers.Add(item: writer);
            return writer;
        }

        private byte[] RememberOriginalBytes(AuditLogWriter writer)
        {
            bool existed = File.Exists(path: writer.FilePath);
            byte[] bytes = existed ? File.ReadAllBytes(path: writer.FilePath) : Array.Empty<byte>();
            _recoveryBackups.Add(item: (Path.GetDirectoryName(path: writer.FilePath), bytes, existed));
            return bytes;
        }

        private void RestoreRememberedQuarantines()
        {
            foreach ((string Folder, byte[] Bytes, bool Existed) backup in _recoveryBackups)
            {
                string path = Path.Combine(path1: backup.Folder, path2: "audit.jsonl");
                using AuditPathStateRegistry.Lease operation = AuditPathStateRegistry.TryAcquireExisting(path: path);
                if (operation == null) continue;

                lock (operation.SharedState.Gate)
                {
                    if (!operation.SharedState.Quarantined) continue;

                    if (backup.Existed)
                        File.WriteAllBytes(path: path, bytes: backup.Bytes);
                    else if (File.Exists(path: path)) File.Delete(path: path);

                    if (!AuditLogWriter.TryRecoverQuarantinedPath(folder: backup.Folder, error: out string error))
                        throw new InvalidOperationException(message: "Quarantine cleanup could not verify recovery: " +
                                                                     error);
                }
            }
        }

        private static byte[] AlternateValidSeed(byte[] originalBytes)
        {
            using StringReader reader = new(s: Encoding.UTF8.GetString(bytes: originalBytes).TrimEnd('\r', '\n'));
            using JsonTextReader json = new(reader: reader) { DateParseHandling = DateParseHandling.None };
            JObject entry = JObject.Load(reader: json);
            entry[propertyName: "TraceId"] = "fake";
            entry[propertyName: "hash"] = "";
            string preimage = entry.ToString(formatting: Formatting.None);
            entry[propertyName: "hash"] = AuditHash.Chain(prevHash: (string)entry[propertyName: "prevHash"] ?? "",
                jsonLine: preimage);
            return Encoding.UTF8.GetBytes(s: entry.ToString(formatting: Formatting.None) + Environment.NewLine);
        }

        private static AuditLogWriterOptions QuietOptions()
        {
            return new AuditLogWriterOptions { DiagnosticSink = (level, message) => { } };
        }

        private static AuditEntry Entry(string trace)
        {
            return AuditEntry.ForToolCall(seq: 0, traceId: trace, actor: "actor", model: "model", promptHash: "prompt",
                toolName: "tool", args: "{}",
                policyDecision: "allowed", result: "ok", resultDetail: "", durationMs: 1);
        }

        private static void AssertVerified(string path)
        {
            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: path);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }
    }
}
