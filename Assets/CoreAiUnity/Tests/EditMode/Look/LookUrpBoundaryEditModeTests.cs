using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The packages compile without URP: URP types appear only in the optional <c>CoreAI.Look.Urp</c>
    /// assembly, its own tests, and the demos (which declare URP themselves), and that assembly compiles
    /// only when URP is installed.
    /// </summary>
    public sealed class LookUrpBoundaryEditModeTests
    {
        // WHY: assembled at runtime so this file does not match its own scan.
        private static readonly string UrpNamespace = "UnityEngine.Rendering." + "Universal";

        private static readonly string[] AllowedFolders =
        {
            "CoreAiUnity/Runtime/LookUrp/",
            "CoreAiUnity/Tests/EditMode/LookUrp/",
            "CoreAiUnity/Tests/PlayMode/LookUrp/",
            "CoreAI.Demos/"
        };

        [Test]
        public void UrpTypesStayInTheOptionalAssembly()
        {
            List<string> problems = new();
            int scanned = 0;
            foreach (string source in PackageSources())
            {
                scanned++;
                string relative = Relative(path: source);
                if (AllowedFolders.Any(folder =>
                        relative.StartsWith(value: folder, comparisonType: StringComparison.Ordinal))) continue;

                if (File.ReadAllText(path: source)
                    .Contains(value: UrpNamespace, comparisonType: StringComparison.Ordinal))
                    problems.Add(item: relative);
            }

            Assert.Greater(arg1: scanned, arg2: 100, message: "a scan over no sources proves nothing");
            Assert.IsEmpty(collection: problems,
                message: "URP types outside CoreAI.Look.Urp break a project without URP:\n" +
                         string.Join(separator: "\n", values: problems));
        }

        [Test]
        public void OptionalAssembly_CompilesOnlyWithUrp()
        {
            string asmdef = File.ReadAllText(path: Path.Combine(Application.dataPath,
                "CoreAiUnity", "Runtime", "LookUrp", "CoreAI.Look.Urp.asmdef"));

            StringAssert.Contains(expected: "\"defineConstraints\"", actual: asmdef);
            StringAssert.Contains(expected: "\"COREAI_HAS_URP\"", actual: asmdef);
            StringAssert.Contains(expected: "\"com.unity.render-pipelines.universal\"", actual: asmdef);
        }

        private static IEnumerable<string> PackageSources()
        {
            return Directory.GetDirectories(path: Application.dataPath, searchPattern: "CoreAI*",
                    searchOption: SearchOption.TopDirectoryOnly)
                .Concat(second: Directory.GetDirectories(path: Application.dataPath, searchPattern: "CoreAi*",
                    searchOption: SearchOption.TopDirectoryOnly))
                .Distinct(comparer: StringComparer.OrdinalIgnoreCase)
                .SelectMany(folder =>
                    Directory.GetFiles(path: folder, searchPattern: "*.cs", searchOption: SearchOption.AllDirectories));
        }

        private static string Relative(string path)
        {
            return Path.GetRelativePath(relativeTo: Application.dataPath, path: path)
                .Replace(oldChar: '\\', newChar: '/');
        }
    }
}
