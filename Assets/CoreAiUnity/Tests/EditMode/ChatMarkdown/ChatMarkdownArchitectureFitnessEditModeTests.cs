using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatMarkdown
{
    /// <summary>
    /// Keeps the optional Markdown renderer optional: only the gated assembly (and its gated tests) may name the
    /// package's types or assemblies, that assembly compiles only when the package is installed, no package depends
    /// on it, the engine-free text rules stay engine-free, and nothing in the seam opens a URL by itself. File based,
    /// so it runs in Unity EditMode (working directory = project root) and in the portable suite (repository root).
    /// </summary>
    [TestFixture]
    public sealed class ChatMarkdownArchitectureFitnessEditModeTests
    {
        private const string PackageName = "com.neoxider.markdownrenderer";
        private const string Define = "COREAI_HAS_MARKDOWN_RENDERER";

        private static readonly string[] PackageRoots =
        {
            "Assets/CoreAI", "Assets/CoreAiUnity", "Assets/CoreAIHub", "Assets/CoreAIMods", "Assets/CoreAIMcp",
            "Assets/CoreAIBenchmark", "Assets/CoreAIMirror"
        };

        private static readonly string[] GatedFolders =
        {
            "Assets/CoreAiUnity/Runtime/Source/Features/ChatMarkdown/Renderer",
            "Assets/CoreAiUnity/Tests/EditMode/ChatMarkdown/Renderer"
        };

        private static string Root => Environment.CurrentDirectory;

        private static string SeamFolder => Path.Combine(Root, "Assets", "CoreAiUnity", "Runtime", "Source", "Features",
            "ChatMarkdown");

        [Test]
        public void EngineFreeRules_ReferenceNoEngineOrFrameworkType()
        {
            string folder = Path.Combine(Root, "Assets", "CoreAI", "Runtime", "Core", "Features", "ChatOverlay");
            string[] files = Directory.GetFiles(path: folder, searchPattern: "ChatMarkdown*.cs");
            Assert.GreaterOrEqual(arg1: files.Length, arg2: 3,
                message: "The engine-free Markdown rules moved; update this test.");
            List<string> hits = Scan(files: files, "UnityEngine", "UnityEditor", "VContainer", "Cysharp", "UniTask",
                "Markdig");
            CollectionAssert.IsEmpty(collection: hits, message: string.Join(separator: "\n", values: hits));
        }

        [Test]
        public void PackageTypes_AreNamedOnlyInsideTheGatedFolders()
        {
            List<string> files = new();
            foreach (string package in PackageRoots)
            {
                string root = Path.Combine(path1: Root, path2: package);
                if (Directory.Exists(path: root))
                    files.AddRange(collection: Directory
                        .GetFiles(path: root, searchPattern: "*.cs", searchOption: SearchOption.AllDirectories)
                        .Where(file => !IsGated(path: file) && !IsBuildOutput(path: file) &&
                                       Path.GetFileName(path: file) !=
                                       nameof(ChatMarkdownArchitectureFitnessEditModeTests) + ".cs"));
            }

            List<string> hits = Scan(files: files, "UIMarkdownRenderer", "using Markdig", "Markdig.");
            CollectionAssert.IsEmpty(collection: hits,
                message:
                "Only the gated assembly may name the optional package; anything else breaks every project without it:\n" +
                string.Join(separator: "\n", values: hits));
        }

        [Test]
        public void OnlyTheGatedAssemblies_ReferenceThePackageAssemblies()
        {
            List<string> referencing = new();
            foreach (string package in PackageRoots)
            {
                string root = Path.Combine(path1: Root, path2: package);
                if (!Directory.Exists(path: root)) continue;

                foreach (string asmdef in Directory.GetFiles(path: root, searchPattern: "*.asmdef",
                             searchOption: SearchOption.AllDirectories))
                {
                    JArray references =
                        JObject.Parse(json: File.ReadAllText(path: asmdef))[propertyName: "references"] as JArray;
                    bool usesPackage = references != null && references.Any(reference =>
                        reference.ToString() == "Rtl.MarkdownRenderer.Runtime" || reference.ToString() == "Markdig");
                    if (usesPackage)
                    {
                        referencing.Add(item: asmdef);
                        Assert.IsTrue(condition: IsGated(path: asmdef),
                            message: asmdef + " references the optional package outside the gated folders.");
                        AssertGatedOnThePackage(asmdef: asmdef);
                    }
                }
            }

            Assert.AreEqual(expected: 2, actual: referencing.Count,
                message: "Expected the renderer assembly and its tests:\n" +
                         string.Join(separator: "\n", values: referencing));
        }

        [Test]
        public void NoPackage_DeclaresTheRendererAsADependency()
        {
            foreach (string package in PackageRoots)
            {
                string manifest = Path.Combine(path1: Root, path2: package, path3: "package.json");
                if (File.Exists(path: manifest))
                {
                    JObject dependencies =
                        JObject.Parse(json: File.ReadAllText(path: manifest))[propertyName: "dependencies"] as JObject;
                    Assert.IsNull(anObject: dependencies?[PackageName],
                        message: manifest + " must not depend on the optional, separately licensed renderer.");
                }
            }
        }

        [Test]
        public void Seam_OpensNoUrlAndFetchesNothingByItself()
        {
            string[] files = Directory
                .GetFiles(path: SeamFolder, searchPattern: "*.cs", searchOption: SearchOption.AllDirectories)
                .Where(file =>
                    !Path.GetFileName(path: file).Equals(value: "ICoreAiMarkdownLinkHandler.cs",
                        comparisonType: StringComparison.Ordinal))
                .ToArray();
            List<string> hits = Scan(files: files, "Application.OpenURL", "UnityWebRequest", "OpenURL(");
            CollectionAssert.IsEmpty(collection: hits,
                message: "Only the opt-in link handler may open a URL:\n" + string.Join(separator: "\n", values: hits));
        }

        [Test]
        public void SetupMenu_OffersThePackagePinnedToARelease()
        {
            string manager =
                File.ReadAllText(path: Path.Combine(Root, "Assets", "CoreAiUnity", "Editor", "CoreAIModuleManager.cs"));
            StringAssert.Contains(expected: "\"" + PackageName + "\"", actual: manager);
            StringAssert.Contains(expected: "https://github.com/NeoXider/NeoxiderMarkdownRenderer.git#v",
                actual: manager,
                message: "The optional module installs a pinned tag, never a moving branch.");
        }

        private static void AssertGatedOnThePackage(string asmdef)
        {
            JObject json = JObject.Parse(json: File.ReadAllText(path: asmdef));
            JArray constraints = json[propertyName: "defineConstraints"] as JArray;
            Assert.IsNotNull(anObject: constraints, message: asmdef);
            CollectionAssert.Contains(collection: constraints.Select(token => token.ToString()).ToList(),
                actual: Define,
                message: asmdef + " must compile only when the package is installed.");
            JArray versionDefines = json[propertyName: "versionDefines"] as JArray;
            Assert.IsNotNull(anObject: versionDefines, message: asmdef);
            Assert.IsTrue(
                condition: versionDefines.Any(entry =>
                    (string)entry[key: "name"] == PackageName && (string)entry[key: "define"] == Define),
                message: asmdef + " must derive " + Define + " from the installed package.");
        }

        private static bool IsGated(string path)
        {
            string normalized = path.Replace(oldChar: '\\', newChar: '/');
            return GatedFolders.Any(folder => normalized.Contains(value: "/" + folder + "/") ||
                                              normalized.EndsWith(value: "/" + folder,
                                                  comparisonType: StringComparison.Ordinal) ||
                                              normalized.StartsWith(value: folder + "/",
                                                  comparisonType: StringComparison.Ordinal));
        }

        private static bool IsBuildOutput(string path)
        {
            string normalized = path.Replace(oldChar: '\\', newChar: '/');
            return normalized.Contains(value: "/obj/") || normalized.Contains(value: "/bin/");
        }

        private static List<string> Scan(IEnumerable<string> files, params string[] needles)
        {
            List<string> hits = new();
            foreach (string file in files)
            {
                string[] lines = File.ReadAllLines(path: file);
                for (int index = 0; index < lines.Length; index++)
                {
                    string trimmed = lines[index].TrimStart();
                    if (trimmed.StartsWith(value: "//", comparisonType: StringComparison.Ordinal) ||
                        trimmed.StartsWith(value: "*", comparisonType: StringComparison.Ordinal)) continue;

                    foreach (string needle in needles)
                        if (lines[index].Contains(value: needle))
                            hits.Add(item: Path.GetFileName(path: file) + ":" + (index + 1) + " " + needle);
                }
            }

            return hits;
        }
    }
}
