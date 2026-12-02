using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace CoreAI.Benchmarking
{
    /// <summary>Restores evidence omitted by early public report JSON from its Markdown and tool trace companions.</summary>
    public static class BenchmarkLegacyReportEvidence
    {
        public static void Restore(BenchmarkTargetState state, string markdown, string toolTraceJsonl)
        {
            bool markdownProvided = markdown != null;
            markdown ??= "";
            Dictionary<string, List<TraceCall>> calls = ParseCalls(jsonl: toolTraceJsonl);
            HashSet<string> assignable = new(collection: state.Results.GroupBy(result => result.ScenarioId)
                .Where(group => group.Count() == 1).Select(group => group.Key), comparer: StringComparer.Ordinal);
            state.PreservedToolTraceJsonl = string.Concat(values: calls
                .Where(pair => !assignable.Contains(item: pair.Key))
                .SelectMany(pair => pair.Value).Select(call => call.Raw));
            Dictionary<string, Queue<string[]>> statistics = new(comparer: StringComparer.Ordinal);
            Dictionary<string, Queue<double>> efficiency = new(comparer: StringComparer.Ordinal);
            foreach (string line in markdown.Split(separator: '\n'))
            {
                if (!line.StartsWith(value: "| ", comparisonType: StringComparison.Ordinal)) continue;
                string[] cells = line.Split(separator: '|').Select(cell => cell.Trim()).ToArray();
                if (cells.Length != 9) continue;
                Match score = Regex.Match(input: cells[4], pattern: @"^[0-9.]+ \(([0-9.]+)\)$");
                if (score.Success)
                {
                    if (!efficiency.TryGetValue(key: cells[1], value: out Queue<double> bonuses))
                        efficiency[key: cells[1]] = bonuses = new Queue<double>();
                    bonuses.Enqueue(item: double.Parse(s: score.Groups[groupnum: 1].Value,
                        provider: CultureInfo.InvariantCulture));
                    continue;
                }

                if (!int.TryParse(s: cells[4], result: out int _)) continue;
                if (!statistics.TryGetValue(key: cells[1], value: out Queue<string[]> rows))
                    statistics[key: cells[1]] = rows = new Queue<string[]>();
                rows.Enqueue(item: cells);
            }

            List<ScenarioResult> failedRows = state.Results.Where(predicate: HasFailure).ToList();
            Dictionary<ScenarioResult, string> failures = Sections(markdown: markdown,
                sectionHeading: "## Failed checkpoints",
                rows: failedRows, header: BenchmarkReportFormatter.FailureHeading, legacyFailure: true);
            Dictionary<ScenarioResult, string> sessions = Sections(markdown: markdown,
                sectionHeading: "## Full model session",
                rows: state.Results, header: BenchmarkReportFormatter.SessionHeading);
            HashSet<string> explicitSceneIds = new(collection: state.Results.Where(result =>
                    result.SceneScreenshotPng != null &&
                    result.SceneScreenshotPng.Length > 0).Select(result => result.ScenarioId),
                comparer: StringComparer.Ordinal);
            HashSet<string> completeLegacyScenes = new(comparer: StringComparer.Ordinal);
            foreach (IGrouping<string, ScenarioResult> repeats in state.Results.GroupBy(result => result.ScenarioId)
                         .Where(group => group.Count() > 1))
            {
                if (explicitSceneIds.Contains(item: repeats.Key)) continue;
                ScenarioResult first = repeats.First();
                string oldHeading = $"### {first.Group} \u00b7 {first.ScenarioName} \u2014 ";
                int unsuffixed = Regex.Matches(input: markdown,
                    pattern: @"(?m)^" + Regex.Escape(str: oldHeading) + @"[^\r\n]+\r?$").Count;
                int suffixed = repeats.Count(result =>
                    result.Repetition > 1 && HasScene(markdown: markdown, result: result));
                if (unsuffixed == 0) continue;
                if (unsuffixed == repeats.Count() && suffixed == 0) completeLegacyScenes.Add(item: repeats.Key);
                else if (unsuffixed != 1 || suffixed != repeats.Count() - 1)
                    throw new InvalidDataException(
                        message:
                        $"Cannot repair report: original scene repetition is ambiguous for {repeats.Key}; the legacy report did not record which run had a screenshot.");
            }

            ScenarioResult hero = BenchmarkArtifactRecovery.FindFreeBuildHeroResult(results: state.Results);
            List<ScenarioResult> sceneRows = state.Results.Where(result => !ReferenceEquals(objA: result, objB: hero))
                .Where(result =>
                    explicitSceneIds.Contains(item: result.ScenarioId)
                        ? result.SceneScreenshotPng != null && result.SceneScreenshotPng.Length > 0
                        : completeLegacyScenes.Contains(item: result.ScenarioId) ||
                          HasScene(markdown: markdown, result: result)).ToList();
            Dictionary<ScenarioResult, string> scenes = Sections(markdown: markdown,
                sectionHeading: "Scene screenshots",
                rows: sceneRows, header: BenchmarkReportFormatter.SceneHeading, legacyFailure: false, contains: true,
                legacySceneIds: completeLegacyScenes);
            foreach (ScenarioResult result in state.Results)
            {
                JObject row = BenchmarkJson.ParseObject(json: result.ImportedJson);
                bool unique = assignable.Contains(item: result.ScenarioId);
                if (unique && calls.TryGetValue(key: result.ScenarioId, value: out List<TraceCall> trace))
                {
                    if (row[propertyName: "failedToolCalls"] == null)
                        result.FailedToolCalls =
                            trace.Count(call => (string)call.Data[propertyName: "status"] == "failed");
                    if (row[propertyName: "invalidCommands"] == null)
                        result.InvalidCommands = trace.Sum(call => InvalidCommands(call: call.Data));
                    result.ToolTraceJsonl = string.Concat(values: trace.Select(call => call.Raw));
                }

                if (statistics.TryGetValue(key: result.ScenarioName, value: out Queue<string[]> stats) &&
                    stats.Count > 0)
                {
                    string[] cells = stats.Dequeue();
                    if (row[propertyName: "failedToolCalls"] == null)
                        result.FailedToolCalls = int.Parse(s: cells[5], provider: CultureInfo.InvariantCulture);
                    if (row[propertyName: "invalidCommands"] == null)
                        result.InvalidCommands = int.Parse(s: cells[6], provider: CultureInfo.InvariantCulture);
                    if (row[propertyName: "tokensFromProvider"] == null)
                        result.TokensFromProvider =
                            !cells[7].StartsWith(value: "~", comparisonType: StringComparison.Ordinal);
                }
                else if (row[propertyName: "tokensFromProvider"] == null)
                {
                    result.TokensFromProvider =
                        result.ProviderPromptTokens.HasValue || result.ProviderCompletionTokens.HasValue;
                }

                if (efficiency.TryGetValue(key: result.ScenarioName, value: out Queue<double> savedBonuses) &&
                    savedBonuses.Count > 0)
                {
                    double savedEfficiency = savedBonuses.Dequeue();
                    if (row[propertyName: "efficiencyBonus"] == null)
                    {
                        GoalScore score = result.Score;
                        result.Score = GoalScore.Restore(checkpointScore: score.CheckpointScore,
                            penalties: score.Penalties, hardCap: score.HardCap,
                            judgeScore: score.JudgeScore, judgeWeight: score.JudgeWeight, mergedBase: score.MergedBase,
                            correctnessBonus: (double?)row[propertyName: "correctnessBonus"] ??
                                              Math.Max(val1: 0, val2: score.Bonus - savedEfficiency),
                            tokenBonus: score.TokenBonus, timeBonus: score.TimeBonus, efficiencyBonus: savedEfficiency,
                            bonus: score.Bonus, @base: score.Base, total: score.Total,
                            classification: score.Classification);
                    }
                }

                result.ImportedFailureMarkdown =
                    failures.TryGetValue(key: result, value: out string failure) ? failure : "";
                result.ImportedSessionMarkdown =
                    sessions.TryGetValue(key: result, value: out string session) ? session : "";
                result.ImportedSceneMarkdown = scenes.TryGetValue(key: result, value: out string scene) ? scene : "";
                if (markdownProvided && result.Attribution != FailureAttribution.Environment)
                {
                    string missing = result.ImportedSessionMarkdown.Length == 0 ? "session" :
                        failures.ContainsKey(key: result) || !failedRows.Contains(item: result) ? "" :
                        "failure section";
                    if (missing.Length == 0 && sceneRows.Contains(item: result) &&
                        result.ImportedSceneMarkdown.Length == 0)
                        missing = "scene section";
                    if (missing.Length > 0)
                        throw new InvalidDataException(
                            message:
                            $"Cannot repair report: original {missing} is missing for {result.ScenarioId} ({result.ScenarioName}, run {result.Repetition}).");
                }

                if (result.ImportedSessionMarkdown.Length > 0)
                {
                    string sessionBody = result.ImportedSessionMarkdown.TrimStart('\r', '\n');
                    int newline = sessionBody.IndexOf(value: '\n');
                    result.SessionTranscript = sessionBody.Substring(startIndex: newline + 1).Trim('\r', '\n');
                }

                if (result.ImportedSceneMarkdown.Length > 0)
                {
                    Match caption = Regex.Match(input: result.ImportedSceneMarkdown, pattern: @"(?m)^_(.+)_\r?$");
                    if (caption.Success) result.WhatItChecks = caption.Groups[groupnum: 1].Value;
                }

                if (row[propertyName: "penaltyDetails"] == null && result.ImportedFailureMarkdown.Length > 0)
                {
                    List<BenchmarkPenalty> penalties = new();
                    foreach (Match penalty in Regex.Matches(input: result.ImportedFailureMarkdown,
                                 pattern: @"(?m)^- [−-]([0-9.]+) penalty: (.*)\r?$"))
                        penalties.Add(item: new BenchmarkPenalty(
                            reason: penalty.Groups[groupnum: 2].Value.TrimEnd(trimChar: '\r'),
                            points: double.Parse(s: penalty.Groups[groupnum: 1].Value,
                                provider: CultureInfo.InvariantCulture)));
                    result.Penalties = penalties;
                }
            }
        }

        private sealed class TraceCall
        {
            public JObject Data;
            public string Raw;
        }

        private static Dictionary<string, List<TraceCall>> ParseCalls(string jsonl)
        {
            Dictionary<string, List<TraceCall>> calls = new(comparer: StringComparer.Ordinal);
            foreach (Match line in Regex.Matches(input: jsonl ?? "", pattern: @"[^\n]*\n|[^\n]+$"))
            {
                if (string.IsNullOrWhiteSpace(value: line.Value)) continue;
                JObject call = BenchmarkJson.ParseObject(json: line.Value);
                string id = (string)call[propertyName: "scenarioId"] ?? "";
                if (!calls.TryGetValue(key: id, value: out List<TraceCall> entries))
                    calls[key: id] = entries = new List<TraceCall>();
                entries.Add(item: new TraceCall { Data = call, Raw = line.Value });
            }

            return calls;
        }

        private static int InvalidCommands(JObject call)
        {
            if ((string)call[propertyName: "name"] != "world_command") return 0;
            try
            {
                JObject arguments = BenchmarkJson.ParseObject(json: (string)call[propertyName: "arguments"] ?? "{}");
                string action = (string)arguments[propertyName: "action"] ?? "";
                if (action.Length == 0) return 1;
                string target = (string)arguments[propertyName: "targetName"] ?? "";
                string prefab = (string)arguments[propertyName: "prefabKeyOrName"] ?? "";
                if (action == "spawn") return target.Length == 0 && prefab.Length == 0 ? 1 : 0;
                if (action != "spawn_batch") return 0;
                JArray items = arguments[propertyName: "items"] as JArray;
                if (items == null || items.Count == 0) return 1;
                return items.Count(item =>
                    string.IsNullOrWhiteSpace(value: (string)(item as JObject)?["name"]) &&
                    string.IsNullOrWhiteSpace(value: (string)(item as JObject)?["prefabKey"]) &&
                    target.Length == 0 && prefab.Length == 0);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return 1;
            }
        }

        private static bool HasFailure(ScenarioResult result)
        {
            return !string.IsNullOrEmpty(value: result.Failure) ||
                   result.Checkpoints.Any(checkpoint => !checkpoint.Passed);
        }

        private static bool HasScene(string markdown, ScenarioResult result)
        {
            string heading = BenchmarkReportFormatter.SessionHeading(result: result) + " \u2014 ";
            return (result.SceneScreenshotPng != null && result.SceneScreenshotPng.Length > 0) ||
                   Regex.IsMatch(input: markdown, pattern: @"(?m)^" + Regex.Escape(str: heading) + @"[^\r\n]+\r?$");
        }

        private static Dictionary<ScenarioResult, string> Sections(string markdown, string sectionHeading,
            IEnumerable<ScenarioResult> rows, Func<ScenarioResult, string> header, bool legacyFailure = false,
            bool contains = false,
            HashSet<string> legacySceneIds = null)
        {
            Dictionary<ScenarioResult, string> sections = new();
            Match heading = Regex.Match(input: markdown, pattern: contains
                ? @"(?m)^## [^\r\n]*" + Regex.Escape(str: sectionHeading) + @"\r?$"
                : @"(?m)^" + Regex.Escape(str: sectionHeading) + @"\r?$");
            if (!heading.Success) return sections;
            int begin = heading.Index + heading.Length;
            int end = markdown.Length;
            Match boundary = Regex.Match(input: markdown.Substring(startIndex: begin),
                pattern:
                @"(?<newline>\r?\n)(?:\r?\n)+(?:---\r?\n## (?:Full model session|[^\r\n]*Scene screenshots)\r?$|\[Tool-call arguments and result previews|\[Replay the model's complete G6 Lua calls\])",
                options: RegexOptions.Multiline);
            if (boundary.Success) end = begin + boundary.Index + boundary.Groups[groupname: "newline"].Length;
            List<KeyValuePair<ScenarioResult, int>> starts = new();
            int cursor = begin;
            foreach (ScenarioResult row in rows)
            {
                string expected = header(arg: row);
                Match found = Regex.Match(input: markdown.Substring(startIndex: cursor, length: end - cursor),
                    pattern: @"(?m)^" + Regex.Escape(str: expected) + @"\r?$");
                if (!found.Success && contains)
                {
                    string scenePrefix = BenchmarkReportFormatter.SessionHeading(result: row) + " \u2014 ";
                    found = Regex.Match(input: markdown.Substring(startIndex: cursor, length: end - cursor),
                        pattern: @"(?m)^" + Regex.Escape(str: scenePrefix) + @"[^\r\n]+\r?$");
                    if (!found.Success && ((row.SceneScreenshotPng != null && row.SceneScreenshotPng.Length > 0) ||
                                           (legacySceneIds != null && legacySceneIds.Contains(item: row.ScenarioId))))
                        found = Regex.Match(input: markdown.Substring(startIndex: cursor, length: end - cursor),
                            pattern: @"(?m)^" +
                                     Regex.Escape(str: $"### {row.Group} \u00b7 {row.ScenarioName} \u2014 ") +
                                     @"[^\r\n]+\r?$");
                }

                if (!found.Success && legacyFailure)
                    found = Regex.Match(input: markdown.Substring(startIndex: cursor, length: end - cursor),
                        pattern: @"(?m)^" + Regex.Escape(str: "### " + row.ScenarioName) + @"\r?$");
                if (!found.Success) continue;
                int position = cursor + found.Index;
                int newlineLength = position >= 2 && markdown[index: position - 2] == '\r' ? 2 : 1;
                int start = position > begin && markdown[index: position - 1] == '\n' &&
                            position > newlineLength && markdown[index: position - newlineLength - 1] == '\n'
                    ? position - newlineLength
                    : position;
                starts.Add(item: new KeyValuePair<ScenarioResult, int>(key: row, value: start));
                cursor = position + found.Length;
            }

            for (int index = 0; index < starts.Count; index++)
            {
                int next = index + 1 < starts.Count ? starts[index: index + 1].Value : end;
                sections[key: starts[index: index].Key] = markdown.Substring(startIndex: starts[index: index].Value,
                    length: next - starts[index: index].Value);
            }

            return sections;
        }
    }
}
