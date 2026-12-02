using System;
using CoreAI.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure;
using CoreAI.Logging;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CoreAI.Infrastructure.AiMemory
{
    /// <summary>
    /// What <see cref="FileAgentMemoryStore"/> cut from one role's conversation, and how much, once that
    /// conversation hit its cap. The role key is not passed along: it may be a student's scoped key, and
    /// this event goes to the host's log.
    /// </summary>
    public readonly struct AgentHistoryTrimmedEventArgs
    {
        internal AgentHistoryTrimmedEventArgs(int droppedChatMessages, int droppedTranscriptEntries,
            int retainedChatMessages, int retainedTranscriptEntries, int maxChatHistoryMessages,
            int maxTranscriptEntries)
        {
            DroppedChatMessages = droppedChatMessages;
            DroppedTranscriptEntries = droppedTranscriptEntries;
            RetainedChatMessages = retainedChatMessages;
            RetainedTranscriptEntries = retainedTranscriptEntries;
            MaxChatHistoryMessages = maxChatHistoryMessages;
            MaxTranscriptEntries = maxTranscriptEntries;
        }

        /// <summary>How many of the oldest chat messages this trim removed from the history.</summary>
        public int DroppedChatMessages { get; }

        /// <summary>How many transcript rows (chat messages included) this trim removed.</summary>
        public int DroppedTranscriptEntries { get; }

        /// <summary>How many chat messages are left.</summary>
        public int RetainedChatMessages { get; }

        /// <summary>How many transcript rows are left.</summary>
        public int RetainedTranscriptEntries { get; }

        /// <summary>The chat message cap in force.</summary>
        public int MaxChatHistoryMessages { get; }

        /// <summary>The transcript row cap in force.</summary>
        public int MaxTranscriptEntries { get; }
    }

    /// <summary>
    /// File-backed Unity implementation of agent memory, chat history, and conversation transcripts.
    /// Data is stored below <see cref="CoreAiStorageRoot.PersistentDataRoot"/> in the CoreAI folder so it
    /// survives scene reloads and player restarts.
    /// <para>
    /// <b>On-disk layout (v2).</b> Two files per role: <c>&lt;stem&gt;.json</c> is the memory document
    /// (text, versions, system-prompt snapshot; rewritten in full only when memory is mutated), and
    /// <c>&lt;stem&gt;.history.jsonl</c> is the conversation, one JSON line per record. A chat message and
    /// its transcript row are ONE record carrying the <c>m</c> flag, not two copies of the same text.
    /// Adding a message appends a single line at the end instead of read-parse-serialize-replace over the
    /// entire file. A file in the old format (the conversation living inside the memory document in the
    /// <c>chatHistoryJson</c> / <c>transcriptEntriesJson</c> fields) is migrated the first time the role's
    /// conversation is touched.
    /// </para>
    /// <para>
    /// <b>Caps.</b> The conversation is trimmed down to <c>maxChatHistoryMessages</c> chat messages and
    /// <c>maxTranscriptEntries</c> transcript rows. Trimming is visible: a <see cref="HistoryTrimmed"/>
    /// event on every trim, plus a log line (the first time for a role, and from then on at every file
    /// compaction). The file is compacted not on every message, but once <see cref="CompactionSlack"/>
    /// already-trimmed lines have piled up at its head; on read the surplus head lines are discarded, so
    /// readers never see more than the cap.
    /// </para>
    /// <para>
    /// <b>Honest writes.</b> The store tells "no file" (<see cref="AgentMemoryLoadStatus.NotFound"/>) apart
    /// from "the file is there but unreadable" (<see cref="AgentMemoryLoadStatus.Failed"/>): an atomic
    /// mutation over an unreadable document throws <see cref="AgentMemoryLoadException"/> and does NOT
    /// overwrite it with an empty one. Writing the memory document does not depend on reading the old file,
    /// so a corrupt document is healed by the very first <see cref="Save"/> or <see cref="Clear"/>; a
    /// truncated line in the conversation file is skipped with a warning and erased at the next compaction.
    /// <c>persistToDisk=false</c> means "in this process only": such a record NEVER reaches the disk, not
    /// even during compaction.
    /// </para>
    /// <para>
    /// <b>WebGL.</b> <c>persistentDataPath</c> is the tab's in-memory filesystem; the ENGINE carries it
    /// into IndexedDB, provided the page passes <c>config.autoSyncPersistentDataPath = true</c> to
    /// <c>createUnityInstance()</c>. Both the synchronous and the asynchronous methods therefore get the
    /// same immediate durability answer from <see cref="CoreAiWebGlPersistence"/>: the async ones
    /// (<see cref="SaveAsync"/>, <see cref="MutateAsync{TResult}"/>, <see cref="AppendChatMessageAsync"/>
    /// and the rest) throw <see cref="IOException"/> when the page has no durable storage armed, and the
    /// synchronous ones log it. Nothing here waits for a browser callback, because the browser has none
    /// to give; <see cref="FlushAsync"/> is kept as the explicit "is my data covered?" query.
    /// </para>
    /// <para>
    /// <b><c>ConfigureAwait(false)</c> is REQUIRED on the gate awaits in this file</b> (see the WHY on
    /// <see cref="_gate"/>) and forbidden everywhere else in it. That is not an exception carved out of
    /// the project-wide rule for convenience: it is the one place the rule's premise does not hold, and
    /// the deadlock the flag prevents reproduces in the editor, not only in a browser.
    /// Historical note, so the next reader does not repeat the diagnosis: these occurrences were removed
    /// on 2026-09-09 while chasing a <c>memory action=write</c> that hung until the 30 s tool timeout.
    /// A rebuilt player proved they were NOT the cause — the cause was the durability confirmation
    /// itself, an <c>FS.syncfs</c> callback Unity 6.3 never delivers — so removing them bought nothing
    /// and cost the deadlock guard. They are back, and the guard's allowlist carries the reason.
    /// </para>
    /// </summary>
    public sealed class FileAgentMemoryStore : IAgentMemoryStore, IAgentMemoryLoadDiagnostics,
        IAtomicAgentMemoryStore, IConversationTranscriptStore, IDisposable
    {
        /// <summary>Default chat message cap.</summary>
        public const int DefaultMaxChatHistoryMessages = 500;

        /// <summary>Default transcript row cap.</summary>
        public const int DefaultMaxTranscriptEntries = 2000;

        /// <summary>Hard per-role history byte ceiling, including JSON escaping and row metadata.</summary>
        public const int MaxRetainedHistoryBytes = 8 * 1024 * 1024;

        private const int HistoryPreambleBytes = 3;

        private static readonly SharedPathStateRegistry<HistoryPathState> MutationLocks = new();

        /// <summary>Path states retained by resident partitions, admitted operations and queued waiters.</summary>
        public static int SharedPathStateCount => MutationLocks.Count;

        private sealed class HistoryPathState
        {
            public HistoryPathState()
            {
            }

            internal readonly SemaphoreSlim Gate = new(initialCount: 1, maxCount: 1);
            internal long Revision;
            internal long ClearRevision;
            internal long Order;
        }

        /// <summary>The role's on-disk memory document (JsonUtility; the field names are the file contract).</summary>
        [Serializable]
        private sealed class Persisted
        {
            public string roleId;
            public string lastSystemPrompt;
            public string memory;

            // WHY: v1-format fields - the conversation used to live inside the memory document. They are
            // read only to migrate it into <stem>.history.jsonl and are always empty afterwards; never
            // write to them.
            public string chatHistoryJson;
            public string transcriptEntriesJson;

            // WHY: Memory versioning + stable-prefix snapshot. Persisted so the documented rollback feature
            // (ListVersions/Revert) and the system-prompt tail-update prompt-cache optimization survive a
            // reload; the orchestrator re-reads state from disk every request, so dropping these silently
            // disables both. Versions are stored as a JSON string (JsonConvert) since JsonUtility cannot
            // round-trip an array of reference-typed objects through a string field reliably.
            public string versionsJson;
            public string systemPromptMemorySnapshot;
            public int systemPromptMemoryVersion;
            public int maxMemoryVersions;
        }

        /// <summary>One line of the conversation file. The short names are the file format, not a style choice.</summary>
        private sealed class HistoryLine
        {
            [JsonProperty(propertyName: "k")]
            public int Kind;

            [JsonProperty(propertyName: "r")]
            public string Key;

            [JsonProperty(propertyName: "c")]
            public string Content;

            [JsonProperty(propertyName: "id", NullValueHandling = NullValueHandling.Ignore)]
            public string CallId;

            [JsonProperty(propertyName: "t")]
            public long Timestamp;

            // Additive ordering metadata: legacy rows default to zero and retain their file order.
            // Unlike Unix seconds, this distinguishes concurrent turns and session-only rows.
            [JsonProperty(propertyName: "o", DefaultValueHandling = DefaultValueHandling.Ignore)]
            public long Order;

            [JsonProperty(propertyName: "covered", NullValueHandling = NullValueHandling.Ignore)]
            public long? CoveredThrough;

            /// <summary>The row is at the same time a message of the flat chat history.</summary>
            [JsonProperty(propertyName: "m")]
            public bool IsChatMessage;

            /// <summary>
            /// In this process only (<c>persistToDisk=false</c>): the row lives in memory and is never
            /// written to the file. Not serialized - by definition no such row exists on disk.
            /// </summary>
            [JsonIgnore]
            public bool Persisted = true;

            [JsonIgnore]
            public bool PendingWrite;

            /// <summary>
            /// The row is inside the chat window (the last <c>maxChatHistoryMessages</c> messages).
            /// Recomputed on every load, hence not serialized.
            /// </summary>
            [JsonIgnore]
            public bool InChatView;

            /// <summary>The row is inside the transcript window (the last <c>maxTranscriptEntries</c> rows).</summary>
            [JsonIgnore]
            public bool InTranscriptView;

            // WHY: each UTF-16 unit can expand to a six-byte JSON escape. The fixed allowance covers row metadata.
            [JsonIgnore]
            public long RetentionBytes => 256L + 6L * ((Key?.Length ?? 0L) + (Content?.Length ?? 0L) + (CallId?.Length ?? 0L));
        }

        /// <summary>One role's loaded conversation plus the bookkeeping of what its file holds.</summary>
        private sealed class RoleHistory
        {
            public readonly List<HistoryLine> Lines = new();

            /// <summary>How many chat messages are currently inside the chat window.</summary>
            public int ChatCount;

            /// <summary>How many rows are currently inside the transcript window.</summary>
            public int TranscriptCount;

            /// <summary>How many rows in <see cref="Lines"/> are meant for the disk.</summary>
            public int PersistedCount;

            /// <summary>How many rows physically sit in the file, already-trimmed and unreadable ones included.</summary>
            public int FileLineCount;

            public long RetainedBytes;
            public long FileBytesUpperBound;

            /// <summary>
            /// The file must be rewritten from memory on the next write: it holds unreadable lines, or an
            /// append failed and the file's contents diverge from memory.
            /// </summary>
            public bool NeedsRewrite;

            /// <summary>
            /// The file exists, but reading it failed (I/O, not parsing). Its contents are unknown, so it
            /// must not be rewritten from memory - that would erase what we never saw. Appending is safe.
            /// </summary>
            public bool LoadFailed;

            /// <summary>The role's first trim has already been noted in the log.</summary>
            public bool TrimLogged;

            public long Revision;
        }

        private readonly struct AppendOutcome
        {
            internal AppendOutcome(AgentHistoryTrimmedEventArgs? trimmed, bool wrote)
            {
                Trimmed = trimmed;
                Wrote = wrote;
            }

            internal AgentHistoryTrimmedEventArgs? Trimmed { get; }
            internal bool Wrote { get; }
        }

        private static readonly JsonSerializerSettings HistoryJson = new()
        {
            Formatting = Formatting.None,
            NullValueHandling = NullValueHandling.Ignore
        };

        private static readonly JsonSerializerSettings CompactJson = new() { Formatting = Formatting.None };

        private readonly string _dir;

        /// <summary>The resolved storage directory; internal test seam for storage-root checks.</summary>
        internal string StoragePath => _dir;

        private readonly Dictionary<string, RoleHistory> _histories = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, SharedPathStateRegistry<HistoryPathState>.Lease> _historyLeases =
            new(comparer: StringComparer.Ordinal);

        private readonly object _lifeLock = new();
        private int _activeOperations;
        private bool _disposed;
        private int _residentHistoryCount;
        private readonly int _maxResidentHistories;

        /// <summary>Number of conversation partitions currently retained by this instance.</summary>
        public int ResidentHistoryCount => Volatile.Read(location: ref _residentHistoryCount);

        /// <summary>Maximum resident partitions; transient-only data is never silently evicted.</summary>
        public int MaxResidentHistories => _maxResidentHistories;

        private readonly ILog _log;
        private readonly Func<CancellationToken, Task<bool>> _persistenceConfirmation;
        private readonly int _maxChatHistoryMessages;
        private readonly int _maxTranscriptEntries;

        /// <summary>
        /// Serializes all file and in-memory cache access for this store instance so the async
        /// thread-pool offloads cannot race the synchronous (main-thread) interface methods.
        /// SemaphoreSlim is not reentrant, so the gate is acquired only in public entry points;
        /// private *Core helpers assume the gate is already held. Nothing that truly yields the thread may
        /// be awaited under this lock: on WebGL the synchronous methods take it with a blocking
        /// <c>Wait()</c>, and waiting for a browser callback under the lock would stall the single thread.
        /// <para>
        /// WHY every <c>await</c> that acquires or releases <see cref="_gate"/> or a mutation gate (see
        /// <see cref="GetMutationGate"/>) uses <c>.ConfigureAwait(false)</c>: without it, a continuation
        /// that resumes off the calling thread (real <c>Task.Run</c> in <see cref="RunOffThread(Action)"/>
        /// off WebGL) is posted back to whatever <see cref="SynchronizationContext"/> was captured when
        /// the async method was entered. If that call came from Unity's main thread, the posted
        /// continuation — which is what releases <see cref="_gate"/> / the mutation gate — sits in the
        /// main-thread queue. A synchronous <c>Save</c>/<c>TryLoad</c>/<c>GetTranscriptEntries</c> call
        /// on that same main thread blocks on the same gate via <c>Wait()</c> and never returns to pump
        /// that queue: permanent deadlock, no exception. This is NOT the WebGL-pool hazard
        /// <c>WebGlUnsafeAsyncPrimitivesEditModeTests</c> normally bans <c>ConfigureAwait(false)</c> for
        /// (see its allowlist entry for this file): on WebGL, <see cref="RunOffThread(Action)"/> runs the
        /// action inline and returns an already-completed task, and the gate-acquire → work → gate-release
        /// chain never yields before both gates are released (nothing else runs on WebGL's single
        /// cooperative thread to contend for them mid-chain), so every await in that chain is already
        /// complete when awaited there — <c>ConfigureAwait(false)</c> never causes a continuation to be
        /// scheduled at all, let alone onto a thread pool WebGL doesn't have.
        /// </para>
        /// </summary>
        private readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);

        /// <summary>Creates a file-backed agent memory store under CoreAI persistent data.</summary>
        /// <param name="log">Optional logger.</param>
        /// <param name="rootDirectory">
        /// Optional override for the storage directory (used by tests); defaults to the CoreAI
        /// agent-memory folder under <see cref="CoreAiStorageRoot.PersistentDataRoot"/>.
        /// </param>
        /// <param name="maxChatHistoryMessages">Per-role chat message cap.</param>
        /// <param name="maxTranscriptEntries">Per-role transcript row cap.</param>
        public FileAgentMemoryStore(ILog log = null, string rootDirectory = null,
            int maxChatHistoryMessages = DefaultMaxChatHistoryMessages,
            int maxTranscriptEntries = DefaultMaxTranscriptEntries,
            int maxResidentHistories = 128)
            : this(log: log, rootDirectory: rootDirectory, maxChatHistoryMessages: maxChatHistoryMessages,
                maxTranscriptEntries: maxTranscriptEntries, maxResidentHistories: maxResidentHistories,
                persistenceConfirmation: null)
        {
        }

        /// <summary>Supplies one instance's asynchronous arming port while preserving the public constructor ABI.</summary>
        internal FileAgentMemoryStore(ILog log, string rootDirectory, int maxChatHistoryMessages,
            int maxTranscriptEntries, int maxResidentHistories,
            Func<CancellationToken, Task<bool>> persistenceConfirmation)
        {
            _dir = Path.GetFullPath(path: !string.IsNullOrWhiteSpace(value: rootDirectory)
                ? rootDirectory.Trim()
                : CoreAiStorageRoot.Combine(CoreAiPersistentPaths.AgentMemory));
            _log = log;
            _maxChatHistoryMessages = Math.Max(val1: 1, val2: maxChatHistoryMessages);
            _maxTranscriptEntries = Math.Max(val1: 1, val2: maxTranscriptEntries);
            _maxResidentHistories = Math.Max(val1: 1, val2: maxResidentHistories);
            _persistenceConfirmation = persistenceConfirmation ?? ConfirmAutomaticPersistence;
        }

        private static Task<bool> ConfirmAutomaticPersistence(CancellationToken cancellationToken)
        {
            return CoreAiWebGlPersistence.SyncAsync(cancellationToken: cancellationToken).AsTask();
        }

        /// <summary>
        /// Raised after every conversation trim, already outside the store's internal locks, so a handler
        /// is free to call back into the store. It complements the log line rather than replacing it.
        /// </summary>
        public event Action<AgentHistoryTrimmedEventArgs> HistoryTrimmed;

        /// <summary>The chat message cap in force.</summary>
        public int MaxChatHistoryMessages => _maxChatHistoryMessages;

        /// <summary>The transcript row cap in force.</summary>
        public int MaxTranscriptEntries => _maxTranscriptEntries;

        /// <summary>
        /// How many already-trimmed lines may pile up at the head of the conversation file before it is
        /// compacted. Lower means more full rewrites, higher means more junk on disk; readers never see
        /// that junk.
        /// </summary>
        internal int CompactionSlack => Math.Max(val1: 16, val2: _maxTranscriptEntries / 8);

        /// <summary>
        /// Runs file I/O on the thread pool so large reads/writes do not stall the Unity main thread.
        /// On WebGL (no threads) the work runs inline instead.
        /// </summary>
        private static Task RunOffThread(Action action)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            action();
            return Task.CompletedTask;
#else
            return Task.Run(action: action);
#endif
        }

        /// <inheritdoc cref="RunOffThread(Action)"/>
        private static Task<T> RunOffThread<T>(Func<T> func)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return Task.FromResult(func());
#else
            return Task.Run(function: func);
#endif
        }

        /// <summary>
        /// Reports whether everything written so far is covered by durable storage. Completes
        /// immediately on every platform. <c>false</c> means a browser page without Unity's automatic
        /// <c>persistentDataPath</c> persistence: those writes will not survive a reload.
        /// </summary>
        public Task<bool> FlushAsync(CancellationToken cancellationToken = default)
        {
            lock (_lifeLock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(FileAgentMemoryStore));
            }

            return CoreAiWebGlPersistence.SyncAsync(cancellationToken: cancellationToken).AsTask();
        }

        /// <summary>
        /// Durability check for the async paths. Called AFTER the locks are released so a synchronous
        /// caller on the single WebGL thread is never blocked behind it.
        /// </summary>
        private async Task ConfirmDurableAsync(CancellationToken cancellationToken)
        {
            bool durable = await _persistenceConfirmation(arg: cancellationToken);
            if (!durable)
                throw new IOException(
                    message:
                    "[FileAgentMemoryStore] The write reached the in-memory filesystem, but this browser page " +
                    "has no durable storage armed, so it will not survive a reload.");
        }

        private void SettleSyncMigration(MigrationReceipt receipt)
        {
            if (receipt != null && receipt.Mutated) QueueFlush();
        }

        private async Task SettleAsync(MigrationReceipt receipt, bool wrote, Exception failure, string operation)
        {
            if (receipt.Mutated || wrote)
                try
                {
                    await ConfirmDurableAsync(cancellationToken: CancellationToken.None);
                }
                catch (Exception confirmationFailure)
                {
                    if (failure == null) throw;
                    LogStorageFailure(operation: operation, ex: confirmationFailure);
                }

            if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();
        }

        #region Memory document

        /// <inheritdoc />
        public bool TryLoad(string roleId, out AgentMemoryState state)
        {
            return TryLoadDetailed(roleId: roleId, state: out state) == AgentMemoryLoadStatus.Loaded;
        }

        /// <inheritdoc />
        public AgentMemoryLoadStatus TryLoadDetailed(string roleId, out AgentMemoryState state)
        {
            MigrationReceipt receipt = new();
            AgentMemoryLoadStatus status;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                mutationGate.Wait();
                _gate.Wait();
                try
                {
                    status = TryLoadDetailedCore(roleId: roleId, state: out state, receipt: receipt);
                }
                finally
                {
                    _gate.Release();
                }
            }

            SettleSyncMigration(receipt: receipt);
            return status;
        }

        /// <summary>
        /// Async variant of <see cref="TryLoad"/> that performs the file read on the thread pool.
        /// Returns the loaded state, or <c>null</c> when no memory exists for the role.
        /// </summary>
        /// <exception cref="AgentMemoryLoadException">The document exists, but reading it failed.</exception>
        public async Task<AgentMemoryState> TryLoadAsync(string roleId)
        {
            MigrationReceipt receipt = new();
            AgentMemoryState state = null;
            Exception failure = null;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                await mutationGate.WaitAsync(token: CancellationToken.None)
                    .ConfigureAwait(continueOnCapturedContext: false);
                await _gate.WaitAsync().ConfigureAwait(continueOnCapturedContext: false);
                try
                {
                    try
                    {
                        state = await RunOffThread(() =>
                        {
                            AgentMemoryLoadStatus status =
                                TryLoadDetailedCore(roleId: roleId, state: out AgentMemoryState loaded,
                                    receipt: receipt);
                            if (status == AgentMemoryLoadStatus.Failed)
                                throw new AgentMemoryLoadException(roleId: roleId);

                            return loaded;
                        }).ConfigureAwait(continueOnCapturedContext: false);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                }
                finally
                {
                    _gate.Release();
                }

                mutationGate.Release();
                await SettleAsync(receipt: receipt, wrote: false, failure: failure, operation: "load memory");
            }

            return state;
        }

        private AgentMemoryLoadStatus TryLoadDetailedCore(string roleId, out AgentMemoryState state,
            MigrationReceipt receipt)
        {
            state = null;
            try
            {
                EnsureLegacyFiles(roleId: roleId, receipt: receipt);
                string path = GetMemoryPath(roleId: roleId);
                if (!File.Exists(path: path)) return AgentMemoryLoadStatus.NotFound;
                Persisted p = ReadPersisted(path: path);
                ValidateRecordIdentity(record: p, roleId: roleId);
                state = new AgentMemoryState
                {
                    LastSystemPrompt = p.lastSystemPrompt ?? "",
                    Memory = p.memory ?? "",
                    SystemPromptMemorySnapshot = p.systemPromptMemorySnapshot ?? "",
                    SystemPromptMemoryVersion = p.systemPromptMemoryVersion,
                    MaxMemoryVersions = p.maxMemoryVersions > 0
                        ? p.maxMemoryVersions
                        : AgentMemoryState.DefaultMaxMemoryVersions,
                    Versions = DeserializeVersions(versionsJson: p.versionsJson)
                };
                return AgentMemoryLoadStatus.Loaded;
            }
            catch (Exception ex)
            {
                // WHY: the file IS there, but what is inside it is unknown. This is not "no memory": a
                // caller that takes emptiness for the truth and saves would erase the document and every
                // version it holds.
                LogStorageFailure(operation: "load memory", ex: ex);
                return AgentMemoryLoadStatus.Failed;
            }
        }

        /// <summary>Reads the memory document; any defect in the file is an exception, not an empty document.</summary>
        private static Persisted ReadPersisted(string path)
        {
            string json = File.ReadAllText(path: path);
            JObject document = JObject.Parse(json: json);
            Persisted p = JsonUtility.FromJson<Persisted>(json: json);
            if (p == null) throw new InvalidDataException(message: "Memory document is empty or is not a JSON object.");

            JProperty identity = document.Property(name: "roleId");
            if (identity == null)
                p.roleId = null;
            else if (identity.Value.Type == JTokenType.String)
                p.roleId = identity.Value.Value<string>();
            else
                throw new InvalidDataException(message: "Memory record identity must be a string when present.");

            if (!string.IsNullOrWhiteSpace(value: p.versionsJson))
            {
                RequireEmbeddedArray(json: p.versionsJson, field: "memory versions");
                _ = JsonConvert.DeserializeObject<AgentMemoryVersionSnapshot[]>(value: p.versionsJson);
            }

            if (!string.IsNullOrWhiteSpace(value: p.transcriptEntriesJson))
            {
                RequireEmbeddedArray(json: p.transcriptEntriesJson, field: "legacy transcript");
                _ = JsonConvert.DeserializeObject<ConversationEntry[]>(value: p.transcriptEntriesJson);
            }

            if (!string.IsNullOrWhiteSpace(value: p.chatHistoryJson))
            {
                JObject chat = JObject.Parse(json: p.chatHistoryJson);
                if (!(chat[propertyName: "Items"] is JArray items))
                    throw new InvalidDataException(
                        message: "Embedded legacy chat history must contain an Items array.");
                foreach (JToken item in items)
                    if (!(item is JObject))
                        throw new InvalidDataException(
                            message: "Embedded legacy chat history contains an invalid record.");
                _ = JsonConvert.DeserializeObject<ChatMessageArrayWrapper>(value: p.chatHistoryJson);
            }

            return p;
        }

        private static void RequireEmbeddedArray(string json, string field)
        {
            JArray rows = JArray.Parse(json: json);
            foreach (JToken row in rows)
                if (!(row is JObject))
                    throw new InvalidDataException(message: $"Embedded {field} contains an invalid record.");
        }

        /// <inheritdoc />
        /// <remarks>
        /// Best-effort, as its <c>void</c> contract implies: a write failure goes to the log and no exception
        /// is propagated - the orchestrator calls this method for the prompt cache in the middle of a turn,
        /// and a disk failure must not bring that turn down. Callers who need the write's outcome use
        /// <see cref="SaveAsync"/> or <see cref="MutateAsync{TResult}"/>.
        /// </remarks>
        public void Save(string roleId, AgentMemoryState state)
        {
            MigrationReceipt receipt = new();
            bool queued = false;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                mutationGate.Wait();
                try
                {
                    _gate.Wait();
                    try
                    {
                        SaveCore(roleId: roleId, state: state, queueFlush: true, receipt: receipt);
                        queued = true;
                    }
                    catch (Exception ex)
                    {
                        LogStorageFailure(operation: "save memory", ex: ex);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }
            }

            if (!queued) SettleSyncMigration(receipt: receipt);
        }

        /// <summary>
        /// Async variant of <see cref="Save"/> that performs the atomic file write on the thread pool and
        /// returns after its persistence check. WebGL confirms automatic persistence is armed,
        /// without claiming that the browser's IndexedDB transaction has completed.
        /// </summary>
        /// <exception cref="IOException">The write failed or was not confirmed.</exception>
        public async Task SaveAsync(string roleId, AgentMemoryState state,
            CancellationToken cancellationToken = default)
        {
            MigrationReceipt receipt = new();
            bool wrote = false;
            Exception failure = null;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                await mutationGate.WaitAsync(token: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                try
                {
                    await _gate.WaitAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);
                    try
                    {
                        try
                        {
                            await RunOffThread(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                SaveCore(roleId: roleId, state: state, queueFlush: false, receipt: receipt);
                            }).ConfigureAwait(continueOnCapturedContext: false);
                            wrote = true;
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }

                await SettleAsync(receipt: receipt, wrote: wrote, failure: failure, operation: "save memory");
            }
        }

        /// <inheritdoc />
        /// <remarks>
        /// Checks persistence before returning the mutation result. WebGL confirms automatic persistence
        /// is armed, without claiming browser transaction completion. Any failure is an exception.
        /// </remarks>
        /// <exception cref="AgentMemoryLoadException">
        /// The role's document exists but is unreadable: the mutator does not run and the document is left
        /// untouched.
        /// </exception>
        /// <exception cref="IOException">The write failed or was not confirmed.</exception>
        public async Task<TResult> MutateAsync<TResult>(
            string roleId,
            Func<AgentMemoryState, TResult> mutator,
            CancellationToken cancellationToken = default)
        {
            if (mutator == null) throw new ArgumentNullException(paramName: nameof(mutator));

            TResult result = default;
            MigrationReceipt receipt = new();
            bool wrote = false;
            Exception failure = null;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                await mutationGate.WaitAsync(token: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                try
                {
                    await _gate.WaitAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);
                    try
                    {
                        try
                        {
                            result = await RunOffThread(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                AgentMemoryLoadStatus status =
                                    TryLoadDetailedCore(roleId: roleId, state: out AgentMemoryState state,
                                        receipt: receipt);
                                if (status == AgentMemoryLoadStatus.Failed)
                                    // WHY: this used to read `TryLoadCore(roleId) ?? new AgentMemoryState()`: a
                                    // transient read failure turned into a mutation of an EMPTY document, and then
                                    // a successful write replaced the real memory and all of its versions with it.
                                    throw new AgentMemoryLoadException(roleId: roleId);

                                state ??= new AgentMemoryState();
                                TResult mutated = mutator(arg: state);
                                SaveCore(roleId: roleId, state: state, queueFlush: false, receipt: receipt);
                                return mutated;
                            }).ConfigureAwait(continueOnCapturedContext: false);
                            wrote = true;
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }

                await SettleAsync(receipt: receipt, wrote: wrote, failure: failure, operation: "save memory");
            }

            return result;
        }

        /// <summary>
        /// Writes a complete memory state after validating any previous document. Unreadable source is
        /// preserved until explicit clear/repair. Exceptions propagate to the selected API boundary.
        /// </summary>
        private void SaveCore(string roleId, AgentMemoryState state, bool queueFlush, MigrationReceipt receipt)
        {
            state ??= new AgentMemoryState();
            EnsureLegacyFiles(roleId: roleId, receipt: receipt);
            string existingPath = GetMemoryPath(roleId: roleId);
            if (File.Exists(path: existingPath))
                ValidateRecordIdentity(record: ReadPersisted(path: existingPath), roleId: roleId);
            // WHY: a v1-format file may still carry the conversation in the document's fields. Move it out
            // into its own file BEFORE rewriting the document - otherwise Save would erase the student's
            // history along with those fields.
            EnsureHistoryLoaded(roleId: roleId, receipt: receipt);
            EnsureDir();
            Persisted p = new()
            {
                roleId = roleId,
                lastSystemPrompt = state.LastSystemPrompt,
                memory = state.Memory,
                systemPromptMemorySnapshot = state.SystemPromptMemorySnapshot,
                systemPromptMemoryVersion = state.SystemPromptMemoryVersion,
                maxMemoryVersions = state.MaxMemoryVersions,
                versionsJson = SerializeVersions(versions: state.Versions)
            };
            AtomicWriteAllText(path: GetMemoryPath(roleId: roleId), contents: JsonUtility.ToJson(obj: p));
            if (queueFlush) QueueFlush();
        }

        /// <inheritdoc />
        /// <remarks>
        /// Deletes the role's memory document (text, versions, prompt snapshot); the conversation lives in
        /// its own file and is left untouched. An unreadable document is deleted too: this is the only
        /// explicit way to give a role working memory back after its file was corrupted, and afterwards
        /// <see cref="TryLoadDetailed"/> honestly answers <see cref="AgentMemoryLoadStatus.NotFound"/>.
        /// </remarks>
        public void Clear(string roleId)
        {
            MigrationReceipt receipt = new();
            bool queued = false;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                mutationGate.Wait();
                try
                {
                    _gate.Wait();
                    try
                    {
                        queued = ClearCore(roleId: roleId, queueFlush: true, receipt: receipt);
                    }
                    catch (Exception ex)
                    {
                        LogStorageFailure(operation: "clear memory", ex: ex);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }
            }

            if (!queued) SettleSyncMigration(receipt: receipt);
        }

        /// <summary>
        /// Async variant of <see cref="Clear"/> that performs the file removal on the thread pool and
        /// returns after it is durable.
        /// </summary>
        /// <exception cref="IOException">The removal failed or was not confirmed.</exception>
        public async Task ClearAsync(string roleId, CancellationToken cancellationToken = default)
        {
            MigrationReceipt receipt = new();
            bool wrote = false;
            Exception failure = null;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                await mutationGate.WaitAsync(token: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                try
                {
                    await _gate.WaitAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);
                    try
                    {
                        try
                        {
                            await RunOffThread(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                ClearCore(roleId: roleId, queueFlush: false, receipt: receipt);
                            }).ConfigureAwait(continueOnCapturedContext: false);
                            wrote = true;
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }

                await SettleAsync(receipt: receipt, wrote: wrote, failure: failure, operation: "clear memory");
            }
        }

        private bool ClearCore(string roleId, bool queueFlush, MigrationReceipt receipt)
        {
            // WHY: first move the conversation out of the v1 file (if it lives there), and only then delete
            // the document.
            try
            {
                EnsureHistoryLoaded(roleId: roleId, receipt: receipt);
            }
            catch (InvalidDataException)
            {
            }

            string path = GetMemoryPath(roleId: roleId);
            if (!File.Exists(path: path)) return false;

            if (TryLoadDetailedCore(roleId: roleId, state: out _, receipt: receipt) == AgentMemoryLoadStatus.Failed)
                _log?.Warn(message: "[FileAgentMemoryStore] Removing an unreadable memory document on clear.");

            File.Delete(path: path);
            if (queueFlush) QueueFlush();
            return queueFlush;
        }

        #endregion

        #region Conversation history

        /// <inheritdoc />
        public void ClearChatHistory(string roleId)
        {
            MigrationReceipt receipt = new();
            bool queued = false;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                mutationGate.Wait();
                try
                {
                    _gate.Wait();
                    try
                    {
                        queued = ClearChatHistoryCore(roleId: roleId, queueFlush: true, receipt: receipt);
                    }
                    catch (Exception ex)
                    {
                        LogStorageFailure(operation: "clear chat history", ex: ex);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }
            }

            if (!queued) SettleSyncMigration(receipt: receipt);
        }

        /// <summary>
        /// Async variant of <see cref="ClearChatHistory"/> that performs the file removal on the thread
        /// pool and returns after it is durable.
        /// </summary>
        /// <exception cref="IOException">The removal failed or was not confirmed.</exception>
        public async Task ClearChatHistoryAsync(string roleId, CancellationToken cancellationToken = default)
        {
            MigrationReceipt receipt = new();
            bool wrote = false;
            Exception failure = null;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                await mutationGate.WaitAsync(token: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                try
                {
                    await _gate.WaitAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);
                    try
                    {
                        try
                        {
                            await RunOffThread(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                ClearChatHistoryCore(roleId: roleId, queueFlush: false, receipt: receipt);
                            }).ConfigureAwait(continueOnCapturedContext: false);
                            wrote = true;
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }

                await SettleAsync(receipt: receipt, wrote: wrote, failure: failure, operation: "clear chat history");
            }
        }

        private bool ClearChatHistoryCore(string roleId, bool queueFlush, MigrationReceipt receipt)
        {
            // WHY: the v1 migration must happen before the delete - otherwise the conversation would stay
            // in the memory document's fields and "resurrect" itself on the next access.
            EnsureHistoryLoaded(roleId: roleId, receipt: receipt);
            // A previous migration may have written history but failed to remove the legacy fields.
            // Remove those fields before deleting history, or the next store would resurrect it.
            string memoryPath = GetMemoryPath(roleId: roleId);
            if (File.Exists(path: memoryPath))
            {
                Persisted legacy = ReadPersisted(path: memoryPath);
                ValidateRecordIdentity(record: legacy, roleId: roleId);
                if (!string.IsNullOrEmpty(value: legacy.chatHistoryJson) ||
                    !string.IsNullOrEmpty(value: legacy.transcriptEntriesJson))
                {
                    legacy.chatHistoryJson = null;
                    legacy.transcriptEntriesJson = null;
                    legacy.roleId = roleId;
                    AtomicWriteAllText(path: memoryPath, contents: JsonUtility.ToJson(obj: legacy));
                }
            }

            string path = GetHistoryPath(roleId: roleId);
            if (!File.Exists(path: path))
            {
                _histories.Remove(key: roleId);
                _historyLeases[key: roleId].State.ClearRevision = AdvanceHistoryRevision(roleId: roleId);
                ReleaseHistoryLease(roleId: roleId);
                return false;
            }

            // WHY: the in-memory copy is dropped only after the file delete succeeded. The other way round
            // (forget first, delete second) turned a disk failure into a "successful" reset: reads returned
            // nothing while the file stayed put, and the history "resurrected" itself on the next load.
            File.Delete(path: path);
            _histories.Remove(key: roleId);
            _historyLeases[key: roleId].State.ClearRevision = AdvanceHistoryRevision(roleId: roleId);
            ReleaseHistoryLease(roleId: roleId);
            if (queueFlush) QueueFlush();
            return queueFlush;
        }

        /// <summary>
        /// Appends a chat message to the role's conversation. With <paramref name="persistToDisk"/> =
        /// <c>false</c> the message lives in this process only and never reaches the disk.
        /// </summary>
        /// <remarks>Best-effort, as its <c>void</c> contract implies: a write failure goes to the log and
        /// the file is rewritten from memory on the next successful write. For a confirmed write use
        /// <see cref="AppendChatMessageAsync"/>.</remarks>
        public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
        {
            AppendChatMessage(roleId: roleId, role: role, content: content, persistToDisk: persistToDisk,
                coveredThrough: null);
        }

        /// <inheritdoc />
        public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk, long coveredThrough)
        {
            AppendChatMessage(roleId: roleId, role: role, content: content, persistToDisk: persistToDisk,
                coveredThrough: (long?)coveredThrough);
        }

        private void AppendChatMessage(string roleId, string role, string content, bool persistToDisk,
            long? coveredThrough)
        {
            if (string.IsNullOrWhiteSpace(value: content)) return;

            // WHY: same as AppendTranscriptEntry: an empty role id would yield the shared stem
            // ".history.jsonl", where unrelated callers would mix together, and a null would break the call
            // with an exception out of SanitizedFileStem.
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            AgentHistoryTrimmedEventArgs? trimmed = null;
            MigrationReceipt receipt = new();
            bool covered = false;
            Exception failure = null;
            using MutationLease mutationGate = GetMutationGate(roleId: roleId);
            try
            {
                mutationGate.Wait();
                _gate.Wait();
                try
                {
                    AppendOutcome outcome = AppendLineCore(roleId: roleId, line: ChatLine(role: role, content: content, coveredThrough: coveredThrough),
                        persistToDisk: persistToDisk, queueFlush: true, swallowWriteFailure: true,
                        receipt: receipt);
                    trimmed = outcome.Trimmed;
                    covered = outcome.Wrote;
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                mutationGate.Release();
            }

            if (!covered) SettleSyncMigration(receipt: receipt);
            if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();

            RaiseTrimmed(trimmed: trimmed);
        }

        /// <summary>
        /// Async variant of <see cref="AppendChatMessage"/> that performs the file I/O on the thread pool
        /// and, when <paramref name="persistToDisk"/> is set, returns only after the write is durable.
        /// </summary>
        /// <exception cref="IOException">The write failed or was not confirmed.</exception>
        public async Task AppendChatMessageAsync(string roleId, string role, string content,
            bool persistToDisk = true, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(value: content)) return;

            // WHY: same as AppendChatMessage: an empty role id routes to nobody's file.
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            await AppendLineAsync(roleId: roleId, line: ChatLine(role: role, content: content),
                persistToDisk: persistToDisk, cancellationToken: cancellationToken);
        }

        /// <inheritdoc />
        /// <remarks>Best-effort, as its <c>void</c> contract implies, like <see cref="AppendChatMessage"/>.</remarks>
        public void AppendTranscriptEntry(string roleId, ConversationEntry entry, bool persistToDisk = true)
        {
            if (entry == null || string.IsNullOrWhiteSpace(value: roleId)) return;

            AgentHistoryTrimmedEventArgs? trimmed = null;
            MigrationReceipt receipt = new();
            bool covered = false;
            Exception failure = null;
            using MutationLease mutationGate = GetMutationGate(roleId: roleId);
            try
            {
                mutationGate.Wait();
                _gate.Wait();
                try
                {
                    AppendOutcome outcome =
                        AppendLineCore(roleId: roleId, line: TranscriptLine(entry: entry), persistToDisk: persistToDisk,
                            queueFlush: true, swallowWriteFailure: true, receipt: receipt);
                    trimmed = outcome.Trimmed;
                    covered = outcome.Wrote;
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                mutationGate.Release();
            }

            if (!covered) SettleSyncMigration(receipt: receipt);
            if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();

            RaiseTrimmed(trimmed: trimmed);
        }

        /// <summary>
        /// Async variant of <see cref="AppendTranscriptEntry"/> that performs the file I/O on the thread
        /// pool and, when <paramref name="persistToDisk"/> is set, returns only after the write is durable.
        /// </summary>
        /// <exception cref="IOException">The write failed or was not confirmed.</exception>
        public async Task AppendTranscriptEntryAsync(string roleId, ConversationEntry entry,
            bool persistToDisk = true, CancellationToken cancellationToken = default)
        {
            if (entry == null || string.IsNullOrWhiteSpace(value: roleId)) return;

            await AppendLineAsync(roleId: roleId, line: TranscriptLine(entry: entry), persistToDisk: persistToDisk,
                cancellationToken: cancellationToken);
        }

        private async Task AppendLineAsync(string roleId, HistoryLine line, bool persistToDisk,
            CancellationToken cancellationToken)
        {
            SynchronizationContext callbackContext = SynchronizationContext.Current;
            AgentHistoryTrimmedEventArgs? trimmed = null;
            AppendOutcome outcome = default;
            MigrationReceipt receipt = new();
            Exception failure = null;
            using (MutationLease mutationGate = GetMutationGate(roleId: roleId))
            {
                await mutationGate.WaitAsync(token: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                try
                {
                    await _gate.WaitAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);
                    try
                    {
                        try
                        {
                            outcome = await RunOffThread(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                return AppendLineCore(roleId: roleId, line: line, persistToDisk: persistToDisk,
                                    queueFlush: false, swallowWriteFailure: false, receipt: receipt);
                            }).ConfigureAwait(continueOnCapturedContext: false);
                            trimmed = outcome.Trimmed;
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                finally
                {
                    mutationGate.Release();
                }

                // WHY: a host callback must not skip settlement of an observed write or replace its primary failure.
                Exception callbackFailure = null;
                try
                {
                    await RaiseTrimmedAsync(trimmed: trimmed, callbackContext: callbackContext);
                }
                catch (Exception ex)
                {
                    callbackFailure = ex;
                }

                await SettleAsync(receipt: receipt, wrote: outcome.Wrote, failure: failure,
                    operation: "append conversation history");
                if (callbackFailure != null) ExceptionDispatchInfo.Capture(source: callbackFailure).Throw();
            }
        }

        private static HistoryLine ChatLine(string role, string content, long? coveredThrough = null)
        {
            // WHY: the timestamp unit is the same one the ChatMessage constructor and InMemoryAgentMemoryStore
            // use (Unix seconds); the file store used to write milliseconds, so the unit depended on which
            // implementation you got.
            ChatMessage message = new(role: role ?? "", content: content);
            return new HistoryLine
            {
                Kind = (int)MapSpeakerKind(role: message.Role),
                Key = message.Role,
                Content = message.Content,
                Timestamp = message.Timestamp,
                IsChatMessage = true,
                CoveredThrough = coveredThrough
            };
        }

        private static HistoryLine TranscriptLine(ConversationEntry entry)
        {
            return new HistoryLine
            {
                Kind = (int)entry.Kind,
                Key = entry.Key ?? "",
                Content = entry.Content ?? "",
                CallId = string.IsNullOrEmpty(value: entry.CallId) ? null : entry.CallId,
                Timestamp = entry.Timestamp,
                IsChatMessage = false
            };
        }

        /// <summary>
        /// Adds a row to the role's in-memory history and, when that row is meant for the disk, to the file
        /// as well. Returns a description of the trim (if one happened) so that the caller raises the event
        /// outside the locks.
        /// </summary>
        /// <param name="swallowWriteFailure">
        /// The synchronous contract: a write failure goes to the log and to
        /// <see cref="RoleHistory.NeedsRewrite"/>. The async contract propagates the exception instead.
        /// </param>
        private AppendOutcome AppendLineCore(string roleId, HistoryLine line, bool persistToDisk,
            bool queueFlush, bool swallowWriteFailure, MigrationReceipt receipt)
        {
            RoleHistory previous = EnsureHistoryLoaded(roleId: roleId, receipt: receipt);
            // Trimming mutates line flags as well as counts. Work on a private candidate so a failed
            // confirmed append leaves both the previous cache and the durable view unchanged.
            RoleHistory history = CopyHistory(source: previous);
            long lastOrder = 0;
            foreach (HistoryLine retained in history.Lines) lastOrder = Math.Max(val1: lastOrder, val2: retained.Order);
            HistoryPathState pathState = _historyLeases[key: roleId].State;
            line.Order = pathState.Order = Math.Max(val1: pathState.Order, val2: lastOrder) + 1;
            line.Persisted = persistToDisk;
            if (line.IsChatMessage)
            {
                long? priorCoverage = ResolveCoveredThrough(history: history);
                if (priorCoverage.HasValue)
                    line.CoveredThrough = Math.Max(val1: priorCoverage.Value,
                        val2: line.CoveredThrough ?? long.MinValue);
            }
            Track(history: history, line: line);

            AgentHistoryTrimmedEventArgs? trimmed = TrimRetained(history: history, keepNewest: true);
            // WHY: a role's first trim goes to the log right away, without waiting for a file compaction:
            // otherwise the first lost turns (including those of a role whose history lives in the process
            // only) disappear silently.
            if (!persistToDisk)
            {
                if (trimmed.HasValue && !history.TrimLogged) LogTrim(history: history, trimmed: trimmed.Value);
                _histories[key: roleId] = history;
                return new AppendOutcome(trimmed: trimmed, wrote: false);
            }

            try
            {
                bool compactNow = !history.LoadFailed &&
                                  (history.NeedsRewrite ||
                                   history.FileLineCount - history.PersistedCount >= CompactionSlack ||
                                   history.FileBytesUpperBound + line.RetentionBytes > MaxRetainedHistoryBytes);
                if (compactNow)
                {
                    RewriteHistoryFile(roleId: roleId, history: history);
                }
                else
                {
                    AppendHistoryLine(roleId: roleId, line: line);
                    history.FileLineCount++;
                    history.FileBytesUpperBound += line.RetentionBytes;
                }

                if (trimmed.HasValue && (compactNow || !history.TrimLogged))
                    LogTrim(history: history, trimmed: trimmed.Value);

                foreach (HistoryLine retained in history.Lines) retained.PendingWrite = false;
                history.Revision = AdvanceHistoryRevision(roleId: roleId);
                _histories[key: roleId] = history;

                if (queueFlush) QueueFlush();
                return new AppendOutcome(trimmed: trimmed, wrote: true);
            }
            catch (Exception ex) when (swallowWriteFailure)
            {
                // WHY: the row is already in memory and marked as meant for the disk; the next successful
                // write rewrites the whole file from memory and puts the row back on disk.
                history.NeedsRewrite = true;
                line.PendingWrite = true;
                _histories[key: roleId] = history;
                if (trimmed.HasValue && !history.TrimLogged) LogTrim(history: history, trimmed: trimmed.Value);
                LogStorageFailure(operation: "append conversation history", ex: ex);
                return new AppendOutcome(trimmed: trimmed, wrote: false);
            }
        }

        private static RoleHistory CopyHistory(RoleHistory source)
        {
            RoleHistory copy = new()
            {
                ChatCount = source.ChatCount,
                TranscriptCount = source.TranscriptCount,
                PersistedCount = source.PersistedCount,
                FileLineCount = source.FileLineCount,
                RetainedBytes = source.RetainedBytes,
                FileBytesUpperBound = source.FileBytesUpperBound,
                NeedsRewrite = source.NeedsRewrite,
                LoadFailed = source.LoadFailed,
                TrimLogged = source.TrimLogged,
                Revision = source.Revision
            };
            foreach (HistoryLine line in source.Lines)
                copy.Lines.Add(item: new HistoryLine
                {
                    Kind = line.Kind, Key = line.Key, Content = line.Content, CallId = line.CallId,
                    Timestamp = line.Timestamp, Order = line.Order, IsChatMessage = line.IsChatMessage,
                    CoveredThrough = line.CoveredThrough,
                    Persisted = line.Persisted, PendingWrite = line.PendingWrite,
                    InChatView = line.InChatView, InTranscriptView = line.InTranscriptView
                });
            return copy;
        }

        /// <summary>Puts a new (or just-loaded) row into both windows and updates the counters.</summary>
        private static void Track(RoleHistory history, HistoryLine line)
        {
            line.InChatView = line.IsChatMessage;
            line.InTranscriptView = true;
            history.Lines.Add(item: line);
            history.RetainedBytes += line.RetentionBytes;
            history.TranscriptCount++;
            if (line.IsChatMessage) history.ChatCount++;

            if (line.Persisted) history.PersistedCount++;
        }

        private static long? ResolveCoveredThrough(RoleHistory history)
        {
            for (int i = history.Lines.Count - 1; i >= 0; i--)
                if (history.Lines[index: i].CoveredThrough.HasValue)
                    return history.Lines[index: i].CoveredThrough;
            return null;
        }

        /// <summary>
        /// Maintains two windows over one list: the last <see cref="MaxChatHistoryMessages"/> chat messages
        /// and the last <see cref="MaxTranscriptEntries"/> transcript rows. Falling out of a window is what
        /// the reader sees, and that is exactly what counts as a trim and reaches the event; a row is
        /// physically removed only once neither window needs it any more. A chat message older than the
        /// transcript window stays alive until it falls out of the chat window - precisely how the two
        /// independent copies used to live.
        /// </summary>
        private AgentHistoryTrimmedEventArgs? TrimRetained(RoleHistory history, bool keepNewest = false)
        {
            List<HistoryLine> lines = history.Lines;
            long coverage = ResolveCoveredThrough(history: history) ?? long.MaxValue;
            int droppedChat = 0;
            for (int i = 0; i < lines.Count && history.ChatCount > _maxChatHistoryMessages; i++)
            {
                if (lines[index: i].Order > coverage) break;
                if (!lines[index: i].InChatView) continue;

                lines[index: i].InChatView = false;
                history.ChatCount--;
                droppedChat++;
            }

            int droppedTranscript = 0;
            for (int i = 0; i < lines.Count && history.TranscriptCount > _maxTranscriptEntries; i++)
            {
                if (!lines[index: i].InTranscriptView) continue;

                lines[index: i].InTranscriptView = false;
                history.TranscriptCount--;
                droppedTranscript++;
            }

            if (history.RetainedBytes > MaxRetainedHistoryBytes - HistoryPreambleBytes)
            {
                long remaining = history.RetainedBytes;
                foreach (HistoryLine line in lines)
                    if (!line.InChatView && !line.InTranscriptView) remaining -= line.RetentionBytes;

                int evictableCount = keepNewest ? lines.Count - 1 : lines.Count;
                for (int i = 0; i < evictableCount && remaining > MaxRetainedHistoryBytes - HistoryPreambleBytes; i++)
                {
                    HistoryLine line = lines[index: i];
                    if ((!line.InChatView && !line.InTranscriptView) || (line.InChatView && line.Order > coverage))
                        continue;

                    if (line.InChatView)
                    {
                        line.InChatView = false;
                        history.ChatCount--;
                        droppedChat++;
                    }
                    if (line.InTranscriptView)
                    {
                        line.InTranscriptView = false;
                        history.TranscriptCount--;
                        droppedTranscript++;
                    }
                    remaining -= line.RetentionBytes;
                    history.NeedsRewrite |= line.Persisted;
                }

                if (remaining > MaxRetainedHistoryBytes - HistoryPreambleBytes)
                    throw new IOException(message: "The conversation history byte limit would discard an uncovered or new message.");
            }

            if (droppedChat == 0 && droppedTranscript == 0) return null;

            int write = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                HistoryLine line = lines[index: i];
                if (line.InChatView || line.InTranscriptView)
                {
                    lines[index: write++] = line;
                    continue;
                }

                if (line.Persisted) history.PersistedCount--;
                history.RetainedBytes -= line.RetentionBytes;
            }

            lines.RemoveRange(index: write, count: lines.Count - write);
            return new AgentHistoryTrimmedEventArgs(
                droppedChatMessages: droppedChat,
                droppedTranscriptEntries: droppedTranscript,
                retainedChatMessages: history.ChatCount,
                retainedTranscriptEntries: history.TranscriptCount,
                maxChatHistoryMessages: _maxChatHistoryMessages,
                maxTranscriptEntries: _maxTranscriptEntries);
        }

        private void LogTrim(RoleHistory history, AgentHistoryTrimmedEventArgs trimmed)
        {
            history.TrimLogged = true;
            _log?.Warn(
                message: "[FileAgentMemoryStore] Conversation history of one role reached its cap: " +
                         $"{trimmed.DroppedChatMessages} chat message(s) / {trimmed.DroppedTranscriptEntries} transcript " +
                         $"row(s) dropped (caps: {_maxChatHistoryMessages} chat messages, {_maxTranscriptEntries} transcript " +
                         "rows). Older turns are gone from this role's history; raise the caps on CoreAILifetimeScope " +
                         "(SetConversationHistoryCaps) if the host must keep them.");
        }

        private void RaiseTrimmed(AgentHistoryTrimmedEventArgs? trimmed)
        {
            if (trimmed.HasValue) HistoryTrimmed?.Invoke(obj: trimmed.Value);
        }

        private Task RaiseTrimmedAsync(AgentHistoryTrimmedEventArgs? trimmed, SynchronizationContext callbackContext)
        {
            // WHY: Disk IO and lock release must not wait for Unity's main thread: a synchronous
            // read there could be waiting for these locks. Only host callbacks return to that context,
            // after the locks are free. WebGL executes IO inline and retains its original context.
            if (!trimmed.HasValue || callbackContext == null ||
                ReferenceEquals(objA: callbackContext, objB: SynchronizationContext.Current))
            {
                RaiseTrimmed(trimmed: trimmed);
                return Task.CompletedTask;
            }

            // WHY: no RunContinuationsAsynchronously — it forces the continuation onto the thread pool,
            // which does not exist in WebGL and hangs forever. Inlining is safe here: TrySetResult runs
            // inside the Post callback above, after both gates are already released (see the WHY above).
            TaskCompletionSource<bool> completion = new();
            callbackContext.Post(_ =>
            {
                try
                {
                    RaiseTrimmed(trimmed: trimmed);
                    completion.TrySetResult(result: true);
                }
                catch (Exception error)
                {
                    completion.TrySetException(exception: error);
                }
            }, state: null);
            return completion.Task;
        }

        /// <inheritdoc />
        public IReadOnlyList<ConversationEntry> GetTranscriptEntries(string roleId, int maxEntries)
        {
            MigrationReceipt receipt = new();
            IReadOnlyList<ConversationEntry> result = Array.Empty<ConversationEntry>();
            Exception failure = null;
            try
            {
                using MutationLease mutationGate = GetMutationGate(roleId: roleId);
                mutationGate.Wait();
                _gate.Wait();
                try
                {
                    RoleHistory history = EnsureHistoryLoaded(roleId: roleId, receipt: receipt);
                    List<HistoryLine> lines = history.Lines;
                    // WHY: rows outside the transcript window are always older than rows inside it (rows leave
                    // the window from the head and the order never changes), so the window is the tail of the
                    // list, TranscriptCount rows long.
                    int take = maxEntries > 0
                        ? Math.Min(val1: maxEntries, val2: history.TranscriptCount)
                        : history.TranscriptCount;
                    if (take > 0)
                    {
                        List<ConversationEntry> entries = new(capacity: take);
                        for (int i = lines.Count - take; i < lines.Count; i++)
                        {
                            HistoryLine line = lines[index: i];
                            entries.Add(item: new ConversationEntry
                            {
                                Kind = (ConversationEntryKind)line.Kind,
                                Key = line.Key ?? "",
                                Content = line.Content ?? "",
                                CallId = line.CallId ?? "",
                                Timestamp = line.Timestamp
                            });
                        }

                        result = entries;
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            SettleSyncMigration(receipt: receipt);
            if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();
            return result;
        }

        /// <summary>
        /// Returns the latest chat messages for a role, optionally capped to the requested count.
        /// </summary>
        public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
        {
            MigrationReceipt receipt = new();
            ChatMessage[] result = Array.Empty<ChatMessage>();
            Exception failure = null;
            try
            {
                using MutationLease mutationGate = GetMutationGate(roleId: roleId);
                mutationGate.Wait();
                _gate.Wait();
                try
                {
                    RoleHistory history = EnsureHistoryLoaded(roleId: roleId, receipt: receipt);
                    int take = maxMessages > 0
                        ? Math.Min(val1: maxMessages, val2: history.ChatCount)
                        : history.ChatCount;
                    if (take > 0)
                    {
                        ChatMessage[] messages = new ChatMessage[take];
                        int write = take - 1;
                        for (int i = history.Lines.Count - 1; i >= 0 && write >= 0; i--)
                        {
                            HistoryLine line = history.Lines[index: i];
                            if (!line.InChatView) continue;

                            messages[write--] = new ChatMessage
                            {
                                Role = line.Key,
                                Content = line.Content,
                                Timestamp = line.Timestamp,
                                Sequence = line.Order
                            };
                        }

                        result = messages;
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            SettleSyncMigration(receipt: receipt);
            if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();
            return result;
        }

        /// <summary>
        /// Loads the role's conversation on first access: from <c>.history.jsonl</c>, or, when that file
        /// does not exist, by migrating it out of the v1-format memory document's fields.
        /// </summary>
        private RoleHistory EnsureHistoryLoaded(string roleId, MigrationReceipt receipt)
        {
            EnsureLegacyFiles(roleId: roleId, receipt: receipt);
            using SharedPathStateRegistry<HistoryPathState>.Lease readLease =
                MutationLocks.Acquire(path: GetMemoryPath(roleId: roleId));
            long revision = readLease.State.Revision;
            if (_histories.TryGetValue(key: roleId, value: out RoleHistory cached) && cached.Revision == revision)
                return cached;

            RoleHistory history = new() { Revision = revision, TrimLogged = cached?.TrimLogged ?? false };
            string historyPath = GetHistoryPath(roleId: roleId);
            if (File.Exists(path: historyPath))
                LoadHistoryFile(history: history, path: historyPath);
            else
                MigrateLegacyConversation(roleId: roleId, history: history, receipt: receipt);

            if (history.LoadFailed && cached != null)
                // A peer changed the file but it is temporarily unreadable. Retain our recoverable
                // cache and retry on the next access; never overwrite an unknown disk snapshot.
                throw new IOException(message: "The current conversation history could not be reloaded.");

            long clearedAt = readLease.State.ClearRevision;
            if (cached != null && cached.Revision >= clearedAt)
                foreach (HistoryLine local in cached.Lines)
                    if (!local.Persisted || local.PendingWrite)
                    {
                        Track(history: history, line: local);
                        // Insert the local row at its original position relative to peer commits.
                        // Moving only this row preserves the order of legacy rows with order zero.
                        int index = history.Lines.Count - 1;
                        while (index > 0 && history.Lines[index: index - 1].Order > local.Order)
                        {
                            history.Lines[index: index] = history.Lines[index: index - 1];
                            index--;
                        }

                        history.Lines[index: index] = local;
                        history.NeedsRewrite |= local.PendingWrite;
                    }

            TrimRetained(history: history);
            RetainHistoryLease(roleId: roleId);
            _histories[key: roleId] = history;
            Volatile.Write(location: ref _residentHistoryCount, value: _histories.Count);
            return history;
        }

        private void LoadHistoryFile(RoleHistory history, string path)
        {
            string[] rawLines;
            try
            {
                history.FileBytesUpperBound = new FileInfo(fileName: path).Length;
                rawLines = File.ReadAllLines(path: path);
            }
            catch (Exception ex)
            {
                // WHY: the file's contents are unknown - it must not be rewritten from memory (see LoadFailed).
                history.LoadFailed = true;
                LogStorageFailure(operation: "read conversation history", ex: ex);
                return;
            }

            int unreadable = 0;
            foreach (string raw in rawLines)
            {
                if (string.IsNullOrWhiteSpace(value: raw)) continue;

                history.FileLineCount++;
                HistoryLine line = null;
                try
                {
                    line = JsonConvert.DeserializeObject<HistoryLine>(value: raw, settings: HistoryJson);
                }
                catch (JsonException)
                {
                    line = null;
                }

                if (line == null)
                {
                    unreadable++;
                    continue;
                }

                if (line.Order == 0)
                {
                    // WHY: Old rows come before all rows with an existing positive order.
                    line.Order = long.MinValue + history.FileLineCount;
                    history.NeedsRewrite = true;
                }
                line.Persisted = true;
                Track(history: history, line: line);
            }

            if (unreadable > 0)
            {
                // WHY: a truncated line is the trace of an interrupted syncfs or a partial write. It is
                // skipped, the rest is read, and the file is rewritten from scratch on the next write.
                history.NeedsRewrite = true;
                _log?.Warn(
                    message:
                    $"[FileAgentMemoryStore] Skipped {unreadable} unreadable line(s) in one role's conversation " +
                    "history; the file will be rewritten on the next write.");
            }
        }

        /// <summary>
        /// The v1 format stored the conversation inside the memory document twice: the flat chat in
        /// <c>chatHistoryJson</c> (JsonUtility) and the transcript in <c>transcriptEntriesJson</c>
        /// (Newtonsoft). This merges them into a single list of rows: a transcript entry matching the next
        /// chat message by role, text and timestamp IS that same message (one row carrying the chat flag);
        /// everything else becomes a transcript-only row. Chat without a transcript (the oldest format)
        /// becomes chat rows.
        /// </summary>
        private void MigrateLegacyConversation(string roleId, RoleHistory history, MigrationReceipt receipt)
        {
            string memoryPath = GetMemoryPath(roleId: roleId);
            if (!File.Exists(path: memoryPath)) return;

            Persisted p;
            try
            {
                _ = JObject.Parse(json: File.ReadAllText(path: memoryPath));
            }
            catch (JsonException ex)
            {
                // WHY: independent history appends do not replace an unreadable outer memory document.
                LogStorageFailure(operation: "inspect legacy memory document", ex: ex);
                return;
            }

            try
            {
                p = ReadPersisted(path: memoryPath);
                ValidateRecordIdentity(record: p, roleId: roleId);
            }
            catch (Exception ex)
            {
                // WHY: the v1 document does not read - the conversation inside it is just as unreachable as
                // the memory. Leave the document alone: TryLoadDetailed reports its state (Failed).
                LogStorageFailure(operation: "migrate legacy conversation", ex: ex);
                throw new InvalidDataException(message: "Legacy conversation is unreadable; its source was preserved.",
                    innerException: ex);
            }

            if (string.IsNullOrEmpty(value: p.chatHistoryJson) &&
                string.IsNullOrEmpty(value: p.transcriptEntriesJson)) return;

            List<ChatMessage> chat = new();
            if (!string.IsNullOrEmpty(value: p.chatHistoryJson))
                try
                {
                    ChatMessageArrayWrapper wrapper =
                        JsonUtility.FromJson<ChatMessageArrayWrapper>(json: p.chatHistoryJson);
                    if (wrapper.Items != null) chat.AddRange(collection: wrapper.Items);
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException(
                        message: "Embedded legacy chat history is corrupt; its source was preserved.",
                        innerException: ex);
                }

            List<ConversationEntry> transcript = new();
            if (!string.IsNullOrEmpty(value: p.transcriptEntriesJson))
                try
                {
                    List<ConversationEntry> loaded =
                        JsonConvert.DeserializeObject<List<ConversationEntry>>(value: p.transcriptEntriesJson);
                    if (loaded != null) transcript.AddRange(collection: loaded);
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException(
                        message: "Embedded legacy transcript is corrupt; its source was preserved.",
                        innerException: ex);
                }

            int chatCursor = 0;
            foreach (ConversationEntry entry in transcript)
            {
                if (entry == null) continue;

                bool isChat = chatCursor < chat.Count && SameMessage(message: chat[index: chatCursor], entry: entry);
                if (isChat) chatCursor++;

                Track(history: history, line: new HistoryLine
                {
                    Kind = (int)entry.Kind,
                    Key = entry.Key ?? "",
                    Content = entry.Content ?? "",
                    CallId = string.IsNullOrEmpty(value: entry.CallId) ? null : entry.CallId,
                    Timestamp = NormalizeToUnixSeconds(timestamp: entry.Timestamp),
                    IsChatMessage = isChat
                });
            }

            for (; chatCursor < chat.Count; chatCursor++)
            {
                ChatMessage message = chat[index: chatCursor];
                Track(history: history, line: new HistoryLine
                {
                    Kind = (int)MapSpeakerKind(role: message.Role),
                    Key = message.Role ?? "",
                    Content = message.Content ?? "",
                    Timestamp = NormalizeToUnixSeconds(timestamp: message.Timestamp),
                    IsChatMessage = true
                });
            }

            for (int i = 0; i < history.Lines.Count; i++)
                history.Lines[index: i].Order = long.MinValue + i + 1;

            TrimRetained(history: history);
            RewriteHistoryFile(roleId: roleId, history: history);
            receipt?.ObserveMutation();

            // WHY: the conversation now lives in its own file; the memory document is rewritten without the
            // v1 fields so that the migration does not repeat itself and Save does not carry them further.
            p.chatHistoryJson = null;
            p.transcriptEntriesJson = null;
            p.roleId = roleId;
            AtomicWriteAllText(path: memoryPath, contents: JsonUtility.ToJson(obj: p));
            receipt?.ObserveMutation();
            _log?.Info(message: "[FileAgentMemoryStore] Migrated one role's conversation from the v1 memory document " +
                                "into its own history file.");
        }

        private static bool SameMessage(ChatMessage message, ConversationEntry entry)
        {
            return string.Equals(a: message.Role ?? "", b: entry.Key ?? "", comparisonType: StringComparison.Ordinal) &&
                   string.Equals(a: message.Content ?? "", b: entry.Content ?? "",
                       comparisonType: StringComparison.Ordinal) &&
                   NormalizeToUnixSeconds(timestamp: message.Timestamp) ==
                   NormalizeToUnixSeconds(timestamp: entry.Timestamp);
        }

        /// <summary>
        /// The v1 format wrote milliseconds into chat timestamps. Unix seconds will not pass 10^11 for
        /// another three thousand years, while milliseconds crossed it back in 1973 - the boundary is
        /// unambiguous.
        /// </summary>
        private static long NormalizeToUnixSeconds(long timestamp)
        {
            return timestamp > 100_000_000_000L ? timestamp / 1000L : timestamp;
        }

        private static ConversationEntryKind MapSpeakerKind(string role)
        {
            if (string.Equals(a: role, b: "assistant", comparisonType: StringComparison.OrdinalIgnoreCase))
                return ConversationEntryKind.Assistant;

            return ConversationEntryKind.User;
        }

        [Serializable]
        private struct ChatMessageArrayWrapper
        {
            public ChatMessage[] Items;
        }

        private void AppendHistoryLine(string roleId, HistoryLine line)
        {
            using RuntimeLongFrame.Measurement work = RuntimeLongFrame.Measure(work: RuntimeFrameWork.HistoryWrite);
            EnsureDir();
            byte[] bytes =
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(
                    s: JsonConvert.SerializeObject(value: line, settings: HistoryJson) + "\n");
            using FileStream file = new(path: GetHistoryPath(roleId: roleId), mode: FileMode.OpenOrCreate,
                access: FileAccess.Write,
                share: FileShare.Read);
            long originalLength = file.Length;
            if (originalLength > MaxRetainedHistoryBytes - bytes.Length)
                throw new IOException(message: "The existing history file is too large to append safely.");

            try
            {
                file.Position = originalLength;
                file.Write(array: bytes, offset: 0, count: bytes.Length);
                file.Flush();
            }
            catch
            {
                // A failed write may have appended a partial JSON record. Restore the last durable
                // boundary before allowing a retry, otherwise a later append could duplicate it.
                file.SetLength(value: originalLength);
                throw;
            }
        }

        /// <summary>Rewrites the conversation file from memory: only the rows meant for the disk.</summary>
        private void RewriteHistoryFile(string roleId, RoleHistory history)
        {
            using RuntimeLongFrame.Measurement work = RuntimeLongFrame.Measure(work: RuntimeFrameWork.HistoryWrite);
            EnsureDir();
            StringBuilder sb = new(capacity: history.PersistedCount * 128);
            long bytesUpperBound = HistoryPreambleBytes;
            foreach (HistoryLine line in history.Lines)
            {
                if (!line.Persisted) continue;

                sb.Append(value: JsonConvert.SerializeObject(value: line, settings: HistoryJson)).Append(value: '\n');
                bytesUpperBound += line.RetentionBytes;
            }

            AtomicWriteAllText(path: GetHistoryPath(roleId: roleId), contents: sb.ToString());
            history.FileLineCount = history.PersistedCount;
            history.FileBytesUpperBound = bytesUpperBound;
            history.NeedsRewrite = false;
        }

        #endregion

        #region Paths, files, logging

        private string GetMemoryPath(string roleId)
        {
            return EnsureWithinRoot(combinedPath: Path.Combine(path1: _dir,
                path2: $"{SanitizedFileStem(roleId: roleId)}.json"));
        }

        private string GetHistoryPath(string roleId)
        {
            return EnsureWithinRoot(combinedPath: Path.Combine(path1: _dir,
                path2: $"{SanitizedFileStem(roleId: roleId)}.history.jsonl"));
        }

        private MutationLease GetMutationGate(string roleId)
        {
            lock (_lifeLock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(FileAgentMemoryStore));
                _activeOperations++;
            }

            try
            {
                return new MutationLease(owner: this,
                    lease: MutationLocks.Acquire(path: GetMemoryPath(roleId: roleId)));
            }
            catch
            {
                ExitOperation();
                throw;
            }
        }

        private sealed class MutationLease : IDisposable
        {
            private FileAgentMemoryStore _owner;
            private readonly SharedPathStateRegistry<HistoryPathState>.Lease _lease;
            private bool _held;

            internal MutationLease(FileAgentMemoryStore owner, SharedPathStateRegistry<HistoryPathState>.Lease lease)
            {
                _owner = owner;
                _lease = lease;
            }

            internal void Wait()
            {
                _lease.State.Gate.Wait();
                _held = true;
            }

            internal async Task WaitAsync(CancellationToken token)
            {
                await _lease.State.Gate.WaitAsync(cancellationToken: token)
                    .ConfigureAwait(continueOnCapturedContext: false);
                _held = true;
            }

            internal void Release()
            {
                if (_held)
                {
                    _held = false;
                    _lease.State.Gate.Release();
                }
            }

            public void Dispose()
            {
                FileAgentMemoryStore owner = Interlocked.Exchange(location1: ref _owner, value: null);
                if (owner == null) return;
                Release();
                _lease.Dispose();
                owner.ExitOperation();
            }
        }

        private long AdvanceHistoryRevision(string roleId)
        {
            return ++_historyLeases[key: roleId].State.Revision;
        }

        private void RetainHistoryLease(string roleId)
        {
            if (_historyLeases.ContainsKey(key: roleId)) return;
            if (_historyLeases.Count >= _maxResidentHistories)
            {
                string victim = null;
                foreach (KeyValuePair<string, RoleHistory> pair in _histories)
                {
                    bool evictable = !pair.Value.LoadFailed;
                    foreach (HistoryLine line in pair.Value.Lines)
                        evictable &= line.Persisted && !line.PendingWrite;
                    if (evictable)
                    {
                        victim = pair.Key;
                        break;
                    }
                }

                if (victim == null)
                    throw new InvalidOperationException(
                        message:
                        "Resident history capacity contains unsaved or transient data; persist or clear a partition before admitting another.");
                _histories.Remove(key: victim);
                ReleaseHistoryLease(roleId: victim);
            }

            _historyLeases[key: roleId] = MutationLocks.Acquire(path: GetMemoryPath(roleId: roleId));
        }

        private void ReleaseHistoryLease(string roleId)
        {
            if (_historyLeases.TryGetValue(key: roleId,
                    value: out SharedPathStateRegistry<HistoryPathState>.Lease lease))
            {
                _historyLeases.Remove(key: roleId);
                lease.Dispose();
            }

            Volatile.Write(location: ref _residentHistoryCount, value: _histories.Count);
        }

        private string EnsureWithinRoot(string combinedPath)
        {
            string root = Path.GetFullPath(path: _dir)
                              .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(path: combinedPath);
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!fullPath.StartsWith(value: root, comparisonType: comparison))
                throw new InvalidOperationException(
                    message: "[FileAgentMemoryStore] Role id resolves outside the store root.");
            return fullPath;
        }

        /// <summary>Rejects new calls and releases owned caches after every admitted operation has settled.</summary>
        public void Dispose()
        {
            lock (_lifeLock)
            {
                _disposed = true;
                if (_activeOperations == 0) ReleaseResources();
            }
        }

        private void ExitOperation()
        {
            lock (_lifeLock)
            {
                _activeOperations--;
                if (_disposed && _activeOperations == 0) ReleaseResources();
            }
        }

        private bool _resourcesReleased;

        private void ReleaseResources()
        {
            if (_resourcesReleased) return;
            _resourcesReleased = true;
            _histories.Clear();
            foreach (SharedPathStateRegistry<HistoryPathState>.Lease lease in _historyLeases.Values) lease.Dispose();
            _historyLeases.Clear();
            Volatile.Write(location: ref _residentHistoryCount, value: 0);
            _gate.Dispose();
        }

        private static string SanitizedFileStem(string roleId)
        {
            return AgentMemoryFileKey.FileStem(roleId: roleId);
        }

        private static void ValidateRecordIdentity(Persisted record, string roleId)
        {
            if (record.roleId != null &&
                !string.Equals(a: record.roleId, b: roleId, comparisonType: StringComparison.Ordinal))
                throw new InvalidDataException(message: "Memory record identity does not match its requested key.");
        }

        private void EnsureLegacyFiles(string roleId, MigrationReceipt receipt)
        {
            AgentMemoryFileKey.MigrateLegacy(directory: _dir, roleId: roleId, extension: ".json", path =>
            {
                Persisted record = ReadPersisted(path: path);
                ValidateRecordIdentity(record: record, roleId: roleId);
                if (string.IsNullOrEmpty(value: record.roleId) &&
                    !AgentMemoryFileKey.CanAdoptUntaggedLegacy(roleId: roleId, path: path, extension: ".json"))
                    throw new InvalidDataException(
                        message: "Legacy memory identity is ambiguous; explicit identity repair is required.");
            }, receipt: receipt, beforeMutation: null);
            AgentMemoryFileKey.MigrateLegacy(directory: _dir, roleId: roleId, extension: ".history.jsonl", path =>
            {
                if (!AgentMemoryFileKey.CanAdoptUntaggedLegacy(roleId: roleId, path: path, extension: ".history.jsonl"))
                    throw new InvalidDataException(
                        message: "Legacy history identity is ambiguous; explicit identity repair is required.");
                foreach (string line in File.ReadLines(path: path))
                    if (!string.IsNullOrWhiteSpace(value: line) &&
                        JsonConvert.DeserializeObject<HistoryLine>(value: line, settings: HistoryJson) == null)
                        throw new InvalidDataException(message: "Legacy history contains an invalid record.");
            }, receipt: receipt, beforeMutation: null);
        }

        private void EnsureDir()
        {
            if (!Directory.Exists(path: _dir)) Directory.CreateDirectory(path: _dir);
        }

        /// <summary>
        /// Serializes the memory version audit trail to a JSON string for storage in the
        /// JsonUtility-backed <see cref="Persisted"/> DTO. Returns "" when there are no versions so the
        /// persisted file stays compact.
        /// </summary>
        private static string SerializeVersions(AgentMemoryVersionSnapshot[] versions)
        {
            if (versions == null || versions.Length == 0) return "";

            return JsonConvert.SerializeObject(value: versions, settings: CompactJson);
        }

        /// <summary>
        /// Restores the memory version audit trail from its persisted JSON string. An unreadable version
        /// trail does not break reading the document (the memory text matters more), but it does not stay
        /// silent either: it goes to the log, because the next write of the document will no longer keep it.
        /// </summary>
        private AgentMemoryVersionSnapshot[] DeserializeVersions(string versionsJson)
        {
            if (string.IsNullOrWhiteSpace(value: versionsJson)) return null;

            try
            {
                return JsonConvert.DeserializeObject<AgentMemoryVersionSnapshot[]>(value: versionsJson);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(
                    message: "Embedded memory versions are corrupt; the document was preserved.", innerException: ex);
            }
        }

        /// <summary>
        /// Writes <paramref name="contents"/> to <paramref name="path"/> atomically by writing to a temp
        /// file first and then swapping it into place, so a crash mid-write cannot corrupt the existing file.
        /// </summary>
        private static void AtomicWriteAllText(string path, string contents)
        {
            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && !Directory.Exists(path: dir)) Directory.CreateDirectory(path: dir);

            string tmpPath = path + ".tmp";
            File.WriteAllText(path: tmpPath, contents: contents, encoding: Encoding.UTF8);

            try
            {
                if (File.Exists(path: path))
                    File.Replace(sourceFileName: tmpPath, destinationFileName: path, destinationBackupFileName: null);
                else
                    File.Move(sourceFileName: tmpPath, destFileName: path);
            }
            catch
            {
                if (File.Exists(path: tmpPath))
                    try
                    {
                        File.Delete(path: tmpPath);
                    }
                    catch
                    {
                        /* best-effort cleanup */
                    }

                throw;
            }
        }

        /// <summary>
        /// Checks the durability answer after a synchronous write. A <c>void</c> interface method
        /// cannot fail the caller, so a page without durable storage is reported to the log; the async
        /// entry points throw for the same condition.
        /// </summary>
        private void QueueFlush()
        {
            if (!CoreAiWebGlPersistence.Sync())
                _log?.Warn(message: "[FileAgentMemoryStore] This browser page has no durable storage armed; the last " +
                                    "write will not survive a reload.");
        }

        private void LogStorageFailure(string operation, Exception ex, bool warning = false)
        {
            // WHY: roleId may be a scoped persistence key and exception messages commonly repeat the
            // filesystem path. Report only the operation and exception kind so logs disclose neither.
            string message = $"[FileAgentMemoryStore] Failed to {operation} ({ex.GetType().Name}).";
            if (warning)
                _log?.Warn(message: message);
            else
                _log?.Error(message: message);
        }

        #endregion
    }
}
