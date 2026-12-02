using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.CodeEditing
{
    public enum CodeApiIssueKind
    {
        /// <summary>Known official API this platform answers with a loud NOT_IMPLEMENTED stub.</summary>
        NotImplemented,

        /// <summary>Implemented, but refused here (authority or context).</summary>
        NotAvailableInContext,

        /// <summary>Deprecated API (reported only when <see cref="CodeApiCheckOptions.ReportDeprecated"/> is on).</summary>
        Deprecated,

        /// <summary>A class name <c>Instance.new</c> cannot create.</summary>
        UnknownClass,

        /// <summary>A name <c>GetService</c> does not know as a service.</summary>
        UnknownService,

        /// <summary><c>Enum.X</c> where X is no enum.</summary>
        UnknownEnum,

        /// <summary><c>Enum.X.Y</c> where Y is no item of X.</summary>
        UnknownEnumItem
    }

    /// <summary>One use of API that will fail when the code reaches it. Line and column are 1-based.</summary>
    public readonly struct CodeApiIssue
    {
        private readonly string _reason;

        public CodeApiIssue(CodeApiIssueKind kind, string identity, int line, int column, int start, int length)
            : this(kind: kind, identity: identity, line: line, column: column, start: start, length: length,
                reason: null)
        {
        }

        public CodeApiIssue(CodeApiIssueKind kind, string identity, int line, int column, int start, int length,
            string reason)
        {
            Kind = kind;
            Identity = identity ?? "";
            Line = line;
            Column = column;
            Start = start;
            Length = length;
            _reason = reason;
        }

        public CodeApiIssueKind Kind { get; }

        /// <summary>What was used, as written for the reader: <c>ViewportFrame</c>, <c>Part:GetMass</c>.</summary>
        public string Identity { get; }

        public int Line { get; }
        public int Column { get; }

        /// <summary>Index of the reported token in the checked source.</summary>
        public int Start { get; }

        public int Length { get; }

        /// <summary>What the catalog knows, in a few words.</summary>
        public string Reason => _reason ?? ReasonOf(kind: Kind);

        public static string ReasonOf(CodeApiIssueKind kind)
        {
            switch (kind)
            {
                case CodeApiIssueKind.NotImplemented: return "not implemented yet";
                case CodeApiIssueKind.NotAvailableInContext: return "not available in this context";
                case CodeApiIssueKind.Deprecated: return "deprecated";
                case CodeApiIssueKind.UnknownClass: return "not a class Instance.new can create";
                case CodeApiIssueKind.UnknownService: return "not a service";
                case CodeApiIssueKind.UnknownEnum: return "no such enum";
                default: return "no such enum item";
            }
        }
    }

    /// <summary>Per-request context and output limits supplied by the host.</summary>
    public readonly struct LuaApiCheckRequest
    {
        public LuaApiCheckRequest(Func<CodeApiMember, string> memberRefusal, int? maxIssues = null)
        {
            MemberRefusal = memberRefusal;
            MaxIssues = maxIssues.HasValue ? Math.Max(val1: 1, val2: maxIssues.Value) : (int?)null;
        }

        /// <summary>Returns a refusal reason for an otherwise available method call, or null to allow it.</summary>
        public Func<CodeApiMember, string> MemberRefusal { get; }

        /// <summary>When set, requests detailed diagnostics with at most this many retained rows.</summary>
        public int? MaxIssues { get; }
    }

    /// <summary>
    /// Settings of the static API check, read on every check: changing a property at runtime applies from the next
    /// load, run or keystroke. One instance may be shared by several checks.
    /// </summary>
    public sealed class CodeApiCheckOptions
    {
        public const int DefaultMaxIssues = 10;
        private int _maxIssues = DefaultMaxIssues;

        /// <summary>Master switch; off reports nothing.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Most issues kept (1-200); the rest are counted as "and N more".</summary>
        public int MaxIssues
        {
            get => _maxIssues;
            set => _maxIssues = Math.Max(val1: 1, val2: Math.Min(val1: 200, val2: value));
        }

        /// <summary>Also report deprecated API that still works; off by default.</summary>
        public bool ReportDeprecated { get; set; }
    }

    /// <summary>The issues of one check, in source order, at most <see cref="CodeApiCheckOptions.MaxIssues"/>.</summary>
    public sealed class CodeApiCheckResult
    {
        public static readonly CodeApiCheckResult Empty = new(issues: Array.Empty<CodeApiIssue>(), totalCount: 0);

        public CodeApiCheckResult(IReadOnlyList<CodeApiIssue> issues, int totalCount)
        {
            Issues = issues ?? Array.Empty<CodeApiIssue>();
            TotalCount = Math.Max(val1: totalCount, val2: Issues.Count);
        }

        public IReadOnlyList<CodeApiIssue> Issues { get; }

        /// <summary>Every issue found, kept or not.</summary>
        public int TotalCount { get; }

        public bool HasIssues => TotalCount > 0;

        /// <summary>
        /// A short English warning for a tool result, or empty: <c>uses API not available here: ViewportFrame (line
        /// 12), Motor6D.Transform (line 40); it raises NOT_IMPLEMENTED when reached.</c>
        /// </summary>
        public string Describe() => Describe(maxIssues: Issues.Count);

        internal string Describe(int maxIssues)
        {
            if (!HasIssues) return "";
            int count = Math.Min(val1: maxIssues, val2: Issues.Count);
            StringBuilder text = new();
            AppendGroup(text: text, lead: "uses API not available here: ",
                tail: "; it raises NOT_IMPLEMENTED when reached",
                count: count, accepts: kind => kind == CodeApiIssueKind.NotImplemented, note: _ => null);
            AppendGroup(text: text, lead: "uses API not available in this context: ", tail: "", count: count,
                accepts: kind => kind == CodeApiIssueKind.NotAvailableInContext, note: issue => issue.Reason);
            AppendGroup(text: text, lead: "unknown names: ", tail: "", count: count,
                accepts: kind => kind == CodeApiIssueKind.UnknownClass || kind == CodeApiIssueKind.UnknownService ||
                                 kind == CodeApiIssueKind.UnknownEnum || kind == CodeApiIssueKind.UnknownEnumItem,
                note: issue => issue.Reason);
            AppendGroup(text: text, lead: "deprecated: ", tail: "", count: count,
                accepts: kind => kind == CodeApiIssueKind.Deprecated,
                note: _ => null);
            int more = TotalCount - count;
            if (more > 0)
                text.Append(value: "; and ").Append(value: more.ToString(provider: CultureInfo.InvariantCulture))
                    .Append(value: " more");
            return text.Append(value: '.').ToString();
        }

        private void AppendGroup(StringBuilder text, string lead, string tail, int count, Func<CodeApiIssueKind, bool> accepts,
            Func<CodeApiIssue, string> note)
        {
            List<string> order = null;
            Dictionary<string, (CodeApiIssue Issue, List<int> Lines)> grouped = null;
            for (int index = 0; index < count; index++)
            {
                CodeApiIssue issue = Issues[index: index];
                if (!accepts(arg: issue.Kind)) continue;
                order ??= new List<string>();
                grouped ??= new Dictionary<string, (CodeApiIssue Issue, List<int> Lines)>(comparer: StringComparer.Ordinal);
                if (!grouped.TryGetValue(key: issue.Identity, value: out (CodeApiIssue Issue, List<int> Lines) entry))
                {
                    entry = (issue, new List<int>());
                    grouped.Add(key: issue.Identity, value: entry);
                    order.Add(item: issue.Identity);
                }

                if (!entry.Lines.Contains(item: issue.Line)) entry.Lines.Add(item: issue.Line);
            }

            if (order == null) return;
            if (text.Length > 0) text.Append(value: "; ");
            text.Append(value: lead);
            for (int index = 0; index < order.Count; index++)
            {
                (CodeApiIssue issue, List<int> lines) = grouped[key: order[index: index]];
                if (index > 0) text.Append(value: ", ");
                text.Append(value: order[index: index]).Append(value: lines.Count == 1 ? " (line " : " (lines ");
                for (int line = 0; line < lines.Count && line < 3; line++)
                {
                    if (line > 0) text.Append(value: ", ");
                    text.Append(value: lines[index: line].ToString(provider: CultureInfo.InvariantCulture));
                }

                if (lines.Count > 3) text.Append(value: ", ...");
                string extra = note(arg: issue);
                if (!string.IsNullOrEmpty(value: extra)) text.Append(value: ", ").Append(value: extra);
                text.Append(value: ')');
            }

            text.Append(value: tail);
        }
    }

    /// <summary>
    /// A static check of Lua source against the API this platform implements: uses that will raise when reached.
    /// Conservative: it reports only what its inference is sure about and skips strings, comments and unknown
    /// receivers. It never blocks anything; callers append its text as a warning.
    /// </summary>
    public interface ILuaApiAvailabilityCheck
    {
        CodeApiCheckOptions Options { get; }
        CodeApiCheckResult Check(string source);

        /// <summary>Checks with host policy and request-specific bounds. Legacy checkers keep their original behavior.</summary>
        CodeApiCheckResult Check(string source, LuaApiCheckRequest request)
        {
            return Check(source: source);
        }

        /// <summary>
        /// Checks with an optional cooperative yield between bounded slices. A checker that supports pacing should
        /// invoke <paramref name="nextSlice"/> as needed. Legacy checkers use their synchronous implementation.
        /// </summary>
        ValueTask<CodeApiCheckResult> CheckAsync(string source, LuaApiCheckRequest request,
            Func<CancellationToken, ValueTask> nextSlice, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<CodeApiCheckResult>(result: Check(source: source, request: request));
        }
    }

    /// <summary>Optional profile capability: run the API check and mark its findings in the next highlight.</summary>
    public interface ICodeIssueMarker
    {
        CodeApiCheckResult MarkIssues(string text);
    }

    /// <summary>The engine-free Lua check over a <see cref="CodeApiCatalog"/>; it keeps its own document cache.</summary>
    public sealed class LuaApiAvailabilityChecker : ILuaApiAvailabilityCheck
    {
        private readonly LuaCompletionProvider _provider;
        private readonly object _gate = new();
        private CodeApiCheckOptions _options;
        private PacedCheck _firstPacedCheck;
        private PacedCheck _secondPacedCheck;

        public LuaApiAvailabilityChecker(CodeApiCatalog catalog, CodeApiCheckOptions options = null)
        {
            _provider = new LuaCompletionProvider(catalog: catalog);
            _options = options ?? new CodeApiCheckOptions();
        }

        /// <summary>The catalog checked against; replace it to follow API that became real.</summary>
        public CodeApiCatalog Catalog
        {
            get => _provider.Catalog;
            set => _provider.Catalog = value;
        }

        public CodeApiCheckOptions Options
        {
            get => _options;
            set => _options = value ?? new CodeApiCheckOptions();
        }

        public CodeApiCheckResult Check(string source)
        {
            return Check(source: source, request: default);
        }

        /// <summary>Checks the same API with the current host's refusal reason for a known method call.</summary>
        public CodeApiCheckResult Check(string source, Func<CodeApiMember, string> memberRefusal,
            bool allIssues = false)
        {
            lock (_gate)
            {
                return _provider.CheckAvailability(text: source, options: _options, memberRefusal: memberRefusal,
                    allIssues: allIssues);
            }
        }

        /// <inheritdoc />
        public CodeApiCheckResult Check(string source, LuaApiCheckRequest request)
        {
            lock (_gate)
            {
                return _provider.CheckAvailability(text: source, options: _options, memberRefusal: request.MemberRefusal,
                    allIssues: request.MaxIssues.HasValue, maxIssues: request.MaxIssues);
            }
        }

        /// <inheritdoc />
        public ValueTask<CodeApiCheckResult> CheckAsync(string source, LuaApiCheckRequest request,
            Func<CancellationToken, ValueTask> nextSlice, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (nextSlice == null)
                return new ValueTask<CodeApiCheckResult>(result: Check(source: source, request: request));

            return CheckPacedAsync(source: source, request: request, nextSlice: nextSlice,
                cancellationToken: cancellationToken);
        }

        private async ValueTask<CodeApiCheckResult> CheckPacedAsync(string source, LuaApiCheckRequest request,
            Func<CancellationToken, ValueTask> nextSlice, CancellationToken cancellationToken)
        {
            PacedCheck lease;
            lock (_gate)
            {
                CodeApiCatalog catalog = Catalog;
                lease = _firstPacedCheck ?? new PacedCheck(catalog: catalog);
                _firstPacedCheck = _secondPacedCheck;
                _secondPacedCheck = null;
                if (!ReferenceEquals(objA: lease.Provider.Catalog, objB: catalog))
                    lease.Provider.Catalog = catalog;
                CodeApiCheckOptions current = Options;
                lease.Options.Enabled = current.Enabled;
                lease.Options.MaxIssues = current.MaxIssues;
                lease.Options.ReportDeprecated = current.ReportDeprecated;
            }

            try
            {
                return await lease.Provider.CheckAvailabilityAsync(text: source, options: lease.Options,
                    memberRefusal: request.MemberRefusal, maxIssues: request.MaxIssues, nextSlice: nextSlice,
                    cancellationToken: cancellationToken);
            }
            finally
            {
                lock (_gate)
                {
                    if (_firstPacedCheck == null)
                        _firstPacedCheck = lease;
                    else if (_secondPacedCheck == null)
                        _secondPacedCheck = lease;
                }
            }
        }

        private sealed class PacedCheck
        {
            public PacedCheck(CodeApiCatalog catalog)
            {
                Provider = new LuaCompletionProvider(catalog: catalog);
            }

            public LuaCompletionProvider Provider { get; }
            public CodeApiCheckOptions Options { get; } = new();
        }
    }
}
