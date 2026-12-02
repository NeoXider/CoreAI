namespace CoreAI.Ai
{
    /// <summary>
    /// Controls how observed tool results are persisted into durable chat history.
    /// </summary>
    public enum ToolResultMemoryPolicy
    {
        // WHY: Preserve the numeric values of serialized role policies.

        /// <summary>Do not persist tool results into chat history.</summary>
        None = 1,

        /// <summary>Persist only failed tool results.</summary>
        ErrorsOnly = 2,

        /// <summary>Persist one compact status line per tool result.</summary>
        CompactSummary = 0,

        /// <summary>Persist each tool result with its complete detail payload.</summary>
        Full = 3
    }
}
