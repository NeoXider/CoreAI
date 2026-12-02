using System;

namespace CoreAI.Ai
{
    /// <summary>
    /// Strongly-typed agent role identifier. Replaces inline string literals like
    /// <c>"SmartChat"</c>/<c>"Agent"</c>: use the built-in statics (<see cref="SmartChat"/> etc.)
    /// or <see cref="RoleId(string)"/> for custom roles. Implicitly convertible to/from
    /// <see cref="string"/>, so it plugs into every existing string-based API
    /// (<c>AgentBuilder</c>, <c>AiTaskRequest.RoleId</c>, <c>CoreAi.AskAsync</c>).
    /// </summary>
    public readonly struct RoleId : IEquatable<RoleId>
    {
        private readonly string _value;

        /// <summary>Creates a role id from a non-empty string.</summary>
        public RoleId(string value)
        {
            if (string.IsNullOrWhiteSpace(value: value))
                throw new ArgumentException(message: "Role id must be a non-empty string.", paramName: nameof(value));

            _value = value;
        }

        /// <summary>Raw string value (empty for <c>default(RoleId)</c>).</summary>
        public string Value => _value ?? string.Empty;

        /// <summary>True when this id was never assigned (<c>default(RoleId)</c>).</summary>
        public bool IsEmpty => string.IsNullOrEmpty(value: _value);

        /// <summary>True when this id matches one of the built-in CoreAI roles.</summary>
        public bool IsBuiltIn => BuiltInAgentRoleIds.IsBuiltIn(roleId: _value);

        /// <summary>Analyzer.</summary>
        public static RoleId Analyzer => new(value: BuiltInAgentRoleIds.Analyzer);

        /// <summary>The universal agent.</summary>
        public static RoleId Agent => new(value: BuiltInAgentRoleIds.Agent);

        /// <summary>Ai npc.</summary>
        public static RoleId AiNpc => new(value: BuiltInAgentRoleIds.AiNpc);

        /// <summary>Plain chat.</summary>
        public static RoleId PlainChat => new(value: BuiltInAgentRoleIds.PlainChat);

        /// <summary>Smart chat.</summary>
        public static RoleId SmartChat => new(value: BuiltInAgentRoleIds.SmartChat);

        public static implicit operator string(RoleId roleId)
        {
            return roleId.Value;
        }

        // Implicit conversions must not throw: a null/empty string maps to default(RoleId)
        // (IsEmpty == true) and is rejected later by the existing role validation.
        public static implicit operator RoleId(string value)
        {
            return string.IsNullOrWhiteSpace(value: value) ? default : new RoleId(value: value);
        }

        public bool Equals(RoleId other)
        {
            return string.Equals(a: Value, b: other.Value, comparisonType: StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is RoleId other && Equals(other: other);
        }

        public override int GetHashCode()
        {
            return StringComparer.Ordinal.GetHashCode(obj: Value);
        }

        public override string ToString()
        {
            return Value;
        }

        public static bool operator ==(RoleId left, RoleId right)
        {
            return left.Equals(other: right);
        }

        public static bool operator !=(RoleId left, RoleId right)
        {
            return !left.Equals(other: right);
        }
    }
}
