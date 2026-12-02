using System;
using System.Threading;

namespace CoreAI.Ai
{
    /// <summary>
    /// Who owns a piece of agent work: the conversation (the session key orchestrator mode files the conversation
    /// under) and the path of the sub-agent inside it (<c>agent-1/agent-3</c>; empty for the chat agent itself).
    /// One notion shared by everything that reports back to an agent later: a sub-agent's completion goes to the
    /// owner one level up, and a background job started by a tool call belongs to the owner of that call
    /// (<see cref="AgentOwnerContext.Current"/>).
    /// </summary>
    public readonly struct AgentOwnerId : IEquatable<AgentOwnerId>
    {
        /// <summary>Separator of <see cref="MemberPath"/>.</summary>
        public const char PathSeparator = '/';

        /// <summary>Creates an owner id.</summary>
        public AgentOwnerId(string conversationKey, string memberPath = "")
        {
            ConversationKey = conversationKey?.Trim() ?? "";
            MemberPath = memberPath?.Trim().Trim(PathSeparator) ?? "";
        }

        /// <summary>The conversation (orchestrator session key).</summary>
        public string ConversationKey { get; }

        /// <summary>The sub-agent path inside the conversation; empty for the chat agent.</summary>
        public string MemberPath { get; }

        /// <summary>True for the chat agent of the conversation.</summary>
        public bool IsLead => string.IsNullOrEmpty(value: MemberPath);

        /// <summary>Levels below the chat agent: 0 for it, 1 for its sub-agents, 2 for theirs.</summary>
        public int Depth
        {
            get
            {
                if (IsLead) return 0;

                int depth = 1;
                foreach (char c in MemberPath)
                    if (c == PathSeparator)
                        depth++;

                return depth;
            }
        }

        /// <summary>The last name of <see cref="MemberPath"/>; empty for the chat agent.</summary>
        public string MemberName
        {
            get
            {
                if (IsLead) return "";

                int slash = MemberPath.LastIndexOf(value: PathSeparator);
                return slash < 0 ? MemberPath : MemberPath.Substring(startIndex: slash + 1);
            }
        }

        /// <summary>The owner one level up (the chat agent stays the chat agent).</summary>
        public AgentOwnerId Parent
        {
            get
            {
                if (IsLead) return this;

                int slash = MemberPath.LastIndexOf(value: PathSeparator);
                return new AgentOwnerId(conversationKey: ConversationKey,
                    memberPath: slash < 0 ? "" : MemberPath.Substring(startIndex: 0, length: slash));
            }
        }

        /// <summary>The owner of a child named <paramref name="memberName"/> of this owner.</summary>
        public AgentOwnerId Child(string memberName)
        {
            string name = memberName?.Trim() ?? "";
            return new AgentOwnerId(conversationKey: ConversationKey,
                memberPath: IsLead ? name : MemberPath + PathSeparator + name);
        }

        /// <inheritdoc />
        public bool Equals(AgentOwnerId other)
        {
            return string.Equals(a: ConversationKey, b: other.ConversationKey, comparisonType: StringComparison.Ordinal) &&
                   string.Equals(a: MemberPath, b: other.MemberPath, comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc />
        public override bool Equals(object obj)
        {
            return obj is AgentOwnerId other && Equals(other: other);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return StringComparer.Ordinal.GetHashCode(obj: ConversationKey ?? "") * 397 ^
                   StringComparer.OrdinalIgnoreCase.GetHashCode(obj: MemberPath ?? "");
        }

        /// <summary><c>conversation</c> for the chat agent, <c>conversation#agent-1/agent-3</c> for a sub-agent.</summary>
        public override string ToString()
        {
            return IsLead ? ConversationKey : ConversationKey + "#" + MemberPath;
        }
    }

    /// <summary>
    /// The owner of the work running in the current execution flow: set for the flow of each sub-agent step, so a
    /// tool body (a background job, a world edit) knows which sub-agent called it. Empty in the chat agent's own flow,
    /// where the owner is the request's conversation.
    /// </summary>
    public static class AgentOwnerContext
    {
        private static readonly AsyncLocal<AgentOwnerId?> CurrentOwner = new();

        /// <summary>The owner of the running sub-agent step; null outside one.</summary>
        public static AgentOwnerId? Current => CurrentOwner.Value;

        /// <summary>Marks the rest of the flow as <paramref name="owner"/>'s until the returned scope is disposed.</summary>
        public static IDisposable Enter(AgentOwnerId owner)
        {
            AgentOwnerId? previous = CurrentOwner.Value;
            CurrentOwner.Value = owner;
            return new Scope(previous: previous);
        }

        private sealed class Scope : IDisposable
        {
            private readonly AgentOwnerId? _previous;
            private bool _disposed;

            public Scope(AgentOwnerId? previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;

                _disposed = true;
                CurrentOwner.Value = _previous;
            }
        }
    }
}
