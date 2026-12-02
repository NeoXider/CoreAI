using System;
using System.Collections.Generic;
using System.IO;
using CoreAI.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using Guard = CoreAI.Editor.CoreAIPlayerBuildFolderExclusionGuard;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The player-build folder exclusions: the setting and its validation, and the guard that parks the listed
    /// folders outside <c>Assets</c> for a build and restores them in every outcome, a crash mid-move included.
    /// Every test works in a scratch project folder under the system temp directory.
    /// </summary>
    [TestFixture]
    public sealed class CoreAIPlayerBuildFolderExclusionGuardEditModeTests
    {
        private string _root;
        private string _projectRoot;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiBuildExclusionTests_" + Guid.NewGuid().ToString(format: "N"));
            _projectRoot = Path.Combine(path1: _root, path2: "Project");
            CoreAIPlayerBuildExclusions.StorageKeyOverride = "tests-" + Guid.NewGuid().ToString(format: "N");
        }

        [TearDown]
        public void TearDown()
        {
            CoreAIPlayerBuildExclusions.ResetToDefaults();
            CoreAIPlayerBuildExclusions.StorageKeyOverride = null;
            if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
        }

        [Test]
        public void Defaults_LeaveTheLocalTextureOverrideOutOfWebGlBuildsOnly()
        {
            CollectionAssert.AreEqual(expected: new[] { "Assets/CoreAIRbxTexturesLocal/Resources" },
                actual: CoreAIPlayerBuildExclusions.DefaultFolders);
            CollectionAssert.AreEqual(expected: CoreAIPlayerBuildExclusions.DefaultFolders,
                actual: CoreAIPlayerBuildExclusions.Folders);
            Assert.IsTrue(condition: CoreAIPlayerBuildExclusions.AppliesTo(target: BuildTarget.WebGL));
            Assert.IsFalse(condition: CoreAIPlayerBuildExclusions.AppliesTo(target: BuildTarget.StandaloneWindows64));
        }

        [Test]
        public void Setting_ChangesFromTheNextBuild_AndResetsToTheDefault()
        {
            CoreAIPlayerBuildExclusions.SetFolders(folders: new[] { "Assets\\Big\\", "Assets/Big", "Assets/Other" });
            CoreAIPlayerBuildExclusions.SetTargets(targets: new[] { BuildTarget.WebGL, BuildTarget.Android });

            CollectionAssert.AreEqual(expected: new[] { "Assets/Big", "Assets/Other" },
                actual: CoreAIPlayerBuildExclusions.Folders);
            Assert.IsTrue(condition: CoreAIPlayerBuildExclusions.AppliesTo(target: BuildTarget.Android));

            CoreAIPlayerBuildExclusions.SetFolders(folders: Array.Empty<string>());
            CollectionAssert.IsEmpty(collection: CoreAIPlayerBuildExclusions.Folders, message: "switched off");

            CoreAIPlayerBuildExclusions.ResetToDefaults();
            CollectionAssert.AreEqual(expected: CoreAIPlayerBuildExclusions.DefaultFolders,
                actual: CoreAIPlayerBuildExclusions.Folders);
            Assert.IsFalse(condition: CoreAIPlayerBuildExclusions.AppliesTo(target: BuildTarget.Android));
        }

        [TestCase(arg: "")]
        [TestCase(arg: "Assets")]
        [TestCase(arg: "Assets/")]
        [TestCase(arg: "Packages/com.example")]
        [TestCase(arg: "Assets/../ProjectSettings")]
        [TestCase(arg: "Assets/./x")]
        [TestCase(arg: "/Assets/x")]
        [TestCase(arg: "C:/Project/Assets/x")]
        public void Setting_RefusesAFolderThatIsNotUnderAssets(string folder)
        {
            Assert.IsNull(anObject: CoreAIPlayerBuildExclusions.NormalizeFolder(folder: folder));
            Assert.Throws<ArgumentException>(() =>
                CoreAIPlayerBuildExclusions.SetFolders(folders: new[] { folder }));
        }

        [Test]
        public void EnvironmentList_SkipsInvalidEntries()
        {
            IReadOnlyList<string> folders = CoreAIPlayerBuildExclusions.ParseFolderList(
                text: "Assets/A; ../B ;Assets/A;Assets/C/");

            CollectionAssert.AreEqual(expected: new[] { "Assets/A", "Assets/C" }, actual: folders);
        }

        [Test]
        public void Exclude_ParksTheFolderAndItsMeta_AndRestoreBringsBothBack()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            File.WriteAllText(path: folder + ".meta", contents: "guid: 1");
            string backupRoot = CoreAIPlayerBuildFolderExclusionGuard.GetBackupRoot(projectRoot: _projectRoot);

            int moved = CoreAIPlayerBuildFolderExclusionGuard.ExcludeFolders(projectRoot: _projectRoot,
                folders: new[] { "Assets/Local/Resources", "Assets/Missing" });

            Assert.AreEqual(expected: 1, actual: moved, message: "a missing folder is no error");
            Assert.IsFalse(condition: Directory.Exists(path: folder));
            Assert.IsFalse(condition: File.Exists(path: folder + ".meta"));
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(_projectRoot, "Assets", "Local", "kept.txt")),
                message: "only the listed folder moves");
            Assert.AreEqual(expected: 1,
                actual: CoreAIPlayerBuildFolderExclusionGuard.ReadManifest(backupRoot: backupRoot).Count);

            Assert.AreEqual(expected: 1, actual: CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders(
                projectRoot: _projectRoot, refreshAssetDatabase: false));

            Assert.AreEqual(expected: "override", actual: File.ReadAllText(path: Path.Combine(folder, "sentinel.txt")));
            Assert.AreEqual(expected: "guid: 1", actual: File.ReadAllText(path: folder + ".meta"));
            Assert.IsFalse(condition: File.Exists(
                path: CoreAIPlayerBuildFolderExclusionGuard.GetManifestPath(backupRoot: backupRoot)));
            Assert.IsFalse(condition: Directory.Exists(path: backupRoot) &&
                                      Directory.GetFileSystemEntries(path: backupRoot).Length > 0,
                message: "no empty backup folders are left behind");
            Assert.AreEqual(expected: 0, actual: CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders(
                projectRoot: _projectRoot, refreshAssetDatabase: false), message: "restoring twice is harmless");
        }

        [Test]
        public void ACrashBetweenTheFolderAndTheMetaMove_IsRestoredByTheNextRecovery()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            File.WriteAllText(path: folder + ".meta", contents: "guid: 1");

            Assert.Throws<IOException>(() => CoreAIPlayerBuildFolderExclusionGuard.ExcludeFolders(
                projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" },
                afterFolderMove: (from, to) => throw new IOException(message: "injected crash")));
            Assert.IsFalse(condition: Directory.Exists(path: folder), message: "the folder was moved");
            Assert.IsTrue(condition: File.Exists(path: folder + ".meta"), message: "its meta was not");

            CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders(projectRoot: _projectRoot,
                refreshAssetDatabase: false);

            Assert.AreEqual(expected: "override", actual: File.ReadAllText(path: Path.Combine(folder, "sentinel.txt")));
            Assert.AreEqual(expected: "guid: 1", actual: File.ReadAllText(path: folder + ".meta"));
            Assert.IsEmpty(collection: CoreAIPlayerBuildFolderExclusionGuard.ReadManifest(
                backupRoot: CoreAIPlayerBuildFolderExclusionGuard.GetBackupRoot(projectRoot: _projectRoot)));
        }

        [Test]
        public void ARecreatedFolder_IsNeverOverwritten_AndBlocksTheNextBuildUntilResolved()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            CoreAIPlayerBuildFolderExclusionGuard.ExcludeFolders(projectRoot: _projectRoot,
                folders: new[] { "Assets/Local/Resources" });
            Directory.CreateDirectory(path: folder);
            File.WriteAllText(path: Path.Combine(folder, "sentinel.txt"), contents: "new");

            Assert.AreEqual(expected: 0, actual: CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders(
                projectRoot: _projectRoot, refreshAssetDatabase: false));
            Assert.Throws<BuildFailedException>(() => CoreAIPlayerBuildFolderExclusionGuard.ExcludeFolders(
                projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" }));

            Assert.AreEqual(expected: "new", actual: File.ReadAllText(path: Path.Combine(folder, "sentinel.txt")));
            List<CoreAIPlayerBuildFolderExclusionGuard.ExcludedFolderEntry> parked =
                CoreAIPlayerBuildFolderExclusionGuard.ReadManifest(
                    backupRoot: CoreAIPlayerBuildFolderExclusionGuard.GetBackupRoot(projectRoot: _projectRoot));
            Assert.AreEqual(expected: 1, actual: parked.Count);
            Assert.AreEqual(expected: "override",
                actual: File.ReadAllText(path: Path.Combine(parked[index: 0].backupAbsolutePath, "sentinel.txt")),
                message: "the parked copy is kept for the user");
        }

        [Test]
        public void AManifestEntryOutsideTheProject_IsKeptAndNeverMoved()
        {
            string outside = Path.Combine(path1: _root, path2: "Elsewhere");
            Directory.CreateDirectory(path: outside);
            string backupRoot = CoreAIPlayerBuildFolderExclusionGuard.GetBackupRoot(projectRoot: _projectRoot);
            Directory.CreateDirectory(path: backupRoot);
            File.WriteAllText(path: CoreAIPlayerBuildFolderExclusionGuard.GetManifestPath(backupRoot: backupRoot),
                contents: UnityEngine.JsonUtility.ToJson(
                    obj: new CoreAIPlayerBuildFolderExclusionGuard.ExcludedFoldersManifest
                    {
                        entries = new[]
                        {
                            new CoreAIPlayerBuildFolderExclusionGuard.ExcludedFolderEntry
                            {
                                relativePath = "Assets/X", sourceAbsolutePath = Path.Combine(_root, "Victim"),
                                backupAbsolutePath = outside, buildId = "x"
                            }
                        }
                    }));

            Assert.AreEqual(expected: 0, actual: CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders(
                projectRoot: _projectRoot, refreshAssetDatabase: false));

            Assert.IsTrue(condition: Directory.Exists(path: outside));
            Assert.IsFalse(condition: Directory.Exists(path: Path.Combine(path1: _root, path2: "Victim")));
            Assert.AreEqual(expected: 1, actual: CoreAIPlayerBuildFolderExclusionGuard.ReadManifest(
                backupRoot: backupRoot).Count);
        }

        [Test]
        public void TheBuild_ParksForItsOwner_AndOnlyTheBuildsEndBringsTheFolderBack()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            Guard.ParkingProcess editor = Editor(processId: 41, building: true);

            Assert.AreEqual(expected: 1, actual: Guard.ExcludeFolders(projectRoot: _projectRoot,
                folders: new[] { "Assets/Local/Resources" }, owner: editor, isProcessAlive: Alive(41)));
            Guard.ExcludedFoldersManifest manifest = Guard.ReadManifestFile(backupRoot: BackupRoot());
            Assert.AreEqual(expected: 41, actual: manifest.ownerProcessId);
            Assert.IsTrue(condition: manifest.buildActive);

            Assert.AreEqual(expected: 0, actual: Restore(trigger: Guard.RestoreTrigger.DomainLoad, process: editor,
                alive: Alive(41)), message: "a domain load in the middle of the build");
            Assert.IsFalse(condition: Directory.Exists(path: folder));

            Assert.AreEqual(expected: 1, actual: Restore(trigger: Guard.RestoreTrigger.BuildEnded, process: editor,
                alive: Alive(41)));
            Assert.AreEqual(expected: "override", actual: File.ReadAllText(path: Path.Combine(folder, "sentinel.txt")));
            Assert.IsEmpty(collection: Guard.ReadManifest(backupRoot: BackupRoot()));
        }

        [Test]
        public void AnImportWorker_NeverBringsTheFoldersBack_WhileTheEditorBuilds()
        {
            // WHY: WebGL build 71 shipped the parked textures because an import worker's domain load restored them.
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            Guard.ExcludeFolders(projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" },
                owner: Editor(processId: 41, building: true), isProcessAlive: Alive(41));
            Guard.ParkingProcess worker = new(processId: 42, startUtcTicks: 42 * TimeSpan.TicksPerHour,
                isImportWorker: true, isBuildingPlayer: false);

            foreach (Guard.RestoreTrigger trigger in new[]
                     {
                         Guard.RestoreTrigger.DomainLoad, Guard.RestoreTrigger.EditorQuitting,
                         Guard.RestoreTrigger.BuildEnded, Guard.RestoreTrigger.NextBuild
                     })
            {
                Assert.AreEqual(expected: 0, actual: Restore(trigger: trigger, process: worker, alive: Alive(41)),
                    message: trigger + " in a worker while the editor builds");
                Assert.AreEqual(expected: 0, actual: Restore(trigger: trigger, process: worker, alive: Alive()),
                    message: trigger + " in a worker after the editor is gone");
            }

            Assert.IsFalse(condition: Directory.Exists(path: folder), message: "still parked for the build");
            Assert.AreEqual(expected: 1, actual: Restore(trigger: Guard.RestoreTrigger.BuildEnded,
                process: Editor(processId: 41, building: false), alive: Alive(41)));
            Assert.IsTrue(condition: Directory.Exists(path: folder));
        }

        [Test]
        public void AnotherEditor_LeavesALiveBuildsFolders_AndRecoversThemAfterTheOwnerCrashed()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            Guard.ExcludeFolders(projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" },
                owner: Editor(processId: 41, building: true), isProcessAlive: Alive(41));
            Guard.ParkingProcess other = Editor(processId: 77, building: false);

            Assert.AreEqual(expected: 0, actual: Restore(trigger: Guard.RestoreTrigger.DomainLoad, process: other,
                alive: Alive(41, 77)));
            Assert.Throws<BuildFailedException>(() => Guard.ExcludeFolders(projectRoot: _projectRoot,
                folders: new[] { "Assets/Local/Resources" }, owner: other, isProcessAlive: Alive(41, 77)));
            Assert.IsFalse(condition: Directory.Exists(path: folder), message: "the live build keeps its folders");

            Assert.AreEqual(expected: 1, actual: Restore(trigger: Guard.RestoreTrigger.DomainLoad, process: other,
                alive: Alive(77)), message: "the owner crashed: the next editor start recovers");
            Assert.AreEqual(expected: "override", actual: File.ReadAllText(path: Path.Combine(folder, "sentinel.txt")));
        }

        [Test]
        public void ACancelledBuild_ComesBackOnTheOwnersNextDomainLoad()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            Guard.ExcludeFolders(projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" },
                owner: Editor(processId: 41, building: true), isProcessAlive: Alive(41));

            Assert.AreEqual(expected: 1, actual: Restore(trigger: Guard.RestoreTrigger.DomainLoad,
                process: Editor(processId: 41, building: false), alive: Alive(41)));
            Assert.IsTrue(condition: Directory.Exists(path: folder));
        }

        [Test]
        public void AFailedBuildsLeftovers_AreRestoredByTheNextBuild_WhichParksThemAgain()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            Guard.ExcludeFolders(projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" },
                owner: Editor(processId: 41, building: true), isProcessAlive: Alive(41));
            string firstBackup = Guard.ReadManifest(backupRoot: BackupRoot())[index: 0].backupAbsolutePath;

            Assert.AreEqual(expected: 1, actual: Guard.ExcludeFolders(projectRoot: _projectRoot,
                folders: new[] { "Assets/Local/Resources" }, owner: Editor(processId: 41, building: true),
                isProcessAlive: Alive(41)));

            List<Guard.ExcludedFolderEntry> parked = Guard.ReadManifest(backupRoot: BackupRoot());
            Assert.AreEqual(expected: 1, actual: parked.Count);
            Assert.AreNotEqual(expected: firstBackup, actual: parked[index: 0].backupAbsolutePath,
                message: "parked again under a new build id");
            Assert.IsFalse(condition: Directory.Exists(path: firstBackup));
            Assert.IsFalse(condition: Directory.Exists(path: folder));
            Assert.AreEqual(expected: 1, actual: Restore(trigger: Guard.RestoreTrigger.BuildEnded,
                process: Editor(processId: 41, building: false), alive: Alive(41)));
        }

        [Test]
        public void ARestoreThatCannotFinish_EndsTheBuild_SoAnotherEditorMayRetry()
        {
            string folder = CreateFolder(relative: "Assets/Local/Resources", content: "override");
            Guard.ExcludeFolders(projectRoot: _projectRoot, folders: new[] { "Assets/Local/Resources" },
                owner: Editor(processId: 41, building: true), isProcessAlive: Alive(41));
            Directory.CreateDirectory(path: folder);

            Assert.AreEqual(expected: 0, actual: Restore(trigger: Guard.RestoreTrigger.BuildEnded,
                process: Editor(processId: 41, building: false), alive: Alive(41)));

            Guard.ExcludedFoldersManifest manifest = Guard.ReadManifestFile(backupRoot: BackupRoot());
            Assert.AreEqual(expected: 1, actual: manifest.entries.Length);
            Assert.AreEqual(expected: 41, actual: manifest.ownerProcessId);
            Assert.IsFalse(condition: manifest.buildActive);
            Assert.IsTrue(condition: Guard.MayRestore(trigger: Guard.RestoreTrigger.DomainLoad, manifest: manifest,
                process: Editor(processId: 77, building: false), isProcessAlive: Alive(41, 77)));
        }

        [Test]
        public void AManifestWithoutAnOwner_IsRecoveredByAnEditor_NeverByAWorker()
        {
            Guard.ExcludedFoldersManifest legacy = new()
            {
                entries = new[] { new Guard.ExcludedFolderEntry { relativePath = "Assets/X", buildId = "x" } }
            };

            Assert.IsTrue(condition: Guard.MayRestore(trigger: Guard.RestoreTrigger.DomainLoad, manifest: legacy,
                process: Editor(processId: 77, building: false), isProcessAlive: Alive(41, 77)));
            Assert.IsFalse(condition: Guard.MayRestore(trigger: Guard.RestoreTrigger.DomainLoad, manifest: legacy,
                process: new Guard.ParkingProcess(processId: 42, startUtcTicks: 0, isImportWorker: true,
                    isBuildingPlayer: false), isProcessAlive: Alive(41, 77)));
        }

        [Test]
        public void ProcessLiveness_KnowsThisEditor_AndNotAReusedId()
        {
            using (System.Diagnostics.Process current = System.Diagnostics.Process.GetCurrentProcess())
            {
                long start = current.StartTime.ToUniversalTime().Ticks;

                Assert.IsTrue(condition: Guard.IsProcessAlive(processId: current.Id, startUtcTicks: start));
                Assert.IsFalse(condition: Guard.IsProcessAlive(processId: current.Id,
                    startUtcTicks: start + TimeSpan.TicksPerHour), message: "same id, another start: a reused id");
                Assert.IsFalse(condition: Guard.IsProcessAlive(processId: 0, startUtcTicks: start));
            }
        }

        [Test]
        public void TheBuildReportCheck_NamesEveryAssetFromAnExcludedFolder()
        {
            List<string> shipped = Guard.FindExcludedAssets(sourceAssetPaths: new[]
                {
                    "Assets/CoreAIRbxTexturesLocal/Resources/CoreAIRbxTextureCatalogOverride.asset",
                    "Assets\\CoreAIRbxTexturesLocal\\Resources\\Other.asset",
                    "assets/coreairbxtextureslocal/resources/CoreAIRbxTextureCatalogOverride.asset",
                    "Assets/CoreAIRbxTexturesLocal/ResourcesExtra/Near.png",
                    "Assets/CoreAIMods/Runtime/Kept.mat",
                    null,
                    ""
                },
                folders: CoreAIPlayerBuildExclusions.DefaultFolders);

            CollectionAssert.AreEqual(expected: new[]
            {
                "Assets/CoreAIRbxTexturesLocal/Resources/CoreAIRbxTextureCatalogOverride.asset",
                "Assets/CoreAIRbxTexturesLocal/Resources/Other.asset"
            }, actual: shipped);
            string message = Guard.DescribeShipped(shipped: shipped, outputPath: "D:/out");
            StringAssert.Contains(expected: "2 asset(s) from an excluded folder", actual: message);
            StringAssert.Contains(expected: "do not ship", actual: message);
            CollectionAssert.IsEmpty(collection: Guard.FindExcludedAssets(
                sourceAssetPaths: new[] { "Assets/A/x.asset" }, folders: Array.Empty<string>()));
        }

        [Test]
        public void FastBuildOutput_DefaultsToWebGlFast_TakesAnotherFolder_AndIsMeasuredOnDisk()
        {
            Assert.AreEqual(expected: Path.GetFullPath(path: Path.Combine(_projectRoot, "artifacts", "WebGL-fast")),
                actual: CoreAIWebGlBuildProfiles.ResolveFastOutputPath(projectRoot: _projectRoot, spec: null));
            Assert.AreEqual(
                expected: Path.GetFullPath(path: Path.Combine(_projectRoot, "artifacts", "WebGL-guardcheck")),
                actual: CoreAIWebGlBuildProfiles.ResolveFastOutputPath(projectRoot: _projectRoot,
                    spec: " artifacts/WebGL-guardcheck "));
            Assert.Throws<BuildFailedException>(() =>
                CoreAIWebGlBuildProfiles.ResolveFastOutputPath(projectRoot: _projectRoot, spec: "Assets/Out"));
            Assert.Throws<BuildFailedException>(() =>
                CoreAIWebGlBuildProfiles.ResolveFastOutputPath(projectRoot: _projectRoot, spec: "Assets"));

            string output = Path.Combine(path1: _root, path2: "Out");
            Directory.CreateDirectory(path: Path.Combine(path1: output, path2: "Build"));
            File.WriteAllBytes(path: Path.Combine(path1: output, path2: "index.html"), bytes: new byte[10]);
            File.WriteAllBytes(path: Path.Combine(output, "Build", "a.data.gz"), bytes: new byte[5]);

            Assert.AreEqual(expected: 15, actual: CoreAIWebGlBuildProfiles.MeasureFolderBytes(folder: output));
            Assert.AreEqual(expected: 0, actual: CoreAIWebGlBuildProfiles.MeasureFolderBytes(
                folder: Path.Combine(path1: _root, path2: "Missing")));
        }

        private int Restore(Guard.RestoreTrigger trigger, Guard.ParkingProcess process, Func<int, long, bool> alive)
        {
            return Guard.RestoreIfAllowed(projectRoot: _projectRoot, trigger: trigger, process: process,
                isProcessAlive: alive, refreshAssetDatabase: false);
        }

        private string BackupRoot()
        {
            return Guard.GetBackupRoot(projectRoot: _projectRoot);
        }

        private static Guard.ParkingProcess Editor(int processId, bool building)
        {
            return new Guard.ParkingProcess(processId: processId, startUtcTicks: processId * TimeSpan.TicksPerHour,
                isImportWorker: false, isBuildingPlayer: building);
        }

        private static Func<int, long, bool> Alive(params int[] processIds)
        {
            HashSet<int> alive = new(collection: processIds);
            return (processId, startUtcTicks) => alive.Contains(item: processId);
        }

        private string CreateFolder(string relative, string content)
        {
            string folder = Path.Combine(path1: _projectRoot, path2: relative.Replace(oldChar: '/',
                newChar: Path.DirectorySeparatorChar));
            Directory.CreateDirectory(path: folder);
            File.WriteAllText(path: Path.Combine(path1: folder, path2: "sentinel.txt"), contents: content);
            File.WriteAllText(path: Path.Combine(path1: Path.GetDirectoryName(path: folder), path2: "kept.txt"),
                contents: "kept");
            return folder;
        }
    }
}
