using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.ChatOverlay
{
    /// <summary>Optional host storage for the player's explicit chat role. Empty uses the configured default.</summary>
    public interface IPlayerChatRoleStore
    {
        string ReadPlayerChatRole();

        /// <summary>Returns the persistence error, or an empty string on success.</summary>
        string SavePlayerChatRole(string roleId);
    }

    /// <summary>Which agent role answers the in-world chat; <c>/agent</c> switches it.</summary>
    public interface IChatAgentSelector
    {
        /// <summary>The role that answers the next message.</summary>
        string ActiveRoleId { get; }

        /// <summary>Roles <see cref="TrySelect"/> accepts; empty means any non-empty role id.</summary>
        IReadOnlyList<string> AvailableRoles { get; }

        /// <summary>Raised with the new role after a successful switch.</summary>
        event Action<string> ActiveRoleChanged;

        /// <summary>
        /// Switches to <paramref name="roleId"/>, matched without regard to case against
        /// <see cref="AvailableRoles"/>; <paramref name="selectedRoleId"/> is the role as it is spelled there.
        /// </summary>
        bool TrySelect(string roleId, out string selectedRoleId);
    }

    /// <summary>Default <see cref="IChatAgentSelector"/> over a role list the host supplies.</summary>
    public sealed class ChatAgentSelector : IChatAgentSelector
    {
        private readonly Func<IReadOnlyList<string>> _availableRoles;
        private readonly Func<string> _defaultRoleId;
        private string _activeRoleId;
        private string _pendingMigrationNotice;
        private IPlayerChatRoleStore _roleStore;
        private bool _roleRestored;
        private string _unavailableConfiguredRole;
        private string _configuredFallback;

        internal void UseConfiguredFallback(string roleId)
        {
            _unavailableConfiguredRole = (_defaultRoleId() ?? "").Trim();
            _configuredFallback = roleId;
        }

        /// <summary>Optional storage shared with other chat surfaces. Changing it re-reads the stored selection.</summary>
        public IPlayerChatRoleStore RoleStore
        {
            get => _roleStore;
            set
            {
                if (ReferenceEquals(objA: _roleStore, objB: value)) return;
                _roleStore = value;
                _roleRestored = false;
            }
        }

        internal void RememberMigrationNotice(string notice) => _pendingMigrationNotice = notice;
        internal string MigrationNotice => _pendingMigrationNotice ?? "";

        internal string TakeMigrationNotice()
        {
            string notice = _pendingMigrationNotice ?? "";
            _pendingMigrationNotice = null;
            return notice;
        }

        /// <summary>
        /// Creates a selector starting at <paramref name="initialRoleId"/>. <paramref name="availableRoles"/> is
        /// read on every call so roles registered later appear; null accepts any role id.
        /// </summary>
        public ChatAgentSelector(string initialRoleId, Func<IReadOnlyList<string>> availableRoles = null)
        {
            if (string.IsNullOrWhiteSpace(value: initialRoleId))
                throw new ArgumentException(message: "The chat needs an initial agent role.",
                    paramName: nameof(initialRoleId));

            string configuredRole = initialRoleId.Trim();
            _defaultRoleId = () => configuredRole;
            _availableRoles = availableRoles;
        }

        /// <summary>
        /// Creates a selector that answers with <paramref name="defaultRoleId"/>, read on every call (such as
        /// <see cref="CoreAI.Ai.DefaultChatRole.For"/>), until the player picks a role.
        /// </summary>
        public ChatAgentSelector(Func<string> defaultRoleId, Func<IReadOnlyList<string>> availableRoles = null)
        {
            _defaultRoleId = defaultRoleId ?? throw new ArgumentNullException(paramName: nameof(defaultRoleId));
            _availableRoles = availableRoles;
        }

        /// <inheritdoc />
        public event Action<string> ActiveRoleChanged;

        /// <inheritdoc />
        public string ActiveRoleId
        {
            get
            {
                if (!_roleRestored && _roleStore != null)
                {
                    _roleRestored = true;
                    string saved = _roleStore.ReadPlayerChatRole();
                    _activeRoleId = string.IsNullOrWhiteSpace(value: saved) ? null : saved;
                }
                string role = _activeRoleId;
                string fallback = (_defaultRoleId() ?? "").Trim();
                if (fallback == _unavailableConfiguredRole) fallback = _configuredFallback;
                if (role == null) return fallback;
                IReadOnlyList<string> offered = AvailableRoles;
                if (offered.Count == 0 || role.Length == 0) return role;
                foreach (string candidate in offered)
                    if (string.Equals(a: candidate, b: role, comparisonType: StringComparison.OrdinalIgnoreCase)) return candidate;

                _activeRoleId = null;
                _roleStore?.SavePlayerChatRole(roleId: "");
                RememberMigrationNotice(notice: "The selected chat role '" + role + "' is no longer available. Using " + fallback + ".");
                ActiveRoleChanged?.Invoke(obj: fallback);
                return fallback;
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<string> AvailableRoles => _availableRoles?.Invoke() ?? Array.Empty<string>();

        /// <inheritdoc />
        public bool TrySelect(string roleId, out string selectedRoleId)
        {
            selectedRoleId = "";
            string wanted = (roleId ?? "").Trim();
            if (wanted.Length == 0) return false;

            IReadOnlyList<string> available = AvailableRoles;
            if (available.Count == 0)
            {
                selectedRoleId = wanted;
            }
            else
            {
                foreach (string candidate in available)
                    if (string.Equals(a: candidate, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        selectedRoleId = candidate;
                        break;
                    }

                if (selectedRoleId.Length == 0) return false;
            }

            bool changed = !string.Equals(a: ActiveRoleId, b: selectedRoleId,
                comparisonType: StringComparison.Ordinal);
            _activeRoleId = selectedRoleId;
            string error = _roleStore?.SavePlayerChatRole(roleId: selectedRoleId);
            if (!string.IsNullOrWhiteSpace(value: error)) RememberMigrationNotice(notice: error);
            if (changed) ActiveRoleChanged?.Invoke(obj: selectedRoleId);

            return true;
        }
    }

    /// <summary>One model routing profile the player can pick with <c>/model</c>.</summary>
    public readonly struct ChatModelProfile
    {
        private readonly string _id;
        private readonly string _displayName;
        private readonly string _status;

        /// <summary>Creates a profile entry.</summary>
        public ChatModelProfile(string id, string displayName, string status = "")
        {
            _id = id ?? "";
            _displayName = displayName ?? "";
            _status = status ?? "";
        }

        /// <summary>Stable profile id.</summary>
        public string Id => _id ?? "";

        /// <summary>Name shown to the player; falls back to <see cref="Id"/>.</summary>
        public string DisplayName => string.IsNullOrWhiteSpace(value: _displayName) ? Id : _displayName;

        /// <summary>Endpoint state such as <c>Ready</c>; may be empty.</summary>
        public string Status => _status ?? "";
    }

    /// <summary>
    /// Model routing seen by <c>/model</c>: the same per-role profile assignment the Hub Settings page edits.
    /// An empty profile id means automatic routing (the role's configured default).
    /// </summary>
    public interface IChatModelSelector
    {
        /// <summary>False when no routing is configured; <c>/model</c> then says so.</summary>
        bool IsAvailable { get; }

        /// <summary>Profiles the player can choose.</summary>
        IReadOnlyList<ChatModelProfile> GetProfiles();

        /// <summary>The profile assigned to <paramref name="roleId"/>; empty for automatic.</summary>
        string GetProfileForRole(string roleId);

        /// <summary>The effective endpoint name for the next turn of this role.</summary>
        string GetEndpointLabel(string roleId) => GetProfileForRole(roleId: roleId);

        /// <summary>Assigns <paramref name="profileId"/> (empty for automatic) to <paramref name="roleId"/>.</summary>
        bool TryAssign(string roleId, string profileId, out string message);
    }

    /// <summary>Optional discovery and setup actions available to chat surfaces.</summary>
    public interface IChatLocalModelDiscovery
    {
        Task<IReadOnlyList<(string Label, Func<CancellationToken, Task<string>> Use)>> FindAsync(
            CancellationToken cancellationToken);
    }
}
