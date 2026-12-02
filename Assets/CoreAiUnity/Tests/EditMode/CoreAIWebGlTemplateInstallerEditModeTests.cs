using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using CoreAI.Editor;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Coverage for the half of the WebGL storage story that used to be missing: the gate travelled
    /// inside <c>com.neoxider.coreaiunity</c> while the template that satisfies it lived in CoreAI's own
    /// <c>Assets/WebGLTemplates</c>, outside every package. A consumer therefore received a build
    /// failure pointing at a folder that did not exist in their project.
    /// </summary>
    [TestFixture]
    public sealed class CoreAIWebGlTemplateInstallerEditModeTests
    {
        [Test]
        public void PackagedTemplate_ShipsInsideThePackage()
        {
            Assert.IsTrue(
                condition: CoreAIWebGlTemplateInstaller.TryResolvePackagedTemplateFolder(
                    absoluteFolder: out string folder, failure: out string failure),
                message: "The build gate refuses a template that does not arm browser storage and offers the " +
                         $"menu item '{CoreAIWebGlTemplateInstaller.MenuPath}' as the fix. If the package stops " +
                         $"carrying '{CoreAIWebGlTemplateInstaller.PackagedTemplatesFolderName}', that offer " +
                         $"becomes a dead end for every consumer. {failure}");
            Assert.IsTrue(condition: Directory.Exists(path: folder));
        }

        [Test]
        public void PackagedTemplate_ArmsBrowserStorage()
        {
            CoreAIWebGlTemplateInstaller.TryResolvePackagedTemplateFolder(absoluteFolder: out string folder,
                failure: out _);

            Assert.IsTrue(
                condition: CoreAIWebGlPersistentDataSyncBuildGuard.TemplateEnablesAutoSync(
                    indexHtml: File.ReadAllText(path: Path.Combine(path1: folder, path2: "index.html"))),
                message: "A shipped template that cannot pass the gate it exists to satisfy would send the " +
                         "consumer in a circle.");
        }

        [Test]
        public void PackagedTemplate_KeepsPreprocessorConditionsOnTheirDirectiveLines()
        {
            Assert.IsTrue(condition: CoreAIWebGlTemplateInstaller.TryResolvePackagedTemplateFolder(
                absoluteFolder: out string folder, failure: out string failure), message: failure);
            string html = File.ReadAllText(path: Path.Combine(path1: folder, path2: "index.html"));
            Assert.IsFalse(condition: Regex.IsMatch(input: html, pattern: @"(?m)^[ \t]*#(?:if|elif)[ \t]*\r?$"));
            foreach (string macro in new[] { "COMPANY_NAME", "PRODUCT_NAME", "PRODUCT_VERSION" })
                StringAssert.Contains(expected: "{{{ JSON.stringify(" + macro + ") }}}", actual: html);
        }

        [Test]
        public void InstalledTemplatePath_IsWhereUnityResolvesProjectTemplates()
        {
            Assert.AreEqual(
                expected: CoreAIWebGlTemplateInstaller.InstalledTemplateIndexPath,
                actual: CoreAIWebGlPersistentDataSyncBuildGuard.ResolveTemplateIndexPath(
                    template: CoreAIWebGlTemplateInstaller.SelectedTemplateValue),
                message: "The installer writes the template where Unity looks for PROJECT: templates, or the " +
                         "menu item would install something the build never reads.");
        }

        /// <summary>
        /// The installed copy in this repository is exactly what the package ships. Two copies of one
        /// file drift; this is the check that notices before a consumer does.
        /// </summary>
        [Test]
        public void InstalledTemplate_MatchesThePackagedSource()
        {
            string installed = CoreAIWebGlTemplateInstaller.GetInstalledTemplateAbsolutePath();
            if (!Directory.Exists(path: installed))
                Assert.Ignore(
                    message: $"'{CoreAIWebGlTemplateInstaller.InstalledTemplateFolder}' is not present in this " +
                             $"project; run '{CoreAIWebGlTemplateInstaller.MenuPath}' to install it.");

            CoreAIWebGlTemplateInstaller.TryResolvePackagedTemplateFolder(absoluteFolder: out string packaged,
                failure: out _);
            IReadOnlyList<string> expected = CoreAIWebGlTemplateInstaller.EnumerateTemplateFiles(folder: packaged);
            IReadOnlyList<string> actual = CoreAIWebGlTemplateInstaller.EnumerateTemplateFiles(folder: installed);

            CollectionAssert.AreEqual(expected: expected, actual: actual,
                message:
                $"The installed template drifted from the packaged one. Re-run '{CoreAIWebGlTemplateInstaller.MenuPath}' " +
                "after editing the copy inside the package - the package is the source of truth.");
            foreach (string relative in expected)
                FileAssert.AreEqual(
                    expected: new FileInfo(fileName: Path.Combine(path1: packaged, path2: relative)),
                    actual: new FileInfo(fileName: Path.Combine(path1: installed, path2: relative)),
                    message: $"'{relative}' differs between the packaged template and the installed one.");
        }

        [Test]
        public void CopyTemplateFolder_ReplacesTheDestinationInsteadOfMergingIntoIt()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiTemplateInstaller" + Path.GetRandomFileName());
            string source = Path.Combine(path1: root, path2: "source");
            string destination = Path.Combine(path1: root, path2: "destination");
            try
            {
                Directory.CreateDirectory(path: Path.Combine(path1: source, path2: "TemplateData"));
                File.WriteAllText(path: Path.Combine(path1: source, path2: "index.html"), contents: "current");
                File.WriteAllText(path: Path.Combine(path1: source, path2: "TemplateData", path3: "style.css"),
                    contents: "body{}");
                Directory.CreateDirectory(path: destination);
                File.WriteAllText(path: Path.Combine(path1: destination, path2: "index.html"), contents: "outdated");
                File.WriteAllText(path: Path.Combine(path1: destination, path2: "removed-in-a-later-version.js"),
                    contents: "stale");

                CoreAIWebGlTemplateInstaller.CopyTemplateFolder(sourceFolder: source, destinationFolder: destination);

                Assert.AreEqual(expected: "current",
                    actual: File.ReadAllText(path: Path.Combine(path1: destination, path2: "index.html")));
                Assert.AreEqual(expected: "body{}",
                    actual: File.ReadAllText(path: Path.Combine(path1: destination, path2: "TemplateData",
                        path3: "style.css")));
                Assert.IsFalse(
                    condition: File.Exists(path: Path.Combine(path1: destination,
                        path2: "removed-in-a-later-version.js")),
                    message: "A merge would leave files from an older template version behind and the installed " +
                             "copy would no longer be what the package ships.");
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public void EnumerateTemplateFiles_IgnoresTheMetaFilesUnityGeneratesForTheInstalledCopy()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiTemplateFiles" + Path.GetRandomFileName());
            try
            {
                Directory.CreateDirectory(path: root);
                File.WriteAllText(path: Path.Combine(path1: root, path2: "index.html"), contents: "x");
                File.WriteAllText(path: Path.Combine(path1: root, path2: "index.html.meta"), contents: "guid");

                CollectionAssert.AreEqual(
                    expected: new[] { "index.html" },
                    actual: CoreAIWebGlTemplateInstaller.EnumerateTemplateFiles(folder: root),
                    message: "Only the project copy has .meta files; comparing them would make the drift check " +
                             "fail for a reason that is not drift.");
            }
            finally
            {
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }
    }
}
