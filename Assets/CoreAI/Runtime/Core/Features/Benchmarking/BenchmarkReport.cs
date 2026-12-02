using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Benchmarking
{
    /// <summary>
    /// Reproducibility metadata captured once per run: which model/config produced these numbers.
    /// </summary>
    public sealed class BenchmarkRunMetadata
    {
        public string RunId { get; set; } = string.Empty;
        public string TimestampUtc { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public string Backend { get; set; } = string.Empty;
        public bool NativeToolCalling { get; set; }
        public bool Streaming { get; set; }
        public int MaxParallelToolCalls { get; set; }

        /// <summary>The explicit sampling temperature; null means the provider/model default.</summary>
        public float? Temperature { get; set; }

        /// <summary>
        /// The <c>reasoning_effort</c> sent to the provider (none, low, medium, high, xhigh); empty when the
        /// run left it to the provider default.
        /// </summary>
        public string ReasoningEffort { get; set; } = string.Empty;

        public int Repetitions { get; set; } = 1;
        public string UnityVersion { get; set; } = string.Empty;
        public string SuiteVersion { get; set; } = string.Empty;

        /// <summary>Normalized inactivity ceiling used for deadline attribution; null for older reports.</summary>
        public double? ProviderStallSeconds { get; set; }

        /// <summary>Process segments; a crashed segment's duration is a checkpointed lower bound.</summary>
        public List<BenchmarkRunSegment> Segments { get; set; } = new();

        public bool Resumed => Segments.Count > 1;
        public double TotalWallSeconds => Segments.Sum(s => s.WallSeconds);
    }

    /// <summary>
    /// Aggregated benchmark run: the metadata plus every <see cref="ScenarioResult"/>. Aggregates are
    /// computed over <see cref="Base"/> scores (the comparable number); bonus is reported separately.
    /// When a scenario is run multiple times, callers should add each repetition and read the
    /// per-scenario mean (average) via <see cref="MeanBaseByScenario"/>.
    /// </summary>
    public sealed class BenchmarkReport
    {
        public BenchmarkRunMetadata Metadata { get; set; } = new();
        public List<ScenarioResult> Results { get; } = new();

        /// <summary>Legacy aggregate trace retained separately because old reports do not identify each call's result row.</summary>
        public string PreservedToolTraceJsonl { get; set; } = "";

        /// <summary>Original aggregate values and their reconstruction baseline preserve legacy rounding for unchanged contributions.</summary>
        public string OriginalSummaryJson { get; set; } = "";

        public string BaselineSummaryJson { get; set; } = "";

        /// <summary>Keeps original aggregate numbers whenever their underlying reconstructed contribution has not changed.</summary>
        public string PreserveSummary(string outputJson)
        {
            if (string.IsNullOrEmpty(value: OriginalSummaryJson) || string.IsNullOrEmpty(value: BaselineSummaryJson))
                return outputJson;
            JObject original = BenchmarkJson.ParseObject(json: OriginalSummaryJson);
            JObject baseline = BenchmarkJson.ParseObject(json: BaselineSummaryJson);
            JObject output = BenchmarkJson.ParseObject(json: outputJson);
            JObject current = (JObject)output[propertyName: "summary"];
            PreserveUnchanged(current: current, baseline: baseline, original: original);
            const string prefix = "\"summary\":";
            int start = outputJson.IndexOf(value: prefix, comparisonType: StringComparison.Ordinal) + prefix.Length;
            int end = outputJson.IndexOf(value: ",\"results\":", startIndex: start,
                comparisonType: StringComparison.Ordinal);
            return outputJson.Substring(startIndex: 0, length: start) + current.ToString(formatting: Formatting.None) +
                   outputJson.Substring(startIndex: end);
        }

        private static void PreserveUnchanged(JObject current, JObject baseline, JObject original)
        {
            foreach (JProperty property in current.Properties().ToArray())
            {
                JToken before = baseline[propertyName: property.Name];
                JToken saved = original[propertyName: property.Name];
                if (before == null || saved == null) continue;
                if (property.Value is JObject child && before is JObject beforeChild && saved is JObject savedChild)
                    PreserveUnchanged(current: child, baseline: beforeChild, original: savedChild);
                else if (JToken.DeepEquals(t1: property.Value, t2: before)) property.Value = saved.DeepClone();
            }
        }

        public void Add(ScenarioResult result)
        {
            if (result != null) Results.Add(item: result);
        }

        /// <summary>
        /// Results that actually measure the model — excludes <see cref="FailureAttribution.Environment"/>
        /// (provider/transport crashes), <see cref="FailureAttribution.Framework"/> (harness bugs), and
        /// <see cref="FailureAttribution.NotGraded"/> (deliberately excluded, e.g. a fully custom-prompt
        /// free-build), so infrastructure flakiness or an operator override never corrupts the model's
        /// score. Those runs are still reported in the tool stats, sessions, and screenshots.
        /// </summary>
        private IEnumerable<ScenarioResult> GradedResults =>
            Results.Where(r => !r.ExcludeFromScoring && !r.Interrupted
                                                     && r.Attribution != FailureAttribution.Environment
                                                     && r.Attribution != FailureAttribution.Framework
                                                     && r.Attribution != FailureAttribution.NotGraded);

        /// <summary>
        /// One row per distinct scenario that produced a real model measurement, aggregated across
        /// repetitions via the MEAN (average) base score over its repetitions. Suite-level numbers are
        /// computed from these.
        /// </summary>
        public IReadOnlyList<ScenarioSummary> Scenarios()
        {
            List<ScenarioSummary> summaries = new();
            foreach (IGrouping<string, ScenarioResult> group in GradedResults.GroupBy(r => r.ScenarioId))
            {
                double meanBase = group.Average(r => r.Score.Base);
                double meanBonus = group.Average(r => r.Score.Bonus);
                ScenarioResult any = group.First();
                summaries.Add(item: new ScenarioSummary
                {
                    ScenarioId = group.Key,
                    Name = any.ScenarioName,
                    Group = any.Group,
                    Extreme = group.Any(r => r.Extreme),
                    Repetitions = group.Count(),
                    MeanBase = meanBase,
                    MeanBonus = meanBonus,
                    Spread = group.Max(r => r.Score.Base) - group.Min(r => r.Score.Base),
                    Classification = Classify(meanBase: meanBase, mandatoryGatesPassed: group.All(r =>
                        !r.Checkpoints.Any(cp => cp.Mandatory && !cp.Passed)))
                });
            }

            return summaries;
        }

        private static BenchmarkClassification Classify(double meanBase, bool mandatoryGatesPassed)
        {
            if (meanBase >= GoalScore.PassBase && mandatoryGatesPassed) return BenchmarkClassification.Pass;

            return meanBase >= GoalScore.PartialBase
                ? BenchmarkClassification.Partial
                : BenchmarkClassification.Fail;
        }

        /// <summary>Suite score: mean of the per-scenario mean (average) base scores.</summary>
        public double SuiteBaseScore
        {
            get
            {
                IReadOnlyList<ScenarioSummary> s = Scenarios();
                return s.Count == 0 ? 0 : s.Average(x => x.MeanBase);
            }
        }

        /// <summary>Number of distinct graded scenarios (both tiers) behind <see cref="SuiteBaseScore"/>.</summary>
        public int ScenarioCount => Scenarios().Count;

        /// <summary>
        /// False when no result measured the model (every one was Environment, Framework, NotGraded, excluded or
        /// interrupted). Such a run has no score: <see cref="SuiteBaseScore"/> reads 0 only because the mean of
        /// nothing is reported as 0, so renderers show it unrated instead of as a model that scored zero.
        /// </summary>
        public bool HasGradedScenarios => GradedResults.Any();

        /// <summary>
        /// Regular-tier score: mean of the per-scenario mean base over the graded scenarios that are not
        /// extreme. 0 when the run graded none.
        /// </summary>
        public double RegularBaseScore => MeanOf(scenarios: Scenarios().Where(s => !s.Extreme));

        /// <summary>Number of distinct graded regular-tier scenarios behind <see cref="RegularBaseScore"/>.</summary>
        public int RegularScenarioCount => Scenarios().Count(s => !s.Extreme);

        /// <summary>
        /// Extreme-tier sub-score: mean of the per-scenario mean base over the graded extreme scenarios, with
        /// the same repetition averaging and Environment/Framework/NotGraded exclusions as the suite score.
        /// 0 when the run graded none; check <see cref="HasExtreme"/> before showing it.
        /// </summary>
        public double ExtremeBaseScore => MeanOf(scenarios: Scenarios().Where(s => s.Extreme));

        /// <summary>Number of distinct graded extreme scenarios behind <see cref="ExtremeBaseScore"/>.</summary>
        public int ExtremeScenarioCount => Scenarios().Count(s => s.Extreme);

        /// <summary>Graded extreme scenarios whose mean base reaches the PASS bar.</summary>
        public int ExtremePassCount =>
            Scenarios().Count(s => s.Extreme && s.Classification == BenchmarkClassification.Pass);

        /// <summary>True when at least one extreme scenario produced a graded measurement.</summary>
        public bool HasExtreme => ExtremeScenarioCount > 0;

        /// <summary>The graded extreme scenarios, ordered by group then id.</summary>
        public IReadOnlyList<ScenarioSummary> ExtremeScenarios()
        {
            return Scenarios()
                .Where(s => s.Extreme)
                .OrderBy(s => s.Group, comparer: StringComparer.Ordinal)
                .ThenBy(s => s.ScenarioId, comparer: StringComparer.Ordinal)
                .ToList();
        }

        private static double MeanOf(IEnumerable<ScenarioSummary> scenarios)
        {
            List<ScenarioSummary> list = scenarios.ToList();
            return list.Count == 0 ? 0 : list.Average(s => s.MeanBase);
        }

        /// <summary>Mean of per-scenario mean bonus, reported separately from the suite base score.</summary>
        public double MeanBonus
        {
            get
            {
                IReadOnlyList<ScenarioSummary> s = Scenarios();
                return s.Count == 0 ? 0 : s.Average(x => x.MeanBonus);
            }
        }

        public double PassRate
        {
            get
            {
                IReadOnlyList<ScenarioSummary> s = Scenarios();
                return s.Count == 0
                    ? 0
                    : (double)s.Count(x => x.Classification == BenchmarkClassification.Pass) / s.Count;
            }
        }

        public int PassCount => Scenarios().Count(s => s.Classification == BenchmarkClassification.Pass);
        public int PartialCount => Scenarios().Count(s => s.Classification == BenchmarkClassification.Partial);
        public int FailCount => Scenarios().Count(s => s.Classification == BenchmarkClassification.Fail);

        public int FrameworkFailures => Results.Count(r => r.Attribution == FailureAttribution.Framework);
        public int EnvironmentFailures => Results.Count(r => r.Attribution == FailureAttribution.Environment);

        /// <summary>Results kept out of the score for any reason: the complement of the graded results.</summary>
        public int UngradedResults => Results.Count - GradedResults.Count();

        public long TotalTokens => Results.Sum(r => (long)r.TotalTokens);
        public long TotalPromptTokens => Results.Sum(r => (long)r.PromptTokens);
        public long TotalCompletionTokens => Results.Sum(r => (long)r.CompletionTokens);
        public double TotalCostUsd => Results.Where(r => r.CostKnown).Sum(r => r.CostUsd);
        public double TotalLatencyMs => Results.Sum(r => r.LatencyMs);

        /// <summary>Legacy alias for client-turn time, including internal tool execution.</summary>
        public double TotalGenerationMs => Results.Sum(r => r.GenerationMs);

        /// <summary>Client-turn time summed across the suite, including internal tool execution.</summary>
        public double TotalClientTurnMs => TotalGenerationMs;

        /// <summary>
        /// Legacy alias for <see cref="ClientTurnTokensPerSecond"/>. This includes internal tools and
        /// does not measure provider-only or decode-only throughput.
        /// </summary>
        public double GenerationTokensPerSecond =>
            TotalGenerationMs > 0 ? TotalCompletionTokens / (TotalGenerationMs / 1000.0)
            : TotalLatencyMs <= 0 ? 0 : TotalCompletionTokens / (TotalLatencyMs / 1000.0);

        /// <summary>Completion tokens per client-turn second, including internal tools; session fallback for older rows.</summary>
        public double ClientTurnTokensPerSecond => GenerationTokensPerSecond;

        internal double GradedClientTurnTokensPerSecond
        {
            get
            {
                List<ScenarioResult> graded = GradedResults.ToList();
                double elapsedMs = graded.Sum(r => r.ClientTurnMs);
                if (elapsedMs <= 0) elapsedMs = graded.Sum(r => r.LatencyMs);
                return elapsedMs <= 0 ? 0 : graded.Sum(r => (long)r.CompletionTokens) / (elapsedMs / 1000.0);
            }
        }

        /// <summary>
        /// End-to-end throughput across the whole agentic session (includes prompt prefill, tool execution
        /// and orchestration gaps). Parallel turns may overlap, so rates need not be ordered.
        /// </summary>
        public double EffectiveTokensPerSecond =>
            TotalLatencyMs <= 0 ? 0 : TotalCompletionTokens / (TotalLatencyMs / 1000.0);

        // Tool-call statistics (shown before the session transcript).
        public int TotalToolCalls => Results.Sum(r => r.ToolCalls);
        public int TotalFailedToolCalls => Results.Sum(r => r.FailedToolCalls);
        public int TotalInvalidCommands => Results.Sum(r => r.InvalidCommands);

        public double ToolErrorRate
        {
            get
            {
                int calls = TotalToolCalls;
                return calls == 0 ? 0 : (double)TotalFailedToolCalls / calls;
            }
        }

        /// <summary>Mean efficiency bonus earned (token + time), over graded results only.</summary>
        public double MeanEfficiencyBonus => MeanGraded(r => r.Score.EfficiencyBonus);

        /// <summary>Mean bonus earned for fewer tokens than budget (graded results only).</summary>
        public double MeanTokenBonus => MeanGraded(r => r.Score.TokenBonus);

        /// <summary>Mean bonus earned for less time than budget (graded results only).</summary>
        public double MeanTimeBonus => MeanGraded(r => r.Score.TimeBonus);

        private double MeanGraded(Func<ScenarioResult, double> selector)
        {
            List<ScenarioResult> graded = GradedResults.ToList();
            return graded.Count == 0 ? 0 : graded.Average(selector: selector);
        }

        /// <summary>
        /// Suite score split by <see cref="BenchmarkDimension"/>: the weighted pass-rate of every
        /// checkpoint tagged with that dimension, across all results. Dimensions with no checkpoints are
        /// omitted, so the report adapts as scenarios (and future groups) add new dimensions.
        /// </summary>
        public IReadOnlyList<DimensionScore> DimensionBreakdown()
        {
            // Scenario-normalized, consistent with the per-scenario-mean suite score: compute each
            // scenario's per-dimension weighted pass-rate (averaged over its repetitions), then average
            // across scenarios. This stops a checkpoint-heavy scenario (or reps > 1) from dominating.
            Dictionary<BenchmarkDimension, List<double>> perScenario = new();

            foreach (IGrouping<string, ScenarioResult> scenario in GradedResults.GroupBy(r => r.ScenarioId))
            {
                Dictionary<BenchmarkDimension, List<double>> repScores = new();
                foreach (ScenarioResult r in scenario)
                {
                    Dictionary<BenchmarkDimension, double[]> acc = new(); // [0]=earned, [1]=total
                    foreach (BenchmarkCheckpoint cp in r.Checkpoints)
                    {
                        if (!acc.TryGetValue(key: cp.Dimension, value: out double[] cell))
                        {
                            cell = new double[2];
                            acc[key: cp.Dimension] = cell;
                        }

                        cell[1] += cp.Weight;
                        if (cp.Passed) cell[0] += cp.Weight;
                    }

                    foreach (KeyValuePair<BenchmarkDimension, double[]> kv in acc)
                    {
                        double s = kv.Value[1] > 0 ? kv.Value[0] / kv.Value[1] * 100.0 : 0;
                        if (!repScores.TryGetValue(key: kv.Key, value: out List<double> reps))
                        {
                            reps = new List<double>();
                            repScores[key: kv.Key] = reps;
                        }

                        reps.Add(item: s);
                    }
                }

                foreach (KeyValuePair<BenchmarkDimension, List<double>> kv in repScores)
                {
                    if (!perScenario.TryGetValue(key: kv.Key, value: out List<double> list))
                    {
                        list = new List<double>();
                        perScenario[key: kv.Key] = list;
                    }

                    list.Add(item: kv.Value.Average()); // average across this scenario's repetitions
                }
            }

            List<DimensionScore> result = new();
            foreach (KeyValuePair<BenchmarkDimension, List<double>> kv in perScenario)
                result.Add(item: new DimensionScore
                {
                    Dimension = kv.Key,
                    Score = kv.Value.Average(), // average across scenarios — each scenario counts once
                    Checkpoints = kv.Value.Count // scenarios contributing to this dimension
                });

            return result.OrderBy(d => (int)d.Dimension).ToList();
        }

        /// <summary>Highest-scoring graded result (for the report scorecard), or null when none.</summary>
        public ScenarioResult Best =>
            GradedResults.OrderByDescending(r => r.Score.Base).FirstOrDefault();

        /// <summary>Lowest-scoring graded result (for the report scorecard), or null when none.</summary>
        public ScenarioResult Worst =>
            GradedResults.OrderBy(r => r.Score.Base).FirstOrDefault();

        /// <summary>
        /// Mean of per-scenario mean (average) base score per benchmark group (e.g. G1, G2). The group mean
        /// covers both tiers, like the suite score; the extreme and regular splits are reported beside it.
        /// </summary>
        public IReadOnlyList<GroupScore> GroupBreakdown()
        {
            List<GroupScore> groups = Scenarios()
                .GroupBy(s => s.Group)
                .Select(g => new GroupScore
                {
                    Group = g.Key,
                    MeanBase = g.Average(s => s.MeanBase),
                    PassCount = g.Count(s => s.Classification == BenchmarkClassification.Pass),
                    Count = g.Count(),
                    RegularCount = g.Count(s => !s.Extreme),
                    RegularMeanBase = MeanOf(scenarios: g.Where(s => !s.Extreme)),
                    ExtremeCount = g.Count(s => s.Extreme),
                    ExtremeMeanBase = MeanOf(scenarios: g.Where(s => s.Extreme)),
                    ExtremePassCount = g.Count(s => s.Extreme && s.Classification == BenchmarkClassification.Pass)
                })
                .OrderBy(g => g.Group, comparer: StringComparer.Ordinal)
                .ToList();
            if (string.IsNullOrEmpty(value: OriginalSummaryJson)) return groups;
            JObject original = BenchmarkJson.ParseObject(json: OriginalSummaryJson);
            foreach (GroupScore group in groups)
            {
                if (Results.Any(result =>
                        result.Group == group.Group && string.IsNullOrEmpty(value: result.ImportedJson))) continue;
                JObject saved = original[propertyName: "groups"]?[group.Group] as JObject;
                if (saved == null) continue;
                group.MeanBase = (double?)saved[propertyName: "meanBase"] ?? group.MeanBase;
                group.RegularMeanBase = (double?)saved[propertyName: "regularBase"] ?? group.RegularMeanBase;
                group.ExtremeMeanBase = (double?)saved[propertyName: "extremeBase"] ?? group.ExtremeMeanBase;
            }

            return groups;
        }

        /// <summary>Mean (average) base score per scenario id, averaged over its repetitions.</summary>
        public IReadOnlyDictionary<string, double> MeanBaseByScenario()
        {
            Dictionary<string, double> means = new();
            foreach (IGrouping<string, ScenarioResult> group in GradedResults.GroupBy(r => r.ScenarioId))
                means[key: group.Key] = group.Average(r => r.Score.Base);

            return means;
        }
    }

    /// <summary>Mean base score and pass count for one benchmark group, used in the report scorecard.</summary>
    public sealed class GroupScore
    {
        public string Group { get; set; } = string.Empty;

        /// <summary>Mean over every graded scenario of the group, both tiers.</summary>
        public double MeanBase { get; set; }

        public int PassCount { get; set; }

        /// <summary>Graded scenarios of the group, both tiers.</summary>
        public int Count { get; set; }

        /// <summary>Graded regular-tier scenarios of the group.</summary>
        public int RegularCount { get; set; }

        /// <summary>Mean over the group's graded regular-tier scenarios; 0 when it has none.</summary>
        public double RegularMeanBase { get; set; }

        /// <summary>Graded extreme scenarios of the group (one per group in suite 2.0, none for G6).</summary>
        public int ExtremeCount { get; set; }

        /// <summary>Mean over the group's graded extreme scenarios; 0 when it has none.</summary>
        public double ExtremeMeanBase { get; set; }

        public int ExtremePassCount { get; set; }

        public bool HasExtreme => ExtremeCount > 0;
    }

    /// <summary>Suite score for one <see cref="BenchmarkDimension"/> (a summary axis).</summary>
    public sealed class DimensionScore
    {
        public BenchmarkDimension Dimension { get; set; }
        public double Score { get; set; }
        public int Checkpoints { get; set; }
    }

    /// <summary>A distinct scenario aggregated across its repetitions (mean base + spread).</summary>
    public sealed class ScenarioSummary
    {
        public string ScenarioId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Group { get; set; } = string.Empty;

        /// <summary>True when the scenario belongs to the extreme tier.</summary>
        public bool Extreme { get; set; }

        public int Repetitions { get; set; }
        public double MeanBase { get; set; }
        public double MeanBonus { get; set; }

        /// <summary>max(base) − min(base) across repetitions — a stability indicator for noisy models.</summary>
        public double Spread { get; set; }

        public BenchmarkClassification Classification { get; set; }
    }
}
