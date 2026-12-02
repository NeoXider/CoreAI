using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreAI.Audit;
using CoreAI.Features.Audit;
using CoreAI.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode.Audit
{
    public sealed class AuditLogVerifierEditModeTests
    {
        private string _testFolder;

        private sealed class CapturingLog : ILog
        {
            private readonly System.Text.StringBuilder _warnings = new();
            public string Warnings => _warnings.ToString();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                _warnings.AppendLine(value: message);
            }

            public void Error(string message, string tag = null)
            {
            }
        }

        [SetUp]
        public void SetUp()
        {
            _testFolder = Path.Combine(path1: Application.temporaryCachePath,
                path2: "AuditVerifierTests_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _testFolder);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _testFolder))
                try
                {
                    Directory.Delete(path: _testFolder, recursive: true);
                }
                catch
                {
                }
        }

        private static void WriteEntries(AuditLogWriter writer, int count)
        {
            for (int i = 0; i < count; i++)
                writer.Record(entry: AuditEntry.ForToolCall(
                    seq: 0,
                    traceId: $"trace-{i}",
                    actor: "creator",
                    model: "gpt-4",
                    promptHash: "ph",
                    toolName: "test_tool",
                    args: $"{{\"i\":{i}}}",
                    policyDecision: "allowed",
                    result: "ok",
                    resultDetail: "",
                    durationMs: i));

            writer.FlushForTesting();
        }

        [Test]
        public void Verify_FreshlyWrittenChain_IsOk()
        {
            using AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 5);

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: writer.FilePath);

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: 5, actual: result.LineCount);
            Assert.AreEqual(expected: -1, actual: result.FirstBrokenSeq);
        }

        [Test]
        public void ReadAll_ReturnsAllWrittenEntries()
        {
            using AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 5);

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: writer.FilePath);

            Assert.AreEqual(expected: 5, actual: entries.Count);
        }

        [Test]
        public void Verify_TamperedMiddleLine_ReportsFirstBrokenSeq()
        {
            AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 5);
            string filePath = writer.FilePath;
            writer.Dispose();

            string[] lines = File.ReadAllLines(path: filePath);
            JObject tampered = JObject.Parse(json: lines[2]);
            long tamperedSeq = tampered[propertyName: "Seq"].Value<long>();
            tampered[propertyName: "Args"] = "{\"i\":\"tampered\"}";
            lines[2] = tampered.ToString(formatting: Formatting.None);
            File.WriteAllLines(path: filePath, contents: lines);

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: filePath);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: tamperedSeq, actual: result.FirstBrokenSeq);
        }

        [Test]
        public void Verify_ReorderedLines_DetectsBreak()
        {
            // WHY: pins the guarantee the plain SHA-256 chain actually provides — accidental
            // corruption AND ordering. Swapping two otherwise-valid lines must break verification.
            AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 5);
            string filePath = writer.FilePath;
            writer.Dispose();

            string[] lines = File.ReadAllLines(path: filePath);
            (lines[1], lines[2]) = (lines[2], lines[1]);
            File.WriteAllLines(path: filePath, contents: lines);

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: filePath);

            Assert.IsFalse(condition: result.Ok, message: "Reordered lines should break the chain.");
        }

        [Test]
        public void Verify_HmacChain_PassesWithRightKey_FailsWithWrongKey()
        {
            const string key = "host-session-secret";
            string filePath = Path.Combine(path1: _testFolder, path2: "keyed.jsonl");
            WriteHmacChain(filePath: filePath, key: key, count: 4);

            AuditVerifyResult right = AuditLogVerifier.Verify(filePath: filePath, hmacKey: key);
            Assert.IsTrue(condition: right.Ok, message: right.Error);
            Assert.AreEqual(expected: 4, actual: right.LineCount);

            AuditVerifyResult wrong = AuditLogVerifier.Verify(filePath: filePath, hmacKey: "attacker-guess");
            Assert.IsFalse(condition: wrong.Ok, message: "A wrong HMAC key must fail verification.");

            // WHY: the keyed file must NOT verify as a plain (unkeyed) chain either — otherwise the
            // key would add nothing over the recomputable SHA-256 path.
            AuditVerifyResult unkeyed = AuditLogVerifier.Verify(filePath: filePath);
            Assert.IsFalse(condition: unkeyed.Ok, message: "An HMAC chain must not verify as a plain SHA-256 chain.");
        }

        private static void WriteHmacChain(string filePath, string key, int count)
        {
            string prev = "";
            List<string> lines = new();
            DateTime ts = new(year: 2026, month: 1, day: 1, hour: 0, minute: 0, second: 0, kind: DateTimeKind.Utc);
            for (int i = 0; i < count; i++)
            {
                AuditEntry entry = new(
                    seq: i + 1,
                    kind: AuditEntryKind.ToolCall,
                    traceId: $"trace-{i}",
                    actor: "creator",
                    model: "gpt-4",
                    promptHash: "ph",
                    toolName: "test_tool",
                    args: $"{{\"i\":{i}}}",
                    policyDecision: "allowed",
                    result: "ok",
                    resultDetail: "",
                    durationMs: i,
                    worldDiff: "",
                    rollbackHandle: "",
                    prevHash: prev,
                    hash: "",
                    sourceTag: "",
                    ts: ts);

                // Canonicalize exactly as AuditLogVerifier does (JObject round-trip, hash blanked).
                JObject obj = JObject.Parse(json: JsonConvert.SerializeObject(value: entry));
                obj[propertyName: "hash"] = "";
                string preimage = obj.ToString(formatting: Formatting.None);
                string hash = AuditHash.HmacChain(key: key, prevHash: prev, jsonLine: preimage);
                obj[propertyName: "hash"] = hash;
                lines.Add(item: obj.ToString(formatting: Formatting.None));
                prev = hash;
            }

            File.WriteAllLines(path: filePath, contents: lines);
        }

        [Test]
        public void ResumeChain_TruncatedTailLine_AppendsChainResetMarker_AndVerifyDetectsBreak()
        {
            AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 3);
            string filePath = writer.FilePath;
            writer.Dispose();

            // Simulate a crash mid-write: cut the last line in half, no trailing newline.
            string content = File.ReadAllText(path: filePath);
            int lastNewline = content.TrimEnd(trimChar: '\n').LastIndexOf(value: '\n');
            string head = content.Substring(startIndex: 0, length: lastNewline + 1);
            string tail = content.Substring(startIndex: lastNewline + 1);
            string truncatedTail = tail.Substring(startIndex: 0, length: tail.Length / 2);
            File.WriteAllText(path: filePath, contents: head + truncatedTail);

            // The resume path INTENTIONALLY logs an error when the tail is corrupt (that is the
            // audited chain-reset behavior under test) — declare it so LogAssert doesn't fail the test.
            UnityEngine.TestTools.LogAssert.Expect(
                type: LogType.Error,
                message: new System.Text.RegularExpressions.Regex(
                    pattern: @"\[AuditLogWriter\] Audit log tail line is corrupt"));

            using (AuditLogWriter resumed = new(folder: _testFolder))
            {
                // ResumeChain() already flushed the marker synchronously; nothing else to do.
            }

            List<AuditEntry> entries = AuditLogVerifier.ReadAll(filePath: filePath);
            Assert.IsTrue(condition: entries.Any(e => e.Kind == AuditEntryKind.ChainReset),
                message: "Expected a ChainReset entry to be appended after resume.");

            AuditVerifyResult result = AuditLogVerifier.Verify(filePath: filePath);
            Assert.IsFalse(condition: result.Ok, message: "Truncated tail line should break verification.");
        }

        /// <summary>
        /// A ChainReset anywhere but the first line FAILS verification. It used to start a fresh valid
        /// chain, which is exactly the forgery this file exists to detect: truncate the log after an
        /// unwanted entry, append a ChainReset, and rebuild a self-consistent tail from genesis — the
        /// verifier reported Ok. The reset is still reported as a warning so an operator sees where.
        /// </summary>
        [Test]
        public void Verify_ChainResetMidFile_BreaksVerification()
        {
            using AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 2);
            AuditEntry reset = AuditEntry.ForChainReset(seq: 0, actor: "system", reason: "intentional reset");
            string preimage = JsonConvert.SerializeObject(value: reset);
            string hash = AuditHash.Chain(prevHash: "", jsonLine: preimage);
            File.AppendAllText(path: writer.FilePath,
                contents: JsonConvert.SerializeObject(value: reset.WithHash(hash: hash)) + Environment.NewLine);

            ILog originalLog = Log.Instance;
            CapturingLog capturingLog = new();
            AuditVerifyResult result;
            try
            {
                Log.Instance = capturingLog;
                result = AuditLogVerifier.Verify(filePath: writer.FilePath);
            }
            finally
            {
                Log.Instance = originalLog;
            }

            Assert.IsFalse(
                condition: result.Ok,
                message: "A ChainReset past the first line lets a forged tail pass as a fresh chain.");
            StringAssert.Contains(expected: "ChainReset", actual: result.Error);
            Assert.AreEqual(expected: 3, actual: result.LineCount);
            Assert.AreEqual(expected: 1, actual: result.ChainResetCount);
            // WHY: the verifier warns via the portable Log abstraction (not Console.Error); a mid-file
            // ChainReset must be operator-visible.
            StringAssert.Contains(expected: "ChainReset encountered mid-file at line 3", actual: capturingLog.Warnings);
        }

        [Test]
        public void Rotation_BothFiles_VerifyStandaloneAndAnchorLinked()
        {
            using AuditLogWriter writer = new(folder: _testFolder);
            WriteEntries(writer: writer, count: 2);
            writer.RotateForTesting();
            writer.Record(entry: AuditEntry.ForToolCall(
                seq: 0, traceId: "after-rotation", actor: "creator", model: "gpt-4", promptHash: "ph",
                toolName: "test_tool", args: "{}", policyDecision: "allowed", result: "ok", resultDetail: "",
                durationMs: 1));
            writer.FlushForTesting();

            string rotatedPath = Path.Combine(path1: _testFolder, path2: "audit_0001.jsonl");
            string activePath = writer.FilePath;

            Assert.IsTrue(condition: File.Exists(path: rotatedPath),
                message: "Expected the oversized file to be rotated aside.");
            Assert.IsTrue(condition: File.Exists(path: activePath),
                message: "Expected a fresh active file after rotation.");

            AuditVerifyResult rotatedResult = AuditLogVerifier.Verify(filePath: rotatedPath);
            Assert.IsTrue(condition: rotatedResult.Ok,
                message: $"Rotated file should verify standalone: {rotatedResult.Error}");

            AuditVerifyResult activeResult = AuditLogVerifier.Verify(filePath: activePath);
            Assert.IsTrue(condition: activeResult.Ok,
                message: $"New active file should verify standalone via anchored genesis: {activeResult.Error}");

            List<AuditEntry> rotatedEntries = AuditLogVerifier.ReadAll(filePath: rotatedPath);
            Assert.AreEqual(expected: AuditEntryKind.RotationMarker, actual: rotatedEntries[^1].Kind,
                message: "Rotated file's last entry should be the RotationMarker.");

            List<AuditEntry> activeEntries = AuditLogVerifier.ReadAll(filePath: activePath);
            Assert.AreEqual(expected: AuditEntryKind.RotationAnchor, actual: activeEntries[index: 0].Kind,
                message: "New active file should open with a RotationAnchor.");
            Assert.AreEqual(expected: rotatedEntries[^1].Hash, actual: activeEntries[index: 0].PrevHash,
                message: "Anchor's prevHash should equal the rotated file's final hash.");

            AuditVerifyResult setResult =
                AuditLogVerifier.VerifyChainedSet(filePathsInChronologicalOrder: new[] { rotatedPath, activePath });
            Assert.IsTrue(condition: setResult.Ok, message: $"Rotated set should verify as linked: {setResult.Error}");
        }
    }
}
