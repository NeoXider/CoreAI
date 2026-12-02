using System;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Result of preparing long-running conversation context for an LLM request.
    /// </summary>
    public sealed class ConversationContextSnapshot : IDisposable
    {
        private readonly SemaphoreSlim _commitGate = new(initialCount: 1, maxCount: 1);
        private readonly object _lifetimeGate = new();
        private IDisposable _ownedSummaryLease;
        private int _activeCommits;
        private bool _disposed;

        /// <summary>
        /// The frozen summary at the head of the conversation (the checkpoint's); empty before the first compaction.
        /// The request sends it as written, byte for byte, until the next compaction replaces it.
        /// </summary>
        public string Summary { get; set; } = "";

        /// <summary>The stored messages since the checkpoint, as the request sends them, in order.</summary>
        public ChatMessage[] RecentMessages { get; set; } = Array.Empty<ChatMessage>();

        /// <summary>True when a summary starts the conversation (this request or an earlier one wrote it).</summary>
        public bool WasCompacted { get; set; }

        /// <summary>Estimated tokens the summary lost when it was cut to the summary budget as it was written.</summary>
        public int SummaryTokensDropped { get; set; }

        /// <summary>
        /// Messages since the checkpoint left out of the prompt copy as exact consecutive duplicates
        /// (<see cref="ConversationContextBuildArgs.EnableContextPruning"/>).
        /// </summary>
        public int PrunedMessageCount { get; set; }

        /// <summary>What this request's preparation did about compaction.</summary>
        public ConversationCompactionOutcome CompactionOutcome { get; set; }

        /// <summary>Why a compaction ran this request.</summary>
        public ConversationCompactionReason CompactionReason { get; set; }

        /// <summary>Stored messages the summary written this request replaced.</summary>
        public int CompactedMessageCount { get; set; }

        /// <summary>Messages a fallback window took out of the prompt this request.</summary>
        public int FallbackDroppedMessageCount { get; set; }

        /// <summary>
        /// Messages a fallback window keeps out of the prompt that no summary covers yet (this request's and earlier
        /// ones'); the next compaction folds them in.
        /// </summary>
        public int UnsummarizedMessageCount { get; set; }

        /// <summary>Why the summary could not be written; empty when it was or none was due.</summary>
        public string CompactionError { get; set; } = "";

        /// <summary>Estimated tokens of the conversation part of the prompt before this request's compaction.</summary>
        public int TokensBeforeCompaction { get; set; }

        /// <summary>Estimated tokens of the conversation part of the prompt as it is sent.</summary>
        public int ConversationTokens { get; set; }

        /// <summary>Usage of the summarizing request: input tokens.</summary>
        public int SummaryInputTokens { get; set; }

        /// <summary>Usage of the summarizing request: input tokens served from the prompt cache.</summary>
        public int SummaryCachedInputTokens { get; set; }

        /// <summary>Usage of the summarizing request: output tokens.</summary>
        public int SummaryOutputTokens { get; set; }

        /// <summary>How the checkpoint's anchor was found in the stored history.</summary>
        public ConversationAnchorMatch AnchorMatch { get; set; }

        /// <summary>Lines for diagnostics (the session snapshot's notes): fallback windows, anchor recovery, migration.</summary>
        public System.Collections.Generic.List<string> Notes { get; } = new();

        /// <summary>The compaction part of this snapshot as a result.</summary>
        public ConversationCompactionResult ToCompactionResult()
        {
            return new ConversationCompactionResult
            {
                Outcome = CompactionOutcome,
                Reason = CompactionReason,
                CompactedMessages = CompactedMessageCount,
                DroppedMessages = FallbackDroppedMessageCount,
                TokensBefore = TokensBeforeCompaction,
                TokensAfter = ConversationTokens,
                SummaryInputTokens = SummaryInputTokens,
                SummaryCachedInputTokens = SummaryCachedInputTokens,
                SummaryOutputTokens = SummaryOutputTokens,
                Summary = CompactionOutcome == ConversationCompactionOutcome.Compacted ? Summary ?? "" : "",
                Error = CompactionError ?? ""
            };
        }

        internal long HistoryCoveredThrough { get; set; } = long.MinValue;
        internal bool CommitConflict { get; private set; }
        internal Func<bool> CommitSummary { get; set; }
        internal Func<CancellationToken, Task<bool>> CommitSummaryAsync { get; set; }
        // WHY: A host-owned turn guard must be re-checked when the summary is published, not when this snapshot was built.
        internal Func<CancellationToken, IAiTurnCommitGuard, Task<bool>> GuardedCommitSummaryAsync { get; set; }

        internal void OwnSummaryLease(IDisposable lease)
        {
            lock (_lifetimeGate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(ConversationContextSnapshot));
                if (_ownedSummaryLease != null)
                    throw new InvalidOperationException(message: "The snapshot already owns a summary generation.");
                _ownedSummaryLease = lease ?? throw new ArgumentNullException(paramName: nameof(lease));
            }
        }

        internal void Commit()
        {
            EnterCommit();
            bool acquired = false;
            try
            {
                acquired = _commitGate.Wait(millisecondsTimeout: 0);
                if (!acquired)
                    throw new InvalidOperationException(
                        message: "Summary commit is already running; await CommitAsync instead.");
                ThrowIfDisposed();
                if (CommitSummaryAsync != null)
                    throw new InvalidOperationException(
                        message: "This snapshot requires asynchronous durability confirmation; await CommitAsync.");
                if (CommitSummary != null)
                {
                    if (!CommitSummary()) MarkCommitConflict();
                    CommitSummary = null;
                }

                if (CommitConflict) throw new InvalidOperationException(message: CompactionError);
            }
            finally
            {
                if (acquired) _commitGate.Release();
                ExitCommit();
            }
        }

        internal async Task CommitAsync(CancellationToken cancellationToken = default, IAiTurnCommitGuard guard = null)
        {
            if (!await TryCommitAsync(cancellationToken: cancellationToken, guard: guard))
                throw new InvalidOperationException(message: CompactionError);
        }

        /// <summary>Reports a stale generation as false so an orchestration caller can rebuild its projection.</summary>
        internal async Task<bool> TryCommitAsync(CancellationToken cancellationToken = default,
            IAiTurnCommitGuard guard = null)
        {
            EnterCommit();
            bool acquired = false;
            try
            {
                await _commitGate.WaitAsync(cancellationToken: cancellationToken);
                acquired = true;
                ThrowIfDisposed();
                if (CommitSummary != null)
                    throw new InvalidOperationException(
                        message: "BuildSnapshotAsync is required for nonblocking asynchronous summary persistence.");
                Func<CancellationToken, IAiTurnCommitGuard, Task<bool>> guardedCommit =
                    guard == null ? null : GuardedCommitSummaryAsync;
                if (CommitSummaryAsync == null && guardedCommit == null) return !CommitConflict;
                if (guard != null) AiTurnCommit.ThrowIfRevoked(guard);
                cancellationToken.ThrowIfCancellationRequested();
                bool committed = guardedCommit != null
                    ? await guardedCommit(arg1: cancellationToken, arg2: guard)
                    : await CommitSummaryAsync(arg: cancellationToken);
                if (!committed) MarkCommitConflict();
                // WHY: A rejected generation is terminal. A durability exception leaves the callback available for retry.
                CommitSummaryAsync = null;
                GuardedCommitSummaryAsync = null;
                return !CommitConflict;
            }
            finally
            {
                if (acquired) _commitGate.Release();
                ExitCommit();
            }
        }

        private void MarkCommitConflict()
        {
            CommitConflict = true;
            CompactionOutcome = ConversationCompactionOutcome.NotCompacted;
            CompactionError = ConversationSummaryTransaction.ConflictMessage;
            CompactedMessageCount = 0;
            FallbackDroppedMessageCount = 0;
            HistoryCoveredThrough = long.MinValue;
        }

        private void EnterCommit()
        {
            lock (_lifetimeGate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(ConversationContextSnapshot));
                _activeCommits++;
            }
        }

        private void ThrowIfDisposed()
        {
            lock (_lifetimeGate)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(ConversationContextSnapshot));
            }
        }

        private void ExitCommit()
        {
            IDisposable lease = null;
            lock (_lifetimeGate)
            {
                _activeCommits--;
                if (_disposed && _activeCommits == 0) lease = ReleaseOwnedState();
            }

            lease?.Dispose();
        }

        private IDisposable ReleaseOwnedState()
        {
            IDisposable lease = _ownedSummaryLease;
            _ownedSummaryLease = null;
            CommitSummary = null;
            CommitSummaryAsync = null;
            GuardedCommitSummaryAsync = null;
            return lease;
        }

        /// <summary>
        /// Discards uncommitted summary state without changing projection properties. An admitted commit
        /// may finish; its generation lease is released only after all admitted commits settle.
        /// </summary>
        public void Dispose()
        {
            IDisposable lease = null;
            lock (_lifetimeGate)
            {
                _disposed = true;
                if (_activeCommits == 0) lease = ReleaseOwnedState();
            }

            lease?.Dispose();
        }
    }
}
