using System.Diagnostics;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// Monotonic time of orchestrator mode: how long a sub-agent's task and step have run and when its step last
    /// made progress. Deadlines still wait through <see cref="ILlmAsyncMarshaler.DelayAsync"/> (frame-driven in a
    /// Unity host, so they exist in a WebGL player); this clock only measures. A test passes one object that is both
    /// the clock and the marshaler, so simulated time and simulated delays agree.
    /// </summary>
    public interface IOrchestrationClock
    {
        /// <summary>Monotonic seconds since an arbitrary start; only differences are meaningful.</summary>
        double NowSeconds { get; }
    }

    /// <summary>The default clock: <see cref="Stopwatch"/> time, which keeps running in a WebGL player. Stateless.</summary>
    public sealed class StopwatchOrchestrationClock : IOrchestrationClock
    {
        /// <inheritdoc />
        public double NowSeconds => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
    }
}
