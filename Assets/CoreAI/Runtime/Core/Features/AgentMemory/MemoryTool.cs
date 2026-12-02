using System;
using System.ComponentModel;
using Newtonsoft.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// Host-side implementation of agent memory tool operations.
    /// </summary>
    public sealed class MemoryTool
    {
        private readonly IAgentMemoryStore _store;
        private readonly string _roleId;
        private readonly ICoreAISettings _settings;

        public MemoryTool(IAgentMemoryStore store, string roleId, ICoreAISettings settings = null)
        {
            _store = store ?? throw new ArgumentNullException(paramName: nameof(store));
            _roleId = roleId ?? throw new ArgumentNullException(paramName: nameof(roleId));
            _settings = settings;
        }


        public AIFunction CreateAIFunction()
        {
            Func<string, string?, string?, string?, string?, int?, bool, CancellationToken, Task<string>> func =
                ExecuteAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = "memory",
                Description =
                    "Read, write, append, clear, str_replace, insert, delete, or rename persistent memory for agent recall across sessions."
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }


        public async Task<string> ExecuteAsync(
            [Description(description: "Action: read, write, append, clear, str_replace, insert, delete, or rename")]
            string action,
            [Description(
                description:
                "Memory content for write/append/insert, replacement fallback for str_replace/rename, or delete target fallback")]
            string? content = null,
            [Description(description: "Exact text to replace/delete, or section/key label to rename")]
            string? old_text = null,
            [Description(description: "Replacement text for str_replace, or new section/key label for rename")]
            string? new_text = null,
            [Description(description: "For insert: exact anchor text; content is inserted after the anchor's line")]
            string? anchor = null,
            [Description(description: "For insert: 1-based line number to insert before; beyond end appends")]
            int? line = null,
            [Description(
                description: "For str_replace/delete: true edits all exact matches; false edits the first match")]
            bool replace_all = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_settings?.LogToolCalls ?? CoreAISettings.LogToolCalls)
                Log.Instance.Info(message: $"[Tool Call] memory: action={action}", tag: LogTag.Memory);

            string mutationContent = string.IsNullOrEmpty(value: content) ? new_text : content;

            if ((_settings?.LogToolCallArguments ?? CoreAISettings.LogToolCallArguments) && mutationContent != null)
            {
                string preview = mutationContent.Length > 200
                    ? mutationContent.Substring(startIndex: 0, length: 200)
                    : mutationContent;
                Log.Instance.Info(message: $"  content: {preview}", tag: LogTag.Memory);
            }

            if (string.IsNullOrEmpty(value: action))
                return SerializeResult(result: new MemoryResult { Success = false, Error = "Action is required" });

            action = action.Trim().ToLowerInvariant();

            try
            {
                switch (action)
                {
                    case "read":
                        return ReadMemory();

                    case "write":
                        if (string.IsNullOrEmpty(value: mutationContent))
                            return SerializeResult(result: new MemoryResult
                                { Success = false, Error = "content or new_text is required for write action" });

                        return await SaveMutationAsync(action: action, nextMemory: mutationContent,
                                messagePrefix: "Memory saved", cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    case "append":
                        if (string.IsNullOrEmpty(value: mutationContent))
                            return SerializeResult(result: new MemoryResult
                                { Success = false, Error = "content or new_text is required for append action" });

                        return await MutateMemoryAsync(
                                action: action,
                                current =>
                                {
                                    if (MemoryContainsLine(memory: current, content: mutationContent))
                                        return MemoryMutationPlan.NoChange(
                                            message:
                                            $"Content already exists in memory for role: {_roleId}. Continue with your task.");

                                    string next = string.IsNullOrEmpty(value: current)
                                        ? mutationContent
                                        : current + "\n" + mutationContent;
                                    return MemoryMutationPlan.Change(nextMemory: next,
                                        messagePrefix: "Content appended");
                                },
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    case "clear":
                        return await ClearMemoryAsync(cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    case "str_replace":
                        return await ExecuteStrReplaceAsync(oldText: old_text, newText: mutationContent,
                                replaceAll: replace_all, cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    case "insert":
                        return await ExecuteInsertAsync(content: mutationContent, anchor: anchor, line: line,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    case "delete":
                        return await ExecuteDeleteAsync(target: old_text ?? mutationContent, deleteAll: replace_all,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    case "rename":
                        return await ExecuteRenameAsync(oldLabel: old_text, newLabel: mutationContent,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);

                    default:
                        return SerializeResult(result: new MemoryResult
                        {
                            Success = false,
                            Error =
                                $"Unknown action: '{action}'. Valid actions: read, write, append, clear, str_replace, insert, delete, rename"
                        });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                    Log.Instance.Error(message: $"[Tool Call] memory: FAILED - {ex.Message}", tag: LogTag.Memory);

                return SerializeResult(result: new MemoryResult
                {
                    Success = false,
                    Error = $"Memory operation failed: {ex.Message}"
                });
            }
        }

        private string ReadMemory()
        {
            if (!TryLoadMemory(memory: out string current, state: out AgentMemoryState state))
                // WHY: the document exists but cannot be read. Answering "memory is empty" would hand the
                // model emptiness as a fact, and it would overwrite what it never saw.
                return SerializeResult(result: new MemoryResult
                {
                    Success = false,
                    Error = new AgentMemoryLoadException(roleId: _roleId).Message
                });

            int latestVersion = 0;
            AgentMemoryVersionSnapshot[] versions = state?.Versions;
            if (versions != null)
                for (int i = 0; i < versions.Length; i++)
                    if (versions[i] != null && versions[i].Version > latestVersion)
                        latestVersion = versions[i].Version;

            if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                Log.Instance.Info(message: $"[Tool Call] memory: SUCCESS - Memory read for {_roleId}",
                    tag: LogTag.Memory);

            return SerializeResult(result: new MemoryResult
            {
                Success = true,
                Message = string.IsNullOrEmpty(value: current)
                    ? $"DONE: Memory is empty for {_roleId}."
                    : $"DONE: Memory read for {_roleId}.",
                Version = latestVersion,
                MemoryLength = current.Length,
                Memory = current
            });
        }

        private Task<string> ExecuteStrReplaceAsync(string oldText, string newText, bool replaceAll,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(value: oldText))
                return Task.FromResult(result: SerializeResult(result: new MemoryResult
                    { Success = false, Error = "old_text is required for str_replace action" }));

            if (newText == null)
                return Task.FromResult(result: SerializeResult(result: new MemoryResult
                    { Success = false, Error = "new_text or content is required for str_replace action" }));

            return MutateMemoryAsync(
                action: "str_replace",
                current =>
                {
                    if (!current.Contains(value: oldText, comparisonType: StringComparison.Ordinal))
                        return MemoryMutationPlan.Fail(error: "old_text was not found in memory");

                    string next = replaceAll
                        ? current.Replace(oldValue: oldText, newValue: newText)
                        : ReplaceFirst(value: current, oldText: oldText, newText: newText);
                    return MemoryMutationPlan.Change(nextMemory: next,
                        messagePrefix: replaceAll ? "Replaced all exact matches" : "Replaced first exact match");
                },
                cancellationToken: cancellationToken);
        }

        private Task<string> ExecuteInsertAsync(string content, string anchor, int? line,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(value: content))
                return Task.FromResult(result: SerializeResult(result: new MemoryResult
                    { Success = false, Error = "Content is required for insert action" }));

            return MutateMemoryAsync(
                action: "insert",
                current =>
                {
                    if (!TryInsert(current: current, content: content, anchor: anchor, line: line,
                            next: out string next, error: out string error))
                        return MemoryMutationPlan.Fail(error: error);

                    return MemoryMutationPlan.Change(nextMemory: next,
                        messagePrefix: line.HasValue ? $"Inserted before line {line.Value}" : "Inserted content");
                },
                cancellationToken: cancellationToken);
        }

        private Task<string> ExecuteDeleteAsync(string target, bool deleteAll, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(value: target))
                return Task.FromResult(result: SerializeResult(result: new MemoryResult
                    { Success = false, Error = "old_text or content is required for delete action" }));

            return MutateMemoryAsync(
                action: "delete",
                current =>
                {
                    if (!current.Contains(value: target, comparisonType: StringComparison.Ordinal))
                        return MemoryMutationPlan.Fail(error: "Delete target was not found in memory");

                    string next = deleteAll
                        ? current.Replace(oldValue: target, newValue: "")
                        : ReplaceFirst(value: current, oldText: target, newText: "");
                    return MemoryMutationPlan.Change(nextMemory: next,
                        messagePrefix: deleteAll ? "Deleted all exact matches" : "Deleted first exact match");
                },
                cancellationToken: cancellationToken);
        }

        private Task<string> ExecuteRenameAsync(string oldLabel, string newLabel,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(value: oldLabel))
                return Task.FromResult(result: SerializeResult(result: new MemoryResult
                    { Success = false, Error = "old_text is required for rename action" }));

            if (string.IsNullOrEmpty(value: newLabel))
                return Task.FromResult(result: SerializeResult(result: new MemoryResult
                    { Success = false, Error = "new_text or content is required for rename action" }));

            return MutateMemoryAsync(
                action: "rename",
                current =>
                {
                    if (!TryRenameLabel(current: current, oldLabel: oldLabel.Trim(), newLabel: newLabel.Trim(),
                            next: out string next))
                        return MemoryMutationPlan.Fail(error: "Rename label was not found in memory");

                    return MemoryMutationPlan.Change(nextMemory: next,
                        messagePrefix: $"Renamed label '{oldLabel.Trim()}' to '{newLabel.Trim()}'");
                },
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// True when <paramref name="content"/> already exists as a whole trimmed line in the memory
        /// document. Replaces a former case-insensitive substring check that silently dropped a short fact
        /// which happened to be a substring of unrelated existing text (e.g. "apple" inside "pineapples").
        /// </summary>
        private static bool MemoryContainsLine(string memory, string content)
        {
            if (string.IsNullOrEmpty(value: memory) || string.IsNullOrEmpty(value: content)) return false;

            string target = content.Trim();
            foreach (string line in memory.Split(separator: '\n'))
                if (string.Equals(a: line.Trim(), b: target, comparisonType: StringComparison.Ordinal))
                    return true;

            return false;
        }

        private Task<string> SaveMutationAsync(string action, string nextMemory, string messagePrefix,
            CancellationToken cancellationToken)
        {
            return MutateMemoryAsync(action: action,
                _ => MemoryMutationPlan.Change(nextMemory: nextMemory, messagePrefix: messagePrefix),
                cancellationToken: cancellationToken);
        }

        private async Task<string> MutateMemoryAsync(string action, Func<string, MemoryMutationPlan> planner,
            CancellationToken cancellationToken)
        {
            // WHY: the mutator only CHANGES the state and describes the outcome. The "saved" answer is
            // assembled below, once MutateAsync has returned - that is, once the store has by its own
            // contract written the result (IAtomicAgentMemoryStore: "persists the result before releasing
            // the lock"). Both the SUCCESS log and the answer used to be produced inside the mutator -
            // BEFORE the write - so a disk failure swallowed by the store changed nothing: the model and
            // the learner saw that the teacher had remembered, while the disk held nothing.
            MutationOutcome outcome = await _store.MutateAsync(
                    roleId: _roleId,
                    state =>
                    {
                        string previous = state.Memory ?? "";
                        MemoryMutationPlan plan = planner(arg: previous);
                        if (!plan.Success) return MutationOutcome.Failed(error: plan.Error);

                        if (!plan.Changed)
                            return MutationOutcome.Unchanged(message: plan.Message, memoryLength: previous.Length);

                        state.Memory = plan.NextMemory ?? "";
                        AgentMemoryVersionSnapshot snapshot = state.RecordVersion(action: action,
                            contentAfter: state.Memory,
                            note: CreateMutationNote(previous: previous, next: state.Memory));
                        return MutationOutcome.Saved(messagePrefix: plan.MessagePrefix, version: snapshot.Version,
                            memoryLength: state.Memory.Length);
                    },
                    cancellationToken: cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);

            if (!outcome.Success)
                return SerializeResult(result: new MemoryResult { Success = false, Error = outcome.Error });

            if (!outcome.Changed)
                return SerializeResult(result: new MemoryResult
                {
                    Success = true,
                    Message = outcome.Message,
                    MemoryLength = outcome.MemoryLength
                });

            if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                Log.Instance.Info(message: $"[Tool Call] memory: SUCCESS - {outcome.Message} for {_roleId}",
                    tag: LogTag.Memory);

            return SerializeResult(result: new MemoryResult
            {
                Success = true,
                Message = $"DONE: {outcome.Message} for {_roleId}.",
                Version = outcome.Version,
                MemoryLength = outcome.MemoryLength
            });
        }

        /// <summary>The mutation outcome as the mutator sees it; it becomes the tool answer after the write.</summary>
        private readonly struct MutationOutcome
        {
            private MutationOutcome(bool success, bool changed, string message, string error, int version,
                int memoryLength)
            {
                Success = success;
                Changed = changed;
                Message = message;
                Error = error;
                Version = version;
                MemoryLength = memoryLength;
            }

            public bool Success { get; }
            public bool Changed { get; }
            public string Message { get; }
            public string Error { get; }
            public int Version { get; }
            public int MemoryLength { get; }

            public static MutationOutcome Failed(string error)
            {
                return new MutationOutcome(success: false, changed: false, message: null, error: error, version: 0,
                    memoryLength: 0);
            }

            public static MutationOutcome Unchanged(string message, int memoryLength)
            {
                return new MutationOutcome(success: true, changed: false, message: message, error: null, version: 0,
                    memoryLength: memoryLength);
            }

            public static MutationOutcome Saved(string messagePrefix, int version, int memoryLength)
            {
                return new MutationOutcome(success: true, changed: true, message: messagePrefix, error: null,
                    version: version, memoryLength: memoryLength);
            }
        }

        private sealed class MemoryMutationPlan
        {
            private MemoryMutationPlan(bool success, bool changed, string nextMemory, string messagePrefix,
                string message, string error)
            {
                Success = success;
                Changed = changed;
                NextMemory = nextMemory;
                MessagePrefix = messagePrefix;
                Message = message;
                Error = error;
            }

            public bool Success { get; }
            public bool Changed { get; }
            public string NextMemory { get; }
            public string MessagePrefix { get; }
            public string Message { get; }
            public string Error { get; }

            public static MemoryMutationPlan Change(string nextMemory, string messagePrefix)
            {
                return new MemoryMutationPlan(success: true, changed: true, nextMemory: nextMemory,
                    messagePrefix: messagePrefix, message: null, error: null);
            }

            public static MemoryMutationPlan NoChange(string message)
            {
                return new MemoryMutationPlan(success: true, changed: false, nextMemory: null, messagePrefix: null,
                    message: message, error: null);
            }

            public static MemoryMutationPlan Fail(string error)
            {
                return new MemoryMutationPlan(success: false, changed: false, nextMemory: null, messagePrefix: null,
                    message: null, error: error);
            }
        }

        private Task<string> ClearMemoryAsync(CancellationToken cancellationToken)
        {
            return MutateMemoryAsync(
                action: "clear",
                current => string.IsNullOrEmpty(value: current)
                    ? MemoryMutationPlan.NoChange(message: $"Memory is already empty for role: {_roleId}.")
                    : MemoryMutationPlan.Change(nextMemory: "", messagePrefix: "Memory cleared"),
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Reads the role's document. <c>false</c> means the document exists but could not be read: a
        /// store able to tell the two apart (<see cref="IAgentMemoryLoadDiagnostics"/>) reported
        /// <see cref="AgentMemoryLoadStatus.Failed"/>. A missing document is simply empty memory.
        /// </summary>
        private bool TryLoadMemory(out string memory, out AgentMemoryState state)
        {
            if (_store is IAgentMemoryLoadDiagnostics diagnostics)
            {
                if (diagnostics.TryLoadDetailed(roleId: _roleId, state: out state) == AgentMemoryLoadStatus.Failed)
                {
                    memory = "";
                    return false;
                }
            }
            else if (!_store.TryLoad(roleId: _roleId, state: out state))
            {
                state = null;
            }

            state ??= new AgentMemoryState();
            memory = state.Memory ?? "";
            return true;
        }

        private static string ReplaceFirst(string value, string oldText, string newText)
        {
            int index = value.IndexOf(value: oldText, comparisonType: StringComparison.Ordinal);
            return index < 0
                ? value
                : value.Substring(startIndex: 0, length: index) + newText +
                  value.Substring(startIndex: index + oldText.Length);
        }

        private static bool TryInsert(string current, string content, string anchor, int? line, out string next,
            out string error)
        {
            next = current ?? "";
            error = null;

            if (line.HasValue)
            {
                if (line.Value <= 0)
                {
                    error = "line must be a 1-based positive line number";
                    return false;
                }

                next = InsertBeforeLine(current: next, content: content, oneBasedLine: line.Value);
                return true;
            }

            if (!string.IsNullOrEmpty(value: anchor))
            {
                int anchorIndex = next.IndexOf(value: anchor, comparisonType: StringComparison.Ordinal);
                if (anchorIndex < 0)
                {
                    error = "anchor was not found in memory";
                    return false;
                }

                int lineEnd = next.IndexOf(value: '\n', startIndex: anchorIndex);
                if (lineEnd < 0)
                {
                    next = AppendWithNewLine(current: next, content: content);
                    return true;
                }

                string block = content.EndsWith(value: "\n", comparisonType: StringComparison.Ordinal)
                    ? content
                    : content + "\n";
                next = next.Insert(startIndex: lineEnd + 1, value: block);
                return true;
            }

            next = AppendWithNewLine(current: next, content: content);
            return true;
        }

        private static string InsertBeforeLine(string current, string content, int oneBasedLine)
        {
            if (string.IsNullOrEmpty(value: current)) return content;

            int targetIndex = oneBasedLine - 1;
            int currentLine = 0;
            int position = 0;
            while (currentLine < targetIndex && position < current.Length)
            {
                int nextBreak = current.IndexOf(value: '\n', startIndex: position);
                if (nextBreak < 0) return AppendWithNewLine(current: current, content: content);

                position = nextBreak + 1;
                currentLine++;
            }

            string block = content.EndsWith(value: "\n", comparisonType: StringComparison.Ordinal)
                ? content
                : content + "\n";
            return current.Insert(startIndex: position, value: block);
        }

        private static string AppendWithNewLine(string current, string content)
        {
            if (string.IsNullOrEmpty(value: current)) return content;

            return current.EndsWith(value: "\n", comparisonType: StringComparison.Ordinal)
                ? current + content
                : current + "\n" + content;
        }

        private static bool TryRenameLabel(string current, string oldLabel, string newLabel, out string next)
        {
            next = current ?? "";
            string[] lines = next.Split(separator: '\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string suffix = "";
                if (line.EndsWith(value: "\r", comparisonType: StringComparison.Ordinal))
                {
                    line = line.Substring(startIndex: 0, length: line.Length - 1);
                    suffix = "\r";
                }

                int labelStart = FindLabelStart(line: line);
                if (labelStart < 0 ||
                    line.Length < labelStart + oldLabel.Length + 1 ||
                    !string.Equals(a: line.Substring(startIndex: labelStart, length: oldLabel.Length), b: oldLabel,
                        comparisonType: StringComparison.Ordinal) ||
                    line[index: labelStart + oldLabel.Length] != ':')
                    continue;

                lines[i] = line.Substring(startIndex: 0, length: labelStart) + newLabel +
                           line.Substring(startIndex: labelStart + oldLabel.Length) + suffix;
                next = string.Join(separator: "\n", value: lines);
                return true;
            }

            return false;
        }

        private static int FindLabelStart(string line)
        {
            int index = 0;
            while (index < line.Length && char.IsWhiteSpace(c: line[index: index])) index++;

            int hashStart = index;
            while (index < line.Length && line[index: index] == '#') index++;

            if (index > hashStart)
                while (index < line.Length && line[index: index] == ' ')
                    index++;

            return index < line.Length ? index : -1;
        }

        private static string CreateMutationNote(string previous, string next)
        {
            int before = previous?.Length ?? 0;
            int after = next?.Length ?? 0;
            int delta = after - before;
            return $"chars {before}->{after} ({(delta >= 0 ? "+" : "")}{delta})";
        }

        private static readonly JsonSerializerSettings WithoutNulls = new()
        {
            NullValueHandling = NullValueHandling.Ignore
        };

        // WHY without nulls: "Error":null and "Memory":null on every call were noise a small model reasoned over.
        private static string SerializeResult(MemoryResult result)
        {
            return JsonConvert.SerializeObject(value: result, settings: WithoutNulls);
        }


        public sealed class MemoryResult
        {
            public bool Success { get; set; }
            public string Message { get; set; }
            public string Error { get; set; }
            public int Version { get; set; }
            public int MemoryLength { get; set; }
            public string Memory { get; set; }
        }
    }
}
