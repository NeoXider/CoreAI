using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>Persistence contract for role-scoped agent memory and chat history.</summary>
    public interface IAgentMemoryStore
    {
        /// <summary>Attempts to load persisted memory state for the requested role.</summary>
        bool TryLoad(string roleId, out AgentMemoryState state);

        /// <summary>Persists memory state for the requested role.</summary>
        void Save(string roleId, AgentMemoryState state);

        /// <summary>Clears all memory state for the requested role.</summary>
        void Clear(string roleId);

        /// <summary>
        /// Clears the chat history stored for the requested role — and with it everything that was
        /// DERIVED from that history, the rolling conversation summary included. Long-term memory
        /// (<see cref="Clear"/>) is untouched.
        /// <para>
        /// Contract, not a hint: a caller that resets a conversation must get a conversation that starts
        /// empty on the next turn. A summary of the erased turns surviving in a second store is the
        /// previous lesson leaking into the next one, and no caller is expected to know a second store
        /// exists. The host's resolved store (<see cref="ScopedAgentMemoryStoreDecorator"/>) honours this;
        /// a bare backing store cannot reach the summary store and only clears what it owns.
        /// </para>
        /// </summary>
        void ClearChatHistory(string roleId);

        /// <summary>
        /// Appends one chat message to a role's persisted conversation history.
        /// </summary>
        /// <param name="roleId">Agent role id that owns the history.</param>
        /// <param name="role">Message role, such as <c>user</c>, <c>assistant</c>, or <c>system</c>.</param>
        /// <param name="content">Message text.</param>
        /// <param name="persistToDisk">Whether the store should flush the change immediately.</param>
        void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true);

        /// <summary>
        /// Appends request history with a committed coverage boundary. Bounded stores may evict covered rows.
        /// Use <c>long.MinValue</c> until a checkpoint covers rows. Older stores retain their append behavior.
        /// </summary>
        void AppendChatMessage(string roleId, string role, string content, bool persistToDisk, long coveredThrough)
        {
            AppendChatMessage(roleId: roleId, role: role, content: content, persistToDisk: persistToDisk);
        }

        /// <summary>
        /// Returns recent chat history for a role.
        /// <para>
        /// Contract: with <paramref name="maxMessages"/> &gt; 0 the result is the LAST <c>maxMessages</c> messages
        /// (the newest ones), in chronological order - oldest first, newest last. Never the first N. The
        /// orchestrator reads <c>GetChatHistory(roleId, 1)</c> before recording a user turn to recognise a resend
        /// of an unanswered message, so a store that returns the oldest message here stores resends twice.
        /// </para>
        /// </summary>
        /// <param name="roleId">Agent role id that owns the history.</param>
        /// <param name="maxMessages">Maximum messages to return, counted from the newest; <c>0</c> means store default/all.</param>
        /// <returns>Chat messages in chronological order (oldest first).</returns>
        ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0);
    }

    /// <summary>Outcome of one role-memory load attempt.</summary>
    public enum AgentMemoryLoadStatus
    {
        /// <summary>Persisted state was read successfully.</summary>
        Loaded = 0,

        /// <summary>Nothing is persisted for the role yet; starting from an empty state is safe.</summary>
        NotFound = 1,

        /// <summary>Persisted state exists but could not be read; its content is unknown.</summary>
        Failed = 2
    }

    /// <summary>
    /// Optional store capability that separates "nothing persisted yet" from "persisted state exists but
    /// could not be read". <see cref="IAgentMemoryStore.TryLoad"/> collapses both into <c>false</c>, which
    /// makes a read/modify/write cycle overwrite a live memory document with an empty one whenever a read
    /// fails transiently (a locked file, a partial write).
    /// </summary>
    public interface IAgentMemoryLoadDiagnostics
    {
        /// <summary>Attempts to load persisted memory state and reports why the attempt did not succeed.</summary>
        AgentMemoryLoadStatus TryLoadDetailed(string roleId, out AgentMemoryState state);
    }

    /// <summary>
    /// Raised when persisted role memory exists but could not be read, so a read/modify/write cycle must
    /// abort instead of persisting a state built on top of an unknown baseline.
    /// </summary>
    public sealed class AgentMemoryLoadException : Exception
    {
        /// <summary>Creates the exception for a role whose persisted memory could not be read.</summary>
        public AgentMemoryLoadException(string roleId)
            : base(message: $"Persisted memory for role '{roleId}' exists but could not be read; " +
                            "the mutation was aborted to avoid overwriting it.")
        {
            RoleId = roleId ?? "";
        }

        /// <summary>Agent role id whose memory could not be read.</summary>
        public string RoleId { get; }
    }

    /// <summary>
    /// Optional store capability for atomic role-memory read/modify/write transactions.
    /// </summary>
    public interface IAtomicAgentMemoryStore
    {
        /// <summary>
        /// Runs <paramref name="mutator"/> while the store holds a process-wide role key lock, then persists
        /// the resulting state before releasing the lock.
        /// </summary>
        Task<TResult> MutateAsync<TResult>(
            string roleId,
            Func<AgentMemoryState, TResult> mutator,
            CancellationToken cancellationToken = default);
    }

    /// <summary>Serializable chat transcript entry.</summary>
    [Serializable]
    public struct ChatMessage
    {
        public string Role; // "user" | "assistant" | "system"
        public string Content;
        public long Timestamp; // Unix timestamp

        /// <summary>A stable, increasing store cursor in append order. Zero denotes an unidentified legacy row.</summary>
        public long Sequence;

        public ChatMessage(string role, string content)
        {
            Role = role;
            Content = content;
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Sequence = 0;
        }
    }

    /// <summary>
    /// Backward-compatible memory version APIs layered over <see cref="IAgentMemoryStore"/>.
    /// Stores that preserve <see cref="AgentMemoryState.Versions"/> get version listing and rollback
    /// without adding required interface members to existing implementations.
    /// </summary>
    public static class AgentMemoryStoreExtensions
    {
        /// <summary>
        /// Mutation locks keyed by role id, held <b>per store instance</b> - the fallback path used only
        /// when a store does not implement <see cref="IAtomicAgentMemoryStore"/> itself. Two independent
        /// stores (different directories) must not serialize against each other, and the whole table must
        /// die with the store rather than pinning entries for the process lifetime. Entries within one store
        /// are intentionally never evicted: a caller could already hold the <see cref="SemaphoreSlim"/>
        /// fetched from the dictionary while a concurrent eviction-then-<c>GetOrAdd</c> hands a second
        /// caller a fresh instance, silently breaking the mutual exclusion this lock exists for.
        /// </summary>
        private static readonly
            ConditionalWeakTable<IAgentMemoryStore, ConcurrentDictionary<string, SemaphoreSlim>>
            MutationLocks = new();

        /// <summary>
        /// Atomically loads, mutates, and saves one role state. Stores that can map to a durable file/key
        /// should implement <see cref="IAtomicAgentMemoryStore"/>; the fallback still serializes callers
        /// per store instance and role id.
        /// </summary>
        public static async Task<TResult> MutateAsync<TResult>(
            this IAgentMemoryStore store,
            string roleId,
            Func<AgentMemoryState, TResult> mutator,
            CancellationToken cancellationToken = default)
        {
            if (store == null) throw new ArgumentNullException(paramName: nameof(store));

            if (mutator == null) throw new ArgumentNullException(paramName: nameof(mutator));

            if (store is IAtomicAgentMemoryStore atomic)
                return await atomic.MutateAsync(roleId: roleId, mutator: mutator, cancellationToken: cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);

            ConcurrentDictionary<string, SemaphoreSlim> gates = MutationLocks.GetValue(
                key: store, _ => new ConcurrentDictionary<string, SemaphoreSlim>(comparer: StringComparer.Ordinal));
            SemaphoreSlim gate =
                gates.GetOrAdd(key: roleId ?? "", _ => new SemaphoreSlim(initialCount: 1, maxCount: 1));
            await gate.WaitAsync(cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            try
            {
                AgentMemoryState state = LoadBaselineOrThrow(store: store, roleId: roleId);

                TResult result = mutator(arg: state);
                store.Save(roleId: roleId, state: state);
                return result;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Reads the baseline state a mutation will be built on. A missing document is a legitimate empty
        /// start; a document that exists but cannot be READ is not - continuing there would persist a
        /// mutation applied to an empty baseline and wipe the real memory plus its whole version history.
        /// </summary>
        /// <exception cref="AgentMemoryLoadException">
        /// The store reported that persisted state exists but could not be read.
        /// </exception>
        private static AgentMemoryState LoadBaselineOrThrow(IAgentMemoryStore store, string roleId)
        {
            AgentMemoryState state;
            if (store is IAgentMemoryLoadDiagnostics diagnostics)
            {
                AgentMemoryLoadStatus status = diagnostics.TryLoadDetailed(roleId: roleId, state: out state);
                if (status == AgentMemoryLoadStatus.Failed) throw new AgentMemoryLoadException(roleId: roleId);

                return state ?? new AgentMemoryState();
            }

            if (!store.TryLoad(roleId: roleId, state: out state) || state == null) return new AgentMemoryState();

            return state;
        }

        /// <summary>Returns retained memory versions for a role in chronological order.</summary>
        public static IReadOnlyList<AgentMemoryVersionSnapshot> ListVersions(this IAgentMemoryStore store,
            string roleId)
        {
            if (store == null ||
                string.IsNullOrWhiteSpace(value: roleId) ||
                !store.TryLoad(roleId: roleId, state: out AgentMemoryState state) ||
                state?.Versions == null)
                return Array.Empty<AgentMemoryVersionSnapshot>();

            return new List<AgentMemoryVersionSnapshot>(collection: state.Versions);
        }

        /// <summary>
        /// Restores the memory document to a retained version and records the rollback as a new version.
        /// </summary>
        public static bool Revert(this IAgentMemoryStore store, string roleId, int version)
        {
            return store.Revert(roleId: roleId, version: version, error: out _);
        }

        /// <summary>
        /// Restores the memory document to a retained version and records the rollback as a new version.
        /// </summary>
        public static bool Revert(this IAgentMemoryStore store, string roleId, int version, out string error)
        {
            error = null;
            if (store == null)
            {
                error = "Store is required";
                return false;
            }

            if (string.IsNullOrWhiteSpace(value: roleId))
            {
                error = "Role id is required";
                return false;
            }

            if (!store.TryLoad(roleId: roleId, state: out AgentMemoryState state) || state == null)
            {
                error = $"No memory state exists for role: {roleId}";
                return false;
            }

            AgentMemoryVersionSnapshot target = FindVersion(state: state, version: version);
            if (target == null)
            {
                error = $"Version {version} was not found for role: {roleId}";
                return false;
            }

            state.Memory = target.ContentAfter ?? "";
            state.RecordVersion(action: "revert", contentAfter: state.Memory, note: $"Reverted to version {version}.");
            store.Save(roleId: roleId, state: state);
            return true;
        }

        private static AgentMemoryVersionSnapshot FindVersion(AgentMemoryState state, int version)
        {
            if (state?.Versions == null) return null;

            for (int i = 0; i < state.Versions.Length; i++)
            {
                AgentMemoryVersionSnapshot snapshot = state.Versions[i];
                if (snapshot != null && snapshot.Version == version) return snapshot;
            }

            return null;
        }
    }
}
