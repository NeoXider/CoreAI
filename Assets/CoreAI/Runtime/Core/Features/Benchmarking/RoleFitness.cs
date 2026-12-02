using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreAI.Benchmarking
{
    /// <summary>
    /// Translates the benchmark's per-dimension scores (+ speed) into a plain-language verdict: how well
    /// the model fits each game-dev ROLE, rated 0..10 with a one-line reason. This is the benchmark's
    /// headline answer — "is this model usable for my game, and for which role" — and it is what makes a
    /// tiny 2B/0.8B model read clearly as "Not suitable for agentic roles" instead of a misleading mid score.
    /// </summary>
    public static class RoleFitness
    {
        private const string Tool = "Tool";
        private const string Intent = "Intent";
        private const string Task = "Task";
        private const string Determ = "Determ";
        private const string Reason = "Reason";
        private const string Instr = "Instr";
        private const string Speed = "Speed";

        /// <summary>tok/s that maps to a 100 speed score (local small models commonly land 10–50).</summary>
        public const double SpeedTargetTokensPerSecond = 25.0;

        public sealed class RoleScore
        {
            public string Role { get; set; } = "";
            public double Rating { get; set; } // 0..10
            public string Verdict { get; set; } = ""; // Strong fit / Usable / Limited / Not suitable / Not assessed
            public string Reason { get; set; } = "";
            public bool Agentic { get; set; }

            /// <summary>False when this run did not measure all the dimensions the role depends on (partial run).</summary>
            public bool Assessed { get; set; } = true;
        }

        public sealed class Result
        {
            public List<RoleScore> Roles { get; } = new();
            public double Overall { get; set; }
            public string BestRole { get; set; } = "";
            public bool TinyModelWarning { get; set; }
        }

        private sealed class Profile
        {
            public string Name;
            public bool Agentic;
            public Dictionary<string, double> Weights;
            public (string Key, double Min)[] Gates;
            public string Note;
        }

        private static readonly Profile[] Profiles =
        {
            new()
            {
                Name = "NPC / Dialogue", Agentic = false,
                Weights = new Dictionary<string, double>
                    { [key: Tool] = .35, [key: Task] = .30, [key: Speed] = .25, [key: Instr] = .10 },
                Gates = new[] { (Tool, 40.0), (Task, 40.0) },
                Note = "simple in-character turns with occasional tool use"
            },
            new()
            {
                Name = "Mechanic / GameMaster", Agentic = true,
                Weights = new Dictionary<string, double>
                {
                    [key: Instr] = .25, [key: Tool] = .25, [key: Task] = .20, [key: Speed] = .20, [key: Intent] = .10
                },
                Gates = new[] { (Tool, 65.0), (Instr, 60.0) },
                Note = "drives runtime gameplay — needs strict instructions, valid tools, and speed"
            },
            new()
            {
                Name = "Scene / Tool Operator", Agentic = true,
                Weights = new Dictionary<string, double>
                {
                    [key: Tool] = .35, [key: Intent] = .20, [key: Instr] = .20, [key: Task] = .15, [key: Determ] = .10
                },
                Gates = new[] { (Tool, 75.0), (Instr, 65.0), (Intent, 55.0) },
                Note = "builds/edits scenes — fails fast when tool calls or ordering are unreliable"
            },
            new()
            {
                Name = "Programmer / Logic Author", Agentic = true,
                Weights = new Dictionary<string, double>
                {
                    [key: Reason] = .35, [key: Tool] = .25, [key: Task] = .20, [key: Instr] = .10, [key: Determ] = .10
                },
                Gates = new[] { (Reason, 70.0), (Tool, 65.0), (Task, 60.0) },
                Note = "authors game logic — needs reasoning plus reliable tool use, not speed"
            },
            new()
            {
                Name = "Orchestrator / Director", Agentic = true,
                Weights = new Dictionary<string, double>
                {
                    [key: Reason] = .30, [key: Intent] = .25, [key: Instr] = .20, [key: Task] = .15, [key: Determ] = .10
                },
                Gates = new[] { (Reason, 80.0), (Intent, 75.0), (Instr, 75.0) },
                Note =
                    "multi-step control — current suite mostly measures task-level sequencing, not sustained multi-turn orchestration; needs high reasoning, sequencing, and instruction-following"
            },
            new()
            {
                Name = "QA / Regression Judge", Agentic = true,
                Weights = new Dictionary<string, double>
                {
                    [key: Determ] = .30, [key: Instr] = .25, [key: Reason] = .20, [key: Task] = .15, [key: Tool] = .10
                },
                Gates = new[] { (Determ, 70.0), (Instr, 65.0), (Reason, 55.0) },
                Note = "validation — needs stable, rule-following judgments"
            }
        };

        private static readonly Dictionary<string, double> AgenticBlend = new()
        {
            [key: "Mechanic / GameMaster"] = .30,
            [key: "Scene / Tool Operator"] = .20,
            [key: "Programmer / Logic Author"] = .20,
            [key: "Orchestrator / Director"] = .20,
            [key: "QA / Regression Judge"] = .10
        };

        public static Result Evaluate(BenchmarkReport report)
        {
            Dictionary<string, double> sig = new();
            foreach (DimensionScore d in report.DimensionBreakdown()) sig[key: Key(d: d.Dimension)] = d.Score;

            double tps = report.GradedClientTurnTokensPerSecond;
            if (tps > 0) sig[key: Speed] = Clamp(v: tps / SpeedTargetTokensPerSecond * 100.0, lo: 0, hi: 100);

            // WHY: A model that cannot reliably call tools cannot do agentic work at all (the tiny-model case).
            // Weak instruction-following alone is NOT this — it is handled by each role's own gate, so a
            // model that reasons well but ignores strict rules can still rate as a Programmer.
            bool tiny = sig.TryGetValue(key: Tool, value: out double tc) && tc < 40;

            Result result = new() { TinyModelWarning = tiny };

            foreach (Profile p in Profiles)
            {
                RoleScore rs = Score(p: p, sig: sig);
                if (tiny && p.Agentic && rs.Assessed)
                {
                    rs.Rating = Math.Min(val1: rs.Rating, val2: 2.9);
                    rs.Verdict = Verdict(rating: rs.Rating);
                    rs.Reason = "Not suitable — tool correctness below the minimum for agentic work.";
                }

                result.Roles.Add(item: rs);
            }

            // WHY: Headline reflects AGENTIC game work only: a chatty model that merely answers in-character
            // (high NPC) must not inflate the overall "can it build a game" number. Roles whose dimensions
            // this run did not measure are excluded so a partial (single-group) run cannot over-claim.
            List<RoleScore> agentic = result.Roles.Where(r => r.Agentic && r.Assessed).ToList();
            if (agentic.Count > 0)
            {
                double maxRole = agentic.Max(r => r.Rating);
                double blend = 0, bw = 0;
                foreach (RoleScore r in agentic)
                {
                    double w = AgenticBlend.TryGetValue(key: r.Role, value: out double ww) ? ww : 0.1;
                    blend += r.Rating * w;
                    bw += w;
                }

                double agenticAvg = bw > 0 ? blend / bw : 0;
                result.Overall = Math.Round(value: 0.65 * maxRole + 0.35 * agenticAvg, digits: 1);
            }
            else
            {
                result.Overall = 0; // no agentic role could be assessed from this run's groups
            }

            RoleScore best = result.Roles
                .Where(r => r.Assessed)
                .OrderByDescending(r => r.Rating)
                .FirstOrDefault();
            result.BestRole = best?.Role ?? "";
            return result;
        }

        private static RoleScore Score(Profile p, Dictionary<string, double> sig)
        {
            double sum = 0, wsum = 0;
            string weakest = null;
            double weakestVal = double.MaxValue;
            List<string> missing = new();
            foreach (KeyValuePair<string, double> kv in p.Weights)
                if (sig.TryGetValue(key: kv.Key, value: out double v))
                {
                    sum += v * kv.Value;
                    wsum += kv.Value;
                    if (v < weakestVal)
                    {
                        weakestVal = v;
                        weakest = kv.Key;
                    }
                }
                else if (kv.Key != Speed)
                {
                    missing.Add(item: Label(key: kv.Key));
                }

            // WHY: The role cannot be honestly rated unless every dimension it depends on was measured.
            if (missing.Count > 0)
                return new RoleScore
                {
                    Role = p.Name,
                    Rating = 0,
                    Verdict = "Not assessed",
                    Reason = $"partial run — {string.Join(separator: ", ", values: missing)} not measured. {p.Note}.",
                    Agentic = p.Agentic,
                    Assessed = false
                };

            double avg = wsum > 0 ? sum / wsum : 0;
            double rating = avg / 10.0;

            // WHY: Gate: any present gating signal below its minimum caps the role at "Not suitable".
            string failGate = null;
            double failVal = 0;
            foreach ((string key, double min) in p.Gates)
                if (sig.TryGetValue(key: key, value: out double v) && v < min)
                {
                    failGate = key;
                    failVal = v;
                    break;
                }

            if (failGate != null) rating = Math.Min(val1: rating, val2: 3.9);

            string verdict = Verdict(rating: rating);
            string reason = failGate != null
                ? $"{Label(key: failGate)} too low ({failVal:0}) — {p.Note}."
                : $"{p.Note}. Weakest: {Label(key: weakest)} {weakestVal:0}.";

            return new RoleScore
            {
                Role = p.Name,
                Rating = Math.Round(value: rating, digits: 1),
                Verdict = verdict,
                Reason = reason,
                Agentic = p.Agentic
            };
        }

        /// <summary>Compact role label for charts and cards ("Scene / Tool Operator" becomes "Tool operator").</summary>
        public static string ShortName(string role)
        {
            if (string.IsNullOrEmpty(value: role)) return string.Empty;

            if (role.StartsWith(value: "NPC", comparisonType: StringComparison.Ordinal)) return "NPC / dialogue";

            if (role.StartsWith(value: "Mechanic", comparisonType: StringComparison.Ordinal)) return "Game master";

            if (role.StartsWith(value: "Scene", comparisonType: StringComparison.Ordinal)) return "Tool operator";

            if (role.StartsWith(value: "Programmer", comparisonType: StringComparison.Ordinal)) return "Programmer";

            if (role.StartsWith(value: "Orchestrator", comparisonType: StringComparison.Ordinal)) return "Director";

            return role.StartsWith(value: "QA", comparisonType: StringComparison.Ordinal) ? "QA judge" : role;
        }

        private static string Verdict(double rating)
        {
            if (rating >= 8.0) return "Strong fit";

            if (rating >= 6.5) return "Usable";

            return rating >= 4.0 ? "Limited" : "Not suitable";
        }

        private static string Key(BenchmarkDimension d)
        {
            return d switch
            {
                BenchmarkDimension.ToolCorrectness => Tool,
                BenchmarkDimension.IntentSequence => Intent,
                BenchmarkDimension.TaskCompletion => Task,
                BenchmarkDimension.Determinism => Determ,
                BenchmarkDimension.Reasoning => Reason,
                BenchmarkDimension.InstructionAdherence => Instr,
                _ => d.ToString()
            };
        }

        private static string Label(string key)
        {
            return key switch
            {
                Tool => "tool correctness",
                Intent => "intent/sequence",
                Task => "task completion",
                Determ => "determinism",
                Reason => "reasoning",
                Instr => "instruction adherence",
                Speed => "speed",
                _ => key ?? "n/a"
            };
        }

        private static double Clamp(double v, double lo, double hi)
        {
            return v < lo ? lo : v > hi ? hi : v;
        }
    }
}
