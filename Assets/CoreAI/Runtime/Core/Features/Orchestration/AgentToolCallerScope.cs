using System;
using System.Threading;

namespace CoreAI.Ai
{
    /// <summary>
    /// The agent whose tool call runs in the current execution flow, named as the background job registry and the task
    /// journal name an agent (<see cref="AgentSessionMember"/>: the session and the member path). The tool policy enters
    /// it right before a tool body runs, so a per-agent budget inside a tool (the Lua world-change rate limit) charges
    /// the agent that called. Null outside a tool call (a script, MCP, the Lua of a reply).
    /// WHY <see cref="AsyncLocal{T}"/>: as the job scope, it flows from the policy into the tool body through every
    /// await and marshaled invocation, and one agent's call never sees another's.
    /// </summary>
    public static class AgentToolCallerScope
    {
        private static readonly AsyncLocal<AgentSessionMember> CurrentCaller = new();
        private static readonly AsyncLocal<string> CurrentSource = new();
        private static readonly AsyncLocal<AgentSessionMember> HistoryFlow = new();

        // WHY: A dispatch forwards its caller until the flow explicitly enters another caller, including null.
        internal static AgentSessionMember HistoryCaller => HistoryFlow.Value ?? Current;

        internal static IDisposable EnterHistoryCaller(AgentSessionMember caller)
        {
            if (caller == null || ReferenceEquals(objA: caller, objB: HistoryFlow.Value)) return null;
            RestoreHistoryCaller scope = new(previous: HistoryFlow.Value);
            HistoryFlow.Value = caller;
            return scope;
        }

        private sealed class RestoreHistoryCaller : IDisposable
        {
            private readonly AgentSessionMember _previous;

            internal RestoreHistoryCaller(AgentSessionMember previous) => _previous = previous;

            public void Dispose() => HistoryFlow.Value = _previous;
        }

        /// <summary>The trusted host surface invoking a tool outside agent orchestration.</summary>
        public static string Source => CurrentSource.Value ?? "player";

        /// <summary>Labels calls made through a host surface such as MCP.</summary>
        public static IDisposable EnterSource(string source)
        {
            string previous = CurrentSource.Value;
            CurrentSource.Value = source;
            return new RestoreSource(previous: previous);
        }

        private sealed class RestoreSource : IDisposable
        {
            private readonly string _previous;
            internal RestoreSource(string previous) => _previous = previous;
            public void Dispose() => CurrentSource.Value = _previous;
        }

        /// <summary>The calling agent of the current flow; null outside a tool call.</summary>
        public static AgentSessionMember Current => CurrentCaller.Value;

        /// <summary>Makes <paramref name="caller"/> the calling agent of the rest of the current flow.</summary>
        public static IDisposable Enter(AgentSessionMember caller)
        {
            Restore scope = new(previous: CurrentCaller.Value, forwarded: HistoryFlow.Value);
            CurrentCaller.Value = caller;
            HistoryFlow.Value = null;
            return scope;
        }

        private sealed class Restore : IDisposable
        {
            private readonly AgentSessionMember _previous;
            private readonly AgentSessionMember _forwarded;
            private bool _disposed;

            public Restore(AgentSessionMember previous, AgentSessionMember forwarded)
            {
                _previous = previous;
                _forwarded = forwarded;
            }

            public void Dispose()
            {
                if (_disposed) return;

                _disposed = true;
                CurrentCaller.Value = _previous;
                HistoryFlow.Value = _forwarded;
            }
        }
    }
}
