using System;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Atomic read/compare-and-save capability for summary stores. Implement this to coordinate with direct saves and
    /// clears, including clears of an already empty value. Compatibility stores compare current content before saving.
    /// </summary>
    public interface ITransactionalConversationSummaryStore
    {
        /// <summary>Captures content and a generation without holding a storage lock during compaction.</summary>
        ConversationSummaryTransaction OpenSummaryTransaction(string roleId);

        /// <summary>Captures content and a generation without blocking asynchronous storage.</summary>
        Task<ConversationSummaryTransaction> OpenSummaryTransactionAsync(string roleId,
            CancellationToken cancellationToken = default);
    }

    /// <summary>A generation-bound summary read; stale commits fail after any intervening save or reset.</summary>
    public sealed class ConversationSummaryTransaction : IDisposable
    {
        private readonly Func<string, bool> _commit;
        private readonly Func<string, CancellationToken, Task<bool>> _commitAsync;
        private readonly Func<string, CancellationToken, IAiTurnCommitGuard, Task<bool>> _guardedCommitAsync;
        private IDisposable _lease;
        private bool _disposed;

        /// <summary>Creates a backend-owned compare-and-save binding. Dispose only after its commit has settled.</summary>
        public ConversationSummaryTransaction(string summary, Func<string, bool> commit,
            Func<string, CancellationToken, Task<bool>> commitAsync, IDisposable lease = null)
            : this(summary, commit, commitAsync, lease, null)
        {
        }

        /// <summary>
        /// Creates a summary transaction for guarded turns. Put the actual compare-and-save publication
        /// inside the supplied turn guard's synchronous action, after preparing any asynchronous I/O.
        /// Decline a revoked turn without mutating the store.
        /// </summary>
        public ConversationSummaryTransaction(string summary, Func<string, bool> commit,
            Func<string, CancellationToken, Task<bool>> commitAsync, IDisposable lease,
            Func<string, CancellationToken, IAiTurnCommitGuard, Task<bool>> guardedCommitAsync)
        {
            Summary = summary ?? "";
            _commit = commit;
            _commitAsync = commitAsync;
            _guardedCommitAsync = guardedCommitAsync;
            _lease = lease;
        }

        /// <summary>The exact baseline content captured with this generation.</summary>
        public string Summary { get; }

        internal void Commit(string summary)
        {
            if (!TryCommit(summary: summary))
                throw new InvalidOperationException(message: ConflictMessage);
        }

        internal async Task CommitAsync(string summary, CancellationToken cancellationToken, IAiTurnCommitGuard guard = null)
        {
            if (!await TryCommitAsync(summary: summary, cancellationToken: cancellationToken, guard: guard))
                throw new InvalidOperationException(message: ConflictMessage);
        }

        internal const string ConflictMessage = "the conversation changed or was cleared before the checkpoint could be saved";

        internal bool TryCommit(string summary)
        {
            if (_disposed) throw new ObjectDisposedException(objectName: nameof(ConversationSummaryTransaction));
            if (_commit == null)
                throw new NotSupportedException(message: "This summary transaction requires asynchronous commit.");
            bool committed = _commit(arg: summary);
            Dispose();
            return committed;
        }

        internal async Task<bool> TryCommitAsync(string summary, CancellationToken cancellationToken,
            IAiTurnCommitGuard guard = null)
        {
            if (_disposed) throw new ObjectDisposedException(objectName: nameof(ConversationSummaryTransaction));
            cancellationToken.ThrowIfCancellationRequested();
            if (guard != null) AiTurnCommit.ThrowIfRevoked(guard);
            bool committed;
            if (guard != null && _guardedCommitAsync != null)
                committed = await _guardedCommitAsync(arg1: summary, arg2: cancellationToken, arg3: guard);
            else
            {
                if (_commitAsync == null)
                    throw new NotSupportedException(message: "This summary transaction requires synchronous commit.");
                committed = await _commitAsync(arg1: summary, arg2: cancellationToken);
            }
            Dispose();
            // WHY: A guarded store declines a revoked turn as false; surface that as cancellation, not a rebuildable conflict.
            if (!committed && guard != null) AiTurnCommit.ThrowIfRevoked(guard);
            return committed;
        }

        /// <summary>Releases the captured generation when the prepared context is discarded.</summary>
        public void Dispose()
        {
            _disposed = true;
            Interlocked.Exchange(location1: ref _lease, value: null)?.Dispose();
        }
    }

    internal static class ConversationSummaryTransactions
    {
        private static readonly ConditionalWeakTable<IAsyncConversationSummaryStore, SkillOperationGate> LegacyAsyncCommits =
            new();

        internal static IAsyncConversationSummaryStore RequireAsyncStore(IConversationSummaryStore store,
            ref string roleId)
        {
            if (store is ScopedConversationSummaryStoreDecorator scoped)
                return scoped.BindAsync(roleId: roleId, boundRoleId: out roleId);
            return store as IAsyncConversationSummaryStore ?? throw new NotSupportedException(
                message:
                "Async context preparation requires IAsyncConversationSummaryStore; explicitly wrap a sync-only backend in BlockingSyncSummaryStoreAsyncAdapter if blocking is acceptable.");
        }

        internal static ConversationSummaryTransaction Open(IConversationSummaryStore store, string roleId)
        {
            if (store is ScopedConversationSummaryStoreDecorator scoped)
                store = scoped.Bind(roleId: roleId, boundRoleId: out roleId);
            if (store is ITransactionalConversationSummaryStore transactional)
                return transactional.OpenSummaryTransaction(roleId: roleId);
            string key = roleId;
            string baseline = store.LoadSummary(roleId: key) ?? "";
            return new ConversationSummaryTransaction(summary: baseline, commit: summary =>
            {
                lock (store)
                {
                    if (!string.Equals(a: baseline, b: store.LoadSummary(roleId: key) ?? "",
                            comparisonType: StringComparison.Ordinal)) return false;
                    store.SaveSummary(roleId: key, summary: summary);
                    return true;
                }
            }, commitAsync: null);
        }

        internal static async Task<ConversationSummaryTransaction> OpenAsync(IConversationSummaryStore store,
            string roleId, CancellationToken cancellationToken)
        {
            IAsyncConversationSummaryStore asyncStore = RequireAsyncStore(store: store, roleId: ref roleId);
            if (asyncStore is ITransactionalConversationSummaryStore transactional)
                return await transactional.OpenSummaryTransactionAsync(roleId: roleId,
                    cancellationToken: cancellationToken);
            string key = roleId;
            string summary = await asyncStore.LoadSummaryAsync(roleId: key, cancellationToken: cancellationToken) ?? "";
            return new ConversationSummaryTransaction(summary: summary, commit: null, commitAsync: async (value, token) =>
            {
                SkillOperationGate gate = LegacyAsyncCommits.GetValue(key: asyncStore, createValueCallback: _ => new());
                using IDisposable lease = await gate.EnterAsync(token: token);
                string current = await asyncStore.LoadSummaryAsync(roleId: key, cancellationToken: token);
                if (!string.Equals(a: summary, b: current ?? "", comparisonType: StringComparison.Ordinal)) return false;
                await asyncStore.SaveSummaryAsync(roleId: key, summary: value, cancellationToken: token);
                return true;
            });
        }
    }
}
