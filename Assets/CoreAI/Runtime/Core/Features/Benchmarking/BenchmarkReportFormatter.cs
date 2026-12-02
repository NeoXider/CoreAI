using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace CoreAI.Benchmarking
{
    /// <summary>
    /// Renders a <see cref="BenchmarkReport"/> to a compact human-readable Markdown table and to
    /// canonical machine-readable JSON in the portable core, preserving imported report evidence.
    /// </summary>
    public static class BenchmarkReportFormatter
    {
        private static readonly Newtonsoft.Json.JsonSerializerSettings CamelCaseJson = new()
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
        };

        /// <summary>Exact per-result session heading shared by writing and legacy evidence recovery.</summary>
        public static string SessionHeading(ScenarioResult result)
        {
            return $"### {result.Group} \u00b7 {result.ScenarioName}{RepetitionLabel(result: result)}";
        }

        /// <summary>Exact per-result failure heading, including the repetition when needed.</summary>
        public static string FailureHeading(ScenarioResult result)
        {
            return $"### {result.ScenarioName}{RepetitionLabel(result: result)}";
        }

        /// <summary>Exact scene heading shared by writing and legacy evidence recovery.</summary>
        public static string SceneHeading(ScenarioResult result)
        {
            if (result.Interrupted || result.ExcludeFromScoring)
                return
                    $"### {result.Group} \u00b7 {result.ScenarioName}{RepetitionLabel(result: result)} \u2014 {Verdict(r: result)}";
            string verdict = result.Classification switch
            {
                BenchmarkClassification.Pass => "\u2705 PASS",
                BenchmarkClassification.Partial => "\U0001f7e1 PARTIAL",
                _ => "\u274c FAIL"
            };
            return
                $"### {result.Group} \u00b7 {result.ScenarioName}{RepetitionLabel(result: result)} \u2014 {result.Score.Base:0}/100 {verdict}";
        }

        private static string RepetitionLabel(ScenarioResult result)
        {
            return result.Repetition > 1 ? $" (run {result.Repetition})" : "";
        }

        public static string ToMarkdown(BenchmarkReport report)
        {
            BenchmarkRunMetadata m = report.Metadata;
            StringBuilder sb = new();
            bool graded = report.HasGradedScenarios;

            if (graded)
            {
                sb.AppendLine(value: $"# 🎮 {m.ModelId} — {F(v: report.SuiteBaseScore)}/100");
                sb.AppendLine();
                sb.AppendLine(value: $"> **{Grade(suiteBase: report.SuiteBaseScore)}** · " +
                                     $"PASS {report.PassCount} / PARTIAL {report.PartialCount} / FAIL {report.FailCount} " +
                                     $"of {report.ScenarioCount} graded scenarios " +
                                     $"· pass-rate {F(v: report.PassRate * 100)}% · mean bonus {F(v: report.MeanBonus)} " +
                                     $"· reps {m.Repetitions} · {BenchmarkInfo.SuiteName} {BenchmarkInfo.Version}");
            }
            else
            {
                sb.AppendLine(value: $"# 🎮 {m.ModelId} — {NoGradedScenarios}");
                sb.AppendLine();
                sb.AppendLine(
                    value: $"> **No graded scenarios** · {UngradedLine(report: report)} · this run has no score " +
                           $"and is not a model measurement · reps {m.Repetitions} · " +
                           $"{BenchmarkInfo.SuiteName} {BenchmarkInfo.Version}");
            }

            sb.AppendLine();

            if (m.Segments.Count > 0)
            {
                sb.AppendLine(
                    value:
                    $"- **Resumed:** {m.Resumed}; {m.Segments.Count} segment(s), total active wall time {F(v: m.TotalWallSeconds)} s.");
                for (int segment = 0; segment < m.Segments.Count; segment++)
                {
                    BenchmarkRunSegment timing = m.Segments[index: segment];
                    sb.AppendLine(
                        value:
                        $"  - Segment {segment + 1}: {timing.StartedUtc}, {F(v: timing.WallSeconds)} s ({(timing.Finished ? "finished" : "checkpoint lower bound")}).");
                }
            }

            foreach (ScenarioResult prefabResult in report.Results)
                if (!string.IsNullOrEmpty(value: prefabResult.CastlePrefabPath))
                    sb.AppendLine(
                        value:
                        $"- **{prefabResult.ScenarioName} prefab:** [{prefabResult.CastlePrefabPath}](../../../{prefabResult.CastlePrefabPath})");
            sb.AppendLine(value: graded
                ? $"- **Scores:** suite **{F(v: report.SuiteBaseScore)}**/100 · regular tier " +
                  $"{F(v: report.RegularBaseScore)}/100 ({report.RegularScenarioCount} scenarios) · " +
                  (report.HasExtreme
                      ? $"extreme tier **{F(v: report.ExtremeBaseScore)}**/100 " +
                        $"({report.ExtremePassCount}/{report.ExtremeScenarioCount} pass)"
                      : "extreme tier n/a (no extreme scenario graded)")
                : "- **Scores:** unrated — no scenario was graded, so there is no suite, regular or extreme score.");

            sb.Append(value: "- **By group:** ");
            IReadOnlyList<GroupScore> groups = report.GroupBreakdown();
            if (groups.Count == 0)
                sb.Append(value: "_No graded groups._");
            else
                for (int i = 0; i < groups.Count; i++)
                {
                    GroupScore g = groups[index: i];
                    sb.Append(value: $"{g.Group} {F(v: g.MeanBase)}/100 ({g.PassCount}/{g.Count} pass)");
                    if (i < groups.Count - 1) sb.Append(value: " · ");
                }

            sb.AppendLine();

            if (report.Best != null)
                sb.AppendLine(value: $"- **Best:** {report.Best.ScenarioName} ({F(v: report.Best.Score.Base)}) · " +
                                     $"**Worst:** {report.Worst.ScenarioName} ({F(v: report.Worst.Score.Base)})");

            sb.AppendLine(value: $"- **Cost of run:** {report.TotalTokens} tokens " +
                                 $"({report.TotalCompletionTokens} generated) · {F(v: report.ClientTurnTokensPerSecond)} tok/s client-turn (includes internal tools) " +
                                 $"(effective {F(v: report.EffectiveTokensPerSecond)} across the agentic session) · " +
                                 $"${F(v: report.TotalCostUsd)} · {F(v: report.TotalLatencyMs / 1000.0)} s total");
            // WHY: Speed is a REPORTED metric (see client-turn/effective tok/s above), never a score — a faster
            // model must not look "smarter". The bonus rewards correctness only.
            sb.AppendLine(value: $"- **Model setup:** backend `{m.Backend}` · native-tools {m.NativeToolCalling} · " +
                                 $"streaming {m.Streaming} · temperature {(m.Temperature.HasValue ? F(v: m.Temperature.Value) : "provider default")} · " +
                                 $"reasoning {(string.IsNullOrEmpty(value: m.ReasoningEffort) ? "provider default" : m.ReasoningEffort)} · " +
                                 $"reps {m.Repetitions} · " +
                                 $"parallel-tools {m.MaxParallelToolCalls}");
            sb.AppendLine(value: $"- **Run:** `{m.RunId}` ({m.TimestampUtc})" +
                                 (string.IsNullOrEmpty(value: m.UnityVersion)
                                     ? ""
                                     : $" · Unity {m.UnityVersion} · suite {m.SuiteVersion}"));

            if (report.FrameworkFailures > 0 || report.EnvironmentFailures > 0)
            {
                sb.AppendLine();
                sb.AppendLine(
                    value: $"> ⚠ **Not a clean model measurement:** {report.FrameworkFailures} framework-failure(s), " +
                           $"{report.EnvironmentFailures} environment-failure(s) — see details below.");
            }

            AppendGroupTable(sb: sb, groups: groups);
            AppendExtremeSection(sb: sb, report: report);

            IReadOnlyList<DimensionScore> dims = report.DimensionBreakdown();
            sb.AppendLine();
            sb.AppendLine(value: "## 📐 Summary by dimension");
            sb.AppendLine();
            if (dims.Count == 0)
            {
                sb.AppendLine(value: "_No graded checkpoints._");
            }
            else
            {
                sb.AppendLine(value: DimensionSummarySvg(dims: dims, meanEfficiencyBonus: report.MeanEfficiencyBonus));
                sb.AppendLine();
                sb.AppendLine(value: DimensionMermaid(dims: dims));
            }

            RoleFitness.Result fit = RoleFitness.Evaluate(report: report);
            sb.AppendLine();
            bool anyAssessed = fit.Roles.Any(r => r.Assessed);
            string overallCell = anyAssessed ? $"{F(v: fit.Overall)}/10  (best: {fit.BestRole})"
                : graded ? "n/a (partial run)" : "n/a (no graded scenarios)";
            sb.AppendLine(value: $"## 🎯 Game-fitness — {overallCell}");
            sb.AppendLine();
            if (fit.TinyModelWarning && graded)
            {
                sb.AppendLine(
                    value: "> ⚠ **Not suitable for agentic game-dev roles** — tool correctness is below the " +
                           "minimum a model needs to drive tools reliably.");
                sb.AppendLine();
            }

            if (!graded)
            {
                sb.AppendLine(value: "> ℹ No scenario was graded, so no role is rated.");
                sb.AppendLine();
            }
            else if (!anyAssessed)
            {
                sb.AppendLine(
                    value: "> ℹ Run the full suite (all groups) for a complete role assessment — this run only " +
                           "measured some dimensions, so each role's score is left unrated below.");
                sb.AppendLine();
            }

            sb.AppendLine(value: "| Role | Fit | Verdict | Why |");
            sb.AppendLine(value: "|---|---:|---|---|");
            foreach (RoleFitness.RoleScore r in fit.Roles)
            {
                string fitCell = r.Assessed ? $"**{F(v: r.Rating)}/10**" : "—";
                sb.AppendLine(value: $"| {r.Role} | {fitCell} | {RoleVerdict(verdict: r.Verdict)} | {r.Reason} |");
            }

            sb.AppendLine();
            sb.AppendLine(value: "## 🔧 Tool-call statistics");
            sb.AppendLine();
            sb.AppendLine(value: $"- **Total tool calls:** {report.TotalToolCalls} · " +
                                 $"failed {report.TotalFailedToolCalls} · invalid world commands {report.TotalInvalidCommands} · " +
                                 $"error-rate {F(v: report.ToolErrorRate * 100)}%");
            sb.AppendLine();
            sb.AppendLine(value: "| Scenario | Group | Turns | Tool calls | Failed | Invalid | Tokens |");
            sb.AppendLine(value: "|---|---|---:|---:|---:|---:|---:|");
            foreach (ScenarioResult r in report.Results)
            {
                string tokens = r.TokensFromProvider ? r.TotalTokens.ToString() : $"~{r.TotalTokens}";
                sb.AppendLine(value: $"| {r.ScenarioName} | {r.Group} | {r.Turns} | {r.ToolCalls} | " +
                                     $"{r.FailedToolCalls} | {r.InvalidCommands} | {tokens} |");
            }

            IReadOnlyList<ScenarioSummary> summaries = report.Scenarios();
            bool repeated = false;
            foreach (ScenarioSummary s in summaries)
                if (s.Repetitions > 1)
                {
                    repeated = true;
                    break;
                }

            if (repeated)
            {
                sb.AppendLine();
                sb.AppendLine(value: "## 📊 Scenario means (average over repetitions)");
                sb.AppendLine();
                sb.AppendLine(value: "| Scenario | Group | Mean base | Mean bonus | Verdict | Reps | Spread |");
                sb.AppendLine(value: "|---|---|---:|---:|---|---:|---:|");
                foreach (ScenarioSummary s in summaries)
                    sb.AppendLine(value: $"| {s.Name} | {s.Group} | {F(v: s.MeanBase)} | {F(v: s.MeanBonus)} | " +
                                         $"{VerdictText(c: s.Classification)} | {s.Repetitions} | {F(v: s.Spread)} |");
            }

            sb.AppendLine();
            sb.AppendLine(value: repeated ? "## 🏁 Scenario scores (per run)" : "## 🏁 Scenario scores");
            sb.AppendLine();
            sb.AppendLine(value: "| Scenario | Group | Base | Bonus (eff) | Total | Verdict | s |");
            sb.AppendLine(value: "|---|---|---:|---:|---:|---|---:|");
            foreach (ScenarioResult r in report.Results)
                sb.AppendLine(value: $"| {r.ScenarioName} | {r.Group} | {F(v: r.Score.Base)} | " +
                                     $"{F(v: r.Score.Bonus)} ({F(v: r.Score.EfficiencyBonus)}) | " +
                                     $"{F(v: r.Score.Total)} | {Verdict(r: r)} | {F(v: r.LatencyMs / 1000.0)} |");

            sb.AppendLine();
            sb.AppendLine(
                value: "_Base 0..100; Bonus = correctness + efficiency (fewer tokens & less time than budget), " +
                       "capped 20. `~tokens` = BPE estimate (provider usage unavailable)._");

            sb.AppendLine();
            sb.AppendLine(value: "## Failed checkpoints");
            bool anyFailure = false;
            foreach (ScenarioResult r in report.Results)
            {
                if (!string.IsNullOrEmpty(value: r.ImportedFailureMarkdown))
                {
                    anyFailure = true;
                    sb.Append(value: r.ImportedFailureMarkdown);
                    continue;
                }

                List<BenchmarkCheckpoint> failed = new();
                foreach (BenchmarkCheckpoint cp in r.Checkpoints)
                    if (!cp.Passed)
                        failed.Add(item: cp);

                if (failed.Count == 0 && string.IsNullOrEmpty(value: r.Failure)) continue;

                anyFailure = true;
                sb.AppendLine();
                sb.AppendLine(value: FailureHeading(result: r));
                if (!string.IsNullOrEmpty(value: r.Failure))
                    sb.AppendLine(value: $"- ❌ run failure ({r.Attribution}): {r.Failure}");

                foreach (BenchmarkCheckpoint cp in failed)
                {
                    string detail = string.IsNullOrEmpty(value: cp.Detail) ? "" : $" — {cp.Detail}";
                    sb.AppendLine(
                        value:
                        $"- [{(cp.Mandatory ? "MANDATORY" : "opt")}] {cp.Description} (w{F(v: cp.Weight)}){detail}");
                }

                foreach (BenchmarkPenalty p in r.Penalties)
                    sb.AppendLine(value: $"- −{F(v: p.Points)} penalty: {p.Reason}");
            }

            if (!anyFailure)
            {
                sb.AppendLine();
                sb.AppendLine(value: "_None — every checkpoint passed._");
            }

            sb.AppendLine();
            sb.AppendLine(value: "---");
            sb.AppendLine(value: "## Full model session");
            bool anyTranscript = false;
            foreach (ScenarioResult r in report.Results)
            {
                if (!string.IsNullOrEmpty(value: r.ImportedSessionMarkdown))
                {
                    anyTranscript = true;
                    sb.Append(value: r.ImportedSessionMarkdown);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(value: r.SessionTranscript)) continue;

                anyTranscript = true;
                sb.AppendLine();
                sb.AppendLine(value: SessionHeading(result: r));
                sb.AppendLine();
                sb.AppendLine(value: r.SessionTranscript.TrimEnd());
            }

            if (!anyTranscript)
            {
                sb.AppendLine();
                sb.AppendLine(value: "_No session captured._");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Renders the compact SVG results card embedded at the top of the report: model, suite score and
        /// grade, extreme-tier score, verdicts, speed, per-group bars G1–G8 with extreme markers, dimension
        /// mini-bars, suite version and date. One file carries the light and the dark theme
        /// (<c>prefers-color-scheme</c>), so it reads correctly in either GitHub theme. Dependency-free.
        /// </summary>
        public static string ToSvg(BenchmarkReport report)
        {
            return ResultsCardScene(report: report).ToSvg();
        }

        /// <summary>The compact results card of <see cref="ToSvg"/> as a display list.</summary>
        public static BenchmarkCardScene ResultsCardScene(BenchmarkReport report)
        {
            BenchmarkRunMetadata m = report.Metadata;
            const double w = 720;
            const double pad = 20;
            BenchmarkCardScene sc = new(width: w, height: 400, title: $"{BenchmarkInfo.SuiteName} results: {m.ModelId}",
                description: Describe(report: report));

            string meta = SuiteAndDate(m: m);
            double metaW = BenchmarkCardScene.TextWidth(text: meta, size: 12);
            sc.Text(x: w - pad, y: 34, text: meta, size: 12, ink: CardInk.Muted, anchor: CardAnchor.End);
            sc.Text(x: pad, y: 34, text: m.ModelId, size: 18, ink: CardInk.Ink, anchor: CardAnchor.Start, bold: true,
                maxWidth: w - 2 * pad - metaW - 16);
            string subtitle = string.IsNullOrEmpty(value: m.RunId)
                ? BenchmarkInfo.SuiteName
                : $"{BenchmarkInfo.SuiteName} · run {m.RunId}";
            sc.Text(x: pad, y: 54, text: subtitle, size: 12, ink: CardInk.Ink2, anchor: CardAnchor.Start, bold: false,
                maxWidth: w - 2 * pad);
            sc.Line(x1: pad, y1: 68, x2: w - pad, y2: 68, ink: CardInk.Grid);

            double tileW = (w - 2 * pad) / 4;
            KpiTiles(sc: sc, report: report, x: pad, y: 76, tileW: tileW, labelSize: 11.5, valueSize: 28, unitSize: 12,
                subSize: 11.5, scale: 2);
            sc.Line(x1: pad, y1: 154, x2: w - pad, y2: 154, ink: CardInk.Grid);

            const double leftW = 384;
            const double rightX = pad + leftW + 28;
            const double rightW = w - pad - rightX;
            const double titleY = 178;
            sc.Text(x: pad, y: titleY, text: "Score by group", size: 13, ink: CardInk.Ink, anchor: CardAnchor.Start,
                bold: true);
            if (report.HasExtreme) GroupLegend(sc: sc, right: pad + leftW, baseline: titleY, size: 11);

            double groupsBottom = GroupRows(sc: sc, groups: report.GroupBreakdown(),
                attempted: AttemptedGroups(report: report), x: pad, y: titleY + 10,
                width: leftW, rowH: 22, font: 11.5, scale: 2);

            sc.Text(x: rightX, y: titleY, text: "Dimensions", size: 13, ink: CardInk.Ink, anchor: CardAnchor.Start,
                bold: true);
            double dimsBottom = DimensionBars(sc: sc, dims: report.DimensionBreakdown(), x: rightX, y: titleY + 10,
                width: rightW, rowH: 22, font: 11.5);

            double bottom = System.Math.Max(val1: groupsBottom, val2: dimsBottom) + 14;
            sc.Line(x1: pad, y1: bottom, x2: w - pad, y2: bottom, ink: CardInk.Grid);
            sc.Text(x: pad, y: bottom + 20, text: SpeedFooter(report: report), size: 11, ink: CardInk.Muted,
                anchor: CardAnchor.Start, bold: false, maxWidth: w - 2 * pad);
            sc.Height = bottom + 34;
            return sc;
        }

        /// <summary>
        /// The 16:9 model card (1600x900 scene units) a Unity host rasterizes into <c>_modelcard.png</c> and
        /// <see cref="ToModelCardSvg"/> writes as vector: headline tiles (suite, extreme tier, verdicts,
        /// game-fit), per-group bars with the extreme overlay, a dimension dot plot on a 50–100 axis (so 90 and
        /// 100 sit a fifth of the axis apart), role-fitness bars, and a tokens/speed footer.
        /// </summary>
        public static BenchmarkCardScene ModelCardScene(BenchmarkReport report)
        {
            BenchmarkRunMetadata m = report.Metadata;
            const double w = 1600;
            const double h = 900;
            const double pad = 48;
            BenchmarkCardScene sc = new(width: w, height: h,
                title: $"{BenchmarkInfo.SuiteName} model card: {m.ModelId}", description: Describe(report: report));

            string brand = BenchmarkInfo.SuiteName;
            double brandW = BenchmarkCardScene.TextWidth(text: brand, size: 24);
            sc.Text(x: w - pad, y: 80, text: brand, size: 24, ink: CardInk.Muted, anchor: CardAnchor.End);
            sc.Text(x: pad, y: 84, text: m.ModelId, size: 46, ink: CardInk.Ink, anchor: CardAnchor.Start, bold: true,
                maxWidth: w - 2 * pad - brandW - 40);
            sc.Text(x: pad, y: 124, text: ModelCardMetaLine(report: report), size: 24, ink: CardInk.Ink2,
                anchor: CardAnchor.Start, bold: false, maxWidth: w - 2 * pad);
            sc.Line(x1: pad, y1: 150, x2: w - pad, y2: 150, ink: CardInk.Grid, width: 2);

            KpiTiles(sc: sc, report: report, x: pad, y: 172, tileW: (w - 2 * pad) / 4, labelSize: 24, valueSize: 84,
                unitSize: 30, subSize: 24, scale: 4);
            sc.Line(x1: pad, y1: 360, x2: w - pad, y2: 360, ink: CardInk.Grid, width: 2);

            const double titleY = 404;
            const double captionY = 436;
            const double rowsTop = 452;
            const double groupsX = pad;
            const double groupsW = 560;
            const double dimsX = groupsX + groupsW + 48;
            const double dimsW = 504;
            const double rolesX = dimsX + dimsW + 48;
            const double rolesW = w - pad - rolesX;

            sc.Text(x: groupsX, y: titleY, text: "Score by group", size: 28, ink: CardInk.Ink, anchor: CardAnchor.Start,
                bold: true);
            if (report.HasExtreme)
                GroupLegend(sc: sc, right: groupsX + groupsW, baseline: captionY, size: 22);
            else
                sc.Text(x: groupsX, y: captionY, text: "mean base per group, 0–100", size: 22, ink: CardInk.Muted);

            GroupRows(sc: sc, groups: report.GroupBreakdown(), attempted: AttemptedGroups(report: report), x: groupsX,
                y: rowsTop, width: groupsW, rowH: 42, font: 24, scale: 4);

            sc.Text(x: dimsX, y: titleY, text: "Dimensions", size: 28, ink: CardInk.Ink, anchor: CardAnchor.Start,
                bold: true);
            sc.Text(x: dimsX, y: captionY, text: "dot plot, axis 50–100, line at 90 = pass", size: 22,
                ink: CardInk.Muted,
                anchor: CardAnchor.Start, bold: false, maxWidth: dimsW);
            DimensionDots(sc: sc, dims: report.DimensionBreakdown(), x: dimsX, y: rowsTop, width: dimsW, rowH: 56,
                font: 24);

            RoleFitness.Result fit = RoleFitness.Evaluate(report: report);
            sc.Text(x: rolesX, y: titleY, text: "Game-fitness by role", size: 28, ink: CardInk.Ink,
                anchor: CardAnchor.Start, bold: true);
            sc.Text(x: rolesX, y: captionY, text: "rating 0–10 per game-dev role", size: 22, ink: CardInk.Muted,
                anchor: CardAnchor.Start, bold: false,
                maxWidth: rolesW);
            RoleRows(sc: sc, fit: fit, x: rolesX, y: rowsTop, width: rolesW, rowH: 56, font: 24);

            sc.Line(x1: pad, y1: 846, x2: w - pad, y2: 846, ink: CardInk.Grid, width: 2);
            sc.Text(x: pad, y: 880, text: SpeedFooter(report: report), size: 22, ink: CardInk.Muted,
                anchor: CardAnchor.Start, bold: false, maxWidth: w - 2 * pad);
            return sc;
        }

        /// <summary>The model card as a vector SVG — the headless twin of the Unity-rendered PNG.</summary>
        public static string ToModelCardSvg(BenchmarkReport report, CardTheme theme = CardTheme.Auto)
        {
            return ModelCardScene(report: report).ToSvg(theme: theme);
        }

        /// <summary>Four headline tiles: suite score, extreme tier, scenario verdicts, and game-fit.</summary>
        private static void KpiTiles(BenchmarkCardScene sc, BenchmarkReport report, double x, double y, double tileW,
            double labelSize, double valueSize, double unitSize, double subSize, double scale)
        {
            RoleFitness.Result fit = RoleFitness.Evaluate(report: report);
            bool anyAssessed = fit.Roles.Any(r => r.Assessed);
            double labelY = y + labelSize;
            double valueY = labelY + valueSize * 0.98;
            double subY = valueY + subSize * 2.1;
            double inner = 12 * scale / 2;

            for (int i = 1; i < 4; i++)
            {
                double dx = x + i * tileW;
                sc.Line(x1: dx, y1: y + 2, x2: dx, y2: subY + subSize * 0.3, ink: CardInk.Grid, width: scale / 2);
            }

            bool graded = report.HasGradedScenarios;
            if (graded)
                Tile(sc: sc, x: x, labelY: labelY, valueY: valueY, subY: subY, width: tileW - inner,
                    label: "Suite score", value: F1(v: report.SuiteBaseScore), unit: "/100",
                    sub: $"{Grade(suiteBase: report.SuiteBaseScore)} · regular tier {F1(v: report.RegularBaseScore)}",
                    labelSize: labelSize, valueSize: valueSize, unitSize: unitSize, subSize: subSize);
            else
                Tile(sc: sc, x: x, labelY: labelY, valueY: valueY, subY: subY, width: tileW - inner,
                    label: "Suite score", value: "–", unit: string.Empty,
                    sub: "no graded scenarios", labelSize: labelSize, valueSize: valueSize, unitSize: unitSize,
                    subSize: subSize);

            double tx = x + tileW + inner;
            if (report.HasExtreme)
            {
                Tile(sc: sc, x: tx, labelY: labelY, valueY: valueY, subY: subY, width: tileW - 2 * inner,
                    label: "Extreme tier", value: F1(v: report.ExtremeBaseScore),
                    unit: "/100", sub: $"{report.ExtremePassCount} of {report.ExtremeScenarioCount} scenarios pass",
                    labelSize: labelSize, valueSize: valueSize, unitSize: unitSize, subSize: subSize);
                double labelW = BenchmarkCardScene.TextWidth(text: "Extreme tier", size: labelSize);
                sc.Diamond(cx: tx + labelW + labelSize * 0.75, cy: labelY - labelSize * 0.33, r: labelSize * 0.36,
                    ink: CardInk.Extreme);
            }
            else
            {
                Tile(sc: sc, x: tx, labelY: labelY, valueY: valueY, subY: subY, width: tileW - 2 * inner,
                    label: "Extreme tier", value: "–", unit: string.Empty,
                    sub: graded ? "not in this run" : "unrated", labelSize: labelSize, valueSize: valueSize,
                    unitSize: unitSize, subSize: subSize);
            }

            tx = x + 2 * tileW + inner;
            int total = report.PassCount + report.PartialCount + report.FailCount;
            if (graded)
                Tile(sc: sc, x: tx, labelY: labelY, valueY: valueY, subY: subY, width: tileW - 2 * inner,
                    label: "Scenario verdicts",
                    value: $"{report.PassCount}/{total}", unit: "pass",
                    sub: $"{report.PartialCount} partial · {report.FailCount} fail", labelSize: labelSize,
                    valueSize: valueSize, unitSize: unitSize,
                    subSize: subSize);
            else
                Tile(sc: sc, x: tx, labelY: labelY, valueY: valueY, subY: subY, width: tileW - 2 * inner,
                    label: "Scenario verdicts", value: "–", unit: string.Empty,
                    sub: $"0 of {report.Results.Count} results graded", labelSize: labelSize, valueSize: valueSize,
                    unitSize: unitSize, subSize: subSize);

            double vbY = valueY + subSize * 0.55;
            VerdictBar(sc: sc, x: tx, y: vbY, width: (tileW - 2 * inner) * 0.8, height: 3 * scale,
                pass: report.PassCount, partial: report.PartialCount,
                fail: report.FailCount);

            tx = x + 3 * tileW + inner;
            Tile(sc: sc, x: tx, labelY: labelY, valueY: valueY, subY: subY, width: tileW - inner, label: "Game-fit",
                value: anyAssessed ? F1(v: fit.Overall) : "–", unit: anyAssessed ? "/10" : string.Empty,
                sub: anyAssessed ? $"best: {RoleFitness.ShortName(role: fit.BestRole)}"
                : graded ? "partial run, roles not rated" : "no graded scenarios",
                labelSize: labelSize, valueSize: valueSize, unitSize: unitSize, subSize: subSize);
        }

        /// <summary>The title, tile and table label of a run without one graded scenario.</summary>
        public const string NoGradedScenarios = "no graded scenarios";

        /// <summary>
        /// Why nothing was graded, by attribution: "4 result(s), none graded: 3 environment, 1 framework". Only
        /// the non-zero causes are named.
        /// </summary>
        private static string UngradedLine(BenchmarkReport report)
        {
            int environment = report.EnvironmentFailures;
            int framework = report.FrameworkFailures;
            int other = System.Math.Max(val1: 0, val2: report.UngradedResults - environment - framework);
            List<string> causes = new();
            if (environment > 0) causes.Add(item: $"{environment} environment");

            if (framework > 0) causes.Add(item: $"{framework} framework");

            if (other > 0) causes.Add(item: $"{other} not graded");

            string head = $"{report.Results.Count} result(s), none graded";
            return causes.Count == 0 ? head : head + ": " + string.Join(separator: ", ", values: causes);
        }

        /// <summary>Groups that produced at least one result, graded or not.</summary>
        private static HashSet<string> AttemptedGroups(BenchmarkReport report)
        {
            HashSet<string> groups = new(comparer: System.StringComparer.Ordinal);
            foreach (ScenarioResult result in report.Results) groups.Add(item: result.Group ?? string.Empty);

            return groups;
        }

        private static void Tile(BenchmarkCardScene sc, double x, double labelY, double valueY, double subY,
            double width, string label, string value, string unit, string sub, double labelSize, double valueSize,
            double unitSize, double subSize)
        {
            sc.Text(x: x, y: labelY, text: label, size: labelSize, ink: CardInk.Muted, anchor: CardAnchor.Start,
                bold: false, maxWidth: width);
            sc.TextWithSuffix(x: x, y: valueY, text: value, size: valueSize, ink: CardInk.Ink, bold: true, suffix: unit,
                suffixSize: unitSize, suffixInk: CardInk.Ink2, suffixBold: false,
                gap: unitSize * 0.3);
            sc.Text(x: x, y: subY, text: sub, size: subSize, ink: CardInk.Ink2, anchor: CardAnchor.Start, bold: false,
                maxWidth: width);
        }

        /// <summary>Part-to-whole bar of PASS / PARTIAL / FAIL in status colours, with surface gaps between segments.</summary>
        private static void VerdictBar(BenchmarkCardScene sc, double x, double y, double width, double height, int pass,
            int partial, int fail)
        {
            int total = pass + partial + fail;
            if (total <= 0)
            {
                sc.Rect(x: x, y: y, w: width, h: height, ink: CardInk.Track, radius: height / 2);
                return;
            }

            int[] counts = { pass, partial, fail };
            CardInk[] inks = { CardInk.Good, CardInk.Warning, CardInk.Critical };
            string[] names = { "pass", "partial", "fail" };
            int segments = counts.Count(c => c > 0);
            double gap = height >= 6 ? 4 : 2;
            double usable = width - gap * (segments - 1);
            double cx = x;
            for (int i = 0; i < 3; i++)
            {
                if (counts[i] <= 0) continue;

                double sw = usable * counts[i] / total;
                sc.Rect(x: cx, y: y, w: sw, h: height, ink: inks[i], radius: height / 2).Tooltip =
                    $"{counts[i]} {names[i]}";
                cx += sw + gap;
            }
        }

        /// <summary>
        /// Legend for group rows (bar = group mean, diamond = extreme scenario), right-aligned at
        /// <paramref name="right"/>. Only drawn when a run has the second series; one series needs no legend.
        /// </summary>
        private static void GroupLegend(BenchmarkCardScene sc, double right, double baseline, double size)
        {
            const string mean = "group mean";
            const string extreme = "extreme scenario";
            double extremeW = BenchmarkCardScene.TextWidth(text: extreme, size: size);
            double meanW = BenchmarkCardScene.TextWidth(text: mean, size: size);
            double swatch = size * 0.9;
            double cy = baseline - size * 0.35;
            double ex = right - extremeW;
            sc.Text(x: ex, y: baseline, text: extreme, size: size, ink: CardInk.Ink2);
            sc.Diamond(cx: ex - size * 0.65, cy: cy, r: size * 0.42, ink: CardInk.Extreme);
            double mx = ex - size * 1.2 - size * 1.2 - meanW;
            sc.Text(x: mx, y: baseline, text: mean, size: size, ink: CardInk.Ink2);
            sc.Rect(x: mx - swatch - size * 0.4, y: cy - swatch * 0.35, w: swatch, h: swatch * 0.7, ink: CardInk.Series,
                radius: 2);
        }

        /// <summary>
        /// One row per group G1–G8 (plus any unknown group the run reported): a 0–100 meter for the group mean
        /// with surface notches at 50 and 90, an extreme-scenario diamond on the same scale, and fixed value
        /// columns so the two numbers never collide. A group without a graded scenario stays unrated: "not
        /// graded" when it produced results (<paramref name="attempted"/>), "not run" otherwise. Returns the y
        /// below the axis labels.
        /// </summary>
        private static double GroupRows(BenchmarkCardScene sc, IReadOnlyList<GroupScore> groups,
            ICollection<string> attempted, double x, double y, double width, double rowH, double font, double scale)
        {
            Dictionary<string, GroupScore> byId = new();
            foreach (GroupScore g in groups) byId[key: g.Group ?? string.Empty] = g;

            List<string> ids = BenchmarkInfo.Groups.ToList();
            foreach (GroupScore g in groups)
                if (!ids.Contains(item: g.Group ?? string.Empty))
                    ids.Add(item: g.Group ?? string.Empty);

            double labelW = 0;
            foreach (string id in ids)
            {
                double lw = BenchmarkCardScene.TextWidth(text: id + " ", size: font, bold: true) +
                            BenchmarkCardScene.TextWidth(text: BenchmarkInfo.TitleFor(group: id), size: font);
                labelW = System.Math.Max(val1: labelW, val2: lw);
            }

            labelW = System.Math.Min(val1: labelW + font * 0.6, val2: width * 0.42);
            double meanW = BenchmarkCardScene.TextWidth(text: "100.0", size: font, bold: true) + font * 0.7;
            double extW = font * 1.1 + BenchmarkCardScene.TextWidth(text: "100.0", size: font) + font * 0.3;
            double barX = x + labelW;
            double barW = width - labelW - meanW - extW;
            double barH = System.Math.Max(val1: 6, val2: System.Math.Round(a: rowH * 0.34));
            double dr = barH * 0.62;

            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[index: i];
                double cy = y + i * rowH + rowH / 2;
                double baseline = cy + font * 0.35;
                sc.TextWithSuffix(x: x, y: baseline, text: id, size: font, ink: CardInk.Ink, bold: true,
                    suffix: BenchmarkInfo.TitleFor(group: id), suffixSize: font,
                    suffixInk: CardInk.Ink2, suffixBold: false, gap: font * 0.4, anchor: CardAnchor.Start,
                    maxWidth: labelW - font * 0.4);

                if (!byId.TryGetValue(key: id, value: out GroupScore g))
                {
                    sc.Text(x: barX, y: baseline, text: attempted.Contains(item: id) ? "not graded" : "not run",
                        size: font * 0.92,
                        ink: CardInk.Muted);
                    continue;
                }

                double top = cy - barH / 2;
                sc.Rect(x: barX, y: top, w: barW, h: barH, ink: CardInk.SeriesTrack, radius: barH / 2);
                sc.Rect(x: barX + barW * 0.5 - scale / 2, y: top, w: scale, h: barH, ink: CardInk.Surface);
                sc.Rect(x: barX + barW * 0.9 - scale / 2, y: top, w: scale, h: barH, ink: CardInk.Surface);
                double mean = Clamp(value: g.MeanBase, min: 0, max: 100);
                sc.Bar(x: barX, y: top, w: System.Math.Max(val1: barW * mean / 100.0, val2: scale), h: barH,
                        ink: CardInk.Series,
                        radius: System.Math.Min(val1: 2 * scale, val2: barH / 2)).Tooltip =
                    $"{id} {BenchmarkInfo.TitleFor(group: id)}: mean {F1(v: g.MeanBase)} over {g.Count} scenario(s), {g.PassCount} pass";
                sc.Text(x: barX + barW + meanW, y: baseline, text: F1(v: g.MeanBase), size: font, ink: CardInk.Ink,
                        anchor: CardAnchor.End, bold: true)
                    .Tabular = true;

                if (g.HasExtreme)
                {
                    double ext = Clamp(value: g.ExtremeMeanBase, min: 0, max: 100);
                    sc.Diamond(cx: barX + barW * ext / 100.0, cy: cy, r: dr, ink: CardInk.Extreme, ring: scale)
                            .Tooltip =
                        $"{id} extreme scenario: {F1(v: g.ExtremeMeanBase)}";
                    sc.Diamond(cx: barX + barW + meanW + font * 0.75, cy: cy, r: font * 0.3, ink: CardInk.Extreme);
                    sc.Text(x: x + width, y: baseline, text: F1(v: g.ExtremeMeanBase), size: font, ink: CardInk.Ink2,
                            anchor: CardAnchor.End)
                        .Tabular = true;
                }
                else
                {
                    sc.Text(x: x + width, y: baseline, text: "–", size: font, ink: CardInk.Muted,
                        anchor: CardAnchor.End);
                }
            }

            double axisY = y + ids.Count * rowH + font * 0.95;
            double tick = font * 0.85;
            sc.Text(x: barX, y: axisY, text: "0", size: tick, ink: CardInk.Muted);
            sc.Text(x: barX + barW * 0.5, y: axisY, text: "50", size: tick, ink: CardInk.Muted,
                anchor: CardAnchor.Middle);
            sc.Text(x: barX + barW * 0.9, y: axisY, text: "90 pass", size: tick, ink: CardInk.Muted,
                anchor: CardAnchor.Middle);
            return axisY + tick * 0.4;
        }

        /// <summary>Dimension mini-bars (0–100 meters with value column) for the compact results card.</summary>
        private static double DimensionBars(BenchmarkCardScene sc, IReadOnlyList<DimensionScore> dims, double x,
            double y, double width, double rowH, double font)
        {
            double labelW = BenchmarkCardScene.TextWidth(text: "Instruction adherence", size: font) + font * 0.6;
            double valueW = BenchmarkCardScene.TextWidth(text: "100.0", size: font, bold: true) + font * 0.5;
            double barX = x + labelW;
            double barW = width - labelW - valueW;
            double barH = System.Math.Max(val1: 6, val2: System.Math.Round(a: rowH * 0.3));
            int i = 0;
            foreach (BenchmarkDimension d in AllDimensions)
            {
                double cy = y + i * rowH + rowH / 2;
                double baseline = cy + font * 0.35;
                sc.Text(x: x, y: baseline, text: DimName(d: d), size: font, ink: CardInk.Ink2, anchor: CardAnchor.Start,
                    bold: false, maxWidth: labelW - font * 0.3);
                DimensionScore score = dims.FirstOrDefault(s => s.Dimension == d);
                if (score == null)
                {
                    sc.Text(x: barX, y: baseline, text: "not measured", size: font * 0.92, ink: CardInk.Muted);
                }
                else
                {
                    sc.Rect(x: barX, y: cy - barH / 2, w: barW, h: barH, ink: CardInk.SeriesTrack, radius: barH / 2);
                    sc.Bar(x: barX, y: cy - barH / 2,
                            w: System.Math.Max(val1: barW * Clamp(value: score.Score, min: 0, max: 100) / 100.0,
                                val2: 2), h: barH,
                            ink: CardInk.Series, radius: System.Math.Min(val1: 4, val2: barH / 2)).Tooltip =
                        $"{DimName(d: d)}: {F1(v: score.Score)}";
                    sc.Text(x: x + width, y: baseline, text: F1(v: score.Score), size: font, ink: CardInk.Ink,
                            anchor: CardAnchor.End, bold: true).Tabular =
                        true;
                }

                i++;
            }

            return y + i * rowH;
        }

        /// <summary>
        /// Dimension dot plot on a 50–100 axis: dots encode position, not length, so starting the axis at 50
        /// is honest and gives 90 vs 100 a fifth of the axis. Scores under 50 sit on the left edge; the value
        /// column always prints the true number.
        /// </summary>
        private static void DimensionDots(BenchmarkCardScene sc, IReadOnlyList<DimensionScore> dims, double x,
            double y, double width, double rowH, double font)
        {
            const double axisMin = 50;
            double labelW = BenchmarkCardScene.TextWidth(text: "Task completion", size: font) + font * 0.8;
            double valueW = BenchmarkCardScene.TextWidth(text: "100.0", size: font, bold: true) + font * 0.6;
            double r = font * 0.38;
            double ax0 = x + labelW + r;
            double ax1 = x + width - valueW - r;
            double rows = AllDimensions.Length;
            double bottom = y + rows * rowH;

            for (int t = 50; t <= 100; t += 10)
            {
                double gx = ax0 + (ax1 - ax0) * (t - axisMin) / (100 - axisMin);
                bool pass = t == 90;
                sc.Line(x1: gx, y1: y + 4, x2: gx, y2: bottom - 4, ink: pass ? CardInk.Muted : CardInk.Grid, width: 2);
                sc.Text(x: gx, y: bottom + font * 0.95, text: t.ToString(provider: CultureInfo.InvariantCulture),
                    size: font * 0.85,
                    ink: CardInk.Muted, anchor: CardAnchor.Middle);
            }

            bool anyBelow = false;
            int i = 0;
            foreach (BenchmarkDimension d in AllDimensions)
            {
                double cy = y + i * rowH + rowH / 2;
                double baseline = cy + font * 0.35;
                sc.Text(x: x, y: baseline, text: DimShortName(d: d), size: font, ink: CardInk.Ink2,
                    anchor: CardAnchor.Start, bold: false, maxWidth: labelW - font * 0.4);
                DimensionScore score = dims.FirstOrDefault(s => s.Dimension == d);
                if (score == null)
                {
                    sc.Text(x: x + width, y: baseline, text: "n/a", size: font, ink: CardInk.Muted,
                        anchor: CardAnchor.End);
                    i++;
                    continue;
                }

                double v = Clamp(value: score.Score, min: 0, max: 100);
                anyBelow |= v < axisMin;
                double px = ax0 + (ax1 - ax0) * (System.Math.Max(val1: v, val2: axisMin) - axisMin) / (100 - axisMin);
                sc.Circle(cx: px, cy: cy, r: r, ink: CardInk.Series, ring: 4).Tooltip =
                    $"{DimName(d: d)}: {F1(v: score.Score)}";
                sc.Text(x: x + width, y: baseline, text: F1(v: score.Score), size: font, ink: CardInk.Ink,
                    anchor: CardAnchor.End, bold: true).Tabular = true;
                i++;
            }

            if (anyBelow)
                sc.Text(x: x, y: bottom + font * 0.95, text: "<50 on edge", size: font * 0.85, ink: CardInk.Muted);
        }

        /// <summary>Role-fitness rows: name, verdict and rating on one line, a 0–10 meter below it.</summary>
        private static void RoleRows(BenchmarkCardScene sc, RoleFitness.Result fit, double x, double y, double width,
            double rowH, double font)
        {
            double barH = System.Math.Max(val1: 6, val2: System.Math.Round(a: rowH * 0.2));
            double valueW = BenchmarkCardScene.TextWidth(text: "10.0", size: font, bold: true);
            for (int i = 0; i < fit.Roles.Count; i++)
            {
                RoleFitness.RoleScore role = fit.Roles[index: i];
                double top = y + i * rowH;
                double baseline = top + font * 0.95;
                string verdict = role.Assessed ? role.Verdict.ToLowerInvariant() : "not assessed";
                double verdictW = BenchmarkCardScene.TextWidth(text: verdict, size: font * 0.85);
                sc.Text(x: x, y: baseline, text: RoleFitness.ShortName(role: role.Role), size: font, ink: CardInk.Ink2,
                    anchor: CardAnchor.Start, bold: false,
                    maxWidth: width - valueW - verdictW - font * 1.4);
                sc.Text(x: x + width - valueW - font * 0.6, y: baseline, text: verdict, size: font * 0.85,
                    ink: CardInk.Muted, anchor: CardAnchor.End);
                double barY = baseline + font * 0.45;
                sc.Rect(x: x, y: barY, w: width, h: barH, ink: CardInk.SeriesTrack, radius: barH / 2);
                if (role.Assessed)
                {
                    double frac = Clamp(value: role.Rating, min: 0, max: 10) / 10.0;
                    sc.Bar(x: x, y: barY, w: System.Math.Max(val1: width * frac, val2: 2), h: barH, ink: CardInk.Series,
                            radius: barH / 2).Tooltip =
                        $"{role.Role}: {F1(v: role.Rating)}/10, {role.Verdict}";
                    sc.Text(x: x + width, y: baseline, text: F1(v: role.Rating), size: font, ink: CardInk.Ink,
                            anchor: CardAnchor.End, bold: true).Tabular =
                        true;
                }
                else
                {
                    sc.Text(x: x + width, y: baseline, text: "–", size: font, ink: CardInk.Muted,
                        anchor: CardAnchor.End);
                }
            }
        }

        private static readonly BenchmarkDimension[] AllDimensions =
        {
            BenchmarkDimension.ToolCorrectness, BenchmarkDimension.IntentSequence,
            BenchmarkDimension.TaskCompletion, BenchmarkDimension.Determinism,
            BenchmarkDimension.Reasoning, BenchmarkDimension.InstructionAdherence
        };

        private static string SuiteAndDate(BenchmarkRunMetadata m)
        {
            string suite = string.IsNullOrEmpty(value: m.SuiteVersion)
                ? BenchmarkInfo.Version
                : "suite v" + m.SuiteVersion;
            string date = RunDate(m: m);
            return string.IsNullOrEmpty(value: date) ? suite : suite + " · " + date;
        }

        private static string ModelCardMetaLine(BenchmarkReport report)
        {
            BenchmarkRunMetadata m = report.Metadata;
            List<string> parts = new() { SuiteAndDate(m: m) };
            if (!string.IsNullOrEmpty(value: m.RunId)) parts.Add(item: "run " + m.RunId);

            parts.Add(item: report.HasGradedScenarios
                ? $"{report.ScenarioCount} scenarios × {System.Math.Max(val1: 1, val2: m.Repetitions)} rep"
                : $"0 of {report.Results.Count} results graded");
            if (!string.IsNullOrEmpty(value: m.Backend)) parts.Add(item: m.Backend);

            return string.Join(separator: " · ", values: parts);
        }

        /// <summary>The run date as yyyy-MM-dd, from the timestamp or else the run id; empty when neither parses.</summary>
        private static string RunDate(BenchmarkRunMetadata m)
        {
            if (!string.IsNullOrEmpty(value: m.TimestampUtc) && m.TimestampUtc.Length >= 10 &&
                m.TimestampUtc[index: 4] == '-')
                return m.TimestampUtc.Substring(startIndex: 0, length: 10);

            string id = m.RunId ?? string.Empty;
            if (id.Length >= 8 && id.Take(count: 8).All(predicate: char.IsDigit))
                return
                    $"{id.Substring(startIndex: 0, length: 4)}-{id.Substring(startIndex: 4, length: 2)}-{id.Substring(startIndex: 6, length: 2)}";

            return string.Empty;
        }

        private static string SpeedFooter(BenchmarkReport report)
        {
            if (!report.HasGradedScenarios)
                return $"No model measurement: {UngradedLine(report: report)} · {N0(v: report.TotalTokens)} tokens · " +
                       $"{report.TotalToolCalls} tool calls, {report.TotalFailedToolCalls} failed · " +
                       $"{Duration(ms: report.TotalLatencyMs)}";

            return $"{N0(v: report.TotalTokens)} tokens ({N0(v: report.TotalCompletionTokens)} generated) · " +
                   $"{F1(v: report.ClientTurnTokensPerSecond)} tok/s client-turn · {Duration(ms: report.TotalLatencyMs)} · " +
                   $"{report.TotalToolCalls} tool calls, {report.TotalFailedToolCalls} failed · " +
                   "speed is reported, never scored";
        }

        /// <summary>Plain-text summary of the card for screen readers (SVG <c>&lt;desc&gt;</c>).</summary>
        private static string Describe(BenchmarkReport report)
        {
            if (!report.HasGradedScenarios)
                return $"No graded scenarios: {UngradedLine(report: report)}. This run has no suite score.";

            StringBuilder sb = new();
            sb.Append(
                    value:
                    $"Suite score {F1(v: report.SuiteBaseScore)} of 100 ({Grade(suiteBase: report.SuiteBaseScore)}), regular tier ")
                .Append(value: F1(v: report.RegularBaseScore));
            sb.Append(value: report.HasExtreme
                ? $", extreme tier {F1(v: report.ExtremeBaseScore)} with {report.ExtremePassCount} of {report.ExtremeScenarioCount} passing"
                : ", no extreme tier");
            sb.Append(value: $"; {report.PassCount} pass, {report.PartialCount} partial, {report.FailCount} fail.");
            foreach (GroupScore g in report.GroupBreakdown())
            {
                sb.Append(value: $" {g.Group} {F1(v: g.MeanBase)}");
                if (g.HasExtreme) sb.Append(value: $" (extreme {F1(v: g.ExtremeMeanBase)})");

                sb.Append(value: '.');
            }

            return sb.ToString();
        }

        private static string Duration(double ms)
        {
            if (!double.IsFinite(d: ms) || ms <= 0) return "0 s";

            double s = ms / 1000.0;
            return s < 120 ? $"{F1(v: s)} s" : $"{F1(v: s / 60.0)} min";
        }

        /// <summary>
        /// Inline dimension chart for the Markdown body: 0–100 meters plus the efficiency-bonus row. Styles are
        /// scoped with their own class prefix because inline SVG shares the page's stylesheet.
        /// </summary>
        private static string DimensionSummarySvg(IReadOnlyList<DimensionScore> dims, double meanEfficiencyBonus)
        {
            const double w = 640;
            const double pad = 20;
            const double rowH = 26;
            const double font = 12;
            BenchmarkCardScene sc = new(width: w, height: 0, title: "Scores by dimension");
            double bottom = DimensionBars(sc: sc, dims: dims, x: pad, y: 12, width: w - 2 * pad, rowH: rowH,
                font: font);
            double cy = bottom + rowH / 2;
            double labelW = BenchmarkCardScene.TextWidth(text: "Instruction adherence", size: font) + font * 0.6;
            double valueW = BenchmarkCardScene.TextWidth(text: "100.0", size: font, bold: true) + font * 0.5;
            double barW = w - 2 * pad - labelW - valueW;
            double pct = GoalScore.MaxBonus <= 0
                ? 0
                : Clamp(value: meanEfficiencyBonus / GoalScore.MaxBonus * 100.0, min: 0, max: 100);
            sc.Text(x: pad, y: cy + font * 0.35, text: "Efficiency bonus", size: font, ink: CardInk.Ink2);
            sc.Rect(x: pad + labelW, y: cy - 4, w: barW, h: 8, ink: CardInk.SeriesTrack, radius: 4);
            sc.Bar(x: pad + labelW, y: cy - 4, w: System.Math.Max(val1: barW * pct / 100.0, val2: 2), h: 8,
                ink: CardInk.Series);
            sc.Text(x: w - pad, y: cy + font * 0.35, text: $"{F(v: meanEfficiencyBonus)}/{F(v: GoalScore.MaxBonus)}",
                size: font, ink: CardInk.Ink,
                anchor: CardAnchor.End, bold: true);
            sc.Height = bottom + rowH + 12;
            return sc.ToSvg(theme: CardTheme.Auto, classPrefix: "bcdim");
        }

        private static double Clamp(double value, double min, double max)
        {
            if (!double.IsFinite(d: value)) return min;

            return value < min ? min : value > max ? max : value;
        }

        private static string F1(double v)
        {
            if (!double.IsFinite(d: v)) v = 0;

            return v.ToString(format: "0.0", provider: CultureInfo.InvariantCulture);
        }

        private static string N0(long v)
        {
            return v.ToString(format: "#,0", provider: CultureInfo.InvariantCulture);
        }

        /// <summary>Header for the rolling <c>INDEX.md</c> that lists every run (written once, when missing).</summary>
        public static string IndexHeader()
        {
            StringBuilder sb = new();
            sb.AppendLine(value: $"# {BenchmarkInfo.SuiteName} {BenchmarkInfo.Version} — Index");
            sb.AppendLine();
            sb.AppendLine(value: "Newest runs are appended at the bottom. Click a report to open it.");
            sb.AppendLine();
            sb.AppendLine(
                value: "| Date (UTC) | Model | Score | Verdict (P/PA/F) | Pass-rate | By group | Tokens | Report |");
            sb.AppendLine(value: "|---|---|---:|---|---:|---|---:|---|");
            return sb.ToString();
        }

        /// <summary>One <c>INDEX.md</c> table row summarizing a run and linking to its report file.</summary>
        public static string IndexRow(BenchmarkReport report, string reportFileName)
        {
            BenchmarkRunMetadata m = report.Metadata;
            StringBuilder groups = new();
            IReadOnlyList<GroupScore> gs = report.GroupBreakdown();
            for (int i = 0; i < gs.Count; i++)
            {
                groups.Append(value: $"{gs[index: i].Group} {F(v: gs[index: i].MeanBase)}");
                if (i < gs.Count - 1) groups.Append(value: ", ");
            }

            // WHY: INDEX.md keeps its header from the first run, so the extreme sub-score rides inside the
            // existing Score cell instead of adding a column that older rows would not have.
            string extreme = report.HasExtreme ? $" (ext {F(v: report.ExtremeBaseScore)})" : string.Empty;
            string score = report.HasGradedScenarios
                ? $"**{F(v: report.SuiteBaseScore)}**{extreme}"
                : $"n/a ({NoGradedScenarios})";
            string passRate = report.HasGradedScenarios ? $"{F(v: report.PassRate * 100)}%" : "–";
            return $"| {m.TimestampUtc} | `{m.ModelId}` | {score} | " +
                   $"{report.PassCount}/{report.PartialCount}/{report.FailCount} | {passRate} | " +
                   $"{groups} | {report.TotalTokens} | [{reportFileName}]({reportFileName}) |";
        }

        public static string ToJson(BenchmarkReport report)
        {
            BenchmarkRunMetadata m = report.Metadata;
            StringBuilder sb = new();
            sb.Append(value: '{');
            sb.Append(value: "\"metadata\":{");
            sb.Append(value: Str(key: "runId", value: m.RunId)).Append(value: ',');
            sb.Append(value: Str(key: "timestampUtc", value: m.TimestampUtc)).Append(value: ',');
            sb.Append(value: Str(key: "modelId", value: m.ModelId)).Append(value: ',');
            sb.Append(value: Str(key: "backend", value: m.Backend)).Append(value: ',');
            sb.Append(value: Bool(key: "nativeToolCalling", value: m.NativeToolCalling)).Append(value: ',');
            sb.Append(value: Bool(key: "streaming", value: m.Streaming)).Append(value: ',');
            sb.Append(value: Num(key: "maxParallelToolCalls", value: m.MaxParallelToolCalls)).Append(value: ',');
            sb.Append(value: m.Temperature.HasValue
                    ? Num(key: "temperature", value: m.Temperature.Value)
                    : "\"temperature\":null")
                .Append(value: ',');
            sb.Append(value: Str(key: "reasoningEffort", value: m.ReasoningEffort ?? "")).Append(value: ',');
            sb.Append(value: Num(key: "repetitions", value: m.Repetitions)).Append(value: ',');
            sb.Append(value: Str(key: "unityVersion", value: m.UnityVersion)).Append(value: ',');
            sb.Append(value: Str(key: "suiteVersion", value: m.SuiteVersion)).Append(value: ',');
            sb.Append(value: m.ProviderStallSeconds.HasValue
                ? Num(key: "providerStallSeconds", value: m.ProviderStallSeconds.Value)
                : "\"providerStallSeconds\":null").Append(value: ',');
            sb.Append(value: Bool(key: "resumed", value: m.Resumed)).Append(value: ',');
            sb.Append(value: Num(key: "segmentCount", value: m.Segments.Count)).Append(value: ',');
            sb.Append(value: Num(key: "totalWallSeconds", value: m.TotalWallSeconds)).Append(value: ',');
            sb.Append(value: "\"segments\":")
                .Append(value: Newtonsoft.Json.JsonConvert.SerializeObject(value: m.Segments, settings: CamelCaseJson));
            sb.Append(value: "},");

            sb.Append(value: "\"summary\":{");
            sb.Append(value: Num(key: "suiteBaseScore", value: report.SuiteBaseScore)).Append(value: ',');
            sb.Append(value: Num(key: "meanBonus", value: report.MeanBonus)).Append(value: ',');
            sb.Append(value: Num(key: "passRate", value: report.PassRate)).Append(value: ',');
            sb.Append(value: Num(key: "pass", value: report.PassCount)).Append(value: ',');
            sb.Append(value: Num(key: "partial", value: report.PartialCount)).Append(value: ',');
            sb.Append(value: Num(key: "fail", value: report.FailCount)).Append(value: ',');
            sb.Append(value: Num(key: "frameworkFailures", value: report.FrameworkFailures)).Append(value: ',');
            sb.Append(value: Num(key: "environmentFailures", value: report.EnvironmentFailures)).Append(value: ',');
            sb.Append(value: Num(key: "totalTokens", value: report.TotalTokens)).Append(value: ',');
            sb.Append(value: Num(key: "totalPromptTokens", value: report.TotalPromptTokens)).Append(value: ',');
            sb.Append(value: Num(key: "totalCompletionTokens", value: report.TotalCompletionTokens)).Append(value: ',');
            sb.Append(value: Num(key: "totalGenerationMs", value: report.TotalGenerationMs)).Append(value: ',');
            sb.Append(value: Num(key: "generationTokensPerSecond", value: report.GenerationTokensPerSecond))
                .Append(value: ',');
            sb.Append(value: Num(key: "totalClientTurnMs", value: report.TotalClientTurnMs)).Append(value: ',');
            sb.Append(value: Num(key: "clientTurnTokensPerSecond", value: report.ClientTurnTokensPerSecond))
                .Append(value: ',');
            sb.Append(value: Num(key: "totalCostUsd", value: report.TotalCostUsd)).Append(value: ',');
            sb.Append(value: Num(key: "totalLatencyMs", value: report.TotalLatencyMs)).Append(value: ',');
            sb.Append(value: Num(key: "meanEfficiencyBonus", value: report.MeanEfficiencyBonus)).Append(value: ',');
            sb.Append(value: Num(key: "meanTokenBonus", value: report.MeanTokenBonus)).Append(value: ',');
            sb.Append(value: Num(key: "meanTimeBonus", value: report.MeanTimeBonus)).Append(value: ',');
            sb.Append(value: Num(key: "totalToolCalls", value: report.TotalToolCalls)).Append(value: ',');
            sb.Append(value: Num(key: "failedToolCalls", value: report.TotalFailedToolCalls)).Append(value: ',');
            sb.Append(value: Num(key: "invalidCommands", value: report.TotalInvalidCommands)).Append(value: ',');
            sb.Append(value: Num(key: "effectiveTokensPerSecond", value: report.EffectiveTokensPerSecond))
                .Append(value: ',');
            sb.Append(value: Num(key: "scenarios", value: report.ScenarioCount)).Append(value: ',');
            sb.Append(value: Num(key: "regularBaseScore", value: report.RegularBaseScore)).Append(value: ',');
            sb.Append(value: Num(key: "regularScenarios", value: report.RegularScenarioCount)).Append(value: ',');
            sb.Append(value: Num(key: "extremeBaseScore", value: report.ExtremeBaseScore)).Append(value: ',');
            sb.Append(value: Num(key: "extremeScenarios", value: report.ExtremeScenarioCount)).Append(value: ',');
            sb.Append(value: Num(key: "extremePass", value: report.ExtremePassCount)).Append(value: ',');
            sb.Append(value: "\"groups\":{");
            IReadOnlyList<GroupScore> gjson = report.GroupBreakdown();
            for (int i = 0; i < gjson.Count; i++)
            {
                GroupScore g = gjson[index: i];
                if (i > 0) sb.Append(value: ',');

                sb.Append(value: '"').Append(value: Escape(value: g.Group ?? string.Empty)).Append(value: "\":{");
                sb.Append(value: Num(key: "meanBase", value: g.MeanBase)).Append(value: ',');
                sb.Append(value: Num(key: "scenarios", value: g.Count)).Append(value: ',');
                sb.Append(value: Num(key: "pass", value: g.PassCount)).Append(value: ',');
                sb.Append(value: Num(key: "regularBase", value: g.RegularMeanBase)).Append(value: ',');
                sb.Append(value: Num(key: "regularScenarios", value: g.RegularCount)).Append(value: ',');
                sb.Append(value: Num(key: "extremeBase", value: g.ExtremeMeanBase)).Append(value: ',');
                sb.Append(value: Num(key: "extremeScenarios", value: g.ExtremeCount)).Append(value: ',');
                sb.Append(value: Num(key: "extremePass", value: g.ExtremePassCount));
                sb.Append(value: '}');
            }

            sb.Append(value: "},");
            sb.Append(value: "\"dimensions\":{");
            IReadOnlyList<DimensionScore> djson = report.DimensionBreakdown();
            for (int i = 0; i < djson.Count; i++)
            {
                if (i > 0) sb.Append(value: ',');

                sb.Append(value: Num(key: djson[index: i].Dimension.ToString(), value: djson[index: i].Score));
            }

            sb.Append(value: "},");

            RoleFitness.Result fit = RoleFitness.Evaluate(report: report);
            sb.Append(value: Num(key: "gameFitOverall", value: fit.Overall)).Append(value: ',');
            sb.Append(value: Str(key: "bestRole", value: fit.BestRole)).Append(value: ',');
            sb.Append(value: "\"roles\":{");
            bool firstRole = true;
            foreach (RoleFitness.RoleScore r in fit.Roles)
            {
                if (!r.Assessed) continue; // omit unrated roles so the history window does not show them as 0

                if (!firstRole) sb.Append(value: ',');

                firstRole = false;
                sb.Append(value: Num(key: r.Role, value: r.Rating));
            }

            sb.Append(value: "}");
            sb.Append(value: "},");

            sb.Append(value: "\"results\":[");
            for (int i = 0; i < report.Results.Count; i++)
            {
                ScenarioResult r = report.Results[index: i];
                if (i > 0) sb.Append(value: ',');

                if (!string.IsNullOrEmpty(value: r.ImportedJson))
                {
                    sb.Append(value: r.ImportedJson);
                    continue;
                }

                sb.Append(value: '{');
                sb.Append(value: Str(key: "castlePrefabPath", value: r.CastlePrefabPath)).Append(value: ',');
                sb.Append(value: Str(key: "sessionTranscript", value: r.SessionTranscript)).Append(value: ',');
                sb.Append(value: Str(key: "whatItChecks", value: r.WhatItChecks)).Append(value: ',');
                sb.Append(value: Num(key: "failedToolCalls", value: r.FailedToolCalls)).Append(value: ',');
                sb.Append(value: Num(key: "invalidCommands", value: r.InvalidCommands)).Append(value: ',');
                sb.Append(value: Bool(key: "tokensFromProvider", value: r.TokensFromProvider)).Append(value: ',');
                sb.Append(value: Num(key: "correctnessBonus", value: r.Score.CorrectnessBonus)).Append(value: ',');
                sb.Append(value: Num(key: "tokenBonus", value: r.Score.TokenBonus)).Append(value: ',');
                sb.Append(value: Num(key: "timeBonus", value: r.Score.TimeBonus)).Append(value: ',');
                sb.Append(value: Num(key: "efficiencyBonus", value: r.Score.EfficiencyBonus)).Append(value: ',');
                sb.Append(value: Num(key: "mergedBase", value: r.Score.MergedBase)).Append(value: ',');
                sb.Append(value: Num(key: "judgeWeight", value: r.Score.JudgeWeight)).Append(value: ',');
                sb.Append(value: double.IsNaN(d: r.Score.JudgeScore)
                    ? "\"judgeScore\":null"
                    : Num(key: "judgeScore", value: r.Score.JudgeScore)).Append(value: ',');
                sb.Append(value: r.Score.HardCap.HasValue
                        ? Num(key: "hardCap", value: r.Score.HardCap.Value)
                        : "\"hardCap\":null")
                    .Append(value: ',');
                sb.Append(value: r.ProviderPromptTokens.HasValue
                    ? Num(key: "providerPromptTokens", value: r.ProviderPromptTokens.Value)
                    : "\"providerPromptTokens\":null").Append(value: ',');
                sb.Append(value: r.ProviderCompletionTokens.HasValue
                    ? Num(key: "providerCompletionTokens", value: r.ProviderCompletionTokens.Value)
                    : "\"providerCompletionTokens\":null").Append(value: ',');
                sb.Append(value: "\"penaltyDetails\":")
                    .Append(value: Newtonsoft.Json.JsonConvert.SerializeObject(value: r.Penalties,
                        settings: CamelCaseJson)).Append(value: ',');
                sb.Append(value: Str(key: "scenarioId", value: r.ScenarioId)).Append(value: ',');
                sb.Append(value: Str(key: "scenarioName", value: r.ScenarioName)).Append(value: ',');
                sb.Append(value: Str(key: "group", value: r.Group)).Append(value: ',');
                sb.Append(value: Bool(key: "extreme", value: r.Extreme)).Append(value: ',');
                sb.Append(value: Str(key: "modelId", value: r.ModelId)).Append(value: ',');
                sb.Append(value: Num(key: "repetition", value: r.Repetition)).Append(value: ',');
                sb.Append(value: Str(key: "classification", value: r.Classification.ToString())).Append(value: ',');
                sb.Append(value: Str(key: "attribution", value: r.Attribution.ToString())).Append(value: ',');
                sb.Append(value: Bool(key: "excludeFromScoring", value: r.ExcludeFromScoring)).Append(value: ',');
                sb.Append(value: Bool(key: "interrupted", value: r.Interrupted)).Append(value: ',');
                sb.Append(value: Num(key: "base", value: r.Score.Base)).Append(value: ',');
                sb.Append(value: Num(key: "bonus", value: r.Score.Bonus)).Append(value: ',');
                sb.Append(value: Num(key: "total", value: r.Score.Total)).Append(value: ',');
                sb.Append(value: Num(key: "checkpointScore", value: r.Score.CheckpointScore)).Append(value: ',');
                sb.Append(value: Num(key: "penalties", value: r.Score.Penalties)).Append(value: ',');
                sb.Append(value: Num(key: "turns", value: r.Turns)).Append(value: ',');
                sb.Append(value: Num(key: "toolCalls", value: r.ToolCalls)).Append(value: ',');
                sb.Append(value: Num(key: "promptTokens", value: r.PromptTokens)).Append(value: ',');
                sb.Append(value: Num(key: "completionTokens", value: r.CompletionTokens)).Append(value: ',');
                sb.Append(value: Num(key: "generationMs", value: r.GenerationMs)).Append(value: ',');
                sb.Append(value: Num(key: "clientTurnMs", value: r.ClientTurnMs)).Append(value: ',');
                sb.Append(value: Num(key: "latencyMs", value: r.LatencyMs)).Append(value: ',');
                sb.Append(value: Num(key: "costUsd", value: r.CostUsd)).Append(value: ',');
                sb.Append(value: Bool(key: "costKnown", value: r.CostKnown)).Append(value: ',');
                sb.Append(value: Bool(key: "timedOut", value: r.TimedOut)).Append(value: ',');
                sb.Append(value: Str(key: "failure", value: r.Failure)).Append(value: ',');
                sb.Append(value: "\"checkpoints\":[");
                for (int c = 0; c < r.Checkpoints.Count; c++)
                {
                    BenchmarkCheckpoint cp = r.Checkpoints[index: c];
                    if (c > 0) sb.Append(value: ',');

                    sb.Append(value: '{');
                    sb.Append(value: Str(key: "id", value: cp.Id)).Append(value: ',');
                    sb.Append(value: Str(key: "description", value: cp.Description)).Append(value: ',');
                    sb.Append(value: Num(key: "weight", value: cp.Weight)).Append(value: ',');
                    sb.Append(value: Bool(key: "passed", value: cp.Passed)).Append(value: ',');
                    sb.Append(value: Bool(key: "mandatory", value: cp.Mandatory)).Append(value: ',');
                    sb.Append(value: Str(key: "dimension", value: cp.Dimension.ToString())).Append(value: ',');
                    sb.Append(value: Str(key: "detail", value: cp.Detail));
                    sb.Append(value: '}');
                }

                sb.Append(value: ']');
                sb.Append(value: '}');
            }

            sb.Append(value: ']');
            sb.Append(value: '}');
            return report.PreserveSummary(outputJson: sb.ToString());
        }

        private static string Verdict(ScenarioResult r)
        {
            if (r.Interrupted) return "INTERRUPTED (not scored)";
            if (r.ExcludeFromScoring || r.Attribution == FailureAttribution.NotGraded) return "NOT GRADED";
            if (r.Attribution == FailureAttribution.Environment) return "ENVIRONMENT (not scored)";
            if (r.Attribution == FailureAttribution.Framework) return "FRAMEWORK (not scored)";
            return VerdictText(c: r.Classification);
        }

        private static string VerdictText(BenchmarkClassification c)
        {
            return c switch
            {
                BenchmarkClassification.Pass => "✅ PASS",
                BenchmarkClassification.Partial => "🟡 PARTIAL",
                _ => "❌ FAIL"
            };
        }

        private static string RoleVerdict(string verdict)
        {
            return verdict switch
            {
                "Strong fit" => "✅ Strong fit",
                "Usable" => "🟢 Usable",
                "Limited" => "🟡 Limited",
                "Not assessed" => "⚪ Not assessed",
                _ => "❌ Not suitable"
            };
        }

        private static string Grade(double suiteBase)
        {
            if (suiteBase >= 90) return "Excellent";

            if (suiteBase >= 75) return "Strong";

            if (suiteBase >= 50) return "Mixed";

            return suiteBase >= 25 ? "Weak" : "Failing";
        }

        /// <summary>Unicode progress bar for a 0..100 percentage (renders in any Markdown viewer).</summary>
        private static string Bar(double pct, int width = 24)
        {
            if (double.IsNaN(d: pct)) pct = 0;

            pct = pct < 0 ? 0 : pct > 100 ? 100 : pct;
            int filled = (int)System.Math.Round(a: pct / 100.0 * width);
            return new string(c: '█', count: filled) + new string(c: '░', count: width - filled);
        }

        private static string DimName(BenchmarkDimension d)
        {
            return d switch
            {
                BenchmarkDimension.ToolCorrectness => "Tool correctness",
                BenchmarkDimension.IntentSequence => "Intent & sequence",
                BenchmarkDimension.TaskCompletion => "Task completion",
                BenchmarkDimension.Determinism => "Determinism",
                BenchmarkDimension.Reasoning => "Reasoning",
                BenchmarkDimension.InstructionAdherence => "Instruction adherence",
                _ => d.ToString()
            };
        }

        /// <summary>Card label of a dimension, short enough for the model card's dot-plot column.</summary>
        private static string DimShortName(BenchmarkDimension d)
        {
            return d switch
            {
                BenchmarkDimension.ToolCorrectness => "Tool use",
                BenchmarkDimension.IntentSequence => "Intent & order",
                BenchmarkDimension.TaskCompletion => "Task completion",
                BenchmarkDimension.Determinism => "Determinism",
                BenchmarkDimension.Reasoning => "Reasoning",
                BenchmarkDimension.InstructionAdherence => "Instructions",
                _ => d.ToString()
            };
        }

        /// <summary>The per-group scorecard table: scenarios, mean base, pass count and the extreme result.</summary>
        private static void AppendGroupTable(StringBuilder sb, IReadOnlyList<GroupScore> groups)
        {
            sb.AppendLine();
            sb.AppendLine(value: "## 🧩 Scores by group");
            sb.AppendLine();
            if (groups.Count == 0)
            {
                sb.AppendLine(value: "_No graded groups._");
                return;
            }

            sb.AppendLine(value: "| Group | Focus | Scenarios | Mean base | Pass | Extreme |");
            sb.AppendLine(value: "|---|---|---:|---:|---:|---|");
            foreach (GroupScore g in groups)
            {
                string extreme = g.HasExtreme
                    ? $"{F(v: g.ExtremeMeanBase)} ({g.ExtremePassCount}/{g.ExtremeCount} pass)"
                    : "—";
                sb.AppendLine(
                    value:
                    $"| {g.Group} | {BenchmarkInfo.TitleFor(group: g.Group)} | {g.Count} | {F(v: g.MeanBase)} | " +
                    $"{g.PassCount}/{g.Count} | {extreme} |");
            }
        }

        /// <summary>The extreme-tier section: sub-score headline plus one row per extreme scenario.</summary>
        private static void AppendExtremeSection(StringBuilder sb, BenchmarkReport report)
        {
            sb.AppendLine();
            if (!report.HasExtreme)
            {
                sb.AppendLine(value: "## 🔥 Extreme tier");
                sb.AppendLine();
                sb.AppendLine(value: "_No extreme-tier scenario was graded in this run._");
                return;
            }

            sb.AppendLine(value: $"## 🔥 Extreme tier — {F(v: report.ExtremeBaseScore)}/100 " +
                                 $"({report.ExtremePassCount}/{report.ExtremeScenarioCount} pass)");
            sb.AppendLine();
            sb.AppendLine(
                value: "_One deliberately hard scenario per group (G6 has none). The regular tier saturates near " +
                       "100 for frontier models; this sub-score keeps separating them. It also counts in the " +
                       "suite score._");
            sb.AppendLine();
            sb.AppendLine(value: "| Group | Scenario | Mean base | Verdict | Reps | Spread |");
            sb.AppendLine(value: "|---|---|---:|---|---:|---:|");
            foreach (ScenarioSummary s in report.ExtremeScenarios())
                sb.AppendLine(
                    value: $"| {s.Group} | {s.Name} | {F(v: s.MeanBase)} | {VerdictText(c: s.Classification)} | " +
                           $"{s.Repetitions} | {F(v: s.Spread)} |");
        }

        private static string DimShort(BenchmarkDimension d)
        {
            return d switch
            {
                BenchmarkDimension.ToolCorrectness => "Tools",
                BenchmarkDimension.IntentSequence => "Intent",
                BenchmarkDimension.TaskCompletion => "Task",
                BenchmarkDimension.Determinism => "Determ",
                BenchmarkDimension.Reasoning => "Reason",
                BenchmarkDimension.InstructionAdherence => "Instr",
                _ => d.ToString()
            };
        }

        /// <summary>A Mermaid bar chart of the dimension scores (renders on GitHub and many MD viewers).</summary>
        private static string DimensionMermaid(IReadOnlyList<DimensionScore> dims)
        {
            StringBuilder x = new();
            StringBuilder y = new();
            for (int i = 0; i < dims.Count; i++)
            {
                if (i > 0)
                {
                    x.Append(value: ", ");
                    y.Append(value: ", ");
                }

                x.Append(value: $"\"{DimShort(d: dims[index: i].Dimension)}\"");
                y.Append(value: F(v: dims[index: i].Score));
            }

            StringBuilder sb = new();
            sb.AppendLine(value: "```mermaid");
            sb.AppendLine(value: "xychart-beta");
            sb.AppendLine(value: "    title \"Scores by dimension\"");
            sb.AppendLine(value: $"    x-axis [{x}]");
            sb.AppendLine(value: "    y-axis \"Score\" 0 --> 100");
            sb.AppendLine(value: $"    bar [{y}]");
            sb.AppendLine(value: "```");
            return sb.ToString();
        }

        private static string F(double v)
        {
            if (!double.IsFinite(d: v)) v = 0;

            return v.ToString(format: "0.#", provider: CultureInfo.InvariantCulture);
        }

        private static string Str(string key, string value)
        {
            return $"\"{key}\":\"{Escape(value: value ?? string.Empty)}\"";
        }

        private static string Num(string key, double value)
        {
            // WHY: JSON has no NaN/Infinity literal — emit 0 so the document stays parseable.
            if (double.IsNaN(d: value) || double.IsInfinity(d: value)) value = 0;

            return $"\"{key}\":{value.ToString(format: "0.######", provider: CultureInfo.InvariantCulture)}";
        }

        private static string Bool(string key, bool value)
        {
            return $"\"{key}\":{(value ? "true" : "false")}";
        }

        private static string Escape(string value)
        {
            StringBuilder sb = new(capacity: value.Length);
            foreach (char c in value)
                switch (c)
                {
                    case '"':
                        sb.Append(value: "\\\"");
                        break;
                    case '\\':
                        sb.Append(value: "\\\\");
                        break;
                    case '\n':
                        sb.Append(value: "\\n");
                        break;
                    case '\r':
                        sb.Append(value: "\\r");
                        break;
                    case '\t':
                        sb.Append(value: "\\t");
                        break;
                    default:
                        if (c < 0x20)
                            sb.Append(value: "\\u")
                                .Append(value: ((int)c).ToString(format: "x4", provider: CultureInfo.InvariantCulture));
                        else
                            sb.Append(value: c);

                        break;
                }

            return sb.ToString();
        }
    }
}
