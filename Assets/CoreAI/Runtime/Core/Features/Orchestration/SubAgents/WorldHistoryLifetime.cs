using System;
using System.Threading;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>Retirement guard for copied history. Holding it does not keep a provider or world alive.</summary>
    internal sealed class WorldHistoryLifetime
    {
        private readonly WeakReference<SubAgentWorldHistoryRoutes.Registration> _registration;
        private readonly WeakReference<object> _generation;
        private readonly WeakReference<ISubAgentWorldHistory> _provider;
        private readonly string _worldId;
        private WorldHistoryLifetime _forwardedGeneration;
        private int _retired;

        internal WorldHistoryLifetime(ISubAgentWorldHistory provider, string worldId)
        {
            if (provider != null) _provider = new WeakReference<ISubAgentWorldHistory>(target: provider);
            _worldId = worldId;
        }

        internal WorldHistoryLifetime(SubAgentWorldHistoryRoutes.Registration registration, object generation, string worldId)
        {
            _registration = new WeakReference<SubAgentWorldHistoryRoutes.Registration>(target: registration);
            if (generation != null) _generation = new WeakReference<object>(target: generation);
            _worldId = worldId;
        }

        internal bool Retired
        {
            get
            {
                if (Volatile.Read(location: ref _retired) != 0) return true;
                if (IsCurrent()) return Volatile.Read(location: ref _retired) != 0;
                if (Interlocked.Exchange(location1: ref _retired, value: 1) == 0)
                    SubAgentWorldChangeReceipt.ForgetLifetime(lifetime: this);
                return true;
            }
        }

        internal string Notice => Retired ? SubAgentWorldHistoryRoutes.Binding.Replaced : "";

        internal void ObserveForwardedGeneration(WorldHistoryLifetime source)
        {
            // WHY: The provider may forward a routed row list. Keep its generation without owning the route.
            if (_provider != null && source._registration != null)
                Interlocked.CompareExchange(location1: ref _forwardedGeneration, value: source, comparand: null);
        }

        private bool IsCurrent()
        {
            if (Volatile.Read(location: ref _forwardedGeneration)?.Retired == true) return false;

            if (_registration != null)
            {
                if (!_registration.TryGetTarget(target: out SubAgentWorldHistoryRoutes.Registration registration) ||
                    !registration.TryReadWorld(world: out (string Id, object Generation) world) ||
                    !MatchesGeneration(generation: world.Generation)) return false;

                return ServesHistory(provider: registration.Provider);
            }

            return _provider == null ||
                   _provider.TryGetTarget(target: out ISubAgentWorldHistory provider) && ServesHistory(provider: provider);
        }

        private static bool ServesHistory(ISubAgentWorldHistory provider)
        {
            try { return provider != null && string.IsNullOrEmpty(value: provider.WorldHistoryNotice); }
            catch (Exception) { return false; }
        }

        private bool MatchesGeneration(object generation) =>
            _generation == null ? generation == null : OwnsGeneration(generation: generation);

        internal bool OwnsGeneration(object generation) =>
            Volatile.Read(location: ref _forwardedGeneration)?.OwnsGeneration(generation: generation) == true ||
            generation != null && _generation != null && _generation.TryGetTarget(target: out object target) &&
            ReferenceEquals(objA: generation, objB: target);

        internal bool OwnsRegistration(SubAgentWorldHistoryRoutes.Registration registration) =>
            Volatile.Read(location: ref _forwardedGeneration)?.OwnsRegistration(registration: registration) == true ||
            _registration != null &&
            _registration.TryGetTarget(target: out SubAgentWorldHistoryRoutes.Registration target) &&
            ReferenceEquals(objA: registration, objB: target);

        internal bool Matches(WorldHistoryLifetime other) => ReferenceEquals(objA: this, objB: other) ||
            other != null && SameTarget(first: _registration, second: other._registration) &&
            SameTarget(first: _generation, second: other._generation) &&
            SameTarget(first: _provider, second: other._provider);

        internal bool MatchesWorld(WorldHistoryLifetime other) => other != null && _worldId != null &&
            string.Equals(a: _worldId, b: other._worldId, comparisonType: StringComparison.Ordinal) &&
            Matches(other: other) && !Retired && !other.Retired;

        private static bool SameTarget<T>(WeakReference<T> first, WeakReference<T> second) where T : class =>
            first == null ? second == null : second != null && first.TryGetTarget(target: out T left) &&
            second.TryGetTarget(target: out T right) && ReferenceEquals(objA: left, objB: right);
    }
}
