using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace CoreAI.Benchmarking
{
    /// <summary>
    /// A single model's headline numbers, extracted from one benchmark run. Hosts build these from the
    /// machine-readable JSON reports (<see cref="ModelComparison.ParseSummaryJson"/>) or directly via
    /// <see cref="From"/>, and feed them to <see cref="ModelComparison.Build"/> for a cross-model report.
    /// </summary>
    public sealed class ModelSummary
    {
        public string ModelId { get; set; } = string.Empty;
        public string RunId { get; set; } = string.Empty;
        public string TimestampUtc { get; set; } = string.Empty;

        /// <summary>Suite version stamped into the run (scores compare only within one version).</summary>
        public string SuiteVersion { get; set; } = string.Empty;

        /// <summary>The run's <c>reasoning_effort</c>; empty for the provider default or an older report.</summary>
        public string ReasoningEffort { get; set; } = string.Empty;

        /// <summary>The explicit sampling temperature; null for the provider default or an older report.</summary>
        public float? Temperature { get; set; }

        public int Repetitions { get; set; } = 1;
        public double SuiteBase { get; set; }
        public double PassRate { get; set; }
        public int Pass { get; set; }
        public int Partial { get; set; }
        public int Fail { get; set; }
        public long TotalTokens { get; set; }
        public long TotalCompletionTokens { get; set; }
        public double TotalGenerationMs { get; set; }
        public double TotalLatencyMs { get; set; }
        public double MeanEfficiencyBonus { get; set; }
        public double MeanTokenBonus { get; set; }
        public double MeanTimeBonus { get; set; }
        public double ToolErrorRate { get; set; }

        /// <summary>Distinct graded scenarios behind <see cref="SuiteBase"/>, both tiers.</summary>
        public int Scenarios { get; set; }

        /// <summary>Mean base over the graded regular-tier scenarios (equals the suite score for runs without an extreme tier).</summary>
        public double RegularBase { get; set; }

        public int RegularScenarios { get; set; }

        /// <summary>Mean base over the graded extreme scenarios; meaningful only when <see cref="HasExtreme"/>.</summary>
        public double ExtremeBase { get; set; }

        public int ExtremeScenarios { get; set; }
        public int ExtremePass { get; set; }

        /// <summary>True when the run graded at least one extreme-tier scenario.</summary>
        public bool HasExtreme => ExtremeScenarios > 0;

        /// <summary>
        /// False for a run in which no scenario was graded (a dead provider route, or every result excluded): its
        /// zero numbers are absent measurements, so comparisons list it unranked instead of as a score of 0. A
        /// summary built by hand counts as graded when it carries any count, group or positive score.
        /// </summary>
        public bool HasGradedScenarios =>
            Scenarios > 0 || Pass + Partial + Fail > 0 || Groups.Count > 0 || SuiteBase > 0;

        /// <summary>Client-turn throughput including internal tools; legacy generation timer or session fallback.</summary>
        public double TokensPerSecond
        {
            get
            {
                double elapsedMs = TotalGenerationMs > 0 ? TotalGenerationMs : TotalLatencyMs;
                return elapsedMs <= 0 ? 0 : TotalCompletionTokens / (elapsedMs / 1000.0);
            }
        }

        public double GameFitOverall { get; set; }
        public string BestRole { get; set; } = "";

        /// <summary>Per-role 0..10 fitness (key = role name).</summary>
        public Dictionary<string, double> Roles { get; set; } = new();

        /// <summary>Per-dimension scores (key = <see cref="BenchmarkDimension"/> name).</summary>
        public Dictionary<string, double> Dimensions { get; set; } = new();

        /// <summary>Per-group mean scores over both tiers (key = group id, e.g. "G1").</summary>
        public Dictionary<string, double> Groups { get; set; } = new();

        /// <summary>Per-group extreme-scenario mean, only for groups whose extreme scenario was graded.</summary>
        public Dictionary<string, double> ExtremeGroups { get; set; } = new();

        public static ModelSummary From(BenchmarkReport report)
        {
            ModelSummary s = new()
            {
                ModelId = report.Metadata.ModelId,
                RunId = report.Metadata.RunId,
                TimestampUtc = report.Metadata.TimestampUtc,
                SuiteVersion = report.Metadata.SuiteVersion,
                ReasoningEffort = report.Metadata.ReasoningEffort ?? string.Empty,
                Temperature = report.Metadata.Temperature,
                Repetitions = report.Metadata.Repetitions,
                SuiteBase = report.SuiteBaseScore,
                PassRate = report.PassRate,
                Pass = report.PassCount,
                Partial = report.PartialCount,
                Fail = report.FailCount,
                TotalTokens = report.TotalTokens,
                TotalCompletionTokens = report.TotalCompletionTokens,
                TotalGenerationMs = report.TotalGenerationMs,
                TotalLatencyMs = report.TotalLatencyMs,
                MeanEfficiencyBonus = report.MeanEfficiencyBonus,
                MeanTokenBonus = report.MeanTokenBonus,
                MeanTimeBonus = report.MeanTimeBonus,
                ToolErrorRate = report.ToolErrorRate,
                Scenarios = report.ScenarioCount,
                RegularBase = report.RegularBaseScore,
                RegularScenarios = report.RegularScenarioCount,
                ExtremeBase = report.ExtremeBaseScore,
                ExtremeScenarios = report.ExtremeScenarioCount,
                ExtremePass = report.ExtremePassCount
            };

            foreach (DimensionScore d in report.DimensionBreakdown())
                s.Dimensions[key: d.Dimension.ToString()] = d.Score;

            RoleFitness.Result fit = RoleFitness.Evaluate(report: report);
            s.GameFitOverall = fit.Overall;
            s.BestRole = fit.BestRole;
            foreach (RoleFitness.RoleScore r in fit.Roles) s.Roles[key: r.Role] = r.Rating;

            foreach (GroupScore g in report.GroupBreakdown())
            {
                s.Groups[key: g.Group] = g.MeanBase;
                if (g.HasExtreme) s.ExtremeGroups[key: g.Group] = g.ExtremeMeanBase;
            }

            return s;
        }
    }

    /// <summary>
    /// Builds a cross-model comparison report (ranking table, group and extreme-tier tables, a Mermaid chart)
    /// and its SVG charts from several <see cref="ModelSummary"/> rows. Pure/dependency-free so it lives in
    /// the core.
    /// </summary>
    public static class ModelComparison
    {
        private static readonly string[] DimensionOrder =
        {
            nameof(BenchmarkDimension.ToolCorrectness), nameof(BenchmarkDimension.IntentSequence),
            nameof(BenchmarkDimension.TaskCompletion), nameof(BenchmarkDimension.Determinism),
            nameof(BenchmarkDimension.Reasoning), nameof(BenchmarkDimension.InstructionAdherence)
        };

        public static string Build(IReadOnlyList<ModelSummary> models, string title = "Model comparison",
            string pinnedModelId = null)
        {
            StringBuilder sb = new();
            sb.AppendLine(value: $"# 🏆 CoreAI Benchmark — {title}");
            sb.AppendLine();

            if (models == null || models.Count == 0)
            {
                sb.AppendLine(value: "_No model reports found._");
                return sb.ToString();
            }

            List<ModelSummary> ranked = RankModels(models: models, pinnedModelId: pinnedModelId);
            List<string> dimKeys =
                DimensionOrder.Where(d => ranked.Any(m => m.Dimensions.ContainsKey(key: d))).ToList();
            List<string> groupKeys = GroupKeys(ranked: ranked);
            bool anyExtreme = ranked.Any(m => m.HasExtreme);
            IReadOnlyList<string> shared = SharedGroups(models: ranked);
            bool likeForLike = ranked.Count(m => m.HasGradedScenarios) >= 2;
            int unrated = ranked.Count(m => !m.HasGradedScenarios);

            sb.AppendLine(
                value: $"{ranked.Count} model(s), ranked by suite score; ties are broken by the extreme-tier " +
                       "score, the sub-score that still separates models once the regular tier saturates.");
            List<string> suites = ranked.Select(m => m.SuiteVersion).Where(v => !string.IsNullOrEmpty(value: v))
                .Distinct().OrderBy(v => v, comparer: StringComparer.Ordinal).ToList();
            if (suites.Count > 1)
            {
                sb.AppendLine();
                sb.AppendLine(
                    value:
                    $"> ⚠ Mixed suite versions ({string.Join(separator: ", ", values: suites.Select(v => "v" + v))}): " +
                    "scores are only comparable within one suite version.");
            }

            if (likeForLike)
            {
                sb.AppendLine();
                sb.AppendLine(value: LikeForLikeNote(sharedGroups: shared));
            }

            if (unrated > 0)
            {
                sb.AppendLine();
                sb.AppendLine(
                    value: $"> ⚠ {unrated} model(s) have {BenchmarkReportFormatter.NoGradedScenarios} (a dead " +
                           "provider route or every result excluded): they are listed unranked, never as a score of 0.");
            }

            sb.AppendLine();
            sb.AppendLine(value: "![Game-Creation Benchmark](COMPARISON.svg)");
            sb.AppendLine();

            sb.Append(value: likeForLike
                ? "| # | Model | Suite | Like-for-like | Extreme | Regular | Pass-rate | P/PA/F |"
                : "| # | Model | Suite | Extreme | Regular | Pass-rate | P/PA/F |");
            foreach (string d in dimKeys) sb.Append(value: $" {Short(dimensionName: d)} |");

            sb.AppendLine(value: " Eff | Tool-err | Tokens | Run |");
            sb.Append(value: likeForLike
                ? "|---:|---|---:|---:|---:|---:|---:|---|"
                : "|---:|---|---:|---:|---:|---:|---|");
            foreach (string _ in dimKeys) sb.Append(value: "---:|");

            sb.AppendLine(value: "---:|---:|---:|---|");

            int rank = 0;
            for (int i = 0; i < ranked.Count; i++)
            {
                ModelSummary m = ranked[index: i];
                // WHY: a summary built without tier data (an older host parser) has no regular count; a dash
                // there is honest where 0 would read as a failed tier.
                string regular = m.RegularScenarios > 0 ? F(v: m.RegularBase) : "–";
                string rankCell = m.HasGradedScenarios
                    ? (++rank).ToString(provider: CultureInfo.InvariantCulture)
                    : "–";
                string suiteCell = m.HasGradedScenarios
                    ? $"**{F(v: m.SuiteBase)}**"
                    : $"n/a ({BenchmarkReportFormatter.NoGradedScenarios})";
                string passRate = m.HasGradedScenarios ? $"{F(v: m.PassRate * 100)}%" : "–";
                string likeCell = likeForLike ? $" {LikeForLikeCell(m: m, shared: shared)} |" : string.Empty;
                sb.Append(value: $"| {rankCell} | `{m.ModelId}` | {suiteCell} |{likeCell} {ExtremeCell(m: m)} | " +
                                 $"{regular} | {passRate} | {m.Pass}/{m.Partial}/{m.Fail} |");
                foreach (string d in dimKeys)
                    sb.Append(value: $" {(m.Dimensions.TryGetValue(key: d, value: out double v) ? F(v: v) : "–")} |");

                sb.AppendLine(
                    value: $" {F(v: m.MeanEfficiencyBonus)} | {F(v: m.ToolErrorRate * 100)}% | {m.TotalTokens} | " +
                           $"`{m.RunId}` |");
            }

            if (groupKeys.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(value: "## Scores by group");
                sb.AppendLine();
                sb.Append(value: "| Model |");
                foreach (string g in groupKeys) sb.Append(value: $" {g} |");

                sb.AppendLine(value: " Extreme |");
                sb.Append(value: "|---|");
                foreach (string _ in groupKeys) sb.Append(value: "---:|");

                sb.AppendLine(value: "---:|");
                foreach (ModelSummary m in ranked)
                {
                    sb.Append(value: $"| `{m.ModelId}` |");
                    foreach (string g in groupKeys)
                    {
                        string cell = m.Groups.TryGetValue(key: g, value: out double v) ? F(v: v) : "–";
                        if (m.ExtremeGroups.TryGetValue(key: g, value: out double ev)) cell += $" (ext {F(v: ev)})";

                        sb.Append(value: $" {cell} |");
                    }

                    sb.AppendLine(value: $" {(m.HasExtreme ? F(v: m.ExtremeBase) : "–")} |");
                }
            }

            if (anyExtreme)
            {
                sb.AppendLine();
                sb.AppendLine(value: "## Extreme tier ranking");
                sb.AppendLine();
                sb.AppendLine(value: "| # | Model | Extreme | Extreme pass | Suite |");
                sb.AppendLine(value: "|---:|---|---:|---:|---:|");
                List<ModelSummary> byExtreme = RankByExtreme(ranked: ranked, pinnedModelId: pinnedModelId);
                for (int i = 0; i < byExtreme.Count; i++)
                {
                    ModelSummary m = byExtreme[index: i];
                    string extremeCell = m.HasExtreme ? $"**{F(v: m.ExtremeBase)}**" : "–";
                    string suiteCell = m.HasGradedScenarios ? F(v: m.SuiteBase) : "n/a";
                    sb.AppendLine(value: $"| {i + 1} | `{m.ModelId}` | {extremeCell} | " +
                                         $"{m.ExtremePass}/{m.ExtremeScenarios} | {suiteCell} |");
                }
            }

            sb.AppendLine();
            sb.AppendLine(value: SuiteMermaid(ranked: ranked));

            if (dimKeys.Count > 0 || anyExtreme)
            {
                sb.AppendLine();
                sb.AppendLine(value: "## Best per dimension");
                sb.AppendLine();
                foreach (string d in dimKeys)
                {
                    ModelSummary best = ranked
                        .Where(m => m.Dimensions.ContainsKey(key: d))
                        .OrderByDescending(m => m.Dimensions[key: d])
                        .FirstOrDefault();
                    if (best != null)
                        sb.AppendLine(
                            value:
                            $"- **{Short(dimensionName: d)}:** `{best.ModelId}` ({F(v: best.Dimensions[key: d])}/100)");
                }

                ModelSummary bestExtreme = ranked.Where(m => m.HasExtreme).OrderByDescending(m => m.ExtremeBase)
                    .FirstOrDefault();
                if (bestExtreme != null)
                    sb.AppendLine(
                        value: $"- **Extreme tier:** `{bestExtreme.ModelId}` ({F(v: bestExtreme.ExtremeBase)}/100, " +
                               $"{bestExtreme.ExtremePass}/{bestExtreme.ExtremeScenarios} pass)");
            }

            return sb.ToString();
        }

        /// <summary>
        /// The groups every compared model graded at least one scenario of, canonical G1–G8 order first. Models
        /// without a graded scenario take no part (they have no groups to share). Empty when no model is graded
        /// or no group is common to all of them.
        /// </summary>
        public static IReadOnlyList<string> SharedGroups(IReadOnlyList<ModelSummary> models)
        {
            List<ModelSummary> rated = (models ?? Array.Empty<ModelSummary>())
                .Where(m => m != null && m.HasGradedScenarios).ToList();
            if (rated.Count == 0) return Array.Empty<string>();

            HashSet<string> shared = new(collection: rated[index: 0].Groups.Keys, comparer: StringComparer.Ordinal);
            foreach (ModelSummary m in rated.Skip(count: 1)) shared.IntersectWith(other: m.Groups.Keys);

            List<string> ordered = BenchmarkInfo.Groups.Where(predicate: shared.Contains).ToList();
            ordered.AddRange(collection: shared.Where(g => !BenchmarkInfo.Groups.Contains(value: g))
                .OrderBy(g => g, comparer: StringComparer.Ordinal));
            return ordered;
        }

        /// <summary>
        /// The like-for-like mean of <paramref name="model"/>: the mean of its group scores over
        /// <paramref name="sharedGroups"/> (each group weighs the same, as on the leaderboard). Null when the model
        /// has no graded scenario, the list is empty, or the model lacks one of the groups.
        /// </summary>
        public static double? LikeForLikeMean(ModelSummary model, IReadOnlyList<string> sharedGroups)
        {
            if (model == null || !model.HasGradedScenarios || sharedGroups == null || sharedGroups.Count == 0)
                return null;

            double sum = 0;
            foreach (string group in sharedGroups)
            {
                if (!model.Groups.TryGetValue(key: group, value: out double score)) return null;

                sum += score;
            }

            return sum / sharedGroups.Count;
        }

        /// <summary>The sentence that names the groups behind the like-for-like column.</summary>
        public static string LikeForLikeNote(IReadOnlyList<string> sharedGroups)
        {
            return sharedGroups == null || sharedGroups.Count == 0
                ? "> ⚠ No group was graded by every compared model, so there is no like-for-like mean; the suite " +
                  "scores below are means over different scenario sets."
                : $"> Like-for-like = the mean of the group scores over {string.Join(separator: ", ", values: sharedGroups)}, the " +
                  "groups every compared model graded. Compare models that ran different groups by it, not by " +
                  "the suite score.";
        }

        private static string LikeForLikeCell(ModelSummary m, IReadOnlyList<string> shared)
        {
            double? value = LikeForLikeMean(model: m, sharedGroups: shared);
            return value.HasValue ? F(v: value.Value) : "–";
        }

        public static string ToComparisonSvg(IReadOnlyList<ModelSummary> models)
        {
            return ToComparisonSvg(models: models, pinnedModelId: null);
        }

        /// <summary>
        /// The comparison chart: the suite-score ranking with each model's extreme-tier score on the same row,
        /// then the models × groups heatmap (with an Extreme column) and the extreme-tier ranking when the
        /// summaries carry that data. One SVG, light and dark via <c>prefers-color-scheme</c>.
        /// </summary>
        public static string ToComparisonSvg(IReadOnlyList<ModelSummary> models, string pinnedModelId = null)
        {
            return ComparisonScene(models: models, pinnedModelId: pinnedModelId).ToSvg();
        }

        /// <summary>The comparison chart of <see cref="ToComparisonSvg(IReadOnlyList{ModelSummary}, string)"/> as a display list.</summary>
        public static BenchmarkCardScene ComparisonScene(IReadOnlyList<ModelSummary> models,
            string pinnedModelId = null)
        {
            List<ModelSummary> ranked = RankModels(models: models, pinnedModelId: pinnedModelId);
            BenchmarkCardScene sc = new(width: ChartWidth, height: 0,
                title: $"{BenchmarkInfo.TitleWithVersion} — model comparison",
                description: DescribeRanking(ranked: ranked));
            double y = Header(sc: sc, title: $"{BenchmarkInfo.TitleWithVersion} — model comparison",
                subtitle: "Suite base score 0–100, ranked best-first; ties broken by the extreme-tier score.");
            if (ranked.Count == 0)
            {
                sc.Text(x: ChartWidth / 2, y: y + 40, text: "No model reports found", size: 14, ink: CardInk.Muted,
                    anchor: CardAnchor.Middle);
                sc.Height = y + 72;
                return sc;
            }

            y = SuiteRanking(sc: sc, ranked: ranked, pinnedModelId: pinnedModelId, y: y);
            if (GroupKeys(ranked: ranked).Count > 0)
                y = GroupHeatmap(sc: sc, ranked: ranked, pinnedModelId: pinnedModelId, y: y + 28);

            if (ranked.Any(m => m.HasExtreme))
                y = ExtremeRanking(sc: sc, byExtreme: RankByExtreme(ranked: ranked, pinnedModelId: pinnedModelId),
                    pinnedModelId: pinnedModelId, y: y + 28);

            sc.Height = Footer(sc: sc, ranked: ranked, y: y + 20);
            return sc;
        }

        /// <summary>
        /// Models × groups heatmap: one cell per group G1–G8 plus an Extreme column, binned on a five-step
        /// ordinal blue ramp (&lt;50, 50–74.9, 75–89.9, 90–99.9, 100) with the score printed in every cell.
        /// </summary>
        public static string ToGroupHeatmapSvg(IReadOnlyList<ModelSummary> models, string pinnedModelId = null)
        {
            List<ModelSummary> ranked = RankModels(models: models, pinnedModelId: pinnedModelId);
            BenchmarkCardScene sc = new(width: ChartWidth, height: 0,
                title: $"{BenchmarkInfo.TitleWithVersion} — score by group");
            double y = Header(sc: sc, title: $"{BenchmarkInfo.TitleWithVersion} — score by group",
                subtitle: "Mean base score per group; the Extreme column is the extreme-tier sub-score.");
            y = ranked.Count == 0 || GroupKeys(ranked: ranked).Count == 0
                ? Empty(sc: sc, y: y, message: "No per-group scores in these reports")
                : GroupHeatmap(sc: sc, ranked: ranked, pinnedModelId: pinnedModelId, y: y);
            sc.Height = y + 24;
            return sc.ToSvg();
        }

        /// <summary>Extreme-tier ranking: models ordered by their extreme sub-score, pinned model first.</summary>
        public static string ToExtremeRankingSvg(IReadOnlyList<ModelSummary> models, string pinnedModelId = null)
        {
            List<ModelSummary> ranked = RankModels(models: models, pinnedModelId: pinnedModelId);
            BenchmarkCardScene sc = new(width: ChartWidth, height: 0,
                title: $"{BenchmarkInfo.TitleWithVersion} — extreme tier");
            double y = Header(sc: sc, title: $"{BenchmarkInfo.TitleWithVersion} — extreme tier",
                subtitle: "Mean base over the extreme scenarios (one per group, none for G6).");
            y = ranked.Any(m => m.HasExtreme)
                ? ExtremeRanking(sc: sc, byExtreme: RankByExtreme(ranked: ranked, pinnedModelId: pinnedModelId),
                    pinnedModelId: pinnedModelId, y: y)
                : Empty(sc: sc, y: y, message: "No extreme-tier scores in these reports");
            sc.Height = y + 24;
            return sc.ToSvg();
        }

        private const double ChartWidth = 960;
        private const double Pad = 24;
        private const double LabelW = 300;

        private static double Header(BenchmarkCardScene sc, string title, string subtitle)
        {
            sc.Text(x: Pad, y: 36, text: title, size: 20, ink: CardInk.Ink, anchor: CardAnchor.Start, bold: true,
                maxWidth: ChartWidth - 2 * Pad);
            sc.Text(x: Pad, y: 58, text: subtitle, size: 12.5, ink: CardInk.Ink2, anchor: CardAnchor.Start, bold: false,
                maxWidth: ChartWidth - 2 * Pad);
            return 76;
        }

        private static double Empty(BenchmarkCardScene sc, double y, string message)
        {
            sc.Text(x: ChartWidth / 2, y: y + 36, text: message, size: 14, ink: CardInk.Muted,
                anchor: CardAnchor.Middle);
            return y + 56;
        }

        /// <summary>
        /// Model label column: id (bold) above a muted sub-line; an ink rule marks the pinned model. A
        /// <paramref name="rank"/> of 0 prints a dash: the row is listed but not ranked.
        /// </summary>
        private static void ModelLabel(BenchmarkCardScene sc, ModelSummary m, int rank, double top, double rowH,
            bool pinned, string sub)
        {
            if (pinned) sc.Rect(x: Pad - 10, y: top + 5, w: 3, h: rowH - 10, ink: CardInk.Ink, radius: 1.5);

            sc.Text(x: Pad + 18, y: top + rowH / 2 - 2,
                text: rank > 0 ? rank.ToString(provider: CultureInfo.InvariantCulture) : "–", size: 12,
                ink: CardInk.Muted, anchor: CardAnchor.End).Tabular = true;
            sc.Text(x: Pad + 28, y: top + rowH / 2 - 2, text: m.ModelId, size: 13, ink: CardInk.Ink,
                anchor: CardAnchor.Start, bold: true, maxWidth: LabelW - 36);
            sc.Text(x: Pad + 28, y: top + rowH / 2 + 13, text: pinned ? "pinned · " + sub : sub, size: 11,
                ink: CardInk.Muted,
                anchor: CardAnchor.Start, bold: false, maxWidth: LabelW - 36);
        }

        private static double SuiteRanking(BenchmarkCardScene sc, List<ModelSummary> ranked, string pinnedModelId,
            double y)
        {
            const double rowH = 40;
            const double barX = Pad + LabelW;
            const double suiteColW = 64;
            const double extColW = 84;
            double barW = ChartWidth - Pad - barX - suiteColW - extColW - 12;
            bool anyExtreme = ranked.Any(m => m.HasExtreme);
            double barH = 14;

            sc.Text(x: barX, y: y + 14, text: "Suite score", size: 13, ink: CardInk.Ink, anchor: CardAnchor.Start,
                bold: true);
            if (anyExtreme)
            {
                double lx = barX + BenchmarkCardScene.TextWidth(text: "Suite score", size: 13, bold: true) + 18;
                sc.Diamond(cx: lx + 5, cy: y + 10, r: 5.5, ink: CardInk.Extreme);
                sc.Text(x: lx + 15, y: y + 14, text: "extreme-tier score", size: 11.5, ink: CardInk.Ink2);
            }

            double colX = barX + barW + 12;
            sc.Text(x: colX + suiteColW, y: y + 14, text: "Suite", size: 11.5, ink: CardInk.Muted,
                anchor: CardAnchor.End);
            if (anyExtreme)
                sc.Text(x: colX + suiteColW + extColW, y: y + 14, text: "Extreme", size: 11.5, ink: CardInk.Muted,
                    anchor: CardAnchor.End);

            double top = y + 24;
            IReadOnlyList<string> shared = SharedGroups(models: ranked);
            bool likeForLike = ranked.Count(m => m.HasGradedScenarios) >= 2;
            for (int i = 0; i < ranked.Count; i++)
            {
                ModelSummary m = ranked[index: i];
                double rowTop = top + i * rowH;
                double cy = rowTop + rowH / 2;
                bool pinned = IsPinned(model: m, pinnedModelId: pinnedModelId);
                string suiteTag = string.IsNullOrEmpty(value: m.SuiteVersion) ? "" : $" · suite v{m.SuiteVersion}";
                if (!m.HasGradedScenarios)
                {
                    ModelLabel(sc: sc, m: m, rank: 0, top: rowTop, rowH: rowH, pinned: pinned,
                        sub: BenchmarkReportFormatter.NoGradedScenarios + suiteTag);
                    sc.Rect(x: barX, y: cy - barH / 2, w: barW, h: barH, ink: CardInk.Track, radius: barH / 2);
                    sc.Text(x: barX + 8, y: cy + 4, text: "unrated: " + BenchmarkReportFormatter.NoGradedScenarios,
                        size: 11.5,
                        ink: CardInk.Muted);
                    sc.Text(x: colX + suiteColW, y: cy + 4.5, text: "–", size: 13, ink: CardInk.Muted,
                        anchor: CardAnchor.End);
                    continue;
                }

                double? like = likeForLike ? LikeForLikeMean(model: m, sharedGroups: shared) : null;
                ModelLabel(sc: sc, m: m, rank: i + 1, top: rowTop, rowH: rowH, pinned: pinned,
                    sub: $"P/PA/F {m.Pass}/{m.Partial}/{m.Fail}" +
                         (like.HasValue
                             ? $" · like-for-like {F1(v: like.Value)}"
                             : "") +
                         suiteTag);
                MeterRow(sc: sc, x: barX, cy: cy, width: barW, h: barH, value: m.SuiteBase, ink: CardInk.Series,
                    track: CardInk.SeriesTrack,
                    tooltip: $"{m.ModelId}: suite {F(v: m.SuiteBase)}");
                if (m.HasExtreme)
                    sc.Diamond(cx: barX + barW * Clamp(value: m.ExtremeBase, min: 0, max: 100) / 100.0, cy: cy, r: 7,
                            ink: CardInk.Extreme, ring: 2).Tooltip =
                        $"{m.ModelId}: extreme tier {F(v: m.ExtremeBase)} ({m.ExtremePass}/{m.ExtremeScenarios} pass)";

                sc.Text(x: colX + suiteColW, y: cy + 4.5, text: F1(v: m.SuiteBase), size: 13, ink: CardInk.Ink,
                        anchor: CardAnchor.End, bold: true).Tabular =
                    true;
                if (anyExtreme)
                    sc.Text(x: colX + suiteColW + extColW, y: cy + 4.5, text: m.HasExtreme ? F1(v: m.ExtremeBase) : "–",
                        size: 13,
                        ink: m.HasExtreme ? CardInk.Ink2 : CardInk.Muted, anchor: CardAnchor.End).Tabular = true;
            }

            double axisY = top + ranked.Count * rowH + 14;
            AxisLabels(sc: sc, x: barX, width: barW, baseline: axisY, size: 11);
            return axisY + 4;
        }

        /// <summary>A 0–100 meter: track, surface notches at 50 and 90, then the value bar.</summary>
        private static void MeterRow(BenchmarkCardScene sc, double x, double cy, double width, double h, double value,
            CardInk ink, CardInk track, string tooltip)
        {
            double top = cy - h / 2;
            sc.Rect(x: x, y: top, w: width, h: h, ink: track, radius: h / 2);
            sc.Rect(x: x + width * 0.5 - 1, y: top, w: 2, h: h, ink: CardInk.Surface);
            sc.Rect(x: x + width * 0.9 - 1, y: top, w: 2, h: h, ink: CardInk.Surface);
            sc.Bar(x: x, y: top, w: Math.Max(val1: width * Clamp(value: value, min: 0, max: 100) / 100.0, val2: 2),
                    h: h, ink: ink, radius: Math.Min(val1: 4, val2: h / 2)).Tooltip =
                tooltip;
        }

        private static void AxisLabels(BenchmarkCardScene sc, double x, double width, double baseline, double size)
        {
            sc.Text(x: x, y: baseline, text: "0", size: size, ink: CardInk.Muted);
            sc.Text(x: x + width * 0.5, y: baseline, text: "50", size: size, ink: CardInk.Muted,
                anchor: CardAnchor.Middle);
            sc.Text(x: x + width * 0.9, y: baseline, text: "90 pass", size: size, ink: CardInk.Muted,
                anchor: CardAnchor.Middle);
            sc.Text(x: x + width, y: baseline, text: "100", size: size, ink: CardInk.Muted, anchor: CardAnchor.End);
        }

        private static double GroupHeatmap(BenchmarkCardScene sc, List<ModelSummary> ranked, string pinnedModelId,
            double y)
        {
            List<string> groups = GroupKeys(ranked: ranked);
            bool anyExtreme = ranked.Any(m => m.HasExtreme);
            const double rowH = 36;
            const double gap = 2;
            const double heatX = Pad + LabelW;
            double extraGap = anyExtreme ? 14 : 0;
            int columns = groups.Count + (anyExtreme ? 1 : 0);
            double cellW = Math.Min(val1: 72, val2: (ChartWidth - Pad - heatX - extraGap) / columns);

            sc.Text(x: Pad, y: y + 14, text: "Score by group", size: 13, ink: CardInk.Ink, anchor: CardAnchor.Start,
                bold: true);
            sc.Text(x: Pad + BenchmarkCardScene.TextWidth(text: "Score by group", size: 13, bold: true) + 12, y: y + 14,
                text: "mean base per group; numbers in every cell", size: 11.5, ink: CardInk.Ink2);
            double headY = y + 40;
            for (int c = 0; c < groups.Count; c++)
            {
                double cx = heatX + c * cellW + cellW / 2;
                sc.Text(x: cx, y: headY, text: groups[index: c], size: 11.5, ink: CardInk.Ink2,
                    anchor: CardAnchor.Middle, bold: true);
            }

            double extX = heatX + groups.Count * cellW + extraGap;
            if (anyExtreme)
            {
                sc.Text(x: extX + cellW / 2 + 6, y: headY, text: "Extreme", size: 11.5, ink: CardInk.Ink2,
                    anchor: CardAnchor.Middle, bold: true);
                sc.Diamond(
                    cx: extX + cellW / 2 - BenchmarkCardScene.TextWidth(text: "Extreme", size: 11.5, bold: true) / 2 -
                        2, cy: headY - 4,
                    r: 4.5, ink: CardInk.Extreme);
            }

            double top = headY + 8;
            for (int i = 0; i < ranked.Count; i++)
            {
                ModelSummary m = ranked[index: i];
                double rowTop = top + i * rowH;
                ModelLabel(sc: sc, m: m, rank: m.HasGradedScenarios ? i + 1 : 0, top: rowTop, rowH: rowH,
                    pinned: IsPinned(model: m, pinnedModelId: pinnedModelId),
                    sub: SuiteSubLine(m: m));
                for (int c = 0; c < groups.Count; c++)
                {
                    string g = groups[index: c];
                    bool has = m.Groups.TryGetValue(key: g, value: out double v);
                    HeatCell(sc: sc, x: heatX + c * cellW, rowTop: rowTop, cellW: cellW, rowH: rowH, gap: gap, has: has,
                        value: v, tooltip: $"{m.ModelId} {g}");
                }

                if (anyExtreme)
                    HeatCell(sc: sc, x: extX, rowTop: rowTop, cellW: cellW, rowH: rowH, gap: gap, has: m.HasExtreme,
                        value: m.ExtremeBase,
                        tooltip: $"{m.ModelId} extreme tier");
            }

            double legendY = top + ranked.Count * rowH + 22;
            double lx = heatX;
            sc.Text(x: lx, y: legendY, text: "Score:", size: 11, ink: CardInk.Ink2);
            lx += BenchmarkCardScene.TextWidth(text: "Score:", size: 11) + 10;
            for (int bin = 5; bin >= 1; bin--)
            {
                string label = BenchmarkCardScene.HeatBinLabel(bin: bin);
                sc.Rect(x: lx, y: legendY - 10, w: 14, h: 12, ink: BenchmarkCardScene.HeatFill(bin: bin), radius: 2);
                sc.Text(x: lx + 18, y: legendY, text: label, size: 11, ink: CardInk.Ink2);
                lx += 18 + BenchmarkCardScene.TextWidth(text: label, size: 11) + 14;
            }

            sc.Rect(x: lx, y: legendY - 10, w: 14, h: 12, ink: CardInk.Track, radius: 2);
            sc.Text(x: lx + 18, y: legendY, text: "not run", size: 11, ink: CardInk.Ink2);
            return legendY + 4;
        }

        private static void HeatCell(BenchmarkCardScene sc, double x, double rowTop, double cellW, double rowH,
            double gap, bool has, double value, string tooltip)
        {
            double cx = x + gap / 2;
            double cy = rowTop + gap / 2;
            double w = cellW - gap;
            double h = rowH - gap;
            if (!has)
            {
                sc.Rect(x: cx, y: cy, w: w, h: h, ink: CardInk.Track, radius: 3);
                sc.Text(x: cx + w / 2, y: cy + h / 2 + 4, text: "–", size: 12, ink: CardInk.Muted,
                    anchor: CardAnchor.Middle);
                return;
            }

            int bin = BenchmarkCardScene.HeatBin(score: value);
            sc.Rect(x: cx, y: cy, w: w, h: h, ink: BenchmarkCardScene.HeatFill(bin: bin), radius: 3).Tooltip =
                $"{tooltip}: {F1(v: value)}";
            string label = value >= 99.95 ? "100" : F1(v: value);
            sc.Text(x: cx + w / 2, y: cy + h / 2 + 4.5, text: label, size: 12.5,
                ink: BenchmarkCardScene.HeatText(bin: bin), anchor: CardAnchor.Middle,
                bold: true).Tabular = true;
        }

        private static double ExtremeRanking(BenchmarkCardScene sc, List<ModelSummary> byExtreme, string pinnedModelId,
            double y)
        {
            const double rowH = 36;
            const double barX = Pad + LabelW;
            const double valueColW = 150;
            double barW = ChartWidth - Pad - barX - valueColW - 12;
            sc.Text(x: Pad, y: y + 14, text: "Extreme tier ranking", size: 13, ink: CardInk.Ink,
                anchor: CardAnchor.Start, bold: true);
            sc.Text(x: Pad + BenchmarkCardScene.TextWidth(text: "Extreme tier ranking", size: 13, bold: true) + 12,
                y: y + 14,
                text: "mean of the extreme scenarios, one per group (none for G6)", size: 11.5, ink: CardInk.Ink2);
            double top = y + 24;
            for (int i = 0; i < byExtreme.Count; i++)
            {
                ModelSummary m = byExtreme[index: i];
                double rowTop = top + i * rowH;
                double cy = rowTop + rowH / 2;
                ModelLabel(sc: sc, m: m, rank: i + 1, top: rowTop, rowH: rowH,
                    pinned: IsPinned(model: m, pinnedModelId: pinnedModelId), sub: SuiteSubLine(m: m));
                if (!m.HasExtreme)
                {
                    sc.Text(x: barX, y: cy + 4, text: "no extreme tier in this run", size: 11.5, ink: CardInk.Muted);
                    continue;
                }

                MeterRow(sc: sc, x: barX, cy: cy, width: barW, h: 14, value: m.ExtremeBase, ink: CardInk.Extreme,
                    track: CardInk.Track,
                    tooltip: $"{m.ModelId}: extreme tier {F(v: m.ExtremeBase)}");
                sc.Text(x: barX + barW + 12 + 52, y: cy + 4.5, text: F1(v: m.ExtremeBase), size: 13, ink: CardInk.Ink,
                        anchor: CardAnchor.End, bold: true)
                    .Tabular = true;
                sc.Text(x: barX + barW + 12 + 62, y: cy + 4.5, text: $"{m.ExtremePass}/{m.ExtremeScenarios} pass",
                    size: 11.5,
                    ink: CardInk.Ink2);
            }

            double axisY = top + byExtreme.Count * rowH + 14;
            AxisLabels(sc: sc, x: barX, width: barW, baseline: axisY, size: 11);
            return axisY + 4;
        }

        private static double Footer(BenchmarkCardScene sc, List<ModelSummary> ranked, double y)
        {
            List<string> suites = ranked.Select(m => m.SuiteVersion).Where(v => !string.IsNullOrEmpty(value: v))
                .Distinct()
                .OrderBy(v => v, comparer: StringComparer.Ordinal).ToList();
            string suiteNote = suites.Count == 0
                ? "Suite version not recorded."
                : suites.Count == 1
                    ? $"Suite v{suites[index: 0]}."
                    : $"Mixed suite versions ({string.Join(separator: ", ", values: suites.Select(v => "v" + v))}): compare only within one version.";
            sc.Line(x1: Pad, y1: y, x2: ChartWidth - Pad, y2: y, ink: CardInk.Grid);
            sc.Text(x: Pad, y: y + 18,
                text: suiteNote + " Bars are blue meters (notches at 50 and 90 = pass); speed is " +
                      "reported in the table, never scored.", size: 11, ink: CardInk.Muted, anchor: CardAnchor.Start,
                bold: false,
                maxWidth: ChartWidth - 2 * Pad);
            if (ranked.Count(m => m.HasGradedScenarios) < 2) return y + 32;

            IReadOnlyList<string> shared = SharedGroups(models: ranked);
            string like = shared.Count == 0
                ? "No group was graded by every model, so there is no like-for-like mean."
                : $"Like-for-like = mean of the group scores over {string.Join(separator: ", ", values: shared)}, the groups every " +
                  "model graded.";
            sc.Text(x: Pad, y: y + 34, text: like, size: 11, ink: CardInk.Muted, anchor: CardAnchor.Start, bold: false,
                maxWidth: ChartWidth - 2 * Pad);
            return y + 48;
        }

        /// <summary>The muted sub-line under a model's name: its suite score, or that it has none.</summary>
        private static string SuiteSubLine(ModelSummary m)
        {
            return m.HasGradedScenarios ? $"suite {F1(v: m.SuiteBase)}" : BenchmarkReportFormatter.NoGradedScenarios;
        }

        private static string DescribeRanking(List<ModelSummary> ranked)
        {
            StringBuilder sb = new();
            for (int i = 0; i < ranked.Count; i++)
            {
                ModelSummary m = ranked[index: i];
                if (!m.HasGradedScenarios)
                {
                    sb.Append(value: $"{m.ModelId}: {BenchmarkReportFormatter.NoGradedScenarios}. ");
                    continue;
                }

                sb.Append(value: $"{i + 1}. {m.ModelId}: suite {F1(v: m.SuiteBase)}");
                if (m.HasExtreme) sb.Append(value: $", extreme {F1(v: m.ExtremeBase)}");

                sb.Append(value: ". ");
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>Groups present in any summary, canonical G1–G8 order first, unknown ids after.</summary>
        private static List<string> GroupKeys(List<ModelSummary> ranked)
        {
            HashSet<string> present = new(collection: ranked.SelectMany(m => m.Groups.Keys),
                comparer: StringComparer.Ordinal);
            List<string> keys = BenchmarkInfo.Groups.Where(predicate: present.Contains).ToList();
            keys.AddRange(collection: present.Where(g => !BenchmarkInfo.Groups.Contains(value: g))
                .OrderBy(g => g, comparer: StringComparer.Ordinal));
            return keys;
        }

        private static List<ModelSummary> RankModels(IReadOnlyList<ModelSummary> models, string pinnedModelId)
        {
            if (models == null || models.Count == 0) return new List<ModelSummary>();

            // WHY: a run without a graded scenario has SuiteBase 0 by construction; ranking it by that number would
            // place a dead provider route among real zero scores, so unrated rows always sort last.
            List<ModelSummary> ranked = models
                .Where(m => m != null)
                .OrderByDescending(m => m.HasGradedScenarios)
                .ThenByDescending(m => m.SuiteBase)
                .ThenByDescending(m => m.HasExtreme ? m.ExtremeBase : -1)
                .ThenBy(m => m.ModelId, comparer: StringComparer.Ordinal)
                .ToList();
            return PinFirst(ranked: ranked, pinnedModelId: pinnedModelId);
        }

        private static List<ModelSummary> RankByExtreme(List<ModelSummary> ranked, string pinnedModelId)
        {
            List<ModelSummary> byExtreme = ranked
                .OrderByDescending(m => m.HasExtreme ? 1 : 0)
                .ThenByDescending(m => m.HasExtreme ? m.ExtremeBase : 0)
                .ThenByDescending(m => m.SuiteBase)
                .ThenBy(m => m.ModelId, comparer: StringComparer.Ordinal)
                .ToList();
            return PinFirst(ranked: byExtreme, pinnedModelId: pinnedModelId);
        }

        private static List<ModelSummary> PinFirst(List<ModelSummary> ranked, string pinnedModelId)
        {
            if (string.IsNullOrEmpty(value: pinnedModelId)) return ranked;

            ModelSummary pinned = ranked.FirstOrDefault(m => IsPinned(model: m, pinnedModelId: pinnedModelId));
            if (pinned == null) return ranked;

            ranked.Remove(item: pinned);
            ranked.Insert(index: 0, item: pinned);
            return ranked;
        }

        private static string ExtremeCell(ModelSummary m)
        {
            return m.HasExtreme ? $"{F(v: m.ExtremeBase)} ({m.ExtremePass}/{m.ExtremeScenarios})" : "–";
        }

        private static string SuiteMermaid(IReadOnlyList<ModelSummary> ranked)
        {
            StringBuilder x = new();
            StringBuilder y = new();
            List<ModelSummary> rated = ranked.Where(m => m.HasGradedScenarios).ToList();
            if (rated.Count == 0)
                return $"_No model to chart: every report has {BenchmarkReportFormatter.NoGradedScenarios}._";

            for (int i = 0; i < rated.Count; i++)
            {
                if (i > 0)
                {
                    x.Append(value: ", ");
                    y.Append(value: ", ");
                }

                x.Append(value: $"\"{Trunc(s: rated[index: i].ModelId, max: 14)}\"");
                y.Append(value: F(v: rated[index: i].SuiteBase));
            }

            StringBuilder sb = new();
            sb.AppendLine(value: "```mermaid");
            sb.AppendLine(value: "xychart-beta");
            sb.AppendLine(value: "    title \"Suite score by model\"");
            sb.AppendLine(value: $"    x-axis [{x}]");
            sb.AppendLine(value: "    y-axis \"Score\" 0 --> 100");
            sb.AppendLine(value: $"    bar [{y}]");
            sb.AppendLine(value: "```");
            return sb.ToString();
        }

        /// <summary>
        /// Parses one benchmark report JSON (as written by <see cref="BenchmarkReportFormatter.ToJson"/>) into a
        /// <see cref="ModelSummary"/>; null when the text is not a parseable report. Older reports without the
        /// group and tier fields still parse: their per-group means and regular/extreme split are recomputed from
        /// the <c>results</c> array with the suite's own rules (Environment/Framework/NotGraded excluded,
        /// repetitions averaged per scenario), and a report without <c>extreme</c> flags has no extreme tier.
        /// </summary>
        public static ModelSummary ParseSummaryJson(string json)
        {
            if (string.IsNullOrWhiteSpace(value: json)) return null;

            Dictionary<string, object> root;
            try
            {
                root = JsonReader.Parse(s: json) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                return null;
            }

            Dictionary<string, object> meta = Obj(o: root, key: "metadata");
            Dictionary<string, object> sum = Obj(o: root, key: "summary");
            if (meta == null || sum == null) return null;

            ModelSummary s = new()
            {
                ModelId = Str(o: meta, key: "modelId") ?? "unknown",
                RunId = Str(o: meta, key: "runId") ?? string.Empty,
                TimestampUtc = Str(o: meta, key: "timestampUtc") ?? string.Empty,
                SuiteVersion = Str(o: meta, key: "suiteVersion") ?? string.Empty,
                ReasoningEffort = Str(o: meta, key: "reasoningEffort") ?? string.Empty,
                Temperature = meta.TryGetValue(key: "temperature", value: out object temperature) &&
                              temperature is double value &&
                              double.IsFinite(d: value)
                    ? (float)value
                    : null,
                Repetitions = (int)Num(o: meta, key: "repetitions", fallback: 1),
                SuiteBase = Num(o: sum, key: "suiteBaseScore"),
                PassRate = Num(o: sum, key: "passRate"),
                Pass = (int)Num(o: sum, key: "pass"),
                Partial = (int)Num(o: sum, key: "partial"),
                Fail = (int)Num(o: sum, key: "fail"),
                TotalTokens = (long)Num(o: sum, key: "totalTokens"),
                TotalCompletionTokens = (long)Num(o: sum, key: "totalCompletionTokens"),
                TotalGenerationMs = Num(o: sum, key: "totalClientTurnMs",
                    fallback: Num(o: sum, key: "totalGenerationMs")),
                TotalLatencyMs = Num(o: sum, key: "totalLatencyMs"),
                MeanEfficiencyBonus = Num(o: sum, key: "meanEfficiencyBonus"),
                MeanTokenBonus = Num(o: sum, key: "meanTokenBonus"),
                MeanTimeBonus = Num(o: sum, key: "meanTimeBonus"),
                GameFitOverall = Num(o: sum, key: "gameFitOverall"),
                BestRole = Str(o: sum, key: "bestRole") ?? string.Empty
            };

            double totalCalls = Num(o: sum, key: "totalToolCalls");
            double failedCalls = Num(o: sum, key: "failedToolCalls");
            s.ToolErrorRate = totalCalls <= 0 ? 0 : failedCalls / totalCalls;

            CopyNumbers(source: Obj(o: sum, key: "roles"), target: s.Roles);
            CopyNumbers(source: Obj(o: sum, key: "dimensions"), target: s.Dimensions);

            ResultAggregate fromResults = ResultAggregate.From(results: Arr(o: root, key: "results"));
            Dictionary<string, object> groups = Obj(o: sum, key: "groups");
            if (groups != null)
            {
                foreach (KeyValuePair<string, object> kv in groups)
                    if (kv.Value is Dictionary<string, object> g)
                    {
                        s.Groups[key: kv.Key] = Num(o: g, key: "meanBase");
                        if (Num(o: g, key: "extremeScenarios") > 0)
                            s.ExtremeGroups[key: kv.Key] = Num(o: g, key: "extremeBase");
                    }
            }
            else
            {
                foreach (KeyValuePair<string, double> kv in fromResults.Groups) s.Groups[key: kv.Key] = kv.Value;

                foreach (KeyValuePair<string, double> kv in fromResults.ExtremeGroups)
                    s.ExtremeGroups[key: kv.Key] = kv.Value;
            }

            if (sum.ContainsKey(key: "extremeScenarios"))
            {
                s.Scenarios = (int)Num(o: sum, key: "scenarios", fallback: fromResults.Scenarios);
                s.RegularBase = Num(o: sum, key: "regularBaseScore");
                s.RegularScenarios = (int)Num(o: sum, key: "regularScenarios");
                s.ExtremeBase = Num(o: sum, key: "extremeBaseScore");
                s.ExtremeScenarios = (int)Num(o: sum, key: "extremeScenarios");
                s.ExtremePass = (int)Num(o: sum, key: "extremePass");
            }
            else
            {
                s.Scenarios = fromResults.Scenarios;
                s.RegularBase = fromResults.RegularScenarios > 0 ? fromResults.RegularBase : s.SuiteBase;
                s.RegularScenarios = fromResults.RegularScenarios;
                s.ExtremeBase = fromResults.ExtremeBase;
                s.ExtremeScenarios = fromResults.ExtremeScenarios;
                s.ExtremePass = fromResults.ExtremePass;
            }

            return s;
        }

        /// <summary>
        /// Recomputes per-group and per-tier means from a report's raw <c>results</c> array, mirroring
        /// <see cref="BenchmarkReport.Scenarios"/>: graded results only, repetitions averaged per scenario,
        /// PASS requires the mean bar and every scored repetition's mandatory gates.
        /// </summary>
        private sealed class ResultAggregate
        {
            public int Scenarios;
            public double RegularBase;
            public int RegularScenarios;
            public double ExtremeBase;
            public int ExtremeScenarios;
            public int ExtremePass;
            public readonly Dictionary<string, double> Groups = new();
            public readonly Dictionary<string, double> ExtremeGroups = new();

            public static ResultAggregate From(List<object> results)
            {
                ResultAggregate agg = new();
                if (results == null) return agg;

                Dictionary<string, (string Group, bool Extreme, double Sum, int Count, bool Gates)> perScenario = new();
                List<string> order = new();
                foreach (object item in results)
                {
                    if (!(item is Dictionary<string, object> r)) continue;

                    string attribution = Str(o: r, key: "attribution") ?? string.Empty;
                    if (attribution == nameof(FailureAttribution.Environment)
                        || attribution == nameof(FailureAttribution.Framework)
                        || attribution == nameof(FailureAttribution.NotGraded)
                        || (r.TryGetValue(key: "excludeFromScoring", value: out object excluded) && excluded is true)
                        || (r.TryGetValue(key: "interrupted", value: out object interrupted) && interrupted is true))
                        continue;

                    string id = Str(o: r, key: "scenarioId") ?? string.Empty;
                    bool extreme = r.TryGetValue(key: "extreme", value: out object e) && e is bool b && b;
                    if (!perScenario.TryGetValue(key: id,
                            value: out (string Group, bool Extreme, double Sum, int Count, bool Gates) acc))
                    {
                        acc = (Str(o: r, key: "group") ?? string.Empty, false, 0, 0, true);
                        order.Add(item: id);
                    }

                    bool gates = !(Arr(o: r, key: "checkpoints") ?? new List<object>())
                        .OfType<Dictionary<string, object>>()
                        .Any(cp => cp.TryGetValue(key: "mandatory", value: out object mandatory) && mandatory is true &&
                                   (!cp.TryGetValue(key: "passed", value: out object passed) || passed is not true));
                    perScenario[key: id] = (acc.Group, acc.Extreme || extreme, acc.Sum + Num(o: r, key: "base"),
                        acc.Count + 1,
                        acc.Gates && gates);
                }

                List<(string Group, bool Extreme, double Mean, bool Gates)> scenarios = order
                    .Select(id => perScenario[key: id])
                    .Select(a => (a.Group, a.Extreme, a.Sum / a.Count, a.Gates))
                    .ToList();
                agg.Scenarios = scenarios.Count;
                List<double> regular = scenarios.Where(x => !x.Extreme).Select(x => x.Mean).ToList();
                List<double> extremes = scenarios.Where(x => x.Extreme).Select(x => x.Mean).ToList();
                agg.RegularScenarios = regular.Count;
                agg.RegularBase = regular.Count == 0 ? 0 : regular.Average();
                agg.ExtremeScenarios = extremes.Count;
                agg.ExtremeBase = extremes.Count == 0 ? 0 : extremes.Average();
                agg.ExtremePass = scenarios.Count(s => s.Extreme && s.Mean >= GoalScore.PassBase && s.Gates);
                foreach (IGrouping<string, (string Group, bool Extreme, double Mean, bool Gates)> g in
                         scenarios.GroupBy(x => x.Group))
                {
                    agg.Groups[key: g.Key] = g.Average(x => x.Mean);
                    List<double> ge = g.Where(x => x.Extreme).Select(x => x.Mean).ToList();
                    if (ge.Count > 0) agg.ExtremeGroups[key: g.Key] = ge.Average();
                }

                return agg;
            }
        }

        private static Dictionary<string, object> Obj(Dictionary<string, object> o, string key)
        {
            return o != null && o.TryGetValue(key: key, value: out object v) ? v as Dictionary<string, object> : null;
        }

        private static List<object> Arr(Dictionary<string, object> o, string key)
        {
            return o != null && o.TryGetValue(key: key, value: out object v) ? v as List<object> : null;
        }

        private static string Str(Dictionary<string, object> o, string key)
        {
            return o != null && o.TryGetValue(key: key, value: out object v) ? v as string : null;
        }

        private static double Num(Dictionary<string, object> o, string key, double fallback = 0)
        {
            if (o == null || !o.TryGetValue(key: key, value: out object v)) return fallback;

            return v is double d && double.IsFinite(d: d) ? d : fallback;
        }

        private static void CopyNumbers(Dictionary<string, object> source, Dictionary<string, double> target)
        {
            if (source == null) return;

            foreach (KeyValuePair<string, object> kv in source)
                if (kv.Value is double d)
                    target[key: kv.Key] = d;
        }

        /// <summary>
        /// Minimal JSON reader for report files: objects become <c>Dictionary&lt;string, object&gt;</c>, arrays
        /// <c>List&lt;object&gt;</c>, numbers <c>double</c>. Throws <see cref="FormatException"/> on malformed input.
        /// </summary>
        private sealed class JsonReader
        {
            private const int MaxDepth = 64;
            private readonly string _s;
            private int _i;

            private JsonReader(string s)
            {
                _s = s;
            }

            public static object Parse(string s)
            {
                JsonReader r = new(s: s);
                r.SkipWhitespace();
                object value = r.ReadValue(depth: 0);
                r.SkipWhitespace();
                if (r._i != s.Length) throw new FormatException(message: $"Unexpected trailing content at {r._i}.");

                return value;
            }

            private object ReadValue(int depth)
            {
                if (depth > MaxDepth) throw new FormatException(message: "JSON nesting is too deep.");

                if (_i >= _s.Length) throw new FormatException(message: "Unexpected end of JSON.");

                char c = _s[index: _i];
                switch (c)
                {
                    case '{':
                        return ReadObject(depth: depth);
                    case '[':
                        return ReadArray(depth: depth);
                    case '"':
                        return ReadString();
                    case 't':
                        Expect(literal: "true");
                        return true;
                    case 'f':
                        Expect(literal: "false");
                        return false;
                    case 'n':
                        Expect(literal: "null");
                        return null;
                    default:
                        return ReadNumber();
                }
            }

            private Dictionary<string, object> ReadObject(int depth)
            {
                Dictionary<string, object> o = new(comparer: StringComparer.Ordinal);
                _i++;
                SkipWhitespace();
                if (Peek() == '}')
                {
                    _i++;
                    return o;
                }

                while (true)
                {
                    SkipWhitespace();
                    if (Peek() != '"') throw new FormatException(message: $"Expected a property name at {_i}.");

                    string key = ReadString();
                    SkipWhitespace();
                    if (Peek() != ':') throw new FormatException(message: $"Expected ':' at {_i}.");

                    _i++;
                    SkipWhitespace();
                    o[key: key] = ReadValue(depth: depth + 1);
                    SkipWhitespace();
                    char next = Peek();
                    _i++;
                    if (next == '}') return o;

                    if (next != ',') throw new FormatException(message: $"Expected ',' or '}}' at {_i - 1}.");
                }
            }

            private List<object> ReadArray(int depth)
            {
                List<object> a = new();
                _i++;
                SkipWhitespace();
                if (Peek() == ']')
                {
                    _i++;
                    return a;
                }

                while (true)
                {
                    SkipWhitespace();
                    a.Add(item: ReadValue(depth: depth + 1));
                    SkipWhitespace();
                    char next = Peek();
                    _i++;
                    if (next == ']') return a;

                    if (next != ',') throw new FormatException(message: $"Expected ',' or ']' at {_i - 1}.");
                }
            }

            private string ReadString()
            {
                StringBuilder sb = new();
                _i++;
                while (_i < _s.Length)
                {
                    char c = _s[index: _i++];
                    if (c == '"') return sb.ToString();

                    if (c != '\\')
                    {
                        sb.Append(value: c);
                        continue;
                    }

                    if (_i >= _s.Length) break;

                    char esc = _s[index: _i++];
                    switch (esc)
                    {
                        case '"':
                        case '\\':
                        case '/':
                            sb.Append(value: esc);
                            break;
                        case 'b':
                            sb.Append(value: '\b');
                            break;
                        case 'f':
                            sb.Append(value: '\f');
                            break;
                        case 'n':
                            sb.Append(value: '\n');
                            break;
                        case 'r':
                            sb.Append(value: '\r');
                            break;
                        case 't':
                            sb.Append(value: '\t');
                            break;
                        case 'u':
                            if (_i + 4 > _s.Length
                                || !int.TryParse(s: _s.Substring(startIndex: _i, length: 4),
                                    style: NumberStyles.HexNumber,
                                    provider: CultureInfo.InvariantCulture, result: out int code))
                                throw new FormatException(message: $"Bad \\u escape at {_i}.");

                            sb.Append(value: (char)code);
                            _i += 4;
                            break;
                        default:
                            throw new FormatException(message: $"Bad escape '\\{esc}' at {_i - 1}.");
                    }
                }

                throw new FormatException(message: "Unterminated string.");
            }

            private double ReadNumber()
            {
                int start = _i;
                while (_i < _s.Length && "+-0123456789.eE".IndexOf(value: _s[index: _i]) >= 0) _i++;

                if (_i == start
                    || !double.TryParse(s: _s.Substring(startIndex: start, length: _i - start),
                        style: NumberStyles.Float,
                        provider: CultureInfo.InvariantCulture, result: out double v))
                    throw new FormatException(message: $"Unexpected character at {start}.");

                return v;
            }

            private void Expect(string literal)
            {
                if (string.CompareOrdinal(strA: _s, indexA: _i, strB: literal, indexB: 0, length: literal.Length) != 0)
                    throw new FormatException(message: $"Expected '{literal}' at {_i}.");

                _i += literal.Length;
            }

            private char Peek()
            {
                if (_i >= _s.Length) throw new FormatException(message: "Unexpected end of JSON.");

                return _s[index: _i];
            }

            private void SkipWhitespace()
            {
                while (_i < _s.Length && char.IsWhiteSpace(c: _s[index: _i])) _i++;
            }
        }

        private static string Short(string dimensionName)
        {
            return dimensionName switch
            {
                nameof(BenchmarkDimension.ToolCorrectness) => "Tools",
                nameof(BenchmarkDimension.IntentSequence) => "Intent",
                nameof(BenchmarkDimension.TaskCompletion) => "Task",
                nameof(BenchmarkDimension.Determinism) => "Determ",
                nameof(BenchmarkDimension.Reasoning) => "Reason",
                nameof(BenchmarkDimension.InstructionAdherence) => "Instr",
                _ => dimensionName
            };
        }

        private static string Trunc(string s, int max)
        {
            if (string.IsNullOrEmpty(value: s) || s.Length <= max) return s ?? "";

            return s.Substring(startIndex: 0, length: max - 1) + "…";
        }

        private static bool IsPinned(ModelSummary model, string pinnedModelId)
        {
            return model != null && string.Equals(a: model.ModelId, b: pinnedModelId,
                comparisonType: StringComparison.Ordinal);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(d: value) || double.IsInfinity(d: value)) return min;

            return value < min ? min : value > max ? max : value;
        }

        private static string F(double v)
        {
            return (double.IsNaN(d: v) || double.IsInfinity(d: v) ? 0d : v).ToString(format: "0.#",
                provider: CultureInfo.InvariantCulture);
        }

        private static string F1(double v)
        {
            return (double.IsNaN(d: v) || double.IsInfinity(d: v) ? 0d : v).ToString(format: "0.0",
                provider: CultureInfo.InvariantCulture);
        }
    }
}
