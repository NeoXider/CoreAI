using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// CoreAI — packages and demos alike — depends on no other product of ours.
    /// </summary>
    /// <remarks>
    /// WHY this is a test and not a rule in a document: the reference that breaks it is one line in
    /// an asmdef, added in a minute by someone reaching for a component that already exists in a
    /// sibling repository. It compiles here, where both are checked out, and fails for the person
    /// evaluating CoreAI on its own — which is the only audience whose experience this protects.
    /// A demo scene is the worst place to find out, because a demo is what an evaluator opens first.
    /// </remarks>
    public sealed class PackageIndependenceEditModeTests
    {
        /// <summary>Assembly names owned by other Neoxider products, never by CoreAI.</summary>
        private static readonly string[] ForeignAssemblyPrefixes = { "Neo.", "Neoxider" };

        [Test]
        public void NoCoreAiAssemblyReferencesAnotherProduct()
        {
            List<string> problems = new();

            foreach (string asmdef in CoreAiAssemblyDefinitions())
            {
                string text = File.ReadAllText(path: asmdef);
                foreach (string reference in ReferencedAssemblies(asmdefText: text))
                    if (ForeignAssemblyPrefixes.Any(prefix =>
                            reference.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal)))
                        problems.Add(item: Relative(path: asmdef) + " references '" + reference
                                           + "', which CoreAI does not ship");
            }

            Assert.IsEmpty(collection: problems, message: string.Join(separator: "\n", values: problems));
        }

        [Test]
        public void NoCoreAiSourceUsesAnotherProductsNamespace()
        {
            List<string> problems = new();

            foreach (string source in CoreAiSourceFiles())
            foreach (string line in File.ReadLines(path: source))
            {
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith(value: "using Neo.", comparisonType: StringComparison.Ordinal)
                    || trimmed.StartsWith(value: "using Neoxider", comparisonType: StringComparison.Ordinal))
                {
                    problems.Add(item: Relative(path: source) + ": " + trimmed);
                    break;
                }
            }

            Assert.IsEmpty(collection: problems,
                message: "CoreAI code may not import another product's namespace:\n"
                         + string.Join(separator: "\n", values: problems));
        }

        [Test]
        public void NoDemoSceneReferencesAnotherProductsComponent()
        {
            // A scene keeps the component's type name in its YAML, so a stale reference survives
            // long after the code that added it is gone — and shows up as a missing script only when
            // someone opens the scene without the other product installed.
            List<string> problems = new();

            foreach (string scene in Directory.GetFiles(
                         path: Path.Combine(path1: Application.dataPath, path2: "CoreAI.Demos"),
                         searchPattern: "*.unity",
                         searchOption: SearchOption.AllDirectories))
            {
                string text = File.ReadAllText(path: scene);
                foreach (string prefix in ForeignAssemblyPrefixes)
                    if (text.Contains(value: prefix, comparisonType: StringComparison.Ordinal))
                        problems.Add(item: Relative(path: scene) + " still names '" + prefix + "'");
            }

            Assert.IsEmpty(collection: problems, message: string.Join(separator: "\n", values: problems));
        }

        [Test]
        public void TheDemoAssemblyExistsAndIsTheOneBeingChecked()
        {
            // The negative twin: every assertion above passes vacuously if the demos are deleted or
            // moved, and "no violations found" must not be reachable by removing what is constrained.
            string demos = Path.Combine(path1: Application.dataPath, path2: "CoreAI.Demos",
                path3: "CoreAI.Demos.asmdef");

            Assert.IsTrue(condition: File.Exists(path: demos), message: "Missing " + Relative(path: demos));
            Assert.IsNotEmpty(
                collection: Directory.GetFiles(path: Path.Combine(path1: Application.dataPath, path2: "CoreAI.Demos"),
                    searchPattern: "*.unity",
                    searchOption: SearchOption.AllDirectories),
                message: "the demos ship scenes; a check over zero scenes proves nothing");
        }

        private static IEnumerable<string> CoreAiAssemblyDefinitions()
        {
            return CoreAiFolders().SelectMany(folder =>
                Directory.GetFiles(path: folder, searchPattern: "*.asmdef", searchOption: SearchOption.AllDirectories));
        }

        private static IEnumerable<string> CoreAiSourceFiles()
        {
            return CoreAiFolders().SelectMany(folder =>
                Directory.GetFiles(path: folder, searchPattern: "*.cs", searchOption: SearchOption.AllDirectories));
        }

        private static IEnumerable<string> CoreAiFolders()
        {
            return Directory.GetDirectories(path: Application.dataPath, searchPattern: "CoreAI*",
                    searchOption: SearchOption.TopDirectoryOnly)
                .Concat(second: Directory.GetDirectories(path: Application.dataPath, searchPattern: "CoreAi*",
                    searchOption: SearchOption.TopDirectoryOnly))
                .Distinct(comparer: StringComparer.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> ReferencedAssemblies(string asmdefText)
        {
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

        private static string Relative(string path)
        {
            string root = Path.GetFullPath(path: Path.Combine(path1: Application.dataPath, path2: ".."));
            string full = Path.GetFullPath(path: path);
            return full.StartsWith(value: root, comparisonType: StringComparison.OrdinalIgnoreCase)
                ? full.Substring(startIndex: root.Length).TrimStart('\\', '/')
                : path;
        }
    }
}
