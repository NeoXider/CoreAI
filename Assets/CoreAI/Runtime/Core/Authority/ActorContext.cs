using System;
using System.Collections.Generic;
using CoreAI.Ai;

namespace CoreAI.Authority
{
    /// <summary>
    /// Immutable, Lua-independent set of grants carried by an actor.
    /// </summary>
    public sealed class ActorGrantSet
    {
        private static readonly ActorGrantSet EmptyValue = new(isUnrestricted: false,
            grants: new HashSet<string>(comparer: StringComparer.Ordinal));

        private static readonly ActorGrantSet UnrestrictedValue = new(isUnrestricted: true, grants: null);

        private readonly HashSet<string> _grants;
        private readonly bool _isUnrestricted;

        private ActorGrantSet(bool isUnrestricted, HashSet<string> grants)
        {
            _isUnrestricted = isUnrestricted;
            _grants = grants;
        }

        /// <summary>Grant set that permits no capabilities.</summary>
        public static ActorGrantSet None => EmptyValue;

        /// <summary>Root grant set used when legacy local behavior must remain unrestricted.</summary>
        public static ActorGrantSet Unrestricted => UnrestrictedValue;

        /// <summary>Whether this set permits every abstract grant.</summary>
        public bool IsUnrestricted => _isUnrestricted;

        /// <summary>Creates an immutable grant set from abstract grant identifiers.</summary>
        public static ActorGrantSet Create(IEnumerable<string> grants)
        {
            if (grants == null) throw new ArgumentNullException(paramName: nameof(grants));

            HashSet<string> copy = new(comparer: StringComparer.Ordinal);
            foreach (string grant in grants)
            {
                if (string.IsNullOrWhiteSpace(value: grant))
                    throw new ArgumentException(message: "Grant identifiers must be non-empty strings.",
                        paramName: nameof(grants));

                copy.Add(item: grant.Trim());
            }

            return copy.Count == 0 ? None : new ActorGrantSet(isUnrestricted: false, grants: copy);
        }

        /// <summary>Returns whether the set contains the supplied abstract grant.</summary>
        public bool Contains(string grant)
        {
            if (string.IsNullOrWhiteSpace(value: grant)) return false;

            return _isUnrestricted || _grants.Contains(item: grant.Trim());
        }

        /// <summary>
        /// Returns the intersection with a restriction. Applying a broader restriction cannot add grants.
        /// </summary>
        public ActorGrantSet NarrowTo(ActorGrantSet restriction)
        {
            if (restriction == null) throw new ArgumentNullException(paramName: nameof(restriction));

            if (_isUnrestricted) return restriction;

            if (restriction._isUnrestricted) return this;

            if (_grants.Count == 0 || restriction._grants.Count == 0) return None;

            HashSet<string> intersection = new(collection: _grants, comparer: StringComparer.Ordinal);
            intersection.IntersectWith(other: restriction._grants);
            return intersection.Count == 0 ? None : new ActorGrantSet(isUnrestricted: false, grants: intersection);
        }

        /// <summary>
        /// Returns the intersection with the supplied grant identifiers.
        /// </summary>
        public ActorGrantSet NarrowTo(IEnumerable<string> restriction)
        {
            return NarrowTo(restriction: Create(grants: restriction));
        }
    }

    /// <summary>
    /// Immutable identity and authority context for one actor connection.
    /// The issuance API prevents accidental or careless authority creation by CoreAI runtime code and
    /// embedders. It is not a security boundary against a hostile assembly running with full trust in
    /// the same process, because such an assembly can use reflection to invoke private members.
    /// </summary>
    public readonly struct ActorContext
    {
        private readonly string _actorId;
        private readonly string _attributionId;
        private readonly ActorGrantSet _grants;
        private readonly AgentMemoryScope _memoryScope;
        private readonly bool _hasBoundMemoryScope;
        private readonly string _roleId;
        private readonly string _sessionId;
        private readonly bool _trusted;
        private readonly string _worldId;

        private ActorContext(
            string actorId,
            string sessionId,
            string roleId,
            string worldId,
            ActorGrantSet grants,
            AgentMemoryScope memoryScope,
            bool hasBoundMemoryScope = false,
            string attributionId = null)
        {
            _actorId = RequireId(value: actorId, parameterName: nameof(actorId));
            _attributionId = attributionId;
            _sessionId = RequireId(value: sessionId, parameterName: nameof(sessionId));
            _roleId = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            _worldId = worldId?.Trim() ?? "";
            _grants = grants ?? throw new ArgumentNullException(paramName: nameof(grants));
            _memoryScope = memoryScope;
            _hasBoundMemoryScope = hasBoundMemoryScope;
            _trusted = true;
        }

        /// <summary>Durable identity used for memory, quotas, ownership, and audit.</summary>
        public string ActorId => _actorId ?? "";

        /// <summary>Actor label used for audit records, including a mod-owned agent acting under this identity.</summary>
        public string AttributionId => _attributionId ?? ActorId;

        /// <summary>Connection identity used only for cancellation.</summary>
        public string SessionId => _sessionId ?? "";

        /// <summary>Agent role, orthogonal to actor identity.</summary>
        public string RoleId => _roleId ?? "";

        /// <summary>World in which the actor is operating.</summary>
        public string WorldId => _worldId ?? "";

        /// <summary>Immutable abstract grant set.</summary>
        public ActorGrantSet Grants => _grants ?? ActorGrantSet.None;

        /// <summary>
        /// Existing tenant, user, gameplay-session, and topic scope used by memory persistence.
        /// </summary>
        public AgentMemoryScope MemoryScope => _memoryScope;

        /// <summary>Whether this value was issued by an identity provider.</summary>
        public bool IsTrusted => _trusted;

        internal bool HasBoundMemoryScope => _hasBoundMemoryScope;

        internal ActorContext ForModAgent(string originTag, string worldId, string roleId, AgentMemoryScope memoryScope)
        {
            AssertTrusted();
            return new ActorContext(actorId: ActorId, sessionId: SessionId, roleId: roleId, worldId: worldId,
                grants: Grants, memoryScope: memoryScope, hasBoundMemoryScope: true, attributionId: originTag);
        }

        internal ActorContext BindMemoryScope(AgentMemoryScope scope)
        {
            AssertTrusted();
            return new ActorContext(actorId: ActorId, sessionId: SessionId, roleId: RoleId, worldId: WorldId,
                grants: Grants, memoryScope: scope, hasBoundMemoryScope: true, attributionId: _attributionId);
        }

        /// <summary>Creates a copy whose grants are intersected with a narrower set.</summary>
        public ActorContext NarrowGrants(ActorGrantSet restriction)
        {
            AssertTrusted();
            ActorGrantSet narrowed = _grants.NarrowTo(restriction: restriction);
            return new ActorContext(actorId: ActorId, sessionId: SessionId, roleId: RoleId, worldId: WorldId,
                grants: narrowed, memoryScope: MemoryScope, hasBoundMemoryScope: HasBoundMemoryScope,
                attributionId: _attributionId);
        }

        internal static ActorContext IssueRestricted(
            string actorId,
            string sessionId,
            string roleId,
            string worldId,
            ActorGrantSet grants,
            AgentMemoryScope memoryScope)
        {
            if (grants == null) throw new ArgumentNullException(paramName: nameof(grants));

            if (grants.IsUnrestricted)
                throw new InvalidOperationException(
                    message: "Unrestricted actor contexts require a host composition capability.");

            return new ActorContext(actorId: actorId, sessionId: sessionId, roleId: roleId, worldId: worldId,
                grants: grants, memoryScope: memoryScope);
        }

        internal static ActorContext IssueForComposition(
            object issuanceCapability,
            string actorId,
            string sessionId,
            string roleId,
            string worldId,
            AgentMemoryScope memoryScope)
        {
            ActorIdentityComposition.AssertIssuanceCapability(issuanceCapability: issuanceCapability);
            return new ActorContext(
                actorId: actorId,
                sessionId: sessionId,
                roleId: roleId,
                worldId: worldId,
                grants: ActorGrantSet.Unrestricted,
                memoryScope: memoryScope);
        }

        internal void AssertTrusted()
        {
            if (!_trusted)
                throw new InvalidOperationException(message: "Actor context was not issued by an identity provider.");
        }

        private static string RequireId(string value, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(value: value))
                throw new ArgumentException(message: "Actor and session identifiers must be non-empty strings.",
                    paramName: parameterName);

            return value.Trim();
        }
    }
}
