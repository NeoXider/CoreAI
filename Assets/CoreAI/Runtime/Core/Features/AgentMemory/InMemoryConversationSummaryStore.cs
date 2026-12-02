using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Process-wide summary store for <see cref="CheckpointConversationContextManager"/> (it keeps each checkpoint).
    /// Keeps accumulated <c>## Conversation Summary</c> text per role in memory until cleared or the process exits.
    /// </summary>
    public sealed class InMemoryConversationSummaryStore : IConversationSummaryStore, IAsyncConversationSummaryStore,
        ITransactionalConversationSummaryStore
    {
        private readonly object _lock = new();

        private readonly SharedPathStateRegistry<RevisionState> _revisions = new(
            keyNormalizer: key => key, keyComparer: StringComparer.Ordinal);

        private sealed class RevisionState
        {
            public RevisionState()
            {
            }

            internal long Revision;
        }

        private readonly Dictionary<string, string> _byRole =
            new(comparer: StringComparer.Ordinal);

        /// <inheritdoc />
        public string LoadSummary(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return "";

            string key = roleId.Trim();
            lock (_lock)
            {
                return _byRole.TryGetValue(key: key, value: out string s) ? s : "";
            }
        }

        /// <inheritdoc />
        public Task<string> LoadSummaryAsync(string roleId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: LoadSummary(roleId: roleId));
        }

        /// <inheritdoc />
        public void SaveSummary(string roleId, string summary)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            string key = roleId.Trim();
            lock (_lock)
            {
                using SharedPathStateRegistry<RevisionState>.Lease revision = _revisions.Acquire(path: key);
                revision.State.Revision++;
                if (string.IsNullOrWhiteSpace(value: summary))
                    _byRole.Remove(key: key);
                else
                    _byRole[key: key] = summary;
            }
        }

        /// <inheritdoc />
        public Task SaveSummaryAsync(string roleId, string summary, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SaveSummary(roleId: roleId, summary: summary);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public void ClearSummary(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            string key = roleId.Trim();
            lock (_lock)
            {
                using SharedPathStateRegistry<RevisionState>.Lease revision = _revisions.Acquire(path: key);
                revision.State.Revision++;
                _byRole.Remove(key: key);
            }
        }

        /// <inheritdoc />
        public ConversationSummaryTransaction OpenSummaryTransaction(string roleId)
        {
            string key = roleId?.Trim() ?? "";
            lock (_lock)
            {
                SharedPathStateRegistry<RevisionState>.Lease lease = _revisions.Acquire(path: key);
                long baseline = lease.State.Revision;
                string summary = _byRole.TryGetValue(key: key, value: out string current) ? current : "";

                bool Commit(string value)
                {
                    lock (_lock)
                    {
                        if (lease.State.Revision != baseline) return false;
                        lease.State.Revision++;
                        if (string.IsNullOrWhiteSpace(value: value)) _byRole.Remove(key: key);
                        else _byRole[key: key] = value;
                        return true;
                    }
                }
                // WHY: The turn guard is checked inside the commit action so revocation cannot race the compare-and-save.
                Task<bool> CommitAsync(string value, CancellationToken token, IAiTurnCommitGuard guard)
                {
                    token.ThrowIfCancellationRequested();
                    bool stored = false;
                    AiTurnCommit.Try(guard: guard, commit: () => stored = Commit(value: value));
                    return Task.FromResult(result: stored);
                }

                return new ConversationSummaryTransaction(summary: summary, commit: Commit,
                    commitAsync: (value, token) => CommitAsync(value, token, null), lease: lease,
                    guardedCommitAsync: CommitAsync);
            }
        }

        /// <inheritdoc />
        public Task<ConversationSummaryTransaction> OpenSummaryTransactionAsync(string roleId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: OpenSummaryTransaction(roleId: roleId));
        }

        /// <inheritdoc />
        public Task ClearSummaryAsync(string roleId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClearSummary(roleId: roleId);
            return Task.CompletedTask;
        }
    }
}
