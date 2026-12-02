using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Editor
{
    /// <summary>
    /// Temporarily excludes heavy LLMUnity-related StreamingAssets folders from WebGL builds,
    /// then restores them after build completion.
    /// </summary>
    /// <remarks>
    /// <see cref="callbackOrder"/> must run <b>after</b> LLMUnity's <c>LLMBuildProcessor</c> (default ~0),
    /// which calls <c>Directory.GetDirectories</c> on <c>StreamingAssets/LlamaLib*</c>. If we move those
    /// folders first, WebGL preprocess fails with <see cref="DirectoryNotFoundException"/>.
    /// </remarks>
    internal sealed class CoreAIWebGlStreamingAssetsGuard : IPreprocessBuildWithReport, IPostprocessBuildWithReport,
        IProcessSceneWithReport, IPostBuildPlayerScriptDLLs
    {
        private const string SessionStateKey = "CoreAI.WebGlStreamingAssetsGuard.Manifest";
        private const string LlmUnityAssemblyName = "undream.llmunity.Runtime";
        private const string LlmUnityAssemblyFileName = LlmUnityAssemblyName + ".dll";
        private const string LlmUnitySetupTypeName = "LLMUnity.LLMUnitySetup";
        private const string LlmUnityInitializerMethodName = "InitializeOnLoad";

        /// <summary>File name of the on-disk restore manifest, stored inside the backup root itself.</summary>
        internal const string ManifestFileName = "manifest.json";

        /// <summary>
        /// Late preprocess: after undream/LLMUnity (and similar) have consumed StreamingAssets.
        /// </summary>
        private const int LateBuildCallbackOrder = 100_000;

        // Common folder prefixes produced by local LLM/LLMUnity setups.
        private static readonly string[] GuardedFolderPrefixes =
        {
            "LlamaLib",
            "LLMUnity",
            "LLMUnityBuild"
        };

        public int callbackOrder => LateBuildCallbackOrder;

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            // WHY: a build that crashed or was cancelled never reaches OnPostprocessBuild, so the moved
            // folders survive only as a manifest. Restore on domain load and, as a second net, when the
            // editor is closing — otherwise the next Library wipe deletes the user's native binaries.
            // WHY not in an asset import worker: workers load this editor code too, and their domain load put the
            // folders back while the editor that moved them was still building (build 71 copied LlamaLib that way).
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            EditorApplication.quitting -= RestoreOnEditorQuitting;
            EditorApplication.quitting += RestoreOnEditorQuitting;

            if (BuildPipeline.isBuildingPlayer) return;

            RestoreMovedFoldersIfAny(refreshAssetDatabase: true);
        }

        private static void RestoreOnEditorQuitting()
        {
            // WHY: no AssetDatabase.Refresh during shutdown — the folders only need to be back on disk.
            RestoreMovedFoldersIfAny(refreshAssetDatabase: false);
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.WebGL) return;

            try
            {
                string projectRoot = Directory.GetParent(path: Application.dataPath)?.FullName ?? string.Empty;
                int newlyMoved = ExcludeFolders(projectRoot: projectRoot, target: report.summary.platform);
                if (newlyMoved > 0)
                {
                    AssetDatabase.Refresh();
                    CoreAIEditorLog.Log(
                        message:
                        $"WebGL build: temporarily excluded {newlyMoved} StreamingAssets folder(s) from build output.");
                }
            }
            catch (Exception ex)
            {
                CoreAIEditorLog.LogWarning(
                    message:
                    $"StreamingAssets guard: excluding folders failed ({ex.Message}); restoring what was moved.");
                RestoreMovedFoldersIfAny(refreshAssetDatabase: true);
                throw;
            }
        }

        internal static int ExcludeFolders(string projectRoot, BuildTarget target,
            Action<string, string> afterFolderMove = null)
        {
            if (target != BuildTarget.WebGL) return 0;

            string backupRoot = GetBackupRoot(projectRoot: projectRoot);
            RestoreMovedFolders(backupRoot: backupRoot, projectRoot: projectRoot, refreshAssetDatabase: false,
                target: target);
            List<MovedFolderEntry> moved = LoadManifest(backupRoot: backupRoot);
            if (moved.Count > 0)
                throw new BuildFailedException(
                    message:
                    "StreamingAssets guard has unresolved backups. Resolve the source/backup conflict before building.");

            string streamingAssetsAbsolute =
                Path.Combine(path1: projectRoot, path2: "Assets", path3: "StreamingAssets");
            if (!Directory.Exists(path: streamingAssetsAbsolute)) return 0;

            string generation = Guid.NewGuid().ToString(format: "N");
            string generationRoot = Path.Combine(path1: backupRoot, path2: generation);
            foreach (string sourceAbs in Directory.GetDirectories(path: streamingAssetsAbsolute))
            {
                string folderName = Path.GetFileName(path: sourceAbs);
                if (!ShouldGuardFolder(folderName: folderName)) continue;

                string backupAbs = Path.Combine(path1: generationRoot, path2: folderName);
                Directory.CreateDirectory(path: generationRoot);
                MovedFolderEntry entry = new()
                {
                    sourceAbsolutePath = sourceAbs,
                    backupAbsolutePath = backupAbs,
                    buildTarget = target.ToString(),
                    buildId = generation
                };
                moved.Add(item: entry);
                // WHY: Persist intent before effects so a fault between the folder and metadata moves is recoverable.
                PersistManifest(backupRoot: backupRoot, entries: moved);
                Directory.Move(sourceDirName: sourceAbs, destDirName: backupAbs);
                afterFolderMove?.Invoke(arg1: sourceAbs, arg2: backupAbs);
                MoveMetaIfExists(fromPathWithoutMeta: sourceAbs, toPathWithoutMeta: backupAbs);
            }

            return moved.Count;
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.WebGL) return;

            if (report.summary.result != BuildResult.Succeeded)
                CoreAIEditorLog.LogWarning(
                    message:
                    $"WebGL build finished with result '{report.summary.result}'; restoring excluded StreamingAssets folders.");

            RestoreMovedFoldersIfAny(refreshAssetDatabase: true);
            int removed = RemoveGuardedFoldersFromOutput(outputPath: report.summary.outputPath);
            if (removed > 0)
                CoreAIEditorLog.Log(
                    message:
                    $"WebGL build: removed {removed} local-model folder(s) that reached the output's StreamingAssets.");
        }

        /// <summary>
        /// Deletes the guarded local-model folders (LlamaLib and the like) from a WebGL build output's StreamingAssets;
        /// answers how many it deleted. A browser player cannot load native libraries, so they never belong there.
        /// </summary>
        /// <remarks>
        /// WHY after the build as well as before it: WebGL builds 2 and 12 shipped 3.9 GB of LlamaLib although the
        /// preprocess step had moved the project's folder away; a later step put it back into the output, so the
        /// output itself is cleaned (this runs after the other build postprocessors, <see cref="callbackOrder"/>).
        /// </remarks>
        internal static int RemoveGuardedFoldersFromOutput(string outputPath)
        {
            if (string.IsNullOrEmpty(value: outputPath)) return 0;

            string streamingAssets = Path.Combine(path1: outputPath, path2: "StreamingAssets");
            if (!Directory.Exists(path: streamingAssets)) return 0;

            int removed = 0;
            foreach (string folder in Directory.GetDirectories(path: streamingAssets))
            {
                string name = Path.GetFileName(path: folder);
                foreach (string prefix in GuardedFolderPrefixes)
                    if (name.StartsWith(value: prefix, comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Delete(path: folder, recursive: true);
                        removed++;
                        break;
                    }
            }

            return removed;
        }

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null || IsLocalModelBuildTargetSupported(target: report.summary.platform)) return;

            int removed = RemoveLlmUnityComponentsForTarget(
                target: report.summary.platform,
                roots: scene.GetRootGameObjects());
            if (removed > 0)
                CoreAIEditorLog.Log(
                    message: $"{report.summary.platform} build: excluded {removed} LLMUnity scene component(s).");
        }

        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            if (report == null || IsLocalModelBuildTargetSupported(target: report.summary.platform)) return;

#if COREAI_HAS_LLMUNITY
            List<string> reportedPaths = new();
            foreach (BuildFile file in report.GetFiles())
                if (!string.IsNullOrWhiteSpace(value: file.path))
                    reportedPaths.Add(item: file.path);

            try
            {
                string projectRoot = Directory.GetParent(path: Application.dataPath)?.FullName ?? string.Empty;
                int verifiedAssemblies = DisableLlmUnityRuntimeForUnsupportedBuild(
                    target: report.summary.platform,
                    reportedPaths: reportedPaths,
                    projectRoot: projectRoot);
                CoreAIEditorLog.Log(
                    message: $"{report.summary.platform} build: disabled LLMUnity native runtime initialization " +
                             $"in {verifiedAssemblies} staged player assembly file(s).");
            }
            catch (BuildFailedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new BuildFailedException(
                    message: $"CoreAI could not disable LLMUnity for unsupported target {report.summary.platform}: " +
                             ex.Message);
            }
#endif
        }

        internal static bool IsLocalModelBuildTargetSupported(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                case BuildTarget.StandaloneOSX:
                case BuildTarget.StandaloneLinux64:
                case BuildTarget.Android:
                case BuildTarget.iOS:
                case BuildTarget.VisionOS:
                    return true;
                default:
                    return false;
            }
        }

        internal static int RemoveLlmUnityComponentsForTarget(BuildTarget target, GameObject[] roots)
        {
            return IsLocalModelBuildTargetSupported(target: target) ? 0 : RemoveLlmUnityComponents(roots: roots);
        }

        internal static int RemoveLlmUnityComponents(GameObject[] roots)
        {
            if (roots == null || roots.Length == 0) return 0;

            List<MonoBehaviour> remove = new();
            foreach (GameObject root in roots)
            {
                if (root == null) continue;

                MonoBehaviour[] components = root.GetComponentsInChildren<MonoBehaviour>(includeInactive: true);
                foreach (MonoBehaviour component in components)
                    if (component != null && string.Equals(
                            a: component.GetType().Assembly.GetName().Name,
                            b: LlmUnityAssemblyName,
                            comparisonType: StringComparison.Ordinal))
                        remove.Add(item: component);
            }

            foreach (MonoBehaviour component in remove) UnityEngine.Object.DestroyImmediate(obj: component);

            return remove.Count;
        }

        internal static int DisableLlmUnityRuntimeForUnsupportedBuild(
            BuildTarget target,
            IEnumerable<string> reportedPaths,
            string projectRoot)
        {
            if (IsLocalModelBuildTargetSupported(target: target)) return 0;

            if (string.IsNullOrWhiteSpace(value: projectRoot))
                throw new BuildFailedException(
                    message: "CoreAI could not resolve the project root for LLMUnity staging.");

            string fullProjectRoot = Path.GetFullPath(path: projectRoot);
            HashSet<string> visited = new(comparer: GetPathComparer());
            List<StagedAssembly> stagedAssemblies = new();
            if (reportedPaths != null)
                foreach (string reportedPath in reportedPaths)
                {
                    if (string.IsNullOrWhiteSpace(value: reportedPath) ||
                        !string.Equals(a: Path.GetFileName(path: reportedPath), b: LlmUnityAssemblyFileName,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        continue;

                    string fullPath = Path.GetFullPath(
                        path: Path.IsPathRooted(path: reportedPath)
                            ? reportedPath
                            : Path.Combine(path1: fullProjectRoot, path2: reportedPath));
                    if (!TryGetVerifiedBuildStagingRoot(assemblyPath: fullPath, projectRoot: fullProjectRoot,
                            target: target, stagingRoot: out string stagingRoot) ||
                        !File.Exists(path: fullPath) ||
                        !visited.Add(item: fullPath))
                        continue;

                    stagedAssemblies.Add(item: new StagedAssembly(assemblyPath: fullPath, stagingRoot: stagingRoot));
                }

            if (stagedAssemblies.Count == 0)
                throw new BuildFailedException(
                    message: $"CoreAI found no staged {LlmUnityAssemblyFileName} for unsupported target {target}. " +
                             "The build is stopped because patching an editor, package, source, or cache assembly is unsafe.");

            foreach (StagedAssembly stagedAssembly in stagedAssemblies)
            {
                PatchLlmUnityRuntimeInitializer(assemblyPath: stagedAssembly.AssemblyPath,
                    verifiedBuildStagingRoot: stagedAssembly.StagingRoot);
                if (!IsLlmUnityRuntimeInitializerDisabled(assemblyPath: stagedAssembly.AssemblyPath))
                    throw new BuildFailedException(
                        message:
                        $"CoreAI patched '{stagedAssembly.AssemblyPath}', but the staged initializer did not " +
                        "re-read as a return-only method.");
            }

            return stagedAssemblies.Count;
        }

        private static bool PatchLlmUnityRuntimeInitializer(string assemblyPath, string verifiedBuildStagingRoot)
        {
            if (string.IsNullOrWhiteSpace(value: assemblyPath))
                throw new ArgumentException(message: "A staged LLMUnity assembly path is required.",
                    paramName: nameof(assemblyPath));

            string fullPath = Path.GetFullPath(path: assemblyPath);
            string fullStagingRoot = string.IsNullOrWhiteSpace(value: verifiedBuildStagingRoot)
                ? string.Empty
                : Path.GetFullPath(path: verifiedBuildStagingRoot);
            if (!string.Equals(a: Path.GetFileName(path: fullPath), b: LlmUnityAssemblyFileName,
                    comparisonType: StringComparison.OrdinalIgnoreCase) ||
                !IsPathInside(path: fullPath, root: fullStagingRoot) ||
                !File.Exists(path: fullPath))
                throw new FileNotFoundException(
                    message:
                    "The verified staged LLMUnity player assembly was not found inside the build staging root.",
                    fileName: fullPath);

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
            object definition = readAssembly.Invoke(obj: null, parameters: new object[] { fullPath });
            string temporaryPath = fullPath + ".coreai.tmp";
            bool changed = false;

            try
            {
                object method = FindCecilMethod(
                    definition: definition,
                    typeFullName: LlmUnitySetupTypeName,
                    methodName: LlmUnityInitializerMethodName);
                if (method == null)
                    throw new MissingMethodException(
                        className: LlmUnitySetupTypeName,
                        methodName: LlmUnityInitializerMethodName);

                changed = ReplaceCecilMethodBodyWithReturn(cecilAssembly: cecilAssembly, method: method);
                if (changed)
                {
                    MethodInfo write = assemblyDefinitionType.GetMethod(
                        name: "Write",
                        bindingAttr: BindingFlags.Public | BindingFlags.Instance,
                        binder: null,
                        types: new[] { typeof(string) },
                        modifiers: null) ?? throw new MissingMethodException(className: assemblyDefinitionType.FullName,
                        methodName: "Write(string)");
                    write.Invoke(obj: definition, parameters: new object[] { temporaryPath });
                }
            }
            catch
            {
                if (File.Exists(path: temporaryPath)) File.Delete(path: temporaryPath);

                throw;
            }
            finally
            {
                if (definition is IDisposable disposable) disposable.Dispose();
            }

            try
            {
                if (changed) File.Copy(sourceFileName: temporaryPath, destFileName: fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(path: temporaryPath)) File.Delete(path: temporaryPath);
            }

            if (!IsLlmUnityRuntimeInitializerDisabled(assemblyPath: fullPath))
                throw new InvalidDataException(
                    message: "The staged LLMUnity initializer did not re-read as a return-only method after patching.");

            return changed;
        }

        private static bool TryGetVerifiedBuildStagingRoot(
            string assemblyPath,
            string projectRoot,
            BuildTarget target,
            out string stagingRoot)
        {
            string[] allowedRoots =
            {
                Path.Combine(projectRoot, "Temp", "StagingArea", "Data", "Managed")
            };

            foreach (string allowedRoot in allowedRoots)
            {
                string fullAllowedRoot = Path.GetFullPath(path: allowedRoot);
                if (IsPathInside(path: assemblyPath, root: fullAllowedRoot))
                {
                    stagingRoot = fullAllowedRoot;
                    return true;
                }
            }

            stagingRoot = string.Empty;
            return false;
        }

        private static bool IsPathInside(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(value: path) || string.IsNullOrWhiteSpace(value: root)) return false;

            string fullPath = Path.GetFullPath(path: path);
            string fullRoot = Path.GetFullPath(path: root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = fullRoot + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(value: prefix, comparisonType: GetPathComparison());
        }

        private static StringComparer GetPathComparer()
        {
            return Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
        }

        private static StringComparison GetPathComparison()
        {
            return Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        }

        internal static bool IsLlmUnityRuntimeInitializerDisabled(string assemblyPath)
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
            try
            {
                object method = FindCecilMethod(
                    definition: definition,
                    typeFullName: LlmUnitySetupTypeName,
                    methodName: LlmUnityInitializerMethodName);
                return method != null && CecilMethodBodyIsReturnOnly(method: method);
            }
            finally
            {
                if (definition is IDisposable disposable) disposable.Dispose();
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

        private static object FindCecilMethod(object definition, string typeFullName, string methodName)
        {
            object module = GetRequiredProperty(instance: definition, propertyName: "MainModule");
            IEnumerable types = (IEnumerable)GetRequiredProperty(instance: module, propertyName: "Types");
            foreach (object type in types)
            {
                string fullName = GetRequiredProperty(instance: type, propertyName: "FullName") as string;
                if (!string.Equals(a: fullName, b: typeFullName, comparisonType: StringComparison.Ordinal)) continue;

                IEnumerable methods = (IEnumerable)GetRequiredProperty(instance: type, propertyName: "Methods");
                foreach (object method in methods)
                {
                    string name = GetRequiredProperty(instance: method, propertyName: "Name") as string;
                    if (!string.Equals(a: name, b: methodName, comparisonType: StringComparison.Ordinal)) continue;

                    IList parameters = (IList)GetRequiredProperty(instance: method, propertyName: "Parameters");
                    object returnType = GetRequiredProperty(instance: method, propertyName: "ReturnType");
                    string returnTypeName =
                        GetRequiredProperty(instance: returnType, propertyName: "FullName") as string;
                    if (parameters.Count == 0 && string.Equals(a: returnTypeName, b: "System.Void",
                            comparisonType: StringComparison.Ordinal))
                        return method;
                }
            }

            return null;
        }

        private static bool ReplaceCecilMethodBodyWithReturn(Assembly cecilAssembly, object method)
        {
            if (CecilMethodBodyIsReturnOnly(method: method)) return false;

            object body = GetRequiredProperty(instance: method, propertyName: "Body");
            IList instructions = (IList)GetRequiredProperty(instance: body, propertyName: "Instructions");
            IList variables = (IList)GetRequiredProperty(instance: body, propertyName: "Variables");
            IList exceptionHandlers = (IList)GetRequiredProperty(instance: body, propertyName: "ExceptionHandlers");
            instructions.Clear();
            variables.Clear();
            exceptionHandlers.Clear();

            PropertyInfo initLocals =
                body.GetType().GetProperty(name: "InitLocals", bindingAttr: BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingMemberException(className: body.GetType().FullName, memberName: "InitLocals");
            initLocals.SetValue(obj: body, value: false);

            MethodInfo getProcessor = body.GetType().GetMethod(
                name: "GetILProcessor",
                bindingAttr: BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null) ?? throw new MissingMethodException(className: body.GetType().FullName,
                methodName: "GetILProcessor()");
            object processor = getProcessor.Invoke(obj: body, parameters: null);
            Type opCodeType = cecilAssembly.GetType(name: "Mono.Cecil.Cil.OpCode", throwOnError: true);
            Type opCodesType = cecilAssembly.GetType(name: "Mono.Cecil.Cil.OpCodes", throwOnError: true);
            object returnOpCode =
                opCodesType.GetField(name: "Ret", bindingAttr: BindingFlags.Public | BindingFlags.Static)
                    ?.GetValue(obj: null)
                ?? throw new MissingFieldException(className: opCodesType.FullName, fieldName: "Ret");
            MethodInfo create = processor.GetType().GetMethod(
                name: "Create",
                bindingAttr: BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: new[] { opCodeType },
                modifiers: null) ?? throw new MissingMethodException(className: processor.GetType().FullName,
                methodName: "Create(OpCode)");
            object returnInstruction = create.Invoke(obj: processor, parameters: new[] { returnOpCode });
            Type instructionType = cecilAssembly.GetType(name: "Mono.Cecil.Cil.Instruction", throwOnError: true);
            MethodInfo append = processor.GetType().GetMethod(
                name: "Append",
                bindingAttr: BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: new[] { instructionType },
                modifiers: null) ?? throw new MissingMethodException(className: processor.GetType().FullName,
                methodName: "Append(Instruction)");
            append.Invoke(obj: processor, parameters: new[] { returnInstruction });
            return true;
        }

        private static bool CecilMethodBodyIsReturnOnly(object method)
        {
            object body = GetRequiredProperty(instance: method, propertyName: "Body");
            IList instructions = (IList)GetRequiredProperty(instance: body, propertyName: "Instructions");
            if (instructions.Count != 1) return false;

            object opCode = GetRequiredProperty(instance: instructions[index: 0], propertyName: "OpCode");
            string name = GetRequiredProperty(instance: opCode, propertyName: "Name") as string;
            return string.Equals(a: name, b: "ret", comparisonType: StringComparison.Ordinal);
        }

        private static object GetRequiredProperty(object instance, string propertyName)
        {
            PropertyInfo property = instance.GetType().GetProperty(
                                        name: propertyName,
                                        bindingAttr: BindingFlags.Public | BindingFlags.Instance)
                                    ?? throw new MissingMemberException(className: instance.GetType().FullName,
                                        memberName: propertyName);
            return property.GetValue(obj: instance);
        }

        private static void RestoreMovedFoldersIfAny(bool refreshAssetDatabase)
        {
            string projectRoot = Directory.GetParent(path: Application.dataPath)?.FullName ?? string.Empty;
            RestoreMovedFolders(backupRoot: GetBackupRoot(projectRoot: projectRoot), projectRoot: projectRoot,
                refreshAssetDatabase: refreshAssetDatabase, target: BuildTarget.WebGL);
        }

        internal static void RestoreMovedFolders(string backupRoot, string projectRoot,
            bool refreshAssetDatabase, BuildTarget target)
        {
            List<MovedFolderEntry> entries = LoadManifest(backupRoot: backupRoot);
            if (entries.Count == 0)
            {
                EraseManifest(backupRoot: backupRoot);
                return;
            }

            List<MovedFolderEntry> remaining = new();
            int restored = 0;
            foreach (MovedFolderEntry entry in entries)
            {
                if (!EntryMatchesTarget(entry: entry, target: target) ||
                    !EntryPathsAreSafe(entry: entry, projectRoot: projectRoot, backupRoot: backupRoot))
                {
                    remaining.Add(item: entry);
                    continue;
                }

                bool folderParked = Directory.Exists(path: entry.backupAbsolutePath);
                bool metaParked = File.Exists(path: entry.backupAbsolutePath + ".meta");
                if (!folderParked && !metaParked)
                {
                    RemoveEmptyGeneration(entry: entry, backupRoot: backupRoot);
                    continue;
                }

                if (folderParked && Directory.Exists(path: entry.sourceAbsolutePath) &&
                    !HoldsAnyFile(folder: entry.backupAbsolutePath) &&
                    DropEmptyParkedCopy(entry: entry, backupRoot: backupRoot))
                {
                    restored++;
                    continue;
                }

                if (folderParked &&
                    (Directory.Exists(path: entry.sourceAbsolutePath) || File.Exists(path: entry.sourceAbsolutePath)))
                {
                    CoreAIEditorLog.LogWarning(
                        message:
                        $"StreamingAssets guard restore skipped: destination already exists ({entry.sourceAbsolutePath}).");
                    remaining.Add(item: entry);
                    continue;
                }

                try
                {
                    if (folderParked)
                        Directory.Move(sourceDirName: entry.backupAbsolutePath, destDirName: entry.sourceAbsolutePath);

                    MoveMetaIfExists(fromPathWithoutMeta: entry.backupAbsolutePath,
                        toPathWithoutMeta: entry.sourceAbsolutePath);
                    RemoveEmptyGeneration(entry: entry, backupRoot: backupRoot);
                    restored++;
                }
                catch (Exception ex)
                {
                    // WHY: keep the entry in the manifest so the next domain load / editor quit retries it.
                    CoreAIEditorLog.LogWarning(
                        message:
                        $"StreamingAssets guard restore failed for '{entry.backupAbsolutePath}': {ex.Message}");
                    remaining.Add(item: entry);
                }
            }

            if (remaining.Count == 0)
                EraseManifest(backupRoot: backupRoot);
            else
                PersistManifest(backupRoot: backupRoot, entries: remaining);

            if (restored == 0) return;

            if (refreshAssetDatabase) AssetDatabase.Refresh();

            CoreAIEditorLog.Log(message: $"WebGL build: restored {restored} excluded StreamingAssets folder(s).");
        }

        private static bool EntryMatchesTarget(MovedFolderEntry entry, BuildTarget target)
        {
            return entry != null && target == BuildTarget.WebGL &&
                   (string.IsNullOrEmpty(value: entry.buildTarget) ||
                    string.Equals(a: entry.buildTarget, b: target.ToString(),
                        comparisonType: StringComparison.Ordinal));
        }

        /// <summary>
        /// Drops a parked folder that holds no files once its place in StreamingAssets is taken again; answers whether
        /// the entry is resolved. Its <c>.meta</c> goes back when the place has none and is dropped when the two match.
        /// </summary>
        /// <remarks>
        /// WHY: LLMUnity's own build step moves the LlamaLib files out before this guard parks the folder and puts
        /// them back while the build runs, so the parked copy is an empty shell and the folder in place is the real one.
        /// </remarks>
        private static bool DropEmptyParkedCopy(MovedFolderEntry entry, string backupRoot)
        {
            string parkedMeta = entry.backupAbsolutePath + ".meta";
            string placedMeta = entry.sourceAbsolutePath + ".meta";
            if (File.Exists(path: parkedMeta))
            {
                if (!File.Exists(path: placedMeta))
                    File.Move(sourceFileName: parkedMeta, destFileName: placedMeta);
                else if (string.Equals(a: File.ReadAllText(path: parkedMeta), b: File.ReadAllText(path: placedMeta),
                             comparisonType: StringComparison.Ordinal))
                    File.Delete(path: parkedMeta);
                else
                    return false;
            }

            Directory.Delete(path: entry.backupAbsolutePath, recursive: true);
            RemoveEmptyGeneration(entry: entry, backupRoot: backupRoot);
            return true;
        }

        private static bool HoldsAnyFile(string folder)
        {
            return Directory.Exists(path: folder) &&
                   Directory.GetFiles(path: folder, searchPattern: "*", searchOption: SearchOption.AllDirectories)
                       .Length > 0;
        }

        private static void RemoveEmptyGeneration(MovedFolderEntry entry, string backupRoot)
        {
            if (string.IsNullOrEmpty(value: entry.buildId)) return;

            string generationRoot = Path.GetDirectoryName(path: entry.backupAbsolutePath);
            string expectedRoot = Path.Combine(path1: backupRoot, path2: entry.buildId);
            if (string.Equals(a: Path.GetFullPath(path: generationRoot), b: Path.GetFullPath(path: expectedRoot),
                    comparisonType: StringComparison.OrdinalIgnoreCase) &&
                IsPathBelow(path: generationRoot, root: backupRoot) && Directory.Exists(path: generationRoot) &&
                Directory.GetFileSystemEntries(path: generationRoot).Length == 0)
                Directory.Delete(path: generationRoot);
        }

        private static bool EntryPathsAreSafe(MovedFolderEntry entry, string projectRoot, string backupRoot)
        {
            return IsPathBelow(path: entry.sourceAbsolutePath,
                       root: Path.Combine(path1: projectRoot, path2: "Assets", path3: "StreamingAssets")) &&
                   IsPathBelow(path: entry.backupAbsolutePath, root: backupRoot);
        }

        private static bool IsPathBelow(string path, string root)
        {
            return !string.IsNullOrWhiteSpace(value: path) && Path.GetFullPath(path: path).StartsWith(
                value: Path.GetFullPath(path: root)
                           .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                       Path.DirectorySeparatorChar, comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        internal static string GetBackupRoot(string projectRoot)
        {
            return Path.Combine(path1: projectRoot, path2: "Library", path3: "CoreAI", path4: "WebGlBuildBackup");
        }

        /// <summary>Absolute path of the restore manifest for the given backup root.</summary>
        internal static string GetManifestPath(string backupRoot)
        {
            return Path.Combine(path1: backupRoot, path2: ManifestFileName);
        }

        /// <summary>
        /// Writes the restore manifest next to the backed-up folders.
        /// </summary>
        /// <remarks>
        /// WHY: <see cref="SessionState"/> alone is not durable — it is wiped when the editor closes, so a
        /// build that failed before <see cref="OnPostprocessBuild"/> used to leave the moved folders
        /// unrecoverable once Unity restarted.
        /// </remarks>
        internal static void WriteManifestFile(string backupRoot, List<MovedFolderEntry> entries)
        {
            Directory.CreateDirectory(path: backupRoot);
            MovedFoldersManifest manifest = new() { entries = entries?.ToArray() ?? Array.Empty<MovedFolderEntry>() };
            string path = GetManifestPath(backupRoot: backupRoot);
            string temporaryPath = path + ".tmp";
            File.WriteAllText(path: temporaryPath, contents: JsonUtility.ToJson(obj: manifest));
            if (File.Exists(path: path))
                File.Replace(sourceFileName: temporaryPath, destinationFileName: path, destinationBackupFileName: null);
            else
                File.Move(sourceFileName: temporaryPath, destFileName: path);
        }

        /// <summary>Reads the restore manifest, returning an empty list when it is missing or unreadable.</summary>
        internal static List<MovedFolderEntry> ReadManifestFile(string backupRoot)
        {
            string path = GetManifestPath(backupRoot: backupRoot);
            if (!File.Exists(path: path)) return new List<MovedFolderEntry>();

            try
            {
                return ParseManifest(json: File.ReadAllText(path: path));
            }
            catch (Exception ex)
            {
                CoreAIEditorLog.LogWarning(
                    message: $"StreamingAssets guard: cannot read restore manifest: {ex.Message}");
                return new List<MovedFolderEntry>();
            }
        }

        /// <summary>Deserializes a manifest payload, returning an empty list for unusable json.</summary>
        internal static List<MovedFolderEntry> ParseManifest(string json)
        {
            if (string.IsNullOrWhiteSpace(value: json)) return new List<MovedFolderEntry>();

            MovedFoldersManifest manifest;
            try
            {
                manifest = JsonUtility.FromJson<MovedFoldersManifest>(json: json);
            }
            catch (Exception ex)
            {
                CoreAIEditorLog.LogWarning(
                    message: $"StreamingAssets guard: cannot parse restore manifest: {ex.Message}");
                return new List<MovedFolderEntry>();
            }

            return manifest?.entries == null
                ? new List<MovedFolderEntry>()
                : new List<MovedFolderEntry>(collection: manifest.entries);
        }

        private static void PersistManifest(string backupRoot, List<MovedFolderEntry> entries)
        {
            WriteManifestFile(backupRoot: backupRoot, entries: entries);

            // WHY: SessionState stays as a fast in-session cache; the file is the source of truth.
            MovedFoldersManifest manifest = new() { entries = entries?.ToArray() ?? Array.Empty<MovedFolderEntry>() };
            SessionState.SetString(key: SessionStateKey + backupRoot, value: JsonUtility.ToJson(obj: manifest));
        }

        private static List<MovedFolderEntry> LoadManifest(string backupRoot)
        {
            string path = GetManifestPath(backupRoot: backupRoot);
            if (File.Exists(path: path))
            {
                MovedFoldersManifest manifest =
                    JsonUtility.FromJson<MovedFoldersManifest>(json: File.ReadAllText(path: path));
                if (manifest?.entries == null)
                    throw new BuildFailedException(
                        message: "StreamingAssets guard restore manifest is invalid; preserve it for recovery.");

                return new List<MovedFolderEntry>(collection: manifest.entries);
            }

            return ParseManifest(json: SessionState.GetString(key: SessionStateKey + backupRoot,
                defaultValue: string.Empty));
        }

        private static void EraseManifest(string backupRoot)
        {
            SessionState.EraseString(key: SessionStateKey + backupRoot);
            try
            {
                string path = GetManifestPath(backupRoot: backupRoot);
                if (File.Exists(path: path)) File.Delete(path: path);
            }
            catch (Exception ex)
            {
                CoreAIEditorLog.LogWarning(
                    message: $"StreamingAssets guard: cannot delete restore manifest: {ex.Message}");
            }
        }

        private static void MoveMetaIfExists(string fromPathWithoutMeta, string toPathWithoutMeta)
        {
            string fromMeta = fromPathWithoutMeta + ".meta";
            string toMeta = toPathWithoutMeta + ".meta";
            if (!File.Exists(path: fromMeta)) return;

            if (File.Exists(path: toMeta))
                throw new IOException(message: "StreamingAssets guard metadata destination already exists.");

            File.Move(sourceFileName: fromMeta, destFileName: toMeta);
        }

        internal static bool ShouldGuardFolder(string folderName)
        {
            if (string.IsNullOrWhiteSpace(value: folderName)) return false;

            foreach (string prefix in GuardedFolderPrefixes)
                if (folderName.StartsWith(value: prefix, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        [Serializable]
        internal sealed class MovedFoldersManifest
        {
            public MovedFolderEntry[] entries;
        }

        [Serializable]
        internal sealed class MovedFolderEntry
        {
            public string sourceAbsolutePath;
            public string backupAbsolutePath;
            public string buildTarget;
            public string buildId;
        }

        private readonly struct StagedAssembly
        {
            internal StagedAssembly(string assemblyPath, string stagingRoot)
            {
                AssemblyPath = assemblyPath;
                StagingRoot = stagingRoot;
            }

            internal string AssemblyPath { get; }
            internal string StagingRoot { get; }
        }
    }
}
