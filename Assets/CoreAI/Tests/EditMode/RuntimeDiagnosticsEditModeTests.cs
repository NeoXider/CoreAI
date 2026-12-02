using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Diagnostics;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The engine-free readers behind the debug tools: the bounded engine log ring (cursor, eviction, filters,
    /// clamping, redaction), its compact formatter, and the frame-time window (fps over a window, slowest frame,
    /// percentile).
    /// </summary>
    public sealed class RuntimeDiagnosticsEditModeTests
    {
        [Test]
        public void LogBuffer_AssignsSequences_AndEvictsTheOldestBeyondCapacity()
        {
            RuntimeLogBuffer buffer = new(capacity: 3);
            for (int index = 1; index <= 5; index++) buffer.Append(level: RuntimeLogLevel.Info, message: "m" + index);

            IReadOnlyList<RuntimeLogEntry> all = buffer.Read(query: new RuntimeLogQuery { MaxCount = 0 });

            Assert.AreEqual(expected: 5, actual: buffer.LatestSequence);
            Assert.AreEqual(expected: 3, actual: buffer.OldestRetainedSequence);
            CollectionAssert.AreEqual(expected: new[] { "m3", "m4", "m5" }, actual: Messages(entries: all));
            Assert.AreEqual(expected: 5, actual: buffer.Counts.Info,
                message: "totals keep counting what the ring evicted");
        }

        [Test]
        public void LogBuffer_Cursor_ReturnsOnlyNewerEntries()
        {
            RuntimeLogBuffer buffer = new();
            buffer.Append(level: RuntimeLogLevel.Info, message: "old");
            long cursor = buffer.LatestSequence;
            buffer.Append(level: RuntimeLogLevel.Warning, message: "new");

            IReadOnlyList<RuntimeLogEntry> newer = buffer.Read(query: new RuntimeLogQuery { SinceSequence = cursor });

            CollectionAssert.AreEqual(expected: new[] { "new" }, actual: Messages(entries: newer));
        }

        [Test]
        public void LogBuffer_FiltersByMinimumLevelAndText_AndKeepsTheNewestMatches()
        {
            RuntimeLogBuffer buffer = new();
            buffer.Append(level: RuntimeLogLevel.Info, message: "info door");
            buffer.Append(level: RuntimeLogLevel.Warning, message: "warn door");
            buffer.Append(level: RuntimeLogLevel.Error, message: "error window");
            buffer.Append(level: RuntimeLogLevel.Exception, message: "exception DOOR");

            CollectionAssert.AreEqual(expected: new[] { "error window", "exception DOOR" },
                actual: Messages(entries: buffer.Read(query: new RuntimeLogQuery
                    { MinLevel = RuntimeLogLevel.Error })));
            CollectionAssert.AreEqual(expected: new[] { "warn door", "exception DOOR" },
                actual: Messages(entries: buffer.Read(query: new RuntimeLogQuery
                    { MinLevel = RuntimeLogLevel.Warning, Contains = "door" })));
            CollectionAssert.AreEqual(expected: new[] { "exception DOOR" },
                actual: Messages(entries: buffer.Read(query: new RuntimeLogQuery { MaxCount = 1 })));
        }

        [Test]
        public void LogBuffer_ClampsMessages_AndKeepsStackTracesOnlyFromTheConfiguredLevel()
        {
            RuntimeLogBuffer buffer = new(maxMessageChars: 40, maxStackTraceChars: 100,
                minStackTraceLevel: RuntimeLogLevel.Warning);
            buffer.Append(level: RuntimeLogLevel.Info, message: new string(c: 'a', count: 100),
                stackTrace: "info stack");
            buffer.Append(level: RuntimeLogLevel.Error, message: "boom", stackTrace: "Game.Update () (at Game.cs:10)");

            IReadOnlyList<RuntimeLogEntry> entries = buffer.Read(query: new RuntimeLogQuery());

            Assert.AreEqual(expected: 40, actual: entries[index: 0].Message.Length);
            StringAssert.EndsWith(expected: "...[truncated]", actual: entries[index: 0].Message);
            Assert.AreEqual(expected: "", actual: entries[index: 0].StackTrace,
                message: "an info entry drops its stack trace");
            Assert.AreEqual(expected: "Game.Update () (at Game.cs:10)", actual: entries[index: 1].StackTrace);
        }

        [Test]
        public void LogBuffer_RedactsARegisteredSecret_InMessagesAndStackTraces()
        {
            RuntimeLogBuffer buffer = new();
            const string token = "Qk3-secret-token-123";
            buffer.AddRedaction(secret: token);
            buffer.AddRedaction(secret: "short");
            buffer.Append(level: RuntimeLogLevel.Error, message: "Auth token: " + token, stackTrace: "at " + token);
            buffer.Append(level: RuntimeLogLevel.Info, message: "a short word stays");

            IReadOnlyList<RuntimeLogEntry> entries = buffer.Read(query: new RuntimeLogQuery());

            Assert.AreEqual(expected: "Auth token: " + RuntimeLogBuffer.RedactedText,
                actual: entries[index: 0].Message);
            Assert.AreEqual(expected: "at " + RuntimeLogBuffer.RedactedText, actual: entries[index: 0].StackTrace);
            Assert.AreEqual(expected: "a short word stays", actual: entries[index: 1].Message,
                message: "secrets under 8 characters are not redacted");
        }

        [Test]
        public void LogBuffer_ConcurrentAppends_KeepEverySequenceExactlyOnce()
        {
            RuntimeLogBuffer buffer = new(capacity: 4000);
            Parallel.For(fromInclusive: 0, toExclusive: 4000,
                index => buffer.Append(level: RuntimeLogLevel.Info, message: "m" + index));

            IReadOnlyList<RuntimeLogEntry> all = buffer.Read(query: new RuntimeLogQuery { MaxCount = 0 });

            Assert.AreEqual(expected: 4000, actual: all.Count);
            for (int index = 0; index < all.Count; index++)
                Assert.AreEqual(expected: index + 1, actual: all[index: index].Sequence);
        }

        [Test]
        public void Formatter_FoldsRepeats_AndKeepsTheNewestWithinBudget()
        {
            RuntimeLogBuffer buffer = new();
            buffer.Append(level: RuntimeLogLevel.Info, message: "first");
            for (int index = 0; index < 3; index++) buffer.Append(level: RuntimeLogLevel.Error, message: "same");
            buffer.Append(level: RuntimeLogLevel.Warning, message: "last");
            IReadOnlyList<RuntimeLogEntry> entries = buffer.Read(query: new RuntimeLogQuery { MaxCount = 0 });

            string full = RuntimeLogFormatter.Format(entries: entries, maxChars: 1000);
            string tight = RuntimeLogFormatter.Format(entries: entries, maxChars: 40);

            Assert.AreEqual(expected: "[1] INFO first\n[2-4] ERROR same (x3)\n[5] WARN last", actual: full);
            StringAssert.StartsWith(expected: RuntimeLogFormatter.OmittedMarkerPrefix, actual: tight);
            StringAssert.EndsWith(expected: "[5] WARN last", actual: tight);
            Assert.LessOrEqual(arg1: tight.Length, arg2: 40);
        }

        [Test]
        public void Formatter_AddsStackFramesOnlyWhenAsked()
        {
            RuntimeLogBuffer buffer = new();
            buffer.Append(level: RuntimeLogLevel.Exception, message: "NullReferenceException",
                stackTrace: "A.B ()\nC.D ()\nE.F ()\n");
            IReadOnlyList<RuntimeLogEntry> entries = buffer.Read(query: new RuntimeLogQuery());

            Assert.AreEqual(expected: "[1] EXCEPTION NullReferenceException",
                actual: RuntimeLogFormatter.Format(entries: entries, maxChars: 500));
            Assert.AreEqual(expected: "[1] EXCEPTION NullReferenceException\n    A.B ()\n    C.D ()",
                actual: RuntimeLogFormatter.Format(entries: entries, maxChars: 500, stackTraceLines: 2));
        }

        [TestCase(arg1: "warn", arg2: RuntimeLogLevel.Warning)]
        [TestCase(arg1: "WARNING", arg2: RuntimeLogLevel.Warning)]
        [TestCase(arg1: "print", arg2: RuntimeLogLevel.Info)]
        [TestCase(arg1: "assert", arg2: RuntimeLogLevel.Error)]
        [TestCase(arg1: "runtime_error", arg2: RuntimeLogLevel.Exception)]
        public void LevelNames_AcceptTheModLogSpellingsToo(string text, RuntimeLogLevel expected)
        {
            Assert.IsTrue(condition: RuntimeLogLevels.TryParse(text: text, fallback: RuntimeLogLevel.Info,
                level: out RuntimeLogLevel level));
            Assert.AreEqual(expected: expected, actual: level);
        }

        [Test]
        public void LevelNames_RejectUnknown_AndBlankFallsBack()
        {
            Assert.IsFalse(condition: RuntimeLogLevels.TryParse(text: "loud", fallback: RuntimeLogLevel.Info,
                level: out _));
            Assert.IsTrue(condition: RuntimeLogLevels.TryParse(text: " ", fallback: RuntimeLogLevel.Warning,
                level: out RuntimeLogLevel level));
            Assert.AreEqual(expected: RuntimeLogLevel.Warning, actual: level);
        }

        [Test]
        public void FrameWindow_ReportsAverageSlowestAndPercentile_OverTheRequestedWindow()
        {
            FrameTimeWindow window = new(capacity: 100);
            double now = 0d;
            for (int index = 0; index < 19; index++) window.Record(nowSeconds: now += 0.010, frameMilliseconds: 10d);
            window.Record(nowSeconds: now += 0.100, frameMilliseconds: 100d);

            FrameRateSnapshot all = window.Snapshot(nowSeconds: now, windowSeconds: 0d);

            Assert.AreEqual(expected: 20, actual: all.Frames);
            Assert.AreEqual(expected: 0.29, actual: all.WindowSeconds, delta: 1e-9);
            Assert.AreEqual(expected: 20 / 0.29, actual: all.AverageFps, delta: 1e-6);
            Assert.AreEqual(expected: 10d, actual: all.MinimumFps, delta: 1e-9,
                message: "the slowest frame was 100 ms");
            Assert.AreEqual(expected: 100d, actual: all.MaxFrameMilliseconds, delta: 1e-9);
            Assert.AreEqual(expected: 10d, actual: all.P95FrameMilliseconds, delta: 1e-9,
                message: "19 of 20 frames are 10 ms; nearest rank 19");
            Assert.AreEqual(expected: 1, actual: all.SlowFrames);

            FrameRateSnapshot recent = window.Snapshot(nowSeconds: now, windowSeconds: 0.05);
            Assert.AreEqual(expected: 1, actual: recent.Frames,
                message: "only the frame recorded inside the last 50 ms");
        }

        [Test]
        public void FrameWindow_IsEmptyBeforeTheFirstFrame_AndRingWraps()
        {
            FrameTimeWindow window = new(capacity: 4);
            Assert.AreEqual(expected: 0, actual: window.Snapshot(nowSeconds: 1d, windowSeconds: 5d).Frames);
            for (int index = 1; index <= 10; index++) window.Record(nowSeconds: index, frameMilliseconds: index);

            FrameRateSnapshot snapshot = window.Snapshot(nowSeconds: 10d, windowSeconds: 0d);

            Assert.AreEqual(expected: 4, actual: snapshot.Frames);
            Assert.AreEqual(expected: 10d, actual: snapshot.MaxFrameMilliseconds, delta: 1e-9);
            Assert.AreEqual(expected: 1000d / 10d, actual: snapshot.MinimumFps, delta: 1e-9);
        }

        [Test]
        public void Json_FrameRateAndCounters_UseTheSharedFieldNames()
        {
            JObject empty = RuntimeDiagnosticsJson.FrameRate(snapshot: default);
            Assert.AreEqual(expected: 0, actual: (int)empty[propertyName: "frames"]);
            Assert.IsNotNull(anObject: empty[propertyName: "note"]);

            JObject counters = RuntimeDiagnosticsJson.Counters(snapshot: new EngineCounterSnapshot(
                values: new[]
                {
                    new EngineCounterValue(name: "draw_calls", value: 120.4, unit: "count"),
                    new EngineCounterValue(name: "gc_used_memory", value: 3d * 1024 * 1024, unit: "bytes"),
                    new EngineCounterValue(name: "main_thread_ms", value: 4.567, unit: "ms")
                },
                unavailable: new[] { "gpu_ms" }));

            Assert.AreEqual(expected: 120, actual: (long)counters[propertyName: "draw_calls"]);
            Assert.AreEqual(expected: 3.0, actual: (double)counters[propertyName: "gc_used_memory_mb"], delta: 1e-9);
            Assert.AreEqual(expected: 4.57, actual: (double)counters[propertyName: "main_thread_ms"], delta: 1e-9);
            CollectionAssert.AreEqual(expected: new[] { "gpu_ms" },
                actual: counters[propertyName: "unavailable"].ToObject<string[]>());
        }

        private static string[] Messages(IReadOnlyList<RuntimeLogEntry> entries)
        {
            string[] messages = new string[entries.Count];
            for (int index = 0; index < entries.Count; index++) messages[index] = entries[index: index].Message;
            return messages;
        }
    }
}
