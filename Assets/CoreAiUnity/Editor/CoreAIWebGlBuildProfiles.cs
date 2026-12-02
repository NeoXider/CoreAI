using System;
using System.Collections.Generic;
using System.IO;
using CoreAI.Look;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// Two batch-mode WebGL build profiles. <b>Fast</b> is for trying a change in a browser within minutes: one or a few
    /// scenes, no cache clean, gzip instead of Brotli, no JavaScript decompression fallback and IL2CPP tuned for build
    /// time. <b>Final</b> is the strict all-demo G11 gate (<see cref="CoreAIG11WebGlBuild"/>): clean cache, StrictMode,
    /// the frozen scene set and the project's own compression. The fast profile restores its player setting
    /// overrides after the build.
    /// </summary>
    public static class CoreAIWebGlBuildProfiles
    {
        /// <summary>Output folder of the fast profile, under the git-ignored <c>artifacts</c> folder.</summary>
        internal const string FastRelativeOutputPath = "artifacts/WebGL-fast";

        /// <summary>
        /// Optional environment variable with the scenes of a fast build (file name without extension or asset path,
        /// separated by <c>;</c> or <c>,</c>). Unset builds only the Block World scene.
        /// </summary>
        internal const string FastScenesVariable = "COREAI_WEBGL_FAST_SCENES";

        internal const string DefaultFastScene = "Assets/CoreAI.Demos/BlockWorld/BlockWorld.unity";

        /// <summary>
        /// Optional environment variable with the output folder of a fast build (project-relative or absolute, outside
        /// <c>Assets</c>). Unset builds into <see cref="FastRelativeOutputPath"/>.
        /// </summary>
        internal const string FastOutputVariable = "COREAI_WEBGL_FAST_OUTPUT";

        /// <summary>
        /// Fast WebGL build into <c>artifacts/WebGL-fast</c> (or <see cref="FastOutputVariable"/>). Launch Unity with
        /// <c>-buildTarget WebGL</c>:
        /// <c>-executeMethod CoreAI.Editor.CoreAIWebGlBuildProfiles.BuildFast</c>.
        /// </summary>
        public static void BuildFast()
        {
            RequireWebGlTarget(profile: "Fast");
            string projectRoot = Path.GetFullPath(path: Path.Combine(path1: Application.dataPath, path2: ".."));
            string outputPath = ResolveFastOutputPath(projectRoot: projectRoot,
                spec: Environment.GetEnvironmentVariable(variable: FastOutputVariable));
            string[] scenes = ResolveFastScenes(spec: Environment.GetEnvironmentVariable(variable: FastScenesVariable));
            foreach (string scene in scenes)
                if (!File.Exists(path: Path.Combine(path1: projectRoot, path2: scene)))
                    throw new BuildFailedException(message: "Fast WebGL build: scene not found: " + scene);

            Directory.CreateDirectory(path: outputPath);
            NamedBuildTarget target = NamedBuildTarget.WebGL;
            WebGLCompressionFormat compression = PlayerSettings.WebGL.compressionFormat;
            bool fallback = PlayerSettings.WebGL.decompressionFallback;
            Il2CppCodeGeneration codeGeneration = PlayerSettings.GetIl2CppCodeGeneration(buildTarget: target);
            bool blockWorldOnly = scenes.Length == 1 && scenes[0] == DefaultFastScene;
            try
            {
                PlayerSettings.WebGL.compressionFormat = WebGLCompressionFormat.Gzip;
                PlayerSettings.WebGL.decompressionFallback = false;
                PlayerSettings.SetIl2CppCodeGeneration(buildTarget: target, value: Il2CppCodeGeneration.OptimizeSize);
                scenes = WithStartupShaderWarmup(scenes: scenes);
                CoreAIEditorLog.Log(message: $"Fast WebGL build started: {scenes.Length} scene(s) -> {outputPath}");
                BuildPlayerOptions options = new()
                {
                    scenes = scenes,
                    locationPathName = outputPath,
                    target = BuildTarget.WebGL,
                    targetGroup = BuildTargetGroup.WebGL,
                    extraScriptingDefines = blockWorldOnly
                        ? new[] { "COREAI_MCP_ALLOW_RELEASE_DEBUG" }
                        : Array.Empty<string>(),
                    options = BuildOptions.None
                };
                BuildReport report = BuildPipeline.BuildPlayer(buildPlayerOptions: options);
                if (report.summary.result != BuildResult.Succeeded)
                    throw new BuildFailedException(
                        message:
                        $"Fast WebGL build failed with result '{report.summary.result}' and {report.summary.totalErrors} error(s).");

                CoreAIPlayerBuildFolderExclusionGuard.ThrowIfExcludedAssetsShipped(report: report);
                CoreAIEditorLog.Log(message: "Fast WebGL build succeeded: " +
                                             DescribeOutputSize(outputPath: outputPath, report: report) +
                                             $" in {report.summary.totalTime}.");
            }
            finally
            {
                PlayerSettings.WebGL.compressionFormat = compression;
                PlayerSettings.WebGL.decompressionFallback = fallback;
                PlayerSettings.SetIl2CppCodeGeneration(buildTarget: target, value: codeGeneration);
                // WHY: a batch run quits right after this method, before the guard's delayed restore would run.
                CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders();
            }
        }

        /// <summary>
        /// Final WebGL build: the strict G11 gate (<see cref="CoreAIG11WebGlBuild.Build"/>), named here so both profiles
        /// are found in one place. <c>-executeMethod CoreAI.Editor.CoreAIWebGlBuildProfiles.BuildFinal</c>.
        /// </summary>
        public static void BuildFinal()
        {
            CoreAIG11WebGlBuild.Build();
        }

        internal static string[] WithStartupShaderWarmup(string[] scenes)
        {
            if (scenes.Length == 0) return scenes;

            string bootstrap = CoreAiShaderWarmupLoader.BootstrapScenePath(gameScenePath: scenes[0]);
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(assetPath: bootstrap) == null) return scenes;

            string[] withBootstrap = new string[scenes.Length + 1];
            withBootstrap[0] = bootstrap;
            Array.Copy(sourceArray: scenes, sourceIndex: 0, destinationArray: withBootstrap,
                destinationIndex: 1, length: scenes.Length);
            return withBootstrap;
        }

        /// <summary>
        /// The output folder of a fast build: <paramref name="spec"/> (project-relative or absolute) or
        /// <see cref="FastRelativeOutputPath"/>. Refuses a folder inside <c>Assets</c>.
        /// </summary>
        internal static string ResolveFastOutputPath(string projectRoot, string spec)
        {
            string requested = string.IsNullOrWhiteSpace(value: spec) ? FastRelativeOutputPath : spec.Trim();
            string outputPath = Path.GetFullPath(path: Path.Combine(path1: projectRoot, path2: requested));
            string assets = Path.GetFullPath(path: Path.Combine(path1: projectRoot, path2: "Assets"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(a: outputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    b: assets, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                outputPath.StartsWith(value: assets + Path.DirectorySeparatorChar,
                    comparisonType: StringComparison.OrdinalIgnoreCase))
                throw new BuildFailedException(
                    message: $"{FastOutputVariable} points into Assets ({outputPath}); pick a folder outside it.");

            return outputPath;
        }

        /// <summary>
        /// The size line of a finished build, measured on disk after the postprocessors cleaned the output (the
        /// local-model folders removed), with the build report's own total, which still counts them.
        /// </summary>
        internal static string DescribeOutputSize(string outputPath, BuildReport report)
        {
            long onDisk = MeasureFolderBytes(folder: outputPath);
            return $"{onDisk} bytes ({onDisk / 1048576.0:0.0} MB) in {outputPath}; the build report counted " +
                   $"{report.summary.totalSize} bytes before the output was cleaned";
        }

        /// <summary>The total size of the files under <paramref name="folder"/>; 0 when it does not exist.</summary>
        internal static long MeasureFolderBytes(string folder)
        {
            if (string.IsNullOrEmpty(value: folder) || !Directory.Exists(path: folder)) return 0;

            long total = 0;
            foreach (string file in Directory.GetFiles(path: folder, searchPattern: "*",
                         searchOption: SearchOption.AllDirectories))
                total += new FileInfo(fileName: file).Length;

            return total;
        }

        /// <summary>The scenes of a fast build: the named ones, or only Block World when nothing is named.</summary>
        internal static string[] ResolveFastScenes(string spec)
        {
            if (string.IsNullOrWhiteSpace(value: spec)) return new[] { DefaultFastScene };

            List<string> scenes = new();
            string[] frozen = CoreAIG11WebGlBuild.GetFrozenScenePaths();
            foreach (string rawName in spec.Split(separator: new[] { ';', ',' },
                         options: StringSplitOptions.RemoveEmptyEntries))
            {
                string name = rawName.Trim();
                if (name.Length == 0) continue;

                string match = Array.Find(array: frozen, scene =>
                    string.Equals(a: scene, b: name, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a: Path.GetFileNameWithoutExtension(path: scene), b: name,
                        comparisonType: StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    throw new BuildFailedException(
                        message: $"{FastScenesVariable} names '{name}', which is not a known demo scene.");

                if (!scenes.Contains(item: match)) scenes.Add(item: match);
            }

            return scenes.Count > 0 ? scenes.ToArray() : new[] { DefaultFastScene };
        }

        private static void RequireWebGlTarget(string profile)
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.WebGL)
                throw new BuildFailedException(
                    message: profile +
                             " WebGL build requires an active WebGL target. Relaunch Unity with '-buildTarget WebGL'.");
        }
    }
}
