using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>
    /// The search behind the <c>file</c> tool's <c>search</c>: which lines of the texts an agent works on (mod
    /// sources, skill documents) hold a pattern. Line numbers are those a read of the same text uses
    /// (<see cref="LuaModSourceEditor.LineStarts"/>), so a match can be passed on as a read's first line.
    /// </summary>
    public static class TextSearch
    {
        /// <summary>Most matching lines one search returns; the totals stay exact past it.</summary>
        public const int MaxMatchesReturned = 100;

        /// <summary>Most characters of one matching line that are returned.</summary>
        public const int MaxLineChars = 200;

        /// <summary>
        /// How long one search may run. It runs on the game's thread (the only one in a WebGL player), so a search
        /// across many long texts stops here and says what it did not reach.
        /// </summary>
        public static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(value: 250);

        private const string CutMark = " ...";

        /// <summary>
        /// A pattern ready to test lines against; null for a null or blank <paramref name="pattern"/>.
        /// </summary>
        public static Query Compile(string pattern)
        {
            return string.IsNullOrWhiteSpace(value: pattern) ? null : new Query(pattern: pattern);
        }

        /// <summary>
        /// One pattern, matched without regard to case. A line matches when it holds the pattern as plain text or
        /// when the pattern, read as a regular expression, matches it.
        /// </summary>
        /// <remarks>
        /// WHY both readings: a model sends plain text (<c>part.Position = </c>) as readily as an expression
        /// (<c>Instance\.new\(</c>), and plain text that happens to be a valid expression (<c>foo(bar)</c>) would
        /// otherwise find nothing without saying why.
        /// </remarks>
        public sealed class Query
        {
            // WHY a timeout: the expression comes from a model and runs on the game's thread; one that backtracks
            // without end must cost a frame, not the session.
            private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(value: 25);

            private readonly string _plain;
            private Regex _expression;

            internal Query(string pattern)
            {
                Pattern = pattern;
                _plain = pattern;
                try
                {
                    _expression = new Regex(pattern: pattern,
                        options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        matchTimeout: MatchTimeout);
                }
                catch (ArgumentException)
                {
                    _expression = null;
                    PlainTextOnly = true;
                }
            }

            /// <summary>The pattern as it was given.</summary>
            public string Pattern { get; }

            /// <summary>True when the pattern is not a valid regular expression, so it was matched as plain text only.</summary>
            public bool PlainTextOnly { get; private set; }

            /// <summary>
            /// True when the expression ran out of time on a line: that line and the ones after it were matched as
            /// plain text only, so lines only the expression would find are missing.
            /// </summary>
            public bool ExpressionTimedOut { get; private set; }

            /// <summary>True when <paramref name="line"/> matches.</summary>
            public bool IsMatch(string line)
            {
                if (line == null) return false;
                if (line.IndexOf(value: _plain, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (_expression == null) return false;

                try
                {
                    return _expression.IsMatch(input: line);
                }
                catch (RegexMatchTimeoutException)
                {
                    _expression = null;
                    ExpressionTimedOut = true;
                    return false;
                }
            }
        }

        /// <summary>The matches of one search over any number of texts, in the order the texts were scanned.</summary>
        public sealed class Results
        {
            private const int LinesBetweenClockReads = 32;

            private readonly Query _query;
            private readonly List<object> _files = new();
            private readonly List<object> _matches = new();
            private readonly List<string> _notSearched = new();
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private readonly TimeSpan _budget;

            /// <param name="query">What to look for.</param>
            public Results(Query query) : this(query: query, budget: DefaultBudget)
            {
            }

            /// <param name="query">What to look for.</param>
            /// <param name="budget">How long the scans together may run before the rest is left unsearched.</param>
            public Results(Query query, TimeSpan budget)
            {
                _query = query ?? throw new ArgumentNullException(paramName: nameof(query));
                _budget = budget;
            }

            /// <summary>Texts scanned so far, to their end or not.</summary>
            public int FilesSearched { get; private set; }

            /// <summary>True when the time ran out: the totals then cover only what was reached.</summary>
            public bool OutOfTime => _notSearched.Count > 0;

            /// <summary>Matching lines found so far, returned or not.</summary>
            public int TotalMatches { get; private set; }

            /// <summary>Scans <paramref name="text"/>, reported under <paramref name="filePath"/>.</summary>
            public void Scan(string filePath, string text)
            {
                if (_clock.Elapsed > _budget)
                {
                    _notSearched.Add(item: filePath);
                    return;
                }

                FilesSearched++;
                string source = text ?? "";
                IReadOnlyList<int> starts = LuaModSourceEditor.LineStarts(source: source);
                int inFile = 0;
                for (int index = 0; index < starts.Count; index++)
                {
                    if (index > 0 && index % LinesBetweenClockReads == 0 && _clock.Elapsed > _budget)
                    {
                        _notSearched.Add(item: filePath + " from line " +
                                               (index + 1).ToString(provider: CultureInfo.InvariantCulture));
                        break;
                    }

                    int start = starts[index: index];
                    int end = index + 1 < starts.Count ? starts[index: index + 1] : source.Length;
                    string line = source.Substring(startIndex: start, length: end - start)
                        .TrimEnd('\n', '\r');
                    if (!_query.IsMatch(line: line)) continue;

                    inFile++;
                    TotalMatches++;
                    if (_matches.Count < MaxMatchesReturned)
                        _matches.Add(item: new { file_path = filePath, line = index + 1, text = Shown(line: line) });
                }

                if (inFile > 0) _files.Add(item: new { file_path = filePath, matches = inFile });
            }

            /// <summary>The result as the model reads it. <paramref name="scope"/> names what was searched.</summary>
            public string ToJson(string scope)
            {
                return ToJson(scope: scope, note: null);
            }

            /// <param name="scope">Names what was searched.</param>
            /// <param name="note">A sentence the caller adds to the message (what it left out of the search); null for none.</param>
            public string ToJson(string scope, string note)
            {
                string where = string.IsNullOrWhiteSpace(value: scope) ? "" : " in " + scope.Trim();
                string searched = FilesSearched.ToString(provider: CultureInfo.InvariantCulture) +
                                  (FilesSearched == 1 ? " file" : " files") + " searched";
                // WHY said in the message: a total that may be low, or a pattern read another way than the model
                // meant, must not look like an exact answer.
                string caveats = "";
                bool incomplete = OutOfTime || _query.ExpressionTimedOut;
                if (_query.PlainTextOnly)
                    caveats += " The pattern is not a valid regular expression, so it was matched as plain text.";
                if (_query.ExpressionTimedOut)
                    caveats += " The expression took too long on a line: from there on only its plain text was " +
                               "matched, so lines may be missing. Search with a simpler pattern.";
                if (OutOfTime)
                    caveats += $" The search ran out of time and did not reach {_notSearched.Count} file(s) " +
                               "(not_searched): search them one at a time, or a narrower path.";
                if (!string.IsNullOrWhiteSpace(value: note)) caveats += " " + note.Trim();

                if (TotalMatches == 0)
                    return JsonConvert.SerializeObject(value: new
                    {
                        success = true,
                        message = (incomplete ? "No matching line was found in what was searched" : "No line") +
                                  $"{where} matches '{_query.Pattern}' ({searched})." + caveats,
                        data = new
                        {
                            total = 0, incomplete, files = _files, matches = _matches, not_searched = _notSearched
                        }
                    });

                int notShown = TotalMatches - _matches.Count;
                string message =
                    $"{TotalMatches} matching line(s) in {_files.Count} of the files{where} ({searched}).";
                if (notShown > 0)
                    message += $" The first {_matches.Count} are listed and {notShown} are not: search one file, or " +
                               "a more exact pattern, to see the rest.";
                return JsonConvert.SerializeObject(value: new
                {
                    success = true,
                    message = message + caveats,
                    data = new
                    {
                        total = TotalMatches, incomplete, not_listed = notShown, files = _files, matches = _matches,
                        not_searched = _notSearched
                    }
                });
            }

            private static string Shown(string line)
            {
                string trimmed = line.Trim();
                return trimmed.Length <= MaxLineChars
                    ? trimmed
                    : trimmed.Substring(startIndex: 0, length: MaxLineChars) + CutMark;
            }
        }
    }
}
