using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// Leaves the folders of <see cref="CoreAIPlayerBuildExclusions"/> out of a player build: each one (with its
    /// <c>.meta</c>) is parked under <c>Library/CoreAI/PlayerBuildExcluded</c> before the build collects assets and put
    /// back once the build has ended, whatever the outcome.
    /// </summary>
    /// <remarks>
    /// WHY parking instead of a filter: a player build has no per-folder exclusion; everything under a
    /// <c>Resources</c> folder and everything a built asset references goes in.
    /// <para>
    /// WHY an owner in the manifest: the folders belong to the editor whose build parked them until that build ends.
    /// The manifest records that process (id and start time) and whether its build is running, and every restore
    /// asks <see cref="MayRestore"/> first. The owner restores when its build ends (postprocess, the end of both build
    /// profiles, or the first editor update after <c>BuildPlayer</c> returned from a failed or cancelled build), on its
    /// own domain load outside a build and when it quits. Another editor restores only once the owner is gone (a
    /// crash) or its build has ended. An asset import worker never restores: workers load this editor code too, and
    /// their domain load used to bring the folders back in the middle of the build (WebGL build 71 shipped the local
    /// 2K textures that way).
    /// </para>
    /// A manifest written before each move makes a crash in the middle of a move recoverable, and the folders keep
    /// their <c>.meta</c> files, so GUIDs and references survive the round trip.
    /// </remarks>
    internal sealed class CoreAIPlayerBuildFolderExclusionGuard : IPreprocessBuildWithReport,
        IPostprocessBuildWithReport
    {
        internal const string ManifestFileName = "manifest.json";

        /// <summary>Early, so later preprocessors (the Resources API-key scan among them) see the build's real set.</summary>
        private const int EarlyBuildCallbackOrder = -100_000;

        private const int ShippedPathsInMessage = 5;

        private static bool _restoreScheduled;

        /// <summary>True from this editor's preprocess until its build has ended.</summary>
        private static bool _buildActiveHere;

        public int callbackOrder => EarlyBuildCallbackOrder;

        /// <summary>What asks for the parked folders back.</summary>
        internal enum RestoreTrigger
        {
            /// <summary>The build that parked them has ended: postprocess, a profile's end, or the update after it.</summary>
            BuildEnded,

            /// <summary>A domain load: the editor started, scripts reloaded, or a worker process loaded the editor code.</summary>
            DomainLoad,

            /// <summary>The editor is quitting.</summary>
            EditorQuitting,

            /// <summary>A new build finds folders an earlier build left parked.</summary>
            NextBuild
        }

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            // WHY: an asset import worker builds nothing; neither its domain load nor its quit may restore.
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            EditorApplication.quitting -= RestoreOnEditorQuitting;
            EditorApplication.quitting += RestoreOnEditorQuitting;
            RestoreFor(trigger: RestoreTrigger.DomainLoad, refreshAssetDatabase: true);
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            BuildTarget target = report.summary.platform;
            if (!CoreAIPlayerBuildExclusions.AppliesTo(target: target)) return;

            string projectRoot = ProjectRoot();
            try
            {
                _buildActiveHere = true;
                ScheduleRestoreAfterBuild();
                int excluded = ExcludeFolders(projectRoot: projectRoot, folders: CoreAIPlayerBuildExclusions.Folders,
                    owner: ParkingProcess.Current());
                if (excluded == 0) return;

                AssetDatabase.Refresh();
                CoreAIEditorLog.Log(message: $"{target} build: left {excluded} folder(s) out of the player " +
                                             "(CoreAIPlayerBuildExclusions); they come back after the build.");
            }
            catch (Exception exception)
            {
                CoreAIEditorLog.LogWarning(
                    message: $"Player build exclusions failed ({exception.Message}); restoring what was moved.");
                EndBuild(refreshAssetDatabase: true);
                throw;
            }
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            EndBuild(refreshAssetDatabase: true);
            if (report == null || !CoreAIPlayerBuildExclusions.AppliesTo(target: report.summary.platform)) return;

            List<string> shipped = FindExcludedAssets(sourceAssetPaths: PackedSourcePaths(report: report),
                folders: CoreAIPlayerBuildExclusions.Folders);
            if (shipped.Count > 0)
                CoreAIEditorLog.LogError(message: DescribeShipped(shipped: shipped,
                    outputPath: report.summary.outputPath));
        }

        /// <summary>Ends this editor's build and puts every folder it parked back; safe at any time and more than once.</summary>
        public static void RestoreExcludedFolders()
        {
            EndBuild(refreshAssetDatabase: true);
        }

        /// <summary>
        /// Fails a build whose report packs an asset from an excluded folder: that player must not ship. Called by both
        /// WebGL build profiles after <c>BuildPlayer</c> returns.
        /// </summary>
        public static void ThrowIfExcludedAssetsShipped(BuildReport report)
        {
            if (report == null || !CoreAIPlayerBuildExclusions.AppliesTo(target: report.summary.platform)) return;

            List<string> packed = PackedSourcePaths(report: report);
            List<string> shipped = FindExcludedAssets(sourceAssetPaths: packed,
                folders: CoreAIPlayerBuildExclusions.Folders);
            if (shipped.Count > 0)
                throw new BuildFailedException(message: DescribeShipped(shipped: shipped,
                    outputPath: report.summary.outputPath));

            CoreAIEditorLog.Log(message: $"{report.summary.platform} build: none of the {packed.Count} packed assets " +
                                         "comes from an excluded folder.");
        }

        /// <summary>
        /// The paths of <paramref name="sourceAssetPaths"/> that lie in one of <paramref name="folders"/>, each once,
        /// compared as project paths with either slash and any case.
        /// </summary>
        internal static List<string> FindExcludedAssets(IEnumerable<string> sourceAssetPaths,
            IEnumerable<string> folders)
        {
            List<string> prefixes = new();
            if (folders != null)
                foreach (string folder in folders)
                {
                    string normalized = CoreAIPlayerBuildExclusions.NormalizeFolder(folder: folder);
                    if (normalized != null) prefixes.Add(item: normalized.TrimEnd('/') + "/");
                }

            List<string> found = new();
            if (sourceAssetPaths == null || prefixes.Count == 0) return found;

            HashSet<string> seen = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (string raw in sourceAssetPaths)
            {
                if (string.IsNullOrWhiteSpace(value: raw)) continue;

                string path = raw.Trim().Replace(oldChar: '\\', newChar: '/');
                foreach (string prefix in prefixes)
                    if (path.StartsWith(value: prefix, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a: path + "/", b: prefix, comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        if (seen.Add(item: path)) found.Add(item: path);
                        break;
                    }
            }

            return found;
        }

        /// <summary>The message of a build that packed assets from an excluded folder.</summary>
        internal static string DescribeShipped(IReadOnlyList<string> shipped, string outputPath)
        {
            List<string> named = new();
            for (int i = 0; i < shipped.Count && i < ShippedPathsInMessage; i++) named.Add(item: shipped[index: i]);
            string more = shipped.Count > named.Count ? $" and {shipped.Count - named.Count} more" : "";
            return $"Player build exclusions: {shipped.Count} asset(s) from an excluded folder are in the build at " +
                   $"{outputPath} ({string.Join(separator: ", ", values: named)}{more}). The folder was back in " +
                   "Assets when the build collected its assets; do not ship this output.";
        }

        /// <summary>
        /// Parks the existing folders of <paramref name="folders"/> under the backup root for <paramref name="owner"/>'s
        /// build (the current editor when omitted); answers how many it moved. Folders an earlier build left parked come
        /// back first when <see cref="MayRestore"/> allows it. Throws <see cref="BuildFailedException"/> while another
        /// editor's build holds parked folders or an earlier backup could not be restored.
        /// </summary>
        internal static int ExcludeFolders(string projectRoot, IEnumerable<string> folders,
            Action<string, string> afterFolderMove = null, ParkingProcess? owner = null,
            Func<int, long, bool> isProcessAlive = null)
        {
            ParkingProcess parker = owner ?? ParkingProcess.Current();
            Func<int, long, bool> alive = isProcessAlive ?? IsProcessAlive;
            string backupRoot = GetBackupRoot(projectRoot: projectRoot);
            ExcludedFoldersManifest leftover = ReadManifestFile(backupRoot: backupRoot);
            if (leftover.entries.Length > 0)
            {
                if (!MayRestore(trigger: RestoreTrigger.NextBuild, manifest: leftover, process: parker,
                        isProcessAlive: alive))
                    throw new BuildFailedException(
                        message: $"Player build exclusions: Unity process {leftover.ownerProcessId} has folders " +
                                 "parked for a build that is still running. Let it finish before building here.");

                RestoreExcludedFolders(projectRoot: projectRoot, refreshAssetDatabase: false);
            }

            List<ExcludedFolderEntry> entries = ReadManifest(backupRoot: backupRoot);
            if (entries.Count > 0)
                throw new BuildFailedException(
                    message: "Player build exclusions: a folder parked by an earlier build could not be restored " +
                             "(its place in Assets is taken). Resolve it under " + backupRoot + " before building.");

            if (folders == null) return 0;

            ExcludedFoldersManifest manifest = new()
            {
                entries = Array.Empty<ExcludedFolderEntry>(), ownerProcessId = parker.ProcessId,
                ownerProcessStartUtcTicks = parker.StartUtcTicks, buildActive = true
            };
            string generation = Guid.NewGuid().ToString(format: "N");
            int index = 0;
            foreach (string folder in folders)
            {
                string relative = CoreAIPlayerBuildExclusions.NormalizeFolder(folder: folder);
                if (relative == null) continue;

                string source = Path.GetFullPath(path: Path.Combine(path1: projectRoot, path2: relative));
                if (!Directory.Exists(path: source)) continue;

                string backup = Path.Combine(backupRoot, generation, (index++).ToString(),
                    Path.GetFileName(path: source));
                ExcludedFolderEntry entry = new()
                {
                    relativePath = relative, sourceAbsolutePath = source, backupAbsolutePath = backup,
                    buildId = generation
                };
                entries.Add(item: entry);
                manifest.entries = entries.ToArray();
                // WHY: the intent is persisted before the move, so a fault between the folder and the .meta move,
                // or a crash, leaves a manifest the next restore follows.
                WriteManifest(backupRoot: backupRoot, manifest: manifest);
                Directory.CreateDirectory(path: Path.GetDirectoryName(path: backup));
                Directory.Move(sourceDirName: source, destDirName: backup);
                afterFolderMove?.Invoke(arg1: source, arg2: backup);
                MoveMetaIfExists(fromWithoutMeta: source, toWithoutMeta: backup);
            }

            return index;
        }

        /// <summary>
        /// Whether <paramref name="process"/> may put back the folders <paramref name="manifest"/> records on
        /// <paramref name="trigger"/>. An import worker never may; the owner may unless a domain load comes while its
        /// build runs; another editor may once the owner is gone or its build has ended; a manifest without an owner
        /// (written before owners were recorded) may always be restored.
        /// </summary>
        internal static bool MayRestore(RestoreTrigger trigger, ExcludedFoldersManifest manifest,
            ParkingProcess process, Func<int, long, bool> isProcessAlive)
        {
            if (process.IsImportWorker) return false;
            if (manifest?.entries == null || manifest.entries.Length == 0) return true;
            if (manifest.ownerProcessId <= 0) return true;

            bool ownedHere = manifest.ownerProcessId == process.ProcessId &&
                             SameStart(recorded: manifest.ownerProcessStartUtcTicks, actual: process.StartUtcTicks);
            if (ownedHere) return trigger != RestoreTrigger.DomainLoad || !process.IsBuildingPlayer;

            if (isProcessAlive == null ||
                !isProcessAlive(arg1: manifest.ownerProcessId, arg2: manifest.ownerProcessStartUtcTicks))
                return true;

            return !manifest.buildActive;
        }

        /// <summary>
        /// Restores what the manifest under <paramref name="projectRoot"/> records when <see cref="MayRestore"/> allows
        /// it for <paramref name="trigger"/> and <paramref name="process"/>; answers how many folders came back.
        /// </summary>
        internal static int RestoreIfAllowed(string projectRoot, RestoreTrigger trigger, ParkingProcess process,
            Func<int, long, bool> isProcessAlive, bool refreshAssetDatabase)
        {
            ExcludedFoldersManifest manifest = ReadManifestFile(backupRoot: GetBackupRoot(projectRoot: projectRoot));
            if (!MayRestore(trigger: trigger, manifest: manifest, process: process, isProcessAlive: isProcessAlive))
                return 0;

            return RestoreExcludedFolders(projectRoot: projectRoot, refreshAssetDatabase: refreshAssetDatabase);
        }

        /// <summary>
        /// Restores what the manifest under <paramref name="projectRoot"/> records, whoever parked it; answers how many
        /// came back. Entries it cannot restore stay in the manifest, which then records the build as ended.
        /// </summary>
        internal static int RestoreExcludedFolders(string projectRoot, bool refreshAssetDatabase)
        {
            string backupRoot = GetBackupRoot(projectRoot: projectRoot);
            ExcludedFoldersManifest manifest = ReadManifestFile(backupRoot: backupRoot);
            if (manifest.entries.Length == 0)
            {
                DeleteManifest(backupRoot: backupRoot);
                return 0;
            }

            List<ExcludedFolderEntry> remaining = new();
            int restored = 0;
            foreach (ExcludedFolderEntry entry in manifest.entries)
            {
                if (!PathsAreSafe(entry: entry, projectRoot: projectRoot, backupRoot: backupRoot))
                {
                    CoreAIEditorLog.LogWarning(message: "Player build exclusions: manifest entry outside the project " +
                                                        "or the backup root is kept untouched: " +
                                                        entry?.sourceAbsolutePath);
                    remaining.Add(item: entry);
                    continue;
                }

                bool folderParked = Directory.Exists(path: entry.backupAbsolutePath);
                bool metaParked = File.Exists(path: entry.backupAbsolutePath + ".meta");
                if (!folderParked && !metaParked)
                {
                    RemoveEmptyBackupFolders(entry: entry, backupRoot: backupRoot);
                    continue;
                }

                if (folderParked && (Directory.Exists(path: entry.sourceAbsolutePath) ||
                                     File.Exists(path: entry.sourceAbsolutePath)))
                {
                    CoreAIEditorLog.LogWarning(message: "Player build exclusions: cannot restore " + entry.relativePath +
                                                        ", something else is there now; the parked copy stays at " +
                                                        entry.backupAbsolutePath);
                    remaining.Add(item: entry);
                    continue;
                }

                try
                {
                    if (folderParked)
                    {
                        Directory.CreateDirectory(path: Path.GetDirectoryName(path: entry.sourceAbsolutePath));
                        Directory.Move(sourceDirName: entry.backupAbsolutePath,
                            destDirName: entry.sourceAbsolutePath);
                    }

                    MoveMetaIfExists(fromWithoutMeta: entry.backupAbsolutePath,
                        toWithoutMeta: entry.sourceAbsolutePath);
                    RemoveEmptyBackupFolders(entry: entry, backupRoot: backupRoot);
                    restored++;
                }
                catch (Exception exception)
                {
                    // WHY: the entry stays in the manifest, so the next domain load or editor quit tries again.
                    CoreAIEditorLog.LogWarning(message: "Player build exclusions: restoring " + entry.relativePath +
                                                        " failed: " + exception.Message);
                    remaining.Add(item: entry);
                }
            }

            if (remaining.Count == 0)
            {
                DeleteManifest(backupRoot: backupRoot);
            }
            else
            {
                manifest.entries = remaining.ToArray();
                manifest.buildActive = false;
                WriteManifest(backupRoot: backupRoot, manifest: manifest);
            }

            if (restored > 0)
            {
                if (refreshAssetDatabase) AssetDatabase.Refresh();
                CoreAIEditorLog.Log(message: $"Player build exclusions: restored {restored} folder(s).");
            }

            return restored;
        }

        internal static string GetBackupRoot(string projectRoot)
        {
            return Path.Combine(projectRoot, "Library", "CoreAI", "PlayerBuildExcluded");
        }

        internal static string GetManifestPath(string backupRoot)
        {
            return Path.Combine(path1: backupRoot, path2: ManifestFileName);
        }

        internal static List<ExcludedFolderEntry> ReadManifest(string backupRoot)
        {
            return new List<ExcludedFolderEntry>(collection: ReadManifestFile(backupRoot: backupRoot).entries);
        }

        /// <summary>The manifest under <paramref name="backupRoot"/>, or an empty one when there is none.</summary>
        internal static ExcludedFoldersManifest ReadManifestFile(string backupRoot)
        {
            string path = GetManifestPath(backupRoot: backupRoot);
            if (!File.Exists(path: path))
                return new ExcludedFoldersManifest { entries = Array.Empty<ExcludedFolderEntry>() };

            ExcludedFoldersManifest manifest = JsonUtility.FromJson<ExcludedFoldersManifest>(
                json: File.ReadAllText(path: path));
            if (manifest?.entries == null)
                throw new BuildFailedException(
                    message: "Player build exclusions: the restore manifest " + path + " is unreadable; keep it " +
                             "and the folders next to it, and move them back by hand.");

            return manifest;
        }

        /// <summary>Whether a process with this id and start time still runs.</summary>
        internal static bool IsProcessAlive(int processId, long startUtcTicks)
        {
            if (processId <= 0) return false;

            try
            {
                using (System.Diagnostics.Process process =
                       System.Diagnostics.Process.GetProcessById(processId: processId))
                {
                    if (process.HasExited) return false;

                    return SameStart(recorded: startUtcTicks,
                        actual: process.StartTime.ToUniversalTime().Ticks);
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // WHY: the owner was a Unity editor of this user; a process whose start time cannot be read is not it.
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static bool SameStart(long recorded, long actual)
        {
            return recorded == 0 || Math.Abs(value: recorded - actual) < TimeSpan.TicksPerSecond;
        }

        private static List<string> PackedSourcePaths(BuildReport report)
        {
            List<string> paths = new();
            if (report?.packedAssets == null) return paths;

            foreach (PackedAssets packed in report.packedAssets)
            {
                if (packed?.contents == null) continue;

                foreach (PackedAssetInfo info in packed.contents)
                    if (!string.IsNullOrEmpty(value: info.sourceAssetPath))
                        paths.Add(item: info.sourceAssetPath);
            }

            return paths;
        }

        private static void EndBuild(bool refreshAssetDatabase)
        {
            _buildActiveHere = false;
            RestoreFor(trigger: RestoreTrigger.BuildEnded, refreshAssetDatabase: refreshAssetDatabase);
        }

        private static void RestoreFor(RestoreTrigger trigger, bool refreshAssetDatabase)
        {
            try
            {
                RestoreIfAllowed(projectRoot: ProjectRoot(), trigger: trigger, process: ParkingProcess.Current(),
                    isProcessAlive: IsProcessAlive, refreshAssetDatabase: refreshAssetDatabase);
            }
            catch (Exception exception)
            {
                CoreAIEditorLog.LogWarning(message: "Player build exclusions: restore failed: " + exception.Message);
            }
        }

        private static void RestoreOnEditorQuitting()
        {
            // WHY: no AssetDatabase.Refresh during shutdown; the folders only need to be back on disk.
            RestoreFor(trigger: RestoreTrigger.EditorQuitting, refreshAssetDatabase: false);
        }

        private static void ScheduleRestoreAfterBuild()
        {
            // WHY: a failed or cancelled build may not reach OnPostprocessBuild. This runs only in the editor that
            // builds, where BuildPipeline.isBuildingPlayer stays true for the whole BuildPlayer call.
            if (_restoreScheduled) return;

            _restoreScheduled = true;
            EditorApplication.delayCall += RestoreWhenBuildEnded;
        }

        private static void RestoreWhenBuildEnded()
        {
            if (BuildPipeline.isBuildingPlayer)
            {
                EditorApplication.delayCall += RestoreWhenBuildEnded;
                return;
            }

            _restoreScheduled = false;
            EndBuild(refreshAssetDatabase: true);
        }

        private static string ProjectRoot()
        {
            return Directory.GetParent(path: Application.dataPath)?.FullName ?? string.Empty;
        }

        private static void WriteManifest(string backupRoot, ExcludedFoldersManifest manifest)
        {
            Directory.CreateDirectory(path: backupRoot);
            string path = GetManifestPath(backupRoot: backupRoot);
            string temporary = path + ".tmp";
            File.WriteAllText(path: temporary, contents: JsonUtility.ToJson(obj: manifest));
            if (File.Exists(path: path))
                File.Replace(sourceFileName: temporary, destinationFileName: path, destinationBackupFileName: null);
            else
                File.Move(sourceFileName: temporary, destFileName: path);
        }

        private static void DeleteManifest(string backupRoot)
        {
            string path = GetManifestPath(backupRoot: backupRoot);
            if (File.Exists(path: path)) File.Delete(path: path);
        }

        private static void MoveMetaIfExists(string fromWithoutMeta, string toWithoutMeta)
        {
            string from = fromWithoutMeta + ".meta";
            string to = toWithoutMeta + ".meta";
            if (!File.Exists(path: from)) return;

            if (File.Exists(path: to))
                throw new IOException(message: "Player build exclusions: " + to + " already exists.");

            File.Move(sourceFileName: from, destFileName: to);
        }

        private static void RemoveEmptyBackupFolders(ExcludedFolderEntry entry, string backupRoot)
        {
            string directory = Path.GetDirectoryName(path: entry.backupAbsolutePath);
            while (!string.IsNullOrEmpty(value: directory) && IsBelow(path: directory, root: backupRoot) &&
                   Directory.Exists(path: directory) && Directory.GetFileSystemEntries(path: directory).Length == 0)
            {
                Directory.Delete(path: directory);
                directory = Path.GetDirectoryName(path: directory);
            }
        }

        private static bool PathsAreSafe(ExcludedFolderEntry entry, string projectRoot, string backupRoot)
        {
            return entry != null &&
                   IsBelow(path: entry.sourceAbsolutePath, root: Path.Combine(path1: projectRoot, path2: "Assets")) &&
                   IsBelow(path: entry.backupAbsolutePath, root: backupRoot);
        }

        private static bool IsBelow(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(value: path) || string.IsNullOrWhiteSpace(value: root)) return false;

            string prefix = Path.GetFullPath(path: root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path: path).StartsWith(value: prefix,
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The process that parks or restores: its id and start time, whether it is an asset import worker, and
        /// whether it builds a player now.
        /// </summary>
        internal readonly struct ParkingProcess
        {
            public ParkingProcess(int processId, long startUtcTicks, bool isImportWorker, bool isBuildingPlayer)
            {
                ProcessId = processId;
                StartUtcTicks = startUtcTicks;
                IsImportWorker = isImportWorker;
                IsBuildingPlayer = isBuildingPlayer;
            }

            public int ProcessId { get; }

            public long StartUtcTicks { get; }

            public bool IsImportWorker { get; }

            public bool IsBuildingPlayer { get; }

            /// <summary>This editor process, as it is now.</summary>
            public static ParkingProcess Current()
            {
                using (System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess())
                {
                    return new ParkingProcess(processId: process.Id,
                        startUtcTicks: process.StartTime.ToUniversalTime().Ticks,
                        isImportWorker: AssetDatabase.IsAssetImportWorkerProcess(),
                        isBuildingPlayer: BuildPipeline.isBuildingPlayer || _buildActiveHere);
                }
            }
        }

        [Serializable]
        internal sealed class ExcludedFoldersManifest
        {
            public ExcludedFolderEntry[] entries;

            /// <summary>The editor process whose build parked the entries; 0 in a manifest written before owners.</summary>
            public int ownerProcessId;

            public long ownerProcessStartUtcTicks;

            /// <summary>True while the owner's build runs; false once it ended with entries it could not restore.</summary>
            public bool buildActive;
        }

        [Serializable]
        internal sealed class ExcludedFolderEntry
        {
            public string relativePath;
            public string sourceAbsolutePath;
            public string backupAbsolutePath;
            public string buildId;
        }
    }
}
