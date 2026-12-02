using System;
using System.Collections.Generic;
using CoreAI.Authority;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>Optional world context and change references for sub-agent hand-offs.</summary>
    public interface ISubAgentWorldHistory
    {
        /// <summary>
        /// The reason a previously resolved provider cannot serve this world. Forward this property when wrapping
        /// a provider that represents an admitted world.
        /// </summary>
        string WorldHistoryNotice => "";

        /// <summary>The admitted world ID, or null for an unbound provider. Forward through provider wrappers.</summary>
        string BoundWorldId => null;

        /// <summary>A recent changes block for a fresh copy's user message, or an empty string.</summary>
        string GetStartContext();

        /// <summary>Reads startup context for a request whose world may have changed after provider resolution.</summary>
        string GetStartContext(ActorContext? actor) => GetStartContext();

        /// <summary>Changes made by this member during the given run, in display order.</summary>
        IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId);

        /// <summary>Tracks IDs committed during a run, independently of history retention.</summary>
        ISubAgentWorldChangeRun TrackRun(AgentSessionMember member, string traceId) => null;
    }

    /// <summary>A per-run receipt that can be read independently of the world history list.</summary>
    public interface ISubAgentWorldChangeRun : IDisposable
    {
        /// <summary>The reason the run history can no longer be read.</summary>
        string WorldHistoryNotice => "";

        IReadOnlyList<SubAgentWorldChange> GetChanges();

        /// <summary>Number of observed or still-running mutations beyond the receipt's storage limit.</summary>
        long ChangesOmitted => 0;

        /// <summary>True when the recorder had no room for another concurrent receipt.</summary>
        bool CaptureUnavailable => false;
    }

    /// <summary>A reference to one recorded change and its one-line summary.</summary>
    public readonly struct SubAgentWorldChange
    {
        public SubAgentWorldChange(long id, string summary, string status = null, bool? observedWrites = null,
            bool expired = false)
            : this(id: id, summary: summary, status: status, observedWrites: observedWrites, expired: expired, origin: null)
        {
        }

        public SubAgentWorldChange(long id, string summary, string status, bool? observedWrites, bool expired, string origin)
        {
            Id = id;
            Summary = summary ?? "";
            Status = status;
            ObservedWrites = observedWrites;
            Expired = expired;
            Origin = origin;
        }

        public long Id { get; }
        public string Summary { get; }
        public string Status { get; }
        public bool? ObservedWrites { get; }
        public bool Expired { get; }
        public string Origin { get; }
    }
}
