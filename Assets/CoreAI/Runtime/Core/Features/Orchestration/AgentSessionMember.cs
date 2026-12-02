using System;
using System.Collections.Generic;
using CoreAI.Authority;
using CoreAI.Ai.SubAgents;

namespace CoreAI.Ai
{
    /// <summary>
    /// Who an agent turn belongs to: the agent session (one conversation, whatever chat views show it) and the member
    /// path inside it, empty for the session's lead and one name per level for a sub-agent (<c>["A"]</c>, nested
    /// <c>["A", "A1"]</c>). Background tool jobs are owned by it (<c>ToolJobRegistry</c>): a job's completion goes to
    /// its owner only, and a member that is not running hears of it on its next turn while its parent is told that a
    /// result waits. Immutable; equality is by session key and the exact path.
    /// </summary>
    public sealed class AgentSessionMember : IEquatable<AgentSessionMember>
    {
        private static readonly string[] NoPath = Array.Empty<string>();
        private readonly string[] _path;

        /// <param name="sessionKey">The agent session (conversation); empty means the default session.</param>
        /// <param name="memberPath">Names from the lead down to this member; null or empty for the lead.</param>
        public AgentSessionMember(string sessionKey, IReadOnlyList<string> memberPath = null)
        {
            SessionKey = (sessionKey ?? "").Trim();
            if (memberPath == null || memberPath.Count == 0)
            {
                _path = NoPath;
            }
            else
            {
                List<string> names = new(capacity: memberPath.Count);
                foreach (string name in memberPath)
                {
                    string trimmed = (name ?? "").Trim();
                    if (trimmed.Length > 0) names.Add(item: trimmed);
                }

                _path = names.ToArray();
            }

            Key = SessionKey + "|" + string.Join(separator: "/", value: _path);
        }

        /// <summary>The agent session.</summary>
        public string SessionKey { get; }

        /// <summary>The trace of the turn supplying this tool caller; empty for a member identity alone.</summary>
        public string TraceId { get; internal set; } = "";

        /// <summary>The trusted request actor, including its world. Excluded from member equality.</summary>
        public ActorContext? ActorContext { get; internal set; }

        internal SubAgentWorldHistoryRoutes.Binding WorldHistory { get; set; }

        /// <summary>Names from the lead down to this member; empty for the lead.</summary>
        public IReadOnlyList<string> MemberPath => _path;

        /// <summary>True for the session's lead agent.</summary>
        public bool IsLead => _path.Length == 0;

        /// <summary>A stable string form: <c>session|A/A1</c>.</summary>
        public string Key { get; }

        /// <summary>The member one level up; null for the lead.</summary>
        public AgentSessionMember Parent
        {
            get
            {
                if (_path.Length == 0) return null;

                string[] parent = new string[_path.Length - 1];
                Array.Copy(sourceArray: _path, destinationArray: parent, length: parent.Length);
                return new AgentSessionMember(sessionKey: SessionKey, memberPath: parent);
            }
        }

        /// <summary>A sub-agent of this member named <paramref name="name"/>.</summary>
        public AgentSessionMember Child(string name)
        {
            string[] child = new string[_path.Length + 1];
            Array.Copy(sourceArray: _path, destinationArray: child, length: _path.Length);
            child[_path.Length] = name ?? "";
            return new AgentSessionMember(sessionKey: SessionKey, memberPath: child);
        }

        /// <summary>The member's own name: the last path element, or <c>lead</c>.</summary>
        public string Name => _path.Length == 0 ? "lead" : _path[_path.Length - 1];

        /// <inheritdoc />
        public bool Equals(AgentSessionMember other)
        {
            return other != null && string.Equals(a: Key, b: other.Key, comparisonType: StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public override bool Equals(object obj)
        {
            return obj is AgentSessionMember other && Equals(other: other);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return StringComparer.Ordinal.GetHashCode(obj: Key);
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return Key;
        }
    }
}
