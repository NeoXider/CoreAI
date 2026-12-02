using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// One-click installer for the NuGet half of the CoreAI install chain:
    /// <c>Microsoft.Extensions.AI</c> delivered through NuGetForUnity.
    /// NuGetForUnity is an <b>optional</b> dependency, so this class never references
    /// it at compile time (no asmdef reference, no <c>using</c>): it must keep
    /// compiling in projects where NuGetForUnity is not installed. All interaction
    /// with NuGetForUnity goes through reflection over the assemblies already loaded
    /// in the editor domain, with a manual-restore fallback when the reflected
    /// surface cannot be resolved.
    /// </summary>
    public static class CoreAINuGetBootstrapper
    {
        private const string MenuPath = "CoreAI/Setup/Install LLM Pipeline (NuGet)...";
        private const int MenuPriority = 1;
        private const string DialogTitle = "CoreAI - Install LLM Pipeline (NuGet)";

        private const string MeaiPackageId = "Microsoft.Extensions.AI";

        /// <summary>Version pinned by Assets/packages.config and INSTALL.md section 2.</summary>
        private const string MeaiPackageVersion = "9.10.2";

        /// <summary>A type that only exists once the MEAI DLLs are restored.</summary>
        private const string MeaiProbeTypeName = "Microsoft.Extensions.AI.IChatClient";

        private const string NuGetForUnityAssemblyName = "NugetForUnity";
        private const string NuGetForUnityHomeUrl = "https://github.com/GlitchEnzo/NuGetForUnity";

        private const string NuGetForUnityUpmGitUrl =
            "https://github.com/GlitchEnzo/NuGetForUnity.git?path=/src/NuGetForUnity";

        private const string ManualRestoreMenuPath = "NuGet/Restore Packages";

        [MenuItem(itemName: MenuPath, priority = MenuPriority)]
        public static void InstallLlmPipeline()
        {
            try
            {
                InstallLlmPipelineInternal();
            }
            catch (Exception ex)
            {
                Debug.LogError(message: $"[CoreAI] NuGet bootstrapper failed: {ex}");
                EditorUtility.DisplayDialog(title: DialogTitle,
                    message: $"The bootstrapper hit an unexpected error:\n{ex.Message}\n\nSee the Console for details.",
                    ok: "OK");
            }
        }

        [MenuItem(itemName: MenuPath, validate = true)]
        private static bool ValidateInstallLlmPipeline()
        {
            return !EditorApplication.isCompiling && !EditorApplication.isUpdating;
        }

        private static void InstallLlmPipelineInternal()
        {
            // (a) Already installed? The MEAI DLLs are plain precompiled assemblies,
            // so once restored the probe type is resolvable in the editor domain.
            if (IsMeaiResolvable())
            {
                EditorUtility.DisplayDialog(title: DialogTitle,
                    message: $"{MeaiPackageId} is already installed and resolvable.\n\nNothing to do.",
                    ok: "OK");
                return;
            }

            // (b) NuGetForUnity itself missing -> explain how to get it.
            Assembly nugetAssembly = FindNuGetForUnityAssembly();
            if (nugetAssembly == null)
            {
                bool copy = EditorUtility.DisplayDialog(title: DialogTitle,
                    message: "The LLM pipeline needs the NuGet package \"" + MeaiPackageId + "\", " +
                             "which is delivered through NuGetForUnity - and NuGetForUnity is not installed in this project.\n\n" +
                             "Install NuGetForUnity first (see INSTALL.md section 2):\n" +
                             "  - Package Manager -> Add package from Git URL:\n" +
                             "    " + NuGetForUnityUpmGitUrl + "\n" +
                             "  - or download it from " + NuGetForUnityHomeUrl + "\n\n" +
                             "Then run this menu item again.",
                    ok: "Copy Git URL", cancel: "Close");
                if (copy)
                {
                    EditorGUIUtility.systemCopyBuffer = NuGetForUnityUpmGitUrl;
                    CoreAISetupLog.Log(message: "NuGetForUnity UPM Git URL copied to the clipboard: " +
                                                NuGetForUnityUpmGitUrl);
                }

                return;
            }

            // (c) NuGetForUnity present -> ensure the packages.config entry, then restore.
            string packagesConfigPath = Path.Combine(path1: Application.dataPath, path2: "packages.config");
            bool entryAdded;
            try
            {
                entryAdded = EnsurePackagesConfigEntry(packagesConfigPath: packagesConfigPath);
            }
            catch (Exception ex)
            {
                Debug.LogError(message: $"[CoreAI] Failed to update {packagesConfigPath}: {ex}");
                EditorUtility.DisplayDialog(title: DialogTitle,
                    message: $"Failed to update Assets/packages.config:\n{ex.Message}\n\n" +
                             $"Add <package id=\"{MeaiPackageId}\" version=\"{MeaiPackageVersion}\" /> manually, " +
                             $"then run {ManualRestoreMenuPath}.",
                    ok: "OK");
                return;
            }

            CoreAISetupLog.Log(message: entryAdded
                ? $"Added {MeaiPackageId} {MeaiPackageVersion} to Assets/packages.config."
                : $"{MeaiPackageId} is already declared in Assets/packages.config.");

            // Invoke the reflected restore entry point.
            MethodInfo restoreMethod = FindRestoreMethod(nugetAssembly: nugetAssembly);
            if (restoreMethod == null)
            {
                // Ambiguous/unknown NuGetForUnity surface: fall back to its own menu item.
                CoreAISetupLog.LogWarning(
                    message: "Could not find a restore entry point in the NugetForUnity assembly via reflection; " +
                             $"falling back to the \"{ManualRestoreMenuPath}\" menu item.");
                if (!EditorApplication.ExecuteMenuItem(menuItemPath: ManualRestoreMenuPath))
                {
                    EditorUtility.DisplayDialog(title: DialogTitle,
                        message: $"{MeaiPackageId} {MeaiPackageVersion} is declared in Assets/packages.config, " +
                                 "but the NuGetForUnity restore entry point could not be invoked automatically.\n\n" +
                                 $"Run \"{ManualRestoreMenuPath}\" from the main menu to download the DLLs. " +
                                 "Unity will recompile once the packages are restored.",
                        ok: "OK");
                    return;
                }
            }
            else
            {
                CoreAISetupLog.Log(
                    message:
                    $"Restoring NuGet packages via {restoreMethod.DeclaringType?.FullName}.{restoreMethod.Name}...");
                InvokeRestore(restoreMethod: restoreMethod);
            }

            AssetDatabase.Refresh();
            CoreAISetupLog.Log(message: $"NuGet restore triggered for {MeaiPackageId} {MeaiPackageVersion}.");
            EditorUtility.DisplayDialog(title: DialogTitle,
                message: $"{MeaiPackageId} {MeaiPackageVersion} has been declared in Assets/packages.config " +
                         "and a NuGet restore was triggered.\n\n" +
                         "Unity will now import the DLLs and recompile. When the console settles, the LLM pipeline is ready.",
                ok: "OK");
        }

        /// <summary>True when a Microsoft.Extensions.AI type is resolvable in the current domain.</summary>
        private static bool IsMeaiResolvable()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                try
                {
                    if (assembly.GetType(name: MeaiProbeTypeName, throwOnError: false) != null) return true;
                }
                catch
                {
                    // Some dynamic/reflection-only assemblies throw on GetType; ignore them.
                }

            return false;
        }

        private static Assembly FindNuGetForUnityAssembly()
        {
            return AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a: a.GetName().Name, b: NuGetForUnityAssemblyName,
                    comparisonType: StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Discovers a restore entry point on the NugetForUnity assembly at runtime.
        /// Preference order: a public static parameterless "Restore"-named method,
        /// then a public static "Restore"-named method with a single bool parameter
        /// (its slim-restore flag). Types whose name contains "Restorer" win ties.
        /// </summary>
        private static MethodInfo FindRestoreMethod(Assembly nugetAssembly)
        {
            List<MethodInfo> candidates = new();
            foreach (Type type in GetLoadableTypes(assembly: nugetAssembly))
            {
                if (type == null || !type.IsClass) continue;

                foreach (MethodInfo method in type.GetMethods(bindingAttr: BindingFlags.Public | BindingFlags.Static))
                {
                    if (!method.Name.StartsWith(value: "Restore", comparisonType: StringComparison.Ordinal)) continue;

                    ParameterInfo[] parameters = method.GetParameters();
                    bool parameterless = parameters.Length == 0;
                    bool singleBool = parameters.Length == 1 && parameters[0].ParameterType == typeof(bool);
                    if (parameterless || singleBool) candidates.Add(item: method);
                }
            }

            return candidates
                .OrderBy(m => m.GetParameters().Length)
                .ThenByDescending(m => m.DeclaringType?.Name.Contains(value: "Restorer") == true)
                .FirstOrDefault();
        }

        private static void InvokeRestore(MethodInfo restoreMethod)
        {
            // Single-bool overload is NugetForUnity's slim-restore flag: true only
            // installs packages that are missing, which is exactly what we want here.
            object[] args = restoreMethod.GetParameters().Length == 1
                ? new object[] { true }
                : Array.Empty<object>();
            restoreMethod.Invoke(obj: null, parameters: args);
        }

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null);
            }
        }

        /// <summary>
        /// Ensures Assets/packages.config declares <see cref="MeaiPackageId"/>.
        /// Creates the file when missing; merges when present. Existing entries are
        /// never removed or rewritten. Returns true when an entry was added.
        /// </summary>
        private static bool EnsurePackagesConfigEntry(string packagesConfigPath)
        {
            XDocument document;
            if (File.Exists(path: packagesConfigPath))
                document = XDocument.Load(uri: packagesConfigPath);
            else
                document = new XDocument(
                    declaration: new XDeclaration(version: "1.0", encoding: "utf-8", standalone: null),
                    new XElement(name: "packages"));

            XElement root = document.Root;
            if (root == null || !string.Equals(a: root.Name.LocalName, b: "packages",
                    comparisonType: StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    message: "Assets/packages.config does not have the expected <packages> root element.");

            bool alreadyDeclared = root.Elements()
                .Where(e => string.Equals(a: e.Name.LocalName, b: "package",
                    comparisonType: StringComparison.OrdinalIgnoreCase))
                .Any(e => string.Equals(a: (string)e.Attribute(name: "id"), b: MeaiPackageId,
                    comparisonType: StringComparison.OrdinalIgnoreCase));
            if (alreadyDeclared) return false;

            XElement entry = new(name: "package",
                new XAttribute(name: "id", value: MeaiPackageId),
                new XAttribute(name: "version", value: MeaiPackageVersion),
                new XAttribute(name: "manuallyInstalled", value: "true"));

            // Keep the file alphabetically sorted by id, matching the repo manifest style.
            XElement insertBefore = root.Elements()
                .Where(e => string.Equals(a: e.Name.LocalName, b: "package",
                    comparisonType: StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(e => string.Compare(strA: (string)e.Attribute(name: "id"), strB: MeaiPackageId,
                    comparisonType: StringComparison.OrdinalIgnoreCase) > 0);
            if (insertBefore != null)
                insertBefore.AddBeforeSelf(content: entry);
            else
                root.Add(content: entry);

            document.Save(fileName: packagesConfigPath);
            return true;
        }
    }
}
