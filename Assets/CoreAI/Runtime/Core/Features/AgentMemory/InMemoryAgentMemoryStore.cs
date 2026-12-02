using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Process-lifetime backing store for agent memory, flat chat history, and structured transcripts.
    /// It preserves the same contracts as the Unity file store without performing any filesystem I/O.
    /// </summary>
    public sealed class InMemoryAgentMemoryStore : IAgentMemoryStore, IAgentMemoryLoadDiagnostics,
        IAtomicAgentMemoryStore, IConversationTranscriptStore
    {
        private readonly object _gate = new();
        private readonly int _maxChatHistoryMessages;
        private readonly int _maxTranscriptEntries;
        private readonly Dictionary<string, AgentMemoryState> _states = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, long> _coveredChat = new(comparer: StringComparer.Ordinal);
        private long _chatSequence;
        private readonly Dictionary<string, List<ChatMessage>> _chat = new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, List<ConversationEntry>> _transcripts =
            new(comparer: StringComparer.Ordinal);

        /// <summary>Creates an in-memory store with bounded chat and transcript histories.</summary>
        public InMemoryAgentMemoryStore(int maxChatHistoryMessages = 500, int maxTranscriptEntries = 2000)
        {
            _maxChatHistoryMessages = Math.Max(val1: 1, val2: maxChatHistoryMessages);
            _maxTranscriptEntries = Math.Max(val1: 1, val2: maxTranscriptEntries);
        }

        /// <inheritdoc />
        public bool TryLoad(string roleId, out AgentMemoryState state)
        {
            return TryLoadDetailed(roleId: roleId, state: out state) == AgentMemoryLoadStatus.Loaded;
        }

        /// <inheritdoc />
        public AgentMemoryLoadStatus TryLoadDetailed(string roleId, out AgentMemoryState state)
        {
            string key = Key(roleId: roleId);
            lock (_gate)
            {
                if (!_states.TryGetValue(key: key, value: out AgentMemoryState stored))
                {
                    state = null;
                    return AgentMemoryLoadStatus.NotFound;
                }

                state = Clone(state: stored);
                return AgentMemoryLoadStatus.Loaded;
            }
        }

        /// <inheritdoc />
        public void Save(string roleId, AgentMemoryState state)
        {
            lock (_gate)
            {
                _states[key: Key(roleId: roleId)] = Clone(state: state ?? new AgentMemoryState());
            }
        }

        /// <inheritdoc />
        public void Clear(string roleId)
        {
            lock (_gate)
            {
                // WHY: match FileAgentMemoryStore: clearing memory does not erase conversation history.
                _states.Remove(key: Key(roleId: roleId));
            }
        }

        /// <inheritdoc />
        public void ClearChatHistory(string roleId)
        {
            string key = Key(roleId: roleId);
            lock (_gate)
            {
                _chat.Remove(key: key);
                _coveredChat.Remove(key: key);
                _transcripts.Remove(key: key);
            }
        }

        /// <inheritdoc />
        public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
        {
            AppendChatMessage(roleId: roleId, role: role, content: content, coveredThrough: null);
        }

        /// <inheritdoc />
        public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk, long coveredThrough)
        {
            AppendChatMessage(roleId: roleId, role: role, content: content, coveredThrough: (long?)coveredThrough);
        }

        private void AppendChatMessage(string roleId, string role, string content, long? coveredThrough)
        {
            if (string.IsNullOrWhiteSpace(value: content)) return;

            string key = Key(roleId: roleId);
            lock (_gate)
            {
                if (!_chat.TryGetValue(key: key, value: out List<ChatMessage> history))
                {
                    history = new List<ChatMessage>();
                    _chat[key: key] = history;
                }

                history.Add(item: new ChatMessage(role: role ?? "", content: content) { Sequence = ++_chatSequence });
                if (coveredThrough.HasValue &&
                    (!_coveredChat.TryGetValue(key: key, value: out long prior) || prior < coveredThrough.Value))
                    _coveredChat[key: key] = coveredThrough.Value;

                long limit = _coveredChat.TryGetValue(key: key, value: out long covered) ? covered : long.MaxValue;
                int drop = 0;
                while (drop < history.Count - _maxChatHistoryMessages && history[index: drop].Sequence <= limit)
                    drop++;
                if (drop > 0) history.RemoveRange(index: 0, count: drop);
            }
        }

        /// <inheritdoc />
        public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
        {
            lock (_gate)
            {
                if (!_chat.TryGetValue(key: Key(roleId: roleId), value: out List<ChatMessage> history) ||
                    history.Count == 0)
                    return Array.Empty<ChatMessage>();

                int count = maxMessages > 0 ? Math.Min(val1: maxMessages, val2: history.Count) : history.Count;
                ChatMessage[] result = new ChatMessage[count];
                history.CopyTo(index: history.Count - count, array: result, arrayIndex: 0, count: count);
                return result;
            }
        }

        /// <inheritdoc />
        public void AppendTranscriptEntry(string roleId, ConversationEntry entry, bool persistToDisk = true)
        {
            if (entry == null || string.IsNullOrWhiteSpace(value: roleId)) return;

            string key = Key(roleId: roleId);
            lock (_gate)
            {
                if (!_transcripts.TryGetValue(key: key, value: out List<ConversationEntry> transcript))
                {
                    transcript = new List<ConversationEntry>();
                    _transcripts[key: key] = transcript;
                }

                transcript.Add(item: Clone(entry: entry));
                TrimToLatest(values: transcript, cap: _maxTranscriptEntries);
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<ConversationEntry> GetTranscriptEntries(string roleId, int maxEntries)
        {
            lock (_gate)
            {
                if (!_transcripts.TryGetValue(key: Key(roleId: roleId),
                        value: out List<ConversationEntry> transcript) ||
                    transcript.Count == 0)
                    return Array.Empty<ConversationEntry>();

                int count = maxEntries > 0 ? Math.Min(val1: maxEntries, val2: transcript.Count) : transcript.Count;
                List<ConversationEntry> result = new(capacity: count);
                for (int i = transcript.Count - count; i < transcript.Count; i++)
                    result.Add(item: Clone(entry: transcript[index: i]));

                return result;
            }
        }

        /// <inheritdoc />
        public Task<TResult> MutateAsync<TResult>(string roleId, Func<AgentMemoryState, TResult> mutator,
            CancellationToken cancellationToken = default)
        {
            if (mutator == null) throw new ArgumentNullException(paramName: nameof(mutator));

            cancellationToken.ThrowIfCancellationRequested();
            string key = Key(roleId: roleId);
            lock (_gate)
            {
                AgentMemoryState state = _states.TryGetValue(key: key, value: out AgentMemoryState stored)
                    ? Clone(state: stored)
                    : new AgentMemoryState();
                TResult result = mutator(arg: state);
                _states[key: key] = Clone(state: state);
                return Task.FromResult(result: result);
            }
        }

        private static string Key(string roleId)
        {
            return roleId ?? "";
        }

        private static void TrimToLatest<T>(List<T> values, int cap)
        {
            int remove = values.Count - cap;
            if (remove > 0) values.RemoveRange(index: 0, count: remove);
        }

        private static AgentMemoryState Clone(AgentMemoryState state)
        {
            AgentMemoryVersionSnapshot[] versions = null;
            if (state.Versions != null)
            {
                versions = new AgentMemoryVersionSnapshot[state.Versions.Length];
                for (int i = 0; i < state.Versions.Length; i++)
                {
                    AgentMemoryVersionSnapshot version = state.Versions[i];
                    versions[i] = version == null
                        ? null
                        : new AgentMemoryVersionSnapshot
                        {
                            Version = version.Version,
                            Timestamp = version.Timestamp,
                            Action = version.Action,
                            ContentAfter = version.ContentAfter,
                            Note = version.Note
                        };
                }
            }

            return new AgentMemoryState
            {
                LastSystemPrompt = state.LastSystemPrompt,
                Memory = state.Memory,
                SystemPromptMemorySnapshot = state.SystemPromptMemorySnapshot,
                SystemPromptMemoryVersion = state.SystemPromptMemoryVersion,
                MaxMemoryVersions = state.MaxMemoryVersions,
                Versions = versions
            };
        }

        private static ConversationEntry Clone(ConversationEntry entry)
        {
            return new ConversationEntry
            {
                Kind = entry.Kind,
                Key = entry.Key,
                Content = entry.Content,
                CallId = entry.CallId,
                Timestamp = entry.Timestamp
            };
        }
    }
}
