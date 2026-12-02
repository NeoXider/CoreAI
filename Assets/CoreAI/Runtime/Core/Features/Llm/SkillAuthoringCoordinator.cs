using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Resolves a tool name to an already-registered <see cref="ILlmTool"/> instance. An authored skill
    /// references existing tools by name; the coordinator uses this to turn a persisted allowlist back
    /// into a runnable <see cref="SkillSet"/>. Returning null for an unknown name lets the coordinator
    /// reject a skill that lists a tool the role does not actually have.
    /// </summary>
    public delegate ILlmTool SkillToolResolver(string toolName);

    /// <summary>
    /// In-memory brain behind the <c>manage_skills</c> tool. It owns the role's live
    /// <see cref="MutableSkillCatalog"/>, persists authored skills through <see cref="ISkillStore"/>,
    /// records a revision per edit in <see cref="ILuaScriptVersionStore"/> (keyed by skill id, exactly
    /// like Lua mods), and resolves a skill's tool-name allowlist against the tools already registered
    /// for the role. A skill the model creates or updates is added to the same catalog the role's
    /// <c>read_skill</c> reads from, so the model can reuse what it just authored within the same session.
    /// <para>
    /// Tool resolution is strict by default: a skill referencing a tool the role does not have is rejected
    /// (the model cannot invent C# tools). The coordinator is portable (no Unity / Lua dependency);
    /// the host supplies the persistence and version stores.
    /// </para>
    /// </summary>
    public sealed class SkillAuthoringCoordinator
    {
        private const string VersionKeyPrefix = "skill:";

        private static readonly ConditionalWeakTable<MutableSkillCatalog, SkillOperationGate> CatalogLocks = new();
        private static readonly ConditionalWeakTable<ILuaScriptVersionStore, SkillOperationGate> RevisionLocks = new();

        private static readonly ConditionalWeakTable<MutableSkillCatalog, Dictionary<string, SkillRecord>>
            SessionRecords = new();

        private static readonly ConditionalWeakTable<ISkillStore, SkillOperationGate> StoreCreateLocks = new();

        // WHY per instance, not per name: ownership must follow the CURRENT registration. A host skill installed later
        // under a name the agent once authored replaces the instance, and with it the agent's right to edit it.
        private static readonly ConditionalWeakTable<SkillSet, MutableSkillCatalog> AuthoredSkills = new();
        private readonly SkillOperationGate _createLock;
        private readonly SkillAuthoringLimits _fixedLimits;
        private readonly Func<SkillAuthoringLimits> _limitsProvider;
        private readonly Dictionary<string, SkillRecord> _sessionRecords;
        private readonly SkillOperationGate _lock;
        private readonly SkillOperationGate _revisionLock;
        private readonly MutableSkillCatalog _catalog;
        private readonly ISkillStore _store;
        private readonly IAsyncSkillStore _asyncStore;
        private readonly IAsyncLuaScriptVersionStore _asyncVersionStore;
        private readonly ILlmAsyncMarshaler _callbackContext;
        private readonly ILuaScriptVersionStore _versionStore;
        private readonly SkillToolResolver _toolResolver;
        private readonly bool _requireKnownTools;

        /// <param name="catalog">Live catalog the role's read_skill / call_skill_tool read from.</param>
        /// <param name="store">Persistent skill store; write failures prevent publication. Null provides session-only skills.</param>
        /// <param name="versionStore">
        /// Version store for skill revisions, keyed by <c>skill:&lt;id&gt;</c>. Optional; when null no
        /// history is recorded but create/update still work.
        /// </param>
        /// <param name="toolResolver">
        /// Resolves an allowlisted tool name to a registered tool instance. Required so authored skills
        /// can only reference existing tools.
        /// </param>
        /// <param name="requireKnownTools">
        /// When true (default), create/update fail if any listed tool name is unknown to the role.
        /// </param>
        /// <param name="callbackContext">Host context for asynchronous preparation and publication.</param>
        /// <param name="limits">Resource bounds; coordinators sharing one store instance share the skill-count gate.</param>
        public SkillAuthoringCoordinator(
            MutableSkillCatalog catalog,
            ISkillStore store,
            ILuaScriptVersionStore versionStore,
            SkillToolResolver toolResolver,
            bool requireKnownTools = true, ILlmAsyncMarshaler callbackContext = null,
            SkillAuthoringLimits limits = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(paramName: nameof(catalog));
            _lock = CatalogLocks.GetValue(key: _catalog, _ => new SkillOperationGate());
            _store = store ?? new NullSkillStore();
            _createLock = StoreCreateLocks.GetValue(key: _store, _ => new SkillOperationGate());
            _fixedLimits = limits ?? SkillAuthoringLimits.Default;
            if (_store is NullSkillStore)
                _sessionRecords = SessionRecords.GetValue(key: _catalog,
                    _ => new Dictionary<string, SkillRecord>(comparer: StringComparer.OrdinalIgnoreCase));
            _versionStore = versionStore;
            _asyncStore = _store as IAsyncSkillStore;
            _asyncVersionStore = versionStore as IAsyncLuaScriptVersionStore;
            _callbackContext = callbackContext ?? PassThroughLlmAsyncMarshaler.Instance;
            ILuaScriptVersionStore revisionIdentity = versionStore is InlineAsyncLuaScriptVersionStoreAdapter adapter
                ? adapter.OrderingIdentity
                : versionStore;
            _revisionLock = revisionIdentity == null
                ? new SkillOperationGate()
                : RevisionLocks.GetValue(key: revisionIdentity, _ => new SkillOperationGate());
            _toolResolver = toolResolver ?? (_ => null);
            _requireKnownTools = requireKnownTools;
        }

        /// <summary>
        /// Same coordinator whose limits are read at every operation, so a runtime setter applies from the next one.
        /// </summary>
        internal SkillAuthoringCoordinator(MutableSkillCatalog catalog, ISkillStore store,
            ILuaScriptVersionStore versionStore, SkillToolResolver toolResolver, bool requireKnownTools,
            ILlmAsyncMarshaler callbackContext, Func<SkillAuthoringLimits> limits)
            : this(catalog: catalog, store: store, versionStore: versionStore, toolResolver: toolResolver,
                requireKnownTools: requireKnownTools, callbackContext: callbackContext,
                limits: (SkillAuthoringLimits)null)
        {
            _limitsProvider = limits;
        }

        private SkillAuthoringLimits Limits => _limitsProvider?.Invoke() ?? _fixedLimits;

        /// <summary>The longest summary a skill may have here.</summary>
        internal int MaxDescriptionCharacters => Limits.MaxDescriptionCharacters;

        /// <summary>
        /// True when <paramref name="skill"/> was built from an agent-authored record (<c>manage_skills</c> or a skill
        /// store), false for every host-registered skill. Agent-written skills never carry host trust: their tools are
        /// re-resolved against the role's current tools on every call.
        /// </summary>
        public static bool IsAgentAuthored(SkillSet skill)
        {
            return skill != null && AuthoredSkills.TryGetValue(key: skill, value: out _);
        }

        private bool OwnsRegistration(SkillSet skill)
        {
            return skill != null && AuthoredSkills.TryGetValue(key: skill, value: out MutableSkillCatalog owner) &&
                   ReferenceEquals(objA: owner, objB: _catalog);
        }

        /// <summary>
        /// The host skill whose name differs from <paramref name="id"/> only by case, separators or compatibility forms
        /// (<c>rbx_api</c> against <c>Rbx API</c>), or null. An authored skill must not pass for a trusted one.
        /// </summary>
        private string FindLookalikeHostSkill(string id)
        {
            string key = LookalikeKey(name: id);
            if (key.Length == 0) return null;
            foreach (SkillSet skill in _catalog)
                if (skill != null && !OwnsRegistration(skill: skill) &&
                    !string.Equals(a: skill.Name, b: id, comparisonType: StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a: LookalikeKey(name: skill.Name), b: key, comparisonType: StringComparison.Ordinal))
                    return skill.Name;
            return null;
        }

        internal static string LookalikeKey(string name)
        {
            if (string.IsNullOrEmpty(value: name)) return "";
            string normalized;
            try
            {
                normalized = name.Normalize(normalizationForm: System.Text.NormalizationForm.FormKC);
            }
            catch (ArgumentException)
            {
                normalized = name;
            }

            System.Text.StringBuilder key = new(capacity: normalized.Length);
            foreach (char character in normalized)
                if (char.IsLetterOrDigit(c: character))
                    key.Append(value: char.ToLowerInvariant(c: character));
            return key.ToString();
        }

        /// <summary>
        /// Loads every persisted skill into the live catalog (and seeds version history) at startup, so
        /// skills authored in a previous session reappear in the agent's <c>read_skill</c> catalog.
        /// Invalid skill records are skipped. Revision-store failures or ambiguous legacy keys are
        /// surfaced before publishing the affected skill; existing history is never guessed or merged.
        /// </summary>
        public int RehydrateFromStore()
        {
            SkillStoreCallbackContext.ThrowIfActive();
            using (_lock.EnterSync())
            {
                List<KeyValuePair<SkillRecord, SkillSet>> prepared = new();
                SkillAuthoringLimits limits = Limits;
                foreach (SkillRecord record in _store.List())
                    if (prepared.Count < limits.MaxSkills &&
                        TryPrepareStoredRecord(record: record, limits: limits, prepared: prepared,
                            skill: out SkillSet skill))
                        prepared.Add(item: new KeyValuePair<SkillRecord, SkillSet>(key: record, value: skill));

                // WHY: Resolve tools and read skill storage before the revision gate; writers acquire
                // the skill-store gate first. One key snapshot serves the whole startup batch.
                using (_revisionLock.EnterSync())
                {
                    Dictionary<string, string> keys = _versionStore == null ? null : ReadVersionKeys();
                    foreach (KeyValuePair<SkillRecord, SkillSet> pair in prepared)
                    {
                        SeedVersion(record: pair.Key, keys: keys);
                        _catalog.AddOrReplace(skill: pair.Value);
                    }
                }

                return prepared.Count;
            }
        }

        /// <summary>
        /// Builds one stored record for publication, or refuses it: invalid or oversized records, records that would
        /// shadow or pass for a host skill, and duplicates are skipped and stay in the store for explicit repair. A
        /// malformed record never stops the others from loading.
        /// </summary>
        private bool TryPrepareStoredRecord(SkillRecord record, SkillAuthoringLimits limits,
            List<KeyValuePair<SkillRecord, SkillSet>> prepared, out SkillSet skill)
        {
            skill = null;
            if (record == null || string.IsNullOrWhiteSpace(value: record.Id) || IsReadOnly(id: record.Id) ||
                FindLookalikeHostSkill(id: record.Id) != null)
                return false;
            foreach (KeyValuePair<SkillRecord, SkillSet> pair in prepared)
                if (string.Equals(a: pair.Value.Name, b: record.Id, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return false;
            try
            {
                return TryBuildSkill(record: record, skill: out skill, error: out _, allowUnknownTools: true,
                    limits: limits);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                skill = null;
                return false;
            }
        }

        /// <summary>
        /// Returns a snapshot of the current authored skills in the catalog (id, description, version,
        /// tool names). Host-registered skills are included too, with version 0. Takes one coherent
        /// batch snapshot of the store per call; only live catalog entries are merged.
        /// </summary>
        public IReadOnlyList<SkillRecord> ListSkills()
        {
            SkillStoreCallbackContext.ThrowIfActive();
            using (_lock.EnterSync())
            {
                Dictionary<string, SkillRecord> snapshot = new(comparer: StringComparer.OrdinalIgnoreCase);
                foreach (SkillRecord stored in _store.List())
                {
                    if (stored == null || string.IsNullOrWhiteSpace(value: stored.Id)) continue;

                    if (!snapshot.ContainsKey(key: stored.Id)) snapshot[key: stored.Id] = stored;
                }

                List<SkillRecord> result = new();
                foreach (SkillSet skill in _catalog)
                {
                    if (skill == null || string.IsNullOrWhiteSpace(value: skill.Name)) continue;
                    SkillRecord record = ReadRecordSnapshot(id: skill.Name, batch: snapshot);
                    if (record != null) result.Add(item: record);
                }

                return result.AsReadOnly();
            }
        }

        /// <summary>Returns one coherent persisted/session snapshot, or the host-registered definition.</summary>
        public SkillRecord GetSkill(string id)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            if (string.IsNullOrWhiteSpace(value: id)) return null;
            using (_lock.EnterSync())
            {
                return ReadRecordSnapshot(id: id.Trim());
            }
        }

        private SkillRecord ReadRecordSnapshot(string id)
        {
            return ReadRecordSnapshot(id: id, batch: null);
        }

        private SkillRecord ReadRecordSnapshot(string id, Dictionary<string, SkillRecord> batch)
        {
            id = _catalog.Get(name: id)?.Name ?? id;
            if (IsReadOnly(id: id)) return ReadInMemoryRecordSnapshot(id: id);
            SkillRecord valid = null;
            if (batch != null)
            {
                if (batch.TryGetValue(key: id, value: out SkillRecord batched)) valid = ValidStoredCopy(stored: batched);
            }
            else if (_store.TryLoad(id: id, record: out SkillRecord stored))
            {
                valid = ValidStoredCopy(stored: stored);
            }

            return valid ?? ReadInMemoryRecordSnapshot(id: id);
        }

        /// <summary>
        /// A stored record as the model may see it: one the limits would refuse (hand-edited, imported, written under
        /// looser limits) is never returned, so <c>get</c> cannot hand back what a reload would not publish.
        /// </summary>
        private SkillRecord ValidStoredCopy(SkillRecord stored)
        {
            return stored != null && Limits.Validate(record: stored, error: out _, allowLegacyCase: true)
                ? CopyRecord(record: stored)
                : null;
        }

        private SkillRecord ReadInMemoryRecordSnapshot(string id)
        {
            if (_sessionRecords != null && _sessionRecords.TryGetValue(key: id, value: out SkillRecord session))
                return CopyRecord(record: session);
            SkillSet skill = _catalog.Get(name: id);
            return skill == null
                ? null
                : new SkillRecord(id: skill.Name, description: skill.Description, instructions: skill.Instructions,
                    toolNames: skill.ToolNames, sections: skill.Sections);
        }

        private static SkillRecord CopyRecord(SkillRecord record)
        {
            return new SkillRecord(id: record.Id, description: record.Description,
                instructions: record.Instructions, toolNames: record.ToolNames, version: record.Version,
                sections: record.Sections);
        }

        /// <summary>
        /// Creates a new authored skill: validates the tool allowlist, adds it to the live catalog,
        /// persists it (revision 0), and records the original revision. Fails when the id is blank, the
        /// id already exists, or a referenced tool is unknown.
        /// </summary>
        public SkillAuthoringResult Create(string id, string description, string instructions,
            IEnumerable<string> toolNames)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: "create: 'name' is required.");

            string skillId = id.Trim();
            using (_lock.EnterSync())
            using (_createLock.EnterSync())
            using (SkillStoreRevisions.Writing(store: _store))
            {
                if (IsReadOnly(id: skillId)) return ReadOnlyFailure(action: "create", id: skillId);
                int maxSkills = Limits.MaxSkills;
                if (CountStoredSkills(stored: _store.List()) >= maxSkills)
                    return SkillAuthoringResult.Failure(
                        message:
                        $"create: this world already has the maximum {maxSkills} authored skills. Delete a skill first.");
                SkillSet preparedSkill = null;
                bool? revisionRecorded = null;
                string revisionWarning = "";
                SkillAuthoringResult result = _store.MutateAndPublish(
                    id: skillId,
                    current => PrepareCreate(skillId: skillId, description: description, instructions: instructions,
                        toolNames: toolNames, current: current, preparedSkill: out preparedSkill),
                    committed =>
                    {
                        if (committed.Success && preparedSkill != null)
                        {
                            PublishAuthored(skill: preparedSkill);
                            if (_sessionRecords != null)
                                _sessionRecords[key: preparedSkill.Name] = CopyRecord(record: committed.Record);
                            RecordVersionAfterCommit(record: committed.Record, recorded: out revisionRecorded,
                                warning: out revisionWarning);
                        }
                    });

                return result.Success
                    ? result.WithRevisionOutcome(recorded: revisionRecorded, warning: revisionWarning)
                    : result;
            }
        }

        /// <summary>
        /// Updates an existing authored skill. Null arguments leave the corresponding field unchanged;
        /// a non-null <paramref name="toolNames"/> replaces the allowlist. Auto-increments the version
        /// and records a new revision. Instructions replaces only the main document, preserving reference
        /// documents. Fails when the skill is unknown or a referenced tool is unknown.
        /// </summary>
        public SkillAuthoringResult Update(string id, string description, string instructions,
            IEnumerable<string> toolNames)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: "update: 'name' is required.");

            string skillId = id.Trim();
            using (_lock.EnterSync())
            using (SkillStoreRevisions.Writing(store: _store))
            {
                skillId = _catalog.Get(name: skillId)?.Name ?? skillId;
                SkillSet preparedSkill = null;
                bool? revisionRecorded = null;
                string revisionWarning = "";
                SkillAuthoringResult result = _store.MutateAndPublish(
                    id: skillId,
                    current => PrepareUpdate(skillId: skillId, description: description, instructions: instructions,
                        toolNames: toolNames, current: current, preparedSkill: out preparedSkill),
                    committed =>
                    {
                        if (committed.Success && preparedSkill != null)
                        {
                            PublishAuthored(skill: preparedSkill);
                            if (_sessionRecords != null)
                                _sessionRecords[key: preparedSkill.Name] = CopyRecord(record: committed.Record);
                            RecordVersionAfterCommit(record: committed.Record, recorded: out revisionRecorded,
                                warning: out revisionWarning);
                        }
                    });

                return result.Success
                    ? result.WithRevisionOutcome(recorded: revisionRecorded, warning: revisionWarning)
                    : result;
            }
        }

        /// <summary>Removes a skill from the live catalog and persistent store.</summary>
        public SkillAuthoringResult Delete(string id)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: "delete: 'name' is required.");

            string skillId = id.Trim();
            using (_lock.EnterSync())
            using (SkillStoreRevisions.Writing(store: _store))
            {
                skillId = _catalog.Get(name: skillId)?.Name ?? skillId;
                return _store.MutateAndPublish(
                    id: skillId,
                    current => PrepareDelete(skillId: skillId, current: current), committed =>
                    {
                        if (committed.Success)
                        {
                            UnpublishAuthored(id: skillId);
                            _sessionRecords?.Remove(key: skillId);
                        }
                    });
            }
        }

        /// <summary>Lists the recorded revisions for a skill (oldest first; revision 0 is the original).</summary>
        public IReadOnlyList<LuaScriptRevision> ListRevisions(string id)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            if (_versionStore == null || string.IsNullOrWhiteSpace(value: id)) return Array.Empty<LuaScriptRevision>();

            using (_lock.EnterSync())
            {
                using (_revisionLock.EnterSync())
                {
                    string key = ResolveVersionKey(id: id.Trim(), keys: ReadVersionKeys());
                    return _versionStore.TryGetSnapshot(scriptKey: key, snapshot: out LuaScriptVersionRecord snap) &&
                           snap != null
                        ? snap.History
                        : Array.Empty<LuaScriptRevision>();
                }
            }
        }

        private void EnsureAsyncStores(CancellationToken token)
        {
            SkillStoreCallbackContext.ThrowIfActive();
            token.ThrowIfCancellationRequested();
            if (_asyncStore == null || (_versionStore != null && _asyncVersionStore == null))
                throw new InvalidOperationException(
                    message: "Async skill authoring requires async skill and version stores. " +
                             "For a known fast, nonblocking legacy store, explicitly supply an InlineAsync adapter.");
        }

        /// <summary>Loads one complete skill without synchronous persistence calls.</summary>
        public Task<SkillRecord> GetSkillAsync(string id, CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            return _callbackContext.InvokeAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(value: id)) return null;
                using (await _lock.EnterAsync(token: cancellationToken))
                {
                    string key = _catalog.Get(name: id.Trim())?.Name ?? id.Trim();
                    if (IsReadOnly(id: key)) return ReadInMemoryRecordSnapshot(id: key);
                    SkillRecord stored = await _asyncStore.LoadAsync(id: key, cancellationToken: cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    return ValidStoredCopy(stored: stored) ?? ReadInMemoryRecordSnapshot(id: key);
                }
            }, cancellationToken: cancellationToken);
        }

        /// <summary>Loads one batch; never performs a point read for each catalog entry.</summary>
        public Task<IReadOnlyList<SkillRecord>> ListSkillsAsync(CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            return _callbackContext.InvokeAsync<IReadOnlyList<SkillRecord>>(async () =>
            {
                using (await _lock.EnterAsync(token: cancellationToken))
                {
                    Dictionary<string, SkillRecord> snapshot = new(comparer: StringComparer.OrdinalIgnoreCase);
                    foreach (SkillRecord stored in await _asyncStore.ListAsync(cancellationToken: cancellationToken))
                        if (stored != null && !string.IsNullOrWhiteSpace(value: stored.Id) &&
                            !snapshot.ContainsKey(key: stored.Id))
                            snapshot.Add(key: stored.Id, value: stored);
                    cancellationToken.ThrowIfCancellationRequested();
                    List<SkillRecord> result = new();
                    foreach (SkillSet skill in _catalog)
                    {
                        if (skill == null || string.IsNullOrWhiteSpace(value: skill.Name)) continue;
                        SkillRecord record = ReadRecordSnapshot(id: skill.Name, batch: snapshot);
                        if (record != null) result.Add(item: record);
                    }

                    return result.AsReadOnly();
                }
            }, cancellationToken: cancellationToken);
        }

        /// <summary>Prepares all records and revision seeds before publishing the hydrated catalog.</summary>
        public Task<int> RehydrateFromStoreAsync(CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            return _callbackContext.InvokeAsync(async () =>
            {
                using (await _lock.EnterAsync(token: cancellationToken))
                {
                    List<KeyValuePair<SkillRecord, SkillSet>> prepared = new();
                    SkillAuthoringLimits limits = Limits;
                    foreach (SkillRecord record in await _asyncStore.ListAsync(cancellationToken: cancellationToken))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (prepared.Count < limits.MaxSkills &&
                            TryPrepareStoredRecord(record: record, limits: limits, prepared: prepared,
                                skill: out SkillSet skill))
                            prepared.Add(item: new KeyValuePair<SkillRecord, SkillSet>(key: record, value: skill));
                    }

                    using (await _revisionLock.EnterAsync(token: cancellationToken))
                    {
                        Dictionary<string, string> keys = _asyncVersionStore == null
                            ? null
                            : await ReadVersionKeysAsync(token: cancellationToken);
                        foreach (KeyValuePair<SkillRecord, SkillSet> pair in prepared)
                            if (_asyncVersionStore != null)
                            {
                                string key = ResolveVersionKey(id: pair.Key.Id, keys: keys);
                                await _asyncVersionStore.SeedOriginalAsync(key: key,
                                    source: SerializeRevision(record: pair.Key),
                                    cancellationToken: cancellationToken);
                                keys[key: pair.Key.Id] = key;
                            }

                        cancellationToken.ThrowIfCancellationRequested();
                        foreach (KeyValuePair<SkillRecord, SkillSet> pair in prepared)
                            _catalog.AddOrReplace(skill: pair.Value);
                    }

                    return prepared.Count;
                }
            }, cancellationToken: cancellationToken);
        }

        /// <summary>Reads revision history through the async version boundary.</summary>
        public Task<IReadOnlyList<LuaScriptRevision>> ListRevisionsAsync(string id,
            CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            return _callbackContext.InvokeAsync<IReadOnlyList<LuaScriptRevision>>(async () =>
            {
                if (_asyncVersionStore == null || string.IsNullOrWhiteSpace(value: id))
                    return Array.Empty<LuaScriptRevision>();
                using (await _lock.EnterAsync(token: cancellationToken))
                using (await _revisionLock.EnterAsync(token: cancellationToken))
                {
                    string key = ResolveVersionKey(id: id.Trim(),
                        keys: await ReadVersionKeysAsync(token: cancellationToken));
                    LuaScriptVersionRecord snapshot =
                        await _asyncVersionStore.GetSnapshotAsync(key: key, cancellationToken: cancellationToken);
                    return snapshot?.History ?? (IReadOnlyList<LuaScriptRevision>)Array.Empty<LuaScriptRevision>();
                }
            }, cancellationToken: cancellationToken);
        }

        private async Task<Dictionary<string, string>> ReadVersionKeysAsync(CancellationToken token)
        {
            Dictionary<string, string> keys = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (string key in await _asyncVersionStore.GetKnownKeysAsync(cancellationToken: token))
            {
                if (key == null ||
                    !key.StartsWith(value: VersionKeyPrefix, comparisonType: StringComparison.Ordinal)) continue;
                string id = key.Substring(startIndex: VersionKeyPrefix.Length);
                if (keys.TryGetValue(key: id, value: out string existing) &&
                    !string.Equals(a: existing, b: key, comparisonType: StringComparison.Ordinal)) keys[key: id] = null;
                else if (!keys.ContainsKey(key: id)) keys.Add(key: id, value: key);
            }

            return keys;
        }

        private async Task<(bool? Recorded, string Warning)> RecordVersionAfterCommitAsync(SkillRecord record)
        {
            if (_asyncVersionStore == null) return (null, "");
            try
            {
                using (await _revisionLock.EnterAsync(token: CancellationToken.None))
                {
                    string key = ResolveVersionKey(id: record.Id,
                        keys: await ReadVersionKeysAsync(token: CancellationToken.None));
                    LuaScriptVersionRecord existing =
                        record.Version == 0 ? await _asyncVersionStore.GetSnapshotAsync(key: key) : null;
                    if (record.Version == 0 && (existing == null || existing.History.Count == 0))
                        await _asyncVersionStore.SeedOriginalAsync(key: key, source: SerializeRevision(record: record));
                    else
                        await _asyncVersionStore.RecordSuccessfulExecutionAsync(key: key,
                            source: SerializeRevision(record: record));
                }

                return (true, "");
            }
            catch (Exception ex)
            {
                return (false, "The skill change was committed, but revision history could not be recorded: " +
                               ex.Message + ". Do not repeat the edit; inspect or repair revision history separately.");
            }
        }

        /// <summary>Awaitable create with durable publication and cooperative pre-commit cancellation.</summary>
        public Task<SkillAuthoringResult> CreateAsync(string id, string description, string instructions,
            IEnumerable<string> toolNames, CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            List<string> snapshot = toolNames == null ? null : new List<string>(collection: toolNames);
            return _callbackContext.InvokeAsync(
                () => CreateCoreAsync(id: id, description: description, instructions: instructions, toolNames: snapshot,
                    cancellationToken: cancellationToken), cancellationToken: cancellationToken);
        }

        private async Task<SkillAuthoringResult> CreateCoreAsync(string id, string description, string instructions,
            IEnumerable<string> toolNames, CancellationToken cancellationToken)
        {
            EnsureAsyncStores(token: cancellationToken);
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: "create: 'name' is required.");

            string skillId = id.Trim();
            using (await _lock.EnterAsync(token: cancellationToken))
            using (await _createLock.EnterAsync(token: cancellationToken))
            using (SkillStoreRevisions.Writing(store: _store))
            {
                if (IsReadOnly(id: skillId)) return ReadOnlyFailure(action: "create", id: skillId);
                int maxSkills = Limits.MaxSkills;
                if (CountStoredSkills(stored: await _asyncStore.ListAsync(cancellationToken: cancellationToken)) >=
                    maxSkills)
                    return SkillAuthoringResult.Failure(
                        message:
                        $"create: this world already has the maximum {maxSkills} authored skills. Delete a skill first.");
                SkillSet preparedSkill = null;
                bool? revisionRecorded = null;
                string revisionWarning = "";
                SkillAuthoringResult result = await _asyncStore.MutateAndPublishAsync(
                    id: skillId,
                    current => PrepareCreate(skillId: skillId, description: description, instructions: instructions,
                        toolNames: toolNames, current: current, preparedSkill: out preparedSkill),
                    async (committed, committedToken) =>
                    {
                        if (committed.Success && preparedSkill != null)
                        {
                            PublishAuthored(skill: preparedSkill);
                            if (_sessionRecords != null)
                                _sessionRecords[key: preparedSkill.Name] = CopyRecord(record: committed.Record);
                            (revisionRecorded, revisionWarning) =
                                await RecordVersionAfterCommitAsync(record: committed.Record);
                        }
                    }, callbackContext: _callbackContext, cancellationToken: cancellationToken);

                return result.Success
                    ? result.WithRevisionOutcome(recorded: revisionRecorded, warning: revisionWarning)
                    : result;
            }
        }

        /// <summary>Awaitable update with durable publication and cooperative pre-commit cancellation.</summary>
        public Task<SkillAuthoringResult> UpdateAsync(string id, string description, string instructions,
            IEnumerable<string> toolNames, CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            List<string> snapshot = toolNames == null ? null : new List<string>(collection: toolNames);
            return _callbackContext.InvokeAsync(
                () => UpdateCoreAsync(id: id, description: description, instructions: instructions, toolNames: snapshot,
                    cancellationToken: cancellationToken), cancellationToken: cancellationToken);
        }

        private async Task<SkillAuthoringResult> UpdateCoreAsync(string id, string description, string instructions,
            IEnumerable<string> toolNames, CancellationToken cancellationToken)
        {
            EnsureAsyncStores(token: cancellationToken);
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: "update: 'name' is required.");

            string skillId = id.Trim();
            using (await _lock.EnterAsync(token: cancellationToken))
            using (SkillStoreRevisions.Writing(store: _store))
            {
                skillId = _catalog.Get(name: skillId)?.Name ?? skillId;
                SkillSet preparedSkill = null;
                bool? revisionRecorded = null;
                string revisionWarning = "";
                SkillAuthoringResult result = await _asyncStore.MutateAndPublishAsync(
                    id: skillId,
                    current => PrepareUpdate(skillId: skillId, description: description, instructions: instructions,
                        toolNames: toolNames, current: current, preparedSkill: out preparedSkill),
                    async (committed, committedToken) =>
                    {
                        if (committed.Success && preparedSkill != null)
                        {
                            PublishAuthored(skill: preparedSkill);
                            if (_sessionRecords != null)
                                _sessionRecords[key: preparedSkill.Name] = CopyRecord(record: committed.Record);
                            (revisionRecorded, revisionWarning) =
                                await RecordVersionAfterCommitAsync(record: committed.Record);
                        }
                    }, callbackContext: _callbackContext, cancellationToken: cancellationToken);

                return result.Success
                    ? result.WithRevisionOutcome(recorded: revisionRecorded, warning: revisionWarning)
                    : result;
            }
        }

        /// <summary>
        /// Replaces <paramref name="oldText"/> with <paramref name="newText"/> in one document of an authored skill:
        /// the main document when <paramref name="section"/> is empty, otherwise the named one. The match is exact
        /// and must be unique unless <paramref name="replaceAll"/>; the rest of the skill is untouched. Records a
        /// new revision like <see cref="UpdateAsync"/>.
        /// </summary>
        public Task<SkillAuthoringResult> EditDocumentAsync(string id, string section, string oldText, string newText,
            bool replaceAll, CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            SkillDocumentChange change = new(action: "edit", section: section, oldText: oldText, newText: newText,
                replaceAll: replaceAll, content: null);
            return _callbackContext.InvokeAsync(
                () => ChangeDocumentCoreAsync(id: id, change: change, cancellationToken: cancellationToken),
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Writes one whole document of an authored skill: replaces the main document when
        /// <paramref name="section"/> is empty, replaces the named document, or adds it when the skill has none of
        /// that name. Empty content removes a document other than the main one. Records a new revision.
        /// </summary>
        public Task<SkillAuthoringResult> WriteDocumentAsync(string id, string section, string content,
            CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);
            // WHY null is refused and not read as empty: empty removes a document, and a caller that passed nothing
            // did not ask for that.
            if (content == null)
                return Task.FromResult(result: SkillAuthoringResult.Failure(
                    message: "write: the document's whole text is required (empty removes a further document)."));
            SkillDocumentChange change = new(action: "write", section: section, oldText: null, newText: null,
                replaceAll: false, content: content);
            return _callbackContext.InvokeAsync(
                () => ChangeDocumentCoreAsync(id: id, change: change, cancellationToken: cancellationToken),
                cancellationToken: cancellationToken);
        }

        private async Task<SkillAuthoringResult> ChangeDocumentCoreAsync(string id, SkillDocumentChange change,
            CancellationToken cancellationToken)
        {
            EnsureAsyncStores(token: cancellationToken);
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: change.Action + ": 'name' is required.");

            string skillId = id.Trim();
            using (await _lock.EnterAsync(token: cancellationToken))
            using (SkillStoreRevisions.Writing(store: _store))
            {
                skillId = _catalog.Get(name: skillId)?.Name ?? skillId;
                SkillSet preparedSkill = null;
                bool? revisionRecorded = null;
                string revisionWarning = "";
                SkillAuthoringResult result = await _asyncStore.MutateAndPublishAsync(
                    id: skillId,
                    current => PrepareDocumentChange(skillId: skillId, change: change, current: current,
                        preparedSkill: out preparedSkill),
                    async (committed, committedToken) =>
                    {
                        if (committed.Success && preparedSkill != null)
                        {
                            PublishAuthored(skill: preparedSkill);
                            if (_sessionRecords != null)
                                _sessionRecords[key: preparedSkill.Name] = CopyRecord(record: committed.Record);
                            (revisionRecorded, revisionWarning) =
                                await RecordVersionAfterCommitAsync(record: committed.Record);
                        }
                    }, callbackContext: _callbackContext, cancellationToken: cancellationToken);

                return result.Success
                    ? result.WithRevisionOutcome(recorded: revisionRecorded, warning: revisionWarning)
                    : result;
            }
        }

        /// <summary>Awaitable delete with durable publication and cooperative pre-commit cancellation.</summary>
        public Task<SkillAuthoringResult> DeleteAsync(string id, CancellationToken cancellationToken = default)
        {
            EnsureAsyncStores(token: cancellationToken);

            return _callbackContext.InvokeAsync(() => DeleteCoreAsync(id: id, cancellationToken: cancellationToken),
                cancellationToken: cancellationToken);
        }

        private async Task<SkillAuthoringResult> DeleteCoreAsync(string id, CancellationToken cancellationToken)
        {
            EnsureAsyncStores(token: cancellationToken);
            if (string.IsNullOrWhiteSpace(value: id))
                return SkillAuthoringResult.Failure(message: "delete: 'name' is required.");

            string skillId = id.Trim();
            using (await _lock.EnterAsync(token: cancellationToken))
            using (SkillStoreRevisions.Writing(store: _store))
            {
                skillId = _catalog.Get(name: skillId)?.Name ?? skillId;
                return await _asyncStore.MutateAndPublishAsync(
                    id: skillId,
                    current => PrepareDelete(skillId: skillId, current: current), (committed, committedToken) =>
                    {
                        if (committed.Success)
                        {
                            UnpublishAuthored(id: skillId);
                            _sessionRecords?.Remove(key: skillId);
                        }

                        return Task.CompletedTask;
                    }, callbackContext: _callbackContext, cancellationToken: cancellationToken);
            }
        }

        private SkillStoreMutation<SkillAuthoringResult> PrepareCreate(string skillId, string description,
            string instructions, IEnumerable<string> toolNames, SkillRecord current, out SkillSet preparedSkill)
        {
            preparedSkill = null;
            if (IsReadOnly(id: skillId)) return ReadOnlyMutation(action: "create", id: skillId);
            if (_catalog.Get(name: skillId) != null || current != null)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message: $"create: a skill named '{skillId}' already exists. Use update to revise it."));
            string lookalike = FindLookalikeHostSkill(id: skillId);
            if (lookalike != null) return LookalikeMutation(action: "create", id: skillId, host: lookalike);

            SkillRecord record = new(id: skillId, description: description ?? "", instructions: instructions ?? "",
                toolNames: toolNames ?? Array.Empty<string>());
            if (!TryBuildSkill(record: record, skill: out SkillSet skill, error: out string error,
                    allowUnknownTools: false, allowLegacyCase: false))
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(message: $"create: {error}"));

            ValidateCatalogCandidate(skill: skill);
            preparedSkill = skill;
            SkillAuthoringResult created =
                SkillAuthoringResult.Ok(record: record, message: $"Skill '{skillId}' created (version 0).");
            return SkillStoreMutation<SkillAuthoringResult>.SaveRecord(record: record, result: created);
        }

        private SkillStoreMutation<SkillAuthoringResult> PrepareUpdate(string skillId, string description,
            string instructions, IEnumerable<string> toolNames, SkillRecord current, out SkillSet preparedSkill)
        {
            preparedSkill = null;
            if (IsReadOnly(id: skillId)) return ReadOnlyMutation(action: "update", id: skillId);
            if (current == null && _sessionRecords != null &&
                _sessionRecords.TryGetValue(key: skillId, value: out SkillRecord session))
                current = CopyRecord(record: session);
            if (current == null)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message: $"update: skill '{skillId}' not found. Use create to author it first."));
            string lookalike = FindLookalikeHostSkill(id: current.Id);
            if (lookalike != null) return LookalikeMutation(action: "update", id: current.Id, host: lookalike);
            int maxSkills = Limits.MaxSkills;
            if (_catalog.Get(name: current.Id) == null && CountPublishedAuthored() >= maxSkills)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message:
                        $"update: this world already shows the maximum {maxSkills} authored skills. Delete a skill first."));

            if (instructions != null && instructions.Trim().Length == 0)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message: $"update: the main text of skill '{current.Id}' cannot be empty. Omit instructions " +
                                 "to keep it, or delete the skill."));

            SkillRecord revised = new(
                id: current.Id,
                description: description ?? current.Description,
                instructions: instructions ?? current.Instructions,
                toolNames: toolNames != null ? new List<string>(collection: toolNames) : current.ToolNames,
                version: current.Version + 1, sections: current.Sections);
            if (instructions != null && revised.Sections.Count > 0)
                revised.Sections[index: 0] =
                    new SkillSection(name: revised.Sections[index: 0].Name, content: instructions);

            if (!TryBuildSkill(record: revised, skill: out SkillSet skill, error: out string error,
                    allowUnknownTools: false))
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(message: $"update: {error}"));

            revised.Instructions = skill.Instructions;
            // WHY checked again: what is stored now holds the documents joined, and a record over a limit is one
            // a restart refuses to load.
            if (!Limits.Validate(record: revised, error: out string storedError, allowLegacyCase: true))
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(message: $"update: {storedError} Nothing changed."));

            ValidateCatalogCandidate(skill: skill);
            preparedSkill = skill;
            SkillAuthoringResult updated = SkillAuthoringResult.Ok(record: revised,
                message: $"Skill '{skillId}' updated (now version {revised.Version}).");
            return SkillStoreMutation<SkillAuthoringResult>.SaveRecord(record: revised, result: updated);
        }

        /// <summary>The name of an authored skill's main document once the skill has further documents.</summary>
        internal const string MainDocumentName = "main";

        /// <summary>One edit or whole write of one document of an authored skill.</summary>
        private sealed class SkillDocumentChange
        {
            public SkillDocumentChange(string action, string section, string oldText, string newText, bool replaceAll,
                string content)
            {
                Action = action;
                Section = section;
                OldText = oldText;
                NewText = newText;
                ReplaceAll = replaceAll;
                Content = content;
            }

            public string Action { get; }
            public string Section { get; }
            public string OldText { get; }
            public string NewText { get; }
            public bool ReplaceAll { get; }

            /// <summary>The whole new document for a write; null for an edit.</summary>
            public string Content { get; }
        }

        private SkillStoreMutation<SkillAuthoringResult> PrepareDocumentChange(string skillId,
            SkillDocumentChange change, SkillRecord current, out SkillSet preparedSkill)
        {
            preparedSkill = null;
            string action = change.Action;
            if (IsReadOnly(id: skillId)) return ReadOnlyMutation(action: action, id: skillId);
            if (current == null && _sessionRecords != null &&
                _sessionRecords.TryGetValue(key: skillId, value: out SkillRecord session))
                current = CopyRecord(record: session);
            if (current == null)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message: $"{action}: skill '{skillId}' not found. Use create to author it first."));
            string lookalike = FindLookalikeHostSkill(id: current.Id);
            if (lookalike != null) return LookalikeMutation(action: action, id: current.Id, host: lookalike);
            int maxSkills = Limits.MaxSkills;
            if (_catalog.Get(name: current.Id) == null && CountPublishedAuthored() >= maxSkills)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message:
                        $"{action}: this world already shows the maximum {maxSkills} authored skills. Delete a skill first."));

            bool hadDocuments = current.Sections != null && current.Sections.Count > 0;
            List<SkillSection> documents = hadDocuments
                ? new List<SkillSection>(collection: current.Sections)
                : new List<SkillSection> { new(name: MainDocumentName, content: current.Instructions ?? "") };
            int index = 0;
            string wanted = (change.Section ?? "").Trim();
            if (wanted.Length > 0)
            {
                try
                {
                    wanted = SkillSet.NormalizeSectionPath(path: wanted);
                }
                catch (ArgumentException ex)
                {
                    return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                        result: SkillAuthoringResult.Failure(message: $"{action}: {ex.Message}"));
                }

                // WHY both sides are normalized: an imported record can keep a name spelled with backslashes or
                // outer spaces, which the live skill reads under its normalized form.
                index = documents.FindIndex(match: document =>
                    string.Equals(a: NormalizedDocumentName(name: document.Name), b: wanted,
                        comparisonType: StringComparison.OrdinalIgnoreCase));
                // WHY the main document's name is reserved: a skill kept as one text has no document called
                // "main" to read, and a further document of that name would be read as the main one.
                bool namesMain = string.Equals(a: wanted, b: MainDocumentName,
                    comparisonType: StringComparison.OrdinalIgnoreCase);
                // WHY an existing document of that name stays editable: a record made before the name was
                // reserved may hold one, and it must not become read-only.
                if (namesMain && (!hadDocuments || index < 0))
                    return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                        result: SkillAuthoringResult.Failure(
                            message: $"{action}: '{MainDocumentName}' is the name of a skill's main document; " +
                                     (hadDocuments
                                         ? $"the main document of skill '{current.Id}' is '{documents[index: 0].Name}'."
                                         : $"skill '{current.Id}' is one document, addressed without a document name.")));
            }

            string summary;
            if (change.Content != null)
            {
                if (index < 0)
                {
                    if (change.Content.Trim().Length == 0)
                        return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                            result: SkillAuthoringResult.Failure(
                                message: $"write: skill '{current.Id}' has no document '{wanted}' to remove."));
                    documents.Add(item: new SkillSection(name: wanted, content: change.Content));
                    summary = $"document '{wanted}' added";
                }
                else if (change.Content.Trim().Length == 0)
                {
                    if (index == 0)
                        return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                            result: SkillAuthoringResult.Failure(
                                message: $"write: the main document of skill '{current.Id}' cannot be empty. " +
                                         "Delete the skill to remove it."));
                    summary = $"document '{documents[index: index].Name}' removed";
                    documents.RemoveAt(index: index);
                }
                else
                {
                    documents[index: index] = new SkillSection(name: documents[index: index].Name,
                        content: change.Content);
                    summary = $"document '{documents[index: index].Name}' written";
                }
            }
            else
            {
                if (index < 0)
                    return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                        result: SkillAuthoringResult.Failure(
                            message: $"edit: skill '{current.Id}' has no document '{wanted}'. Its documents: " +
                                     DescribeDocuments(documents: documents) + "."));
                string failure = TryEditDocument(skillId: current.Id, document: documents[index: index],
                    change: change, edited: out SkillSection edited, summary: out summary);
                if (failure != null)
                    return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                        result: SkillAuthoringResult.Failure(message: failure));
                // WHY an edit that leaves nothing follows the rule of a write of nothing: the live skill drops an
                // empty document, so keeping it in the record would report a document no read can find.
                if (edited.Content.Trim().Length > 0)
                {
                    documents[index: index] = edited;
                }
                else if (index == 0)
                {
                    return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                        result: SkillAuthoringResult.Failure(
                            message: $"edit: that would leave the main document of skill '{current.Id}' empty; " +
                                     "nothing changed. Delete the skill to remove it."));
                }
                else
                {
                    summary = $"document '{documents[index: index].Name}' removed (the edit left it empty)";
                    documents.RemoveAt(index: index);
                }
            }

            // WHY: a skill that was one plain text stays one plain text until it really has a second document.
            bool single = !hadDocuments && documents.Count == 1;
            SkillRecord revised = new(
                id: current.Id,
                description: current.Description,
                instructions: documents[index: 0].Content,
                toolNames: current.ToolNames,
                version: current.Version + 1, sections: single ? null : documents);

            if (!TryBuildSkill(record: revised, skill: out SkillSet skill, error: out string error,
                    allowUnknownTools: false))
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(message: $"{action}: {error}"));

            revised.Instructions = skill.Instructions;
            // WHY checked again: the record now holds the documents joined under their headings, which is longer
            // than their sum, and a record over a limit is one a restart refuses to load.
            if (!Limits.Validate(record: revised, error: out string limitError, allowLegacyCase: true))
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(
                        message: $"{action}: {limitError} The documents and their headings together must fit; " +
                                 "nothing changed."));

            ValidateCatalogCandidate(skill: skill);
            preparedSkill = skill;
            SkillAuthoringResult changed = SkillAuthoringResult.Ok(record: revised,
                message: $"Skill '{current.Id}': {summary} (now version {revised.Version}).");
            return SkillStoreMutation<SkillAuthoringResult>.SaveRecord(record: revised, result: changed);
        }

        private static string NormalizedDocumentName(string name)
        {
            try
            {
                return SkillSet.NormalizeSectionPath(path: name);
            }
            catch (ArgumentException)
            {
                return (name ?? "").Trim();
            }
        }

        private static string DescribeDocuments(List<SkillSection> documents)
        {
            List<string> names = new(capacity: documents.Count);
            foreach (SkillSection document in documents) names.Add(item: document.Name);
            return string.Join(separator: ", ", values: names);
        }

        /// <summary>Null when the edit applied; otherwise what the model reads, with the lines to look at.</summary>
        private static string TryEditDocument(string skillId, SkillSection document, SkillDocumentChange change,
            out SkillSection edited, out string summary)
        {
            edited = document;
            summary = "";
            if (string.IsNullOrEmpty(value: change.OldText))
                return "edit: old_text is empty. Copy the exact text to change from the skill, spaces and line breaks " +
                       "included, into old_text, and its replacement into new_text.";
            if (change.NewText == null)
                return "edit: new_text is required (pass an empty string to delete old_text).";

            LuaModSourceEdit edit = LuaModSourceEditor.Replace(source: document.Content, oldText: change.OldText,
                newText: change.NewText, replaceAll: change.ReplaceAll);
            string where = $"document '{document.Name}' of skill '{skillId}'";
            switch (edit.Status)
            {
                case LuaModSourceEditStatus.NotFound:
                    return $"edit: old_text was not found in {where} ({edit.TotalLines} lines); nothing changed. It " +
                           "must match the current text exactly, spaces and line breaks included." +
                           (edit.Lines.Count > 0
                               ? $" Its first line appears at line(s) {string.Join(separator: ", ", values: edit.Lines)}: " +
                                 "read the document and copy old_text from there."
                               : " Read the document and copy old_text from it.");
                case LuaModSourceEditStatus.Ambiguous:
                    return $"edit: old_text occurs {edit.Occurrences} times in {where} (at line(s) " +
                           $"{string.Join(separator: ", ", values: edit.Lines)}); nothing changed. Add surrounding " +
                           "text to old_text so it matches once, or pass replace_all=true to change every occurrence.";
                case LuaModSourceEditStatus.NoChange:
                    return "edit: old_text and new_text are the same, so there is nothing to change.";
            }

            edited = new SkillSection(name: document.Name, content: edit.Source);
            string lines = edit.FirstLine == edit.LastLine
                ? "line " + edit.FirstLine
                : "lines " + edit.FirstLine + "-" + edit.LastLine;
            summary = $"document '{document.Name}' edited" +
                      (edit.Occurrences == 1 ? "" : $", {edit.Occurrences} replacements") +
                      $", now {lines} of {edit.TotalLines}";
            return null;
        }

        private SkillStoreMutation<SkillAuthoringResult> PrepareDelete(string skillId, SkillRecord current)
        {
            if (IsReadOnly(id: skillId)) return ReadOnlyMutation(action: "delete", id: skillId);
            bool inCatalog = _catalog.Get(name: skillId) != null;
            if (!inCatalog && current == null)
                return SkillStoreMutation<SkillAuthoringResult>.NoChange(
                    result: SkillAuthoringResult.Failure(message: $"delete: skill '{skillId}' not found."));

            return SkillStoreMutation<SkillAuthoringResult>.DeleteRecord(
                result: SkillAuthoringResult.Ok(record: null, message: $"Skill '{skillId}' deleted."));
        }

        private bool TryBuildSkill(SkillRecord record, out SkillSet skill, out string error, bool allowUnknownTools,
            bool allowLegacyCase = true, SkillAuthoringLimits limits = null)
        {
            skill = null;
            if (!(limits ?? Limits).Validate(record: record, error: out error, allowLegacyCase: allowLegacyCase))
                return false;

            List<ILlmTool> tools = new();
            List<string> missing = new();
            if (record.ToolNames != null)
                foreach (string toolName in record.ToolNames)
                {
                    if (string.IsNullOrWhiteSpace(value: toolName)) continue;

                    ILlmTool resolved = _toolResolver(toolName: toolName.Trim());
                    if (resolved != null)
                        tools.Add(item: resolved);
                    else
                        missing.Add(item: toolName.Trim());
                }

            if (missing.Count > 0 && _requireKnownTools && !allowUnknownTools)
            {
                error = $"tool(s) not registered for this agent: {string.Join(separator: ", ", values: missing)}. " +
                        "A skill may only reference existing tools.";
                return false;
            }

            try
            {
                if (record.Sections != null && record.Sections.Count > 0)
                {
                    List<KeyValuePair<string, string>> parts = new();
                    foreach (SkillSection section in record.Sections)
                        parts.Add(item: new KeyValuePair<string, string>(key: section.Name, value: section.Content));
                    skill = SkillSet.FromTextParts(name: record.Id, description: record.Description, namedParts: parts,
                        tools: tools.ToArray());
                }
                else
                {
                    skill = new SkillSet(name: record.Id, description: record.Description,
                        instructions: record.Instructions, tools: tools);
                }

                AuthoredSkills.AddOrUpdate(key: skill, value: _catalog);
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private bool IsReadOnly(string id)
        {
            SkillSet current = _catalog.Get(name: id);
            return current != null && !OwnsRegistration(skill: current);
        }

        private int CountPublishedAuthored()
        {
            int count = 0;
            foreach (SkillSet skill in _catalog)
                if (OwnsRegistration(skill: skill))
                    count++;
            return count;
        }

        /// <summary>Publishes a committed authored skill unless a host skill took its name meanwhile.</summary>
        private void PublishAuthored(SkillSet skill)
        {
            SkillSet current = _catalog.Get(name: skill.Name);
            if (current == null || OwnsRegistration(skill: current)) _catalog.AddOrReplace(skill: skill);
        }

        private void UnpublishAuthored(string id)
        {
            if (OwnsRegistration(skill: _catalog.Get(name: id))) _catalog.Remove(name: id);
        }

        private static SkillStoreMutation<SkillAuthoringResult> LookalikeMutation(string action, string id,
            string host)
        {
            return SkillStoreMutation<SkillAuthoringResult>.NoChange(result: SkillAuthoringResult.Failure(
                message:
                $"{action}: the name '{id}' is too close to the host skill '{host}'. Use a clearly different name."));
        }

        private static SkillStoreMutation<SkillAuthoringResult> ReadOnlyMutation(string action, string id)
        {
            return SkillStoreMutation<SkillAuthoringResult>.NoChange(result: ReadOnlyFailure(action: action, id: id));
        }

        private static SkillAuthoringResult ReadOnlyFailure(string action, string id)
        {
            return SkillAuthoringResult.Failure(
                message:
                $"{action}: skill '{id}' is supplied by the host and is read-only. Create a new skill with a different name.");
        }

        private int CountStoredSkills(IReadOnlyList<SkillRecord> stored)
        {
            HashSet<string> names = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (SkillRecord record in stored)
                if (record != null && !string.IsNullOrWhiteSpace(value: record.Id))
                    names.Add(item: record.Id);
            if (_sessionRecords != null)
                foreach (string name in _sessionRecords.Keys)
                    names.Add(item: name);
            return names.Count;
        }

        /// <summary>Checks a prospective catalog without publishing it before the storage commit.</summary>
        private void ValidateCatalogCandidate(SkillSet skill)
        {
            List<SkillSet> proposed = new();
            foreach (SkillSet existing in _catalog)
                if (!string.Equals(a: existing.Name, b: skill.Name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    proposed.Add(item: existing);
            proposed.Add(item: skill);
            SkillSetToolResolver.ValidateCatalog(skills: proposed);
        }

        private void SeedVersion(SkillRecord record, Dictionary<string, string> keys)
        {
            if (_versionStore == null) return;
            string key = ResolveVersionKey(id: record.Id, keys: keys);
            _versionStore.SeedOriginal(scriptKey: key, originalLuaSource: SerializeRevision(record: record));
            keys[key: record.Id] = key;
        }

        private void RecordVersionAfterCommit(SkillRecord record, out bool? recorded, out string warning)
        {
            recorded = null;
            warning = "";
            if (_versionStore == null) return;
            try
            {
                using (_revisionLock.EnterSync())
                {
                    // WHY: Case aliases share the surviving key even after deletion. Resolve and write
                    // under one per-store gate so concurrent coordinators cannot create two aliases.
                    Dictionary<string, string> keys = ReadVersionKeys();
                    string key = ResolveVersionKey(id: record.Id, keys: keys);
                    if (record.Version == 0)
                    {
                        if (_versionStore.TryGetSnapshot(scriptKey: key,
                                snapshot: out LuaScriptVersionRecord existing) &&
                            existing != null && existing.History.Count > 0)
                            _versionStore.RecordSuccessfulExecution(scriptKey: key,
                                executedLuaSource: SerializeRevision(record: record));
                        else SeedVersion(record: record, keys: keys);
                    }
                    else
                    {
                        _versionStore.RecordSuccessfulExecution(scriptKey: key,
                            executedLuaSource: SerializeRevision(record: record));
                    }
                }

                recorded = true;
            }
            catch (Exception ex)
            {
                recorded = false;
                warning = "The skill change was committed, but revision history could not be recorded: " +
                          ex.Message + ". Do not repeat the edit; inspect or repair revision history separately.";
            }
        }

        private Dictionary<string, string> ReadVersionKeys()
        {
            Dictionary<string, string> keys = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (string key in _versionStore.GetKnownKeys())
            {
                if (key == null ||
                    !key.StartsWith(value: VersionKeyPrefix, comparisonType: StringComparison.Ordinal)) continue;
                string id = key.Substring(startIndex: VersionKeyPrefix.Length);
                if (keys.TryGetValue(key: id, value: out string existing) &&
                    !string.Equals(a: existing, b: key, comparisonType: StringComparison.Ordinal))
                    keys[key: id] = null;
                else if (!keys.ContainsKey(key: id)) keys.Add(key: id, value: key);
            }

            return keys;
        }

        private static string ResolveVersionKey(string id, Dictionary<string, string> keys)
        {
            if (!keys.TryGetValue(key: id, value: out string key)) return VersionKey(id: id);
            if (key == null)
                throw new InvalidOperationException(
                    message: $"Ambiguous revision history for skill '{id}': multiple case aliases exist. " +
                             "Repair the conflicting history keys explicitly; no history was merged or overwritten.");
            return key;
        }

        /// <summary>Every stored record with its revision history, for an archive; nothing changes.</summary>
        internal Task<IReadOnlyList<SkillArchiveEntry>> ExportAsync(CancellationToken cancellationToken)
        {
            EnsureAsyncStores(token: cancellationToken);
            return _callbackContext.InvokeAsync<IReadOnlyList<SkillArchiveEntry>>(async () =>
            {
                using (await _lock.EnterAsync(token: cancellationToken))
                {
                    List<SkillArchiveEntry> entries = new();
                    IReadOnlyList<SkillRecord> stored =
                        await _asyncStore.ListAsync(cancellationToken: cancellationToken);
                    using (await _revisionLock.EnterAsync(token: cancellationToken))
                    {
                        Dictionary<string, string> keys = _asyncVersionStore == null
                            ? null
                            : await ReadVersionKeysAsync(token: cancellationToken);
                        foreach (SkillRecord record in stored)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (record == null || string.IsNullOrWhiteSpace(value: record.Id)) continue;
                            entries.Add(item: new SkillArchiveEntry(record: CopyRecord(record: record),
                                revisions: await ReadHistoryAsync(id: record.Id, keys: keys,
                                    token: cancellationToken)));
                        }
                    }

                    entries.Sort((left, right) =>
                        StringComparer.OrdinalIgnoreCase.Compare(x: left.Record.Id, y: right.Record.Id));
                    return entries.AsReadOnly();
                }
            }, cancellationToken: cancellationToken);
        }

        private async Task<IReadOnlyList<LuaScriptRevision>> ReadHistoryAsync(string id,
            Dictionary<string, string> keys, CancellationToken token)
        {
            if (keys == null) return Array.Empty<LuaScriptRevision>();
            string key;
            try
            {
                key = ResolveVersionKey(id: id, keys: keys);
            }
            catch (InvalidOperationException)
            {
                return Array.Empty<LuaScriptRevision>();
            }

            LuaScriptVersionRecord snapshot =
                await _asyncVersionStore.GetSnapshotAsync(key: key, cancellationToken: token);
            return snapshot?.History ?? (IReadOnlyList<LuaScriptRevision>)Array.Empty<LuaScriptRevision>();
        }

        /// <summary>
        /// Writes one archived record outside an agent turn under the same rules as a create: name, size, count and
        /// description limits, host skills read-only, no host lookalikes. Its tool names are kept as names; they
        /// grant nothing until a role that has those tools reads the skill.
        /// </summary>
        internal Task<SkillImportReport> ImportAsync(SkillRecord record, bool replaceExisting,
            CancellationToken cancellationToken)
        {
            EnsureAsyncStores(token: cancellationToken);
            SkillRecord candidate = record == null ? null : CopyRecord(record: record);
            return _callbackContext.InvokeAsync(
                () => ImportCoreAsync(record: candidate, replaceExisting: replaceExisting,
                    cancellationToken: cancellationToken), cancellationToken: cancellationToken);
        }

        private async Task<SkillImportReport> ImportCoreAsync(SkillRecord record, bool replaceExisting,
            CancellationToken cancellationToken)
        {
            string id = record?.Id?.Trim() ?? "";
            if (id.Length == 0)
                return new SkillImportReport(id: id, outcome: SkillImportOutcome.Refused,
                    message: "The record has no name.");
            using (await _lock.EnterAsync(token: cancellationToken))
            using (await _createLock.EnterAsync(token: cancellationToken))
            using (SkillStoreRevisions.Writing(store: _store))
            {
                id = _catalog.Get(name: id)?.Name ?? id;
                if (IsReadOnly(id: id))
                    return new SkillImportReport(id: id, outcome: SkillImportOutcome.Refused,
                        message: "A host skill has this name; host skills are read-only.");
                string lookalike = FindLookalikeHostSkill(id: id);
                if (lookalike != null)
                    return new SkillImportReport(id: id, outcome: SkillImportOutcome.Refused,
                        message: $"The name is too close to the host skill '{lookalike}'.");
                int storedCount =
                    CountStoredSkills(stored: await _asyncStore.ListAsync(cancellationToken: cancellationToken));
                SkillSet preparedSkill = null;
                SkillRecord saved = null;
                return await _asyncStore.MutateAndPublishAsync(
                    id: id,
                    current => PrepareImport(id: id, record: record, current: current,
                        replaceExisting: replaceExisting, storedCount: storedCount, preparedSkill: out preparedSkill,
                        saved: out saved),
                    async (report, committedToken) =>
                    {
                        if (preparedSkill == null || report.Outcome == SkillImportOutcome.Skipped ||
                            report.Outcome == SkillImportOutcome.Refused) return;
                        PublishAuthored(skill: preparedSkill);
                        if (_sessionRecords != null)
                            _sessionRecords[key: preparedSkill.Name] = CopyRecord(record: saved);
                        await RecordVersionAfterCommitAsync(record: saved);
                    }, callbackContext: _callbackContext, cancellationToken: cancellationToken);
            }
        }

        private SkillStoreMutation<SkillImportReport> PrepareImport(string id, SkillRecord record, SkillRecord current,
            bool replaceExisting, int storedCount, out SkillSet preparedSkill, out SkillRecord saved)
        {
            preparedSkill = null;
            saved = null;
            if (current != null && !replaceExisting)
                return SkillStoreMutation<SkillImportReport>.NoChange(result: new SkillImportReport(id: current.Id,
                    outcome: SkillImportOutcome.Skipped, message: "A skill with this name already exists."));
            int maxSkills = Limits.MaxSkills;
            if (current == null && storedCount >= maxSkills)
                return SkillStoreMutation<SkillImportReport>.NoChange(result: new SkillImportReport(id: id,
                    outcome: SkillImportOutcome.Refused,
                    message: $"The world already has the maximum {maxSkills} authored skills."));

            SkillRecord imported = new(id: current?.Id ?? id, description: record.Description,
                instructions: record.Instructions, toolNames: record.ToolNames,
                version: current != null ? current.Version + 1 : Math.Max(val1: 0, val2: record.Version),
                sections: record.Sections);
            if (!TryBuildSkill(record: imported, skill: out SkillSet skill, error: out string error,
                    allowUnknownTools: true))
                return SkillStoreMutation<SkillImportReport>.NoChange(result: new SkillImportReport(id: imported.Id,
                    outcome: SkillImportOutcome.Refused, message: error));

            imported.Instructions = skill.Instructions;
            if (!Limits.Validate(record: imported, error: out string storedError, allowLegacyCase: true))
                return SkillStoreMutation<SkillImportReport>.NoChange(result: new SkillImportReport(id: imported.Id,
                    outcome: SkillImportOutcome.Refused, message: storedError));

            ValidateCatalogCandidate(skill: skill);
            preparedSkill = skill;
            saved = imported;
            return SkillStoreMutation<SkillImportReport>.SaveRecord(record: imported,
                result: new SkillImportReport(id: imported.Id,
                    outcome: current == null ? SkillImportOutcome.Added : SkillImportOutcome.Replaced,
                    message: $"Skill '{imported.Id}' imported (version {imported.Version}).",
                    version: imported.Version));
        }

        /// <summary>
        /// Serializes the revision-relevant content (instructions + allowlist) so two edits that change
        /// nothing do not record a duplicate revision (RecordSuccessfulExecution dedupes identical text).
        /// </summary>
        private static string SerializeRevision(SkillRecord record)
        {
            string tools = record.ToolNames != null ? string.Join(separator: ",", values: record.ToolNames) : "";
            string sections = record.Sections != null && record.Sections.Count > 0
                ? Newtonsoft.Json.JsonConvert.SerializeObject(value: record.Sections)
                : "";
            return $"# {record.Description}\n# tools: {tools}\n{record.Instructions}\n# sections: {sections}";
        }

        private static string VersionKey(string id)
        {
            return VersionKeyPrefix + id;
        }
    }

    /// <summary>
    /// A change counter per store instance, moved by every coordinator write. Live catalogs re-read a store only when
    /// it moved (or the scope changed), so an unchanged world costs no store read per request, and a write is seen by
    /// the next read in the same turn. Changes made outside the coordinators (another process, a hand edit) show
    /// after the next write or world switch.
    /// </summary>
    internal static class SkillStoreRevisions
    {
        private static readonly ConditionalWeakTable<ISkillStore, StrongBox<long>> Counters = new();

        internal static long Of(ISkillStore store)
        {
            return store == null ? 0 : Interlocked.Read(location: ref Counter(store: store).Value);
        }

        internal static void Bump(ISkillStore store)
        {
            if (store != null) Interlocked.Increment(location: ref Counter(store: store).Value);
        }

        private static StrongBox<long> Counter(ISkillStore store)
        {
            return Counters.GetValue(key: store, _ => new StrongBox<long>());
        }

        /// <summary>Moves the counter when disposed: after the write, committed, failed or refused.</summary>
        internal static IDisposable Writing(ISkillStore store)
        {
            return new WriteScope(store: store);
        }

        private sealed class WriteScope : IDisposable
        {
            private ISkillStore _store;

            public WriteScope(ISkillStore store)
            {
                _store = store;
            }

            public void Dispose()
            {
                Bump(store: Interlocked.Exchange(location1: ref _store, value: null));
            }
        }
    }

    /// <summary>Outcome of a <see cref="SkillAuthoringCoordinator"/> mutation.</summary>
    public sealed class SkillAuthoringResult
    {
        public bool Success { get; }
        public string Message { get; }
        public SkillRecord Record { get; }
        public bool Committed => Success;
        public bool? RevisionRecorded { get; }
        public string Warning { get; }

        private SkillAuthoringResult(bool success, string message, SkillRecord record,
            bool? revisionRecorded = null, string warning = "")
        {
            Success = success;
            Message = message;
            Record = record;
            RevisionRecorded = revisionRecorded;
            Warning = warning;
        }

        internal SkillAuthoringResult WithRevisionOutcome(bool? recorded, string warning)
        {
            return new SkillAuthoringResult(success: Success,
                message: string.IsNullOrEmpty(value: warning) ? Message : Message + " " + warning,
                record: Record, revisionRecorded: recorded,
                warning: warning);
        }

        public static SkillAuthoringResult Ok(SkillRecord record, string message)
        {
            return new SkillAuthoringResult(success: true, message: message, record: record);
        }

        public static SkillAuthoringResult Failure(string message)
        {
            return new SkillAuthoringResult(success: false, message: message, record: null);
        }
    }
}
