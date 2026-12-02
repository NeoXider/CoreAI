using System.Diagnostics;
using System.Threading;
using CoreAI.Diagnostics;
using NUnit.Framework;

namespace CoreAI.Tests
{
    public sealed class RuntimeLongFrameEditModeTests
    {
        [Test]
        public void Sample_ReportsOnlyLongIntervalsAndClearsTheWorkForTheNextFrame()
        {
            long start = Stopwatch.GetTimestamp();
            long second = Stopwatch.Frequency;
            RuntimeLongFrame.Start(now: start, collections: 10);
            try
            {
                using (RuntimeLongFrame.Measure(work: RuntimeFrameWork.BackupCapture))
                    Thread.SpinWait(iterations: 1_000);
                string report = RuntimeLongFrame.Sample(now: start + second + 1, collections: 11,
                    storageState: () => "Busy");
                Assert.That(actual: report, expression: Does.Contain(expected: "BackupCapture")
                    .And.Contain(expected: "GC collection count delta 1")
                    .And.Contain(expected: "IndexedDB mount at sample Busy"));
                Assert.That(actual: RuntimeLongFrame.Latest, expression: Is.EqualTo(expected: report));

                Assert.That(actual: RuntimeLongFrame.Sample(now: start + 2 * second + 1, collections: 11,
                    storageState: () => throw new System.InvalidOperationException()), expression: Is.Null);
                Assert.That(actual: RuntimeLongFrame.Sample(now: start + 4 * second, collections: 11,
                    storageState: null), expression: Does.Not.Contain(expected: "BackupCapture"));
            }
            finally
            {
                RuntimeLongFrame.Stop();
            }
        }

        [Test]
        public void Sample_NamesThePhaseAndTheShaderWarmupSliceOfALongStartupFrame()
        {
            long start = Stopwatch.GetTimestamp();
            long second = Stopwatch.Frequency;
            RuntimeLongFrame.Start(now: start, collections: 0);
            try
            {
                RuntimeLongFrame.Phase = "shader warm-up";
                using (RuntimeLongFrame.Measure(work: RuntimeFrameWork.ShaderWarmup))
                    Thread.SpinWait(iterations: 1_000);
                string report = RuntimeLongFrame.Sample(now: start + second + 1, collections: 0, storageState: null);
                Assert.That(actual: report, expression: Does.Contain(expected: "ShaderWarmup")
                    .And.Contain(expected: ", during shader warm-up"));

                RuntimeLongFrame.Phase = null;
                Assert.That(actual: RuntimeLongFrame.Sample(now: start + 3 * second, collections: 0, storageState: null),
                    expression: Does.Not.Contain(expected: "during"));
            }
            finally
            {
                RuntimeLongFrame.Phase = null;
                RuntimeLongFrame.Stop();
            }
        }
    }
}
