using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.CodeEditing
{
    public static class CodeEditorLimits
    {
        public const int MaximumDocumentCharacters = 256 * 1024;
        public const int MaximumAnalysisCharacters = 64 * 1024;
        public const int MaximumHighlightCharacters = 512 * 1024;
        public const int MaximumOutputCharacters = 16 * 1024;
        public const int MaximumDiagnostics = 32;
    }

    public readonly struct CodeSelection
    {
        public CodeSelection(int caret, int anchor)
        {
            Caret = caret;
            Anchor = anchor;
        }

        public int Caret { get; }
        public int Anchor { get; }

        public CodeSelection Clamp(int length)
        {
            return new CodeSelection(caret: Math.Max(val1: 0, val2: Math.Min(val1: length, val2: Caret)),
                anchor: Math.Max(val1: 0, val2: Math.Min(val1: length, val2: Anchor)));
        }
    }

    public readonly struct CodeErrorLocation
    {
        public CodeErrorLocation(int? line, int? column, string message)
        {
            Line = line;
            Column = column;
            Message = message ?? "";
        }

        public int? Line { get; }
        public int? Column { get; }
        public string Message { get; }
    }

    public interface ICodeEditorView
    {
        string GetText();
        void SetText(string text);
        void SetCurrentLineMarker(int? line);
        void SetErrorLine(int? line);
        void SetHintLines(IReadOnlyList<int> lines, string hint);
        void ClearHintLines();
        void SetEditable(bool editable);
    }

    public interface ICodeEditorErrorView
    {
        void ShowError(CodeErrorLocation location);
    }

    public interface ICodeLanguageProfile
    {
        string LanguageId { get; }
        string DisplayName { get; }
        string LineCommentToken { get; }
        IReadOnlyList<string> CompletionWords { get; }
        string[] HighlightLines(string[] lines);
        CodeEnterPlan PlanEnter(string text, int selectionStart, int selectionEnd);
    }

    /// <summary>
    /// Optional profile capability: highlights a whole document incrementally, reusing the markup of unchanged
    /// lines. A view prefers it to <see cref="ICodeLanguageProfile.HighlightLines"/>; both return the same markup.
    /// </summary>
    public interface ICodeDocumentHighlighter
    {
        IReadOnlyList<string> HighlightDocument(string text);
    }

    public static class CodeEditorMarkup
    {
        public static string Escape(string text)
        {
            return (text ?? "").Replace(oldValue: "<", newValue: "<\u200B");
        }

        public static string[] EscapeLines(string[] lines)
        {
            string[] result = new string[lines?.Length ?? 0];
            for (int index = 0; index < result.Length; index++) result[index] = Escape(text: lines[index]);
            return result;
        }
    }

    public readonly struct CodeCompletionResult
    {
        public CodeCompletionResult(int replaceStart, string prefix, IReadOnlyList<string> items,
            bool prefixIsCompleteWord = false)
        {
            ReplaceStart = replaceStart;
            Prefix = prefix ?? "";
            Items = items ?? Array.Empty<string>();
            List<CodeCompletionItem> entries = new(capacity: Items.Count);
            foreach (string item in Items)
                if (!string.IsNullOrEmpty(value: item))
                    entries.Add(item: new CodeCompletionItem(label: item, kind: CodeCompletionKind.Text));
            Entries = entries;
            PrefixIsCompleteWord = prefixIsCompleteWord;
            Context = CodeCompletionContextKind.Identifier;
        }

        public CodeCompletionResult(int replaceStart, string prefix, IReadOnlyList<CodeCompletionItem> entries,
            CodeCompletionContextKind context, bool prefixIsCompleteWord = false)
        {
            ReplaceStart = replaceStart;
            Prefix = prefix ?? "";
            Entries = entries ?? Array.Empty<CodeCompletionItem>();
            string[] labels = new string[Entries.Count];
            for (int index = 0; index < labels.Length; index++) labels[index] = Entries[index: index].Label;
            Items = labels;
            PrefixIsCompleteWord = prefixIsCompleteWord;
            Context = context;
        }

        public int ReplaceStart { get; }
        public string Prefix { get; }

        /// <summary>Row labels, best first.</summary>
        public IReadOnlyList<string> Items { get; }

        /// <summary>The rows with kind, detail, insert text and availability, best first.</summary>
        public IReadOnlyList<CodeCompletionItem> Entries { get; }

        /// <summary>True when accepting a row would insert exactly what is already typed.</summary>
        public bool PrefixIsCompleteWord { get; }

        public CodeCompletionContextKind Context { get; }
        public bool HasItems => Entries != null && Entries.Count > 0;
    }

    /// <summary>
    /// Completion for one editor: asks the profile's <see cref="ICodeCompletionProvider"/> (or its word list),
    /// then ranks by match tier and recency and caps the rows. Settings are read from <see cref="Options"/> on
    /// every request, so a change applies from the next keystroke.
    /// </summary>
    public sealed class CodeCompletionEngine
    {
        /// <summary>The default row cap; <see cref="CodeCompletionOptions.MaxItems"/> sets the effective one.</summary>
        public const int MaxItems = CodeCompletionOptions.DefaultMaxItems;

        private readonly CodeCompletionCollector _collector = new();
        private readonly Dictionary<string, int> _words = new(comparer: StringComparer.Ordinal);
        private string _cachedText;
        private CodeCompletionOptions _options = new();

        public ICodeLanguageProfile Profile { get; set; }

        /// <summary>Settings read on every request; assigning null restores the defaults.</summary>
        public CodeCompletionOptions Options
        {
            get => _options;
            set => _options = value ?? new CodeCompletionOptions();
        }

        /// <summary>Recently accepted labels, which win ranking ties.</summary>
        public CodeCompletionRecency Recency { get; } = new();

        public static bool EnterAccepts(CodeCompletionResult result, bool navigated)
        {
            return result.HasItems && (navigated || !result.PrefixIsCompleteWord);
        }

        /// <summary>
        /// Suggestions at <paramref name="caret"/>. Without <paramref name="explicitMode"/> (as you type) an
        /// identifier needs <see cref="CodeCompletionOptions.MinimumPrefixLength"/> characters; a member or string
        /// argument context opens right after its trigger character.
        /// </summary>
        public CodeCompletionResult GetCompletions(string text, int caret, bool explicitMode = false)
        {
            text ??= "";
            caret = Math.Max(val1: 0, val2: Math.Min(val1: text.Length, val2: caret));
            CodeCompletionOptions options = _options;
            if (!options.Enabled || (!explicitMode && !options.AsYouType))
                return new CodeCompletionResult(replaceStart: caret, prefix: "",
                    entries: Array.Empty<CodeCompletionItem>(), context: CodeCompletionContextKind.None);
            _collector.Clear();
            CodeCompletionRequest request = new(text: text, caret: caret, explicitRequest: explicitMode,
                options: options, recency: Recency);
            if (Profile is ICodeCompletionProvider provider)
                provider.Collect(request: request, collector: _collector);
            else
                CollectWords(text: text, caret: caret, options: options);
            string prefix = _collector.Prefix;
            bool identifier = _collector.Context == CodeCompletionContextKind.Identifier;
            if (_collector.Context == CodeCompletionContextKind.None ||
                (!explicitMode && identifier && prefix.Length < options.MinimumPrefixLength))
                return new CodeCompletionResult(replaceStart: _collector.ReplaceStart, prefix: prefix,
                    entries: Array.Empty<CodeCompletionItem>(), context: _collector.Context);
            List<CodeCompletionItem> ranked = CodeCompletionRanker.Rank(items: _collector.Items, prefix: prefix,
                recency: Recency, maxItems: options.MaxItems);
            bool complete = false;
            foreach (CodeCompletionItem item in ranked)
                if (prefix.Length > 0 &&
                    string.Equals(a: item.InsertText, b: prefix, comparisonType: StringComparison.Ordinal))
                {
                    complete = true;
                    break;
                }

            return new CodeCompletionResult(replaceStart: _collector.ReplaceStart, prefix: prefix, entries: ranked,
                context: _collector.Context, prefixIsCompleteWord: complete);
        }

        /// <summary>Records an accepted row so it wins the next ranking ties.</summary>
        public void NoteAccepted(CodeCompletionItem item)
        {
            if (item != null) Recency.Note(label: item.Label);
        }

        /// <summary>A parameter hint for the call around <paramref name="caret"/>, when the profile supports it.</summary>
        public bool TryGetSignature(string text, int caret, out CodeSignatureHint hint)
        {
            hint = null;
            return _options.Enabled && _options.SignatureHelp && Profile is ICodeSignatureProvider provider &&
                   provider.TryGetSignature(text: text ?? "", caret: caret, hint: out hint);
        }

        private void CollectWords(string text, int caret, CodeCompletionOptions options)
        {
            int start = caret;
            while (start > 0 && caret - start < 128 &&
                   (char.IsLetterOrDigit(c: text[index: start - 1]) || text[index: start - 1] == '_')) start--;
            if (start > 0 && (char.IsLetterOrDigit(c: text[index: start - 1]) || text[index: start - 1] == '_'))
            {
                _collector.SetContext(context: CodeCompletionContextKind.None, replaceStart: caret, prefix: "");
                return;
            }

            string prefix = text.Substring(startIndex: start, length: caret - start);
            _collector.SetContext(context: CodeCompletionContextKind.Identifier, replaceStart: start, prefix: prefix);
            if (!string.Equals(a: _cachedText, b: text, comparisonType: StringComparison.Ordinal))
            {
                _cachedText = text;
                _words.Clear();
                int limit = Math.Min(val1: text.Length, val2: CodeEditorLimits.MaximumAnalysisCharacters);
                for (int index = 0; index < limit && _words.Count < 2048;)
                {
                    if (!char.IsLetter(c: text[index: index]) && text[index: index] != '_')
                    {
                        index++;
                        continue;
                    }

                    int wordStart = index++;
                    while (index < limit &&
                           (char.IsLetterOrDigit(c: text[index: index]) || text[index: index] == '_')) index++;
                    if (index - wordStart > 128) continue;
                    string word = text.Substring(startIndex: wordStart, length: index - wordStart);
                    _words[key: word] = _words.TryGetValue(key: word, value: out int count) ? count + 1 : 1;
                }
            }

            if (options.IncludeKeywords && Profile?.CompletionWords != null)
                foreach (string word in Profile.CompletionWords)
                    if (!string.IsNullOrEmpty(value: word))
                        _collector.Add(item: new CodeCompletionItem(label: word, kind: CodeCompletionKind.Keyword));
            if (!options.IncludeDocumentWords) return;
            foreach (KeyValuePair<string, int> word in _words)
                if (!(word.Value <= 1 && string.Equals(a: word.Key, b: prefix, comparisonType: StringComparison.Ordinal)))
                    _collector.Add(item: new CodeCompletionItem(label: word.Key, kind: CodeCompletionKind.Variable));
        }
    }

    public sealed class CodeEditorDocument
    {
        private sealed class Draft
        {
            public string Text = "";
            public CodeSelection Selection;
            public long Revision;
        }

        private readonly Dictionary<string, Draft> _drafts = new(comparer: StringComparer.Ordinal);

        public CodeEditorDocument(string documentId, string initialLua)
        {
            if (string.IsNullOrWhiteSpace(value: documentId))
                throw new ArgumentException(message: "Document id is required.", paramName: nameof(documentId));
            if ((initialLua?.Length ?? 0) > CodeEditorLimits.MaximumDocumentCharacters)
                throw new ArgumentException(message: "The document exceeds the configured editor limit.",
                    paramName: nameof(initialLua));
            DocumentId = documentId;
            _drafts.Add(key: "lua", value: new Draft { Text = initialLua ?? "" });
            _drafts.Add(key: "python", value: new Draft { Text = "# Python execution is not supported.\n" });
        }

        public string DocumentId { get; }
        public string LanguageId { get; private set; } = "lua";
        public string Text => Current.Text;
        public CodeSelection Selection => Current.Selection;
        public long Revision => Current.Revision;
        private Draft Current => _drafts[key: LanguageId];
        public string LuaText => _drafts[key: "lua"].Text;

        public void Update(string text, CodeSelection selection)
        {
            text ??= "";
            if (text.Length > CodeEditorLimits.MaximumDocumentCharacters)
                throw new ArgumentException(message: "The document exceeds the configured editor limit.",
                    paramName: nameof(text));
            if (!string.Equals(a: Current.Text, b: text, comparisonType: StringComparison.Ordinal))
            {
                Current.Text = text;
                Current.Revision++;
            }

            Current.Selection = selection.Clamp(length: text.Length);
        }

        public void SelectLanguage(string languageId)
        {
            if (!_drafts.ContainsKey(key: languageId ?? ""))
                throw new ArgumentException(message: "The editor language is unsupported.",
                    paramName: nameof(languageId));
            LanguageId = languageId;
        }

        public bool Matches(string documentId, string languageId, long revision)
        {
            return DocumentId == documentId && LanguageId == languageId && Revision == revision;
        }
    }

    public enum CodeRunStatus
    {
        Success,
        Unsupported,
        Cancelled,
        Failed,
        BudgetExceeded,
        Conflict,
        Unconfirmed
    }

    public enum CodeRunOperation
    {
        Run,
        SaveAndRun
    }

    [Flags]
    public enum CodeRuntimeCapabilities
    {
        None = 0,
        Run = 1,
        SaveAndRun = 2
    }

    public enum CodeRuntimeStatus
    {
        Uninitialized,
        Ready,
        Running,
        Disposed
    }

    /// <summary>An exact source expectation checked before an explicit save begins.</summary>
    public sealed class CodeSourceExpectation
    {
        public CodeSourceExpectation(bool exists, string source)
        {
            Exists = exists;
            Source = source ?? "";
        }

        public bool Exists { get; }
        public string Source { get; }
    }

    public sealed class CodeRunRequest
    {
        public CodeRunRequest(string documentId, string languageId, long revision, string modId, string code,
            CodeRunOperation operation = CodeRunOperation.Run, int timeoutMs = 100, long maxSteps = 500_000)
            : this(documentId: documentId, languageId: languageId, revision: revision, modId: modId, code: code,
                operation: operation, timeoutMs: timeoutMs, maxSteps: maxSteps, expectedSource: null, runId: null)
        {
        }

        public CodeRunRequest(string documentId, string languageId, long revision, string modId, string code,
            CodeRunOperation operation, int timeoutMs, long maxSteps, CodeSourceExpectation expectedSource,
            string runId = null)
        {
            DocumentId = documentId ?? throw new ArgumentNullException(paramName: nameof(documentId));
            LanguageId = languageId ?? throw new ArgumentNullException(paramName: nameof(languageId));
            ModId = modId ?? "";
            Code = code ?? "";
            Revision = revision;
            Operation = operation;
            if (timeoutMs < 1 || timeoutMs > 1000) throw new ArgumentOutOfRangeException(paramName: nameof(timeoutMs));
            if (maxSteps < 1) throw new ArgumentOutOfRangeException(paramName: nameof(maxSteps));
            if (operation != CodeRunOperation.Run && operation != CodeRunOperation.SaveAndRun)
                throw new ArgumentOutOfRangeException(paramName: nameof(operation));
            if (Code.Length > CodeEditorLimits.MaximumDocumentCharacters)
                throw new ArgumentException(message: "The source exceeds the editor run limit.",
                    paramName: nameof(code));
            TimeoutMs = timeoutMs;
            MaxSteps = maxSteps;
            ExpectedSource = expectedSource;
            RunId = string.IsNullOrEmpty(value: runId) ? Guid.NewGuid().ToString(format: "N") : runId;
        }

        public string DocumentId { get; }
        public string LanguageId { get; }
        public string ModId { get; }
        public string Code { get; }
        public long Revision { get; }
        public CodeRunOperation Operation { get; }
        public int TimeoutMs { get; }
        public long MaxSteps { get; }
        public CodeSourceExpectation ExpectedSource { get; }
        public string RunId { get; }
    }

    public sealed class CodeRunResult
    {
        public CodeRunResult(CodeRunStatus status, string message, bool executed = false, bool persisted = false,
            IReadOnlyList<CodeErrorLocation> diagnostics = null)
            : this(request: null, status: status, message: message, executed: executed, persisted: persisted,
                diagnostics: diagnostics)
        {
        }

        public CodeRunResult(CodeRunRequest request, CodeRunStatus status, string message, bool executed = false,
            bool persisted = false, IReadOnlyList<CodeErrorLocation> diagnostics = null)
        {
            Status = status;
            Message = Bound(text: message);
            Executed = executed;
            Persisted = persisted;
            List<CodeErrorLocation> retained = new();
            if (diagnostics != null)
                foreach (CodeErrorLocation diagnostic in diagnostics)
                {
                    if (retained.Count == CodeEditorLimits.MaximumDiagnostics) break;
                    retained.Add(item: new CodeErrorLocation(line: diagnostic.Line, column: diagnostic.Column,
                        message: Bound(text: diagnostic.Message)));
                }

            Diagnostics = retained.ToArray();
            DocumentId = request?.DocumentId ?? "";
            LanguageId = request?.LanguageId ?? "";
            ModId = request?.ModId ?? "";
            Revision = request?.Revision ?? 0;
            RunId = request?.RunId ?? "";
        }

        public CodeRunStatus Status { get; }
        public string Message { get; }
        public bool Executed { get; }
        public bool Persisted { get; }
        public IReadOnlyList<CodeErrorLocation> Diagnostics { get; }
        public string DocumentId { get; }
        public string LanguageId { get; }
        public string ModId { get; }
        public long Revision { get; }
        public string RunId { get; }

        public bool Matches(CodeRunRequest request)
        {
            return request != null && RunId == request.RunId &&
                   DocumentId == request.DocumentId && LanguageId == request.LanguageId && ModId == request.ModId &&
                   Revision == request.Revision;
        }

        private static string Bound(string text)
        {
            return string.IsNullOrEmpty(value: text) ? "" :
                text.Length <= CodeEditorLimits.MaximumOutputCharacters ? text :
                text.Substring(startIndex: 0, length: CodeEditorLimits.MaximumOutputCharacters) +
                "\n[output truncated]";
        }
    }

    public interface ICodeInterpreter
    {
        string LanguageId { get; }
        CodeRuntimeCapabilities Capabilities { get; }
        Task<CodeRunResult> RunAsync(CodeRunRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>Revision-fenced runtime event emitted by an explicit editor command.</summary>
    public sealed class CodeRuntimeMessage
    {
        public CodeRuntimeMessage(CodeRunResult result)
        {
            Result = result ?? throw new ArgumentNullException(paramName: nameof(result));
        }

        public CodeRunResult Result { get; }
        public string RunId => Result.RunId;
    }

    /// <summary>Interpreter-facing port adapted from the Redo Code Playground lifecycle.</summary>
    public interface ICodePlaygroundRuntime : ICodeInterpreter, IDisposable
    {
        CodeRuntimeStatus Status { get; }
        event Action<CodeRuntimeStatus> StatusChanged;
        event Action<CodeRuntimeMessage> MessageReceived;
        void Initialize();
        bool Stop(string runId);
    }

    public sealed class PythonCodeInterpreterStub : ICodeInterpreter
    {
        public string LanguageId => "python";
        public CodeRuntimeCapabilities Capabilities => CodeRuntimeCapabilities.None;

        public Task<CodeRunResult> RunAsync(CodeRunRequest request, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(result: new CodeRunResult(request: request, status: CodeRunStatus.Unsupported,
                message: "Python execution is not supported. No code was run or saved."));
        }
    }
}
