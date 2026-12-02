using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using CoreAI.Composition;
using CoreAI.Features.Audit;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Lua;
using CoreAI.Infrastructure.World;
using CoreAI.Tests.PlayMode;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The single storage root every default CoreAI store resolves from, the test-run redirect that
    /// keeps tests out of the developer's saves, and the guard that keeps the engine data path from
    /// being read anywhere else.
    /// <para>
    /// WHY this exists: a full EditMode run deleted five world autosave packages from the developer's
    /// persistent data folder and a hermetic PlayMode run overwrote the world snapshot, appended to the
    /// audit log and seeded sample mods there. Sixteen runtime files computed their default from the
    /// engine path directly, so isolating one store at a time always missed one.
    /// </para>
    /// </summary>
    public sealed class CoreAiStorageRootEditModeTests
    {
        private string _ownedRoot;

        [SetUp]
        public void SetUp()
        {
            _ownedRoot = Path.Combine(path1: Path.GetTempPath(),
                path2: "cai-root-" + Guid.NewGuid().ToString(format: "N").Substring(startIndex: 0, length: 10));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _ownedRoot)) Directory.Delete(path: _ownedRoot, recursive: true);
        }

        [Test]
        public void TestRun_RedirectsTheRootToAnOwnedTemporaryDirectoryOutsideTheEngineDataPath()
        {
            Assert.IsTrue(condition: CoreAiStorageRoot.IsOverridden,
                message: "Every test run must redirect the storage root before the first test starts.");
            string root = Path.GetFullPath(path: CoreAiStorageRoot.PersistentDataRoot);
            Assert.IsTrue(condition: CoreAiTestStorageRootRunCallback.IsOwnedRunRoot(root: root),
                message: "The active root must be the run callback's own temporary directory: " + root);
            Assert.IsFalse(
                condition: IsUnder(path: root, root: Path.GetFullPath(path: CoreAiStorageRoot.EngineDefaultRoot)),
                message: "The test root must not sit inside the developer's persistent data path.");
            Assert.IsFalse(
                condition: IsUnder(path: Path.GetFullPath(path: CoreAiStorageRoot.EngineDefaultRoot), root: root),
                message: "The developer's persistent data path must not sit inside the test root either.");
            Assert.LessOrEqual(arg1: root.Length,
                arg2: Path.GetFullPath(path: CoreAiStorageRoot.EngineDefaultRoot).Length,
                message: "The test root must not be longer than the engine default, or Windows path budgets in the " +
                         "mod source store would reject paths in tests that production accepts.");
        }

        [Test]
        public void DefaultStores_BuiltByATest_LandUnderTheRedirectedRoot()
        {
            IGameLogger logger = GameLoggerUnscopedFallback.Instance;
            using (CoreAiStorageRoot.Override(rootDirectory: _ownedRoot))
            {
                string coreAi = Path.Combine(path1: _ownedRoot, path2: CoreAiPersistentPaths.RootFolderName);

                using (WorldStateManager world = new(logger: logger))
                {
                    AssertUnder(root: coreAi, path: world.SaveFilePath, store: "WorldStateManager");
                }

                using (AuditLogWriter audit = new())
                {
                    AssertUnder(root: coreAi, path: audit.FilePath, store: "AuditLogWriter");
                }

                FileTokenCalibrationStore calibration = new();
                calibration.SaveScale(modelKey: "storage-root-probe", scale: 1.25);
                AssertUnder(root: coreAi, path: calibration.StoragePath, store: "FileTokenCalibrationStore");
                Assert.IsTrue(condition: File.Exists(path: calibration.StoragePath),
                    message: "A token calibration write must land at its path.");

                FileLlmEndpointRegistryStore endpoints = new();
                endpoints.Save(state: new LlmEndpointRegistryState());
                AssertUnder(root: coreAi, path: endpoints.StoragePath, store: "FileLlmEndpointRegistryStore");
                Assert.IsTrue(condition: File.Exists(path: endpoints.StoragePath),
                    message: "An endpoint registry write must land at its path.");

                FileLuaScriptVersionStore scripts = new(logger: logger);
                AssertUnder(root: coreAi, path: scripts.StoragePath, store: "FileLuaScriptVersionStore");

                FileDataOverlayVersionStore overlays = new(logger: logger);
                AssertUnder(root: coreAi, path: overlays.StoragePath, store: "FileDataOverlayVersionStore");

                using (FileSkillStore skills = new())
                {
                    AssertUnder(root: coreAi, path: skills.StoragePath, store: "FileSkillStore");
                }

                using (FileAgentMemoryStore memory = new())
                {
                    AssertUnder(root: coreAi, path: memory.StoragePath, store: "FileAgentMemoryStore");
                }
            }

            Assert.IsTrue(
                condition: Directory.Exists(path: Path.Combine(path1: _ownedRoot,
                    path2: CoreAiPersistentPaths.RootFolderName)),
                message: "The probe writes must have created the CoreAI folder under the redirected root.");
        }

        [Test]
        public void DefaultWorldSnapshotPath_FollowsTheRedirectedRoot()
        {
            using (CoreAiStorageRoot.Override(rootDirectory: _ownedRoot))
            {
                Assert.AreEqual(
                    expected: Path.GetFullPath(path: Path.Combine(path1: _ownedRoot,
                        path2: CoreAiPersistentPaths.RootFolderName,
                        path3: CoreAiPersistentPaths.WorldState, path4: "world_state.json")),
                    actual: Path.GetFullPath(path: WorldStateManager.DefaultSaveFilePath()));
            }
        }

        [Test]
        public void Override_NestsAndRestoresScopesInAnyDisposalOrder()
        {
            string outer = CoreAiStorageRoot.PersistentDataRoot;
            string first = Path.Combine(path1: _ownedRoot, path2: "first");
            string second = Path.Combine(path1: _ownedRoot, path2: "second");

            IDisposable firstScope = CoreAiStorageRoot.Override(rootDirectory: first);
            IDisposable secondScope = CoreAiStorageRoot.Override(rootDirectory: second);
            Assert.AreEqual(expected: Path.GetFullPath(path: second), actual: CoreAiStorageRoot.PersistentDataRoot);

            firstScope.Dispose();
            Assert.AreEqual(expected: Path.GetFullPath(path: second), actual: CoreAiStorageRoot.PersistentDataRoot,
                message: "Disposing an outer scope first must not drop the inner one.");

            secondScope.Dispose();
            Assert.AreEqual(expected: outer, actual: CoreAiStorageRoot.PersistentDataRoot,
                message: "Disposing every scope this test opened must restore the run's root.");

            secondScope.Dispose();
            Assert.AreEqual(expected: outer, actual: CoreAiStorageRoot.PersistentDataRoot,
                message: "A second Dispose is a no-op.");
            Assert.IsFalse(condition: Directory.Exists(path: first),
                message: "Override must not create the directory.");
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        [TestCase(arg: "relative/root")]
        public void Override_RejectsEmptyAndRelativeRoots(string root)
        {
            string before = CoreAiStorageRoot.PersistentDataRoot;
            Assert.Throws<ArgumentException>(() => CoreAiStorageRoot.Override(rootDirectory: root));
            Assert.AreEqual(expected: before, actual: CoreAiStorageRoot.PersistentDataRoot);
        }

        [Test]
        public void Override_RejectsTraversalSegments()
        {
            Assert.Throws<ArgumentException>(() =>
                CoreAiStorageRoot.Override(rootDirectory: _ownedRoot + Path.DirectorySeparatorChar + ".." +
                                                          Path.DirectorySeparatorChar + "escape"));
        }

        [Test]
        public void Combine_RejectsRootedTraversalAndEmptySegments()
        {
            Assert.Throws<ArgumentException>(() => CoreAiStorageRoot.Combine(Path.GetTempPath()));
            Assert.Throws<ArgumentException>(() => CoreAiStorageRoot.Combine("Skills", ".."));
            Assert.Throws<ArgumentException>(() => CoreAiStorageRoot.Combine("a/../b"));
            Assert.Throws<ArgumentException>(() => CoreAiStorageRoot.Combine(""));
            Assert.Throws<ArgumentNullException>(() => CoreAiStorageRoot.Combine(segments: null));
            Assert.AreEqual(
                expected: Path.Combine(path1: CoreAiStorageRoot.CoreAiDirectory, path2: "Skills", path3: "x.json"),
                actual: CoreAiStorageRoot.Combine("Skills", "x.json"));
        }

        /// <summary>Package roots scanned by the guard, relative to the project's Assets folder.</summary>
        private static readonly string[] GuardedRoots =
        {
            "CoreAI",
            "CoreAiUnity",
            "CoreAIMods",
            "CoreAIMcp",
            "CoreAIMirror",
            "CoreAIHub",
            "CoreAIBenchmark",
            "CoreAI.Demos",
            "_exampleGame"
        };

        /// <summary>
        /// Files allowed to read the engine data path, each with the reason. Everything else goes
        /// through <see cref="CoreAiStorageRoot"/>.
        /// </summary>
        private static readonly Dictionary<string, string> EngineDataPathReaders = new(comparer: StringComparer.Ordinal)
        {
            [key: "CoreAiUnity/Runtime/Source/Infrastructure/CoreAiStorageRoot.cs"] =
                "the provider itself: its default is the engine data path",
            [key: "CoreAiUnity/Tests/PlayMode/Shared/CoreAiTestStorageRootRunCallback.cs"] =
                "reads it only to refuse a temporary folder that would sit inside the developer's saves"
        };

        private static readonly Regex EngineDataPathIdentifier = new(pattern: @"\bpersistentDataPath\b");

        [Test]
        public void Sources_ReadTheEngineDataPathOnlyThroughTheStorageRoot()
        {
            List<string> violations = new();
            foreach (string file in GuardedSourceFiles())
            {
                string relative = ToRelative(file: file);
                if (EngineDataPathReaders.ContainsKey(key: relative)) continue;

                string[] lines = StripCommentsAndStrings(source: File.ReadAllText(path: file, encoding: Encoding.UTF8))
                    .Split(separator: '\n');
                for (int index = 0; index < lines.Length; index++)
                    if (EngineDataPathIdentifier.IsMatch(input: lines[index]))
                        violations.Add(item: $"{relative}:{index + 1}: {lines[index].Trim()}");
            }

            Assert.IsEmpty(collection: violations,
                message:
                "Code outside CoreAiStorageRoot reads the engine persistent data path. Build store paths with " +
                "CoreAiStorageRoot.Combine so a host or the test run can redirect every store at once; a " +
                "direct read is how tests wrote into the developer's saves.\n" +
                string.Join(separator: "\n", values: violations));
        }

        [Test]
        public void EngineDataPathReaderAllowlist_NamesOnlyFilesThatStillExist()
        {
            List<string> stale = EngineDataPathReaders.Keys
                .Where(relative => !File.Exists(path: Path.Combine(path1: Application.dataPath, path2: relative)))
                .ToList();

            Assert.IsEmpty(collection: stale,
                message: "Allowlist entries point at files that no longer exist: " +
                         string.Join(separator: ", ", values: stale));
        }

        [Test]
        public void Guard_SeesReadsInCodeAndInterpolationButNotInCommentsOrStrings()
        {
            string source =
                "// Application.persistentDataPath in a line comment\n" +
                "/* Application.persistentDataPath in a block comment */\n" +
                "string a = \"Application.persistentDataPath in a string\";\n" +
                "string b = @\"verbatim \"\" persistentDataPath\";\n" +
                "char c = '\"';\n" +
                "string d = $\"{Application.persistentDataPath}/x\";\n" +
                "string e = Application.persistentDataPath;\n";

            string[] lines = StripCommentsAndStrings(source: source).Split(separator: '\n');
            int[] hits = Enumerable.Range(start: 0, count: lines.Length)
                .Where(index => EngineDataPathIdentifier.IsMatch(input: lines[index]))
                .Select(index => index + 1)
                .ToArray();

            CollectionAssert.AreEqual(expected: new[] { 6, 7 }, actual: hits);
        }

        private static IEnumerable<string> GuardedSourceFiles()
        {
            foreach (string root in GuardedRoots)
            {
                string full = Path.Combine(path1: Application.dataPath, path2: root);
                if (!Directory.Exists(path: full)) continue;

                foreach (string file in Directory.EnumerateFiles(path: full, searchPattern: "*.cs",
                             searchOption: SearchOption.AllDirectories))
                    yield return file;
            }
        }

        private static string ToRelative(string file)
        {
            string assets = Path.GetFullPath(path: Application.dataPath).Replace(oldChar: '\\', newChar: '/')
                .TrimEnd(trimChar: '/') + "/";
            return Path.GetFullPath(path: file).Replace(oldChar: '\\', newChar: '/')
                .Substring(startIndex: assets.Length);
        }

        /// <summary>
        /// Blanks comments and literal text while keeping line breaks and the code inside interpolation
        /// holes, so a read hidden in <c>$"{...}"</c> is still seen and a mention in prose is not.
        /// </summary>
        internal static string StripCommentsAndStrings(string source)
        {
            StringBuilder output = new(capacity: source.Length);
            Stack<bool> interpolationVerbatim = new();
            Stack<int> braceDepth = new();
            int index = 0;
            while (index < source.Length)
            {
                char current = source[index: index];
                char next = index + 1 < source.Length ? source[index: index + 1] : '\0';

                if (braceDepth.Count > 0 && current == '}' && braceDepth.Peek() == 0)
                {
                    braceDepth.Pop();
                    bool verbatim = interpolationVerbatim.Pop();
                    output.Append(value: ' ');
                    index = SkipStringBody(source: source, index: index + 1, verbatim: verbatim, interpolated: true,
                        output: output, interpolationVerbatim: interpolationVerbatim,
                        braceDepth: braceDepth);
                    continue;
                }

                if (braceDepth.Count > 0 && (current == '{' || current == '}'))
                {
                    int depth = braceDepth.Pop();
                    braceDepth.Push(item: current == '{' ? depth + 1 : depth - 1);
                    output.Append(value: current);
                    index++;
                    continue;
                }

                if (current == '/' && next == '/')
                {
                    while (index < source.Length && source[index: index] != '\n') index++;

                    continue;
                }

                if (current == '/' && next == '*')
                {
                    index += 2;
                    while (index < source.Length &&
                           !(source[index: index] == '*' && index + 1 < source.Length &&
                             source[index: index + 1] == '/'))
                    {
                        output.Append(value: source[index: index] == '\n' ? '\n' : ' ');
                        index++;
                    }

                    index += 2;
                    continue;
                }

                if (current == '\'')
                {
                    output.Append(value: ' ');
                    index++;
                    while (index < source.Length && source[index: index] != '\'' && source[index: index] != '\n')
                        index += source[index: index] == '\\' ? 2 : 1;

                    index++;
                    continue;
                }

                bool interpolated = false;
                bool isVerbatim = false;
                int start = index;
                while (start < source.Length && (source[index: start] == '$' || source[index: start] == '@'))
                {
                    interpolated |= source[index: start] == '$';
                    isVerbatim |= source[index: start] == '@';
                    start++;
                }

                if (start < source.Length && source[index: start] == '"' && (start > index || current == '"'))
                {
                    output.Append(value: ' ');
                    index = SkipStringBody(source: source, index: start + 1, verbatim: isVerbatim,
                        interpolated: interpolated, output: output, interpolationVerbatim: interpolationVerbatim,
                        braceDepth: braceDepth);
                    continue;
                }

                output.Append(value: current);
                index++;
            }

            return output.ToString();
        }

        private static int SkipStringBody(string source, int index, bool verbatim, bool interpolated,
            StringBuilder output, Stack<bool> interpolationVerbatim, Stack<int> braceDepth)
        {
            while (index < source.Length)
            {
                char current = source[index: index];
                char next = index + 1 < source.Length ? source[index: index + 1] : '\0';
                if (!verbatim && current == '\\')
                {
                    index += 2;
                    continue;
                }

                if (current == '"')
                {
                    if (verbatim && next == '"')
                    {
                        index += 2;
                        continue;
                    }

                    return index + 1;
                }

                if (interpolated && current == '{')
                {
                    if (next == '{')
                    {
                        index += 2;
                        continue;
                    }

                    interpolationVerbatim.Push(item: verbatim);
                    braceDepth.Push(item: 0);
                    output.Append(value: ' ');
                    return index + 1;
                }

                if (current == '\n')
                {
                    output.Append(value: '\n');
                    if (!verbatim) return index + 1;
                }

                index++;
            }

            return index;
        }

        private static void AssertUnder(string root, string path, string store)
        {
            Assert.IsTrue(condition: IsUnder(path: Path.GetFullPath(path: path), root: Path.GetFullPath(path: root)),
                message: $"{store} resolved '{path}', outside the redirected root '{root}'.");
        }

        private static bool IsUnder(string path, string root)
        {
            string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                    + Path.DirectorySeparatorChar;
            string normalizedPath = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                    + Path.DirectorySeparatorChar;
            return normalizedPath.StartsWith(value: normalizedRoot, comparisonType: StringComparison.OrdinalIgnoreCase);
        }
    }
}
