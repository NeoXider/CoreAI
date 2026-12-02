using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace CoreAI.Infrastructure.Lua
{
    /// <summary>
    /// Atomic version persistence with lazy loading and staged snapshots. Private file/JSON work runs
    /// on a worker on desktop and on the host in WebGL. The canonical-path gate remains held through
    /// durability confirmation and snapshot publication. Failed flushes remain pending across instances.
    /// </summary>
    public sealed class FileLuaScriptVersionStore : ILuaScriptVersionStore, IAsyncLuaScriptVersionStore
    {
        /// <summary>Maximum encoded file size; larger files fail explicitly without truncation.</summary>
        public const int MaxStoreBytes = 4 * 1024 * 1024;

        private sealed class PathState
        {
            internal readonly SemaphoreSlim Gate = new(initialCount: 1, maxCount: 1);
            internal Func<Task> PendingConfirmation;
            internal long Generation;
        }

        private static readonly ConcurrentDictionary<string, PathState> FileLocks = new(
            comparer: Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static readonly AsyncLocal<PathState> Confirming = new();
        private static readonly JsonSerializerSettings JsonSettings = new() { Formatting = Formatting.Indented };
        private readonly IGameLogger _logger;
        private readonly string _filePath;

        /// <summary>The resolved storage file; internal test seam for storage-root checks.</summary>
        internal string StoragePath => _filePath;

        private readonly PathState _state;
        private readonly ILlmAsyncMarshaler _host;
        private readonly Func<CancellationToken, Task<bool>> _confirm;
        private readonly bool _customConfirmation;
        private readonly int _maxIntermediateRevisions;
        private readonly long _maxTotalBytes;
        internal static Action BeforeAtomicReplaceForTesting;

        /// <summary>
        /// Synchronous durability answer for the synchronous mutation path. Defaults to
        /// <see cref="CoreAiWebGlPersistence.Sync"/>, which is true everywhere except a WebGL page that
        /// never armed automatic persistence. Internal setter is the test seam: the refusal branch is
        /// otherwise unreachable outside a misconfigured browser.
        /// </summary>
        internal Func<bool> FlushDurabilityForTesting
        {
            get => _flushDurability;
            set => _flushDurability = value ?? CoreAiWebGlPersistence.Sync;
        }

        private Func<bool> _flushDurability = CoreAiWebGlPersistence.Sync;

        public FileLuaScriptVersionStore(IGameLogger logger,
            int maxIntermediateRevisions = VersionRetentionPolicy.DefaultMaxIntermediateRevisions,
            long maxTotalBytes = VersionRetentionPolicy.DefaultMaxTotalBytes)
            : this(logger: logger, jsonFilePath: CoreAiStorageRoot.Combine(CoreAiPersistentPaths.LuaScriptVersions,
                    "lua_script_versions.json"), maxIntermediateRevisions: maxIntermediateRevisions,
                maxTotalBytes: maxTotalBytes)
        {
        }

        /// <summary>Configures persistence without creating directories or reading files.</summary>
        public FileLuaScriptVersionStore(IGameLogger logger, string jsonFilePath,
            int maxIntermediateRevisions = VersionRetentionPolicy.DefaultMaxIntermediateRevisions,
            long maxTotalBytes = VersionRetentionPolicy.DefaultMaxTotalBytes,
            ILlmAsyncMarshaler host = null, Func<CancellationToken, Task<bool>> confirmDurabilityAsync = null)
        {
            _logger = logger ?? throw new ArgumentNullException(paramName: nameof(logger));
            _filePath = Path.GetFullPath(path: jsonFilePath ??
                                               throw new ArgumentNullException(paramName: nameof(jsonFilePath)));
            _state = FileLocks.GetOrAdd(key: _filePath, _ => new PathState());
            _host = host ?? UnityMainThreadLlmAsyncMarshaler.Instance;
            _customConfirmation = confirmDurabilityAsync != null;
            _confirm = confirmDurabilityAsync ??
                       (token => CoreAiWebGlPersistence.SyncAsync(cancellationToken: token).AsTask());
            _maxIntermediateRevisions = maxIntermediateRevisions;
            _maxTotalBytes = maxTotalBytes;
        }

        private MemoryLuaScriptVersionStore NewMemory()
        {
            return new MemoryLuaScriptVersionStore(maxIntermediateRevisions: _maxIntermediateRevisions,
                maxTotalBytes: _maxTotalBytes);
        }

        public bool TryGetSnapshot(string key, out LuaScriptVersionRecord snapshot)
        {
            snapshot = Read(memory => memory.TryGetSnapshot(scriptKey: key, snapshot: out LuaScriptVersionRecord record)
                ? record
                : null);
            return snapshot != null;
        }

        public IReadOnlyList<string> GetKnownKeys()
        {
            return Read(memory => memory.GetKnownKeys());
        }

        public string BuildAgentPromptSection(string key)
        {
            return Read(memory => memory.BuildAgentPromptSection(scriptKey: key));
        }

        public void SeedOriginal(string key, string source, bool overwriteExistingOriginal = false)
        {
            Mutate(memory => memory.SeedOriginalChanged(scriptKey: key, originalLuaSource: source,
                overwriteExistingOriginal: overwriteExistingOriginal));
        }

        public void RecordSuccessfulExecution(string key, string source)
        {
            Mutate(memory => memory.RecordSuccessfulExecutionChanged(scriptKey: key, executedLuaSource: source));
        }

        public void ResetToOriginal(string key)
        {
            Mutate(memory => memory.ResetToOriginalChanged(scriptKey: key));
        }

        public void ResetToRevision(string key, int revisionIndex)
        {
            Mutate(memory => memory.ResetToRevisionChanged(scriptKey: key, revisionIndex: revisionIndex));
        }

        public void ResetAllToOriginal()
        {
            Mutate(memory =>
            {
                bool changed = false;
                foreach (string key in memory.GetKnownKeys()) changed |= memory.ResetToOriginalChanged(scriptKey: key);
                return changed;
            });
        }

        public Task<LuaScriptVersionRecord> GetSnapshotAsync(string key, CancellationToken cancellationToken = default)
        {
            return ReadAsync(
                memory => memory.TryGetSnapshot(scriptKey: key, snapshot: out LuaScriptVersionRecord record)
                    ? record
                    : null,
                token: cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetKnownKeysAsync(CancellationToken cancellationToken = default)
        {
            return ReadAsync(memory => memory.GetKnownKeys(), token: cancellationToken);
        }

        public Task SeedOriginalAsync(string key, string source, bool overwriteExistingOriginal = false,
            CancellationToken cancellationToken = default)
        {
            return MutateAsync(
                memory => memory.SeedOriginalChanged(scriptKey: key, originalLuaSource: source,
                    overwriteExistingOriginal: overwriteExistingOriginal),
                token: cancellationToken);
        }

        public Task RecordSuccessfulExecutionAsync(string key, string source,
            CancellationToken cancellationToken = default)
        {
            return MutateAsync(
                memory => memory.RecordSuccessfulExecutionChanged(scriptKey: key, executedLuaSource: source),
                token: cancellationToken);
        }

        private void EnterSync()
        {
            ThrowIfConfirming();
            if (!_state.Gate.Wait(millisecondsTimeout: 0))
                throw new InvalidOperationException(
                    message: "Version store is busy; retry after the current operation.");
        }

        private void ThrowIfConfirming()
        {
            if (Confirming.Value != null)
                throw new InvalidOperationException(
                    message: "A version durability callback cannot reenter version storage.");
        }

        private void RequireConfirmed()
        {
            if (_state.PendingConfirmation != null)
                throw new InvalidOperationException(
                    message: "Version durability is unconfirmed; await an async read before using stored revisions.");
        }

        private T Read<T>(Func<MemoryLuaScriptVersionStore, T> read)
        {
            EnterSync();
            try
            {
                RequireConfirmed();
                return read(arg: LoadStaged());
            }
            finally
            {
                _state.Gate.Release();
            }
        }

        private void Mutate(Func<MemoryLuaScriptVersionStore, bool> mutate)
        {
            EnterSync();
            try
            {
                RequireConfirmed();
                MemoryLuaScriptVersionStore staged = LoadStaged();
                if (mutate(arg: staged))
                {
                    WriteAtomically(contents: Serialize(memory: staged), token: CancellationToken.None);
                    // WHY: Only a caller-supplied confirmation hook is asynchronous, so only it can leave
                    // an unresolved confirmation behind. Durability on WebGL is now answered synchronously
                    // by the engine (CoreAiWebGlPersistence.Sync), so this path must NOT park a pending
                    // confirmation of its own: it used to do that unconditionally under
                    // "#if UNITY_WEBGL && !UNITY_EDITOR", and the production callers of this API
                    // (LuaCsModRuntime.RecordRevision, LuaCsVersioningRuntimeBindings, the demo
                    // controllers) are all synchronous, so nothing ever cleared it. The first mod that
                    // recorded a revision poisoned the store and every later synchronous call threw
                    // "Version durability is unconfirmed" - two errors per mod load in the browser.
                    if (_customConfirmation) RecordPending();
                    if (!_flushDurability())
                        throw new IOException(
                            message:
                            "Version write committed locally, but the browser page has no durable storage armed.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(feature: GameLogFeature.Core,
                    message: $"Version persistence failed ({ex.GetType().Name}).");
                throw;
            }
            finally
            {
                _state.Gate.Release();
            }
        }

        private async Task<T> ReadAsync<T>(Func<MemoryLuaScriptVersionStore, T> read, CancellationToken token)
        {
            ThrowIfConfirming();
            await _state.Gate.WaitAsync(cancellationToken: token);
            try
            {
                await ConfirmPendingAsync();
                MemoryLuaScriptVersionStore staged = await LoadStagedAsync(token: token);
                T result = await FileWorkAsync(() => read(arg: staged), token: token);
                return result;
            }
            finally
            {
                _state.Gate.Release();
            }
        }

        private async Task MutateAsync(Func<MemoryLuaScriptVersionStore, bool> mutate, CancellationToken token)
        {
            ThrowIfConfirming();
            await _state.Gate.WaitAsync(cancellationToken: token);
            try
            {
                await ConfirmPendingAsync();
                MemoryLuaScriptVersionStore staged = await LoadStagedAsync(token: token);
                bool changed = await FileWorkAsync(() => mutate(arg: staged), token: token);
                if (changed)
                {
                    string json = await FileWorkAsync(() => Serialize(memory: staged), token: token);
                    await FileWorkAsync(() =>
                    {
                        WriteAtomically(contents: json, token: token);
                        return true;
                    }, token: token);
                    RecordPending();
                    await ConfirmPendingAsync();
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                await _host.InvokeAsync(() =>
                {
                    _logger.LogError(feature: GameLogFeature.Core,
                        message: $"Version persistence failed ({ex.GetType().Name}).");
                    return Task.FromResult(result: true);
                }, cancellationToken: CancellationToken.None);
                throw;
            }
            finally
            {
                _state.Gate.Release();
            }
        }

        private void RecordPending()
        {
            _state.Generation++;
            _state.PendingConfirmation = async () =>
            {
                await _host.InvokeAsync(async () =>
                {
                    PathState previous = Confirming.Value;
                    Confirming.Value = _state;
                    try
                    {
                        if (!await _confirm(arg: CancellationToken.None))
                            throw new IOException(message: "Version durability confirmation failed.");
                        return true;
                    }
                    finally
                    {
                        Confirming.Value = previous;
                    }
                }, cancellationToken: CancellationToken.None);
            };
        }

        private async Task ConfirmPendingAsync()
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
                throw new IOException(
                    message:
                    "Version storage is locally committed but durability remains unconfirmed; do not replay the edit.",
                    innerException: ex);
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

        private MemoryLuaScriptVersionStore LoadStaged()
        {
            return Import(dto: ReadDto());
        }

        private async Task<MemoryLuaScriptVersionStore> LoadStagedAsync(CancellationToken token)
        {
            PersistRootDto dto = await FileWorkAsync(work: ReadDto, token: token);
#if UNITY_WEBGL && !UNITY_EDITOR
            List<LuaScriptVersionRecord> records = new(dto.slots.Count);
            foreach (PersistSlotDto slot in dto.slots)
            {
                records.Add(await FileWorkAsync(() => ToRecord(slot), token));
                await _host.DelayAsync(1, token);
            }
            return await FileWorkAsync(() => { MemoryLuaScriptVersionStore staged =
 NewMemory(); staged.ImportFromRecords(records); return staged; }, token);
#else
            return await FileWorkAsync(() => Import(dto: dto), token: token);
#endif
        }

        private PersistRootDto ReadDto()
        {
            string json;
            try
            {
                if (new FileInfo(fileName: _filePath).Length > MaxStoreBytes)
                    throw new InvalidDataException(message: $"Version store exceeds the {MaxStoreBytes}-byte limit.");
                json = File.ReadAllText(path: _filePath);
            }
            catch (FileNotFoundException)
            {
                return new PersistRootDto();
            }
            catch (DirectoryNotFoundException)
            {
                return new PersistRootDto();
            }

            PersistRootDto dto;
            try
            {
                dto = JsonConvert.DeserializeObject<PersistRootDto>(value: json, settings: JsonSettings);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(message: "Version store JSON is corrupt; existing data is preserved.",
                    innerException: ex);
            }

            if (dto?.slots == null)
                throw new InvalidDataException(message: "Version store has no valid slots collection.");
            HashSet<string> keys = new(comparer: StringComparer.Ordinal);
            foreach (PersistSlotDto slot in dto.slots)
                if (slot == null || string.IsNullOrWhiteSpace(value: slot.scriptKey) || slot.history == null ||
                    !keys.Add(item: slot.scriptKey.Trim()))
                    throw new InvalidDataException(message: "Version store contains invalid or duplicate slots.");
            return dto;
        }

        private MemoryLuaScriptVersionStore Import(PersistRootDto dto)
        {
            List<LuaScriptVersionRecord> records = new(capacity: dto.slots.Count);
            foreach (PersistSlotDto slot in dto.slots) records.Add(item: ToRecord(slot: slot));
            MemoryLuaScriptVersionStore staged = NewMemory();
            staged.ImportFromRecords(records: records);
            return staged;
        }

        private static LuaScriptVersionRecord ToRecord(PersistSlotDto slot)
        {
            List<LuaScriptRevision> history = new(capacity: slot.history.Count);
            HashSet<int> indices = new();
            foreach (PersistRevDto revision in slot.history)
            {
                if (revision == null || revision.index < 0 || !indices.Add(item: revision.index))
                    throw new InvalidDataException(message: "Version store contains invalid revision indices.");
                history.Add(item: new LuaScriptRevision(index: revision.index, source: revision.source ?? "",
                    utcTicks: revision.utcTicks));
            }

            return new LuaScriptVersionRecord(scriptKey: slot.scriptKey.Trim(), originalLua: slot.originalLua ?? "",
                currentLua: slot.currentLua ?? "",
                history: history);
        }

        private static string Serialize(MemoryLuaScriptVersionStore memory)
        {
            PersistRootDto root = new();
            foreach (LuaScriptVersionRecord record in memory.ExportAllRecords())
            {
                PersistSlotDto slot = new()
                    { scriptKey = record.ScriptKey, originalLua = record.OriginalLua, currentLua = record.CurrentLua };
                foreach (LuaScriptRevision revision in record.History)
                    slot.history.Add(item: new PersistRevDto
                        { index = revision.Index, source = revision.Source, utcTicks = revision.UtcTicks });
                root.slots.Add(item: slot);
            }

            string json = JsonConvert.SerializeObject(value: root, settings: JsonSettings);
            if (Encoding.UTF8.GetByteCount(s: json) > MaxStoreBytes)
                throw new InvalidDataException(message: $"Version store exceeds the {MaxStoreBytes}-byte limit.");
            return json;
        }

        private void WriteAtomically(string contents, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: _filePath));
            string temporary = _filePath + "." + Guid.NewGuid().ToString(format: "N") + ".tmp";
            try
            {
                File.WriteAllText(path: temporary, contents: contents,
                    encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                BeforeAtomicReplaceForTesting?.Invoke();
                token.ThrowIfCancellationRequested();
                if (File.Exists(path: _filePath))
                    File.Replace(sourceFileName: temporary, destinationFileName: _filePath,
                        destinationBackupFileName: null);
                else File.Move(sourceFileName: temporary, destFileName: _filePath);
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

        // Field names preserve the existing JsonUtility file format for old installs.
        [Serializable]
        private sealed class PersistRootDto
        {
            [JsonProperty(Required = Required.Always)]
            public List<PersistSlotDto> slots = new();
        }

        [Serializable]
        private sealed class PersistSlotDto
        {
            public string scriptKey = "";
            public string originalLua = "";
            public string currentLua = "";
            public List<PersistRevDto> history = new();
        }

        [Serializable]
        private sealed class PersistRevDto
        {
            public int index;
            public string source = "";
            public long utcTicks;
        }
    }
}
