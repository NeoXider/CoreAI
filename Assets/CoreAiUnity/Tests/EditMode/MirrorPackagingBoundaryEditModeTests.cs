using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// MVP11 gate N11.7, the half that runs everywhere: Mirror stays inside its own optional package.
    /// </summary>
    /// <remarks>
    /// WHY this is worth a repository-walking test: the failure it guards against is invisible until
    /// someone installs CoreAI WITHOUT Mirror. A single <c>using Mirror</c> that drifts into
    /// <c>CoreAI.Mods</c>, or an assembly that references Mirror without carrying the define
    /// constraint, breaks the solo build for every user who never asked for networking — and it breaks
    /// it at THEIR compile time, not ours, because this repository has Mirror installed. The rule is
    /// therefore checked against the files rather than against what compiles here.
    /// <para>
    /// The check reads the repository, not the loaded assemblies, deliberately: an assembly that fails
    /// to compile is absent from the domain, so a domain-based version of this test would go quiet
    /// exactly when it should shout.
    /// </para>
    /// </remarks>
    public sealed class MirrorPackagingBoundaryEditModeTests
    {
        /// <summary>The one folder allowed to know Mirror exists.</summary>
        private const string MirrorPackageFolder = "CoreAIMirror";

        [Test]
        public void OnlyTheMirrorPackageReferencesMirrorAssemblies()
        {
            List<string> problems = new();

            foreach (string asmdef in CoreAiAssemblyDefinitions())
            {
                string text = File.ReadAllText(path: asmdef);
                bool referencesMirror = ReferencedAssemblies(asmdefText: text)
                    .Any(reference => reference.Equals(value: "Mirror", comparisonType: StringComparison.Ordinal)
                                      || reference.StartsWith(value: "Mirror.",
                                          comparisonType: StringComparison.Ordinal));
                if (!referencesMirror) continue;

                if (!IsInsideMirrorPackage(path: asmdef))
                {
                    problems.Add(item: Relative(path: asmdef)
                                       + " references a Mirror assembly but lives outside Assets/" + MirrorPackageFolder
                                       + "; a solo install would fail to compile it");
                    continue;
                }

                if (!text.Contains(value: "\"MIRROR\"", comparisonType: StringComparison.Ordinal))
                    problems.Add(item: Relative(path: asmdef)
                                       + " references Mirror without defineConstraints MIRROR; Unity would try to "
                                       + "compile it in a project that has no Mirror");
            }

            Assert.IsEmpty(collection: problems, message: string.Join(separator: "\n", values: problems));
        }

        [Test]
        public void NoSourceOutsideTheMirrorPackageUsesTheMirrorNamespace()
        {
            List<string> problems = new();

            foreach (string source in CoreAiSourceFiles())
            {
                if (IsInsideMirrorPackage(path: source)) continue;

                foreach (string line in File.ReadLines(path: source))
                {
                    string trimmed = line.TrimStart();
                    if (trimmed.StartsWith(value: "using Mirror;", comparisonType: StringComparison.Ordinal)
                        || trimmed.StartsWith(value: "using Mirror.", comparisonType: StringComparison.Ordinal))
                    {
                        problems.Add(item: Relative(path: source) + ": " + trimmed);
                        break;
                    }
                }
            }

            Assert.IsEmpty(collection: problems,
                message: "Mirror may only be named inside Assets/" + MirrorPackageFolder + ":\n"
                         + string.Join(separator: "\n", values: problems));
        }

        [Test]
        public void TheMirrorPackageExistsAndDeclaresItsPlaceInTheGraph()
        {
            // The negative twin of the two rules above: they would both pass vacuously if the package
            // were deleted or renamed, and "no violations found" must not be reachable by removing the
            // thing being constrained.
            string package = Path.Combine(path1: PackagesRoot(), path2: MirrorPackageFolder, path3: "package.json");
            Assert.IsTrue(condition: File.Exists(path: package), message: "Missing " + Relative(path: package));

            string manifest = File.ReadAllText(path: package);
            StringAssert.Contains(expected: "com.neoxider.coreaimirror", actual: manifest);
            StringAssert.Contains(expected: "com.neoxider.coreai", actual: manifest,
                message: "the transport package depends on the core it transports for");

            string[] assemblies = Directory
                .GetFiles(path: Path.Combine(path1: PackagesRoot(), path2: MirrorPackageFolder),
                    searchPattern: "*.asmdef",
                    searchOption: SearchOption.AllDirectories);
            Assert.IsNotEmpty(collection: assemblies, message: "the Mirror package ships no assembly definition");
            foreach (string assembly in assemblies)
                StringAssert.Contains(expected: "\"MIRROR\"", actual: File.ReadAllText(path: assembly),
                    message: Relative(path: assembly) + " must be constrained to MIRROR");
        }

        private static IEnumerable<string> CoreAiAssemblyDefinitions()
        {
            return CoreAiPackageFolders().SelectMany(folder =>
                Directory.GetFiles(path: folder, searchPattern: "*.asmdef", searchOption: SearchOption.AllDirectories));
        }

        private static IEnumerable<string> CoreAiSourceFiles()
        {
            return CoreAiPackageFolders().SelectMany(folder =>
                Directory.GetFiles(path: folder, searchPattern: "*.cs", searchOption: SearchOption.AllDirectories));
        }

        private static IEnumerable<string> CoreAiPackageFolders()
        {
            return Directory.GetDirectories(path: PackagesRoot(), searchPattern: "CoreAI*",
                    searchOption: SearchOption.TopDirectoryOnly)
                .Concat(second: Directory.GetDirectories(path: PackagesRoot(), searchPattern: "CoreAi*",
                    searchOption: SearchOption.TopDirectoryOnly))
                .Distinct(comparer: StringComparer.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> ReferencedAssemblies(string asmdefText)
        {
            // A hand-rolled read of the "references" array: JsonUtility cannot deserialize a bare
            // string array field on Unity's own asmdef shape without a wrapper type, and pulling in a
            // JSON dependency for one array would be the heavier answer.
            int start = asmdefText.IndexOf(value: "\"references\"", comparisonType: StringComparison.Ordinal);
            if (start < 0) yield break;

            int open = asmdefText.IndexOf(value: '[', startIndex: start);
            int close = asmdefText.IndexOf(value: ']', startIndex: open + 1);
            if (open < 0 || close < 0) yield break;

            foreach (string entry in asmdefText.Substring(startIndex: open + 1, length: close - open - 1)
                         .Split(separator: ',', options: StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = entry.Trim().Trim(trimChar: '"');
                if (trimmed.Length > 0) yield return trimmed;
            }
        }

        private static bool IsInsideMirrorPackage(string path)
        {
            string relative = Relative(path: path).Replace(oldChar: '\\', newChar: '/');
            return relative.StartsWith(value: "Assets/" + MirrorPackageFolder + "/",
                comparisonType: StringComparison.Ordinal);
        }

        private static string PackagesRoot()
        {
            return Application.dataPath;
        }

        private static string Relative(string path)
        {
            string root = Path.GetFullPath(path: Path.Combine(path1: Application.dataPath, path2: ".."));
            return Path.GetFullPath(path: path)
                .StartsWith(value: root, comparisonType: StringComparison.OrdinalIgnoreCase)
                ? Path.GetFullPath(path: path).Substring(startIndex: root.Length).TrimStart('\\', '/')
                : path;
        }
    }
}
