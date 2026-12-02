using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CoreAI.Ai
{
    /// <summary>
    /// Lines the player sends while one turn of the model runs. The chat posts them (<see cref="TryPost"/>) without
    /// touching the running stream or thinking; the tool loop takes them at its next step boundary - after the results
    /// of a tool batch are appended, before the next model request - and appends each one as a user message, in
    /// order (<see cref="TakeForDelivery"/>). A line that arrives while the model gives its final answer makes the loop
    /// run one more round so the model answers it. At the end of the turn the orchestrator records the delivered lines
    /// in the role's history right after the turn's own message and closes the inbox; a turn that ends without an
    /// answer (stopped, failed) also records the lines nobody delivered, so they are not lost and the next turn sees
    /// them. Every member is thread-safe: the chat posts on its thread, the tool loop takes on the provider's.
    /// </summary>
    public sealed class LlmTurnInbox
    {
        private readonly object _gate = new();
        private readonly List<string> _pending = new();
        private readonly List<string> _delivered = new();
        private readonly List<LeadLine> _unacted = new();
        private string _delegateTool;
        private int _remindAfter;
        private int _leadRequests;
        private bool _closed;

        private static readonly Regex Words = new(pattern: @"[\p{L}\p{Nd}]+");
        private static readonly HashSet<string> CommonWords = new(comparer: StringComparer.OrdinalIgnoreCase)
        {
            "add", "also", "and", "build", "can", "could", "create", "for", "make", "please", "the", "then",
            "want", "with", "would", "you"
        };

        internal void ConfigureLead(string delegateTool, int remindAfter)
        {
            lock (_gate)
            {
                _delegateTool = delegateTool;
                _remindAfter = Math.Max(val1: 0, val2: remindAfter);
            }
        }

        internal bool HasDeliveryDue
        {
            get
            {
                lock (_gate)
                {
                    if (_pending.Count > 0) return true;
                    if (_remindAfter <= 0) return false;
                    foreach (LeadLine line in _unacted)
                        if (IsDue(line: line)) return true;
                    return false;
                }
            }
        }

        internal bool TracksToolCalls
        {
            get
            {
                lock (_gate) return _unacted.Count > 0;
            }
        }

        internal void RecordToolCall(string name, string arguments)
        {
            lock (_gate)
            {
                if (_unacted.Count == 0) return;

                string input = name + " " + arguments;
                HashSet<string> words = new(collection: Terms(text: input), comparer: StringComparer.OrdinalIgnoreCase);
                _unacted.RemoveAll(match: line => input.IndexOf(value: line.Id, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.Terms.Length > 0 && line.Terms.All(predicate: words.Contains));
            }
        }

        internal IReadOnlyList<string> TakeForLeadRequest(out string reminder, bool canDelegate = true)
        {
            lock (_gate)
            {
                reminder = "";
                if (_delegateTool != null && !canDelegate) return Array.Empty<string>();

                IReadOnlyList<string> lines = _pending.Count > 0 ? TakeForDelivery() : Array.Empty<string>();
                if (_delegateTool == null) return lines;

                if (_remindAfter > 0 && _unacted.Count > 0)
                {
                    StringBuilder pending = null;
                    foreach (LeadLine line in _unacted)
                    {
                        if (!IsDue(line: line)) continue;

                        pending ??= new StringBuilder();
                        pending.Append(value: '\n').Append(value: line.Id).Append(value: ' ').Append(value: line.Text);
                    }

                    if (pending != null)
                    {
                        reminder = "Queued player requests still awaiting action. " + DelegationInstruction() + pending;
                        _unacted.RemoveAll(match: IsDue);
                    }
                }

                _leadRequests++;
                if (lines.Count == 0) return lines;

                string[] delivered = new string[lines.Count];
                for (int i = 0; i < lines.Count; i++)
                {
                    string text = lines[index: i];
                    string id = "[queued-player-" + (_delivered.Count - lines.Count + i + 1) + "]";
                    if (_remindAfter > 0)
                        _unacted.Add(item: new LeadLine(id: id, text: text, deliveredAt: _leadRequests));

                    delivered[i] = "New player request " + id + " during this turn. " + DelegationInstruction() +
                                   "\nPlayer wrote:\n" + text;
                }

                return delivered;
            }
        }

        private string DelegationInstruction()
        {
            return "If it is independent of your current work, delegate it now with " + _delegateTool +
                   " before continuing. Include its queue ID in the task or tool arguments when acting on it.";
        }

        private bool IsDue(LeadLine line)
        {
            return _leadRequests - line.DeliveredAt + 1 >= _remindAfter;
        }

        private static IEnumerable<string> Terms(string text)
        {
            foreach (Match word in Words.Matches(input: text))
                if (word.Length >= 3 && !CommonWords.Contains(item: word.Value))
                    yield return word.Value;
        }

        private sealed class LeadLine
        {
            internal LeadLine(string id, string text, int deliveredAt)
            {
                Id = id;
                Text = text;
                DeliveredAt = deliveredAt;
                Terms = LlmTurnInbox.Terms(text: text).ToArray();
            }

            internal string Id { get; }
            internal string Text { get; }
            internal int DeliveredAt { get; }
            internal string[] Terms { get; }
        }

        /// <summary>
        /// Adds <paramref name="text"/> (trimmed) for the running turn. False, and nothing added, for a blank line or
        /// once the inbox is closed (the turn is over: the caller sends the line as a turn of its own).
        /// </summary>
        public bool TryPost(string text)
        {
            string line = (text ?? "").Trim();
            if (line.Length == 0) return false;

            lock (_gate)
            {
                if (_closed) return false;

                _pending.Add(item: line);
                return true;
            }
        }

        /// <summary>True once <see cref="Close"/> ran: no line is accepted any more.</summary>
        public bool IsClosed
        {
            get
            {
                lock (_gate)
                {
                    return _closed;
                }
            }
        }

        /// <summary>Lines posted and not yet delivered to the model.</summary>
        public int PendingCount
        {
            get
            {
                lock (_gate)
                {
                    return _pending.Count;
                }
            }
        }

        /// <summary>The lines the model was given, in the order it saw them.</summary>
        public IReadOnlyList<string> Delivered
        {
            get
            {
                lock (_gate)
                {
                    return _delivered.ToArray();
                }
            }
        }

        /// <summary>
        /// Moves every pending line to <see cref="Delivered"/> and returns them in order; empty when none waits. The
        /// tool loop calls it right before a model request and appends each line as a user message.
        /// </summary>
        public IReadOnlyList<string> TakeForDelivery()
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return Array.Empty<string>();

                string[] taken = _pending.ToArray();
                _pending.Clear();
                _delivered.AddRange(collection: taken);
                return taken;
            }
        }

        /// <summary>
        /// Removes and returns the lines nobody delivered (the turn ended first); empty when none. Whoever takes them
        /// owns them: the orchestrator records them in the history of a turn that ended without an answer, the chat
        /// sends them as a new turn after one that answered.
        /// </summary>
        public IReadOnlyList<string> TakeUndelivered()
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return Array.Empty<string>();

                string[] taken = _pending.ToArray();
                _pending.Clear();
                return taken;
            }
        }

        /// <summary>Stops accepting lines; lines already posted stay for <see cref="TakeUndelivered"/>. Idempotent.</summary>
        public void Close()
        {
            lock (_gate)
            {
                _closed = true;
            }
        }
    }
}
