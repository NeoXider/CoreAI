using System;
using Newtonsoft.Json.Linq;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// The compact JSON shapes the debug tools share for frame rate and engine counters, so the MCP tools and the
    /// in-game tool report the same field names. Numbers are rounded to what a reader can act on.
    /// </summary>
    public static class RuntimeDiagnosticsJson
    {
        /// <summary>
        /// <c>{"fps_avg","fps_min","frame_ms_avg","frame_ms_p95","frame_ms_max","slow_frames","frames","window_s"}</c>,
        /// or <c>{"frames":0,"note":...}</c> when nothing was recorded.
        /// </summary>
        public static JObject FrameRate(FrameRateSnapshot snapshot)
        {
            if (snapshot.Frames == 0)
                return new JObject
                {
                    [propertyName: "frames"] = 0,
                    [propertyName: "note"] = "no frames recorded yet (not playing, or the monitor has just started)"
                };

            return new JObject
            {
                [propertyName: "fps_avg"] = Round(value: snapshot.AverageFps, digits: 1),
                [propertyName: "fps_min"] = Round(value: snapshot.MinimumFps, digits: 1),
                [propertyName: "frame_ms_avg"] = Round(value: snapshot.AverageFrameMilliseconds, digits: 2),
                [propertyName: "frame_ms_p95"] = Round(value: snapshot.P95FrameMilliseconds, digits: 2),
                [propertyName: "frame_ms_max"] = Round(value: snapshot.MaxFrameMilliseconds, digits: 2),
                [propertyName: "slow_frames"] = snapshot.SlowFrames,
                [propertyName: "frames"] = snapshot.Frames,
                [propertyName: "window_s"] = Round(value: snapshot.WindowSeconds, digits: 2)
            };
        }

        /// <summary>
        /// One field per available counter (bytes as <c>&lt;name&gt;_mb</c>, times in ms) plus <c>unavailable</c>
        /// listing what the build does not provide, and <c>note</c> when the source gave one.
        /// </summary>
        public static JObject Counters(EngineCounterSnapshot snapshot)
        {
            JObject result = new();
            if (snapshot == null) return result;

            foreach (EngineCounterValue value in snapshot.Values)
                if (string.Equals(a: value.Unit, b: "bytes", comparisonType: StringComparison.Ordinal))
                    result[propertyName: value.Name + "_mb"] = Round(value: value.Value / (1024d * 1024d), digits: 1);
                else if (string.Equals(a: value.Unit, b: "ms", comparisonType: StringComparison.Ordinal))
                    result[propertyName: value.Name] = Round(value: value.Value, digits: 2);
                else
                    result[propertyName: value.Name] = (long)Math.Round(a: value.Value);

            if (snapshot.Unavailable.Count > 0)
                result[propertyName: "unavailable"] = new JArray(content: snapshot.Unavailable);

            if (snapshot.Note.Length > 0) result[propertyName: "note"] = snapshot.Note;

            return result;
        }

        private static double Round(double value, int digits)
        {
            return double.IsNaN(d: value) || double.IsInfinity(d: value)
                ? 0d
                : Math.Round(value: value, digits: digits);
        }
    }
}
