using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CoreAI.Benchmarking
{
    /// <summary>Shares hero selection between report writing and legacy artifact recovery.</summary>
    public static class BenchmarkArtifactRecovery
    {
        public static ScenarioResult FindFreeBuildHeroResult(IReadOnlyList<ScenarioResult> results,
            Func<ScenarioResult, bool> screenshotAvailable = null)
        {
            ScenarioResult plain = null;
            foreach (ScenarioResult result in results)
            {
                bool image = screenshotAvailable?.Invoke(arg: result) ?? result.SceneScreenshotPng?.Length > 0;
                if (!image || !string.Equals(a: result.Group, b: "G6",
                        comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(value: result.Failure) ||
                    result.Attribution == FailureAttribution.Environment ||
                    result.Attribution == FailureAttribution.Framework) continue;
                if (string.Equals(a: result.ScenarioId, b: "g6_free_build_vision",
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                    return result;
                if (plain == null &&
                    string.Equals(a: result.ScenarioId, b: "g6_free_build",
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                    plain = result;
            }

            return plain;
        }

        public static ScenarioResult RestoreVisualArtifacts(BenchmarkTargetState state, string directory, string stem)
        {
            string heroPath = Path.Combine(path1: directory, path2: stem + "_g6_free_build_hero.png");
            string replayPath = Path.Combine(path1: directory, path2: stem + "_g6_replay.lua");

            bool HasHeroEvidence(ScenarioResult result)
            {
                return result.ImportedSceneMarkdown.Length == 0 ||
                       !result.ImportedSceneMarkdown.Contains(value: stem + "_" + result.ScenarioId + ".png");
            }

            List<ScenarioResult> candidates = state.Results.Where(result =>
                    FindFreeBuildHeroResult(results: new[] { result }, screenshotAvailable: HasHeroEvidence) != null)
                .ToList();
            if (File.Exists(path: heroPath) && candidates.Count > 1)
                throw new InvalidDataException(
                    message:
                    "Cannot restore the G6 hero: legacy artifacts do not identify which successful repetition owns the hero image. Restore the original scene sections or provide an unambiguous checkpoint.");
            ScenarioResult hero = File.Exists(path: heroPath)
                ? FindFreeBuildHeroResult(results: candidates, screenshotAvailable: HasHeroEvidence)
                : null;
            foreach (ScenarioResult result in state.Results)
            {
                if (ReferenceEquals(objA: result, objB: hero)) continue;
                string screenshot = Path.Combine(path1: directory, path2: stem + "_" + result.ScenarioId + ".png");
                if (File.Exists(path: screenshot)) result.SceneScreenshotPng = File.ReadAllBytes(path: screenshot);
            }

            if (hero != null)
            {
                hero.SceneScreenshotPng = File.ReadAllBytes(path: heroPath);
                if (File.Exists(path: replayPath)) hero.LuaReplayScript = File.ReadAllText(path: replayPath);
            }

            return hero;
        }
    }
}
