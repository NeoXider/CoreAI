namespace CoreAI.Ai
{
    /// <summary>
    /// Per-request inputs of <see cref="IConversationContextManager"/>: the size of everything the request sends besides
    /// the conversation, the window it must fit, the compaction rules in force for this request, and the summarizer.
    /// The orchestrator fills them from the settings and the role on every request, so a runtime change applies to the
    /// next one.
    /// </summary>
    public sealed class ConversationContextBuildArgs
    {
        /// <summary>
        /// The context window the request must fit, in tokens (role, routed endpoint, reported limit or settings, the
        /// smallest that applies); 0 or less means unknown, and only the message limit and an explicit request compact.
        /// </summary>
        public int ContextWindowTokens { get; set; }

        /// <summary>
        /// Estimated tokens of everything the request carries besides the conversation (system prompt, tools, the
        /// per-turn tail, the user payload) plus the output reserve.
        /// </summary>
        public int FixedPromptTokens { get; set; }

        /// <summary>Filled before the snapshot is built, for telemetry and tracing.</summary>
        public ContextBudget? SourceBudget { get; set; }

        /// <summary>
        /// Share of <see cref="ContextWindowTokens"/> the next request may reach before the history is compacted
        /// (<see cref="ICoreAISettings.ConversationCompactionTriggerRatio"/>, or the role's own). Invalid values use
        /// <see cref="CoreAISettings.DefaultConversationCompactionTriggerRatio"/>.
        /// </summary>
        public float CompactionTriggerRatio { get; set; }

        /// <summary>
        /// Messages since the checkpoint that make a compaction due on their own (the role's
        /// <see cref="AgentMemoryPolicy.RoleMemoryConfig.MaxChatHistoryMessages"/>); 0 compacts by tokens only.
        /// </summary>
        public int MaxMessagesBeforeCompaction { get; set; }

        /// <summary>
        /// True when a due compaction writes a summary through <see cref="Summarizer"/>
        /// (<see cref="ICoreAISettings.EnableConversationHistorySummarization"/> and the role's
        /// <see cref="AgentMemoryPolicy.RoleMemoryConfig.UseLlmContextCompaction"/>); false goes straight to the fallback.
        /// </summary>
        public bool AutoCompaction { get; set; } = true;

        /// <summary>What a due compaction that cannot write a summary does.</summary>
        public ConversationCompactionFallback Fallback { get; set; } = ConversationCompactionFallback.DropOldest;

        /// <summary>Compact now whatever the threshold says (<c>/compact</c>, the runtime API).</summary>
        public bool ForceCompaction { get; set; }

        /// <summary>What the summary should keep in particular; may be empty.</summary>
        public string CompactionInstruction { get; set; } = "";

        /// <summary>
        /// The summary budget in tokens (<see cref="ICoreAISettings.ConversationRolledSummaryMaxTokens"/>); 0 derives it
        /// from the window. The summary is cut to it once, when it is written.
        /// </summary>
        public int MaxSummaryTokens { get; set; }

        /// <summary>Writes the summary; null leaves only the fallback.</summary>
        public ConversationSummarizer Summarizer { get; set; }

        /// <summary>
        /// Context-overflow retry pass of this request (0 on the first build). Pass 1 compacts whatever the threshold
        /// says; later passes and a failed compaction drop in steps that shrink with the pass.
        /// </summary>
        public int ContextRetryLevel { get; set; }

        /// <summary>
        /// When true, exact consecutive duplicates (same role, same trimmed text) are left out of the prompt copy. The
        /// decision for a message depends only on the one before it, so it never changes once made and the history
        /// still only grows at its end (<see cref="ICoreAISettings.EnableContextPruning"/>).
        /// </summary>
        public bool EnableContextPruning { get; set; }

        /// <summary>
        /// True when the history's last message is the turn's own payload (a resend of an unanswered user message): the
        /// turn sends it after the conversation, so a compaction leaves it out of the summary and anchors before it.
        /// </summary>
        public bool HistoryEndsWithLivePayload { get; set; }

        /// <summary>
        /// Defers persistence of a new checkpoint to the snapshot owner, who must commit it before the provider request
        /// and before any history append that could evict the messages it covers.
        /// </summary>
        public bool DeferSummaryPersistence { get; set; }
    }
}
