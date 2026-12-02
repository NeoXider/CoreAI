using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// In-memory Lua script version store with original/current revision tracking. History is bounded by
    /// <see cref="VersionRetentionPolicy"/>: only the original, the current, and the last N intermediate
    /// revisions (plus a total byte budget) are kept per key, so a long-running session cannot grow a
    /// key's history without limit. Evicted revisions keep their original <see cref="LuaScriptRevision.Index"/>
    /// numbering (indices are never reassigned), so callers that reference a revision by index must not
    /// assume the index equals its position in <see cref="LuaScriptVersionRecord.History"/>.
    /// </summary>
    public sealed class MemoryLuaScriptVersionStore : ILuaScriptVersionStore, IAsyncLuaScriptVersionStore
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, Slot> _slots = new(comparer: StringComparer.Ordinal);
        private readonly int _maxIntermediateRevisions;
        private readonly long _maxTotalBytes;

        public MemoryLuaScriptVersionStore(
            int maxIntermediateRevisions = VersionRetentionPolicy.DefaultMaxIntermediateRevisions,
            long maxTotalBytes = VersionRetentionPolicy.DefaultMaxTotalBytes)
        {
            _maxIntermediateRevisions = maxIntermediateRevisions;
            _maxTotalBytes = maxTotalBytes;
        }

        private sealed class Slot
        {
            public string OriginalLua = "";
            public string CurrentLua = "";
            public readonly List<LuaScriptRevision> History = new();

            /// <summary>Next stable sequence number to assign; independent of History.Count so numbering stays stable across evictions.</summary>
            public int NextIndex;
        }

        /// <inheritdoc />
        public Task<LuaScriptVersionRecord> GetSnapshotAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: TryGetSnapshot(scriptKey: key, snapshot: out LuaScriptVersionRecord snapshot)
                ? snapshot
                : null);
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<string>> GetKnownKeysAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result: GetKnownKeys());
        }

        /// <inheritdoc />
        public Task SeedOriginalAsync(string key, string source, bool overwriteExistingOriginal = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SeedOriginal(scriptKey: key, originalLuaSource: source,
                overwriteExistingOriginal: overwriteExistingOriginal);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task RecordSuccessfulExecutionAsync(string key, string source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecordSuccessfulExecution(scriptKey: key, executedLuaSource: source);
            return Task.CompletedTask;
        }

        public bool TryGetSnapshot(string scriptKey, out LuaScriptVersionRecord snapshot)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return false;

            string key = scriptKey.Trim();
            lock (_lock)
            {
                if (!_slots.TryGetValue(key: key, value: out Slot slot) || slot.History.Count == 0) return false;

                List<LuaScriptRevision> copy = new(capacity: slot.History.Count);
                for (int i = 0; i < slot.History.Count; i++) copy.Add(item: slot.History[index: i]);

                snapshot = new LuaScriptVersionRecord(scriptKey: key, originalLua: slot.OriginalLua,
                    currentLua: slot.CurrentLua, history: copy);
                return true;
            }
        }

        public void RecordSuccessfulExecution(string scriptKey, string executedLuaSource)
        {
            RecordSuccessfulExecutionChanged(scriptKey: scriptKey, executedLuaSource: executedLuaSource);
        }

        /// <summary>
        /// Same as <see cref="RecordSuccessfulExecution"/> but reports whether a new revision was actually
        /// appended, so file-backed stores can skip a redundant disk write for a no-op reload.
        /// </summary>
        public bool RecordSuccessfulExecutionChanged(string scriptKey, string executedLuaSource)
        {
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return false;

            string key = scriptKey.Trim();
            string lua = executedLuaSource ?? "";
            long now = DateTime.UtcNow.Ticks;
            lock (_lock)
            {
                if (!_slots.TryGetValue(key: key, value: out Slot slot))
                {
                    slot = new Slot();
                    _slots[key: key] = slot;
                    slot.OriginalLua = lua;
                    slot.CurrentLua = lua;
                    slot.History.Add(item: new LuaScriptRevision(index: 0, source: lua, utcTicks: now));
                    slot.NextIndex = 1;
                    return true;
                }

                if (string.Equals(a: slot.CurrentLua, b: lua, comparisonType: StringComparison.Ordinal)) return false;

                int next = slot.NextIndex++;
                slot.History.Add(item: new LuaScriptRevision(index: next, source: lua, utcTicks: now));
                slot.CurrentLua = lua;
                VersionRetentionPolicy.Enforce(history: slot.History,
                    maxIntermediateRevisions: _maxIntermediateRevisions, maxTotalBytes: _maxTotalBytes);
                return true;
            }
        }

        public void SeedOriginal(string scriptKey, string originalLuaSource, bool overwriteExistingOriginal = false)
        {
            SeedOriginalChanged(scriptKey: scriptKey, originalLuaSource: originalLuaSource,
                overwriteExistingOriginal: overwriteExistingOriginal);
        }

        /// <summary>Same as <see cref="SeedOriginal"/> but reports whether the store was actually mutated.</summary>
        public bool SeedOriginalChanged(string scriptKey, string originalLuaSource,
            bool overwriteExistingOriginal = false)
        {
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return false;

            string key = scriptKey.Trim();
            string seed = originalLuaSource ?? "";
            long now = DateTime.UtcNow.Ticks;
            lock (_lock)
            {
                if (!_slots.TryGetValue(key: key, value: out Slot slot))
                {
                    slot = new Slot();
                    _slots[key: key] = slot;
                    slot.OriginalLua = seed;
                    slot.CurrentLua = seed;
                    slot.History.Add(item: new LuaScriptRevision(index: 0, source: seed, utcTicks: now));
                    slot.NextIndex = 1;
                    return true;
                }

                if (overwriteExistingOriginal || string.IsNullOrEmpty(value: slot.OriginalLua))
                {
                    slot.OriginalLua = seed;
                    slot.CurrentLua = seed;
                    slot.History.Clear();
                    slot.History.Add(item: new LuaScriptRevision(index: 0, source: seed, utcTicks: now));
                    slot.NextIndex = 1;
                    return true;
                }

                return false;
            }
        }

        public void ResetToOriginal(string scriptKey)
        {
            ResetToOriginalChanged(scriptKey: scriptKey);
        }

        /// <summary>Same as <see cref="ResetToOriginal"/> but reports whether the store was actually mutated.</summary>
        public bool ResetToOriginalChanged(string scriptKey)
        {
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return false;

            string key = scriptKey.Trim();
            long now = DateTime.UtcNow.Ticks;
            lock (_lock)
            {
                if (!_slots.TryGetValue(key: key, value: out Slot slot) ||
                    string.IsNullOrEmpty(value: slot.OriginalLua)) return false;

                string o = slot.OriginalLua;
                slot.CurrentLua = o;
                slot.History.Clear();
                slot.History.Add(item: new LuaScriptRevision(index: 0, source: o, utcTicks: now));
                slot.NextIndex = 1;
                return true;
            }
        }

        public void ResetToRevision(string scriptKey, int revisionIndex)
        {
            ResetToRevisionChanged(scriptKey: scriptKey, revisionIndex: revisionIndex);
        }

        /// <summary>Same as <see cref="ResetToRevision"/> but reports whether the store was actually mutated.</summary>
        public bool ResetToRevisionChanged(string scriptKey, int revisionIndex)
        {
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return false;

            if (revisionIndex < 0) return false;

            string key = scriptKey.Trim();
            lock (_lock)
            {
                if (!_slots.TryGetValue(key: key, value: out Slot slot) || slot.History.Count == 0) return false;

                // Revision indices are stable sequence numbers, not positions: after retention eviction the
                // requested index may no longer sit at slot.History[revisionIndex], so it must be searched.
                int pos = -1;
                for (int i = 0; i < slot.History.Count; i++)
                    if (slot.History[index: i].Index == revisionIndex)
                    {
                        pos = i;
                        break;
                    }

                if (pos < 0) return false;

                LuaScriptRevision rev = slot.History[index: pos];
                slot.CurrentLua = rev.Source ?? "";
                if (slot.History.Count > pos + 1)
                    slot.History.RemoveRange(index: pos + 1, count: slot.History.Count - pos - 1);

                slot.NextIndex = revisionIndex + 1;
                return true;
            }
        }

        public void ResetAllToOriginal()
        {
            List<string> keys;
            lock (_lock)
            {
                keys = new List<string>(capacity: _slots.Count);
                foreach (KeyValuePair<string, Slot> kv in _slots) keys.Add(item: kv.Key);
            }

            for (int i = 0; i < keys.Count; i++) ResetToOriginal(scriptKey: keys[index: i]);
        }

        public IReadOnlyList<string> GetKnownKeys()
        {
            lock (_lock)
            {
                List<string> list = new(capacity: _slots.Count);
                foreach (KeyValuePair<string, Slot> kv in _slots)
                    if (kv.Value.History.Count > 0)
                        list.Add(item: kv.Key);

                list.Sort(comparer: StringComparer.Ordinal);
                return list;
            }
        }

        public string BuildAgentPromptSection(string scriptKey)
        {
            if (string.IsNullOrWhiteSpace(value: scriptKey)) return "";

            LuaScriptVersionRecord snap = null;
            if (TryGetSnapshot(scriptKey: scriptKey, snapshot: out LuaScriptVersionRecord s)) snap = s;

            return LuaScriptVersionPromptFormatter.Format(scriptKey: scriptKey, snapshot: snap);
        }

        /// <summary>Removes all stored Lua script version records.</summary>
        public void ClearAll()
        {
            lock (_lock)
            {
                _slots.Clear();
            }
        }

        /// <summary>Imports Lua script version records into the in-memory store.</summary>
        public void ImportFromRecords(IEnumerable<LuaScriptVersionRecord> records)
        {
            if (records == null) return;

            lock (_lock)
            {
                _slots.Clear();
                foreach (LuaScriptVersionRecord r in records)
                {
                    if (r == null || string.IsNullOrWhiteSpace(value: r.ScriptKey)) continue;

                    string key = r.ScriptKey.Trim();
                    Slot slot = new()
                    {
                        OriginalLua = r.OriginalLua ?? "",
                        CurrentLua = r.CurrentLua ?? ""
                    };
                    if (r.History != null && r.History.Count > 0)
                        for (int i = 0; i < r.History.Count; i++)
                            slot.History.Add(item: r.History[index: i]);
                    else if (!string.IsNullOrEmpty(value: slot.CurrentLua))
                        slot.History.Add(item: new LuaScriptRevision(index: 0, source: slot.CurrentLua,
                            utcTicks: DateTime.UtcNow.Ticks));

                    if (slot.History.Count > 0)
                    {
                        int maxIndex = 0;
                        for (int i = 0; i < slot.History.Count; i++)
                            if (slot.History[index: i].Index > maxIndex)
                                maxIndex = slot.History[index: i].Index;

                        slot.NextIndex = maxIndex + 1;
                        VersionRetentionPolicy.Enforce(history: slot.History,
                            maxIntermediateRevisions: _maxIntermediateRevisions, maxTotalBytes: _maxTotalBytes);
                        _slots[key: key] = slot;
                    }
                }
            }
        }

        /// <summary>Exports all Lua script version records from the in-memory store.</summary>
        public List<LuaScriptVersionRecord> ExportAllRecords()
        {
            lock (_lock)
            {
                List<LuaScriptVersionRecord> list = new(capacity: _slots.Count);
                foreach (KeyValuePair<string, Slot> kv in _slots)
                {
                    Slot slot = kv.Value;
                    if (slot.History.Count == 0) continue;

                    List<LuaScriptRevision> copy = new(capacity: slot.History.Count);
                    for (int i = 0; i < slot.History.Count; i++) copy.Add(item: slot.History[index: i]);

                    list.Add(item: new LuaScriptVersionRecord(scriptKey: kv.Key, originalLua: slot.OriginalLua,
                        currentLua: slot.CurrentLua, history: copy));
                }

                return list;
            }
        }
    }
}
