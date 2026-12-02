using System;
using System.Collections.Generic;

namespace CoreAI.Benchmarking
{
    /// <summary>
    /// Per-scenario verdict bucket. <see cref="Pass"/> requires a near-perfect score and all
    /// mandatory gates; <see cref="Partial"/> means useful progress; <see cref="Fail"/> means the
    /// goal was not achieved (or the run never produced a valid final state).
    /// </summary>
    public enum BenchmarkClassification
    {
        Fail = 0,
        Partial = 1,
        Pass = 2
    }

    /// <summary>
    /// Separates "the model did poorly" from "our harness/framework broke". Without this a framework
    /// bug reads as a weak model. Populated by the runner, never by the grader.
    /// </summary>
    public enum FailureAttribution
    {
        /// <summary>Goal reached or only normal model shortfall — nothing to attribute.</summary>
        None = 0,

        /// <summary>Parser / tool execution / memory / sink / assertion infrastructure broke.</summary>
        Framework = 1,

        /// <summary>Framework worked; the model skipped a tool, used wrong args, or answered badly.</summary>
        Model = 2,

        /// <summary>Backend unavailable, provider HTTP errors, connection or transport failures.</summary>
        Environment = 3,

        /// <summary>
        /// Ran fine, but deliberately excluded from the model's score — e.g. a scenario whose prompt was
        /// fully overridden by an operator env var, so the built-in checkpoints (tuned for the default
        /// prompt) no longer describe the task that was actually asked. Still shown in screenshots/tool
        /// stats/session transcript, just excluded from <see cref="BenchmarkReport"/>'s graded aggregates.
        /// </summary>
        NotGraded = 4
    }

    /// <summary>Distinguishes scenario deadlines during a provider response from transport failures.</summary>
    public static class BenchmarkProviderFailurePolicy
    {
        /// <summary>Normalizes the persisted inactivity ceiling: default 120, disabled at zero, capped at 3600.</summary>
        public static double NormalizeStallSeconds(string value)
        {
            if (!double.TryParse(s: value, style: System.Globalization.NumberStyles.Float,
                    provider: System.Globalization.CultureInfo.InvariantCulture, result: out double seconds) ||
                double.IsNaN(d: seconds) || double.IsInfinity(d: seconds)) return 120.0;
            return Math.Max(val1: 0, val2: Math.Min(val1: seconds, val2: 3600));
        }

        /// <summary>A healthy open response consumes the model's scenario budget, even before its first token.</summary>
        public static FailureAttribution ClassifyDeadline(bool scenarioDeadline, bool providerResponseObserved,
            bool transportFailed)
        {
            return scenarioDeadline && providerResponseObserved && !transportFailed
                ? FailureAttribution.Model
                : FailureAttribution.Environment;
        }

        /// <summary>Only total or scenario deadlines on a live provider response measure model work.</summary>
        public static FailureAttribution ClassifyDeadline(bool scenarioDeadline, bool totalRequestDeadline,
            bool responseWaitExpired, bool providerResponseObserved, bool transportFailed)
        {
            if (responseWaitExpired) return FailureAttribution.Environment;
            return ClassifyDeadline(scenarioDeadline: scenarioDeadline || totalRequestDeadline,
                providerResponseObserved: providerResponseObserved,
                transportFailed: transportFailed);
        }

        /// <summary>Classifies a deadline while preserving evidence that the provider stopped producing activity.</summary>
        public static FailureAttribution ClassifyDeadline(bool scenarioDeadline, bool totalRequestDeadline,
            bool responseWaitExpired, bool providerResponseObserved, bool transportFailed,
            double providerStallSeconds, double providerStallThresholdSeconds)
        {
            if (IsProviderStall(providerStallSeconds: providerStallSeconds,
                    providerStallThresholdSeconds: providerStallThresholdSeconds))
                return FailureAttribution.Environment;
            return ClassifyDeadline(scenarioDeadline: scenarioDeadline, totalRequestDeadline: totalRequestDeadline,
                responseWaitExpired: responseWaitExpired,
                providerResponseObserved: providerResponseObserved, transportFailed: transportFailed);
        }

        /// <summary>A live provider stream that stopped producing observable activity is an infrastructure stall.</summary>
        public static bool IsProviderStall(double providerStallSeconds, double providerStallThresholdSeconds)
        {
            return providerStallThresholdSeconds > 0 && providerStallSeconds >= providerStallThresholdSeconds;
        }

        /// <summary>Retries infrastructure failures without replaying a measured model deadline.</summary>
        public static bool ShouldRetry(FailureAttribution attribution, string failure)
        {
            return attribution == FailureAttribution.Environment && !string.IsNullOrEmpty(value: failure);
        }

        /// <summary>A model deadline with no executed work receives no hygiene or default-world credit.</summary>
        public static bool ZeroUnperformedWork(FailureAttribution attribution, bool producedWork)
        {
            return attribution == FailureAttribution.Model && !producedWork;
        }
    }

    /// <summary>
    /// Scoring dimension a checkpoint contributes to. Lets the report break one suite score into a few
    /// comparable axes. Adding a new dimension (for future groups like G3) only needs a new enum value
    /// plus checkpoints tagged with it — the aggregation and report adapt automatically.
    /// </summary>
    public enum BenchmarkDimension
    {
        /// <summary>Correct tool selection, valid arguments, no failed/invalid calls.</summary>
        ToolCorrectness = 0,

        /// <summary>Right intent and ordering (discovery step before action, correct sequence).</summary>
        IntentSequence = 1,

        /// <summary>Whether the goal was actually achieved (final state / slot behavior).</summary>
        TaskCompletion = 2,

        /// <summary>Same inputs produce the same outputs (stable, repeatable logic).</summary>
        Determinism = 3,

        /// <summary>
        /// Genuine reasoning: correctness on derived / non-obvious inputs the model had to work out
        /// itself (no spoon-fed code) — piecewise logic, recursion, multi-condition math, constraint
        /// satisfaction. This is the axis that separates "follows instructions" from "is smart".
        /// </summary>
        Reasoning = 4,

        /// <summary>
        /// Strict instruction-following: obeying explicit constraints under a subtractive score (cadence
        /// rules, prohibitions, exact counts, ordering, forbidden tools). Each violation costs points.
        /// </summary>
        InstructionAdherence = 5
    }

    /// <summary>
    /// One weighted, deterministically (or judge-) checkable sub-goal of a scenario, tagged with the
    /// <see cref="BenchmarkDimension"/> it measures. Weights across a scenario's checkpoints are
    /// normalized to 100 by <see cref="GoalScore.Compute"/>, so authors can use any convenient scale.
    /// </summary>
    public sealed class BenchmarkCheckpoint
    {
        public BenchmarkCheckpoint(string id, string description, double weight, bool passed,
            bool mandatory = false, string detail = null,
            BenchmarkDimension dimension = BenchmarkDimension.TaskCompletion)
        {
            Id = id ?? throw new ArgumentNullException(paramName: nameof(id));
            Description = description ?? string.Empty;
            Weight = weight < 0 ? 0 : weight;
            Passed = passed;
            Mandatory = mandatory;
            Detail = detail ?? string.Empty;
            Dimension = dimension;
        }

        public string Id { get; }
        public string Description { get; }
        public double Weight { get; }
        public bool Passed { get; }

        /// <summary>A failed mandatory checkpoint caps the verdict at <see cref="BenchmarkClassification.Partial"/>.</summary>
        public bool Mandatory { get; }

        public string Detail { get; }

        /// <summary>Which summary axis this checkpoint scores.</summary>
        public BenchmarkDimension Dimension { get; }
    }

    /// <summary>A points deduction earned at runtime (extra tool calls, hallucinated tools, wasted turns).</summary>
    public sealed class BenchmarkPenalty
    {
        public BenchmarkPenalty(string reason, double points)
        {
            Reason = reason ?? string.Empty;
            Points = points < 0 ? 0 : points;
        }

        public string Reason { get; }

        /// <summary>Positive magnitude of the deduction (subtracted from the earned score).</summary>
        public double Points { get; }
    }

    /// <summary>
    /// Immutable result of grading one scenario: a normalized 0..100 <see cref="Base"/> score plus a
    /// bounded <see cref="Bonus"/> (only granted when the base is already near-perfect, so a bonus can
    /// never rescue a failed task). <see cref="Total"/> is reported separately and never used to
    /// compare suites — comparisons use <see cref="Base"/>.
    /// </summary>
    public readonly struct GoalScore
    {
        /// <summary>Restores a persisted measurement without regrading it under newer scoring rules.</summary>
        [Newtonsoft.Json.JsonConstructor]
        public GoalScore(double checkpointScore, double penalties, int? hardCap, double judgeScore,
            double judgeWeight, double mergedBase, double correctnessBonus, double tokenBonus,
            double timeBonus, double efficiencyBonus, double bonus, double @base, double total,
            BenchmarkClassification classification)
        {
            CheckpointScore = checkpointScore;
            Penalties = penalties;
            HardCap = hardCap;
            JudgeScore = judgeScore;
            JudgeWeight = judgeWeight;
            MergedBase = mergedBase;
            CorrectnessBonus = correctnessBonus;
            TokenBonus = tokenBonus;
            TimeBonus = timeBonus;
            EfficiencyBonus = efficiencyBonus;
            Bonus = bonus;
            Base = @base;
            Total = total;
            Classification = classification;
        }

        /// <summary>Weighted, normalized 0..100 deterministic score before penalties/caps.</summary>
        public double CheckpointScore { get; }

        /// <summary>Total penalty points subtracted.</summary>
        public double Penalties { get; }

        /// <summary>Hard cap applied (e.g. 60 when the final assertion failed), if any.</summary>
        public int? HardCap { get; }

        /// <summary>Optional LLM-judge score 0..100 for fuzzy goals (NaN when no judge ran).</summary>
        public double JudgeScore { get; }

        /// <summary>Weight given to the judge when merging (0 for purely deterministic scenarios).</summary>
        public double JudgeWeight { get; }

        /// <summary>Deterministic + judge blended score before penalties/caps.</summary>
        public double MergedBase { get; }

        /// <summary>Correctness/robustness/stretch portion of the bonus (the scenario's requested bonus).</summary>
        public double CorrectnessBonus { get; }

        /// <summary>Bonus points earned for finishing under the token budget (0..<see cref="MaxTokenBonus"/>).</summary>
        public double TokenBonus { get; }

        /// <summary>Bonus points earned for finishing under the time budget (0..<see cref="MaxTimeBonus"/>).</summary>
        public double TimeBonus { get; }

        /// <summary>Efficiency portion of the bonus earned for using fewer tokens and less time than budget.</summary>
        public double EfficiencyBonus { get; }

        /// <summary>Bonus 0..<see cref="MaxBonus"/> (correctness + efficiency), granted only when <see cref="Base"/> &gt;= <see cref="BonusEligibilityBase"/>.</summary>
        public double Bonus { get; }

        /// <summary>Primary comparable score, 0..100.</summary>
        public double Base { get; }

        /// <summary>Base + Bonus, for display only (can exceed 100).</summary>
        public double Total { get; }

        public BenchmarkClassification Classification { get; }

        /// <summary>Restores the flattened score fields in a public benchmark report.</summary>
        internal static GoalScore Restore(double checkpointScore, double penalties, int? hardCap, double judgeScore,
            double judgeWeight, double mergedBase, double correctnessBonus, double tokenBonus,
            double timeBonus, double efficiencyBonus, double bonus, double @base, double total,
            BenchmarkClassification classification)
        {
            return new GoalScore(checkpointScore: checkpointScore, penalties: penalties, hardCap: hardCap,
                judgeScore: judgeScore, judgeWeight: judgeWeight, mergedBase: mergedBase,
                correctnessBonus: correctnessBonus, tokenBonus: tokenBonus, timeBonus: timeBonus,
                efficiencyBonus: efficiencyBonus, bonus: bonus, @base: @base, total: total,
                classification: classification);
        }

        /// <summary>Maximum total bonus (correctness + efficiency) a scenario may award.</summary>
        public const double MaxBonus = 20;

        /// <summary>Maximum bonus for finishing under the token budget.</summary>
        public const double MaxTokenBonus = 6;

        /// <summary>Maximum bonus for finishing under the time budget.</summary>
        public const double MaxTimeBonus = 6;

        /// <summary>A scenario must reach this base score before any bonus is counted.</summary>
        public const double BonusEligibilityBase = 90;

        /// <summary>Minimum base for a <see cref="BenchmarkClassification.Pass"/>.</summary>
        public const double PassBase = 90;

        /// <summary>Minimum base for a <see cref="BenchmarkClassification.Partial"/>.</summary>
        public const double PartialBase = 50;

        /// <summary>
        /// Computes a <see cref="GoalScore"/> from graded checkpoints, runtime penalties, an optional
        /// hard cap, an optional LLM-judge score, and a raw bonus.
        /// </summary>
        /// <param name="checkpoints">Graded sub-goals; weights are normalized to 100.</param>
        /// <param name="penalties">Runtime deductions (extra tools, hallucinations, wasted turns).</param>
        /// <param name="rawBonus">Requested bonus; clamped to 0..<see cref="MaxBonus"/> and gated on base.</param>
        /// <param name="hardCap">Optional ceiling (e.g. 60 if final state failed, 40 if prose-only).</param>
        /// <param name="judgeScore">Optional judge score 0..100; pass null for deterministic-only.</param>
        /// <param name="judgeWeight">Judge blend weight 0..0.5 (deterministic stays &gt;= 50%).</param>
        /// <param name="actualTokens">Tokens the run actually used (for the efficiency bonus). 0 disables.</param>
        /// <param name="tokenBudget">Token budget; finishing under it earns up to <see cref="MaxTokenBonus"/>. 0 disables.</param>
        /// <param name="actualMs">Wall-clock milliseconds the run took (for the efficiency bonus). 0 disables.</param>
        /// <param name="timeBudgetMs">Time budget; finishing under it earns up to <see cref="MaxTimeBonus"/>. 0 disables.</param>
        public static GoalScore Compute(
            IReadOnlyList<BenchmarkCheckpoint> checkpoints,
            IReadOnlyList<BenchmarkPenalty> penalties = null,
            double rawBonus = 0,
            int? hardCap = null,
            double? judgeScore = null,
            double judgeWeight = 0,
            double actualTokens = 0,
            double tokenBudget = 0,
            double actualMs = 0,
            double timeBudgetMs = 0)
        {
            // WHY: Sanitize so a single non-finite input can never poison a score.
            rawBonus = Finite(value: rawBonus);
            judgeWeight = Finite(value: judgeWeight);
            if (hardCap.HasValue)
            {
                int hc = hardCap.Value;
                hardCap = hc < 0 ? 0 : hc > 100 ? 100 : hc;
            }

            double totalWeight = 0;
            double earnedWeight = 0;
            if (checkpoints != null)
                foreach (BenchmarkCheckpoint cp in checkpoints)
                {
                    totalWeight += cp.Weight;
                    if (cp.Passed) earnedWeight += cp.Weight;
                }

            double checkpointScore = totalWeight > 0 ? earnedWeight / totalWeight * 100.0 : 0.0;

            // WHY: Blend judge in, keeping deterministic weight at >= 50%.
            double clampedJudgeWeight = Clamp(value: judgeWeight, min: 0, max: 0.5);
            double judge = judgeScore ?? double.NaN;
            double mergedBase = checkpointScore;
            // WHY: A NaN/Inf judge score means the judge did not run — ignore it rather than poisoning the base.
            bool judgeUsable = judgeScore.HasValue && !double.IsNaN(d: judgeScore.Value)
                                                   && !double.IsInfinity(d: judgeScore.Value);
            if (judgeUsable && clampedJudgeWeight > 0)
            {
                double j = Clamp(value: Finite(value: judgeScore.Value), min: 0, max: 100);
                mergedBase = (1.0 - clampedJudgeWeight) * checkpointScore + clampedJudgeWeight * j;
            }

            double penaltyPoints = 0;
            if (penalties != null)
                foreach (BenchmarkPenalty p in penalties)
                    penaltyPoints += Finite(value: p.Points);

            double baseScore = Clamp(value: mergedBase - penaltyPoints, min: 0, max: 100);
            if (hardCap.HasValue && baseScore > hardCap.Value) baseScore = hardCap.Value;

            // WHY: Bonus is gated: a task must already be near-perfect to earn it. It rewards being MORE CORRECT
            // than the pass bar — deliberately NOT being faster. Speed/efficiency is reported separately as a
            // tok/s metric; folding it into a score made a merely-faster model (e.g. a "spark" tier) look
            // "smarter" than an equally-correct but slower one. So the token/time efficiency components no
            // longer add to any score — only the correctness bonus does.
            double correctnessBonus = 0;
            double tokenBonus = 0;
            double timeBonus = 0;
            double efficiencyBonus = 0;
            double bonus = 0;
            if (baseScore >= BonusEligibilityBase)
            {
                correctnessBonus = Clamp(value: rawBonus, min: 0, max: MaxBonus);
                bonus = correctnessBonus;
            }

            bool allMandatoryPassed = true;
            if (checkpoints != null)
                foreach (BenchmarkCheckpoint cp in checkpoints)
                    if (cp.Mandatory && !cp.Passed)
                    {
                        allMandatoryPassed = false;
                        break;
                    }

            BenchmarkClassification classification;
            if (baseScore >= PassBase && allMandatoryPassed)
                classification = BenchmarkClassification.Pass;
            else if (baseScore >= PartialBase)
                classification = BenchmarkClassification.Partial;
            else
                classification = BenchmarkClassification.Fail;

            return Restore(checkpointScore: checkpointScore, penalties: penaltyPoints, hardCap: hardCap,
                judgeScore: judge, judgeWeight: clampedJudgeWeight,
                mergedBase: mergedBase, correctnessBonus: correctnessBonus, tokenBonus: tokenBonus,
                timeBonus: timeBonus, efficiencyBonus: efficiencyBonus, bonus: bonus, @base: baseScore,
                total: baseScore + bonus, classification: classification);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(d: value)) return min;

            if (value < min) return min;

            return value > max ? max : value;
        }

        private static double Finite(double value)
        {
            return double.IsNaN(d: value) || double.IsInfinity(d: value) ? 0 : value;
        }
    }
}
