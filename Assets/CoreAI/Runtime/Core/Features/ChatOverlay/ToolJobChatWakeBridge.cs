using System;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// Connects a chat to the background job registry. It wakes an idle chat agent when one of its background jobs
    /// finished (<see cref="Ai.ToolJobRegistry.WakeRequested"/>): it starts a host turn for that agent's role, and the turn
    /// receives the waiting notices through its inbox at its first step. Only the lead of a session this chat serves is
    /// woken. A running turn can receive notices in its inbox. If the chat still holds its turn slot when the registry
    /// requests a wake, the registry retries on a later pump while the notice waits. The registry bounds consecutive wakes. It also carries the player's Stop to the registry
    /// (<see cref="StopForPlayer"/>), so Stop ends what the agent does in the background too.
    /// </summary>
    public sealed class ToolJobChatWakeBridge : IDisposable
    {
        /// <summary>The text of the wake turn; the notices themselves follow it.</summary>
        public const string WakeText = "[background jobs finished] Read the notices below, continue the task they belong " +
                                       "to, and tell the player what changed.";

        private readonly Ai.ToolJobRegistry _registry;
        private readonly Func<Ai.AgentSessionMember, string> _roleOf;
        private readonly Func<ChatOverlayHostTurnRequest, bool> _startHostTurn;
        private readonly Func<string, Ai.AgentSessionMember> _ownerOfRole;

        /// <param name="registry">The job registry whose wakes this chat answers.</param>
        /// <param name="roleOf">The role this chat runs <paramref name="registry"/>'s owner as, or null when it is not this chat's.</param>
        /// <param name="startHostTurn">Starts a host turn (<see cref="ChatOverlayController.TryStartHostTurn"/>); false when busy.</param>
        /// <param name="ownerOfRole">The lead agent this chat runs a role as (<see cref="OwnerOfRole"/>); null stops nothing.</param>
        public ToolJobChatWakeBridge(Ai.ToolJobRegistry registry, Func<Ai.AgentSessionMember, string> roleOf,
            Func<ChatOverlayHostTurnRequest, bool> startHostTurn,
            Func<string, Ai.AgentSessionMember> ownerOfRole = null)
        {
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _roleOf = roleOf ?? throw new ArgumentNullException(paramName: nameof(roleOf));
            _startHostTurn = startHostTurn ?? throw new ArgumentNullException(paramName: nameof(startHostTurn));
            _ownerOfRole = ownerOfRole;
            _registry.WakeRequested += OnWakeRequested;
        }

        /// <summary>
        /// The role of an owner whose session key the orchestrator built from the actor's session and the role
        /// (<c>session/role</c>), when that session is <paramref name="sessionId"/>; null otherwise.
        /// </summary>
        public static string RoleOfSession(Ai.AgentSessionMember owner, string sessionId)
        {
            if (owner == null || !owner.IsLead) return null;

            string prefix = (sessionId ?? "") + "/";
            string key = owner.SessionKey;
            return key.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal) && key.Length > prefix.Length
                ? key.Substring(startIndex: prefix.Length)
                : null;
        }

        /// <summary>
        /// The lead agent of role <paramref name="roleId"/> in session <paramref name="sessionId"/>, keyed as the
        /// orchestrator keys a turn without a conversation id; null for an empty role.
        /// </summary>
        public static Ai.AgentSessionMember OwnerOfRole(string sessionId, string roleId)
        {
            string role = (roleId ?? "").Trim();
            return role.Length == 0 ? null : new Ai.AgentSessionMember(sessionKey: (sessionId ?? "") + "/" + role);
        }

        /// <summary>
        /// The player stopped the chat agent of <paramref name="roleId"/>: stops its session's background jobs by the
        /// registry's stop policy (<see cref="Ai.ToolJobRegistry.StopSession"/>) and returns the sentence for the Stopped
        /// line, empty when no job was touched. Set as <see cref="ChatOverlayController.BackgroundWorkStopper"/>.
        /// </summary>
        public string StopForPlayer(string roleId)
        {
            Ai.AgentSessionMember owner = _ownerOfRole?.Invoke(arg: roleId);
            if (owner == null) return "";

            return _registry.StopSession(sessionKey: owner.SessionKey, cause: Ai.ToolJobRegistry.PlayerStopCause)
                .DescribeForPlayer();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _registry.WakeRequested -= OnWakeRequested;
        }

        private void OnWakeRequested(Ai.AgentSessionMember owner)
        {
            if (owner == null || !owner.IsLead) return;

            string role = _roleOf(arg: owner);
            if (string.IsNullOrEmpty(value: role)) return;

            _registry.MarkNextTurnAsWake(owner: owner);
            bool started = _startHostTurn(arg: new ChatOverlayHostTurnRequest
            {
                Text = WakeText,
                RoleId = role,
                Announcement = "A background job finished.",
                ShowAnswer = true
            });
            if (!started) _registry.DeferWakeUntilNextPump(owner: owner);
        }
    }
}
