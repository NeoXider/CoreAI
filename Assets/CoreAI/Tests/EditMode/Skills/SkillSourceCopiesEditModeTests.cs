using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// One source of truth for the built-in skill texts: each skill is authored once as section files in
    /// <c>skill-sources/&lt;Skill&gt;/</c>, and its two shipped copies (the Unity Resources text and the built-in
    /// C# constant) are generated from it by <c>tools/generate_skills.py</c>. These tests fail when a copy and its
    /// source disagree, so a hand-edited copy or a section file the script was never run for is caught here.
    /// </summary>
    /// <remarks>
    /// <see cref="SkillSourceFolder.Compose"/> restates the generator's composition rule (documented in the
    /// script): every section opened by its marker line, the entry's <c>&lt;!-- sections --&gt;</c> line replaced
    /// by the section list. The rule is deliberately small enough to state twice; the negative twins below prove
    /// the check notices a difference.
    /// </remarks>
    public sealed class SkillSourceCopiesEditModeTests
    {
        private const string RbxApiFolder = "RbxApi";

        /// <summary>
        /// Every skill source folder, and always <c>RbxApi</c>: a checkout without sources (a package install)
        /// still gets a case, which then reports Ignored instead of the suite silently having none.
        /// </summary>
        private static IEnumerable<string> SkillFolders()
        {
            SortedSet<string> folders = new(comparer: StringComparer.Ordinal) { RbxApiFolder };
            string root = SkillSourceFolder.SourcesRoot;
            if (Directory.Exists(path: root))
                foreach (string path in Directory.GetDirectories(path: root))
                    folders.Add(item: Path.GetFileName(path: path));

            return folders;
        }

        private static SkillSourceFolder LoadOrIgnore(string skillFolder)
        {
            string folder = Path.Combine(path1: SkillSourceFolder.SourcesRoot, path2: skillFolder);
            if (!Directory.Exists(path: folder))
                Assert.Ignore(
                    message: "No skill-sources folder in this checkout (a package install ships only the copies).");

            return SkillSourceFolder.Load(folder: folder);
        }

        [TestCaseSource(sourceName: nameof(SkillFolders))]
        public void ShippedCopies_MatchTheirSource(string skillFolder)
        {
            SkillSourceFolder source = LoadOrIgnore(skillFolder: skillFolder);

            List<string> disagreements = source.Disagreements(
                resourcesText: SkillSourceFolder.ReadRepositoryText(relativePath: source.ResourcesPath),
                compiled: source.ReadCompiledConstants());

            Assert.IsEmpty(collection: disagreements, message: string.Join(separator: "\n", values: disagreements) +
                                                               "\nRun: python tools/generate_skills.py");
        }

        [TestCaseSource(sourceName: nameof(SkillFolders))]
        public void ShippedText_ParsesBackIntoTheSourceSections(string skillFolder)
        {
            SkillSourceFolder source = LoadOrIgnore(skillFolder: skillFolder);
            string shipped = SkillSourceFolder.ReadRepositoryText(relativePath: source.ResourcesPath);
            IReadOnlyList<KeyValuePair<string, string>> parsed = SkillSet.ParseSectionMarkup(text: shipped);

            if (source.Sections.Count == 1)
            {
                Assert.IsNull(anObject: parsed, message: "a one-file skill ships as that file alone, without markers");
                return;
            }

            CollectionAssert.AreEqual(expected: source.Sections.Select(s => s.Name).ToArray(),
                actual: parsed.Select(p => p.Key).ToArray(), message: "sections in file-name order");
            Assert.AreEqual(expected: source.EntryContent(), actual: parsed[index: 0].Value,
                message: "the entry with its section list");
            for (int i = 1; i < parsed.Count; i++)
                Assert.AreEqual(expected: source.Sections[index: i].Content, actual: parsed[index: i].Value,
                    message: "section " + parsed[index: i].Key);
        }

        [TestCaseSource(sourceName: nameof(SkillFolders))]
        public void SourceFolder_FollowsTheAuthoringRules(string skillFolder)
        {
            SkillSourceFolder source = LoadOrIgnore(skillFolder: skillFolder);

            foreach (SkillSourceFolder.Section section in source.Sections)
            {
                StringAssert.StartsWith(expected: "# ", actual: section.Content,
                    message: section.FileName + ": the first line is its summary");
                StringAssert.DoesNotContain(expected: "<!-- section:", actual: section.Content,
                    message: section.FileName);
            }

            int placeholders = source.Sections[index: 0].Content.Split(separator: '\n')
                .Count(line => line == SkillSourceFolder.Placeholder);
            Assert.AreEqual(expected: source.Sections.Count > 1 ? 1 : 0, actual: placeholders,
                message: "the entry holds exactly one '" + SkillSourceFolder.Placeholder +
                         "' line when there are sections");
        }

        [Test]
        public void Checker_ReportsAHandEditedResourcesCopy()
        {
            SkillSourceFolder source = LoadOrIgnore(skillFolder: "RbxApi");
            string edited = SkillSourceFolder.ReadRepositoryText(relativePath: source.ResourcesPath)
                .Replace(oldValue: "1 stud = 0.28 m", newValue: "1 stud = 0.3 m");

            List<string> disagreements =
                source.Disagreements(resourcesText: edited, compiled: source.ReadCompiledConstants());

            Assert.AreEqual(expected: 1, actual: disagreements.Count,
                message: "negative twin: a hand edit of one copy is reported");
            StringAssert.Contains(expected: source.ResourcesPath, actual: disagreements[index: 0]);
        }

        [Test]
        public void Checker_ReportsASectionFileTheScriptWasNotRunFor()
        {
            SkillSourceFolder source = LoadOrIgnore(skillFolder: "RbxApi");
            string scratch = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-skill-source-" + Guid.NewGuid().ToString(format: "N"));
            try
            {
                Directory.CreateDirectory(path: scratch);
                foreach (string file in Directory.GetFiles(path: source.Folder))
                    File.Copy(sourceFileName: file,
                        destFileName: Path.Combine(path1: scratch, path2: Path.GetFileName(path: file)));

                File.WriteAllText(path: Path.Combine(path1: scratch, path2: "99-extra.md"),
                    contents: "# A new section\nNEW_FACT\n",
                    encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                SkillSourceFolder added = SkillSourceFolder.Load(folder: scratch);

                List<string> disagreements = added.Disagreements(
                    resourcesText: SkillSourceFolder.ReadRepositoryText(relativePath: source.ResourcesPath),
                    compiled: source.ReadCompiledConstants());

                Assert.AreEqual(expected: 2, actual: disagreements.Count,
                    message: "negative twin: a new section file makes both copies stale until the script runs");
                StringAssert.Contains(expected: "- extra: A new section", actual: added.Compose(),
                    message: "the new section joins the entry's section list without editing the entry");
            }
            finally
            {
                if (Directory.Exists(path: scratch)) Directory.Delete(path: scratch, recursive: true);
            }
        }
    }

    /// <summary>One <c>skill-sources/&lt;Skill&gt;</c> folder: its manifest and its sections in file-name order.</summary>
    internal sealed class SkillSourceFolder
    {
        internal const string Placeholder = "<!-- sections -->";
        private static readonly Regex SectionFile = new(pattern: "^[0-9]{2}-([a-z0-9][a-z0-9-]*)\\.md$");

        private SkillSourceFolder(string folder, JObject manifest, List<Section> sections)
        {
            Folder = folder;
            Manifest = manifest;
            Sections = sections;
        }

        /// <summary>
        /// The repository root: the first folder at or above the working directory (Unity: the project) or the
        /// test binaries (the portable suite, whose working directory is set only after test discovery) that
        /// holds <c>tools/generate_skills.py</c>. Falls back to the working directory.
        /// </summary>
        internal static string RepositoryRoot
        {
            get
            {
                foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                    for (DirectoryInfo directory = new(path: start); directory != null; directory = directory.Parent)
                        if (File.Exists(path: Path.Combine(path1: directory.FullName, path2: "tools",
                                path3: "generate_skills.py")))
                            return directory.FullName;

                return Directory.GetCurrentDirectory();
            }
        }

        internal static string SourcesRoot => Path.Combine(path1: RepositoryRoot, path2: "skill-sources");

        internal string Folder { get; }
        internal JObject Manifest { get; }
        internal List<Section> Sections { get; }
        internal string SkillName => Manifest.Value<string>(key: "name");
        internal string ResourcesPath => Manifest.Value<string>(key: "resources");

        internal sealed class Section
        {
            internal Section(string fileName, string name, string content)
            {
                FileName = fileName;
                Name = name;
                Content = content;
            }

            internal string FileName { get; }
            internal string Name { get; }
            internal string Content { get; }
            internal string Title => Content.Split(separator: '\n')[0].Substring(startIndex: 2).Trim();
        }

        internal static SkillSourceFolder Load(string folder)
        {
            JObject manifest = JObject.Parse(json: ReadText(path: Path.Combine(path1: folder, path2: "skill.json")));
            List<Section> sections = new();
            foreach (string path in Directory.GetFiles(path: folder)
                         .OrderBy(p => Path.GetFileName(path: p), comparer: StringComparer.Ordinal))
            {
                string fileName = Path.GetFileName(path: path);
                if (fileName == "skill.json") continue;

                Match match = SectionFile.Match(input: fileName);
                Assert.IsTrue(condition: match.Success, message: fileName + ": section files are named NN-name.md");
                sections.Add(item: new Section(fileName: fileName, name: match.Groups[groupnum: 1].Value,
                    content: ReadText(path: path).TrimEnd(trimChar: '\n')));
            }

            Assert.IsNotEmpty(collection: sections, message: folder + " has no section files");
            return new SkillSourceFolder(folder: folder, manifest: manifest, sections: sections);
        }

        internal static string ReadRepositoryText(string relativePath)
        {
            string path = Path.Combine(path1: RepositoryRoot, path2: relativePath);
            Assert.IsTrue(condition: File.Exists(path: path), message: "missing generated copy " + relativePath);
            return Encoding.UTF8.GetString(bytes: File.ReadAllBytes(path: path));
        }

        private static string ReadText(string path)
        {
            return Encoding.UTF8.GetString(bytes: File.ReadAllBytes(path: path))
                .Replace(oldValue: "\r\n", newValue: "\n");
        }

        /// <summary>The entry document as shipped: its placeholder line replaced by the section list.</summary>
        internal string EntryContent()
        {
            if (Sections.Count == 1) return Sections[index: 0].Content;

            StringBuilder list = new();
            list.Append(value: "Sections (read_skill('").Append(value: SkillName)
                .Append(value: "', section='<name>')):");
            for (int i = 1; i < Sections.Count; i++)
                list.Append(value: "\n- ").Append(value: Sections[index: i].Name).Append(value: ": ")
                    .Append(value: Sections[index: i].Title);

            return Sections[index: 0].Content.Replace(oldValue: Placeholder, newValue: list.ToString());
        }

        /// <summary>The shipped skill text this source produces (see <c>tools/generate_skills.py</c>).</summary>
        internal string Compose()
        {
            if (Sections.Count == 1) return Sections[index: 0].Content + "\n";

            List<string> blocks = new();
            for (int i = 0; i < Sections.Count; i++)
            {
                string content = i == 0 ? EntryContent() : Sections[index: i].Content;
                blocks.Add(item: SkillSet.FormatSectionMarker(sectionName: Sections[index: i].Name) + "\n" + content +
                                 "\n");
            }

            return string.Join(separator: "\n", values: blocks);
        }

        /// <summary>The constants compiled into the built-in class this skill names (<c>csharpClass</c>).</summary>
        internal (string Name, string Description, string Instructions) ReadCompiledConstants()
        {
            Type type = typeof(SkillSet).Assembly.GetType(name: "CoreAI.Ai." +
                                                                Manifest.Value<string>(key: "csharpClass"));
            Assert.IsNotNull(anObject: type,
                message: "no built-in class " + Manifest.Value<string>(key: "csharpClass"));
            return ((string)Constant(type: type, name: "SkillName"),
                (string)Constant(type: type, name: "SkillDescription"),
                (string)Constant(type: type, name: "Instructions"));
        }

        private static object Constant(Type type, string name)
        {
            FieldInfo field = type.GetField(name: name, bindingAttr: BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(anObject: field, message: type.Name + "." + name);
            return field.GetRawConstantValue();
        }

        /// <summary>Every way the shipped copies differ from this source; empty when they agree.</summary>
        internal List<string> Disagreements(string resourcesText,
            (string Name, string Description, string Instructions) compiled)
        {
            string expected = Compose();
            List<string> problems = new();
            if (resourcesText != expected)
                problems.Add(item: ResourcesPath + " differs from " + SourceName() +
                                   FirstDifference(expected: expected, actual: resourcesText));

            if (compiled.Instructions != expected || compiled.Name != SkillName ||
                compiled.Description != Manifest.Value<string>(key: "description"))
                problems.Add(item: Manifest.Value<string>(key: "csharp") + " differs from " + SourceName() +
                                   FirstDifference(expected: expected, actual: compiled.Instructions));

            return problems;
        }

        private string SourceName()
        {
            return "skill-sources/" + Path.GetFileName(path: Folder);
        }

        private static string FirstDifference(string expected, string actual)
        {
            actual ??= "";
            int length = Math.Min(val1: expected.Length, val2: actual.Length);
            int index = 0;
            while (index < length && expected[index: index] == actual[index: index]) index++;

            if (index == length && expected.Length == actual.Length) return "";

            int line = expected.Take(count: index).Count(ch => ch == '\n') + 1;
            return " (first difference at line " + line + ")";
        }
    }
}
