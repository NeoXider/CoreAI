using System;
using System.IO;
using System.Reflection;
using CoreAI.Editor;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor.Compilation;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Newcomer audit B1 and B2. The "fix my install" menus (<see cref="CoreAIDependencyInstaller"/>,
    /// <see cref="CoreAINuGetBootstrapper"/>) live in <c>CoreAI.Editor.Setup</c>, an assembly with no references at
    /// all, so they exist before VContainer, MEAI, LLMUnity or Newtonsoft are installed. Newtonsoft is declared by
    /// the core package and listed in INSTALL.md.
    /// </summary>
    [TestFixture]
    public sealed class CoreAISetupAssemblyEditModeTests
    {
        private const string SetupAssemblyName = "CoreAI.Editor.Setup";

        private static readonly string[] ForbiddenReferencePrefixes =
        {
            "CoreAI.", "VContainer", "MessagePipe", "UniTask", "undream", "Newtonsoft", "Microsoft.Extensions"
        };

        [Test]
        public void SetupMenus_LiveInTheSetupAssembly()
        {
            Assert.AreEqual(expected: SetupAssemblyName,
                actual: typeof(CoreAIDependencyInstaller).Assembly.GetName().Name);
            Assert.AreEqual(expected: SetupAssemblyName,
                actual: typeof(CoreAINuGetBootstrapper).Assembly.GetName().Name);
            Assert.AreEqual(expected: "CoreAI.Editor", actual: typeof(CoreAIDependencyInstaller).Namespace,
                message: "The namespace is unchanged, so source callers keep compiling.");
        }

        [Test]
        public void SetupAssembly_ReferencesNothingThatABrokenInstallCanLack()
        {
            foreach (AssemblyName reference in typeof(CoreAIDependencyInstaller).Assembly.GetReferencedAssemblies())
            foreach (string forbidden in ForbiddenReferencePrefixes)
                Assert.IsFalse(
                    condition: reference.Name.StartsWith(value: forbidden, comparisonType: StringComparison.Ordinal),
                    message:
                    $"{SetupAssemblyName} references {reference.Name}; the setup menus must compile without it.");
        }

        [Test]
        public void ReferenceProbe_SeesTheReferencesOfAnOrdinaryEditorAssembly()
        {
            bool referencesCore = false;
            foreach (AssemblyName reference in typeof(CoreAILlmModuleBuildGuard).Assembly.GetReferencedAssemblies())
                referencesCore |= reference.Name == "CoreAI.Source" || reference.Name == "CoreAI.Core";

            Assert.IsTrue(condition: referencesCore,
                message: "Negative twin: CoreAI.Editor does reference the CoreAI runtime.");
        }

        [Test]
        public void SetupAsmdef_DeclaresNoReferences()
        {
            string path =
                CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(assemblyName: SetupAssemblyName);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: path),
                message: "The setup asmdef is not part of the compilation.");

            JObject asmdef = JObject.Parse(json: File.ReadAllText(path: path));
            Assert.IsEmpty(collection: (JArray)asmdef[propertyName: "references"]);
            Assert.IsEmpty(collection: (JArray)asmdef[propertyName: "precompiledReferences"]);
            Assert.IsTrue(condition: (bool)asmdef[propertyName: "overrideReferences"],
                message:
                "Without overrideReferences every precompiled DLL (Newtonsoft, MEAI) is referenced implicitly.");
            CollectionAssert.AreEqual(expected: new[] { "Editor" },
                actual: ((JArray)asmdef[propertyName: "includePlatforms"]).ToObject<string[]>());
        }

        [TestCase(arg1: "{}", arg2: true)]
        [TestCase(arg1: "{\"dependencies\":{\"a\":\"1\",\"b\":\"2\"},\"testables\":[\"a\"]}", arg2: true)]
        [TestCase(arg1: "{ \"n\": -1.5e3, \"t\": true, \"f\": false, \"z\": null, \"s\": \"\\u00e9\\n\" }", arg2: true)]
        [TestCase(arg1: "{\"dependencies\":{\"a\":\"1\",}}", arg2: false)]
        [TestCase(arg1: "{\"testables\":[\"a\",]}", arg2: false)]
        [TestCase(arg1: "{\"a\":1} trailing", arg2: false)]
        [TestCase(arg1: "// comment\n{}", arg2: false)]
        [TestCase(arg1: "[]", arg2: false)]
        [TestCase(arg1: "{\"a\":01}", arg2: false)]
        [TestCase(arg1: "{\"a\":\"\\x\"}", arg2: false)]
        [TestCase(arg1: "{\"a\":\"unterminated}", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        public void ManifestJsonSyntax_AcceptsJsonObjects_AndRejectsWhatUnityRefusesToOpen(string text, bool valid)
        {
            Assert.AreEqual(expected: valid, actual: ManifestJsonSyntax.IsObject(text: text));
        }

        [Test]
        public void TryAddDependency_RefusesAManifestThatIsAlreadyBroken()
        {
            const string broken = "{\n  \"dependencies\": {\n    \"com.unity.ugui\": \"2.0.0\"\n  },\n" +
                                  "  \"testables\": [\"x\",]\n}\n";

            Assert.IsFalse(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: broken,
                key: "jp.hadashikick.vcontainer",
                url: "https://example.invalid/vcontainer.git", updated: out string updated));
            Assert.AreEqual(expected: broken, actual: updated,
                message: "Nothing is written over a manifest the edit cannot keep valid.");
        }

        [Test]
        public void CorePackage_DeclaresNewtonsoft_AndInstallListsIt()
        {
            string packageJson = Path.Combine(path1: Application.dataPath, path2: "CoreAI", path3: "package.json");
            string install = Path.Combine(path1: Path.GetDirectoryName(path: Application.dataPath) ?? "",
                path2: "INSTALL.md");
            if (!File.Exists(path: packageJson) || !File.Exists(path: install))
                Assert.Ignore(message: "Runs in the CoreAI repository, where the packages are folders under Assets.");

            JObject manifest = JObject.Parse(json: File.ReadAllText(path: packageJson));
            Assert.IsNotNull(anObject: manifest[propertyName: "dependencies"]?["com.unity.nuget.newtonsoft-json"],
                message:
                "CoreAI.Core, CoreAI.Source and CoreAI.Editor reference Newtonsoft.Json.dll; without the declared " +
                "dependency a project that removes LLMUnity fails with CS0246.");
            StringAssert.Contains(expected: "com.unity.nuget.newtonsoft-json", actual: File.ReadAllText(path: install));
        }
    }
}
