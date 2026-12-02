using System;
using System.Threading;

namespace CoreAI.Ai
{
    /// <summary>Receives the current turn's response budget before building a page.</summary>
    public interface IResultBudgetAwareLlmTool
    {
    }

    /// <summary>Limits for the JSON returned by a tool in the current execution flow.</summary>
    public sealed class LlmToolResultBudget : IDisposable
    {
        private static readonly AsyncLocal<LlmToolResultBudget> Flow = new();
        private readonly LlmToolResultBudget _previous = Flow.Value;
        private readonly long _tokens;
        private readonly Func<string, int> _estimate;

        public static LlmToolResultBudget Current => Flow.Value;
        public int MaxCharacters { get; }

        internal LlmToolResultBudget(int maxCharacters, long tokens, Func<string, int> estimate)
        {
            MaxCharacters = maxCharacters;
            _tokens = tokens;
            _estimate = estimate;
            Flow.Value = this;
        }

        public bool Fits(string text) => (MaxCharacters <= 0 || text.Length <= MaxCharacters) &&
            (_estimate == null || _estimate(arg: text) <= _tokens);

        public void Dispose() => Flow.Value = _previous;
    }
}
