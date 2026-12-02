using System.IO;
using CoreAI.Tests.EditMode;
using NUnit.Framework;
using UnityEditor;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Covers <see cref="GameCreationBenchmarkLauncher.DeleteRun"/>/<c>DeleteAllRuns</c> file cleanup.</summary>
    public sealed class GameCreationBenchmarkLauncherEditModeTests
    {
        private string _tempDir;

        private readonly string[] _groupPrefs =
        {
            GameCreationBenchmarkLauncher.PrefG1,
            GameCreationBenchmarkLauncher.PrefG2,
            GameCreationBenchmarkLauncher.PrefG3,
            GameCreationBenchmarkLauncher.PrefG4,
            GameCreationBenchmarkLauncher.PrefG5,
            GameCreationBenchmarkLauncher.PrefG6,
            GameCreationBenchmarkLauncher.PrefG7,
            GameCreationBenchmarkLauncher.PrefG8
        };

        private readonly System.Collections.Generic.Dictionary<string, bool> _savedValues = new();
        private readonly System.Collections.Generic.HashSet<string> _existingPrefs = new();

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiBenchmarkLauncherTests_" + Path.GetRandomFileName());
            Directory.CreateDirectory(path: _tempDir);
            foreach (string pref in _groupPrefs)
            {
                if (EditorPrefs.HasKey(key: pref))
                {
                    _existingPrefs.Add(item: pref);
                    _savedValues[key: pref] = EditorPrefs.GetBool(key: pref);
                }

                EditorPrefs.DeleteKey(key: pref);
            }
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _tempDir)) Directory.Delete(path: _tempDir, recursive: true);

            foreach (string pref in _groupPrefs)
            {
                EditorPrefs.DeleteKey(key: pref);
                if (_existingPrefs.Contains(item: pref)) EditorPrefs.SetBool(key: pref, value: _savedValues[key: pref]);
            }

            _existingPrefs.Clear();
            _savedValues.Clear();
        }

        [Test]
        public void DeleteRun_RemovesCompanionArtifacts_NotJustJsonAndMd()
        {
            const string stem = "BENCHMARK_20260701_162831_qwen3.5-4b-mtp";
            string jsonPath = Path.Combine(path1: _tempDir, path2: stem + ".json");
            string mdPath = Path.Combine(path1: _tempDir, path2: stem + ".md");
            string svgPath = Path.Combine(path1: _tempDir, path2: stem + ".svg");
            string heroPath = Path.Combine(path1: _tempDir, path2: stem + "_g6_free_build_hero.png");
            string cardPath = Path.Combine(path1: _tempDir, path2: stem + "_modelcard.png");
            string scenarioPngPath = Path.Combine(path1: _tempDir, path2: stem + "_g1_spawn_arena.png");

            foreach (string path in new[] { jsonPath, mdPath, svgPath, heroPath, cardPath, scenarioPngPath })
                File.WriteAllText(path: path, contents: "x");

            bool deleted = GameCreationBenchmarkLauncher.DeleteRun(
                entry: new GameCreationBenchmarkLauncher.RunEntry { JsonPath = jsonPath, MdPath = mdPath });

            Assert.IsTrue(condition: deleted);
            foreach (string path in new[] { jsonPath, mdPath, svgPath, heroPath, cardPath, scenarioPngPath })
                Assert.IsFalse(condition: File.Exists(path: path),
                    message: $"Expected '{path}' to be deleted alongside the run.");
        }

        [Test]
        public void DeleteRun_DoesNotTouchAnotherRunWithASimilarStem()
        {
            const string stemA = "BENCHMARK_20260701_162831_qwen3.5-4b-mtp";
            // A distinct run whose stem starts with the same characters plus a suffix - must survive.
            const string stemB = "BENCHMARK_20260701_162831_qwen3.5-4b-mtp-v2";

            string jsonA = Path.Combine(path1: _tempDir, path2: stemA + ".json");
            string mdA = Path.Combine(path1: _tempDir, path2: stemA + ".md");
            string jsonB = Path.Combine(path1: _tempDir, path2: stemB + ".json");
            string mdB = Path.Combine(path1: _tempDir, path2: stemB + ".md");

            foreach (string path in new[] { jsonA, mdA, jsonB, mdB }) File.WriteAllText(path: path, contents: "x");

            GameCreationBenchmarkLauncher.DeleteRun(
                entry: new GameCreationBenchmarkLauncher.RunEntry { JsonPath = jsonA, MdPath = mdA });

            Assert.IsFalse(condition: File.Exists(path: jsonA));
            Assert.IsFalse(condition: File.Exists(path: mdA));
            Assert.IsTrue(condition: File.Exists(path: jsonB),
                message: "An unrelated run with a similar stem must not be deleted.");
            Assert.IsTrue(condition: File.Exists(path: mdB),
                message: "An unrelated run with a similar stem must not be deleted.");
        }

        [Test]
        public void DeleteRun_NullEntry_ReturnsFalse()
        {
            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.DeleteRun(entry: null));
        }

        [Test]
        public void GroupsCsv_AllEightGroupsOn_ReturnsEmptyMeaningAllGroups()
        {
            Assert.AreEqual(expected: "", actual: GameCreationBenchmarkLauncher.GroupsCsv(
                g1: true, g2: true, g3: true, g4: true, g5: true, g6: true, g7: true, g8: true));
        }

        [Test]
        public void GroupsCsv_NoGroupsOn_ReturnsEmptyMeaningAllGroups()
        {
            Assert.AreEqual(expected: "", actual: GameCreationBenchmarkLauncher.GroupsCsv(
                g1: false, g2: false, g3: false, g4: false, g5: false, g6: false, g7: false, g8: false));
        }

        [Test]
        public void GroupsCsv_SubsetKeepsG8WhenSelected()
        {
            string csv = GameCreationBenchmarkLauncher.GroupsCsv(
                g1: true, g2: false, g3: false, g4: false, g5: false, g6: false, g7: false, g8: true);

            StringAssert.Contains(expected: "G1", actual: csv);
            StringAssert.Contains(expected: "G8", actual: csv,
                message: "Unchecking another group must not silently drop G8 from a subset run.");
            StringAssert.DoesNotContain(expected: "G2", actual: csv);
        }

        [Test]
        public void GroupsCsv_SubsetWithoutG8_ExcludesItExplicitly()
        {
            string csv = GameCreationBenchmarkLauncher.GroupsCsv(
                g1: true, g2: true, g3: false, g4: false, g5: false, g6: false, g7: false, g8: false);

            StringAssert.Contains(expected: "G1", actual: csv);
            StringAssert.Contains(expected: "G2", actual: csv);
            StringAssert.DoesNotContain(expected: "G8", actual: csv);
        }

        [Test]
        public void GroupsCsv_OnlyG8_ReturnsJustG8()
        {
            Assert.AreEqual(expected: "G8", actual: GameCreationBenchmarkLauncher.GroupsCsv(
                g1: false, g2: false, g3: false, g4: false, g5: false, g6: false, g7: false, g8: true));
        }

        [Test]
        public void GroupsCsv_AllOnExceptG8_IsNoLongerTreatedAsAllGroups()
        {
            string csv = GameCreationBenchmarkLauncher.GroupsCsv(
                g1: true, g2: true, g3: true, g4: true, g5: true, g6: true, g7: true, g8: false);

            Assert.AreNotEqual(expected: "", actual: csv,
                message: "Seven groups on with G8 off is a real subset, not the 'all groups' empty CSV.");
            StringAssert.DoesNotContain(expected: "G8", actual: csv);
        }

        [Test]
        public void LoadSavedG8Preference_UnsetWithNoPriorKeys_ExcludesG8()
        {
            // WHY: A fresh config effectively runs G1-G5 (G6/G7 consumer defaults are off) - the
            // pre-toggle launcher emitted a non-empty CSV for it, so G8 never ran and must not
            // appear after migration.
            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }

        [Test]
        public void LoadSavedG8Preference_UnsetWithAllSevenEnabled_IncludesG8()
        {
            foreach (string pref in _groupPrefs)
                if (pref != GameCreationBenchmarkLauncher.PrefG8)
                    EditorPrefs.SetBool(key: pref, value: true);

            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }

        [Test]
        public void LoadSavedG8Preference_UnsetWithSubset_ExcludesG8()
        {
            for (int i = 0; i < 7; i++) EditorPrefs.SetBool(key: _groupPrefs[i], value: i < 5);

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }

        [Test]
        public void LoadSavedG8Preference_UnsetWithOnlyG6Disabled_ExcludesG8()
        {
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG6, value: false);

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }

        [Test]
        public void LoadSavedG8Preference_UnsetWithG6AndG7Enabled_IncludesG8()
        {
            // WHY: G1-G5 default on; explicitly enabling G6+G7 makes all seven effectively on -
            // the pre-toggle empty-CSV full run that implicitly included G8.
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG6, value: true);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG7, value: true);

            Assert.IsTrue(condition: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }

        [Test]
        public void LoadSavedG8Preference_UnsetWithOnlyG6Enabled_ExcludesG8()
        {
            // WHY: G7 stays effectively off (consumer default) - still a subset, no G8.
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG6, value: true);

            Assert.IsFalse(condition: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public void LoadSavedG8Preference_ExplicitValueAlwaysWins(bool expected)
        {
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG1, value: !expected);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG8, value: expected);

            Assert.AreEqual(expected: expected, actual: GameCreationBenchmarkLauncher.LoadSavedG8Preference());
        }
    }
}
