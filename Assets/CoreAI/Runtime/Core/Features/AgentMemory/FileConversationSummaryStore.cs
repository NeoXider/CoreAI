using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>
    /// Persists per-role summaries with atomic filesystem writes and host-owned durability confirmation.
    /// <para>On desktop, private file work runs off the calling thread. WebGL runs MEMFS work inline
    /// and checks the configured host persistence confirmation or automatic-persistence arming hook.
    /// No browser flush completion receipt is implied. Failed writes, deletes, and confirmations throw; missing
    /// files read as empty while corrupt or inaccessible files fail strict async reads.</para>
    /// <para>Canonical-path state is shared across store instances. A VFS mutation remains unconfirmed
    /// until its generation is acknowledged, including when a different instance next reads its fold
    /// marker. An older callback cannot confirm a newer write. Host callbacks run outside file gates,
    /// on the entry context; they own their timeout and cannot recursively access the same file.</para>
    /// <para>Cancellation before the atomic swap prevents mutation. After commit, confirmation runs
    /// without caller cancellation. Synchronous compatibility calls fail promptly if file work is busy
    /// or the requested read still needs async confirmation. Dispose rejects new calls; admitted work
    /// finishes and shared path gates remain valid.</para>
    /// </summary>
    public sealed class FileConversationSummaryStore : IConversationSummaryStore, IAsyncConversationSummaryStore,
        ITransactionalConversationSummaryStore, IDisposable
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            Formatting = Formatting.None
        };

        private static readonly SharedPathStateRegistry<PathState> MutationGates =
            new(state => state.Pending != null);

        /// <summary>Shared summary states retained by operations, prepared snapshots or pending confirmation.</summary>
        public static int SharedPathStateCount => MutationGates.Count;

        /// <summary>Committed summary paths still requiring their configured durability confirmation.</summary>
        public static int PendingConfirmationCount => MutationGates.CountWhere(state => state.Pending != null);

        private static readonly AsyncLocal<ConfirmationFrame> CurrentConfirmation = new();

        private sealed class ConfirmationFrame
        {
            internal PathState State;
            internal ConfirmationFrame Previous;
        }

        private sealed class DurabilityRequest
        {
            internal long Generation;
            internal Func<Task> ConfirmAsync;
            internal Action ConfirmSync;
        }

        private sealed class MutationOutcome
        {
            internal DurabilityRequest Pending;
            internal Exception Error;
        }

        private sealed class ReadOutcome
        {
            internal string Summary;
            internal DurabilityRequest Pending;
            internal Exception Error;
            internal bool OwnMutation;
        }

        private sealed class PathState
        {
            public PathState()
            {
            }

            internal long Revision
            {
                get
                {
                    lock (_stateGate)
                    {
                        return _generation;
                    }
                }
            }

            internal readonly SemaphoreSlim Gate = new(initialCount: 1, maxCount: 1);
            private readonly object _stateGate = new();
            private long _generation;
            private DurabilityRequest _pending;

            internal DurabilityRequest RecordMutation(FileConversationSummaryStore owner)
            {
                lock (_stateGate)
                {
                    bool inherit = owner._afterWrite == null && owner._afterWriteAsync == null && _pending != null;
                    _pending = new DurabilityRequest
                    {
                        Generation = ++_generation,
                        ConfirmAsync = inherit ? _pending.ConfirmAsync : owner.ConfirmDurabilityAsync,
                        ConfirmSync = inherit ? _pending.ConfirmSync : owner.ConfirmDurabilitySync
                    };
                    return _pending;
                }
            }

            internal DurabilityRequest Pending
            {
                get
                {
                    lock (_stateGate)
                    {
                        return _pending;
                    }
                }
            }

            internal void Confirmed(DurabilityRequest request)
            {
                lock (_stateGate)
                {
                    // WHY: A callback begun for an older write cannot acknowledge a newer generation.
                    if (_pending != null && _pending.Generation <= request.Generation) _pending = null;
                }
            }
        }

        private readonly string _dir;
        private readonly ILog _log;
        private readonly Func<bool> _afterWrite;
        private readonly Func<CancellationToken, Task<bool>> _afterWriteAsync;

        private readonly object _lifeLock = new();
        private int _activeCount;
        private bool _disposed;

        private sealed class PersistedDto
        {
            public string Summary { get; set; } = "";
            public string RoleId { get; set; }
        }

        /// <summary>Creates store writing to <paramref name="rootDirectory"/>.</summary>
        /// <param name="rootDirectory">Directory path; created on first write.</param>
        /// <param name="log">Optional logger.</param>
        /// <param name="afterWrite">
        /// Synchronous host hook, used by the synchronous API. False or an exception reports an
        /// unconfirmed VFS mutation and leaves the file unreadable through the synchronous API until a
        /// confirmation succeeds. A successful answer confirms the write outright: the two hooks are
        /// two SHAPES of one durability answer, not two stages of one, so a present async hook does not
        /// turn a successful sync answer into a mere queue request.
        /// </param>
        /// <param name="afterWriteAsync">
        /// Async host confirmation, invoked with CancellationToken.None outside file gates on the
        /// calling context. Must bound its own completion time; false or an exception becomes IOException.
        /// If absent, the explicitly configured sync hook is used. No hooks means ordinary filesystem persistence.
        /// </param>
        public FileConversationSummaryStore(
            string rootDirectory,
            ILog log = null,
            Func<bool> afterWrite = null,
            Func<CancellationToken, Task<bool>> afterWriteAsync = null)
        {
            if (string.IsNullOrWhiteSpace(value: rootDirectory))
                throw new ArgumentException(message: "Root directory is required.", paramName: nameof(rootDirectory));

            _dir = Path.GetFullPath(path: rootDirectory.Trim());
            _log = log;
            _afterWrite = afterWrite;
            _afterWriteAsync = afterWriteAsync;
        }

        /// <summary>
        /// Runs file I/O on the thread pool so it does not stall the caller's (Unity main) thread.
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

        /// <inheritdoc />
        public string LoadSummary(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return "";

            EnterOperation();
            try
            {
                using SharedPathStateRegistry<PathState>.Lease pathLease = AcquirePath(path: GetPath(roleId: roleId));
                PathState state = pathLease.State;
                SemaphoreSlim gate = state.Gate;
                if (!gate.Wait(millisecondsTimeout: 0))
                    throw new InvalidOperationException(
                        message: "[FileConversationSummaryStore] Target file is busy with an active async operation; " +
                                 "await the async API instead of blocking the calling (Unity main) thread on sync I/O.");

                string summary;
                DurabilityRequest pending = null;
                MigrationReceipt receipt = new();
                try
                {
                    if (state.Pending != null)
                        throw new InvalidOperationException(
                            message:
                            "Summary durability is unconfirmed; await LoadSummaryAsync before using the stored fold marker.");
                    summary = LoadSummaryCore(roleId: roleId, receipt: receipt);
                }
                finally
                {
                    if (receipt.Mutated) pending = state.RecordMutation(owner: this);
                    gate.Release();
                }

                if (pending != null)
                    try
                    {
                        ConfirmPendingSync(state: state, pending: pending);
                    }
                    catch (Exception ex)
                    {
                        LogStorageFailure(operation: "Load", ex: ex);
                        return "";
                    }

                return summary;
            }
            finally
            {
                ExitOperation();
            }
        }

        /// <summary>
        /// Async variant of <see cref="LoadSummary"/> that performs the file read off the calling thread.
        /// </summary>
        public async Task<string> LoadSummaryAsync(string roleId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return "";

            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            EnterOperation();
            try
            {
                // WHY: awaited with default capture so the logging below runs on the original entry
                // context; only the private file delegate runs on a worker.
                using SharedPathStateRegistry<PathState>.Lease readLease = AcquirePath(path: GetPath(roleId: roleId));
                ReadOutcome outcome = await ReadCommittedAsync(roleId: roleId, state: readLease.State,
                    cancellationToken: cancellationToken);
                if (outcome.Pending != null)
                {
                    if (!outcome.OwnMutation) cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await ConfirmPendingAsync(state: readLease.State, pending: outcome.Pending);
                    }
                    catch (Exception confirmationFailure)
                    {
                        if (outcome.Error == null) throw;
                        LogStorageFailure(operation: "Load", ex: confirmationFailure);
                    }
                }

                if (outcome.Error != null) ExceptionDispatchInfo.Capture(source: outcome.Error).Throw();
                return outcome.Summary;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                LogStorageFailure(operation: "Load", ex: ex);
                throw;
            }
            finally
            {
                ExitOperation();
            }
        }

        private async Task<ReadOutcome> ReadCommittedAsync(string roleId, PathState state,
            CancellationToken cancellationToken)
        {
            ReadOutcome outcome = new();
            MigrationReceipt receipt = new();
            SemaphoreSlim gate = state.Gate;
            await gate.WaitAsync(cancellationToken: cancellationToken);
            try
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    outcome.Summary = await RunOffThread(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return ReadSummaryCoreStrict(roleId: roleId, receipt: receipt, beforeMutation: null);
                    });
                }
                catch (Exception ex)
                {
                    outcome.Error = ex;
                }
                finally
                {
                    outcome.OwnMutation = receipt.Mutated;
                    if (receipt.Mutated) outcome.Pending = state.RecordMutation(owner: this);
                    else if (outcome.Error == null) outcome.Pending = state.Pending;
                }

                return outcome;
            }
            finally
            {
                gate.Release();
            }
        }

        private string LoadSummaryCore(string roleId, MigrationReceipt receipt)
        {
            try
            {
                return ReadSummaryCoreStrict(roleId: roleId, receipt: receipt,
                    beforeMutation: RequireSynchronousConfirmation);
            }
            catch (FileNotFoundException)
            {
                return "";
            }
            catch (DirectoryNotFoundException)
            {
                return "";
            }
            catch (Exception ex)
            {
                LogStorageFailure(operation: "Load", ex: ex);
                return "";
            }
        }

        /// <summary>
        /// Reads the committed summary; missing file stays empty, corrupt or unreadable storage throws
        /// instead of silently overwriting the existing data.
        /// </summary>
        private string ReadSummaryCoreStrict(string roleId, MigrationReceipt receipt, Action beforeMutation)
        {
            string path = GetPath(roleId: roleId);
            EnsureLegacyMigration(roleId: roleId, receipt: receipt, beforeMutation: beforeMutation);
            ValidateExistingParent(path: path);
            string json;
            try
            {
                json = File.ReadAllText(path: path);
            }
            catch (FileNotFoundException)
            {
                return "";
            }
            catch (DirectoryNotFoundException)
            {
                return "";
            }

            if (string.IsNullOrWhiteSpace(value: json))
                throw new InvalidDataException(message: "[FileConversationSummaryStore] Summary file is empty.");

            PersistedDto dto;
            try
            {
                dto = JsonConvert.DeserializeObject<PersistedDto>(value: json, settings: JsonSettings);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(message: "[FileConversationSummaryStore] Summary file is corrupt.",
                    innerException: ex);
            }

            if (dto == null)
                throw new InvalidDataException(message: "[FileConversationSummaryStore] Summary file is corrupt.");

            if (dto.RoleId != null &&
                !string.Equals(a: dto.RoleId, b: roleId, comparisonType: StringComparison.Ordinal))
                throw new InvalidDataException(message: "Summary record identity does not match its requested key.");
            return dto.Summary?.Trim() ?? "";
        }

        /// <inheritdoc />
        public void SaveSummary(string roleId, string summary)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            EnterOperation();
            try
            {
                RequireSynchronousConfirmation();
                using SharedPathStateRegistry<PathState>.Lease pathLease = AcquirePath(path: GetPath(roleId: roleId));
                PathState state = pathLease.State;
                SemaphoreSlim gate = state.Gate;
                if (!gate.Wait(millisecondsTimeout: 0))
                    throw new InvalidOperationException(
                        message: "[FileConversationSummaryStore] Target file is busy with an active async operation; " +
                                 "await the async API instead of blocking the calling (Unity main) thread on sync I/O.");

                DurabilityRequest pending = null;
                Exception failure = null;
                MigrationReceipt receipt = new();
                try
                {
                    try
                    {
                        EnsureLegacyMigration(roleId: roleId, receipt: receipt, beforeMutation: null);
                        _ = ReadSummaryCoreStrict(roleId: roleId, receipt: receipt, beforeMutation: null);
                        WriteSummaryCore(path: GetPath(roleId: roleId), summary: summary ?? "", roleId: roleId);
                        pending = state.RecordMutation(owner: this);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        if (pending == null && receipt.Mutated) pending = state.RecordMutation(owner: this);
                    }
                }
                finally
                {
                    gate.Release();
                }

                SettleSync(state: state, pending: pending, failure: failure, operation: "Save");
            }
            finally
            {
                ExitOperation();
            }
        }

        /// <summary>
        /// Async variant of <see cref="SaveSummary"/> that performs the atomic file write off the calling
        /// thread and awaits host durability confirmation on the original entry context.
        /// </summary>
        public async Task SaveSummaryAsync(string roleId, string summary, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            EnterOperation();
            try
            {
                // WHY: awaited with default capture so durability confirmation and logging below run on
                // the original entry context outside the file gate.
                string path = GetPath(roleId: roleId);
                using SharedPathStateRegistry<PathState>.Lease writeLease = AcquirePath(path: path);
                MutationOutcome outcome =
                    await CommitSaveAsync(path: path, roleId: roleId, summary: summary ?? "", state: writeLease.State,
                        cancellationToken: cancellationToken);
                await SettleAsync(state: writeLease.State, outcome: outcome, operation: "Save");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                LogStorageFailure(operation: "Save", ex: ex);
                throw;
            }
            finally
            {
                ExitOperation();
            }
        }

        private async Task<MutationOutcome> CommitSaveAsync(string path, string roleId, string summary,
            PathState state, CancellationToken cancellationToken)
        {
            MutationOutcome outcome = new();
            MigrationReceipt receipt = new();
            SemaphoreSlim gate = state.Gate;
            await gate.WaitAsync(cancellationToken: cancellationToken);
            try
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await RunOffThread(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        EnsureLegacyMigration(roleId: roleId, receipt: receipt, beforeMutation: null);
                        _ = ReadSummaryCoreStrict(roleId: roleId, receipt: receipt, beforeMutation: null);
                        PersistedDto dto = new() { Summary = summary, RoleId = roleId };
                        string json = JsonConvert.SerializeObject(value: dto, settings: JsonSettings);
                        AtomicWriteAllText(path: path, contents: json, cancellationToken: cancellationToken);
                    });
                    outcome.Pending = state.RecordMutation(owner: this);
                }
                catch (Exception ex)
                {
                    outcome.Error = ex;
                }
                finally
                {
                    if (outcome.Pending == null && receipt.Mutated) outcome.Pending = state.RecordMutation(owner: this);
                }

                return outcome;
            }
            finally
            {
                gate.Release();
            }
        }

        private void WriteSummaryCore(string path, string summary, string roleId)
        {
            PersistedDto dto = new() { Summary = summary, RoleId = roleId };
            string json = JsonConvert.SerializeObject(value: dto, settings: JsonSettings);
            try
            {
                // WHY the directory is created inside this try: failing to create it IS a write
                // failure, and outside the try it was the one storage error that reached the caller
                // with nothing in the log — the same failure through the file itself was logged.
                EnsureDir();
                AtomicWriteAllText(path: path, contents: json);
            }
            catch (Exception ex)
            {
                LogStorageFailure(operation: "Save", ex: ex);
                throw;
            }
        }

        private void ConfirmDurabilitySync()
        {
            bool confirmed;
            try
            {
                confirmed = _afterWrite == null || _afterWrite();
            }
            catch (Exception ex)
            {
                throw UnconfirmedDurability(cause: ex);
            }

            if (!confirmed)
            {
                IOException failure = new(
                    message: "[FileConversationSummaryStore] VFS write committed but durability was not confirmed.");
                LogStorageFailure(operation: "Save", ex: failure);
                throw failure;
            }
        }

        private async Task ConfirmDurabilityAsync()
        {
            bool confirmed;
            try
            {
                // WHY: committed mutation is already durable in-process; the host confirmation must be
                // awaited uncancelled so a caller cancelling after commit still learns the real outcome.
                confirmed = _afterWriteAsync != null
                    ? await _afterWriteAsync(arg: CancellationToken.None)
                    : _afterWrite == null || _afterWrite();
            }
            catch (Exception ex)
            {
                throw UnconfirmedDurability(cause: ex);
            }

            if (!confirmed)
                throw new IOException(
                    message: "[FileConversationSummaryStore] VFS write committed but durability was not confirmed.");
        }

        private static IOException UnconfirmedDurability(Exception cause)
        {
            return new IOException(
                message: "[FileConversationSummaryStore] VFS write committed but durability was not confirmed.",
                innerException: cause);
        }

        private void RequireSynchronousConfirmation()
        {
            if (_afterWrite == null && _afterWriteAsync != null)
                throw new InvalidOperationException(
                    message: "Only async durability confirmation is configured; use the async summary API.");
        }

        /// <inheritdoc />
        public void ClearSummary(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            EnterOperation();
            try
            {
                RequireSynchronousConfirmation();
                string path = GetPath(roleId: roleId);
                using SharedPathStateRegistry<PathState>.Lease pathLease = AcquirePath(path: path);
                PathState state = pathLease.State;
                SemaphoreSlim gate = state.Gate;
                if (!gate.Wait(millisecondsTimeout: 0))
                    throw new InvalidOperationException(
                        message: "[FileConversationSummaryStore] Target file is busy with an active async operation; " +
                                 "await the async API instead of blocking the calling (Unity main) thread on sync I/O.");

                DurabilityRequest pending = null;
                Exception failure = null;
                MigrationReceipt receipt = new();
                try
                {
                    try
                    {
                        EnsureLegacyMigration(roleId: roleId, receipt: receipt, beforeMutation: null);
                        DeleteSummaryCore(path: path);
                        pending = state.RecordMutation(owner: this);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        if (pending == null && receipt.Mutated) pending = state.RecordMutation(owner: this);
                    }
                }
                finally
                {
                    gate.Release();
                }

                // WHY: A retry after unconfirmed deletion must flush again even when the VFS file is already absent.
                SettleSync(state: state, pending: pending, failure: failure, operation: "Clear");
            }
            finally
            {
                ExitOperation();
            }
        }

        /// <summary>
        /// Async variant of <see cref="ClearSummary"/> that performs the file delete off the calling
        /// thread and awaits host durability confirmation on the original entry context.
        /// </summary>
        public async Task ClearSummaryAsync(string roleId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            EnterOperation();
            try
            {
                // WHY: awaited with default capture so durability confirmation and logging below run on
                // the original entry context outside the file gate.
                string path = GetPath(roleId: roleId);
                using SharedPathStateRegistry<PathState>.Lease clearLease = AcquirePath(path: path);
                MutationOutcome outcome = await CommitClearAsync(path: path, roleId: roleId, state: clearLease.State,
                    cancellationToken: cancellationToken);
                await SettleAsync(state: clearLease.State, outcome: outcome, operation: "Clear");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                LogStorageFailure(operation: "Clear", ex: ex);
                throw;
            }
            finally
            {
                ExitOperation();
            }
        }

        private async Task<MutationOutcome> CommitClearAsync(string path, string roleId, PathState state,
            CancellationToken cancellationToken)
        {
            MutationOutcome outcome = new();
            MigrationReceipt receipt = new();
            SemaphoreSlim gate = state.Gate;
            await gate.WaitAsync(cancellationToken: cancellationToken);
            try
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await RunOffThread(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        EnsureLegacyMigration(roleId: roleId, receipt: receipt, beforeMutation: null);
                        return TryDeleteFile(path: path);
                    });
                    outcome.Pending = state.RecordMutation(owner: this);
                }
                catch (Exception ex)
                {
                    outcome.Error = ex;
                }
                finally
                {
                    if (outcome.Pending == null && receipt.Mutated) outcome.Pending = state.RecordMutation(owner: this);
                }

                return outcome;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <inheritdoc />
        public ConversationSummaryTransaction OpenSummaryTransaction(string roleId)
        {
            EnterOperation();
            SharedPathStateRegistry<PathState>.Lease lease = null;
            try
            {
                string path = GetPath(roleId: roleId);
                lease = AcquirePath(path: path);
                PathState state = lease.State;
                if (!state.Gate.Wait(millisecondsTimeout: 0))
                    throw new InvalidOperationException(
                        message: "Summary file is busy; use asynchronous context preparation.");
                string summary = null;
                long baseline = 0;
                DurabilityRequest pending = null;
                Exception failure = null;
                MigrationReceipt receipt = new();
                try
                {
                    try
                    {
                        if (state.Pending != null)
                            throw new InvalidOperationException(
                                message: "Summary durability is unconfirmed; use asynchronous context preparation.");
                        summary = ReadSummaryCoreStrict(roleId: roleId, receipt: receipt,
                            beforeMutation: RequireSynchronousConfirmation);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        if (receipt.Mutated) pending = state.RecordMutation(owner: this);
                    }

                    baseline = state.Revision;
                }
                finally
                {
                    state.Gate.Release();
                }

                SettleSync(state: state, pending: pending, failure: failure, operation: "Load");
                if (state.Revision != baseline)
                    throw new InvalidOperationException(
                        message:
                        "Summary changed while migration durability was being confirmed; reopen the transaction.");
                return CreateTransaction(roleId: roleId, path: path, state: state, baseline: baseline, summary: summary,
                    lease: lease);
            }
            catch
            {
                lease?.Dispose();
                throw;
            }
            finally
            {
                ExitOperation();
            }
        }

        /// <inheritdoc />
        public async Task<ConversationSummaryTransaction> OpenSummaryTransactionAsync(string roleId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnterOperation();
            SharedPathStateRegistry<PathState>.Lease lease = null;
            try
            {
                string path = GetPath(roleId: roleId);
                lease = AcquirePath(path: path);
                PathState state = lease.State;
                while (true)
                {
                    await state.Gate.WaitAsync(cancellationToken: cancellationToken);
                    string summary = null;
                    long baseline;
                    DurabilityRequest pending = null;
                    Exception failure = null;
                    MigrationReceipt receipt = new();
                    try
                    {
                        try
                        {
                            summary = await RunOffThread(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                return ReadSummaryCoreStrict(roleId: roleId, receipt: receipt, beforeMutation: null);
                            });
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                        finally
                        {
                            if (receipt.Mutated) pending = state.RecordMutation(owner: this);
                            else if (failure == null) pending = state.Pending;
                        }

                        baseline = state.Revision;
                    }
                    finally
                    {
                        state.Gate.Release();
                    }

                    if (pending != null)
                        try
                        {
                            await ConfirmPendingAsync(state: state, pending: pending);
                        }
                        catch (Exception confirmationFailure)
                        {
                            if (failure == null) throw;
                            LogStorageFailure(operation: "Load", ex: confirmationFailure);
                        }

                    if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();
                    if (pending == null)
                        return CreateTransaction(roleId: roleId, path: path, state: state, baseline: baseline,
                            summary: summary, lease: lease);
                }
            }
            catch
            {
                lease?.Dispose();
                throw;
            }
            finally
            {
                ExitOperation();
            }
        }

        private ConversationSummaryTransaction CreateTransaction(string roleId, string path, PathState state,
            long baseline, string summary, IDisposable lease)
        {
            DurabilityRequest ownPending = null;

            bool Commit(string value)
            {
                EnterOperation();
                try
                {
                    RequireSynchronousConfirmation();
                    if (!state.Gate.Wait(millisecondsTimeout: 0))
                        throw new InvalidOperationException(
                            message: "Summary file is busy; use asynchronous context preparation.");
                    try
                    {
                        if (state.Revision != (ownPending?.Generation ?? baseline)) return false;
                        if (ownPending == null)
                        {
                            WriteSummaryCore(path: path, summary: value, roleId: roleId);
                            ownPending = state.RecordMutation(owner: this);
                        }
                    }
                    finally
                    {
                        state.Gate.Release();
                    }

                    ConfirmPendingSync(state: state, pending: ownPending);
                    return state.Revision == ownPending.Generation;
                }
                finally
                {
                    ExitOperation();
                }
            }

            async Task<bool> CommitAsync(string value, CancellationToken token, IAiTurnCommitGuard guard)
            {
                EnterOperation();
                try
                {
                    await state.Gate.WaitAsync(cancellationToken: token);
                    try
                    {
                        if (state.Revision != (ownPending?.Generation ?? baseline)) return false;
                        if (ownPending == null)
                        {
                            await RunOffThread(() =>
                            {
                                token.ThrowIfCancellationRequested();
                                PersistedDto dto = new() { Summary = value, RoleId = roleId };
                                AtomicWriteAllText(path: path,
                                    contents: JsonConvert.SerializeObject(value: dto, settings: JsonSettings),
                                    cancellationToken: token, guard: guard);
                            });
                            ownPending = state.RecordMutation(owner: this);
                        }
                    }
                    finally
                    {
                        state.Gate.Release();
                    }

                    await ConfirmPendingAsync(state: state, pending: ownPending);
                    return state.Revision == ownPending.Generation;
                }
                finally
                {
                    ExitOperation();
                }
            }
            // WHY: The plain delegate keeps unguarded turns on the existing path; the guarded one re-checks the turn at publication.
            return new ConversationSummaryTransaction(summary: summary, commit: Commit,
                commitAsync: (value, token) => CommitAsync(value, token, null), lease: lease,
                guardedCommitAsync: CommitAsync);
        }

        private bool DeleteSummaryCore(string path)
        {
            try
            {
                return TryDeleteFile(path: path);
            }
            catch (Exception ex)
            {
                LogStorageFailure(operation: "Clear", ex: ex);
                throw;
            }
        }

        private static bool TryDeleteFile(string path)
        {
            ValidateExistingParent(path: path);
            try
            {
                _ = File.GetAttributes(path: path);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }

            File.Delete(path: path);
            return true;
        }

        /// <summary>Distinguishes an absent directory from an unreadable path or a file used as a directory.</summary>
        private static void ValidateExistingParent(string path)
        {
            string parent = Path.GetDirectoryName(path: path);
            while (!string.IsNullOrEmpty(value: parent))
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(path: parent);
                    if ((attributes & FileAttributes.Directory) == 0)
                        throw new IOException(message: "Summary storage parent is not a directory.");
                    return;
                }
                catch (FileNotFoundException)
                {
                }
                catch (DirectoryNotFoundException)
                {
                }

                parent = Path.GetDirectoryName(path: parent);
            }
        }

        private void LogStorageFailure(string operation, Exception ex)
        {
            // WHY: roleId may be a scoped persistence key and exception messages commonly repeat the
            // filesystem path. Keep diagnostics actionable without disclosing either identity data or keys.
            _log?.Error(message: $"[FileConversationSummaryStore] {operation} failed ({ex.GetType().Name}).");
        }

        /// <summary>
        /// Rejects new operations; accepted operations finish safely. Shared path leases retain gates
        /// through active operations, prepared generations, queued waiters and pending confirmation.
        /// </summary>
        public void Dispose()
        {
            lock (_lifeLock)
            {
                _disposed = true;
            }
        }

        private void ThrowIfDisposed()
        {
            lock (_lifeLock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(FileConversationSummaryStore));
            }
        }

        private void EnterOperation()
        {
            lock (_lifeLock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(FileConversationSummaryStore));

                _activeCount++;
            }
        }

        private void ExitOperation()
        {
            lock (_lifeLock)
            {
                _activeCount--;
            }
        }

        private static SharedPathStateRegistry<PathState>.Lease AcquirePath(string path)
        {
            SharedPathStateRegistry<PathState>.Lease lease = MutationGates.Acquire(path: path);
            for (ConfirmationFrame frame = CurrentConfirmation.Value; frame != null; frame = frame.Previous)
                if (ReferenceEquals(objA: frame.State, objB: lease.State))
                {
                    lease.Dispose();
                    throw new InvalidOperationException(
                        message: "A summary durability callback cannot reenter the same summary file.");
                }

            return lease;
        }

        private static async Task ConfirmPendingAsync(PathState state, DurabilityRequest pending)
        {
            ConfirmationFrame previous = CurrentConfirmation.Value;
            CurrentConfirmation.Value = new ConfirmationFrame { State = state, Previous = previous };
            try
            {
                await pending.ConfirmAsync();
                state.Confirmed(request: pending);
            }
            finally
            {
                CurrentConfirmation.Value = previous;
            }
        }

        private static void ConfirmPendingSync(PathState state, DurabilityRequest pending)
        {
            ConfirmationFrame previous = CurrentConfirmation.Value;
            CurrentConfirmation.Value = new ConfirmationFrame { State = state, Previous = previous };
            try
            {
                pending.ConfirmSync();
                // WHY unconditional: the synchronous hook used to be treated as a mere QUEUE request
                // whenever an async hook was configured too, leaving the mark parked "until the async
                // one confirms". That rested on the two hooks being different things - a manual
                // FS.syncfs handshake behind the async one. That channel is gone: both hooks now carry
                // the SAME immediate engine answer (CoreAiWebGlPersistence.Sync / SyncAsync), which is
                // exactly the pair CoreAILifetimeScope configures. Nothing ever cleared the mark, so a
                // synchronous save poisoned the file and the next synchronous read threw - on the live
                // chat-history reset and session-inspector paths. A hook that says false still throws
                // above and leaves the mark, which is the guarantee worth keeping.
                state.Confirmed(request: pending);
            }
            finally
            {
                CurrentConfirmation.Value = previous;
            }
        }

        private string GetPath(string roleId)
        {
            return Path.Combine(path1: _dir, path2: $"{SanitizedFileStem(roleId: roleId)}.json");
        }

        /// <summary>
        /// Maps a raw role id to a unique file stem. Invalid filename characters are replaced, and
        /// when the replacement changed anything a short hash of the raw id is appended so distinct
        /// ids like "A/B" and "A_B" cannot collide on the same file.
        /// </summary>
        internal static string SanitizedFileStem(string roleId)
        {
            return AgentMemoryFileKey.FileStem(roleId: roleId);
        }

        private void EnsureLegacyMigration(string roleId, MigrationReceipt receipt, Action beforeMutation)
        {
            AgentMemoryFileKey.MigrateLegacy(directory: _dir, roleId: roleId, extension: ".json", path =>
            {
                PersistedDto dto =
                    JsonConvert.DeserializeObject<PersistedDto>(value: File.ReadAllText(path: path),
                        settings: JsonSettings)
                    ?? throw new InvalidDataException(message: "Legacy summary is corrupt.");
                if (dto.RoleId != null
                        ? !string.Equals(a: dto.RoleId, b: roleId, comparisonType: StringComparison.Ordinal)
                        : !AgentMemoryFileKey.CanAdoptUntaggedLegacy(roleId: roleId, path: path, extension: ".json"))
                    throw new InvalidDataException(
                        message: "Legacy summary identity is ambiguous; explicit identity repair is required.");
            }, receipt: receipt, beforeMutation: beforeMutation);
        }

        private void SettleSync(PathState state, DurabilityRequest pending, Exception failure, string operation)
        {
            if (pending != null)
                try
                {
                    ConfirmPendingSync(state: state, pending: pending);
                }
                catch (Exception confirmationFailure)
                {
                    if (failure == null) throw;
                    LogStorageFailure(operation: operation, ex: confirmationFailure);
                }

            if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();
        }

        private async Task SettleAsync(PathState state, MutationOutcome outcome, string operation)
        {
            if (outcome.Pending != null)
                try
                {
                    await ConfirmPendingAsync(state: state, pending: outcome.Pending);
                }
                catch (Exception confirmationFailure)
                {
                    if (outcome.Error == null) throw;
                    LogStorageFailure(operation: operation, ex: confirmationFailure);
                }

            if (outcome.Error != null) ExceptionDispatchInfo.Capture(source: outcome.Error).Throw();
        }

        private void EnsureDir()
        {
            if (!Directory.Exists(path: _dir)) Directory.CreateDirectory(path: _dir);
        }

        /// <summary>
        /// Writes <paramref name="contents"/> to <paramref name="path"/> atomically by writing to a unique
        /// temp file first and then swapping it into place, so a crash mid-write cannot corrupt the existing
        /// file and concurrent writers from distinct store instances cannot share one temp path. The final
        /// file name and JSON shape are unchanged. Callers hold the per-path gate, so the
        /// exists/replace-versus-move decision cannot race another in-process writer for the same target.
        /// </summary>
        private static void AtomicWriteAllText(string path, string contents,
            CancellationToken cancellationToken = default, IAiTurnCommitGuard guard = null)
        {
            string dir = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: dir) && !Directory.Exists(path: dir)) Directory.CreateDirectory(path: dir);

            string tmpPath = path + "." + Guid.NewGuid().ToString(format: "N") + ".tmp";
            try
            {
                File.WriteAllText(path: tmpPath, contents: contents);
                // WHY: The guard shares the swap's critical section so a retired turn cannot publish a new generation.
                if (!AiTurnCommit.Try(guard: guard, commit: () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (File.Exists(path: path))
                            File.Replace(sourceFileName: tmpPath, destinationFileName: path,
                                destinationBackupFileName: null);
                        else
                            File.Move(sourceFileName: tmpPath, destFileName: path);
                    }))
                {
                    throw new AiTurnCommit.RevokedException();
                }
            }
            finally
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
            }
        }
    }
}
