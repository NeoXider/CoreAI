using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.Audit;
using CoreAI.Features.Audit;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode.Audit
{
    public sealed class AuditLogWriterEditModeTests
    {
        private string _testFolder;
        private AuditLogWriter _writer;

        [SetUp]
        public void SetUp()
        {
            _testFolder = Path.Combine(path1: Application.temporaryCachePath,
                path2: "AuditTests_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _testFolder);
        }

        [TearDown]
        public void TearDown()
        {
            _writer?.Dispose();
            if (Directory.Exists(path: _testFolder))
                try
                {
                    Directory.Delete(path: _testFolder, recursive: true);
                }
                catch
                {
                }
        }

        [Test]
        public void Record_QueuesEntry()
        {
            using AuditLogWriter writer = new(folder: _testFolder);
            Assert.DoesNotThrow(() =>
                writer.Record(entry: AuditEntry.ForToolCall(
                    seq: 0, traceId: "t", actor: "a", model: "m", promptHash: "ph", toolName: "test", args: "{}",
                    policyDecision: "allowed", result: "ok", resultDetail: "", durationMs: 0)));
        }

        [Test]
        public void Flush_PreservesRoleInWrittenJsonLineAndHashChain()
        {
            _writer = new AuditLogWriter(folder: _testFolder);
            _writer.Record(entry: AuditEntry.ForToolCall(
                seq: 0, traceId: "trace-role", actor: "actor", model: "model", promptHash: "prompt", toolName: "tool",
                args: "{}", policyDecision: "allowed", result: "ok", resultDetail: "", durationMs: 0,
                role: "Teacher"));
            _writer.FlushForTesting();

            string[] lines = File.ReadAllLines(path: _writer.FilePath);
            Assert.AreEqual(expected: 1, actual: lines.Length);
            Newtonsoft.Json.Linq.JObject line = Newtonsoft.Json.Linq.JObject.Parse(json: lines[0]);
            Assert.AreEqual(expected: "Teacher", actual: (string)line[propertyName: "Role"]);
            Assert.AreEqual(expected: "Teacher",
                actual: AuditLogVerifier.ReadAll(filePath: _writer.FilePath)[index: 0].Role);
            AuditVerifyResult verification = AuditLogVerifier.Verify(filePath: _writer.FilePath);
            Assert.IsTrue(condition: verification.Ok, message: verification.Error);
        }

        [Test]
        public void AuditContext_SetAndGetPromptHash()
        {
            AuditContext.SetPromptHash(traceId: "trace-1", promptHash: "hash-value");
            Assert.AreEqual(expected: "hash-value", actual: AuditContext.GetPromptHash(traceId: "trace-1"));
        }

        [Test]
        public void AuditContext_SetAndGetModel()
        {
            AuditContext.SetModel(traceId: "trace-1", model: "gpt-4");
            Assert.AreEqual(expected: "gpt-4", actual: AuditContext.GetModel(traceId: "trace-1"));
        }

        [Test]
        public void AuditContext_Cleanup_RemovesEntries()
        {
            AuditContext.SetPromptHash(traceId: "trace-1", promptHash: "hash");
            AuditContext.SetModel(traceId: "trace-1", model: "gpt-4");
            AuditContext.Cleanup(traceId: "trace-1");
            Assert.AreEqual(expected: "", actual: AuditContext.GetPromptHash(traceId: "trace-1"));
            Assert.AreEqual(expected: "", actual: AuditContext.GetModel(traceId: "trace-1"));
        }

        [Test]
        public void NullAuditLog_DoesNotThrow()
        {
            NullAuditLog log = NullAuditLog.Instance;
            Assert.DoesNotThrow(() =>
                log.Record(entry: AuditEntry.ForToolCall(seq: 0, traceId: "t", actor: "a", model: "m", promptHash: "ph",
                    toolName: "test", args: "{}", policyDecision: "allowed", result: "ok", resultDetail: "",
                    durationMs: 0)));
        }

        private static void RecordN(AuditLogWriter writer, int count)
        {
            for (int i = 0; i < count; i++)
                writer.Record(entry: AuditEntry.ForToolCall(
                    seq: 0, traceId: $"trace-{i}", actor: "creator", model: "gpt-4", promptHash: "ph",
                    toolName: "test_tool", args: $"{{\"i\":{i}}}", policyDecision: "allowed",
                    result: "ok", resultDetail: "", durationMs: i));
        }

        [Test]
        public void Burst_1000Entries_AllFlushedAndVerifyOk()
        {
            _writer = new AuditLogWriter(folder: _testFolder);
            RecordN(writer: _writer, count: 1000);
            _writer.FlushForTesting();

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: _writer.FilePath);
            Assert.AreEqual(expected: 1000, actual: entries.Count);

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: _writer.FilePath);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: 1000, actual: result.LineCount);
        }

        [Test]
        public void Dispose_WithQueuedEntries_DrainsEntireQueueToFile()
        {
            _writer = new AuditLogWriter(folder: _testFolder);
            RecordN(writer: _writer, count: 500);
            string path = _writer.FilePath;

            // No FlushForTesting() — Dispose alone must join the background worker and have it
            // drain the whole backlog, not one batch (see AuditLogWriter.WorkerLoop).
            _writer.Dispose();
            _writer = null;

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: path);
            Assert.AreEqual(expected: 500, actual: entries.Count);

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: path);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

        [Test]
        public void ConcurrentRecord_FromFourThreads_AllEntriesPresentAndChainVerifies()
        {
            _writer = new AuditLogWriter(folder: _testFolder);
            const int perThread = 250;
            const int threadCount = 4;

            Task[] tasks = new Task[threadCount];
            for (int t = 0; t < threadCount; t++)
            {
                int threadIndex = t;
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < perThread; i++)
                        _writer.Record(entry: AuditEntry.ForToolCall(
                            seq: 0, traceId: $"trace-{threadIndex}-{i}", actor: "creator", model: "gpt-4",
                            promptHash: "ph", toolName: "test_tool", args: $"{{\"i\":{i}}}",
                            policyDecision: "allowed", result: "ok", resultDetail: "", durationMs: i));
                });
            }

            Task.WaitAll(tasks: tasks);

            _writer.FlushForTesting();

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: _writer.FilePath);
            Assert.AreEqual(expected: perThread * threadCount, actual: entries.Count);

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: _writer.FilePath);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

        [Test]
        public void WriteFailure_RequeuesBatch_ChainStillVerifiesAfterRecovery()
        {
            _writer = new AuditLogWriter(folder: _testFolder);
            RecordN(writer: _writer, count: 3);

            bool failNext = true;
            _writer.SimulateWriteFailureForTesting = () =>
            {
                if (!failNext) return false;

                failNext = false;
                return true;
            };

            UnityEngine.TestTools.LogAssert.Expect(
                type: LogType.Warning,
                message: new System.Text.RegularExpressions.Regex(pattern: @"\[AuditLogWriter\] Write failed"));

            _writer.FlushForTesting(); // simulated I/O failure: must requeue, not lose or half-commit entries

            Assert.AreEqual(expected: 0, actual: AuditLogVerifier.ReadAll(filePath: _writer.FilePath).Count,
                message: "Failed write must not reach disk.");

            _writer.SimulateWriteFailureForTesting = null;
            _writer.FlushForTesting(); // retry succeeds

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: _writer.FilePath);
            Assert.AreEqual(expected: 3, actual: entries.Count,
                message: "No entries should be lost or duplicated across the retry.");

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: _writer.FilePath);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }

        [Test]
        public void BoundedQueue_DropOldest_AuditsDroppedCountMarker()
        {
            _writer = new AuditLogWriter(folder: _testFolder);

            // Enqueue well past the bounded-queue limit (10_000) without flushing, forcing drop-oldest.
            RecordN(writer: _writer, count: 10_500);
            Assert.Greater(arg1: _writer.DroppedCount, arg2: 0,
                message: "Expected the bounded queue to drop the oldest entries under sustained backlog.");

            _writer.FlushForTesting();

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: _writer.FilePath);
            Assert.IsTrue(condition: entries.Any(e => e.Kind == AuditEntryKind.QueueDropped),
                message: "Expected a QueueDropped marker entry auditing the backpressure.");

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: _writer.FilePath);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
        }
    }
}
