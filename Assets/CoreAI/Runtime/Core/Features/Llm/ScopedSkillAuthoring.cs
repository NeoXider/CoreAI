using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>A host-selected skill store and its revision store for one world or project.</summary>
    public sealed class SkillAuthoringScope
    {
        public SkillAuthoringScope(ISkillStore store, ILuaScriptVersionStore versions)
        {
            Store = store ?? throw new ArgumentNullException(paramName: nameof(store));
            Versions = versions;
        }

        /// <summary>
        /// The scope's store. A <see cref="NullSkillStore"/> keeps session-only skills: every role and invocation
        /// using that store instance shares them until the process ends.
        /// </summary>
        public ISkillStore Store { get; }

        public ILuaScriptVersionStore Versions { get; }

        private readonly HashSet<string> _disabled = new(comparer: StringComparer.OrdinalIgnoreCase);
        private long _availabilityVersion;

        /// <summary>Returns whether the stored skill is available to this scope's roles in this session.</summary>
        public bool IsSkillEnabled(string id)
        {
            lock (_disabled) return !_disabled.Contains(item: id);
        }

        /// <summary>Changes availability in this session. The next catalog read reflects the change.</summary>
        public void SetSkillEnabled(string id, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(value: id))
                throw new ArgumentException(message: "A skill ID is required.", paramName: nameof(id));
            lock (_disabled)
            {
                if (enabled ? _disabled.Remove(item: id) : _disabled.Add(item: id))
                    _availabilityVersion++;
            }
        }

        internal long AvailabilityVersion
        {
            get { lock (_disabled) return _availabilityVersion; }
        }

        internal List<SkillSet> AvailableSkills(IEnumerable<SkillSet> catalog)
        {
            List<SkillSet> skills = new();
            lock (_disabled)
                foreach (SkillSet skill in catalog)
                    if (!SkillAuthoringCoordinator.IsAgentAuthored(skill: skill) || !_disabled.Contains(item: skill.Name))
                        skills.Add(item: skill);
            return skills;
        }
    }

    /// <summary>
    /// Adds skill authoring to an existing role without replacing its policy. The host selects the current
    /// scope at invocation time; an in-flight write keeps the scope it started in. All roles using one
    /// scope must share its store instance. Host skills and tool replacements remain live.
    /// </summary>
    public static class ScopedSkillAuthoring
    {
        private static readonly ConditionalWeakTable<ISkillStore, SessionSkillStore> SessionStores = new();

        /// <summary>Enables authoring on an existing role. While the scope is null, only host skills can be read.</summary>
        public static IDisposable Enable(AgentMemoryPolicy policy, string roleId,
            Func<SkillAuthoringScope> currentScope, bool requireKnownTools = true, SkillAuthoringLimits limits = null,
            ILlmAsyncMarshaler marshaler = null)
        {
            roleId = Validate(policy: policy, roleId: roleId, currentScope: currentScope);
            ILlmAsyncMarshaler context = marshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            LiveCatalog source = InstallCatalog(policy: policy, roleId: roleId, currentScope: currentScope,
                requireKnownTools: requireKnownTools, limits: limits, context: context);
            Registration registration = new();
            ScopedManageTool manage = new(async token =>
            {
                if (!registration.Active)
                    throw new InvalidOperationException(message: ManageSkillsLlmTool.DisabledMessage);
                SkillAuthoringScope scope = currentScope() ??
                                            throw new InvalidOperationException(
                                                message: "A stable world id is required for skill authoring.");
                SkillAuthoringCoordinator coordinator = source.CreateCoordinator(scope: scope,
                    catalog: new MutableSkillCatalog(initial: policy.GetHostSkillsForRole(roleId: roleId)),
                    revisions: true);
                await coordinator.RehydrateFromStoreAsync(cancellationToken: token);
                return new ManageSkillsLlmTool(coordinator: coordinator);
            });
            policy.AddToolForRole(roleId: roleId, tool: manage);
            policy.AddSkillAuthoringHint(roleId: roleId);
            registration.OnDispose = () =>
            {
                policy.RemoveSkillAuthoringTool(roleId: roleId, manageTool: manage);
                policy.RemoveSkillAuthoringHint(roleId: roleId);
            };
            return registration;
        }

        /// <summary>
        /// Installs only the read side for a role whose authoring is off: skills stored for the current scope stay
        /// readable through <c>read_skill</c> (and callable through <c>call_skill_tool</c> within the role's current
        /// tools), with no <c>manage_skills</c> tool and no prompt line. A role whose stores hold nothing, or whose
        /// scope is null, costs exactly what it cost before.
        /// </summary>
        public static void InstallReader(AgentMemoryPolicy policy, string roleId,
            Func<SkillAuthoringScope> currentScope, SkillAuthoringLimits limits = null,
            ILlmAsyncMarshaler marshaler = null)
        {
            roleId = Validate(policy: policy, roleId: roleId, currentScope: currentScope);
            InstallCatalog(policy: policy, roleId: roleId, currentScope: currentScope, requireKnownTools: true,
                limits: limits, context: marshaler ?? PassThroughLlmAsyncMarshaler.Instance);
        }

        private static string Validate(AgentMemoryPolicy policy, string roleId, Func<SkillAuthoringScope> currentScope)
        {
            if (policy == null) throw new ArgumentNullException(paramName: nameof(policy));
            if (currentScope == null) throw new ArgumentNullException(paramName: nameof(currentScope));
            if (string.IsNullOrWhiteSpace(value: roleId))
                throw new ArgumentException(message: "Role id is required.", paramName: nameof(roleId));
            return roleId.Trim();
        }

        private static LiveCatalog InstallCatalog(AgentMemoryPolicy policy, string roleId,
            Func<SkillAuthoringScope> currentScope, bool requireKnownTools, SkillAuthoringLimits limits,
            ILlmAsyncMarshaler context)
        {
            LiveCatalog source = new(policy: policy, roleId: roleId, scope: currentScope,
                requireKnownTools: requireKnownTools, limits: limits, context: context);
            policy.SetSkillCatalogForRole(roleId: roleId, catalog: source);
            return source;
        }

        /// <summary>The store a scope's coordinators use: its own, or the session store shared behind a null store.</summary>
        internal static ISkillStore EffectiveStore(SkillAuthoringScope scope)
        {
            ISkillStore store = scope?.Store;
            return store is NullSkillStore ? SessionStores.GetValue(key: store, _ => new SessionSkillStore()) : store;
        }

        /// <summary>
        /// The tool an authored skill may reference under <paramref name="name"/>: one of the role's own tools, or a
        /// tool of a host skill in <paramref name="skills"/>, narrowed to that one callable name. Skill meta-tools and
        /// tools reached only through another agent-written skill never qualify. Null when the role has no such tool.
        /// </summary>
        internal static ILlmTool ResolveAuthorableTool(IReadOnlyList<ILlmTool> roleTools, IEnumerable<SkillSet> skills,
            string name)
        {
            if (string.IsNullOrWhiteSpace(value: name)) return null;
            name = name.Trim();
            List<ILlmTool> candidates = new();
            if (roleTools != null) candidates.AddRange(collection: roleTools);
            if (skills != null)
                foreach (SkillSet skill in skills)
                    if (skill?.Tools != null && !SkillAuthoringCoordinator.IsAgentAuthored(skill: skill))
                        candidates.AddRange(collection: skill.Tools);

            foreach (ILlmTool tool in candidates)
            {
                // WHY a router never qualifies: what it does depends on the request it runs in, so a skill that
                // listed it would be granted every tool that router can reach.
                if (tool == null || tool is ISkillSetMetaLlmTool || tool is IRequestToolRouter ||
                    IsSkillMetaToolName(name: tool.Name)) continue;
                foreach (string callable in SkillSetToolResolver.GetCallableToolNames(tool: tool))
                {
                    if (!string.Equals(a: callable, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                        continue;
                    return tool is IAIFunctionsLlmTool functions
                        ? SkillSetToolResolver.RestrictToAllowedFunctions(tool: functions,
                            allowed: new HashSet<string>(comparer: StringComparer.Ordinal) { callable })
                        : tool;
                }
            }

            return null;
        }

        private static bool IsSkillMetaToolName(string name)
        {
            return string.Equals(a: name, b: "manage_skills", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: name, b: "read_skill", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: name, b: "call_skill_tool", comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private sealed class Registration : IDisposable
        {
            private int _active = 1;
            public Action OnDispose;
            public bool Active => Volatile.Read(location: ref _active) != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(location1: ref _active, value: 0) != 0) OnDispose?.Invoke();
            }
        }

        /// <summary>Session-only records for a scope whose store persists nothing.</summary>
        private sealed class SessionSkillStore : ISkillStore, IAsyncSkillStore
        {
            private readonly object _gate = new();
            private readonly Dictionary<string, SkillRecord> _records = new(comparer: StringComparer.OrdinalIgnoreCase);
            private readonly InlineAsyncSkillStoreAdapter _async;

            public SessionSkillStore()
            {
                _async = new InlineAsyncSkillStoreAdapter(store: this);
            }

            public void Save(SkillRecord record)
            {
                if (record == null || string.IsNullOrWhiteSpace(value: record.Id)) return;
                lock (_gate)
                {
                    _records[key: record.Id.Trim()] = Copy(record: record);
                }
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                record = null;
                if (string.IsNullOrWhiteSpace(value: id)) return false;
                lock (_gate)
                {
                    if (!_records.TryGetValue(key: id.Trim(), value: out SkillRecord stored)) return false;
                    record = Copy(record: stored);
                    return true;
                }
            }

            public IReadOnlyList<SkillRecord> List()
            {
                lock (_gate)
                {
                    List<SkillRecord> records = new(capacity: _records.Count);
                    foreach (SkillRecord record in _records.Values) records.Add(item: Copy(record: record));
                    records.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(x: left.Id, y: right.Id));
                    return records.AsReadOnly();
                }
            }

            public void Delete(string id)
            {
                if (string.IsNullOrWhiteSpace(value: id)) return;
                lock (_gate)
                {
                    _records.Remove(key: id.Trim());
                }
            }

            public Task<SkillRecord> LoadAsync(string id, CancellationToken cancellationToken = default)
            {
                return _async.LoadAsync(id: id, cancellationToken: cancellationToken);
            }

            public Task<IReadOnlyList<SkillRecord>> ListAsync(CancellationToken cancellationToken = default)
            {
                return _async.ListAsync(cancellationToken: cancellationToken);
            }

            public Task<TResult> MutateAndPublishAsync<TResult>(string id,
                Func<SkillRecord, SkillStoreMutation<TResult>> prepare,
                Func<TResult, CancellationToken, Task> publish, ILlmAsyncMarshaler callbackContext,
                CancellationToken cancellationToken = default)
            {
                return _async.MutateAndPublishAsync(id: id, prepare: prepare, publish: publish,
                    callbackContext: callbackContext, cancellationToken: cancellationToken);
            }

            private static SkillRecord Copy(SkillRecord record)
            {
                return new SkillRecord(id: record.Id, description: record.Description,
                    instructions: record.Instructions, toolNames: record.ToolNames, version: record.Version,
                    sections: record.Sections);
            }
        }

        /// <summary>
        /// Host skills plus the current scope's stored skills, rebuilt when the scope, its stored records, the host
        /// skills or the role's tools change. The store is read again only after a coordinator wrote to it or the
        /// scope changed. A store that cannot be read right now keeps the last good snapshot.
        /// </summary>
        private sealed class LiveCatalog : ILiveSkillCatalog
        {
            private readonly AgentMemoryPolicy _policy;
            private readonly string _roleId;
            private readonly Func<SkillAuthoringScope> _scope;
            private readonly bool _requireKnownTools;
            private readonly SkillAuthoringLimits _limits;
            private readonly ILlmAsyncMarshaler _context;
            private readonly object _gate = new();
            private ISkillStore _lastStore;
            private long _lastRevision = -1;
            private string _signature;
            private List<SkillSet> _snapshot;
            private long _version;
            private IReadOnlyList<SkillSet> _lastHostSkills;
            private IReadOnlyList<ILlmTool> _lastTools;
            private string _lastFailure;
            private SkillAuthoringScope _lastScope;
            private long _lastAvailabilityVersion;

            public LiveCatalog(AgentMemoryPolicy policy, string roleId, Func<SkillAuthoringScope> scope,
                bool requireKnownTools, SkillAuthoringLimits limits, ILlmAsyncMarshaler context)
            {
                _policy = policy;
                _roleId = roleId;
                _scope = scope;
                _requireKnownTools = requireKnownTools;
                _limits = limits;
                _context = context;
            }

            public SkillAuthoringCoordinator CreateCoordinator(SkillAuthoringScope scope, MutableSkillCatalog catalog,
                bool revisions)
            {
                // WHY the unfiltered tool list: GetToolsForRole asks this catalog whether call_skill_tool has anything
                // to call, and the filtered list would ask again while this one is being built.
                SkillToolResolver resolve = name => ResolveAuthorableTool(
                    roleTools: _policy.GetToolsForSkillResolution(roleId: _roleId),
                    skills: _policy.GetHostSkillsForRole(roleId: _roleId), name: name);
                return new SkillAuthoringCoordinator(catalog: catalog, store: EffectiveStore(scope: scope),
                    versionStore: revisions ? scope.Versions : null, toolResolver: resolve,
                    requireKnownTools: _requireKnownTools, callbackContext: _context, limits: _limits);
            }

            private void Refresh()
            {
                IReadOnlyList<SkillSet> hostSkills = _policy.GetHostSkillsForRole(roleId: _roleId);
                IReadOnlyList<ILlmTool> tools = _policy.GetToolsForSkillResolution(roleId: _roleId);
                SkillAuthoringScope scope;
                ISkillStore store;
                long revision = 0;
                long availabilityVersion = 0;
                string signature;
                try
                {
                    scope = _scope();
                    store = EffectiveStore(scope: scope);
                    availabilityVersion = scope?.AvailabilityVersion ?? 0;
                    // WHY the revision is read before the store: a write that lands while the list is read moves it
                    // again, so the next access reads once more instead of keeping a half-old list.
                    revision = SkillStoreRevisions.Of(store: store);
                    bool unchanged = _snapshot != null && ReferenceEquals(objA: _lastStore, objB: store) &&
                                     revision == _lastRevision && ReferenceEquals(objA: _lastScope, objB: scope) &&
                                     availabilityVersion == _lastAvailabilityVersion &&
                                     SameReferences(left: _lastHostSkills, right: hostSkills) &&
                                     SameReferences(left: _lastTools, right: tools);
                    if (unchanged) return;
                    signature = store == null ? "" : JsonConvert.SerializeObject(value: store.List());
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    if (KeepSnapshotAfter(failure: ex)) return;
                    scope = null;
                    store = null;
                    signature = "";
                }

                if (_snapshot != null && ReferenceEquals(objA: _lastStore, objB: store) && signature == _signature &&
                    ReferenceEquals(objA: _lastScope, objB: scope) && availabilityVersion == _lastAvailabilityVersion &&
                    SameReferences(left: _lastHostSkills, right: hostSkills) &&
                    SameReferences(left: _lastTools, right: tools))
                {
                    _lastRevision = revision;
                    return;
                }
                MutableSkillCatalog catalog = new(initial: hostSkills);
                if (scope != null)
                    try
                    {
                        CreateCoordinator(scope: scope, catalog: catalog, revisions: false).RehydrateFromStore();
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        if (KeepSnapshotAfter(failure: ex)) return;
                        catalog = new MutableSkillCatalog(initial: hostSkills);
                        store = null;
                        signature = "";
                    }

                _snapshot = scope?.AvailableSkills(catalog: catalog) ?? new List<SkillSet>(collection: catalog);
                _lastScope = scope;
                _lastAvailabilityVersion = availabilityVersion;
                _lastStore = store;
                _lastRevision = revision;
                _signature = signature;
                _lastHostSkills = hostSkills;
                _lastTools = tools;
                _lastFailure = null;
                _version++;
            }

            /// <summary>Reports an unreadable store once per distinct failure; true keeps the last snapshot.</summary>
            private bool KeepSnapshotAfter(Exception failure)
            {
                if (_lastFailure != failure.Message)
                {
                    _lastFailure = failure.Message;
                    Log.Instance?.Warn(
                        message: $"[ScopedSkillAuthoring:{_roleId}] skill store not readable, keeping the last catalog: " +
                                 failure.Message, tag: LogTag.Llm);
                }

                return _snapshot != null;
            }

            private static bool SameReferences<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) where T : class
            {
                if (left == null || left.Count != right.Count) return false;
                for (int i = 0; i < left.Count; i++)
                    if (!ReferenceEquals(objA: left[index: i], objB: right[index: i]))
                        return false;
                return true;
            }

            public long Version
            {
                get
                {
                    lock (_gate)
                    {
                        Refresh();
                        return _version;
                    }
                }
            }

            public int Count
            {
                get
                {
                    lock (_gate)
                    {
                        Refresh();
                        return _snapshot.Count;
                    }
                }
            }

            public SkillSet this[int index]
            {
                get
                {
                    lock (_gate)
                    {
                        Refresh();
                        return _snapshot[index: index];
                    }
                }
            }

            public IEnumerator<SkillSet> GetEnumerator()
            {
                lock (_gate)
                {
                    Refresh();
                    return new List<SkillSet>(collection: _snapshot).GetEnumerator();
                }
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        private sealed class ScopedManageTool : LlmToolBase, IAIFunctionLlmTool
        {
            private readonly Func<CancellationToken, Task<ManageSkillsLlmTool>> _resolve;

            private readonly ManageSkillsLlmTool _template = new(coordinator: new SkillAuthoringCoordinator(
                catalog: new MutableSkillCatalog(), store: null, versionStore: null, _ => null));

            public ScopedManageTool(Func<CancellationToken, Task<ManageSkillsLlmTool>> resolve)
            {
                _resolve = resolve;
            }

            public override string Name => _template.Name;
            public override string Description => _template.Description;
            public override string ParametersSchema => _template.ParametersSchema;
            public override bool AllowDuplicates => true;
            public override bool IsMutating => true;

            public AIFunction CreateAIFunction()
            {
                return new ScopedFunction(template: _template.CreateAIFunction(), resolve: _resolve);
            }
        }

        private sealed class ScopedFunction : DelegatingAIFunction
        {
            private readonly Func<CancellationToken, Task<ManageSkillsLlmTool>> _resolve;

            public ScopedFunction(AIFunction template, Func<CancellationToken, Task<ManageSkillsLlmTool>> resolve)
                : base(innerFunction: template)
            {
                _resolve = resolve;
            }

            protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments,
                CancellationToken cancellationToken)
            {
                try
                {
                    ManageSkillsLlmTool tool = await _resolve(arg: cancellationToken);
                    return await tool.CreateAIFunction()
                        .InvokeAsync(arguments: arguments, cancellationToken: cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return JsonConvert.SerializeObject(value: new
                        { success = false, message = "Skill scope could not be loaded: " + ex.Message });
                }
            }
        }
    }
}
