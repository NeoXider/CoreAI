using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using CoreAI.Ai;
using CoreAI.Infrastructure;
using CoreAI.Logging;
using Newtonsoft.Json;
using UnityEngine;
using Cysharp.Threading.Tasks;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Atomic skill storage. All instances serialize writes and publication through the same canonical
    /// directory gate, including discovery and migration of legacy filenames. Existing unreadable records
    /// are never treated as missing during mutation. Logical ids are case-insensitive on every platform.
    /// On WebGL a successful write means the engine's automatic <c>persistentDataPath</c> persistence has
    /// taken it; no IndexedDB completion receipt exists to wait for (<see cref="CoreAiWebGlPersistence"/>).
    /// <para>
    /// <b>What "serialize" means for a synchronous caller</b> (see <see cref="Enter"/>): it waits out
    /// another SYNCHRONOUS operation and then runs - two writers both succeed, one after the other, and
    /// neither loses its edit. It is refused at once, with "busy; retry", while an ASYNCHRONOUS operation
    /// holds the gate, because that one releases from a continuation which may need the very thread the
    /// wait would park.
    /// </para>
    /// </summary>
    public sealed class FileSkillStore : ISkillStore, ICommittedSkillStore, IAsyncSkillStore, IDisposable
    {
        private static readonly JsonSerializerSettings JsonSettings = new() { Formatting = Formatting.Indented };

        private static readonly StringComparer PathComparer = Path.DirectorySeparatorChar == '\\'
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        private static readonly StringComparison PathComparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private static readonly SharedPathStateRegistry<DirectoryState> MutationLocks =
            new(state => state.PendingConfirmation != null);

        /// <summary>Directory states retained by live stores, admitted operations or unresolved confirmations.</summary>
        public static int SharedDirectoryStateCount => MutationLocks.Count;

        /// <summary>Maximum encoded size of one persisted skill document; oversized input fails without truncation.</summary>
        public const int MaxRecordBytes = 1024 * 1024;

        private sealed class DirectoryState
        {
            public DirectoryState()
            {
            }

            internal readonly SemaphoreSlim Gate = new(initialCount: 1, maxCount: 1);
            internal Func<Task> PendingConfirmation;
            internal long Generation;

            /// <summary>
            /// Asynchronous operations on this directory that are queued for <see cref="Gate"/> or
            /// already holding it. Read by <see cref="FileSkillStore.Enter"/> to tell the two kinds of
            /// holder apart; a synchronous caller may wait for a synchronous one and never for one of
            /// these. Written with <see cref="Interlocked"/> only.
            /// </summary>
            internal int AsyncUsers;
        }

        private static readonly AsyncLocal<DirectoryState> Confirming = new();
        private readonly DirectoryState _state;
        private readonly SharedPathStateRegistry<DirectoryState>.Lease _stateLease;
        private readonly object _lifeLock = new();
        private int _activeOperations;
        private bool _leaseReleased;

        /// <summary>Whether an already committed directory mutation still requires its configured confirmation.</summary>
        public bool HasPendingDurabilityConfirmation => Volatile.Read(location: ref _state.PendingConfirmation) != null;

        private readonly ILlmAsyncMarshaler _host;
        private readonly Func<CancellationToken, Task<bool>> _confirm;
        private readonly bool _customConfirmation;
        private readonly string _dir;

        /// <summary>The resolved storage directory; internal test seam for storage-root checks.</summary>
        internal string StoragePath => _dir;

        private readonly ILog _log;
        private readonly SemaphoreSlim _gate;
        private bool _disposed;

        public FileSkillStore(string rootDirectory = null, ILog log = null,
            ILlmAsyncMarshaler host = null, Func<CancellationToken, Task<bool>> confirmDurabilityAsync = null)
        {
            _dir = Path.GetFullPath(path: !string.IsNullOrWhiteSpace(value: rootDirectory)
                ? rootDirectory.Trim()
                : CoreAiStorageRoot.Combine(CoreAiPersistentPaths.Skills));
            if (_dir.Length > Path.GetPathRoot(path: _dir).Length)
                _dir = _dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _stateLease = MutationLocks.Acquire(path: _dir);
            _state = _stateLease.State;
            _gate = _state.Gate;
            _log = log;
            _host = host ?? UnityMainThreadLlmAsyncMarshaler.Instance;
            _customConfirmation = confirmDurabilityAsync != null;
            _confirm = confirmDurabilityAsync ??
                       (token => CoreAiWebGlPersistence.SyncAsync(cancellationToken: token).AsTask());
        }

        public void Save(SkillRecord record)
        {
            ThrowIfDisposed();
            if (record == null || string.IsNullOrWhiteSpace(value: record.Id)) return;
            Mutate(id: record.Id, _ => SkillStoreMutation<bool>.SaveRecord(record: record, result: true));
        }

        public void Delete(string id)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(value: id)) return;
            Mutate(id: id, current => current == null
                ? SkillStoreMutation<bool>.NoChange(result: false)
                : SkillStoreMutation<bool>.DeleteRecord(result: true));
        }

        public TResult Mutate<TResult>(string id, Func<SkillRecord, SkillStoreMutation<TResult>> mutator)
        {
            return MutateAndPublish(id: id, mutator: mutator, publish: null);
        }

        public TResult MutateAndPublish<TResult>(string id, Func<SkillRecord, SkillStoreMutation<TResult>> mutator,
            Action<TResult> publish)
        {
            ThrowIfDisposed();
            if (_customConfirmation)
                throw new NotSupportedException(
                    message:
                    "Synchronous skill mutation cannot confirm asynchronous durability; use MutateAndPublishAsync.");
            if (mutator == null) throw new ArgumentNullException(paramName: nameof(mutator));
            string skillId = Normalize(value: id);
            if (skillId.Length == 0)
                throw new ArgumentException(message: "Skill id must not be empty.", paramName: nameof(id));
            _ = GetSkillPath(id: skillId);
            Enter(gate: _gate);
            try
            {
                RequireConfirmed();
                SkillRecord current = FindRecord(id: skillId, existingPath: out string existingPath);
                string stableId = current?.Id ?? skillId;
                string path = GetSkillPath(id: stableId);
                _ = ReadRecordStrict(path: path, expectedId: stableId);
                if (current != null) MigrateRecord(existingPath: existingPath, canonicalPath: path);
                SkillStoreMutation<TResult> mutation = SkillStoreCallbackContext.Run(() => mutator(arg: current))
                                                       ?? throw new InvalidOperationException(
                                                           message: "Skill store mutator returned null.");
                if (mutation.Delete)
                {
                    if (current != null)
                    {
                        File.Delete(path: path);
                        QueueDurability();
                    }
                }
                else if (mutation.Save)
                {
                    if (mutation.Record == null)
                        throw new InvalidOperationException(message: "Save mutation requires a record.");
                    if (!string.Equals(a: Normalize(value: mutation.Record.Id), b: skillId,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(message: "A skill mutation cannot write a different key.");
                    _ = ReadRecordStrict(path: path, expectedId: stableId);
                    SaveCore(stableId: stableId, record: mutation.Record, path: path);
                }

                // WHY: a later commit must not publish ahead of this one; callback stays inside the key gate.
                SkillStoreCallbackContext.Publish(id: skillId, result: mutation.Result, publish: publish);
                return mutation.Result;
            }
            catch (Exception ex)
            {
                string stage = ex is SkillStorePublicationException
                    ? "Publication failed after commit"
                    : "Mutation failed";
                _log?.Error(message: $"[FileSkillStore] {stage} for {skillId}: {ex}");
                throw;
            }
            finally
            {
                ExitSync();
            }
        }

        private void SaveCore(string stableId, SkillRecord record, string path)
        {
            SkillRecord snapshot = new(id: stableId, description: record.Description, instructions: record.Instructions,
                toolNames: record.ToolNames,
                version: record.Version, sections: record.Sections);
            if (snapshot.Version < 0) throw new InvalidDataException(message: "Skill version must not be negative.");
            Directory.CreateDirectory(path: _dir);
            AtomicWriteAllText(path: path,
                contents: JsonConvert.SerializeObject(value: snapshot, settings: JsonSettings));
            QueueDurability();
        }

        public bool TryLoad(string id, out SkillRecord record)
        {
            ThrowIfDisposed();
            record = null;
            string skillId = Normalize(value: id);
            if (skillId.Length == 0) return false;
            _ = GetSkillPath(id: skillId);
            Enter(gate: _gate);
            try
            {
                RequireConfirmed();
                record = FindRecord(id: skillId, existingPath: out string existingPath);
                if (record != null)
                {
                    string path = GetSkillPath(id: record.Id);
                    _ = ReadRecordStrict(path: path, expectedId: record.Id);
                    MigrateRecord(existingPath: existingPath, canonicalPath: path);
                    RequireConfirmed();
                }

                return record != null;
            }
            catch (Exception ex) when (!(ex is InvalidOperationException))
            {
                record = null;
                _log?.Error(message: $"[FileSkillStore] Load failed for {skillId}: {ex}");
                return false;
            }
            finally
            {
                ExitSync();
            }
        }

        public IReadOnlyList<SkillRecord> List()
        {
            ThrowIfDisposed();
            Enter(gate: _gate);
            try
            {
                RequireConfirmed();
                Dictionary<string, SkillRecord> unique = new(comparer: StringComparer.OrdinalIgnoreCase);
                HashSet<string> ambiguous = new(comparer: StringComparer.OrdinalIgnoreCase);
                foreach (string path in GetRecordPaths())
                    try
                    {
                        SkillRecord record = ReadRecordStrict(path: path, expectedId: null);
                        if (record == null) continue;
                        ValidateRecordPath(path: path, id: record.Id);
                        string key = Normalize(value: record.Id);
                        if (unique.ContainsKey(key: key)) ambiguous.Add(item: key);
                        else unique.Add(key: key, value: record);
                    }
                    catch (Exception ex)
                    {
                        _log?.Error(message: $"[FileSkillStore] Record read failed for {path}: {ex}");
                    }

                foreach (string key in ambiguous)
                {
                    unique.Remove(key: key);
                    _log?.Error(
                        message:
                        $"[FileSkillStore] Ambiguous skill '{key}': preserve files and resolve the duplicate before writing.");
                }

                List<SkillRecord> records = new(collection: unique.Values);
                records.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(x: left.Id, y: right.Id));
                return records.AsReadOnly();
            }
            finally
            {
                ExitSync();
            }
        }

        private string[] GetRecordPaths()
        {
            try
            {
                return Directory.GetFiles(path: _dir, searchPattern: "*.json");
            }
            catch (DirectoryNotFoundException)
            {
                return Array.Empty<string>();
            }
        }

        private SkillRecord FindRecord(string id, out string existingPath)
        {
            SkillRecord found = null;
            existingPath = null;
            // WHY: legacy filenames encode the old case and platform-specific sanitization. Discover by
            // validated stored identity before migration; an unreadable record may be this same skill.
            foreach (string path in GetRecordPaths())
            {
                SkillRecord record = ReadRecordStrict(path: path, expectedId: null);
                if (record == null) continue;
                ValidateRecordPath(path: path, id: record.Id);
                if (!string.Equals(a: Normalize(value: record.Id), b: id,
                        comparisonType: StringComparison.OrdinalIgnoreCase)) continue;
                if (found != null)
                    throw new InvalidDataException(
                        message: $"Ambiguous skill '{id}': multiple records exist; all files preserved.");
                found = record;
                existingPath = path;
            }

            return found;
        }

        private void ValidateRecordPath(string path, string id)
        {
            string filename = Path.GetFileName(path: path);
            if (PathComparer.Equals(x: GetSkillPath(id: id), y: Path.GetFullPath(path: path)) ||
                string.Equals(a: filename, b: HashedFileName(id: id, legacyCaseFold: true) + ".json",
                    comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: filename, b: LegacyFileName(id: id, windows: true) + ".json",
                    comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: filename, b: LegacyFileName(id: id, windows: false) + ".json",
                    comparisonType: StringComparison.OrdinalIgnoreCase)) return;
            throw new InvalidDataException(
                message: "Existing skill filename does not match its identity; preserved without changes.");
        }

        private void MigrateRecord(string existingPath, string canonicalPath)
        {
            if (PathComparer.Equals(x: Path.GetFullPath(path: existingPath), y: canonicalPath)) return;
            // WHY: one same-directory rename preserves the complete old bytes if the later content write fails.
            // File.Move refuses an occupied destination; migration never chooses a winning duplicate.
            File.Move(sourceFileName: existingPath, destFileName: canonicalPath);
            QueueDurability();
        }

        private static SkillRecord ReadRecordStrict(string path, string expectedId)
        {
            string json;
            try
            {
                if (new FileInfo(fileName: path).Length > MaxRecordBytes)
                    throw new InvalidDataException(message: $"Skill record exceeds the {MaxRecordBytes}-byte limit.");
                json = File.ReadAllText(path: path);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }

            SkillRecord record;
            try
            {
                record = JsonConvert.DeserializeObject<SkillRecord>(value: json, settings: JsonSettings);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    message: "Existing skill record is not readable JSON; preserved without changes.",
                    innerException: ex);
            }

            if (record == null || string.IsNullOrWhiteSpace(value: record.Id) || record.Version < 0 ||
                (expectedId != null &&
                 !string.Equals(a: Normalize(value: record.Id), b: expectedId,
                     comparisonType: StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    message: "Existing skill record has invalid identity or version; preserved without changes.");
            return record;
        }

        private string GetSkillPath(string id)
        {
            string path = Path.GetFullPath(path: Path.Combine(path1: _dir, path2: CanonicalFileName(id: id) + ".json"));
            string prefix = _dir.EndsWith(value: Path.DirectorySeparatorChar.ToString(),
                comparisonType: StringComparison.Ordinal)
                ? _dir
                : _dir + Path.DirectorySeparatorChar;
            if (!path.StartsWith(value: prefix, comparisonType: PathComparison))
                throw new InvalidOperationException(message: "Skill path escapes its store root.");
            return path;
        }

        private static string CanonicalFileName(string id)
        {
            return HashedFileName(id: id, legacyCaseFold: false);
        }

        private static string HashedFileName(string id, bool legacyCaseFold)
        {
            using SHA256 hash = SHA256.Create();
            // WHY: replacement fallback maps different invalid surrogate ids onto the same file key.
            string source = Normalize(value: id);
            if (legacyCaseFold) source = source.ToUpperInvariant();
            byte[] bytes =
                hash.ComputeHash(
                    buffer: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                        .GetBytes(s: source));
            // WHY: ToUpperInvariant is not OrdinalIgnoreCase identity (for example, long-s and ASCII S).
            // Preserve the original stored id; aliases resolve it through FindRecord instead of renaming it.
            StringBuilder name = new(value: legacyCaseFold ? "skill-" : "skill-v2-");
            foreach (byte value in bytes) name.Append(value: value.ToString(format: "x2"));
            return name.ToString();
        }

        private static string LegacyFileName(string id, bool windows)
        {
            StringBuilder safe = new();
            bool changed = false;
            foreach (char c in id)
            {
                bool invalid = c == '\0' || c == '/' || (windows && (c < 32 || "<>:\"\\|?*".IndexOf(value: c) >= 0));
                safe.Append(value: invalid ? '_' : c);
                changed |= invalid;
            }

            if (!changed) return safe.ToString();
            uint hash = 2166136261u;
            foreach (char c in id) hash = unchecked((hash ^ c) * 16777619u);
            return $"{safe}_{hash:x8}";
        }

        private void AtomicWriteAllText(string path, string contents, CancellationToken cancellationToken = default)
        {
            if (Encoding.UTF8.GetByteCount(s: contents) > MaxRecordBytes)
                throw new InvalidDataException(message: $"Skill record exceeds the {MaxRecordBytes}-byte limit.");
            // WHY: both the world directory and the final file contain hashes. Keep the temporary name short on Windows.
            string temporary = Path.Combine(path1: Path.GetDirectoryName(path: path),
                path2: "skill-" + Guid.NewGuid().ToString(format: "N") + ".tmp");
            try
            {
                File.WriteAllText(path: temporary, contents: contents);
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(path: path))
                    File.Replace(sourceFileName: temporary, destinationFileName: path, destinationBackupFileName: null);
                else File.Move(sourceFileName: temporary, destFileName: path);
            }
            finally
            {
                try
                {
                    if (File.Exists(path: temporary)) File.Delete(path: temporary);
                }
                catch (Exception failure) when (failure is IOException || failure is UnauthorizedAccessException ||
                                                failure is System.Security.SecurityException)
                {
                }
            }
        }

        /// <summary>
        /// Takes the directory gate for a SYNCHRONOUS operation. The free gate is the common case and
        /// costs one non-blocking probe; the two busy cases are deliberately different.
        /// <para>
        /// The platform fork arrived with these tests in 7.36.0 and was lost in the publication wave of
        /// 7.39.0, which left the WebGL half running everywhere. On a desktop or editor thread that
        /// turned "wait your turn" into "Skill store is busy" for a caller that had no way to know a
        /// turn was even needed: two mods (or two coordinators over one folder) saving a skill in the
        /// same moment produced one saved skill and one thrown exception, and the synchronous API -
        /// which is what SkillAuthoringCoordinator, AgentBuilder and Save/Delete/Mutate all use - has no
        /// retry of its own, so the second edit was simply lost. It now waits and then runs, as before.
        /// </para>
        /// </summary>
        private void Enter(SemaphoreSlim gate)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            ThrowIfConfirming();
            EnterOperation();
            try
            {
                if (gate.Wait(millisecondsTimeout: 0)) return;
#if UNITY_WEBGL && !UNITY_EDITOR
                throw new InvalidOperationException("Skill store is busy; retry after the current operation.");
#else
                // WHY: a queued asynchronous owner may need this calling thread to release its gate.
                if (Volatile.Read(location: ref _state.AsyncUsers) > 0)
                    throw new InvalidOperationException(
                        message: "Skill store is busy; retry after the current operation.");
                gate.Wait();
#endif
            }
            catch
            {
                ExitOperation();
                throw;
            }
        }

        private void ExitSync()
        {
            _gate.Release();
            ExitOperation();
        }

        /// <summary>
        /// Takes the directory gate for an ASYNCHRONOUS operation and marks it in flight for as long as
        /// it is queued or holding, so <see cref="Enter"/> can refuse to park a thread behind it. The
        /// mark is raised before the wait on purpose: a queued async operation can win the gate the
        /// instant it is released, and a synchronous caller must not be parked behind that either.
        /// </summary>
        private async Task<AsyncLease> EnterAsync(CancellationToken cancellationToken)
        {
            EnterOperation();
            Interlocked.Increment(location: ref _state.AsyncUsers);
            try
            {
                await _gate.WaitAsync(cancellationToken: cancellationToken);
            }
            catch
            {
                Interlocked.Decrement(location: ref _state.AsyncUsers);
                ExitOperation();
                throw;
            }

            return new AsyncLease(store: this);
        }

        private readonly struct AsyncLease : IDisposable
        {
            private readonly FileSkillStore _store;

            internal AsyncLease(FileSkillStore store)
            {
                _store = store;
            }

            public void Dispose()
            {
                _store._gate.Release();
                Interlocked.Decrement(location: ref _store._state.AsyncUsers);
                _store.ExitOperation();
            }
        }

        private void ThrowIfConfirming()
        {
            if (Confirming.Value != null)
                throw new InvalidOperationException(
                    message: "A skill durability callback cannot reenter skill storage.");
        }

        private void RequireConfirmed()
        {
            if (_state.PendingConfirmation != null)
                throw new InvalidOperationException(
                    message: "Skill durability is unconfirmed; await an async read before using stored records.");
        }

        private void QueueDurability()
        {
            // WHY: Only a caller-supplied confirmation hook is asynchronous, so only it can leave an
            // unresolved confirmation behind. Durability on WebGL is answered synchronously by the
            // engine (CoreAiWebGlPersistence.Sync), so this path must NOT park a pending confirmation
            // of its own: it used to do that unconditionally under "#if UNITY_WEBGL && !UNITY_EDITOR",
            // and every production caller reaching here is synchronous (SkillAuthoringCoordinator,
            // AgentBuilder, Save/Delete/Mutate) - nothing ever cleared it. The first skill written in
            // the browser poisoned the store, and every later synchronous call threw "Skill durability
            // is unconfirmed". Reading poisoned it too: MigrateRecord runs from TryLoad, so a single
            // skill file left under a legacy name turned a plain read into an exception the read's own
            // catch deliberately lets through.
            // The same correction is in FileLuaScriptVersionStore.Mutate; the two must stay in step.
            if (_customConfirmation) RecordPending(host: _host);
            if (!CoreAiWebGlPersistence.Sync()) throw new SkillStoreDurabilityException(id: "store");
        }

        private void RecordPending(ILlmAsyncMarshaler host)
        {
            _state.Generation++;
            _state.PendingConfirmation = async () =>
            {
                await host.InvokeAsync(async () =>
                {
                    DirectoryState previous = Confirming.Value;
                    Confirming.Value = _state;
                    try
                    {
                        if (!await _confirm(arg: CancellationToken.None))
                            throw new IOException(message: "Skill durability confirmation failed.");
                        return true;
                    }
                    finally
                    {
                        Confirming.Value = previous;
                    }
                }, cancellationToken: CancellationToken.None);
            };
        }

        private async Task ConfirmPendingAsync(string id)
        {
            Func<Task> pending = _state.PendingConfirmation;
            if (pending == null) return;
            long generation = _state.Generation;
            try
            {
                await pending();
            }
            catch (Exception ex)
            {
                throw new SkillStoreDurabilityException(id: id, innerException: ex);
            }

            if (_state.Generation == generation) _state.PendingConfirmation = null;
        }

        private Task<T> FileWorkAsync<T>(Func<T> work, CancellationToken token)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return _host.InvokeAsync(() => { token.ThrowIfCancellationRequested(); return Task.FromResult(work()); }, token);
#else
            return Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return work();
            }, cancellationToken: token);
#endif
        }

        private async Task<List<(SkillRecord Record, string Path)>> ReadRecordsAsync(CancellationToken token)
        {
            string[] paths = await FileWorkAsync(work: GetRecordPaths, token: token);
            List<(SkillRecord Record, string Path)> records = new(capacity: paths.Length);
            HashSet<string> ids = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                SkillRecord record = await FileWorkAsync(() =>
                {
                    SkillRecord loaded = ReadRecordStrict(path: path, expectedId: null);
                    if (loaded != null) ValidateRecordPath(path: path, id: loaded.Id);
                    return loaded;
                }, token: token);
                if (record == null) continue;
                if (!ids.Add(item: Normalize(value: record.Id)))
                    throw new InvalidDataException(message: "Ambiguous skill identity; all files preserved.");
                records.Add(item: (record, path));
#if UNITY_WEBGL && !UNITY_EDITOR
                await _host.DelayAsync(1, token);
#endif
            }

            return records;
        }

        /// <inheritdoc />
        public async Task<SkillRecord> LoadAsync(string id, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            SkillStoreCallbackContext.ThrowIfActive();
            ThrowIfConfirming();
            string key = Normalize(value: id);
            if (key.Length == 0) return null;
            using (await EnterAsync(cancellationToken: cancellationToken))
            {
                await ConfirmPendingAsync(id: key);
                List<(SkillRecord Record, string Path)> records = await ReadRecordsAsync(token: cancellationToken);
                foreach ((SkillRecord record, string path) in records)
                {
                    if (!string.Equals(a: Normalize(value: record.Id), b: key,
                            comparisonType: StringComparison.OrdinalIgnoreCase)) continue;
                    string canonical = await FileWorkAsync(() => GetSkillPath(id: record.Id), token: cancellationToken);
                    if (!PathComparer.Equals(x: Path.GetFullPath(path: path), y: canonical))
                    {
                        await FileWorkAsync(() =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            File.Move(sourceFileName: path, destFileName: canonical);
                            return true;
                        }, token: cancellationToken);
                        RecordPending(host: _host);
                        await ConfirmPendingAsync(id: key);
                    }

                    return record;
                }

                return null;
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<SkillRecord>> ListAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            SkillStoreCallbackContext.ThrowIfActive();
            ThrowIfConfirming();
            using (await EnterAsync(cancellationToken: cancellationToken))
            {
                await ConfirmPendingAsync(id: "store");
                List<(SkillRecord Record, string Path)> entries = await ReadRecordsAsync(token: cancellationToken);
                List<SkillRecord> records = new(capacity: entries.Count);
                foreach ((SkillRecord record, string path) in entries) records.Add(item: record);
                records.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(x: left.Id, y: right.Id));
                return records.AsReadOnly();
            }
        }

        /// <inheritdoc />
        public async Task<TResult> MutateAndPublishAsync<TResult>(string id,
            Func<SkillRecord, SkillStoreMutation<TResult>> prepare,
            Func<TResult, CancellationToken, Task> publish, ILlmAsyncMarshaler callbackContext,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            SkillStoreCallbackContext.ThrowIfActive();
            ThrowIfConfirming();
            if (prepare == null) throw new ArgumentNullException(paramName: nameof(prepare));
            if (callbackContext == null) throw new ArgumentNullException(paramName: nameof(callbackContext));
            string key = Normalize(value: id);
            if (key.Length == 0)
                throw new ArgumentException(message: "Skill id must not be empty.", paramName: nameof(id));
            using (await EnterAsync(cancellationToken: cancellationToken))
            {
                await ConfirmPendingAsync(id: key);
                List<(SkillRecord Record, string Path)> entries = await ReadRecordsAsync(token: cancellationToken);
                SkillRecord current = null;
                string existingPath = null;
                foreach ((SkillRecord record, string path) in entries)
                    if (string.Equals(a: Normalize(value: record.Id), b: key,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        current = record;
                        existingPath = path;
                    }

                string stableId = current?.Id ?? key;
                // An existing legacy file is replaced atomically in place; read-time migration can happen later.
                string target = existingPath ??
                                await FileWorkAsync(() => GetSkillPath(id: stableId), token: cancellationToken);
                SkillStoreMutation<TResult> mutation = await callbackContext.InvokeAsync(
                                                           () => Task.FromResult(
                                                               result: SkillStoreCallbackContext.Run(() =>
                                                                   prepare(arg: current))),
                                                           cancellationToken: cancellationToken)
                                                       ?? throw new InvalidOperationException(
                                                           message: "Skill store mutator returned null.");
                string json = null;
                if (mutation.Save)
                {
                    if (mutation.Record == null || !string.Equals(a: Normalize(value: mutation.Record.Id), b: key,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(message: "A skill mutation cannot write a different key.");
                    SkillRecord snapshot = new(id: stableId, description: mutation.Record.Description,
                        instructions: mutation.Record.Instructions,
                        toolNames: mutation.Record.ToolNames, version: mutation.Record.Version,
                        sections: mutation.Record.Sections);
                    if (snapshot.Version < 0)
                        throw new InvalidDataException(message: "Skill version must not be negative.");
                    json = await FileWorkAsync(
                        () => JsonConvert.SerializeObject(value: snapshot, settings: JsonSettings),
                        token: cancellationToken);
                }

                bool changed = mutation.Save || (mutation.Delete && current != null);
                cancellationToken.ThrowIfCancellationRequested();
                if (changed)
                {
                    await FileWorkAsync(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (mutation.Delete)
                        {
                            File.Delete(path: target);
                        }
                        else
                        {
                            Directory.CreateDirectory(path: _dir);
                            AtomicWriteAllText(path: target, contents: json, cancellationToken: cancellationToken);
                        }

                        return true;
                    }, token: cancellationToken);
                    RecordPending(host: callbackContext);
                    await ConfirmPendingAsync(id: key);
                }

                await SkillStoreCallbackContext.PublishAsync(id: key, result: mutation.Result, publish: publish,
                    context: callbackContext);
                return mutation.Result;
            }
        }

        private void ThrowIfDisposed()
        {
            lock (_lifeLock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(FileSkillStore));
            }
        }

        private void EnterOperation()
        {
            lock (_lifeLock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(FileSkillStore));
                _activeOperations++;
            }
        }

        private void ExitOperation()
        {
            lock (_lifeLock)
            {
                _activeOperations--;
                ReleaseStateIfIdle();
            }
        }

        private void ReleaseStateIfIdle()
        {
            if (_disposed && _activeOperations == 0 && !_leaseReleased)
            {
                _leaseReleased = true;
                _stateLease.Dispose();
            }
        }

        public void Dispose()
        {
            lock (_lifeLock)
            {
                _disposed = true;
                ReleaseStateIfIdle();
            }
        }

        private static string Normalize(string value)
        {
            return (value ?? "").Trim();
        }
    }
}
