using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using CoreAI.Authority;

namespace CoreAI.Ai.SubAgents
{
    internal interface IRoutedWorldHistoryTool
    {
        bool RequiresWorldRoute { get; }
    }

    /// <summary>Request-world history providers attached by the active world scopes of a tool policy.</summary>
    public sealed class SubAgentWorldHistoryRoutes
    {
        internal const string ToolName = "world_history";
        private const int MaximumWorldRoutes = 128;
        internal const int MaximumWorldIdChars = 512;

        private readonly object _gate = new();
        private readonly List<Registration> _providers = new();
        private Registration[] _published = Array.Empty<Registration>();
        private bool _hasRegistered;
        private bool _hadOverlappingWorlds;

        /// <summary>Attaches a provider for one fixed world. Dispose the registration when that world is replaced.</summary>
        public IDisposable Register(string worldId, ISubAgentWorldHistory provider) =>
            RegisterWorldId(worldId: worldId?.Length <= MaximumWorldIdChars ? worldId : null,
                provider: provider, unavailable: worldId?.Length > MaximumWorldIdChars);

        private IDisposable RegisterWorldId(string worldId, ISubAgentWorldHistory provider, bool unavailable) =>
            Register(currentWorld: () => (worldId, null), provider: provider,
                allowUnidentified: !unavailable && string.IsNullOrWhiteSpace(value: worldId));

        /// <summary>
        /// Attaches a provider to a published world. Return a new generation object at each publication,
        /// including a replacement with the same ID.
        /// </summary>
        public IDisposable Register(Func<(string Id, object Generation)> currentWorld, ISubAgentWorldHistory provider,
            bool allowUnidentified = false) =>
            RegisterRoute(currentWorld: currentWorld, provider: provider, allowUnidentified: allowUnidentified);

        internal IDisposable RegisterRoute(Func<(string Id, object Generation)> currentWorld, ISubAgentWorldHistory provider,
            bool? allowUnidentified)
        {
            Registration registration = new(owner: this,
                currentWorld: currentWorld ?? throw new ArgumentNullException(paramName: nameof(currentWorld)),
                provider: provider ?? throw new ArgumentNullException(paramName: nameof(provider)),
                allowUnidentified: allowUnidentified);
            lock (_gate)
            {
                _hasRegistered = true;
                if (_providers.Count == MaximumWorldRoutes)
                {
                    registration.Dispose();
                    return registration;
                }
                _providers.Add(item: registration);
                _published = _providers.ToArray();
                _hadOverlappingWorlds |= _providers.Count > 1;
            }
            return registration;
        }

        /// <summary>Resolves only the caller's world, including a legacy single-world scope without a world ID.</summary>
        public ISubAgentWorldHistory Resolve(ActorContext? actor, ISubAgentWorldHistory fallback = null)
        {
            Binding binding = Bind(actor: actor, fallback: fallback);
            return binding.Provider == null ? null : binding;
        }

        internal Binding Bind(ActorContext? actor, ISubAgentWorldHistory fallback = null)
        {
            if (actor.HasValue && !actor.Value.IsTrusted) return Binding.Unavailable;

            string worldId = actor?.WorldId ?? "";
            if (worldId.Length > MaximumWorldIdChars) return Binding.Unavailable;
            Registration[] providers;
            lock (_gate)
            {
                if (!_hasRegistered) return Binding.FromFallback(actor: actor, fallback: fallback);
                // WHY: An unidentified request from a previously overlapping world cannot switch to a remaining world.
                if (worldId.Length == 0 && (_hadOverlappingWorlds || _providers.Count != 1)) return Binding.Unavailable;
                providers = _published;
            }

            Registration match = null;
            object generation = null;
            string matchedWorldId = "";
            foreach (Registration registration in providers)
            {
                if (registration.Disposed) continue;
                if (!registration.TryReadWorld(world: out (string Id, object Generation) world)) continue;
                (string current, object token) = world;
                bool allowUnidentified = registration.AllowUnidentified ?? current?.Length == 0;
                if (registration.Disposed || current?.Length > MaximumWorldIdChars ||
                    current == null && !allowUnidentified ||
                    !(worldId.Length == 0 && allowUnidentified) &&
                    !string.Equals(a: current?.Trim() ?? "", b: worldId, comparisonType: StringComparison.Ordinal)) continue;
                if (match != null) return Binding.Unavailable;

                match = registration;
                generation = token;
                matchedWorldId = current?.Trim() ?? "";
            }
            return match == null ? Binding.Unavailable :
                new Binding(registration: match, generation: generation, worldId: matchedWorldId, actor: actor);
        }

        internal sealed class Binding : ISubAgentWorldHistory
        {
            internal const string Replaced = "The world was loaded anew. The earlier history is gone.";
            internal static readonly Binding Unavailable = new(fallback: null, worldId: null);
            private readonly Registration _registration;
            private readonly ISubAgentWorldHistory _fallback;
            private readonly ActorContext? _actor;
            private readonly string _worldId;
            internal WorldHistoryLifetime Lifetime { get; }

            internal static Binding FromFallback(ActorContext? actor, ISubAgentWorldHistory fallback)
            {
                if (actor.HasValue && !actor.Value.IsTrusted) return Unavailable;
                string worldId = actor?.WorldId ?? "";
                if (worldId.Length > MaximumWorldIdChars) return Unavailable;
                string boundWorldId = fallback?.BoundWorldId;
                if (worldId.Length > 0 && boundWorldId != null &&
                    !string.Equals(a: worldId, b: boundWorldId, comparisonType: StringComparison.Ordinal))
                {
                    return Unavailable;
                }
                return fallback as Binding ?? new Binding(fallback: fallback, worldId: boundWorldId ?? worldId);
            }

            internal Binding(ISubAgentWorldHistory fallback) : this(fallback: fallback, worldId: "")
            {
            }

            private Binding(ISubAgentWorldHistory fallback, string worldId)
            {
                _fallback = fallback;
                _worldId = worldId;
                Lifetime = new WorldHistoryLifetime(provider: fallback, worldId: worldId);
            }

            internal Binding(Registration registration, object generation, string worldId, ActorContext? actor)
            {
                _registration = registration;
                Lifetime = new WorldHistoryLifetime(registration: registration, generation: generation, worldId: worldId);
                _worldId = worldId;
                _actor = actor;
            }

            internal bool Retired => Lifetime.Retired;

            internal ISubAgentWorldHistory Provider => Retired ? null : _registration?.Provider ?? _fallback;

            public string WorldHistoryNotice => Lifetime.Notice;

            public string BoundWorldId => _worldId;

            string ISubAgentWorldHistory.GetStartContext() => GetStartContext(actor: _actor);
            string ISubAgentWorldHistory.GetStartContext(ActorContext? actor) =>
                GetStartContext(actor: _registration == null ? actor : _actor);

            public IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId)
            {
                IReadOnlyList<SubAgentWorldChange> changes = Provider?.GetRunChanges(member: member, traceId: traceId);
                return GuardChanges(changes: changes);
            }

            public ISubAgentWorldChangeRun TrackRun(AgentSessionMember member, string traceId)
            {
                ISubAgentWorldChangeRun run = Provider?.TrackRun(member: member, traceId: traceId);
                return run == null ? null : new BoundRun(binding: this, run: run);
            }

            internal IReadOnlyList<SubAgentWorldChange> GuardChanges(IReadOnlyList<SubAgentWorldChange> changes) =>
                changes == null || Retired ? Array.Empty<SubAgentWorldChange>() :
                new BoundChanges(lifetime: Lifetime, changes: changes);

            private sealed class BoundRun : ISubAgentWorldChangeRun
            {
                private readonly Binding _binding;
                private ISubAgentWorldChangeRun _run;

                internal BoundRun(Binding binding, ISubAgentWorldChangeRun run)
                {
                    _binding = binding;
                    _run = run;
                }

                public IReadOnlyList<SubAgentWorldChange> GetChanges() =>
                    _binding.GuardChanges(changes: _binding.Retired ? null : _run?.GetChanges());
                public string WorldHistoryNotice => _binding.WorldHistoryNotice;
                public long ChangesOmitted => _binding.Retired ? 0 : _run?.ChangesOmitted ?? 0;
                public bool CaptureUnavailable => !_binding.Retired && _run?.CaptureUnavailable == true;
                public void Dispose() => Interlocked.Exchange(location1: ref _run, value: null)?.Dispose();
            }

            internal sealed class BoundChanges : IReadOnlyList<SubAgentWorldChange>
            {
                internal WorldHistoryLifetime Lifetime { get; }
                private readonly IReadOnlyList<SubAgentWorldChange> _changes;

                internal BoundChanges(WorldHistoryLifetime lifetime, IReadOnlyList<SubAgentWorldChange> changes)
                {
                    Lifetime = lifetime;
                    _changes = changes;
                }

                public int Count => Lifetime.Retired ? 0 : _changes.Count;

                public SubAgentWorldChange this[int index] => Lifetime.Retired
                    ? throw new InvalidOperationException(message: Replaced)
                    : _changes[index: index];

                public IEnumerator<SubAgentWorldChange> GetEnumerator()
                {
                    for (int index = 0; index < Count; index++)
                        yield return this[index: index];
                }

                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }

            internal string GetStartContext(ActorContext? actor)
            {
                string context;
                try { context = Provider?.GetStartContext(actor: actor); }
                catch (Exception) { context = null; }
                return Retired ? Replaced : context;
            }
        }

        internal sealed class Registration : IDisposable
        {
            private SubAgentWorldHistoryRoutes _owner;
            private Func<(string Id, object Generation)> _currentWorld;
            private ISubAgentWorldHistory _provider;
            internal ISubAgentWorldHistory Provider => Volatile.Read(location: ref _provider);
            internal readonly bool? AllowUnidentified;
            internal volatile bool Disposed;

            internal Registration(SubAgentWorldHistoryRoutes owner, Func<(string Id, object Generation)> currentWorld,
                ISubAgentWorldHistory provider, bool? allowUnidentified)
            {
                _owner = owner;
                _currentWorld = currentWorld;
                _provider = provider;
                AllowUnidentified = allowUnidentified;
            }

            internal bool TryReadWorld(out (string Id, object Generation) world)
            {
                try
                {
                    Func<(string Id, object Generation)> read = Volatile.Read(location: ref _currentWorld);
                    world = read != null ? read() : default;
                    return read != null && !Disposed;
                }
                catch (Exception)
                {
                    world = default;
                    return false;
                }
            }

            public void Dispose()
            {
                SubAgentWorldHistoryRoutes owner = Interlocked.Exchange(location1: ref _owner, value: null);
                if (owner == null) return;
                Disposed = true;
                Volatile.Write(location: ref _provider, value: null);
                Volatile.Write(location: ref _currentWorld, value: null);
                SubAgentWorldChangeReceipt.ForgetRegistration(registration: this);
                lock (owner._gate)
                    if (owner._providers.Remove(item: this)) owner._published = owner._providers.ToArray();
            }
        }
    }
}
