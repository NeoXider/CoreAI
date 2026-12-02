using System;
using System.Collections.Generic;
using System.Diagnostics;
using CoreAI.Infrastructure;
using Unity.Profiling;
using UnityEngine;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// Unity side of <see cref="IRuntimePerformanceSource"/>: records <c>Time.unscaledDeltaTime</c> every frame into a
    /// <see cref="FrameTimeWindow"/> (one minute at 120 fps) and reads engine counters through
    /// <see cref="ProfilerRecorder"/>.
    /// <para>
    /// What a build provides is detected when the counters are read, never assumed: a recorder that is not valid,
    /// has no sample yet, or (for a per-frame counter) read 0 because nothing was rendered, is listed as unavailable
    /// instead of reported as zero. Unity documents the render
    /// counters (draw calls, batches, SetPass calls, triangles, vertices) as readable in release players, and the
    /// frame-time counters as starting the frame timing manager themselves, also in release players; WebGL gives no
    /// GPU time. The object counts (textures, meshes) are development-build only and are not read.
    /// </para>
    /// <para>
    /// WHY one process-wide instance (<see cref="Shared"/>): frame timing belongs to the process, and a sampler
    /// owned by a scope would restart at every scene load. Its frame driver is a <c>DontDestroyOnLoad</c> object
    /// created on the first <see cref="EnsureStarted"/> in play mode. Recorders start on the first
    /// <see cref="GetCounters"/> call, because a running recorder has a small per-frame cost.
    /// </para>
    /// </summary>
    public sealed class UnityRuntimePerformanceMonitor : IRuntimePerformanceSource
    {
        private readonly FrameTimeWindow _frames;
        private readonly object _gate = new();
        private CounterReader[] _counters;
        private CoreAiRuntimePerformanceDriver _driver;
#if UNITY_WEBGL && !UNITY_EDITOR
        private static readonly Func<string> StorageState = () => CoreAiWebGlPersistence.FlushState.ToString();
#else
        private static readonly Func<string> StorageState = null;
#endif

        /// <param name="frames">The ring the monitor records into; null creates the default one.</param>
        public UnityRuntimePerformanceMonitor(FrameTimeWindow frames = null)
        {
            _frames = frames ?? new FrameTimeWindow();
        }

        /// <summary>The process-wide monitor.</summary>
        public static UnityRuntimePerformanceMonitor Shared { get; } = new();

        /// <summary>True once the frame driver exists (play mode only).</summary>
        public bool IsSampling => _driver != null;

        /// <summary>Creates the frame driver in play mode; later calls, and calls outside play mode, do nothing.</summary>
        public void EnsureStarted()
        {
            if (_driver != null || !Application.isPlaying) return;

            GameObject host = new(name: "CoreAI Performance Monitor");
            UnityEngine.Object.DontDestroyOnLoad(target: host);
            _driver = host.AddComponent<CoreAiRuntimePerformanceDriver>();
            _driver.Initialize(monitor: this);
            RuntimeLongFrame.Start(now: Stopwatch.GetTimestamp(), collections: GC.CollectionCount(generation: 0));
        }

        /// <summary>Records one frame; called by the driver after every Update.</summary>
        internal void RecordFrame()
        {
            string report = RuntimeLongFrame.Sample(now: Stopwatch.GetTimestamp(),
                collections: GC.CollectionCount(generation: 0), storageState: StorageState);
            if (report != null) UnityEngine.Debug.LogWarning(message: report);
            lock (_gate)
            {
                _frames.Record(nowSeconds: Time.realtimeSinceStartupAsDouble,
                    frameMilliseconds: Time.unscaledDeltaTime * 1000d);
            }
        }

        internal void OnDriverDestroyed(CoreAiRuntimePerformanceDriver driver)
        {
            if (!ReferenceEquals(objA: _driver, objB: driver)) return;
            _driver = null;
            RuntimeLongFrame.Stop();
        }

        /// <inheritdoc />
        public FrameRateSnapshot GetFrameRate(double windowSeconds)
        {
            lock (_gate)
            {
                return _frames.Snapshot(nowSeconds: Time.realtimeSinceStartupAsDouble, windowSeconds: windowSeconds);
            }
        }

        /// <inheritdoc />
        public EngineCounterSnapshot GetCounters()
        {
            bool justStarted = false;
            if (_counters == null)
            {
                _counters = CounterReader.StartAll();
                justStarted = true;
                Application.quitting += DisposeCounters;
            }

            List<EngineCounterValue> values = new();
            List<string> unavailable = new();
            bool zeroes = false;
            foreach (CounterReader counter in _counters)
            {
                CounterReading reading = counter.TryRead(value: out double value);
                if (reading == CounterReading.Value)
                {
                    values.Add(item: new EngineCounterValue(name: counter.Name, value: value, unit: counter.Unit));
                }
                else
                {
                    unavailable.Add(item: counter.Name);
                    zeroes |= reading == CounterReading.Zero;
                }
            }

            values.Add(item: new EngineCounterValue(name: "managed_heap",
                value: GC.GetTotalMemory(forceFullCollection: false), unit: "bytes"));
            List<string> notes = new();
            if (justStarted && unavailable.Count > 0)
                notes.Add(item: "counters started now; per-frame counters report from the next call");

            if (zeroes)
                // WHY: a render or frame-time counter that reads 0 was not measured (nothing was drawn: batch mode,
                // no camera); reporting it as 0 draw calls would look like a measurement.
                notes.Add(item: "a per-frame counter that read 0 is listed as unavailable: nothing was rendered" +
                                (Application.isBatchMode ? " (batch mode draws nothing)" : ""));

            return new EngineCounterSnapshot(values: values, unavailable: unavailable,
                note: string.Join(separator: "; ", values: notes));
        }

        private void DisposeCounters()
        {
            Application.quitting -= DisposeCounters;
            CounterReader[] counters = _counters;
            _counters = null;
            if (counters == null) return;
            foreach (CounterReader counter in counters) counter.Dispose();
        }

        private enum CounterReading
        {
            Value,
            Missing,
            Zero
        }

        private sealed class CounterReader : IDisposable
        {
            private readonly bool _perFrame;
            private readonly double _scale;
            private ProfilerRecorder _recorder;

            private CounterReader(string name, ProfilerCategory category, string statName, string unit, bool perFrame,
                double scale)
            {
                Name = name;
                Unit = unit;
                _perFrame = perFrame;
                _scale = scale;
                _recorder = ProfilerRecorder.StartNew(category: category, statName: statName, capacity: 1);
            }

            public string Name { get; }

            public string Unit { get; }

            public static CounterReader[] StartAll()
            {
                const double NanosecondsToMilliseconds = 1d / 1_000_000d;
                return new[]
                {
                    new CounterReader(name: "draw_calls", category: ProfilerCategory.Render,
                        statName: "Draw Calls Count", unit: "count", perFrame: true, scale: 1d),
                    new CounterReader(name: "batches", category: ProfilerCategory.Render, statName: "Batches Count",
                        unit: "count", perFrame: true, scale: 1d),
                    new CounterReader(name: "setpass_calls", category: ProfilerCategory.Render,
                        statName: "SetPass Calls Count", unit: "count", perFrame: true,
                        scale: 1d),
                    new CounterReader(name: "triangles", category: ProfilerCategory.Render, statName: "Triangles Count",
                        unit: "count", perFrame: true, scale: 1d),
                    new CounterReader(name: "vertices", category: ProfilerCategory.Render, statName: "Vertices Count",
                        unit: "count", perFrame: true, scale: 1d),
                    new CounterReader(name: "main_thread_ms", category: ProfilerCategory.Internal,
                        statName: "CPU Main Thread Frame Time", unit: "ms",
                        perFrame: true, scale: NanosecondsToMilliseconds),
                    new CounterReader(name: "gpu_ms", category: ProfilerCategory.Internal, statName: "GPU Frame Time",
                        unit: "ms", perFrame: true,
                        scale: NanosecondsToMilliseconds),
                    new CounterReader(name: "total_used_memory", category: ProfilerCategory.Memory,
                        statName: "Total Used Memory", unit: "bytes", perFrame: false,
                        scale: 1d),
                    new CounterReader(name: "total_reserved_memory", category: ProfilerCategory.Memory,
                        statName: "Total Reserved Memory",
                        unit: "bytes",
                        perFrame: false, scale: 1d),
                    new CounterReader(name: "gc_used_memory", category: ProfilerCategory.Memory,
                        statName: "GC Used Memory", unit: "bytes", perFrame: false, scale: 1d),
                    new CounterReader(name: "gfx_used_memory", category: ProfilerCategory.Memory,
                        statName: "Gfx Used Memory", unit: "bytes", perFrame: false,
                        scale: 1d),
                    new CounterReader(name: "system_used_memory", category: ProfilerCategory.Memory,
                        statName: "System Used Memory", unit: "bytes",
                        perFrame: false,
                        scale: 1d)
                };
            }

            public CounterReading TryRead(out double value)
            {
                value = 0d;
                if (!_recorder.Valid) return CounterReading.Missing;

                if (_perFrame)
                {
                    if (_recorder.Count == 0) return CounterReading.Missing;
                    long last = _recorder.LastValue;
                    if (last <= 0) return CounterReading.Zero;
                    value = last * _scale;
                    return CounterReading.Value;
                }

                long current = _recorder.CurrentValue;
                if (current <= 0) return CounterReading.Missing;
                value = current * _scale;
                return CounterReading.Value;
            }

            public void Dispose()
            {
                _recorder.Dispose();
            }
        }
    }
}
