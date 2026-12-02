using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.CodeEditing
{
    public enum LuaValueKind
    {
        Unknown,

        /// <summary>A global table of static members: a library or a datatype's constructors.</summary>
        Table,

        /// <summary>A value of an API type: an instance, a datatype value or a string.</summary>
        Instance,

        EnumRoot,
        Enum,
        EnumItem
    }

    /// <summary>What the analyzer inferred about an expression.</summary>
    public readonly struct LuaValueType
    {
        public LuaValueType(LuaValueKind kind, string typeName = null, string enumName = null)
        {
            Kind = kind;
            TypeName = typeName ?? "";
            EnumName = enumName ?? "";
        }

        public static LuaValueType Unknown => default;
        public LuaValueKind Kind { get; }
        public string TypeName { get; }
        public string EnumName { get; }

        public override string ToString()
        {
            switch (Kind)
            {
                case LuaValueKind.Table: return "Table:" + TypeName;
                case LuaValueKind.Instance: return "Instance:" + TypeName;
                case LuaValueKind.EnumRoot: return "EnumRoot";
                case LuaValueKind.Enum: return "Enum:" + EnumName;
                case LuaValueKind.EnumItem: return "EnumItem:" + EnumName;
                default: return "Unknown";
            }
        }
    }

    /// <summary>The caret's completion context as the Lua analyzer sees it.</summary>
    public sealed class LuaCompletionContext
    {
        public CodeCompletionContextKind Kind { get; internal set; }
        public int ReplaceStart { get; internal set; }
        public string Prefix { get; internal set; } = "";

        /// <summary>The receiver as a dotted name chain (<c>self.config</c>) for document fields; null otherwise.</summary>
        public string ReceiverText { get; internal set; }

        public LuaValueType Receiver { get; internal set; }

        /// <summary>The rule that completes the string argument the caret is in.</summary>
        public CodeApiStringArgumentRule ArgumentRule { get; internal set; }
    }

    /// <summary>
    /// Lua completion and signature hints over an incremental <see cref="LuaCodeHighlighter"/> and an optional
    /// <see cref="CodeApiCatalog"/>: keywords, document identifiers and fields, API globals and members after
    /// <c>.</c> or <c>:</c> on a receiver it can infer cheaply, string arguments such as service names, and
    /// snippets. The catalog, snippets and extra words are replaceable at runtime.
    /// </summary>
    public sealed class LuaCompletionProvider : ICodeCompletionProvider, ICodeSignatureProvider
    {
        private enum SegmentKind
        {
            Name,
            String,
            Field,
            Method,
            Opaque
        }

        private struct Segment
        {
            public SegmentKind Kind;
            public string Name;
            public bool Called;
            public string FirstString;
        }

        private const int AnalysisLines = 24;
        private const int AssignmentSearchLines = 2000;
        private const int MaximumResolveDepth = 4;
        private const int MaximumCandidateLines = 64;
        private const int MaximumCachedMasks = 32768;
        private const int MaximumSegments = 16;
        private readonly List<LuaLexToken> _tokens = new();
        private readonly List<LuaLexToken> _significant = new();
        private readonly List<LuaLexToken> _lineTokens = new();
        private readonly Dictionary<string, ulong> _wordMasks = new(comparer: StringComparer.Ordinal);
        private readonly List<(string Word, int Tier, int Gaps, long Stamp)> _wordMatches = new();
        private CodeCompletionRecency _recency;
        private int _catalogVersion;
        private readonly Dictionary<string, List<int>> _checkSites = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, LuaValueType> _checkTypes = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _checkResolving = new(comparer: StringComparer.Ordinal);
        private readonly Stack<List<int>> _siteLists = new();
        private readonly List<int> _localNames = new();
        private readonly Stack<List<Segment>> _checkChains = new();
        private readonly List<CodeApiIssue> _checkIssues = new();
        private readonly List<int> _checkLineStarts = new();
        private readonly Dictionary<ReadOnlyMemory<char>, string> _checkLexemes = new(comparer: LexemeComparer.Instance);
        private bool _checkingAvailability;
        private string _windowText;
        private int _windowCaret = -1;

        private static readonly Func<(string Word, int Tier, int Gaps, long Stamp), (string Word, int Tier, int Gaps, long Stamp), int>
            WordOrder = (left, right) =>
        {
            int compare = left.Tier.CompareTo(value: right.Tier);
            if (compare != 0) return compare;
            compare = right.Stamp.CompareTo(value: left.Stamp);
            if (compare != 0) return compare;
            compare = left.Gaps.CompareTo(value: right.Gaps);
            if (compare != 0) return compare;
            compare = string.Compare(strA: left.Word, strB: right.Word, comparisonType: StringComparison.OrdinalIgnoreCase);
            return compare != 0 ? compare : string.CompareOrdinal(strA: left.Word, strB: right.Word);
        };
        private readonly Dictionary<string, List<(CodeApiMember Member, CodeCompletionItem Item)>> _memberItems =
            new(comparer: StringComparer.Ordinal);

        private List<(CodeApiGlobal Global, CodeCompletionItem Item)> _globalItems;
        private CodeApiCatalog _catalog;
        private IReadOnlyList<string> _extraWords = Array.Empty<string>();
        private string _text = "";

        public LuaCompletionProvider(LuaCodeHighlighter document = null, CodeApiCatalog catalog = null,
            CodeSnippetTable snippets = null)
        {
            Document = document ?? new LuaCodeHighlighter();
            Catalog = catalog;
            Snippets = snippets ?? new CodeSnippetTable();
        }

        public LuaCodeHighlighter Document { get; }

        /// <summary>API data; null leaves keywords, document words, extra words and snippets.</summary>
        public CodeApiCatalog Catalog
        {
            get => _catalog;
            set
            {
                _catalog = value;
                _catalogVersion = value?.Version ?? 0;
                _globalItems = null;
                _memberItems.Clear();
            }
        }

        public CodeSnippetTable Snippets { get; set; }

        /// <summary>Words offered as functions when no catalog global has that name (host helper functions).</summary>
        public IReadOnlyList<string> ExtraWords
        {
            get => _extraWords;
            set => _extraWords = value ?? Array.Empty<string>();
        }

        /// <inheritdoc />
        public void Collect(CodeCompletionRequest request, CodeCompletionCollector collector)
        {
            LuaCompletionContext context = Analyze(text: request.Text, caret: request.Caret);
            collector.SetContext(context: context.Kind, replaceStart: context.ReplaceStart, prefix: context.Prefix);
            _recency = request.Recency;
            CodeCompletionOptions options = request.Options;
            switch (context.Kind)
            {
                case CodeCompletionContextKind.Identifier:
                    CollectIdentifiers(context: context, options: options, collector: collector);
                    break;
                case CodeCompletionContextKind.Member:
                case CodeCompletionContextKind.Method:
                    CollectMembers(context: context, options: options, collector: collector);
                    break;
                case CodeCompletionContextKind.StringArgument:
                    CollectStringArguments(context: context, options: options, collector: collector);
                    break;
                case CodeCompletionContextKind.TypeName:
                    CollectTypeNames(prefix: context.Prefix, options: options, collector: collector);
                    break;
            }
        }

        /// <summary>Classifies the caret: identifier, member, method, string argument or none.</summary>
        public LuaCompletionContext Analyze(string text, int caret)
        {
            text ??= "";
            caret = Math.Max(val1: 0, val2: Math.Min(val1: caret, val2: text.Length));
            _text = text;
            LuaCompletionContext context = new() { Kind = CodeCompletionContextKind.None, ReplaceStart = caret };
            LexWindow(text: text, caret: caret);
            if (_tokens.Count > 0)
            {
                LuaLexToken last = _tokens[index: _tokens.Count - 1];
                if (last.End == caret && !last.IsCode)
                {
                    if (last.Kind == LuaLexKind.String && !last.Closed && (last.Quote == '"' || last.Quote == '\''))
                        AnalyzeStringArgument(text: text, caret: caret, token: last, context: context);
                    return context;
                }

                if (last.End == caret && last.Kind == LuaLexKind.Number) return context;
            }

            int start = caret;
            while (start > 0 && caret - start < 128 && LuaCodeLexer.IsIdentifierPart(character: text[index: start - 1]))
                start--;
            if (start > 0 && LuaCodeLexer.IsIdentifierPart(character: text[index: start - 1])) return context;
            if (start < caret && char.IsDigit(c: text[index: start])) return context;
            context.ReplaceStart = start;
            context.Prefix = text.Substring(startIndex: start, length: caret - start);
            int operatorIndex = SignificantIndexBefore(position: start);
            if (operatorIndex >= 0)
            {
                LuaLexToken op = _significant[index: operatorIndex];
                bool dot = IsOperator(token: op, symbol: '.');
                bool colon = IsOperator(token: op, symbol: ':');
                if (dot || colon)
                {
                    context.Kind = dot ? CodeCompletionContextKind.Member : CodeCompletionContextKind.Method;
                    List<Segment> chain = ParseChainBackward(endIndex: operatorIndex - 1);
                    int head = ChainStartIndex;
                    if (colon && chain != null && chain.Count == 1 && chain[index: 0].Kind == SegmentKind.Name &&
                        head > 0 && _significant[index: head - 1].Kind == LuaLexKind.Keyword &&
                        TokenText(token: _significant[index: head - 1]) == "local")
                    {
                        context.Kind = CodeCompletionContextKind.TypeName;
                        return context;
                    }

                    context.ReceiverText = ChainText(chain: chain);
                    context.Receiver = chain == null ? LuaValueType.Unknown : Resolve(chain: chain, depth: 0,
                        beforeIndex: _significant[index: operatorIndex].Start);
                    return context;
                }
            }

            context.Kind = CodeCompletionContextKind.Identifier;
            return context;
        }

        /// <summary>Infers the type of the receiver expression that ends just before <paramref name="caret"/>.</summary>
        public LuaValueType InferBefore(string text, int caret)
        {
            LuaCompletionContext context = Analyze(text: text, caret: caret);
            return context.Receiver;
        }

        /// <summary>
        /// Uses of API in <paramref name="text"/> that will raise when reached (see <see cref="ILuaApiAvailabilityCheck"/>):
        /// stub classes, services and members, unavailable globals and library members, and enum names or items that do
        /// not exist. A name is typed only when every assignment of it in the file agrees; anything else stays silent.
        /// </summary>
        public CodeApiCheckResult CheckAvailability(string text, CodeApiCheckOptions options)
        {
            return CheckAvailability(text: text, options: options, memberRefusal: null);
        }

        /// <summary>Checks availability with a host policy for callable members.</summary>
        public CodeApiCheckResult CheckAvailability(string text, CodeApiCheckOptions options,
            Func<CodeApiMember, string> memberRefusal, bool allIssues = false)
        {
            return CheckAvailability(text: text, options: options, memberRefusal: memberRefusal,
                allIssues: allIssues, maxIssues: null);
        }

        internal CodeApiCheckResult CheckAvailability(string text, CodeApiCheckOptions options,
            Func<CodeApiMember, string> memberRefusal, bool allIssues, int? maxIssues)
        {
            options ??= new CodeApiCheckOptions();
            if (!CanCheck(text: text, options: options)) return CodeApiCheckResult.Empty;
            BeginAvailability(text: text, issueLimit: maxIssues ?? (allIssues ? int.MaxValue : options.MaxIssues),
                prioritizeStartupDetails: maxIssues.HasValue);
            try
            {
                LuaCodeLexer.LexDocument(text: text, tokens: _tokens, lineStarts: _checkLineStarts);
                BuildSignificant();
                int count = _significant.Count;
                for (int index = 0; index < count; index++) CollectSite(index: index, count: count);
                int total = 0;
                for (int index = 0; index < count; index++)
                    CheckToken(index: index, options: options, issues: _checkIssues, total: ref total,
                        memberRefusal: memberRefusal, allIssues: allIssues);

                return AvailabilityResult(total: total);
            }
            finally
            {
                EndAvailability();
            }
        }

        /// <summary>Runs an independent full-source check with frame yields between bounded work batches.</summary>
        internal async ValueTask<CodeApiCheckResult> CheckAvailabilityAsync(string text, CodeApiCheckOptions options,
            Func<CodeApiMember, string> memberRefusal, int? maxIssues, Func<CancellationToken, ValueTask> nextSlice,
            CancellationToken cancellationToken)
        {
            options ??= new CodeApiCheckOptions();
            if (!CanCheck(text: text, options: options)) return CodeApiCheckResult.Empty;
            BeginAvailability(text: text, issueLimit: maxIssues ?? options.MaxIssues,
                prioritizeStartupDetails: maxIssues.HasValue);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                long deadline = Stopwatch.GetTimestamp() + AvailabilitySliceTicks;
                int state = LuaCodeLexer.Normal;
                _checkLineStarts.Clear();
                _significant.Clear();
                for (int start = 0; start <= text.Length;)
                {
                    _checkLineStarts.Add(item: start);
                    int newline = text.IndexOf(value: '\n', startIndex: start);
                    int end = newline < 0 ? text.Length : newline;
                    bool afterMember = false;
                    int position = start;
                    do
                    {
                        _tokens.Clear();
                        int batchEnd = position + Math.Min(val1: 512, val2: end - position);
                        state = LuaCodeLexer.LexLineBatch(text: text, position: ref position, end: end,
                            batchEnd: batchEnd, state: state, afterMember: ref afterMember, tokens: _tokens);
                        if (position == end && newline >= 0)
                            _tokens.Add(item: LuaCodeLexer.DocumentNewline(position: newline, state: state));
                        AppendSignificant();
                        if (Stopwatch.GetTimestamp() >= deadline)
                        {
                            await nextSlice(arg: cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            deadline = Stopwatch.GetTimestamp() + AvailabilitySliceTicks;
                        }
                    }
                    while (position < end);
                    start = end + 1;
                }

                int count = _significant.Count;
                for (int index = 0; index < count; index++)
                {
                    CollectSite(index: index, count: count);
                    if (SliceExpired(index: index, deadline: deadline))
                    {
                        await nextSlice(arg: cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        deadline = Stopwatch.GetTimestamp() + AvailabilitySliceTicks;
                    }
                }

                int total = 0;
                for (int index = 0; index < count; index++)
                {
                    CheckToken(index: index, options: options, issues: _checkIssues, total: ref total,
                        memberRefusal: memberRefusal, allIssues: maxIssues.HasValue);
                    if (SliceExpired(index: index, deadline: deadline))
                    {
                        await nextSlice(arg: cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        deadline = Stopwatch.GetTimestamp() + AvailabilitySliceTicks;
                    }
                }

                return AvailabilityResult(total: total);
            }
            finally
            {
                EndAvailability();
            }
        }

        private static readonly long AvailabilitySliceTicks = Math.Max(val1: 1L, val2: Stopwatch.Frequency / 1000L);

        private static bool SliceExpired(int index, long deadline) =>
            (index & 15) == 0 && Stopwatch.GetTimestamp() >= deadline;

        private bool CanCheck(string text, CodeApiCheckOptions options) =>
            options.Enabled && _catalog != null && !string.IsNullOrEmpty(value: text);

        private void BeginAvailability(string text, int issueLimit, bool prioritizeStartupDetails)
        {
            _text = text;
            _windowText = null;
            SyncCatalog();
            _checkingAvailability = true;
            _checkIssueLimit = Math.Max(val1: 1, val2: issueLimit);
            _prioritizeStartupDetails = prioritizeStartupDetails;
            _retainedStartupDetails = 0;
        }

        private CodeApiCheckResult AvailabilityResult(int total) => total == 0 ? CodeApiCheckResult.Empty
            : new CodeApiCheckResult(issues: _checkIssues.ToArray(), totalCount: total);

        private void EndAvailability()
        {
            foreach (List<int> sites in _checkSites.Values)
                if (_siteLists.Count < 256)
                {
                    sites.Clear();
                    _siteLists.Push(item: sites);
                }

            _checkingAvailability = false;
            _checkSites.Clear();
            _checkTypes.Clear();
            _checkResolving.Clear();
            _checkIssues.Clear();
            _tokens.Clear();
            _significant.Clear();
            _text = "";
            _windowText = null;
        }

        private void CheckToken(int index, CodeApiCheckOptions options, List<CodeApiIssue> issues, ref int total,
            Func<CodeApiMember, string> memberRefusal, bool allIssues)
        {
            LuaLexToken token = _significant[index: index];
            if (token.Kind == LuaLexKind.Identifier)
                CheckIdentifier(index: index, options: options, issues: issues, total: ref total,
                    memberRefusal: memberRefusal, allIssues: allIssues);
            else if (token.Kind == LuaLexKind.String && token.Closed && index >= 2 &&
                     IsOperator(token: _significant[index: index - 1], symbol: '('))
                CheckStringArgument(index: index, options: options, issues: issues, total: ref total);
            else if (token.Kind == LuaLexKind.String && token.Closed && index >= 2 &&
                     index + 1 < _significant.Count &&
                     IsOperator(token: _significant[index: index - 1], symbol: '[') &&
                     IsOperator(token: _significant[index: index + 1], symbol: ']'))
                CheckMember(index: index, callEnd: index + 1, literalKey: true,
                    colon: false, options: options, issues: issues, total: ref total,
                    memberRefusal: memberRefusal, allIssues: allIssues);
        }

        private void CollectSite(int index, int count)
        {
            LuaLexToken token = _significant[index: index];
            if (token.Kind == LuaLexKind.Keyword)
            {
                string word = TokenText(token: token);
                if (word == "local") CollectLocal(index: index);
                else if (word == "function") CollectFunction(index: index);
                else if (word == "for")
                    for (int name = index + 1; name < count && _significant[index: name].Kind == LuaLexKind.Identifier;
                         name += 2)
                    {
                        AddSite(index: name, site: PoisonSite);
                        if (name + 1 >= count || !IsOperator(token: _significant[index: name + 1], symbol: ',')) break;
                    }

                return;
            }

            if (token.Kind != LuaLexKind.Identifier || index + 1 >= count) return;
            if (index > 0 && (IsOperator(token: _significant[index: index - 1], symbol: '.') ||
                              IsOperator(token: _significant[index: index - 1], symbol: ':') ||
                              IsKeyword(token: _significant[index: index - 1], word: "local") ||
                              IsKeyword(token: _significant[index: index - 1], word: "function")))
                return;
            LuaLexToken next = _significant[index: index + 1];
            if (IsOperator(token: next, symbol: '='))
            {
                if (index > 0 && IsOperator(token: _significant[index: index - 1], symbol: '{')) return;
                bool listed = index > 0 && IsOperator(token: _significant[index: index - 1], symbol: ',');
                AddSite(index: index, site: listed ? PoisonSite : index);
            }
            else if (next.Kind == LuaLexKind.Operator && next.Length == 2 && _text[index: next.Start + 1] == '=' &&
                     _text[index: next.Start] != '=' && _text[index: next.Start] != '~' &&
                     _text[index: next.Start] != '<' && _text[index: next.Start] != '>')
            {
                AddSite(index: index, site: PoisonSite);
            }
            else if (IsOperator(token: next, symbol: ','))
            {
                int cursor = index;
                while (cursor + 2 < count && IsOperator(token: _significant[index: cursor + 1], symbol: ',') &&
                       _significant[index: cursor + 2].Kind == LuaLexKind.Identifier)
                    cursor += 2;
                if (cursor + 1 < count && IsOperator(token: _significant[index: cursor + 1], symbol: '='))
                    for (int name = index; name <= cursor; name += 2)
                        AddSite(index: name, site: PoisonSite);
            }
        }

        private void CollectLocal(int index)
        {
            int count = _significant.Count;
            int first = index + 1;
            if (first >= count) return;
            if (IsKeyword(token: _significant[index: first], word: "function"))
            {
                if (first + 1 < count && _significant[index: first + 1].Kind == LuaLexKind.Identifier)
                    AddSite(index: first + 1, site: PoisonSite);
                return;
            }

            List<int> names = _localNames;
            names.Clear();
            int cursor = first;
            while (cursor < count && _significant[index: cursor].Kind == LuaLexKind.Identifier)
            {
                names.Add(item: cursor);
                int after = cursor + 1;
                if (after + 1 < count && IsOperator(token: _significant[index: after], symbol: ':') &&
                    _significant[index: after + 1].Kind == LuaLexKind.Identifier)
                    after += 2;
                if (after < count && IsOperator(token: _significant[index: after], symbol: ','))
                {
                    cursor = after + 1;
                    continue;
                }

                break;
            }

            if (names.Count != 1)
            {
                foreach (int name in names) AddSite(index: name, site: PoisonSite);
                return;
            }

            int single = names[index: 0];
            bool initialised = single + 1 < count && (IsOperator(token: _significant[index: single + 1], symbol: '=') ||
                                                      IsOperator(token: _significant[index: single + 1], symbol: ':'));
            AddSite(index: single, site: initialised ? single : NeutralSite);
        }

        private void CollectFunction(int index)
        {
            int count = _significant.Count;
            int cursor = index + 1;
            if (cursor < count && _significant[index: cursor].Kind == LuaLexKind.Identifier &&
                !(cursor + 1 < count && (IsOperator(token: _significant[index: cursor + 1], symbol: '.') ||
                                         IsOperator(token: _significant[index: cursor + 1], symbol: ':'))))
                AddSite(index: cursor, site: PoisonSite);
            while (cursor < count && !IsOperator(token: _significant[index: cursor], symbol: '('))
            {
                LuaLexToken part = _significant[index: cursor];
                if (part.Kind != LuaLexKind.Identifier && !IsOperator(token: part, symbol: '.') &&
                    !IsOperator(token: part, symbol: ':'))
                    return;
                cursor++;
            }

            for (cursor++; cursor < count && !IsOperator(token: _significant[index: cursor], symbol: ')'); cursor++)
                if (_significant[index: cursor].Kind == LuaLexKind.Identifier)
                    AddSite(index: cursor, site: cursor);
        }

        private const int PoisonSite = -1;
        private const int NeutralSite = -2;
        private int _checkIssueLimit;
        private bool _prioritizeStartupDetails;
        private int _retainedStartupDetails;

        private void AddSite(int index, int site)
        {
            string name = TokenText(token: _significant[index: index]);
            if (!_checkSites.TryGetValue(key: name, value: out List<int> sites))
            {
                sites = _siteLists.Count == 0 ? new List<int>() : _siteLists.Pop();
                _checkSites.Add(key: name, value: sites);
            }

            sites.Add(item: site);
        }

        /// <summary>A name's type when every assignment and handler parameter of it agrees; Unknown otherwise.</summary>
        private LuaValueType CheckedTypeOf(string name, int depth)
        {
            if (_checkTypes.TryGetValue(key: name, value: out LuaValueType cached)) return cached;
            if (depth >= MaximumResolveDepth || !_checkResolving.Add(item: name)) return LuaValueType.Unknown;
            LuaValueType result = LuaValueType.Unknown;
            bool agreed = true;
            bool found = false;
            foreach (int site in _checkSites[key: name])
            {
                if (site == NeutralSite) continue;
                if (site == PoisonSite)
                {
                    agreed = false;
                    break;
                }

                if (!TryAssignment(text: _text, tokens: _significant, index: site, depth: depth, value: out LuaValueType value,
                        anyStatement: true) &&
                    !TryHandlerParameter(text: _text, tokens: _significant, index: site, depth: depth, value: out value))
                {
                    agreed = false;
                    break;
                }

                if (value.Kind == LuaValueKind.Unknown || (found &&
                    (value.Kind != result.Kind || value.TypeName != result.TypeName || value.EnumName != result.EnumName)))
                {
                    agreed = false;
                    break;
                }

                result = value;
                found = true;
            }

            _checkResolving.Remove(item: name);
            LuaValueType type = agreed && found ? result : LuaValueType.Unknown;
            _checkTypes[key: name] = type;
            return type;
        }

        private void CheckIdentifier(int index, CodeApiCheckOptions options, List<CodeApiIssue> issues, ref int total,
            Func<CodeApiMember, string> memberRefusal, bool allIssues)
        {
            LuaLexToken token = _significant[index: index];
            bool member = index > 0 && (IsOperator(token: _significant[index: index - 1], symbol: '.') ||
                                        IsOperator(token: _significant[index: index - 1], symbol: ':'));
            if (!member)
            {
                string name = TokenText(token: token);
                if (_checkSites.ContainsKey(key: name) || (index + 1 < _significant.Count &&
                                                           IsOperator(token: _significant[index: index + 1], symbol: '=')))
                    return;
                if (_catalog.TryGetGlobal(name: name, global: out CodeApiGlobal global) && global.IsUnavailable)
                    Report(kind: CodeApiIssueKind.NotImplemented, identity: name, token: token, options: options,
                        issues: issues, total: ref total);
                return;
            }

            CheckMember(index: index, callEnd: index, literalKey: false,
                colon: IsOperator(token: _significant[index: index - 1], symbol: ':'), options: options,
                issues: issues, total: ref total, memberRefusal: memberRefusal, allIssues: allIssues);
        }

        private void CheckMember(int index, int callEnd, bool literalKey, bool colon, CodeApiCheckOptions options,
            List<CodeApiIssue> issues, ref int total, Func<CodeApiMember, string> memberRefusal, bool allIssues)
        {
            int receiverIndex = index - 2;
            if (receiverIndex < 0) return;
            LuaLexToken token = _significant[index: index];
            int before = _significant[index: index - 1].Start;
            LuaLexToken last = _significant[index: receiverIndex];
            LuaValueType receiver;
            if (last.Kind == LuaLexKind.Identifier && (receiverIndex == 0 ||
                (!IsOperator(token: _significant[index: receiverIndex - 1], symbol: '.') &&
                 !IsOperator(token: _significant[index: receiverIndex - 1], symbol: ':'))))
            {
                string root = TokenText(token: last);
                if (IsUnavailableRoot(name: root)) return;
                receiver = ResolveName(name: root, called: false, depth: 0, beforeIndex: before);
            }
            else
            {
                List<Segment> buffer = RentCheckChain();
                try
                {
                    List<Segment> chain = ParseChainBackward(endIndex: receiverIndex, buffer: buffer);
                    if (chain == null || chain.Count == 0) return;
                    Segment head = chain[index: 0];
                    if (head.Kind == SegmentKind.Name && IsUnavailableRoot(name: head.Name)) return;
                    receiver = Resolve(chain: chain, depth: 0, beforeIndex: before);
                }
                finally
                {
                    ReturnCheckChain(chain: buffer);
                }
            }

            if (receiver.Kind == LuaValueKind.Unknown) return;
            string name = literalKey ? StringContent(token: token) : TokenText(token: token);
            switch (receiver.Kind)
            {
                case LuaValueKind.EnumRoot:
                    if (!colon && !_catalog.HasEnum(name: name))
                        Report(kind: CodeApiIssueKind.UnknownEnum, identity: "Enum." + name, token: token,
                            options: options, issues: issues, total: ref total);
                    return;
                case LuaValueKind.Enum:
                    if (!colon && !Contains(items: _catalog.GetEnumItems(enumName: receiver.EnumName), name: name))
                        Report(kind: CodeApiIssueKind.UnknownEnumItem, identity: "Enum." + receiver.EnumName + "." + name,
                            token: token, options: options, issues: issues, total: ref total);
                    return;
                case LuaValueKind.Instance:
                case LuaValueKind.Table:
                case LuaValueKind.EnumItem:
                    break;
                default:
                    return;
            }

            string type = receiver.Kind == LuaValueKind.EnumItem ? _catalog.EnumItemTypeName : receiver.TypeName;
            if (!allIssues && _catalog.TryGetType(name: type, type: out CodeApiType owner) && owner.IsUnavailable)
                return;
            bool isStatic = receiver.Kind == LuaValueKind.Table ||
                            (receiver.Kind == LuaValueKind.Instance && type == "string" && colon);
            CodeApiMember first = _catalog.FindFirstMember(typeName: type, name: name, isStatic: isStatic);
            if (first == null) return;
            CodeApiIssueKind kind;
            string refusal = null;
            if (first.IsUnavailable && (!first.UnavailableOnInvocation || IsCall(index: callEnd)))
                kind = first.UnavailableInContext ? CodeApiIssueKind.NotAvailableInContext : CodeApiIssueKind.NotImplemented;
            else if (memberRefusal != null && first.IsCallable && IsCall(index: callEnd) &&
                     !string.IsNullOrEmpty(value: refusal = memberRefusal(arg: first)))
                kind = CodeApiIssueKind.NotAvailableInContext;
            else if (first.IsDeprecated && options.ReportDeprecated)
                kind = CodeApiIssueKind.Deprecated;
            else
                return;

            Report(kind: kind, identity: name, token: token, options: options, issues: issues, total: ref total,
                reason: refusal, owner: type, method: colon);
        }

        private bool IsUnavailableRoot(string name)
        {
            return !_checkSites.ContainsKey(key: name) &&
                   _catalog.TryGetGlobal(name: name, global: out CodeApiGlobal root) && root.IsUnavailable;
        }

        private bool IsCall(int index)
        {
            if (index + 1 >= _significant.Count) return false;
            LuaLexToken next = _significant[index: index + 1];
            return IsOperator(token: next, symbol: '(') || IsOperator(token: next, symbol: '{') ||
                   next.Kind == LuaLexKind.String || next.Kind == LuaLexKind.LongString;
        }

        private void CheckStringArgument(int index, CodeApiCheckOptions options, List<CodeApiIssue> issues, ref int total)
        {
            List<Segment> buffer = RentCheckChain();
            Segment callee;
            LuaValueType owner;
            try
            {
                List<Segment> chain = ParseChainBackward(endIndex: index - 2, buffer: buffer);
                if (chain == null || chain.Count < 2) return;
                callee = chain[index: chain.Count - 1];
                owner = Resolve(chain: chain, depth: 0, beforeIndex: _significant[index: index - 1].Start,
                    segmentCount: chain.Count - 1);
            }
            finally
            {
                ReturnCheckChain(chain: buffer);
            }
            CodeApiStringArgumentRule rule = FindRule(owner: owner, member: callee.Name,
                method: callee.Kind == SegmentKind.Method);
            if (rule == null || !rule.ChecksArgument) return;
            LuaLexToken token = _significant[index: index];
            string name = StringContent(token: token);
            if (name.Length == 0) return;
            if (!_catalog.TryGetType(name: name, type: out CodeApiType type) || !rule.Accepts(arg: type))
                Report(kind: rule.Kind == CodeCompletionKind.Service ? CodeApiIssueKind.UnknownService
                    : CodeApiIssueKind.UnknownClass, identity: name, token: token, options: options, issues: issues,
                    total: ref total);
            else if (!rule.Available(arg: type))
                Report(kind: CodeApiIssueKind.NotImplemented, identity: name, token: token, options: options,
                    issues: issues, total: ref total);
        }

        private void Report(CodeApiIssueKind kind, string identity, LuaLexToken token, CodeApiCheckOptions options,
            List<CodeApiIssue> issues, ref int total, string reason = null, string owner = null, bool method = false)
        {
            total++;
            bool detail = _prioritizeStartupDetails && IsStartupDetail(kind: kind);
            if (issues.Count >= _checkIssueLimit && (!detail || _retainedStartupDetails == _checkIssueLimit)) return;
            int line = _checkLineStarts.BinarySearch(item: token.Start);
            if (line < 0) line = ~line - 1;
            if (detail)
            {
                for (int index = issues.Count - 1; index >= 0 && issues[index: index].Line == line + 1; index--)
                    if (SameIdentity(existing: issues[index: index].Identity, owner: owner, member: identity,
                            method: method) && IsStartupDetail(kind: issues[index: index].Kind))
                        return;

                if (issues.Count == _checkIssueLimit)
                {
                    int replace = issues.Count - 1;
                    while (IsStartupDetail(kind: issues[index: replace].Kind)) replace--;
                    issues.RemoveAt(index: replace);
                }

                _retainedStartupDetails++;
            }
            int column = token.Start - _checkLineStarts[index: line];
            if (owner != null) identity = owner + (method ? ":" : ".") + identity;
            issues.Add(item: new CodeApiIssue(kind: kind, identity: identity, line: line + 1, column: column + 1,
                start: token.Start, length: token.Length, reason: reason));
        }

        private static bool SameIdentity(string existing, string owner, string member, bool method)
        {
            if (owner == null) return existing == member;
            return existing.Length == owner.Length + 1 + member.Length &&
                   existing[index: owner.Length] == (method ? ':' : '.') &&
                   string.CompareOrdinal(strA: existing, indexA: 0, strB: owner, indexB: 0, length: owner.Length) == 0 &&
                   string.CompareOrdinal(strA: existing, indexA: owner.Length + 1, strB: member, indexB: 0,
                       length: member.Length) == 0;
        }

        private static bool IsStartupDetail(CodeApiIssueKind kind) =>
            kind == CodeApiIssueKind.NotImplemented || kind == CodeApiIssueKind.NotAvailableInContext;

        private static bool Contains(IReadOnlyList<string> items, string name)
        {
            for (int index = 0; index < items.Count; index++)
                if (string.Equals(a: items[index: index], b: name, comparisonType: StringComparison.Ordinal))
                    return true;
            return false;
        }

        private bool IsKeyword(LuaLexToken token, string word)
        {
            return token.Kind == LuaLexKind.Keyword && token.Length == word.Length &&
                   string.CompareOrdinal(strA: _text, indexA: token.Start, strB: word, indexB: 0, length: word.Length) == 0;
        }

        private void SyncCatalog()
        {
            if (_catalog == null || _catalog.Version == _catalogVersion) return;
            _catalogVersion = _catalog.Version;
            _globalItems = null;
            _memberItems.Clear();
        }

        /// <inheritdoc />
        public bool TryGetSignature(string text, int caret, out CodeSignatureHint hint)
        {
            hint = null;
            text ??= "";
            caret = Math.Max(val1: 0, val2: Math.Min(val1: caret, val2: text.Length));
            _text = text;
            LexWindow(text: text, caret: caret);
            if (_tokens.Count > 0)
            {
                LuaLexToken last = _tokens[index: _tokens.Count - 1];
                if (last.End == caret && !last.IsCode && last.Kind != LuaLexKind.String) return false;
            }

            List<(int Index, int Commas, int Blocks)> stack = new();
            int blocks = 0;
            for (int index = 0; index < _significant.Count; index++)
            {
                LuaLexToken token = _significant[index: index];
                if (token.Kind == LuaLexKind.Keyword)
                {
                    string word = TokenText(token: token);
                    if (word == "function" || word == "do" || word == "if" || word == "repeat") blocks++;
                    else if ((word == "end" || word == "until") && blocks > 0) blocks--;
                    continue;
                }

                if (token.Kind != LuaLexKind.Operator || token.Length != 1) continue;
                char symbol = _text[index: token.Start];
                if (symbol == '(' || symbol == '{' || symbol == '[') stack.Add(item: (index, 0, blocks));
                else if (symbol == ')' || symbol == '}' || symbol == ']')
                {
                    if (stack.Count > 0) stack.RemoveAt(index: stack.Count - 1);
                }
                else if (symbol == ',' && stack.Count > 0 && stack[index: stack.Count - 1].Blocks == blocks)
                {
                    (int open, int commas, int depth) = stack[index: stack.Count - 1];
                    stack[index: stack.Count - 1] = (open, commas + 1, depth);
                }
            }

            for (int level = stack.Count - 1; level >= 0; level--)
            {
                (int open, int commas, int depth) = stack[index: level];
                if (_text[index: _significant[index: open].Start] != '(') continue;
                // WHY: inside a function body passed as an argument (Connect(function() ... ) the caret is in a
                // block, not in the call's argument list; the hint would sit over every line of the body.
                return blocks == depth && TryBuildSignature(openIndex: open, argument: commas, hint: out hint);
            }

            return false;
        }

        private bool TryBuildSignature(int openIndex, int argument, out CodeSignatureHint hint)
        {
            hint = null;
            if (openIndex == 0) return false;
            LuaLexToken before = _significant[index: openIndex - 1];
            if (before.Kind == LuaLexKind.Keyword) return false;
            List<Segment> chain = ParseChainBackward(endIndex: openIndex - 1);
            if (chain == null || chain.Count == 0) return false;
            int functionKeyword = ChainStartIndex - 1;
            if (functionKeyword >= 0 && _significant[index: functionKeyword].Kind == LuaLexKind.Keyword &&
                TokenText(token: _significant[index: functionKeyword]) == "function")
                return false;
            Segment callee = chain[index: chain.Count - 1];
            string name = callee.Name;
            List<(string Parameters, string Returns, string Summary)> overloads = new();
            bool dropSelf = false;
            if (chain.Count == 1 && callee.Kind == SegmentKind.Name)
            {
                if (_catalog != null && _catalog.TryGetGlobal(name: name, global: out CodeApiGlobal global) &&
                    global.Kind == CodeApiGlobalKind.Function && global.Parameters != null)
                    overloads.Add(item: (global.Parameters, global.ReturnType, global.Summary));
            }
            else if (_catalog != null && (callee.Kind == SegmentKind.Field || callee.Kind == SegmentKind.Method))
            {
                List<Segment> receiver = chain.GetRange(index: 0, count: chain.Count - 1);
                LuaValueType owner = Resolve(chain: receiver, depth: 0, beforeIndex: _significant[index: openIndex].Start);
                bool isStatic = owner.Kind == LuaValueKind.Table;
                string type = owner.Kind == LuaValueKind.Enum ? _catalog.EnumTypeName : owner.TypeName;
                if (owner.Kind == LuaValueKind.Instance && owner.TypeName == "string" &&
                    callee.Kind == SegmentKind.Method)
                {
                    type = "string";
                    isStatic = true;
                    dropSelf = true;
                }

                if (owner.Kind != LuaValueKind.Unknown && !string.IsNullOrEmpty(value: type))
                    foreach (CodeApiMember member in _catalog.FindMembers(typeName: type, name: name, isStatic: isStatic))
                        if (member.Parameters != null && member.IsCallable)
                            overloads.Add(item: (member.Parameters,
                                member.Kind == CodeApiMemberKind.Constructor && member.ValueType.Length == 0
                                    ? member.Owner
                                    : member.ValueType, member.Summary));
            }

            if (overloads.Count == 0) return false;
            int chosen = 0;
            for (int index = 0; index < overloads.Count; index++)
            {
                int count = SplitParameters(parameters: overloads[index: index].Parameters, dropFirst: dropSelf).Count;
                if (count > argument || HasVariadic(parameters: overloads[index: index].Parameters))
                {
                    chosen = index;
                    break;
                }

                chosen = index;
            }

            (string parameters, string returns, string summary) = overloads[index: chosen];
            List<string> pieces = SplitParameters(parameters: parameters, dropFirst: dropSelf);
            StringBuilder label = new();
            label.Append(value: name).Append(value: '(');
            List<(int Start, int Length)> ranges = new();
            for (int index = 0; index < pieces.Count; index++)
            {
                if (index > 0) label.Append(value: ", ");
                ranges.Add(item: (label.Length, pieces[index: index].Length));
                label.Append(value: pieces[index: index]);
            }

            label.Append(value: ')');
            if (!string.IsNullOrEmpty(value: returns)) label.Append(value: ": ").Append(value: returns);
            int active = argument;
            if (pieces.Count > 0 && active >= pieces.Count &&
                pieces[index: pieces.Count - 1].StartsWith(value: "...", comparisonType: StringComparison.Ordinal))
                active = pieces.Count - 1;
            if (pieces.Count > 0 && active >= pieces.Count) active = pieces.Count - 1;
            hint = new CodeSignatureHint(label: label.ToString(), parameters: ranges, activeParameter: active,
                documentation: summary, overloadIndex: chosen, overloadCount: overloads.Count);
            return true;
        }

        private static bool HasVariadic(string parameters)
        {
            return parameters != null && (parameters.Contains(value: "...") || parameters.Contains(value: "Tuple"));
        }

        /// <summary>Splits <c>a: T, b: {x, y}</c> at top-level commas.</summary>
        internal static List<string> SplitParameters(string parameters, bool dropFirst = false)
        {
            List<string> pieces = new();
            if (string.IsNullOrWhiteSpace(value: parameters)) return pieces;
            int depth = 0;
            int start = 0;
            for (int index = 0; index <= parameters.Length; index++)
            {
                char character = index < parameters.Length ? parameters[index: index] : ',';
                if (character == '(' || character == '{' || character == '[' || character == '<') depth++;
                else if (character == ')' || character == '}' || character == ']' || character == '>') depth--;
                else if (character == ',' && depth <= 0)
                {
                    string piece = parameters.Substring(startIndex: start, length: index - start).Trim();
                    if (piece.Length > 0) pieces.Add(item: piece);
                    start = index + 1;
                }
            }

            if (dropFirst && pieces.Count > 0) pieces.RemoveAt(index: 0);
            return pieces;
        }

        private void CollectIdentifiers(LuaCompletionContext context, CodeCompletionOptions options,
            CodeCompletionCollector collector)
        {
            string prefix = context.Prefix;
            CodeCompletionRecency recency = _recency;
            if (options.IncludeKeywords)
                foreach (string keyword in LuaCodeLexer.Keywords)
                    if (Matches(candidate: keyword, prefix: prefix))
                        collector.Add(item: new CodeCompletionItem(label: keyword, kind: CodeCompletionKind.Keyword,
                            detail: "keyword", sortPriority: 1));
            if (options.IncludeApi)
            {
                foreach ((CodeApiGlobal global, CodeCompletionItem item) in GlobalItems())
                    if ((options.ShowUnavailableApi || !global.IsUnavailable) &&
                        Matches(candidate: item.FilterText, prefix: prefix))
                        collector.Add(item: item);
                foreach (string word in _extraWords)
                    if (!string.IsNullOrEmpty(value: word) && Matches(candidate: word, prefix: prefix))
                        collector.Add(item: new CodeCompletionItem(label: word, kind: CodeCompletionKind.Function,
                            detail: "CoreAI"));
            }

            if (options.IncludeDocumentWords)
            {
                ulong query = CodeCompletionMatcher.CharacterMask(text: prefix);
                if (_wordMasks.Count > MaximumCachedMasks) _wordMasks.Clear();
                foreach (KeyValuePair<string, int> word in Document.WordCounts)
                {
                    if (word.Value <= 1 && string.Equals(a: word.Key, b: prefix, comparisonType: StringComparison.Ordinal))
                        continue;
                    if (!_wordMasks.TryGetValue(key: word.Key, value: out ulong mask))
                    {
                        mask = CodeCompletionMatcher.CharacterMask(text: word.Key);
                        _wordMasks[key: word.Key] = mask;
                    }

                    // WHY: a large mod holds thousands of identifiers; the mask rejects most of them before matching.
                    if ((query & ~mask) != 0) continue;
                    int tier = CodeCompletionMatcher.Match(candidate: word.Key, query: prefix, gaps: out int gaps);
                    if (tier == CodeCompletionMatcher.NoMatch) continue;
                    long stamp = recency != null && recency.Count > 0 ? recency.StampOf(label: word.Key) : 0;
                    KeepBest(candidate: (word.Key, tier, gaps, stamp), capacity: options.MaxItems);
                }

                foreach ((string Word, int Tier, int Gaps, long Stamp) match in _wordMatches)
                    collector.Add(item: new CodeCompletionItem(label: match.Word, kind: CodeCompletionKind.Variable,
                        detail: "", sortPriority: 2));
                _wordMatches.Clear();
            }

            if (options.IncludeSnippets && Snippets != null)
            {
                string indent = LineIndent(text: _text, index: context.ReplaceStart);
                foreach (CodeSnippet snippet in Snippets.Snippets)
                {
                    if (!Matches(candidate: snippet.Prefix, prefix: prefix)) continue;
                    string body = CodeSnippetExpansion.Expand(body: snippet.Body, indent: indent,
                        caretOffset: out int caretOffset, selectionLength: out int selection);
                    collector.Add(item: new CodeCompletionItem(label: snippet.Prefix, kind: CodeCompletionKind.Snippet,
                        detail: snippet.Preview, documentation: snippet.Description, insertText: body,
                        caretOffset: caretOffset, selectionLength: selection, sortPriority: 3));
                }
            }
        }

        /// <summary>
        /// Keeps the best <paramref name="capacity"/> document words in order. WHY: a common prefix in a large mod
        /// (part1..part3000) matches thousands of identifiers; only the shown rows are ever built or sorted.
        /// </summary>
        private void KeepBest((string Word, int Tier, int Gaps, long Stamp) candidate, int capacity)
        {
            int count = _wordMatches.Count;
            if (count >= capacity && WordOrder(arg1: candidate, arg2: _wordMatches[index: count - 1]) >= 0) return;
            int low = 0;
            int high = count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (WordOrder(arg1: _wordMatches[index: middle], arg2: candidate) <= 0) low = middle + 1;
                else high = middle;
            }

            _wordMatches.Insert(index: low, item: candidate);
            if (_wordMatches.Count > capacity) _wordMatches.RemoveAt(index: _wordMatches.Count - 1);
        }

        private void CollectMembers(LuaCompletionContext context, CodeCompletionOptions options,
            CodeCompletionCollector collector)
        {
            bool method = context.Kind == CodeCompletionContextKind.Method;
            LuaValueType receiver = context.Receiver;
            if (options.IncludeApi && _catalog != null)
            {
                if (receiver.Kind == LuaValueKind.EnumRoot && !method)
                {
                    foreach (string name in _catalog.EnumNames)
                        if (Matches(candidate: name, prefix: context.Prefix))
                            collector.Add(item: new CodeCompletionItem(label: name, kind: CodeCompletionKind.Enum,
                                detail: "enum"));
                }
                else if (receiver.Kind == LuaValueKind.Enum && !method)
                {
                    foreach (string name in _catalog.GetEnumItems(enumName: receiver.EnumName))
                        if (Matches(candidate: name, prefix: context.Prefix))
                            collector.Add(item: new CodeCompletionItem(label: name, kind: CodeCompletionKind.EnumItem,
                                detail: "Enum." + receiver.EnumName));
                }
                else
                {
                    AddMembers(receiver: receiver, method: method, options: options, prefix: context.Prefix,
                        collector: collector);
                }
            }

            if (!options.IncludeDocumentWords || context.ReceiverText == null) return;
            foreach (KeyValuePair<string, int> field in Document.FieldsOf(receiver: context.ReceiverText, method: method))
            {
                if (field.Value <= 1 &&
                    string.Equals(a: field.Key, b: context.Prefix, comparisonType: StringComparison.Ordinal)) continue;
                if (!Matches(candidate: field.Key, prefix: context.Prefix)) continue;
                collector.Add(item: new CodeCompletionItem(label: field.Key,
                    kind: method ? CodeCompletionKind.Method : CodeCompletionKind.Field, detail: "", sortPriority: 2));
            }
        }

        private void AddMembers(LuaValueType receiver, bool method, CodeCompletionOptions options, string prefix,
            CodeCompletionCollector collector)
        {
            string type;
            bool isStatic;
            bool asMethods = false;
            switch (receiver.Kind)
            {
                case LuaValueKind.Table:
                    if (method) return;
                    type = receiver.TypeName;
                    isStatic = true;
                    break;
                case LuaValueKind.Instance when receiver.TypeName == "string":
                    if (!method) return;
                    type = "string";
                    isStatic = true;
                    asMethods = true;
                    break;
                case LuaValueKind.Instance:
                    type = receiver.TypeName;
                    isStatic = false;
                    break;
                case LuaValueKind.Enum:
                    if (!method) return;
                    type = _catalog.EnumTypeName;
                    isStatic = false;
                    break;
                case LuaValueKind.EnumItem:
                    if (method) return;
                    type = _catalog.EnumItemTypeName;
                    isStatic = false;
                    break;
                default:
                    return;
            }

            string key = (isStatic ? "S" : "I") + (method ? ":" : ".") + type;
            if (!_memberItems.TryGetValue(key: key, value: out List<(CodeApiMember Member, CodeCompletionItem Item)> items))
            {
                items = new List<(CodeApiMember, CodeCompletionItem)>();
                foreach (CodeApiMember member in _catalog.GetMembers(typeName: type, isStatic: isStatic))
                {
                    bool callable = member.Kind == CodeApiMemberKind.Method ||
                                    (asMethods && member.Kind == CodeApiMemberKind.Function);
                    if (method != callable && !(isStatic && !method)) continue;
                    items.Add(item: (member, MemberItem(member: member, dropSelf: asMethods)));
                }

                _memberItems[key: key] = items;
            }

            foreach ((CodeApiMember member, CodeCompletionItem item) in items)
            {
                if (member.IsUnavailable && !options.ShowUnavailableApi) continue;
                if (member.IsDeprecated && !options.ShowDeprecatedApi) continue;
                if (Matches(candidate: item.FilterText, prefix: prefix)) collector.Add(item: item);
            }
        }

        private static CodeCompletionItem MemberItem(CodeApiMember member, bool dropSelf)
        {
            CodeCompletionKind kind;
            string detail;
            switch (member.Kind)
            {
                case CodeApiMemberKind.Method:
                case CodeApiMemberKind.Function:
                case CodeApiMemberKind.Callback:
                case CodeApiMemberKind.Constructor:
                    kind = member.Kind == CodeApiMemberKind.Constructor ? CodeCompletionKind.Constructor
                        : member.Kind == CodeApiMemberKind.Method || dropSelf ? CodeCompletionKind.Method
                        : CodeCompletionKind.Function;
                    detail = member.Parameters == null
                        ? "()"
                        : "(" + string.Join(separator: ", ",
                            values: SplitParameters(parameters: member.Parameters, dropFirst: dropSelf)) + ")";
                    string returns = member.Kind == CodeApiMemberKind.Constructor && member.ValueType.Length == 0
                        ? member.Owner
                        : member.ValueType;
                    if (!string.IsNullOrEmpty(value: returns)) detail += ": " + returns;
                    break;
                case CodeApiMemberKind.Event:
                    kind = CodeCompletionKind.Event;
                    detail = "event" + (string.IsNullOrEmpty(value: member.Parameters) ? "" : "(" + member.Parameters + ")");
                    break;
                case CodeApiMemberKind.Constant:
                    kind = CodeCompletionKind.Constant;
                    detail = member.ValueType;
                    break;
                default:
                    kind = CodeCompletionKind.Property;
                    detail = member.ValueType;
                    break;
            }

            string documentation = member.IsUnavailable
                ? CodeCompletionItem.UnavailableNote + (member.Summary.Length > 0 ? ". " + member.Summary : "")
                : member.Summary;
            return new CodeCompletionItem(label: member.Name, kind: kind, detail: detail, documentation: documentation,
                unavailable: member.IsUnavailable);
        }

        private static readonly string[] LuauTypes =
            { "any", "boolean", "number", "string", "nil", "thread", "unknown", "never", "buffer" };

        private void CollectTypeNames(string prefix, CodeCompletionOptions options, CodeCompletionCollector collector)
        {
            foreach (string name in LuauTypes)
                if (Matches(candidate: name, prefix: prefix))
                    collector.Add(item: new CodeCompletionItem(label: name, kind: CodeCompletionKind.Keyword,
                        detail: "type", sortPriority: 1));
            if (!options.IncludeApi || _catalog == null) return;
            foreach (CodeApiType type in _catalog.Types)
            {
                if (type.Kind == CodeApiTypeKind.Library || (type.IsDeprecated && !options.ShowDeprecatedApi)) continue;
                if (!Matches(candidate: type.Name, prefix: prefix)) continue;
                collector.Add(item: new CodeCompletionItem(label: type.Name,
                    kind: type.Kind == CodeApiTypeKind.Class ? CodeCompletionKind.Class : CodeCompletionKind.Module,
                    detail: type.Kind == CodeApiTypeKind.Class ? "class" : "datatype", sortPriority: 2));
            }
        }

        private void CollectStringArguments(LuaCompletionContext context, CodeCompletionOptions options,
            CodeCompletionCollector collector)
        {
            if (!options.IncludeApi || _catalog == null || context.ArgumentRule == null) return;
            foreach (CodeApiType type in _catalog.Types)
            {
                if (type.Kind != CodeApiTypeKind.Class || !context.ArgumentRule.Accepts(arg: type)) continue;
                bool unavailable = !context.ArgumentRule.Available(arg: type);
                if (unavailable && !options.ShowUnavailableApi) continue;
                if (type.IsDeprecated && !options.ShowDeprecatedApi) continue;
                if (!Matches(candidate: type.Name, prefix: context.Prefix)) continue;
                collector.Add(item: new CodeCompletionItem(label: type.Name, kind: context.ArgumentRule.Kind,
                    detail: type.IsService ? "service" : type.BaseName ?? "class",
                    documentation: unavailable ? CodeCompletionItem.UnavailableNote : type.Summary,
                    unavailable: unavailable));
            }
        }

        private List<(CodeApiGlobal Global, CodeCompletionItem Item)> GlobalItems()
        {
            if (_globalItems != null) return _globalItems;
            _globalItems = new List<(CodeApiGlobal, CodeCompletionItem)>();
            if (_catalog == null) return _globalItems;
            foreach (CodeApiGlobal global in _catalog.Globals)
            {
                CodeCompletionKind kind;
                string detail;
                switch (global.Kind)
                {
                    case CodeApiGlobalKind.Function:
                        kind = CodeCompletionKind.Function;
                        detail = "(" + (global.Parameters ?? "") + ")" +
                                 (string.IsNullOrEmpty(value: global.ReturnType) ? "" : ": " + global.ReturnType);
                        break;
                    case CodeApiGlobalKind.Table:
                        bool library = _catalog.TryGetType(name: global.TypeName, type: out CodeApiType table) &&
                                       table.Kind == CodeApiTypeKind.Library;
                        kind = library ? CodeCompletionKind.Module : CodeCompletionKind.Class;
                        detail = library ? "library" : "datatype";
                        break;
                    case CodeApiGlobalKind.EnumRoot:
                        kind = CodeCompletionKind.Enum;
                        detail = "enums";
                        break;
                    default:
                        kind = CodeCompletionKind.Variable;
                        detail = global.TypeName;
                        break;
                }

                string documentation = global.IsUnavailable
                    ? CodeCompletionItem.UnavailableNote + (global.Summary.Length > 0 ? ". " + global.Summary : "")
                    : global.Summary;
                _globalItems.Add(item: (global, new CodeCompletionItem(label: global.Name, kind: kind, detail: detail,
                    documentation: documentation, unavailable: global.IsUnavailable)));
            }

            return _globalItems;
        }

        private static bool Matches(string candidate, string prefix)
        {
            return CodeCompletionMatcher.Match(candidate: candidate, query: prefix, gaps: out _) !=
                   CodeCompletionMatcher.NoMatch;
        }

        private void AnalyzeStringArgument(string text, int caret, LuaLexToken token, LuaCompletionContext context)
        {
            if (_catalog == null) return;
            int stringIndex = _significant.Count - 1;
            if (stringIndex < 1 || _significant[index: stringIndex].Start != token.Start) return;
            LuaLexToken open = _significant[index: stringIndex - 1];
            if (!IsOperator(token: open, symbol: '(')) return;
            List<Segment> chain = ParseChainBackward(endIndex: stringIndex - 2);
            if (chain == null || chain.Count < 2) return;
            Segment callee = chain[index: chain.Count - 1];
            LuaValueType owner = Resolve(chain: chain.GetRange(index: 0, count: chain.Count - 1), depth: 0,
                beforeIndex: open.Start);
            CodeApiStringArgumentRule rule = FindRule(owner: owner, member: callee.Name,
                method: callee.Kind == SegmentKind.Method);
            if (rule == null) return;
            context.Kind = CodeCompletionContextKind.StringArgument;
            context.ArgumentRule = rule;
            context.ReplaceStart = token.Start + 1;
            context.Prefix = text.Substring(startIndex: token.Start + 1, length: caret - token.Start - 1);
        }

        private CodeApiStringArgumentRule FindRule(LuaValueType owner, string member, bool method)
        {
            if (_catalog == null) return null;
            IReadOnlyList<CodeApiStringArgumentRule> rules = _catalog.StringArgumentRules;
            for (int index = 0; index < rules.Count; index++)
            {
                CodeApiStringArgumentRule rule = rules[index: index];
                if (!string.Equals(a: rule.Member, b: member, comparisonType: StringComparison.Ordinal)) continue;
                if (rule.StaticOwner && !method && owner.Kind == LuaValueKind.Table &&
                    _catalog.IsA(type: owner.TypeName, ancestor: rule.OwnerType)) return rule;
                if (!rule.StaticOwner && method && owner.Kind == LuaValueKind.Instance &&
                    _catalog.IsA(type: owner.TypeName, ancestor: rule.OwnerType)) return rule;
            }

            return null;
        }

        /// <summary>Lexes the lines before the caret once per text and caret; completion and the hint share it.</summary>
        private void LexWindow(string text, int caret)
        {
            SyncCatalog();
            Document.Update(text: text);
            if (ReferenceEquals(objA: text, objB: _windowText) && caret == _windowCaret) return;
            int caretLine = Document.LineOf(text: text, index: caret);
            Document.TokensBefore(text: text, firstLine: Math.Max(val1: 0, val2: caretLine - AnalysisLines), end: caret,
                tokens: _tokens);
            BuildSignificant();
            _windowText = text;
            _windowCaret = caret;
        }

        private void BuildSignificant()
        {
            _significant.Clear();
            AppendSignificant();
        }

        private void AppendSignificant()
        {
            foreach (LuaLexToken token in _tokens)
                if (token.Kind != LuaLexKind.Whitespace && token.Kind != LuaLexKind.Comment)
                    _significant.Add(item: token);
        }

        private int SignificantIndexBefore(int position)
        {
            for (int index = _significant.Count - 1; index >= 0; index--)
                if (_significant[index: index].End <= position)
                    return index;
            return -1;
        }

        private bool IsOperator(LuaLexToken token, char symbol)
        {
            return token.Kind == LuaLexKind.Operator && token.Length == 1 && _text[index: token.Start] == symbol;
        }

        private string TokenText(LuaLexToken token)
        {
            return ReadLexeme(text: _text, start: token.Start, length: token.Length);
        }

        private string ReadLexeme(string text, int start, int length)
        {
            if (!_checkingAvailability || length > 64) return text.Substring(startIndex: start, length: length);
            ReadOnlyMemory<char> slice = text.AsMemory(start: start, length: length);
            if (_checkLexemes.TryGetValue(key: slice, value: out string cached)) return cached;

            string value = text.Substring(startIndex: start, length: length);
            // WHY: retain only short canonical names, so changing the document never pins old source strings.
            if (_checkLexemes.Count < 1024) _checkLexemes.Add(key: value.AsMemory(), value: value);
            return value;
        }

        private sealed class LexemeComparer : IEqualityComparer<ReadOnlyMemory<char>>
        {
            public static readonly LexemeComparer Instance = new();

            public bool Equals(ReadOnlyMemory<char> left, ReadOnlyMemory<char> right) =>
                left.Span.SequenceEqual(other: right.Span);

            public int GetHashCode(ReadOnlyMemory<char> value)
            {
                int hash = 17;
                foreach (char character in value.Span)
                    hash = unchecked(hash * 31 + character);
                return hash;
            }
        }

        private int ChainStartIndex { get; set; }

        /// <summary>Parses the expression chain ending at significant token <paramref name="endIndex"/>.</summary>
        private List<Segment> ParseChainBackward(int endIndex, List<Segment> buffer = null)
        {
            List<Segment> reversed = buffer ?? new List<Segment>();
            int index = endIndex;
            int floor = 0;
            int groupStart = -1;
            int groupsRemaining = MaximumSegments;
            bool pendingCall = false;
            string pendingString = null;
            ChainStartIndex = 0;
            while (index >= floor && reversed.Count < MaximumSegments)
            {
                LuaLexToken token = _significant[index: index];
                if (IsOperator(token: token, symbol: ')'))
                {
                    int open = MatchingOpen(closeIndex: index, floor: floor);
                    if (open < 0 || pendingCall) return null;
                    if (open == floor || !CanEndCallReceiver(token: _significant[index: open - 1]))
                    {
                        // WHY: a grouped receiver must be one expression. Never infer the type of just its tail.
                        if (--groupsRemaining < 0 || (groupStart >= 0 && open != floor)) return null;
                        if (groupStart < 0) groupStart = open;
                        floor = open + 1;
                        index--;
                        continue;
                    }

                    pendingCall = true;
                    pendingString = open + 1 < index && _significant[index: open + 1].Kind == LuaLexKind.String &&
                                    _significant[index: open + 1].Closed
                        ? StringContent(token: _significant[index: open + 1])
                        : null;
                    index = open - 1;
                    continue;
                }

                if (token.Kind == LuaLexKind.String && token.Closed && pendingCall == false && reversed.Count == 0 &&
                    index > floor && _significant[index: index - 1].Kind == LuaLexKind.Identifier)
                {
                    pendingCall = true;
                    pendingString = StringContent(token: token);
                    index--;
                    continue;
                }

                if (token.Kind == LuaLexKind.String || token.Kind == LuaLexKind.LongString)
                {
                    if (pendingCall) return null;
                    reversed.Add(item: new Segment { Kind = SegmentKind.String });
                    ChainStartIndex = index;
                    break;
                }

                if (token.Kind != LuaLexKind.Identifier)
                {
                    if (reversed.Count == 0 && !pendingCall) return null;
                    reversed.Add(item: new Segment { Kind = SegmentKind.Opaque });
                    ChainStartIndex = index + 1;
                    break;
                }

                string name = TokenText(token: token);
                LuaLexToken previous = index > 0 ? _significant[index: index - 1] : default;
                bool dot = index > 0 && IsOperator(token: previous, symbol: '.');
                bool colon = index > 0 && IsOperator(token: previous, symbol: ':');
                reversed.Add(item: new Segment
                {
                    Kind = dot ? SegmentKind.Field : colon ? SegmentKind.Method : SegmentKind.Name, Name = name,
                    Called = pendingCall, FirstString = pendingString
                });
                pendingCall = false;
                pendingString = null;
                if (!dot && !colon)
                {
                    ChainStartIndex = index;
                    break;
                }

                index -= 2;
            }

            if (reversed.Count == 0 || index < -1 || (groupStart >= 0 && ChainStartIndex != floor)) return null;
            if (groupStart >= 0) ChainStartIndex = groupStart;
            reversed.Reverse();
            return reversed[index: 0].Kind == SegmentKind.Field || reversed[index: 0].Kind == SegmentKind.Method
                ? null
                : reversed;
        }

        private bool CanEndCallReceiver(LuaLexToken token)
        {
            return token.Kind == LuaLexKind.Identifier || IsOperator(token: token, symbol: ')') ||
                   IsOperator(token: token, symbol: ']');
        }

        private int MatchingOpen(int closeIndex, int floor)
        {
            int depth = 0;
            for (int index = closeIndex; index >= floor; index--)
            {
                LuaLexToken token = _significant[index: index];
                if (token.Kind != LuaLexKind.Operator || token.Length != 1) continue;
                char symbol = _text[index: token.Start];
                if (symbol == ')' || symbol == ']' || symbol == '}') depth++;
                else if (symbol == '(' || symbol == '[' || symbol == '{')
                {
                    depth--;
                    if (depth == 0) return symbol == '(' ? index : -1;
                }
            }

            return -1;
        }

        private string StringContent(LuaLexToken token)
        {
            return token.Length >= 2 ? ReadLexeme(text: _text, start: token.Start + 1, length: token.Length - 2) : "";
        }

        private static string ChainText(List<Segment> chain)
        {
            if (chain == null || chain.Count == 0 || chain[index: 0].Kind != SegmentKind.Name) return null;
            StringBuilder text = new();
            foreach (Segment segment in chain)
            {
                if (segment.Called || (segment.Kind != SegmentKind.Name && segment.Kind != SegmentKind.Field))
                    return null;
                if (text.Length > 0) text.Append(value: '.');
                text.Append(value: segment.Name);
            }

            return text.ToString();
        }

        private LuaValueType Resolve(List<Segment> chain, int depth, int beforeIndex, int segmentCount = int.MaxValue)
        {
            if (chain == null || chain.Count == 0 || depth > MaximumResolveDepth) return LuaValueType.Unknown;
            Segment head = chain[index: 0];
            LuaValueType value;
            if (head.Kind == SegmentKind.String) value = new LuaValueType(kind: LuaValueKind.Instance, typeName: "string");
            else if (head.Kind != SegmentKind.Name) return LuaValueType.Unknown;
            else value = ResolveName(name: head.Name, called: head.Called, depth: depth, beforeIndex: beforeIndex);
            int count = Math.Min(val1: chain.Count, val2: segmentCount);
            for (int index = 1; index < count && value.Kind != LuaValueKind.Unknown; index++)
                value = Step(value: value, segment: chain[index: index]);
            return value;
        }

        private LuaValueType ResolveName(string name, bool called, int depth, int beforeIndex)
        {
            // WHY: scope-naive inference; a global such as workspace is far more often used than shadowed, and its
            // name occurs on many lines that a local search would lex on every keystroke.
            if (_checkingAvailability && _checkSites.ContainsKey(key: name))
                return called ? LuaValueType.Unknown : CheckedTypeOf(name: name, depth: depth);
            CodeApiGlobal global = null;
            bool isGlobal = _catalog != null && _catalog.TryGetGlobal(name: name, global: out global);
            if (!isGlobal && !_checkingAvailability &&
                TryResolveLocal(name: name, beforeIndex: beforeIndex, depth: depth, value: out LuaValueType local))
                return called ? LuaValueType.Unknown : local;
            if (!isGlobal) return LuaValueType.Unknown;
            switch (global.Kind)
            {
                case CodeApiGlobalKind.Value:
                    return called ? LuaValueType.Unknown : TypeOf(typeName: global.TypeName);
                case CodeApiGlobalKind.Table:
                    return called ? LuaValueType.Unknown
                        : new LuaValueType(kind: LuaValueKind.Table, typeName: global.TypeName);
                case CodeApiGlobalKind.EnumRoot:
                    return called ? LuaValueType.Unknown : new LuaValueType(kind: LuaValueKind.EnumRoot);
                default:
                    return called ? TypeOf(typeName: global.ReturnType) : LuaValueType.Unknown;
            }
        }

        private LuaValueType Step(LuaValueType value, Segment segment)
        {
            if (_catalog == null) return LuaValueType.Unknown;
            switch (value.Kind)
            {
                case LuaValueKind.EnumRoot:
                    return segment.Kind == SegmentKind.Field && !segment.Called && _catalog.HasEnum(name: segment.Name)
                        ? new LuaValueType(kind: LuaValueKind.Enum, enumName: segment.Name)
                        : LuaValueType.Unknown;
                case LuaValueKind.Enum:
                    if (segment.Kind == SegmentKind.Field && !segment.Called)
                        return new LuaValueType(kind: LuaValueKind.EnumItem, enumName: value.EnumName);
                    return segment.Kind == SegmentKind.Method && segment.Name == "FromName"
                        ? new LuaValueType(kind: LuaValueKind.EnumItem, enumName: value.EnumName)
                        : LuaValueType.Unknown;
                case LuaValueKind.EnumItem:
                    return Member(type: _catalog.EnumItemTypeName, segment: segment, isStatic: false, receiver: value);
                case LuaValueKind.Table:
                    return segment.Kind == SegmentKind.Field
                        ? Member(type: value.TypeName, segment: segment, isStatic: true, receiver: value)
                        : LuaValueType.Unknown;
                case LuaValueKind.Instance:
                    return Member(type: value.TypeName, segment: segment, isStatic: false, receiver: value);
                default:
                    return LuaValueType.Unknown;
            }
        }

        private LuaValueType Member(string type, Segment segment, bool isStatic, LuaValueType receiver)
        {
            if (segment.Kind == SegmentKind.Method && segment.Called)
            {
                CodeApiStringArgumentRule rule = FindRule(owner: receiver, member: segment.Name, method: true);
                if (rule != null && rule.ReturnsNamedType && !string.IsNullOrEmpty(value: segment.FirstString) &&
                    _catalog.TryGetType(name: segment.FirstString, type: out CodeApiType named))
                    return new LuaValueType(kind: LuaValueKind.Instance, typeName: named.Name);
                if (_catalog.ReceiverTypedMethods.Contains(item: segment.Name)) return receiver;
            }

            if (segment.Kind == SegmentKind.Field && segment.Called && isStatic)
            {
                CodeApiStringArgumentRule rule = FindRule(owner: receiver, member: segment.Name, method: false);
                if (rule != null && rule.ReturnsNamedType && !string.IsNullOrEmpty(value: segment.FirstString) &&
                    _catalog.TryGetType(name: segment.FirstString, type: out CodeApiType created))
                    return new LuaValueType(kind: LuaValueKind.Instance, typeName: created.Name);
            }

            bool stringMethod = !isStatic && type == "string" && segment.Kind == SegmentKind.Method;
            CodeApiMember member = _catalog.FindFirstMember(typeName: type, name: segment.Name,
                isStatic: isStatic || stringMethod);
            if (member == null)
            {
                // WHY: Roblox resolves an unknown field of an instance to a child of that name, and the services
                // are the root's children (game.Players).
                bool child = !isStatic && segment.Kind == SegmentKind.Field && !segment.Called &&
                             _catalog.TryGetType(name: type, type: out CodeApiType owner) &&
                             owner.Kind == CodeApiTypeKind.Class;
                if (!child) return LuaValueType.Unknown;
                if (_catalog.ServiceContainerTypeName != null &&
                    _catalog.IsA(type: type, ancestor: _catalog.ServiceContainerTypeName) &&
                    _catalog.TryGetType(name: segment.Name, type: out CodeApiType service) && service.IsService)
                    return new LuaValueType(kind: LuaValueKind.Instance, typeName: service.Name);
                return _catalog.TryGetType(name: _catalog.ChildTypeName ?? "", type: out _)
                    ? new LuaValueType(kind: LuaValueKind.Instance, typeName: _catalog.ChildTypeName)
                    : LuaValueType.Unknown;
            }

            if (member.Kind == CodeApiMemberKind.Event)
                return segment.Called ? LuaValueType.Unknown : TypeOf(typeName: _catalog.SignalTypeName);
            if (member.IsCallable)
            {
                if (!segment.Called) return LuaValueType.Unknown;
                string returns = member.Kind == CodeApiMemberKind.Constructor && member.ValueType.Length == 0
                    ? member.Owner
                    : member.ValueType;
                return TypeOf(typeName: returns);
            }

            return segment.Called ? LuaValueType.Unknown : TypeOf(typeName: member.ValueType);
        }

        private LuaValueType TypeOf(string typeName)
        {
            if (string.IsNullOrEmpty(value: typeName) || _catalog == null) return LuaValueType.Unknown;
            string name = typeName.Trim();
            int bar = name.IndexOf(value: '|');
            if (bar >= 0) name = name.Substring(startIndex: 0, length: bar).Trim();
            if (name.EndsWith(value: "?", comparisonType: StringComparison.Ordinal))
                name = name.Substring(startIndex: 0, length: name.Length - 1);
            if (name.StartsWith(value: "Enum.", comparisonType: StringComparison.Ordinal))
                return _catalog.HasEnum(name: name.Substring(startIndex: 5))
                    ? new LuaValueType(kind: LuaValueKind.EnumItem, enumName: name.Substring(startIndex: 5))
                    : LuaValueType.Unknown;
            if (name == "string") return new LuaValueType(kind: LuaValueKind.Instance, typeName: "string");
            return _catalog.TryGetType(name: name, type: out CodeApiType type) && type.Kind != CodeApiTypeKind.Library
                ? new LuaValueType(kind: LuaValueKind.Instance, typeName: type.Name)
                : LuaValueType.Unknown;
        }

        /// <summary>
        /// Finds the nearest <c>local name = expr</c>, <c>name = expr</c>, <c>local name: Type</c> or event handler
        /// parameter above <paramref name="beforeIndex"/> and infers its type. Scope-naive by design.
        /// </summary>
        private bool TryResolveLocal(string name, int beforeIndex, int depth, out LuaValueType value)
        {
            value = LuaValueType.Unknown;
            if (depth >= MaximumResolveDepth) return false;
            string text = _text;
            int line = Document.LineOf(text: text, index: Math.Max(val1: 0, val2: beforeIndex - 1));
            int lowest = Math.Max(val1: 0, val2: line - AssignmentSearchLines);
            int candidates = 0;
            for (; line >= lowest && candidates < MaximumCandidateLines; line--)
            {
                int start = Document.LineStart(text: text, line: line);
                int end = text.IndexOf(value: '\n', startIndex: start);
                if (end < 0) end = text.Length;
                end = Math.Min(val1: end, val2: beforeIndex);
                if (end <= start) continue;
                if (text.IndexOf(value: name, startIndex: start, count: end - start, comparisonType: StringComparison.Ordinal) < 0)
                    continue;
                candidates++;
                _lineTokens.Clear();
                LuaCodeLexer.LexLine(text: text, start: start, end: end, state: Document.StateAtLine(text: text, line: line),
                    tokens: _lineTokens);
                List<LuaLexToken> tokens = new();
                foreach (LuaLexToken token in _lineTokens)
                    if (token.Kind != LuaLexKind.Whitespace && token.Kind != LuaLexKind.Comment)
                        tokens.Add(item: token);
                for (int index = tokens.Count - 1; index >= 0; index--)
                {
                    LuaLexToken token = tokens[index: index];
                    if (token.Kind != LuaLexKind.Identifier || token.Length != name.Length ||
                        string.CompareOrdinal(strA: text, indexA: token.Start, strB: name, indexB: 0,
                            length: name.Length) != 0)
                        continue;
                    if (index > 0 && (IsTokenOperator(text: text, token: tokens[index: index - 1], symbol: '.') ||
                                      IsTokenOperator(text: text, token: tokens[index: index - 1], symbol: ':')))
                        continue;
                    if (TryAssignment(text: text, tokens: tokens, index: index, depth: depth, value: out value))
                        return true;
                    if (TryHandlerParameter(text: text, tokens: tokens, index: index, depth: depth, value: out value))
                        return true;
                }
            }

            return false;
        }

        private bool TryAssignment(string text, List<LuaLexToken> tokens, int index, int depth, out LuaValueType value,
            bool anyStatement = false)
        {
            value = LuaValueType.Unknown;
            int next = index + 1;
            bool localDeclaration = index > 0 && tokens[index: index - 1].Kind == LuaLexKind.Keyword &&
                                    ReadLexeme(text: text, start: tokens[index: index - 1].Start,
                                        length: tokens[index: index - 1].Length) == "local";
            if (localDeclaration && next < tokens.Count &&
                IsTokenOperator(text: text, token: tokens[index: next], symbol: ':') &&
                next + 1 < tokens.Count && tokens[index: next + 1].Kind == LuaLexKind.Identifier)
            {
                value = TypeOf(typeName: ReadLexeme(text: text, start: tokens[index: next + 1].Start,
                    length: tokens[index: next + 1].Length));
                return true;
            }

            if (next >= tokens.Count || !IsTokenOperator(text: text, token: tokens[index: next], symbol: '=')) return false;
            bool statementStart = anyStatement || index == 0 || localDeclaration;
            if (!statementStart) return false;
            List<Segment> buffer = _checkingAvailability ? RentCheckChain() : null;
            try
            {
                List<Segment> chain = ParseChainForward(text: text, tokens: tokens, start: next + 1, buffer: buffer);
                if (chain != null) value = Resolve(chain: chain, depth: depth + 1, beforeIndex: tokens[index: index].Start);
                return true;
            }
            finally
            {
                if (buffer != null) ReturnCheckChain(chain: buffer);
            }
        }

        private List<Segment> RentCheckChain() => _checkChains.Count == 0 ? new List<Segment>() : _checkChains.Pop();

        private void ReturnCheckChain(List<Segment> chain)
        {
            chain.Clear();
            _checkChains.Push(item: chain);
        }

        private bool TryHandlerParameter(string text, List<LuaLexToken> tokens, int index, int depth,
            out LuaValueType value)
        {
            value = LuaValueType.Unknown;
            int parameter = 0;
            int cursor = index - 1;
            while (cursor >= 0 && IsTokenOperator(text: text, token: tokens[index: cursor], symbol: ','))
            {
                if (cursor - 1 < 0 || tokens[index: cursor - 1].Kind != LuaLexKind.Identifier) return false;
                parameter++;
                cursor -= 2;
            }

            if (cursor < 2 || !IsTokenOperator(text: text, token: tokens[index: cursor], symbol: '(')) return false;
            LuaLexToken function = tokens[index: cursor - 1];
            if (function.Kind != LuaLexKind.Keyword ||
                text.Substring(startIndex: function.Start, length: function.Length) != "function") return false;
            if (!IsTokenOperator(text: text, token: tokens[index: cursor - 2], symbol: '(')) return false;
            int connect = cursor - 3;
            if (connect < 2 || tokens[index: connect].Kind != LuaLexKind.Identifier ||
                !IsTokenOperator(text: text, token: tokens[index: connect - 1], symbol: ':')) return false;
            string method = text.Substring(startIndex: tokens[index: connect].Start, length: tokens[index: connect].Length);
            if (method != "Connect" && method != "Once" && method != "ConnectParallel") return false;
            int eventIndex = connect - 2;
            if (tokens[index: eventIndex].Kind != LuaLexKind.Identifier || eventIndex < 2 ||
                !IsTokenOperator(text: text, token: tokens[index: eventIndex - 1], symbol: '.')) return false;
            List<Segment> receiver;
            if (ReferenceEquals(objA: tokens, objB: _significant))
            {
                receiver = ParseChainBackward(endIndex: eventIndex - 2);
            }
            else
            {
                List<LuaLexToken> savedSignificant = new(collection: _significant);
                try
                {
                    _significant.Clear();
                    _significant.AddRange(collection: tokens);
                    receiver = ParseChainBackward(endIndex: eventIndex - 2);
                }
                finally
                {
                    _significant.Clear();
                    _significant.AddRange(collection: savedSignificant);
                }
            }

            if (receiver == null) return true;
            LuaValueType owner = Resolve(chain: receiver, depth: depth + 1, beforeIndex: tokens[index: eventIndex].Start);
            if (owner.Kind != LuaValueKind.Instance || _catalog == null) return true;
            string eventName = text.Substring(startIndex: tokens[index: eventIndex].Start,
                length: tokens[index: eventIndex].Length);
            CodeApiMember member = _catalog.FindFirstMember(typeName: owner.TypeName, name: eventName, isStatic: false);
            if (member == null || member.Kind != CodeApiMemberKind.Event) return true;
            List<string> parameters = SplitParameters(parameters: member.Parameters);
            if (parameter >= parameters.Count) return true;
            int colon = parameters[index: parameter].IndexOf(value: ':');
            value = colon < 0 ? LuaValueType.Unknown : TypeOf(typeName: parameters[index: parameter].Substring(startIndex: colon + 1));
            return true;
        }

        private List<Segment> ParseChainForward(string text, List<LuaLexToken> tokens, int start, List<Segment> buffer)
        {
            if (start >= tokens.Count) return null;
            List<Segment> chain = buffer ?? new List<Segment>();
            LuaLexToken first = tokens[index: start];
            int index = start + 1;
            if (first.Kind == LuaLexKind.Identifier)
                chain.Add(item: new Segment
                    { Kind = SegmentKind.Name, Name = ReadLexeme(text: text, start: first.Start, length: first.Length) });
            else if (first.Kind == LuaLexKind.String || first.Kind == LuaLexKind.LongString)
                chain.Add(item: new Segment { Kind = SegmentKind.String });
            else return null;
            while (index < tokens.Count && chain.Count < MaximumSegments)
            {
                LuaLexToken token = tokens[index: index];
                if ((IsTokenOperator(text: text, token: token, symbol: '.') ||
                     IsTokenOperator(text: text, token: token, symbol: ':')) && index + 1 < tokens.Count &&
                    tokens[index: index + 1].Kind == LuaLexKind.Identifier)
                {
                    bool method = IsTokenOperator(text: text, token: token, symbol: ':');
                    chain.Add(item: new Segment
                    {
                        Kind = method ? SegmentKind.Method : SegmentKind.Field,
                        Name = ReadLexeme(text: text, start: tokens[index: index + 1].Start,
                            length: tokens[index: index + 1].Length)
                    });
                    index += 2;
                    continue;
                }

                if (IsTokenOperator(text: text, token: token, symbol: '('))
                {
                    Segment last = chain[index: chain.Count - 1];
                    last.Called = true;
                    if (index + 1 < tokens.Count && tokens[index: index + 1].Kind == LuaLexKind.String &&
                        tokens[index: index + 1].Closed && tokens[index: index + 1].Length >= 2)
                        last.FirstString = ReadLexeme(text: text, start: tokens[index: index + 1].Start + 1,
                            length: tokens[index: index + 1].Length - 2);
                    chain[index: chain.Count - 1] = last;
                    int depth = 0;
                    for (; index < tokens.Count; index++)
                    {
                        if (IsTokenOperator(text: text, token: tokens[index: index], symbol: '(')) depth++;
                        else if (IsTokenOperator(text: text, token: tokens[index: index], symbol: ')') && --depth == 0)
                            break;
                    }

                    if (index >= tokens.Count) return chain;
                    index++;
                    continue;
                }

                if (token.Kind == LuaLexKind.String && token.Closed && token.Length >= 2)
                {
                    Segment last = chain[index: chain.Count - 1];
                    last.Called = true;
                    last.FirstString = ReadLexeme(text: text, start: token.Start + 1, length: token.Length - 2);
                    chain[index: chain.Count - 1] = last;
                    index++;
                    continue;
                }

                break;
            }

            if (index >= tokens.Count) return chain;
            LuaLexToken following = tokens[index: index];
            string word = ReadLexeme(text: text, start: following.Start, length: following.Length);
            bool binary = following.Kind == LuaLexKind.Operator
                ? word != ";" && word != "," && word != ")" && word != "}"
                : following.Kind == LuaLexKind.Keyword && (word == "and" || word == "or");
            return binary ? null : chain;
        }

        private static bool IsTokenOperator(string text, LuaLexToken token, char symbol)
        {
            return token.Kind == LuaLexKind.Operator && token.Length == 1 && text[index: token.Start] == symbol;
        }

        private static string LineIndent(string text, int index)
        {
            int start = index;
            while (start > 0 && text[index: start - 1] != '\n') start--;
            int end = start;
            while (end < text.Length && (text[index: end] == ' ' || text[index: end] == '\t')) end++;
            return text.Substring(startIndex: start, length: end - start);
        }
    }
}
