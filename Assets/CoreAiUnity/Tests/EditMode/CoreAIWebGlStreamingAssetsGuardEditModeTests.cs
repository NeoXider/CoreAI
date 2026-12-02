using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CoreAI.Composition;
using CoreAI.Editor;
#if COREAI_HAS_LLMUNITY
using CoreAI.WebGl;
#endif
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the WebGL StreamingAssets guard's restore bookkeeping. The guard moves the
    /// user's native LLM binaries into <c>Library/CoreAI/WebGlBuildBackup</c>, so the record of where they
    /// came from must survive an editor restart — SessionState alone does not.
    /// </summary>
    [TestFixture]
    public sealed class CoreAIWebGlStreamingAssetsGuardEditModeTests
    {
        private string _backupRoot;

        [SetUp]
        public void SetUp()
        {
            _backupRoot = Path.Combine(
                path1: Path.GetTempPath(), path2: "CoreAiWebGlGuardTests_" + Guid.NewGuid().ToString(format: "N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _backupRoot)) Directory.Delete(path: _backupRoot, recursive: true);
        }

        [Test]
        public void RemoveGuardedFoldersFromOutput_DeletesLocalModelFolders_AndKeepsTheRest()
        {
            string output = Path.Combine(path1: _backupRoot, path2: "Build");
            string streaming = Path.Combine(path1: output, path2: "StreamingAssets");
            Directory.CreateDirectory(path: Path.Combine(path1: streaming, path2: "LlamaLib-v2.0.5", path3: "windows"));
            File.WriteAllText(
                path: Path.Combine(path1: streaming, path2: "LlamaLib-v2.0.5", path3: "windows", path4: "llama.dll"),
                contents: "native");
            Directory.CreateDirectory(path: Path.Combine(path1: streaming, path2: "CoreAIMods"));
            File.WriteAllText(path: Path.Combine(path1: streaming, path2: "CoreAIMods", path3: "mod.lua"),
                contents: "print('kept')");

            int removed = CoreAIWebGlStreamingAssetsGuard.RemoveGuardedFoldersFromOutput(outputPath: output);

            Assert.AreEqual(expected: 1, actual: removed);
            Assert.IsFalse(condition: Directory.Exists(path: Path.Combine(path1: streaming, path2: "LlamaLib-v2.0.5")),
                message: "a browser cannot load it");
            Assert.IsTrue(
                condition: File.Exists(path: Path.Combine(path1: streaming, path2: "CoreAIMods", path3: "mod.lua")),
                message: "the game's own data stays");
            Assert.AreEqual(expected: 0, actual: CoreAIWebGlStreamingAssetsGuard.RemoveGuardedFoldersFromOutput(
                    outputPath: Path.Combine(path1: _backupRoot, path2: "NoSuchBuild")),
                message: "a missing output is no error");
        }

        [Test]
        public void ExcludeFolders_UnresolvedConflict_PreservesBothGenerationsAndManifest()
        {
            string projectRoot = Path.Combine(path1: _backupRoot, path2: "Project");
            string source = CreateGuardedFolder(projectRoot: projectRoot, content: "original");
            string backupRoot = CoreAIWebGlStreamingAssetsGuard.GetBackupRoot(projectRoot: projectRoot);
            Assert.AreEqual(expected: 1,
                actual: CoreAIWebGlStreamingAssetsGuard.ExcludeFolders(projectRoot: projectRoot,
                    target: BuildTarget.WebGL));
            List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry> before =
                CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot);
            Directory.CreateDirectory(path: source);
            File.WriteAllText(path: Path.Combine(path1: source, path2: "sentinel.txt"), contents: "replacement");

            Assert.Throws<BuildFailedException>(() =>
                CoreAIWebGlStreamingAssetsGuard.ExcludeFolders(projectRoot: projectRoot, target: BuildTarget.WebGL));

            Assert.AreEqual(expected: "replacement",
                actual: File.ReadAllText(path: Path.Combine(path1: source, path2: "sentinel.txt")));
            Assert.AreEqual(expected: "original",
                actual: File.ReadAllText(path: Path.Combine(path1: before[index: 0].backupAbsolutePath,
                    path2: "sentinel.txt")));
            List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry> after =
                CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot);
            Assert.AreEqual(expected: 1, actual: after.Count);
            Assert.AreEqual(expected: before[index: 0].backupAbsolutePath, actual: after[index: 0].backupAbsolutePath);
        }

        [Test]
        public void ExcludeFolders_FailureAfterFolderMove_LeavesRecoverableIntentAndMetadata()
        {
            string projectRoot = Path.Combine(path1: _backupRoot, path2: "Project");
            string source = CreateGuardedFolder(projectRoot: projectRoot, content: "original");
            File.WriteAllText(path: source + ".meta", contents: "original metadata");
            string backupRoot = CoreAIWebGlStreamingAssetsGuard.GetBackupRoot(projectRoot: projectRoot);

            Assert.Throws<IOException>(() => CoreAIWebGlStreamingAssetsGuard.ExcludeFolders(
                projectRoot: projectRoot, target: BuildTarget.WebGL,
                (from, to) => throw new IOException(message: "Injected move interruption.")));

            List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry> pending =
                CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot);
            Assert.AreEqual(expected: 1, actual: pending.Count);
            Assert.IsTrue(condition: Directory.Exists(path: pending[index: 0].backupAbsolutePath));
            Assert.AreEqual(expected: "WebGL", actual: pending[index: 0].buildTarget);
            Assert.IsNotEmpty(aString: pending[index: 0].buildId);
            Assert.AreEqual(expected: "original metadata", actual: File.ReadAllText(path: source + ".meta"));

            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot,
                refreshAssetDatabase: false, target: BuildTarget.WebGL);
            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot,
                refreshAssetDatabase: false, target: BuildTarget.WebGL);

            Assert.AreEqual(expected: "original",
                actual: File.ReadAllText(path: Path.Combine(path1: source, path2: "sentinel.txt")));
            Assert.AreEqual(expected: "original metadata", actual: File.ReadAllText(path: source + ".meta"));
            Assert.IsFalse(
                condition: File.Exists(path: CoreAIWebGlStreamingAssetsGuard.GetManifestPath(backupRoot: backupRoot)));
        }

        [Test]
        public void Restore_MetadataConflict_RetriesMetadataAfterFolderHasReturned()
        {
            string projectRoot = Path.Combine(path1: _backupRoot, path2: "Project");
            string source = CreateGuardedFolder(projectRoot: projectRoot, content: "original");
            File.WriteAllText(path: source + ".meta", contents: "original metadata");
            string backupRoot = CoreAIWebGlStreamingAssetsGuard.GetBackupRoot(projectRoot: projectRoot);
            CoreAIWebGlStreamingAssetsGuard.ExcludeFolders(projectRoot: projectRoot, target: BuildTarget.WebGL);
            File.WriteAllText(path: source + ".meta", contents: "replacement metadata");

            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot,
                refreshAssetDatabase: false, target: BuildTarget.WebGL);
            List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry> pending =
                CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot);
            Assert.AreEqual(expected: 1, actual: pending.Count);
            Assert.IsFalse(condition: Directory.Exists(path: pending[index: 0].backupAbsolutePath));
            Assert.AreEqual(expected: "original metadata",
                actual: File.ReadAllText(path: pending[index: 0].backupAbsolutePath + ".meta"));
            Assert.AreEqual(expected: "replacement metadata", actual: File.ReadAllText(path: source + ".meta"));

            File.Delete(path: source + ".meta");
            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot,
                refreshAssetDatabase: false, target: BuildTarget.WebGL);
            Assert.AreEqual(expected: "original metadata", actual: File.ReadAllText(path: source + ".meta"));
            Assert.AreEqual(expected: 0,
                actual: CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot).Count);
        }

        [Test]
        public void Restore_DifferentBuildTarget_DoesNotConsumeWebGlJournal()
        {
            string projectRoot = Path.Combine(path1: _backupRoot, path2: "Project");
            string source = CreateGuardedFolder(projectRoot: projectRoot, content: "original");
            string backupRoot = CoreAIWebGlStreamingAssetsGuard.GetBackupRoot(projectRoot: projectRoot);
            CoreAIWebGlStreamingAssetsGuard.ExcludeFolders(projectRoot: projectRoot, target: BuildTarget.WebGL);

            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(
                backupRoot: backupRoot, projectRoot: projectRoot, refreshAssetDatabase: false,
                target: BuildTarget.StandaloneWindows64);

            Assert.IsFalse(condition: Directory.Exists(path: source));
            Assert.AreEqual(expected: 1,
                actual: CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot).Count);
            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot,
                refreshAssetDatabase: false, target: BuildTarget.WebGL);
            Assert.AreEqual(expected: "original",
                actual: File.ReadAllText(path: Path.Combine(path1: source, path2: "sentinel.txt")));
        }

        [Test]
        public void Restore_AnEmptiedParkedFolder_GivesWayToTheOneTheBuildPutBack()
        {
            string projectRoot = Path.Combine(path1: _backupRoot, path2: "Project");
            string source = CreateGuardedFolder(projectRoot: projectRoot, content: "original");
            File.WriteAllText(path: source + ".meta", contents: "guid: 1");
            // WHY: LLMUnity's build step empties LlamaLib before the guard parks it, then puts the files back.
            File.Delete(path: Path.Combine(path1: source, path2: "sentinel.txt"));
            Directory.CreateDirectory(path: Path.Combine(path1: source, path2: "win-x64"));
            string backupRoot = CoreAIWebGlStreamingAssetsGuard.GetBackupRoot(projectRoot: projectRoot);
            CoreAIWebGlStreamingAssetsGuard.ExcludeFolders(projectRoot: projectRoot, target: BuildTarget.WebGL);
            string parked = CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot)[index: 0]
                .backupAbsolutePath;
            Directory.CreateDirectory(path: source);
            File.WriteAllText(path: Path.Combine(path1: source, path2: "sentinel.txt"), contents: "put back");
            File.WriteAllText(path: source + ".meta", contents: "guid: 1");

            CoreAIWebGlStreamingAssetsGuard.RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot,
                refreshAssetDatabase: false, target: BuildTarget.WebGL);

            Assert.AreEqual(expected: "put back",
                actual: File.ReadAllText(path: Path.Combine(path1: source, path2: "sentinel.txt")));
            Assert.AreEqual(expected: "guid: 1", actual: File.ReadAllText(path: source + ".meta"));
            Assert.IsFalse(condition: Directory.Exists(path: parked));
            Assert.AreEqual(expected: 0,
                actual: CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: backupRoot).Count,
                message: "nothing is left for the next build to stop on");
        }

        private static string CreateGuardedFolder(string projectRoot, string content)
        {
            string source = Path.Combine(path1: projectRoot, path2: "Assets", path3: "StreamingAssets",
                path4: "LlamaLib");
            Directory.CreateDirectory(path: source);
            File.WriteAllText(path: Path.Combine(path1: source, path2: "sentinel.txt"), contents: content);
            return source;
        }

        [Test]
        public void Manifest_IsPersistedInsideTheBackupRoot()
        {
            CoreAIWebGlStreamingAssetsGuard.WriteManifestFile(backupRoot: _backupRoot, entries: NewEntries());

            string manifestPath = CoreAIWebGlStreamingAssetsGuard.GetManifestPath(backupRoot: _backupRoot);

            Assert.AreEqual(expected: _backupRoot, actual: Path.GetDirectoryName(path: manifestPath),
                message: "The manifest must live next to the backed-up folders so it survives an editor restart.");
            FileAssert.Exists(actual: manifestPath);
        }

        [Test]
        public void Manifest_RoundTrips_SourceAndBackupPaths()
        {
            CoreAIWebGlStreamingAssetsGuard.WriteManifestFile(backupRoot: _backupRoot, entries: NewEntries());

            List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry> read =
                CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: _backupRoot);

            Assert.AreEqual(expected: 2, actual: read.Count);
            Assert.AreEqual(expected: Path.Combine(path1: "Assets", path2: "StreamingAssets", path3: "LlamaLib"),
                actual: read[index: 0].sourceAbsolutePath);
            Assert.AreEqual(expected: Path.Combine(path1: _backupRoot, path2: "LlamaLib"),
                actual: read[index: 0].backupAbsolutePath);
            Assert.AreEqual(expected: Path.Combine(path1: "Assets", path2: "StreamingAssets", path3: "LLMUnity"),
                actual: read[index: 1].sourceAbsolutePath);
        }

        [Test]
        public void Manifest_RewrittenAfterEachMove_KeepsOnlyTheLatestSet()
        {
            CoreAIWebGlStreamingAssetsGuard.WriteManifestFile(backupRoot: _backupRoot, entries: NewEntries());
            CoreAIWebGlStreamingAssetsGuard.WriteManifestFile(
                backupRoot: _backupRoot,
                entries: new List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry>());

            Assert.AreEqual(expected: 0,
                actual: CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: _backupRoot).Count);
        }

        [Test]
        public void ReadManifestFile_WhenMissing_ReturnsEmptyInsteadOfThrowing()
        {
            Assert.AreEqual(expected: 0,
                actual: CoreAIWebGlStreamingAssetsGuard.ReadManifestFile(backupRoot: _backupRoot).Count);
        }

        [Test]
        public void ParseManifest_MalformedPayload_ReturnsEmptyList()
        {
            LogAssert.ignoreFailingMessages = true;
            try
            {
                Assert.AreEqual(expected: 0,
                    actual: CoreAIWebGlStreamingAssetsGuard.ParseManifest(json: "not json at all").Count);
                Assert.AreEqual(expected: 0, actual: CoreAIWebGlStreamingAssetsGuard.ParseManifest(json: "{}").Count);
                Assert.AreEqual(expected: 0, actual: CoreAIWebGlStreamingAssetsGuard.ParseManifest(json: "").Count);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [TestCase(arg1: "LlamaLib", arg2: true)]
        [TestCase(arg1: "llamalib-win-cuda", arg2: true)]
        [TestCase(arg1: "LLMUnity", arg2: true)]
        [TestCase(arg1: "LLMUnityBuild", arg2: true)]
        [TestCase(arg1: "MyGameData", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        [TestCase(arg1: null, arg2: false)]
        public void ShouldGuardFolder_MatchesOnlyLlmFolders(string folderName, bool expected)
        {
            Assert.AreEqual(expected: expected,
                actual: CoreAIWebGlStreamingAssetsGuard.ShouldGuardFolder(folderName: folderName));
        }

        [TestCase(arg1: BuildTarget.StandaloneWindows64, arg2: true)]
        [TestCase(arg1: BuildTarget.StandaloneOSX, arg2: true)]
        [TestCase(arg1: BuildTarget.StandaloneLinux64, arg2: true)]
        [TestCase(arg1: BuildTarget.Android, arg2: true)]
        [TestCase(arg1: BuildTarget.iOS, arg2: true)]
        [TestCase(arg1: BuildTarget.WebGL, arg2: false)]
        public void LocalModelBuildTargetSupport_MatchesNativeLibraryTargets(BuildTarget target, bool expected)
        {
            Assert.AreEqual(expected: expected,
                actual: CoreAIWebGlStreamingAssetsGuard.IsLocalModelBuildTargetSupported(target: target));
        }

#if COREAI_HAS_LLMUNITY
        [Test]
        public void UnsupportedComposition_RemovesLlmUnityComponentsFromStagedSceneRoots()
        {
            GameObject root = new(name: "CoreAI_LLMUnity_Strip_Test");
            try
            {
                root.AddComponent<LLMUnity.LLM>();
                root.AddComponent<LLMUnity.LLMAgent>();
                CoreAiWebGlLlmUnitySceneGuard nonLlmComponent =
                    root.AddComponent<CoreAiWebGlLlmUnitySceneGuard>();

                int removed = CoreAIWebGlStreamingAssetsGuard.RemoveLlmUnityComponentsForTarget(
                    target: BuildTarget.WebGL,
                    roots: new[] { root });

                Assert.AreEqual(expected: 2, actual: removed);
                Assert.IsNull(anObject: root.GetComponent<LLMUnity.LLM>());
                Assert.IsNull(anObject: root.GetComponent<LLMUnity.LLMAgent>());
                Assert.AreSame(expected: nonLlmComponent, actual: root.GetComponent<CoreAiWebGlLlmUnitySceneGuard>(),
                    message: "Scene staging must preserve non-LLMUnity components on the same GameObject.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: root);
            }
        }

        [Test]
        public void SupportedComposition_DoesNotRemoveLlmUnityComponents()
        {
            GameObject root = new(name: "CoreAI_LLMUnity_Supported_Target_Test");
            try
            {
                LLMUnity.LLM llm = root.AddComponent<LLMUnity.LLM>();
                LLMUnity.LLMAgent agent = root.AddComponent<LLMUnity.LLMAgent>();

                int removed = CoreAIWebGlStreamingAssetsGuard.RemoveLlmUnityComponentsForTarget(
                    target: BuildTarget.StandaloneWindows64,
                    roots: new[] { root });

                Assert.AreEqual(expected: 0, actual: removed);
                Assert.AreSame(expected: llm, actual: root.GetComponent<LLMUnity.LLM>());
                Assert.AreSame(expected: agent, actual: root.GetComponent<LLMUnity.LLMAgent>());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: root);
            }
        }

        [Test]
        public void UnsupportedRuntimeGuard_DisablesOnlyLlmUnityBehaviours()
        {
            GameObject root = new(name: "CoreAI_LLMUnity_Runtime_Guard_Test");
            root.SetActive(value: false);
            try
            {
                LLMUnity.LLM llm = root.AddComponent<LLMUnity.LLM>();
                LLMUnity.LLMAgent agent = root.AddComponent<LLMUnity.LLMAgent>();
                CoreAILifetimeScope nonLlmComponent = root.AddComponent<CoreAILifetimeScope>();

                int disabled = CoreAiWebGlLlmUnitySceneGuard.DisableLlmUnityBehaviours(
                    behaviours: new MonoBehaviour[] { llm, agent, nonLlmComponent });

                Assert.AreEqual(expected: 2, actual: disabled);
                Assert.IsFalse(condition: llm.enabled);
                Assert.IsFalse(condition: agent.enabled);
                Assert.IsTrue(condition: nonLlmComponent.enabled,
                    message: "Runtime containment must not disable unrelated behaviours on the same host.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: root);
            }
        }

        [Test]
        public void UnsupportedBuild_DisablesAndVerifiesInitializerOnlyInReportedStagingRoot()
        {
            string sourcePath = typeof(LLMUnity.LLM).Assembly.Location;
            string stagingRoot = Path.Combine(_backupRoot, "Temp", "StagingArea", "Data", "Managed");
            Directory.CreateDirectory(path: stagingRoot);
            string stagedPath = Path.Combine(path1: stagingRoot, path2: "undream.llmunity.Runtime.dll");
            File.Copy(sourceFileName: sourcePath, destFileName: stagedPath, overwrite: true);
            ShapeEditorAssemblyAsPlayerInitializer(assemblyPath: stagedPath);

            int patched = CoreAIWebGlStreamingAssetsGuard.DisableLlmUnityRuntimeForUnsupportedBuild(
                target: BuildTarget.WebGL,
                reportedPaths: new[] { stagedPath },
                projectRoot: _backupRoot);

            Assert.AreEqual(expected: 1, actual: patched);
            Assert.IsTrue(
                condition: CoreAIWebGlStreamingAssetsGuard.IsLlmUnityRuntimeInitializerDisabled(
                    assemblyPath: stagedPath));
            Assert.AreEqual(expected: 1,
                actual: CoreAIWebGlStreamingAssetsGuard.DisableLlmUnityRuntimeForUnsupportedBuild(
                    target: BuildTarget.WebGL,
                    reportedPaths: new[] { stagedPath },
                    projectRoot: _backupRoot));
            Assert.IsTrue(
                condition: CoreAIWebGlStreamingAssetsGuard.IsLlmUnityRuntimeInitializerDisabled(
                    assemblyPath: stagedPath));
        }

        [Test]
        public void UnsupportedBuild_EditorInitializerShapeFailsClosedWithoutMutation()
        {
            string sourcePath = typeof(LLMUnity.LLM).Assembly.Location;
            string stagingRoot = Path.Combine(_backupRoot, "Temp", "StagingArea", "Data", "Managed");
            Directory.CreateDirectory(path: stagingRoot);
            string stagedPath = Path.Combine(path1: stagingRoot, path2: "undream.llmunity.Runtime.dll");
            File.Copy(sourceFileName: sourcePath, destFileName: stagedPath, overwrite: true);
            byte[] before = File.ReadAllBytes(path: stagedPath);

            Assert.Throws<MissingMethodException>(() =>
                CoreAIWebGlStreamingAssetsGuard.DisableLlmUnityRuntimeForUnsupportedBuild(
                    target: BuildTarget.WebGL,
                    reportedPaths: new[] { stagedPath },
                    projectRoot: _backupRoot));

            CollectionAssert.AreEqual(expected: before, actual: File.ReadAllBytes(path: stagedPath),
                message: "The async Editor initializer must not be rewritten as a void player initializer.");
        }

        [Test]
        public void UnsupportedBuild_WhenReportedStagedAssemblyIsMissing_FailsClosed()
        {
            BuildFailedException error = Assert.Throws<BuildFailedException>(() =>
                CoreAIWebGlStreamingAssetsGuard.DisableLlmUnityRuntimeForUnsupportedBuild(
                    target: BuildTarget.WebGL,
                    reportedPaths: Array.Empty<string>(),
                    projectRoot: _backupRoot));

            StringAssert.Contains(expected: "no staged undream.llmunity.Runtime.dll", actual: error.Message);
        }

        [TestCase(arg: "Assets/ThirdParty")]
        [TestCase(arg: "Packages/ai.undream.llm/Runtime")]
        [TestCase(arg: "Library/PackageCache/ai.undream.llm@source/Runtime")]
        [TestCase(arg: "Library/ScriptAssemblies")]
        [TestCase(arg: "Library/Bee/PlayerScriptAssemblies")]
        [TestCase(arg: "Library/Bee/artifacts/2000b0aE.dag")]
        [TestCase(arg: "Library/Bee/artifacts/WebGL/ManagedStripped")]
        public void UnsupportedBuild_RejectsReportedSourceEditorPackageAndCacheAssemblies(string relativeDirectory)
        {
            string sourcePath = typeof(LLMUnity.LLM).Assembly.Location;
            string rejectedDirectory = Path.Combine(
                path1: _backupRoot,
                path2: relativeDirectory.Replace(oldChar: '/', newChar: Path.DirectorySeparatorChar));
            Directory.CreateDirectory(path: rejectedDirectory);
            string rejectedPath = Path.Combine(path1: rejectedDirectory, path2: "undream.llmunity.Runtime.dll");
            File.Copy(sourceFileName: sourcePath, destFileName: rejectedPath, overwrite: true);
            byte[] before = File.ReadAllBytes(path: rejectedPath);

            Assert.Throws<BuildFailedException>(() =>
                CoreAIWebGlStreamingAssetsGuard.DisableLlmUnityRuntimeForUnsupportedBuild(
                    target: BuildTarget.WebGL,
                    reportedPaths: new[] { rejectedPath },
                    projectRoot: _backupRoot));

            CollectionAssert.AreEqual(expected: before, actual: File.ReadAllBytes(path: rejectedPath),
                message: "A reported source/editor/package/cache assembly must never be rewritten.");
        }

        [Test]
        public void SupportedBuild_DoesNotPatchReportedStagedAssembly()
        {
            string sourcePath = typeof(LLMUnity.LLM).Assembly.Location;
            string stagingRoot = Path.Combine(_backupRoot, "Temp", "StagingArea", "Data", "Managed");
            Directory.CreateDirectory(path: stagingRoot);
            string stagedPath = Path.Combine(path1: stagingRoot, path2: "undream.llmunity.Runtime.dll");
            File.Copy(sourceFileName: sourcePath, destFileName: stagedPath, overwrite: true);
            byte[] before = File.ReadAllBytes(path: stagedPath);

            int patched = CoreAIWebGlStreamingAssetsGuard.DisableLlmUnityRuntimeForUnsupportedBuild(
                target: BuildTarget.StandaloneWindows64,
                reportedPaths: new[] { stagedPath },
                projectRoot: _backupRoot);

            Assert.AreEqual(expected: 0, actual: patched);
            CollectionAssert.AreEqual(expected: before, actual: File.ReadAllBytes(path: stagedPath));
        }
#endif

#if COREAI_HAS_LLMUNITY
        private static void ShapeEditorAssemblyAsPlayerInitializer(string assemblyPath)
        {
            Assembly cecilAssembly = ResolveCecilAssembly();
            Type assemblyDefinitionType =
                cecilAssembly.GetType(name: "Mono.Cecil.AssemblyDefinition", throwOnError: true);
            MethodInfo readAssembly = assemblyDefinitionType.GetMethod(
                name: "ReadAssembly",
                bindingAttr: BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(string) },
                modifiers: null) ?? throw new MissingMethodException(className: assemblyDefinitionType.FullName,
                methodName: "ReadAssembly(string)");
            object definition = readAssembly.Invoke(obj: null,
                parameters: new object[] { Path.GetFullPath(path: assemblyPath) });
            string temporaryPath = assemblyPath + ".player-fixture";
            try
            {
                object module = GetRequiredProperty(target: definition, propertyName: "MainModule");
                IEnumerable types = (IEnumerable)GetRequiredProperty(target: module, propertyName: "Types");
                object editorInitializer = null;
                object commonInitializer = null;
                foreach (object type in types)
                {
                    string fullName = GetRequiredProperty(target: type, propertyName: "FullName") as string;
                    if (!string.Equals(a: fullName, b: "LLMUnity.LLMUnitySetup",
                            comparisonType: StringComparison.Ordinal)) continue;

                    IEnumerable methods = (IEnumerable)GetRequiredProperty(target: type, propertyName: "Methods");
                    foreach (object method in methods)
                    {
                        string name = GetRequiredProperty(target: method, propertyName: "Name") as string;
                        object returnType = GetRequiredProperty(target: method, propertyName: "ReturnType");
                        string returnTypeName =
                            GetRequiredProperty(target: returnType, propertyName: "FullName") as string;
                        if (string.Equals(a: name, b: "InitializeOnLoad", comparisonType: StringComparison.Ordinal)
                            && string.Equals(a: returnTypeName, b: "System.Threading.Tasks.Task",
                                comparisonType: StringComparison.Ordinal))
                            editorInitializer = method;
                        else if (string.Equals(a: name, b: "InitializeOnLoadCommon",
                                     comparisonType: StringComparison.Ordinal)
                                 && string.Equals(a: returnTypeName, b: "System.Void",
                                     comparisonType: StringComparison.Ordinal))
                            commonInitializer = method;
                    }
                }

                Assert.IsNotNull(anObject: editorInitializer,
                    message: "The source fixture must expose the current async Editor initializer.");
                Assert.IsNotNull(anObject: commonInitializer,
                    message: "The source fixture must expose a void player-shaped initializer body.");
                SetRequiredProperty(target: editorInitializer, propertyName: "Name",
                    value: "InitializeOnLoadEditorOnly");
                SetRequiredProperty(target: commonInitializer, propertyName: "Name", value: "InitializeOnLoad");

                MethodInfo write = assemblyDefinitionType.GetMethod(
                    name: "Write",
                    bindingAttr: BindingFlags.Public | BindingFlags.Instance,
                    binder: null,
                    types: new[] { typeof(string) },
                    modifiers: null) ?? throw new MissingMethodException(className: assemblyDefinitionType.FullName,
                    methodName: "Write(string)");
                write.Invoke(obj: definition, parameters: new object[] { temporaryPath });
            }
            finally
            {
                if (definition is IDisposable disposable) disposable.Dispose();
            }

            try
            {
                File.Copy(sourceFileName: temporaryPath, destFileName: assemblyPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(path: temporaryPath)) File.Delete(path: temporaryPath);
            }
        }

        private static Assembly ResolveCecilAssembly()
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            foreach (Assembly assembly in loaded)
                if (string.Equals(a: assembly.GetName().Name, b: "Unity.Cecil",
                        comparisonType: StringComparison.Ordinal))
                    return assembly;

            return Assembly.Load(assemblyString: "Unity.Cecil");
        }

        private static object GetRequiredProperty(object target, string propertyName)
        {
            PropertyInfo property = target.GetType().GetProperty(
                                        name: propertyName,
                                        bindingAttr: BindingFlags.Public | BindingFlags.Instance)
                                    ?? throw new MissingMemberException(className: target.GetType().FullName,
                                        memberName: propertyName);
            return property.GetValue(obj: target);
        }

        private static void SetRequiredProperty(object target, string propertyName, object value)
        {
            PropertyInfo property = target.GetType().GetProperty(
                                        name: propertyName,
                                        bindingAttr: BindingFlags.Public | BindingFlags.Instance)
                                    ?? throw new MissingMemberException(className: target.GetType().FullName,
                                        memberName: propertyName);
            property.SetValue(obj: target, value: value);
        }
#endif

        private List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry> NewEntries()
        {
            return new List<CoreAIWebGlStreamingAssetsGuard.MovedFolderEntry>
            {
                new()
                {
                    sourceAbsolutePath = Path.Combine(path1: "Assets", path2: "StreamingAssets", path3: "LlamaLib"),
                    backupAbsolutePath = Path.Combine(path1: _backupRoot, path2: "LlamaLib")
                },
                new()
                {
                    sourceAbsolutePath = Path.Combine(path1: "Assets", path2: "StreamingAssets", path3: "LLMUnity"),
                    backupAbsolutePath = Path.Combine(path1: _backupRoot, path2: "LLMUnity")
                }
            };
        }
    }

    /// <summary>
    /// EditMode coverage for the deterministic G11 WebGL build request and its guarded output cleanup.
    /// </summary>
    [TestFixture]
    public sealed class CoreAIG11WebGlBuildEditModeTests
    {
        private string _projectRoot;

        [SetUp]
        public void SetUp()
        {
            _projectRoot = Path.Combine(
                path1: Path.GetTempPath(), path2: "CoreAiG11WebGlBuildTests_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _projectRoot);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _projectRoot)) Directory.Delete(path: _projectRoot, recursive: true);
        }

        [Test]
        public void FrozenScenes_HaveTheRequiredOrderAndCannotBeMutatedByCaller()
        {
            string[] expected =
            {
                "Assets/CoreAI.Demos/BlockWorld/BlockWorld.unity",
                "Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity",
                "Assets/CoreAI.Demos/GameplayServices/GameplayServicesDemo.unity",
                "Assets/CoreAI.Demos/Hub/CoreAiHubDemo.unity",
                "Assets/CoreAI.Demos/LiveMechanics/LiveMechanicsDemo.unity",
                "Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity",
                "Assets/CoreAI.Demos/LiveMechanicsMods/WaveAutoBattlerModsDemo.unity",
                "Assets/CoreAI.Demos/LuaMods/LuaModsDemo.unity",
                "Assets/CoreAI.Demos/MiniRpg/MiniRpgModsDemo.unity",
                "Assets/CoreAI.Demos/ModdableUnits/ModdableUnitsDemo.unity",
                "Assets/CoreAI.Demos/MultiplayerFoundation/MultiplayerFoundationDemo.unity",
                "Assets/CoreAI.Demos/OnlineAuthority/OnlineAuthorityDemo.unity",
                "Assets/CoreAI.Demos/ProceduralMaterials/ProceduralMaterialsShowcase.unity",
                "Assets/CoreAI.Demos/QwenDemo/QwenGenieDemo.unity",
                "Assets/CoreAI.Demos/QwenDemo/QwenSpellcraftDemo.unity",
                "Assets/CoreAI.Demos/Skills/SkillsDemo.unity",
                "Assets/CoreAI.Demos/WorldCommands/WorldCommandsDemo.unity",
                "Assets/CoreAiUnity/Scenes/CoreAiChatDemo.unity"
            };
            string[] firstRead = CoreAIG11WebGlBuild.GetFrozenScenePaths();

            CollectionAssert.AreEqual(expected: expected, actual: firstRead);
            firstRead[0] = "mutated";
            CollectionAssert.AreEqual(expected: expected, actual: CoreAIG11WebGlBuild.GetFrozenScenePaths());
        }

        [Test]
        public void FastProfile_DefaultsToBlockWorldOnly()
        {
            string[] expected = { "Assets/CoreAI.Demos/BlockWorld/BlockWorld.unity" };
            CollectionAssert.AreEqual(expected: expected,
                actual: CoreAIWebGlBuildProfiles.ResolveFastScenes(spec: null));
            CollectionAssert.AreEqual(expected: expected,
                actual: CoreAIWebGlBuildProfiles.ResolveFastScenes(spec: " , ; "));
        }

        [Test]
        public void FastProfile_UsesOnlyTheRequestedScenesInOrder()
        {
            string skills = "Assets/CoreAI.Demos/Skills/SkillsDemo.unity";
            string[] expected = { skills, "Assets/CoreAI.Demos/BlockWorld/BlockWorld.unity" };
            CollectionAssert.AreEqual(expected: expected,
                actual: CoreAIWebGlBuildProfiles.ResolveFastScenes(spec: $" SkillsDemo; blockworld, {skills} "));
            Assert.Throws<BuildFailedException>(() => CoreAIWebGlBuildProfiles.ResolveFastScenes(spec: "NoSuchScene"));
        }

        [Test]
        public void Profiles_PrependTheImportedWarmupSceneForTheFirstGameOnly()
        {
            string[] fast = CoreAIWebGlBuildProfiles.ResolveFastScenes(spec: null);
            string[] final = CoreAIG11WebGlBuild.GetFrozenScenePaths();
            const string bootstrap = "Assets/CoreAI.Demos/BlockWorld/BlockWorld.Warmup.unity";
            string[] fastWithWarmup = CoreAIWebGlBuildProfiles.WithStartupShaderWarmup(scenes: fast);
            string[] finalWithWarmup = CoreAIWebGlBuildProfiles.WithStartupShaderWarmup(scenes: final);
            CollectionAssert.AreEqual(expected: new[] { bootstrap, fast[0] }, actual: fastWithWarmup);
            Assert.AreEqual(expected: final.Length + 1, actual: finalWithWarmup.Length);
            Assert.AreEqual(expected: bootstrap, actual: finalWithWarmup[0]);
            for (int index = 0; index < final.Length; index++)
                Assert.AreEqual(expected: final[index], actual: finalWithWarmup[index + 1]);
            Assert.AreSame(expected: fastWithWarmup,
                actual: CoreAIWebGlBuildProfiles.WithStartupShaderWarmup(scenes: fastWithWarmup));

            string[] other = { "Assets/CoreAI.Demos/Skills/SkillsDemo.unity", fast[0] };
            Assert.AreSame(expected: other, actual: CoreAIWebGlBuildProfiles.WithStartupShaderWarmup(scenes: other));

            Scene startup = EditorSceneManager.OpenScene(scenePath: bootstrap, mode: OpenSceneMode.Additive);
            try
            {
                Assert.AreEqual(expected: 0, actual: startup.rootCount);
            }
            finally
            {
                EditorSceneManager.CloseScene(scene: startup, removeScene: true);
            }
        }

        [Test]
        public void BuildOptions_AreExplicitReleaseWebGlSettings()
        {
            string outputPath = CoreAIG11WebGlBuild.GetOutputPath(projectRoot: _projectRoot);
            BuildPlayerOptions options = CoreAIG11WebGlBuild.CreateBuildPlayerOptions(outputPath: outputPath);

            Assert.AreEqual(expected: outputPath, actual: options.locationPathName);
            Assert.AreEqual(expected: BuildTarget.WebGL, actual: options.target);
            Assert.AreEqual(expected: BuildTargetGroup.WebGL, actual: options.targetGroup);
            Assert.AreEqual(expected: BuildOptions.CleanBuildCache | BuildOptions.StrictMode, actual: options.options);
            CollectionAssert.AreEqual(expected: CoreAIG11WebGlBuild.GetFrozenScenePaths(), actual: options.scenes);
        }

        [Test]
        public void ExcludeScenes_BlankSpecKeepsTheFrozenSetAndNamesRemoveOnlyThoseScenes()
        {
            string[] frozen = CoreAIG11WebGlBuild.GetFrozenScenePaths();

            CollectionAssert.AreEqual(expected: frozen,
                actual: CoreAIG11WebGlBuild.ExcludeScenes(scenes: frozen, exclusionSpec: null));
            CollectionAssert.AreEqual(expected: frozen,
                actual: CoreAIG11WebGlBuild.ExcludeScenes(scenes: frozen, exclusionSpec: "  "));

            string[] kept = CoreAIG11WebGlBuild.ExcludeScenes(
                scenes: frozen, exclusionSpec: "coreaihubdemo; Assets/CoreAI.Demos/Skills/SkillsDemo.unity");

            Assert.AreEqual(expected: frozen.Length - 2, actual: kept.Length);
            CollectionAssert.DoesNotContain(collection: kept, actual: "Assets/CoreAI.Demos/Hub/CoreAiHubDemo.unity");
            CollectionAssert.DoesNotContain(collection: kept, actual: "Assets/CoreAI.Demos/Skills/SkillsDemo.unity");
            Assert.Throws<BuildFailedException>(() =>
                CoreAIG11WebGlBuild.ExcludeScenes(scenes: frozen, exclusionSpec: "NoSuchScene"));
        }

        [Test]
        public void PrepareOutputDirectory_RemovesStaleFilesAndRejectsOtherPaths()
        {
            string outputPath = CoreAIG11WebGlBuild.GetOutputPath(projectRoot: _projectRoot);
            Directory.CreateDirectory(path: outputPath);
            string stalePath = Path.Combine(path1: outputPath, path2: "stale.txt");
            File.WriteAllText(path: stalePath, contents: "stale");

            CoreAIG11WebGlBuild.PrepareOutputDirectory(projectRoot: _projectRoot, outputPath: outputPath);

            DirectoryAssert.Exists(actual: outputPath);
            FileAssert.DoesNotExist(actual: stalePath);
            Assert.Throws<BuildFailedException>(() => CoreAIG11WebGlBuild.PrepareOutputDirectory(
                projectRoot: _projectRoot,
                outputPath: Path.Combine(path1: _projectRoot, path2: "outside")));
        }
    }
}
