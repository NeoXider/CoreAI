using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace CoreAI.Diagnostics
{
    /// <summary>Measured main-thread work that can contribute to a long player frame.</summary>
    public enum RuntimeFrameWork
    {
        BackupCapture,
        BackupPreparation,
        CheckpointCapture,
        PackageEncode,
        PackageWrite,
        LuaSlice,
        TerrainChunk,
        HistoryWrite,
        SettingsWrite,
        JournalWrite,
        StorageHandoff,
        StorageReadback,
        ShaderWarmup
    }

    /// <summary>Retains the latest interval above one second and attributes synchronous work within it.</summary>
    public static class RuntimeLongFrame
    {
        private static readonly long[] WorkTicks = new long[(int)RuntimeFrameWork.ShaderWarmup + 1];
        private static int _mainThread;
        private static long _previous;
        private static int _previousCollections;

        /// <summary>
        /// Names what the player is doing across whole frames ("shader warm-up", "scene load"), or null. A long
        /// frame sampled while it is set says so.
        /// </summary>
        /// <remarks>
        /// WHY: engine-side startup work (driver shader compilation after a warm-up slice, an asynchronous scene
        /// load) runs outside any scope a caller can time, so the first minute of a WebGL player logged a dozen
        /// long frames with no cause at all.
        /// </remarks>
        public static string Phase { get; set; }

        /// <summary>Latest report from the player frame driver, or an empty string before the first long frame.</summary>
        public static string Latest { get; private set; } = "";

        internal static void Start(long now, int collections)
        {
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            _previous = now;
            _previousCollections = collections;
            Array.Clear(array: WorkTicks, index: 0, length: WorkTicks.Length);
            Latest = "";
        }

        internal static void Stop() => _mainThread = 0;

        /// <summary>Measures a synchronous slice on the sampling thread. Dispose before yielding.</summary>
        public static Measurement Measure(RuntimeFrameWork work) =>
            _mainThread == Thread.CurrentThread.ManagedThreadId
                ? new Measurement(work: work, started: Stopwatch.GetTimestamp())
                : default;

        internal static string Sample(long now, int collections, Func<string> storageState)
        {
            long duration = now - _previous;
            int collected = collections - _previousCollections;
            _previous = now;
            _previousCollections = collections;
            string report = null;
            if (duration > Stopwatch.Frequency)
            {
                StringBuilder text = new(value: "[CoreAI.LongFrame] ");
                AppendMilliseconds(text: text, ticks: duration);
                for (int index = 0; index < WorkTicks.Length; index++)
                {
                    if (WorkTicks[index] == 0) continue;
                    text.Append(value: ", ").Append(value: ((RuntimeFrameWork)index).ToString()).Append(value: " ");
                    AppendMilliseconds(text: text, ticks: WorkTicks[index]);
                }

                string phase = Phase;
                if (!string.IsNullOrEmpty(value: phase)) text.Append(value: ", during ").Append(value: phase);
                text.Append(value: ", GC collection count delta ").Append(value: collected);
                if (storageState != null) text.Append(value: ", IndexedDB mount at sample ").Append(value: storageState());
                Latest = report = text.ToString();
            }

            Array.Clear(array: WorkTicks, index: 0, length: WorkTicks.Length);
            return report;
        }

        private static void AppendMilliseconds(StringBuilder text, long ticks) => text
            .Append(value: (ticks * 1000d / Stopwatch.Frequency).ToString(format: "0.0", provider: CultureInfo.InvariantCulture))
            .Append(value: " ms");

        /// <summary>A synchronous timing scope.</summary>
        public readonly struct Measurement : IDisposable
        {
            private readonly RuntimeFrameWork _work;
            private readonly long _started;

            internal Measurement(RuntimeFrameWork work, long started)
            {
                _work = work;
                _started = started;
            }

            /// <inheritdoc />
            public void Dispose()
            {
                if (_started >= _previous && _started != 0)
                    WorkTicks[(int)_work] += Stopwatch.GetTimestamp() - _started;
            }
        }
    }
}
