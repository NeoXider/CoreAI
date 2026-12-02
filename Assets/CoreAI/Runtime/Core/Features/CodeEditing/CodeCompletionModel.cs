using System;
using System.Collections.Generic;

namespace CoreAI.CodeEditing
{
    /// <summary>What a completion row stands for; the editor shows it as a short badge.</summary>
    public enum CodeCompletionKind
    {
        Text,
        Keyword,
        Variable,
        Field,
        Function,
        Method,
        Property,
        Event,
        Constant,
        Constructor,
        Class,
        Service,
        Module,
        Enum,
        EnumItem,
        Snippet
    }

    /// <summary>Where the caret sits for completion purposes.</summary>
    public enum CodeCompletionContextKind
    {
        /// <summary>Inside a comment, a plain string or a number: no completion.</summary>
        None,

        /// <summary>A bare identifier (or nothing yet) in code.</summary>
        Identifier,

        /// <summary>After <c>receiver.</c>: properties, events, fields, static functions.</summary>
        Member,

        /// <summary>After <c>receiver:</c>: methods.</summary>
        Method,

        /// <summary>Inside a string literal that a call argument rule completes, such as a service name.</summary>
        StringArgument,

        /// <summary>After a type annotation's colon (<c>local part: </c>): type names.</summary>
        TypeName
    }

    /// <summary>One suggestion: what the row shows, what accepting inserts and whether it works on this platform.</summary>
    public sealed class CodeCompletionItem
    {
        /// <summary>Row note for API that is known but answers with a loud stub on this platform.</summary>
        public const string UnavailableNote = "not available here";

        public CodeCompletionItem(string label, CodeCompletionKind kind, string detail = null,
            string documentation = null, string insertText = null, bool unavailable = false, int caretOffset = -1,
            int selectionLength = 0, int sortPriority = 0, string filterText = null)
        {
            if (string.IsNullOrEmpty(value: label))
                throw new ArgumentException(message: "A completion label is required.", paramName: nameof(label));
            Label = label;
            Kind = kind;
            Detail = detail ?? "";
            Documentation = documentation ?? "";
            InsertText = insertText ?? label;
            IsUnavailable = unavailable;
            CaretOffset = caretOffset < 0 ? -1 : Math.Min(val1: caretOffset, val2: InsertText.Length);
            SelectionLength = CaretOffset < 0
                ? 0
                : Math.Max(val1: 0, val2: Math.Min(val1: selectionLength, val2: InsertText.Length - CaretOffset));
            SortPriority = sortPriority;
            FilterText = string.IsNullOrEmpty(value: filterText) ? label : filterText;
        }

        public string Label { get; }
        public CodeCompletionKind Kind { get; }

        /// <summary>One line next to the label: a type, a signature or a snippet's preview.</summary>
        public string Detail { get; }

        /// <summary>One-line description shown under the list for the selected row; empty when no data exists.</summary>
        public string Documentation { get; }

        public string InsertText { get; }

        /// <summary>True for API this platform knows but does not implement; the row is dimmed, never hidden.</summary>
        public bool IsUnavailable { get; }

        /// <summary>Caret position inside <see cref="InsertText"/> after accepting; -1 puts it at the end.</summary>
        public int CaretOffset { get; }

        /// <summary>Characters selected from <see cref="CaretOffset"/> after accepting (a snippet placeholder).</summary>
        public int SelectionLength { get; }

        /// <summary>Lower sorts first among otherwise equal matches.</summary>
        public int SortPriority { get; }

        /// <summary>The text the typed prefix is matched against; the label unless a snippet names a trigger.</summary>
        public string FilterText { get; }
    }

    /// <summary>
    /// Every completion setting, read on each request: changing a property while the editor runs applies from the
    /// next keystroke. One instance may be shared by several editors.
    /// </summary>
    public sealed class CodeCompletionOptions
    {
        public const int DefaultMaxItems = 50;
        public const int DefaultVisibleRows = 10;
        private int _minimumPrefixLength = 1;
        private int _maxItems = DefaultMaxItems;
        private int _visibleRows = DefaultVisibleRows;

        /// <summary>Master switch; off returns no suggestions and no signature hints.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>On: the list opens while typing. Off: only Ctrl+Space opens it.</summary>
        public bool AsYouType { get; set; } = true;

        /// <summary>Identifier characters typed before the list opens by itself (1-8).</summary>
        public int MinimumPrefixLength
        {
            get => _minimumPrefixLength;
            set => _minimumPrefixLength = Math.Max(val1: 1, val2: Math.Min(val1: 8, val2: value));
        }

        /// <summary>Most rows one request returns (1-200).</summary>
        public int MaxItems
        {
            get => _maxItems;
            set => _maxItems = Math.Max(val1: 1, val2: Math.Min(val1: 200, val2: value));
        }

        /// <summary>Rows the popup shows at once; the list scrolls past them (3-30).</summary>
        public int VisibleRows
        {
            get => _visibleRows;
            set => _visibleRows = Math.Max(val1: 3, val2: Math.Min(val1: 30, val2: value));
        }

        public bool IncludeKeywords { get; set; } = true;
        public bool IncludeDocumentWords { get; set; } = true;
        public bool IncludeApi { get; set; } = true;
        public bool IncludeSnippets { get; set; } = true;

        /// <summary>Lists known API that is a loud stub here, dimmed; off hides it.</summary>
        public bool ShowUnavailableApi { get; set; } = true;

        /// <summary>Lists deprecated API members (such as lowercase aliases); off by default.</summary>
        public bool ShowDeprecatedApi { get; set; }

        /// <summary>One-line parameter hints inside call parentheses.</summary>
        public bool SignatureHelp { get; set; } = true;

        public CodeCompletionOptions Clone()
        {
            return (CodeCompletionOptions)MemberwiseClone();
        }
    }

    /// <summary>The text, caret and settings of one completion request.</summary>
    public readonly struct CodeCompletionRequest
    {
        public CodeCompletionRequest(string text, int caret, bool explicitRequest, CodeCompletionOptions options,
            CodeCompletionRecency recency = null)
        {
            Text = text ?? "";
            Caret = Math.Max(val1: 0, val2: Math.Min(val1: Text.Length, val2: caret));
            Explicit = explicitRequest;
            Options = options ?? new CodeCompletionOptions();
            Recency = recency;
        }

        public string Text { get; }
        public int Caret { get; }
        public bool Explicit { get; }
        public CodeCompletionOptions Options { get; }

        /// <summary>The engine's recently accepted labels, for providers that pre-select from many candidates.</summary>
        public CodeCompletionRecency Recency { get; }
    }

    /// <summary>Gathers a provider's candidates; the engine ranks, filters and caps them.</summary>
    public sealed class CodeCompletionCollector
    {
        private readonly Dictionary<string, int> _indexByLabel = new(comparer: StringComparer.Ordinal);
        private readonly List<CodeCompletionItem> _items = new();

        public CodeCompletionContextKind Context { get; private set; } = CodeCompletionContextKind.None;
        public int ReplaceStart { get; private set; }
        public string Prefix { get; private set; } = "";
        public IReadOnlyList<CodeCompletionItem> Items => _items;

        /// <summary>Sets where accepting replaces text: from <paramref name="replaceStart"/> to the caret.</summary>
        public void SetContext(CodeCompletionContextKind context, int replaceStart, string prefix)
        {
            Context = context;
            ReplaceStart = Math.Max(val1: 0, val2: replaceStart);
            Prefix = prefix ?? "";
        }

        /// <summary>Adds a candidate; a later one with the same label is ignored unless the first was unavailable.</summary>
        public void Add(CodeCompletionItem item)
        {
            if (item == null) return;
            if (_indexByLabel.TryGetValue(key: item.Label, value: out int existing))
            {
                if (_items[index: existing].IsUnavailable && !item.IsUnavailable) _items[index: existing] = item;
                return;
            }

            _indexByLabel.Add(key: item.Label, value: _items.Count);
            _items.Add(item: item);
        }

        public bool Contains(string label)
        {
            return label != null && _indexByLabel.ContainsKey(key: label);
        }

        internal void Clear()
        {
            _indexByLabel.Clear();
            _items.Clear();
            Context = CodeCompletionContextKind.None;
            ReplaceStart = 0;
            Prefix = "";
        }
    }

    /// <summary>
    /// Optional profile capability: understands the language's context (strings, comments, members) and supplies
    /// candidates. A profile without it gets word-list completion from <see cref="ICodeLanguageProfile.CompletionWords"/>.
    /// </summary>
    public interface ICodeCompletionProvider
    {
        void Collect(CodeCompletionRequest request, CodeCompletionCollector collector);
    }

    /// <summary>Optional profile capability: a parameter hint for the call around the caret.</summary>
    public interface ICodeSignatureProvider
    {
        bool TryGetSignature(string text, int caret, out CodeSignatureHint hint);
    }

    /// <summary>A one-line call hint: <c>name(a: T, b: T): R</c> with the current parameter's range.</summary>
    public sealed class CodeSignatureHint
    {
        public CodeSignatureHint(string label, IReadOnlyList<(int Start, int Length)> parameters, int activeParameter,
            string documentation = null, int overloadIndex = 0, int overloadCount = 1)
        {
            Label = label ?? "";
            Parameters = parameters ?? Array.Empty<(int, int)>();
            ActiveParameter = Parameters.Count == 0
                ? -1
                : Math.Max(val1: 0, val2: Math.Min(val1: Parameters.Count - 1, val2: activeParameter));
            Documentation = documentation ?? "";
            OverloadCount = Math.Max(val1: 1, val2: overloadCount);
            OverloadIndex = Math.Max(val1: 0, val2: Math.Min(val1: OverloadCount - 1, val2: overloadIndex));
        }

        public string Label { get; }
        public IReadOnlyList<(int Start, int Length)> Parameters { get; }

        /// <summary>Index into <see cref="Parameters"/>; -1 when the call takes none.</summary>
        public int ActiveParameter { get; }

        public string Documentation { get; }
        public int OverloadIndex { get; }
        public int OverloadCount { get; }

        /// <summary>The active parameter's text, or empty.</summary>
        public string ActiveParameterText => ActiveParameter < 0
            ? ""
            : Label.Substring(startIndex: Parameters[index: ActiveParameter].Start,
                length: Parameters[index: ActiveParameter].Length);

        /// <summary>Rich text with markup characters escaped and the active parameter bold and coloured.</summary>
        public string ToRichText(string emphasisHex)
        {
            if (ActiveParameter < 0) return CodeEditorMarkup.Escape(text: Label);
            (int start, int length) = Parameters[index: ActiveParameter];
            return CodeEditorMarkup.Escape(text: Label.Substring(startIndex: 0, length: start)) + "<b><color=#" +
                   (emphasisHex ?? "E5C07B") + ">" +
                   CodeEditorMarkup.Escape(text: Label.Substring(startIndex: start, length: length)) + "</color></b>" +
                   CodeEditorMarkup.Escape(text: Label.Substring(startIndex: start + length));
        }
    }
}
