using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using CoreAI.Authority;

namespace CoreAI.Ai
{
    /// <summary>
    /// Optional scope values used to isolate agent memory across users, sessions, topics, or tenants.
    /// </summary>
    public readonly struct AgentMemoryScope
    {
        /// <summary>
        /// Creates an immutable memory scope.
        /// </summary>
        public AgentMemoryScope(string tenantId, string userId, string sessionId, string topicId)
        {
            TenantId = tenantId ?? "";
            UserId = userId ?? "";
            SessionId = sessionId ?? "";
            TopicId = topicId ?? "";
        }

        /// <summary>Product or organization boundary.</summary>
        public string TenantId { get; }

        /// <summary>Current player, learner, or account id.</summary>
        public string UserId { get; }

        /// <summary>Current gameplay, chat, lesson, or practice session id.</summary>
        public string SessionId { get; }

        /// <summary>Optional domain topic, quest, scene, or course id.</summary>
        public string TopicId { get; }

        /// <summary>Default empty scope that preserves role-only memory keys.</summary>
        public static AgentMemoryScope Empty => new(tenantId: "", userId: "", sessionId: "", topicId: "");
    }

    /// <summary>
    /// Single canonical role/scope key mapping shared by memory, chat, transcript, and conversation summaries.
    /// Internal so persistence adapters cannot accidentally invent a second encoding.
    /// </summary>
    internal static class AgentMemoryScopeKey
    {
        internal const string ScopedKeyPrefix = "scope-v1-";
        internal const string ActorKeyPrefix = "actor-v1-";

        internal static IAgentMemoryScopeProvider ResolveKnownProvider(object candidate)
        {
            if (candidate is IAgentMemoryScopeProvider provider) return provider;
            if (candidate is not IAgentMemoryScopeProviderSource source) return null;
            bool known = source.TryGetMemoryScopeProvider(provider: out IAgentMemoryScopeProvider exposed);
            if (known != (exposed != null))
                throw new InvalidOperationException(
                    message: "The memory scope provider source returned an inconsistent capability.");

            return exposed;
        }

        internal static ActorContext CaptureKnownActorScope(ActorContext actor, IAgentMemoryScopeProvider provider,
            string roleId)
        {
            actor.AssertTrusted();
            if (actor.HasBoundMemoryScope) return actor;
            // WHY: An opaque custom store may own a provider we cannot capture. Preserve its legacy
            // resolution instead of declaring an unrelated empty provider to be an immutable snapshot.
            if (provider == null && IsEmptyScope(scope: actor.MemoryScope)) return actor;
            return CaptureActorScope(actor: actor, provider: provider, roleId: roleId);
        }

        internal static ActorContext CaptureActorScope(ActorContext actor, IAgentMemoryScopeProvider provider,
            string roleId)
        {
            if (actor.HasBoundMemoryScope) return actor;
            AgentMemoryScope scope = IsEmptyScope(scope: actor.MemoryScope)
                ? ScopeFromProvider(scopeProvider: provider, roleId: NormalizeRoleId(roleId: roleId))
                : actor.MemoryScope;
            return actor.BindMemoryScope(scope: scope);
        }

        internal static string Resolve(IAgentMemoryScopeProvider scopeProvider, string roleId)
        {
            roleId = NormalizeRoleId(roleId: roleId);
            if (AgentMemoryScopeExecutionContext.TryGet(
                    scope: out AgentMemoryScope captured,
                    actorId: out string actorId,
                    isBound: out bool isBound))
            {
                if (string.IsNullOrEmpty(value: actorId)) return Resolve(scope: captured, roleId: roleId);

                // WHY: "local" is the anonymous single-player default that every host gets for free
                // (CoreServicesInstaller.DefaultLocalHostIdentityProvider issues it with an EMPTY memory
                // scope). It identifies nobody, so it must never outrank a scope the host declared through
                // IAgentMemoryScopeProvider. It used to: every write made INSIDE a turn landed in the
                // unscoped bare-role file while hydration and reads outside the turn used the learner's
                // scope-v1-* file, so a whole lesson fell out of that learner's history and the shared file
                // silently accumulated every learner's turns. A named actor still wins - see ResolveActorId.
                if (!isBound && IsDefaultLocalActor(actorId: actorId) && IsEmptyScope(scope: captured))
                    return ResolveFromProvider(scopeProvider: scopeProvider, roleId: roleId);

                // WHY: a named actor takes its scope from the turn as well, and falls back to the host
                // provider when the turn carried none. Otherwise the same class of divergence we fixed
                // for "local" comes back: inside the turn the key was computed without a scope, outside
                // it with the provider's scope, and one and the same memory was read under two keys.
                AgentMemoryScope effectiveScope = !isBound && IsEmptyScope(scope: captured)
                    ? ScopeFromProvider(scopeProvider: scopeProvider, roleId: roleId)
                    : captured;

                return ResolveActorId(actorId: actorId, scope: effectiveScope, roleId: roleId);
            }

            return ResolveFromProvider(scopeProvider: scopeProvider, roleId: roleId);
        }

        private static AgentMemoryScope ScopeFromProvider(IAgentMemoryScopeProvider scopeProvider, string roleId)
        {
            return (scopeProvider ?? new DefaultAgentMemoryScopeProvider()).GetScope(roleId: roleId);
        }

        private static string ResolveFromProvider(IAgentMemoryScopeProvider scopeProvider, string roleId)
        {
            return Resolve(scope: ScopeFromProvider(scopeProvider: scopeProvider, roleId: roleId), roleId: roleId);
        }

        internal static string Resolve(AgentMemoryScope scope, string roleId)
        {
            roleId = NormalizeRoleId(roleId: roleId);
            if (IsEmptyScope(scope: scope)) return roleId;

            // WHY: Scoped ids commonly contain account/learner PII. Persisting the old readable,
            // length-prefixed mapping exposed those ids in filenames and could collide on a
            // case-insensitive filesystem when two identities differed only by case. A full digest
            // is opaque and turns case differences into unrelated lowercase filenames.
            StringBuilder canonical = new(capacity: 128);
            AppendCanonicalPart(sb: canonical, value: scope.TenantId);
            AppendCanonicalPart(sb: canonical, value: scope.UserId);
            AppendCanonicalPart(sb: canonical, value: scope.SessionId);
            AppendCanonicalPart(sb: canonical, value: scope.TopicId);
            AppendCanonicalPart(sb: canonical, value: roleId);
            return PrefixedDigest(prefix: ScopedKeyPrefix, cache: ScopedKeys, canonical: canonical.ToString());
        }

        private static string ResolveActorId(string actorId, AgentMemoryScope scope, string roleId)
        {
            if (IsDefaultLocalActor(actorId: actorId))
                // WHY: the default local actor carries no identity of its own, so the key is decided by the
                // scope alone - an empty scope keeps the legacy bare-role file, a declared scope wins.
                // Returning the bare role id unconditionally discarded the host's scope and merged
                // every identity into one file.
                return Resolve(scope: scope, roleId: roleId);

            // WHY: ActorContext.MemoryScope is promised to be "the tenant, user, session and topic that
            // memory persistence uses". A named actor used to DISCARD those fields: two lessons (topic)
            // or two sessions of the same actor shared one file, and two tenants holding the same actor
            // id all the more so. An empty scope is still encoded the old way (two parts) so that files
            // of already existing named actors without a scope are not orphaned; a non-empty one appends
            // four more parts. The length-prefixed encoding stays injective: the number of parts is
            // recovered unambiguously.
            StringBuilder canonical = new(capacity: 160);
            AppendCanonicalPart(sb: canonical, value: actorId);
            if (!IsEmptyScope(scope: scope))
            {
                AppendCanonicalPart(sb: canonical, value: scope.TenantId);
                AppendCanonicalPart(sb: canonical, value: scope.UserId);
                AppendCanonicalPart(sb: canonical, value: scope.SessionId);
                AppendCanonicalPart(sb: canonical, value: scope.TopicId);
            }

            AppendCanonicalPart(sb: canonical, value: roleId);
            return PrefixedDigest(prefix: ActorKeyPrefix, cache: ActorKeys, canonical: canonical.ToString());
        }

        /// <summary>
        /// Whether the id is the reserved anonymous local default rather than a real, named actor.
        /// A named actor keeps owning its durable key across reconnects, so only this one id defers.
        /// </summary>
        private static bool IsDefaultLocalActor(string actorId)
        {
            return string.Equals(a: actorId, b: LocalActorIdentityProvider.DefaultActorId,
                comparisonType: StringComparison.Ordinal);
        }

        private static bool IsEmptyScope(AgentMemoryScope scope)
        {
            return string.IsNullOrEmpty(value: scope.TenantId) &&
                   string.IsNullOrEmpty(value: scope.UserId) &&
                   string.IsNullOrEmpty(value: scope.SessionId) &&
                   string.IsNullOrEmpty(value: scope.TopicId);
        }

        private static string NormalizeRoleId(string roleId)
        {
            return string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
        }

        /// <summary>
        /// Length-prefixes every exact component before hashing, keeping the tuple encoding injective.
        /// Empty-scope bare-role data is deliberately not folded into this encoding: importing a legacy
        /// role file into a user scope must be an explicit host migration so the first scoped user cannot
        /// accidentally claim data that used to be shared by every user of that role.
        /// </summary>
        private static void AppendCanonicalPart(StringBuilder sb, string value)
        {
            string raw = value ?? "";
            sb.Append(value: raw.Length).Append(value: ':').Append(value: raw).Append(value: ';');
        }

        /// <summary>Upper bound on memoized keys per prefix; a table is cleared when it reaches this.</summary>
        private const int KeyCacheCapacity = 512;

        private static readonly object KeyCacheGate = new();
        private static readonly Dictionary<string, string> ScopedKeys = new(comparer: StringComparer.Ordinal);
        private static readonly Dictionary<string, string> ActorKeys = new(comparer: StringComparer.Ordinal);

        /// <summary>
        /// <c>prefix + SHA-256 hex of the canonical tuple</c>, memoized by the tuple text.
        /// <para>
        /// WHY: every memory-store call of a scoped host - each history append, each history read, each
        /// memory load and save, several per turn - derived its storage key by hashing the same handful
        /// of (scope, actor, role) tuples again: a fresh <see cref="SHA256"/> instance, the UTF-8 bytes,
        /// thirty-two formatted strings for the hex and the prefixed concatenation. A process sees only
        /// a few distinct tuples, and the key is a pure function of the text, so remembering it is exact;
        /// the tables are small and hold strings only, so they survive domain reloads harmlessly.
        /// </para>
        /// </summary>
        private static string PrefixedDigest(string prefix, Dictionary<string, string> cache, string canonical)
        {
            lock (KeyCacheGate)
            {
                if (cache.TryGetValue(key: canonical, value: out string cached)) return cached;
            }

            string key = prefix + ComputeSha256Hex(value: canonical);
            lock (KeyCacheGate)
            {
                if (cache.Count >= KeyCacheCapacity) cache.Clear();

                cache[key: canonical] = key;
            }

            return key;
        }

        private static string ComputeSha256Hex(string value)
        {
            using SHA256 sha = SHA256.Create();
            return Audit.AuditHash.ByteArrayToHex(bytes: sha.ComputeHash(
                buffer: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetBytes(s: value)));
        }
    }

    /// <summary>
    /// Public entry point for touching memory ON BEHALF OF an actor outside an orchestrator turn.
    /// <para>
    /// Inside a turn the queue pushes the actor context itself, and every scoped decorator derives the
    /// key from it. Outside (hydrating history for the UI, dropping context when a connection is lost,
    /// migration) nobody pushes an actor, and the key is derived from <see cref="IAgentMemoryScopeProvider"/>
    /// alone - so a host with named actors read and cleared THE WRONG file, not the one the turn wrote.
    /// Wrapping the code in <c>using (AgentMemoryActorScope.Enter(actorContext))</c> yields the same key
    /// as inside the turn. The context must have been issued by an identity provider
    /// (<see cref="ActorContext.IsTrusted"/>): a hand-built one is rejected, so nobody can "enter"
    /// somebody else's memory by forging the struct.
    /// </para>
    /// </summary>
    public static class AgentMemoryActorScope
    {
        /// <summary>Makes <paramref name="actorContext"/> current for memory until <c>Dispose()</c>.</summary>
        /// <exception cref="InvalidOperationException">The context was not issued by an identity provider.</exception>
        public static IDisposable Enter(ActorContext actorContext)
        {
            return AgentMemoryScopeExecutionContext.Push(actorContext: actorContext);
        }

        /// <summary>Captures the actor's effective durable scope once for subsequent turns and history operations.</summary>
        public static ActorContext Bind(ActorContext actorContext, IAgentMemoryScopeProvider scopeProvider,
            string roleId)
        {
            actorContext.AssertTrusted();
            return AgentMemoryScopeKey.CaptureActorScope(actor: actorContext, provider: scopeProvider, roleId: roleId);
        }

        /// <summary>Enters one immutable actor/provider binding for out-of-turn history operations.</summary>
        public static IDisposable Enter(ActorContext actorContext, IAgentMemoryScopeProvider scopeProvider,
            string roleId)
        {
            return Enter(actorContext: Bind(actorContext: actorContext, scopeProvider: scopeProvider, roleId: roleId));
        }

        /// <summary>Makes <paramref name="scope"/> current for memory until <c>Dispose()</c> (no actor).</summary>
        public static IDisposable Enter(AgentMemoryScope scope)
        {
            return AgentMemoryScopeExecutionContext.Push(scope: scope);
        }
    }

    /// <summary>
    /// Carries an immutable enqueue-time memory scope across asynchronous orchestration execution.
    /// </summary>
    internal static class AgentMemoryScopeExecutionContext
    {
        private static readonly AsyncLocal<Frame> Current = new();

        internal static IDisposable Push(AgentMemoryScope scope)
        {
            Frame previous = Current.Value;
            Frame frame = new(scope: scope, actorId: "", isBound: true);
            Current.Value = frame;
            return new Lease(owned: frame, previous: previous);
        }

        internal static IDisposable Push(ActorContext actorContext)
        {
            actorContext.AssertTrusted();
            Frame previous = Current.Value;
            Frame frame = new(scope: actorContext.MemoryScope, actorId: actorContext.ActorId,
                isBound: actorContext.HasBoundMemoryScope);
            Current.Value = frame;
            return new Lease(owned: frame, previous: previous);
        }

        internal static bool TryGet(out AgentMemoryScope scope, out string actorId)
        {
            return TryGet(scope: out scope, actorId: out actorId, isBound: out _);
        }

        internal static bool TryGet(out AgentMemoryScope scope, out string actorId, out bool isBound)
        {
            Frame frame = Current.Value;
            if (frame == null)
            {
                scope = AgentMemoryScope.Empty;
                actorId = "";
                isBound = false;
                return false;
            }

            scope = frame.Scope;
            actorId = frame.ActorId;
            isBound = frame.IsBound;
            return true;
        }

        private sealed class Frame
        {
            internal Frame(AgentMemoryScope scope, string actorId, bool isBound)
            {
                Scope = scope;
                ActorId = actorId ?? "";
                IsBound = isBound;
            }

            internal AgentMemoryScope Scope { get; }
            internal string ActorId { get; }
            internal bool IsBound { get; }
        }

        private sealed class Lease : IDisposable
        {
            private readonly Frame _owned;
            private readonly Frame _previous;
            private int _disposed;

            internal Lease(Frame owned, Frame previous)
            {
                _owned = owned;
                _previous = previous;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;

                if (ReferenceEquals(objA: Current.Value, objB: _owned)) Current.Value = _previous;
            }
        }
    }
}
