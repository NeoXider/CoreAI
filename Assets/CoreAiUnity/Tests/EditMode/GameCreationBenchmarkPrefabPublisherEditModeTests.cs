using System;
using System.IO;
using System.Collections.Generic;
using CoreAI.Benchmarking;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class GameCreationBenchmarkPrefabPublisherEditModeTests
    {
        [Test]
        public void Publication_RewritesCheckpointAndEmbeddedImportedReportPaths()
        {
            const string source = "Assets/Benchmark/model/castle.prefab";
            const string destination = "Assets/Benchmark/Published/2026-10-16/model/castle.prefab";
            JObject row = new()
                { [propertyName: "castlePrefabPath"] = source, [propertyName: "notes"] = "Preserved evidence" };
            JObject state = new()
            {
                [propertyName: "Results"] = new JArray(content: new JObject
                {
                    [propertyName: "CastlePrefabPath"] = source,
                    [propertyName: "ImportedSessionMarkdown"] = "Kept evidence [prefab](" + source + ")",
                    [propertyName: "ImportedJson"] = row.ToString(formatting: Newtonsoft.Json.Formatting.None)
                })
            };
            Dictionary<string, string> moved = new() { [key: source] = destination };
            Assert.IsTrue(
                condition: GameCreationBenchmarkPrefabPublisher.RewriteRecordedPaths(state: state, moved: moved));
            Assert.AreEqual(expected: destination,
                actual: (string)state[propertyName: "Results"][key: 0][key: "CastlePrefabPath"]);
            Assert.AreEqual(expected: "Kept evidence [prefab](" + destination + ")",
                actual: (string)state[propertyName: "Results"][key: 0][key: "ImportedSessionMarkdown"]);
            JObject imported =
                BenchmarkJson.ParseObject(json: (string)state[propertyName: "Results"][key: 0][key: "ImportedJson"]);
            Assert.AreEqual(expected: destination, actual: (string)imported[propertyName: "castlePrefabPath"]);
            Assert.AreEqual(expected: "Preserved evidence", actual: (string)imported[propertyName: "notes"]);
            Assert.IsFalse(
                condition: GameCreationBenchmarkPrefabPublisher.RewriteRecordedPaths(state: state, moved: moved));
        }

        [Test]
        public void Publication_TextPatchPreservesEveryUnrelatedByteIncludingEmbeddedEvidence()
        {
            const string source = "Assets/Benchmark/target/castle.prefab";
            const string destination = "Assets/Benchmark/Published/2026-10-16/target/castle.prefab";
            const string row =
                "{  \"timestampUtc\" : \"2026-10-15T17:48:50.1764570Z\", \"latency\":7.1137000000000006, " +
                "\"notes\":\"escaped \\u0065vidence and a\\/b\", \"castlePrefabPath\":\"" + source + "\" }";
            string state = "{\n  \"Results\" : [ { \"ImportedJson\" : " +
                           Newtonsoft.Json.JsonConvert.ToString(value: row) +
                           ", \"ImportedSessionMarkdown\" : " +
                           Newtonsoft.Json.JsonConvert.ToString(value: "\n### G6\n[Castle](" + source + ")\n\n") +
                           ", \"CastlePrefabPath\":\"" + source + "\" } ], \"unchanged\":7.1137000000000006 }\n";
            Dictionary<string, string> moved = new() { [key: source] = destination };
            Assert.AreEqual(expected: row.Replace(oldValue: source, newValue: destination),
                actual: GameCreationBenchmarkPrefabPublisher.RewriteRecordedPaths(json: row, moved: moved));
            string rewritten = GameCreationBenchmarkPrefabPublisher.RewriteRecordedPaths(json: state, moved: moved);
            Assert.AreEqual(expected: state.Replace(oldValue: source, newValue: destination), actual: rewritten);
            Assert.AreEqual(expected: rewritten,
                actual: GameCreationBenchmarkPrefabPublisher.RewriteRecordedPaths(json: rewritten, moved: moved));
        }

        [Test]
        public void Publication_TextPatchUnderstandsEscapedPathWithoutNormalizingOtherEscapes()
        {
            const string source = "Assets/Benchmark/target/castle.prefab";
            const string destination = "Assets/Benchmark/Published/date/target/castle.prefab";
            string original = "{\"notes\":\"a\\/b\\u0020c\",\"castlePrefabPath\":\"" +
                              source.Replace(oldValue: "/", newValue: "\\/") +
                              "\"}";
            string expected = "{\"notes\":\"a\\/b\\u0020c\",\"castlePrefabPath\":\"" + destination + "\"}";
            Assert.AreEqual(expected: expected, actual: GameCreationBenchmarkPrefabPublisher.RewriteRecordedPaths(
                json: original,
                moved: new Dictionary<string, string> { [key: source] = destination }));
        }

        [Test]
        public void Publication_RecoversInterruptedMovesRepairsBothReportsAndIsIdempotent()
        {
            string directory =
                Path.Combine(path1: Path.GetTempPath(),
                    path2: "CoreAiPublishRecovery_" + Guid.NewGuid().ToString(format: "N"));
            string reports = Path.Combine(path1: directory, path2: "reports");
            string scratch = Path.Combine(path1: directory, path2: "scratch").Replace(oldChar: '\\', newChar: '/');
            string source = scratch + "/target/castle.prefab";
            string material = scratch + "/target/Materials/m_castle.mat";
            string texture = scratch + "/target/Materials/Textures/t_castle.asset";
            string destination = scratch + "/Published/2026-10-16/target/castle.prefab";
            string destinationMaterial = scratch + "/Published/2026-10-16/target/Materials/m_castle.mat";
            string destinationTexture = scratch + "/Published/2026-10-16/target/Materials/Textures/t_castle.asset";
            const string prefabGuid = "1a3ecdbfc2db4cdcb17e7dc4a1c1342d";
            const string materialGuid = "2a3ecdbfc2db4cdcb17e7dc4a1c1342d";
            const string textureGuid = "3a3ecdbfc2db4cdcb17e7dc4a1c1342d";
            try
            {
                Directory.CreateDirectory(path: Path.GetDirectoryName(path: texture));
                Directory.CreateDirectory(path: reports);
                File.WriteAllText(path: source, contents: "material: {guid: " + materialGuid + "}\n");
                File.WriteAllText(path: source + ".meta", contents: "guid: " + prefabGuid + "\n");
                File.WriteAllText(path: material, contents: "texture: {guid: " + textureGuid + "}\n");
                File.WriteAllText(path: material + ".meta", contents: "guid: " + materialGuid + "\n");
                File.WriteAllText(path: texture, contents: "texture contents");
                File.WriteAllText(path: texture + ".meta", contents: "guid: " + textureGuid + "\n");
                string json = Path.Combine(path1: reports, path2: "BENCHMARK_run_model__target.json");
                string markdown = Path.ChangeExtension(path: json, extension: ".md");
                string originalJson = "{\n  \"metadata\":{\"timestampUtc\":\"2026-10-15T17:48:50.1764570Z\"}, " +
                                      "\"precise\":7.1137000000000006,\n  \"results\":[{\"castlePrefabPath\":\"" +
                                      source + "\"}]\n}\n";
                string originalMarkdown = "[Castle](" + source + ")\n";
                File.WriteAllText(path: json, contents: originalJson);
                File.WriteAllText(path: markdown, contents: originalMarkdown);
                string journal = Path.Combine(path1: reports, path2: ".runs", path3: "run",
                    path4: "publish-2026-10-16.json");
                Directory.CreateDirectory(path: Path.GetDirectoryName(path: journal));
                File.WriteAllText(path: journal, contents: new JObject
                {
                    [propertyName: "completed"] = false,
                    [propertyName: "moves"] = new JArray(
                        new JObject
                        {
                            [propertyName: "source"] = texture, [propertyName: "destination"] = destinationTexture,
                            [propertyName: "guid"] = textureGuid
                        },
                        new JObject
                        {
                            [propertyName: "source"] = material, [propertyName: "destination"] = destinationMaterial,
                            [propertyName: "guid"] = materialGuid
                        },
                        new JObject
                        {
                            [propertyName: "source"] = source, [propertyName: "destination"] = destination,
                            [propertyName: "guid"] = prefabGuid
                        })
                }.ToString());
                string statePath =
                    Path.Combine(path1: Path.GetDirectoryName(path: journal), path2: "target.state.json");
                string originalState = "{ \"Results\" : [{ \"CastlePrefabPath\":\"" + source +
                                       "\", \"ImportedJson\":" +
                                       Newtonsoft.Json.JsonConvert.ToString(value: originalJson) +
                                       "}], \"precise\":7.1137000000000006 }\n";
                File.WriteAllText(path: statePath, contents: originalState);
                Directory.CreateDirectory(path: Path.GetDirectoryName(path: destinationTexture));
                File.Move(sourceFileName: texture, destFileName: destinationTexture);
                File.Move(sourceFileName: texture + ".meta", destFileName: destinationTexture + ".meta");
                File.Move(sourceFileName: material, destFileName: destinationMaterial);
                IReadOnlyDictionary<string, string> moved = GameCreationBenchmarkPrefabPublisher.PublishCastlePrefabs(
                    runId: "run", dateFolder: "2026-10-16", reportDirectory: reports, scratchDirectory: scratch,
                    useAssetDatabase: false);
                Assert.AreEqual(expected: destination, actual: moved[key: source]);
                Assert.AreEqual(expected: originalJson.Replace(oldValue: source, newValue: destination),
                    actual: File.ReadAllText(path: json));
                Assert.AreEqual(expected: originalState.Replace(oldValue: source, newValue: destination),
                    actual: File.ReadAllText(path: statePath));
                Assert.AreEqual(expected: "guid: " + materialGuid + "\n",
                    actual: File.ReadAllText(path: destinationMaterial + ".meta"));
                Assert.AreEqual(expected: destination,
                    actual: (string)BenchmarkJson.ParseObject(json: File.ReadAllText(path: json))[
                        propertyName: "results"][key: 0][key: "castlePrefabPath"]);
                Assert.AreEqual(expected: "[Castle](" + destination + ")\n", actual: File.ReadAllText(path: markdown));
                Assert.AreEqual(expected: originalJson,
                    actual: File.ReadAllText(
                        path: Directory.GetFiles(path: reports, searchPattern: "*.json.bak-*")[0]));
                Assert.AreEqual(expected: originalMarkdown,
                    actual: File.ReadAllText(path: Directory.GetFiles(path: reports, searchPattern: "*.md.bak-*")[0]));
                Assert.IsTrue(
                    condition: (bool)BenchmarkJson.ParseObject(json: File.ReadAllText(path: journal))[
                        propertyName: "completed"]);
                string repairedJson = File.ReadAllText(path: json);
                string repairedMarkdown = File.ReadAllText(path: markdown);
                GameCreationBenchmarkPrefabPublisher.PublishCastlePrefabs(runId: "run", dateFolder: "2026-10-16",
                    reportDirectory: reports, scratchDirectory: scratch, useAssetDatabase: false);
                Assert.AreEqual(expected: repairedJson, actual: File.ReadAllText(path: json));
                Assert.AreEqual(expected: repairedMarkdown, actual: File.ReadAllText(path: markdown));
                Assert.AreEqual(expected: 1,
                    actual: Directory.GetFiles(path: reports, searchPattern: "*.json.bak-*").Length);
                Assert.AreEqual(expected: 1,
                    actual: Directory.GetFiles(path: reports, searchPattern: "*.md.bak-*").Length);
            }
            finally
            {
                if (Directory.Exists(path: directory)) Directory.Delete(path: directory, recursive: true);
            }
        }

        [Test]
        public void Publication_DiscoversMaterialTextureDependenciesBeforeMovingAndRepairsMarkdownAfterJson()
        {
            string directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiPublishPlan_" + Guid.NewGuid().ToString(format: "N"));
            string reports = Path.Combine(path1: directory, path2: "reports");
            string scratch = Path.Combine(path1: directory, path2: "scratch").Replace(oldChar: '\\', newChar: '/');
            string source = scratch + "/target/castle.prefab";
            string material = scratch + "/target/Materials/m_castle.mat";
            string texture = scratch + "/target/Materials/Textures/t_castle.asset";
            const string materialGuid = "2a3ecdbfc2db4cdcb17e7dc4a1c1342d";
            const string textureGuid = "3a3ecdbfc2db4cdcb17e7dc4a1c1342d";
            try
            {
                Directory.CreateDirectory(path: Path.GetDirectoryName(path: texture));
                Directory.CreateDirectory(path: reports);
                File.WriteAllText(path: source, contents: "material: {guid: " + materialGuid + "}");
                File.WriteAllText(path: source + ".meta", contents: "guid: 1a3ecdbfc2db4cdcb17e7dc4a1c1342d");
                File.WriteAllText(path: material, contents: "texture: {guid: " + textureGuid + "}");
                File.WriteAllText(path: material + ".meta", contents: "guid: " + materialGuid);
                File.WriteAllText(path: texture, contents: "texture contents");
                File.WriteAllText(path: texture + ".meta", contents: "guid: " + textureGuid);
                string json = Path.Combine(path1: reports, path2: "BENCHMARK_run_model__target.json");
                string markdown = Path.ChangeExtension(path: json, extension: ".md");
                File.WriteAllText(path: json,
                    contents: new JObject
                    {
                        [propertyName: "results"] = new JArray(content: new JObject
                            { [propertyName: "castlePrefabPath"] = source })
                    }.ToString());
                File.WriteAllText(path: markdown, contents: source);
                IReadOnlyDictionary<string, string> moved = GameCreationBenchmarkPrefabPublisher.PublishCastlePrefabs(
                    runId: "run", dateFolder: "2026-10-16", reportDirectory: reports, scratchDirectory: scratch,
                    useAssetDatabase: false);
                Assert.AreEqual(expected: 3, actual: moved.Count);
                Assert.IsTrue(condition: File.Exists(path: moved[key: texture]));
                Assert.IsTrue(condition: File.Exists(path: moved[key: material]));
                File.WriteAllText(path: markdown, contents: source);
                GameCreationBenchmarkPrefabPublisher.PublishCastlePrefabs(runId: "run", dateFolder: "2026-10-16",
                    reportDirectory: reports, scratchDirectory: scratch, useAssetDatabase: false);
                Assert.AreEqual(expected: moved[key: source], actual: File.ReadAllText(path: markdown));
            }
            finally
            {
                if (Directory.Exists(path: directory)) Directory.Delete(path: directory, recursive: true);
            }
        }

        [Test]
        public void PublicationCli_InvalidArgumentsReturnNonzeroExitCode()
        {
#if UNITY_EDITOR
            UnityEngine.TestTools.LogAssert.Expect(type: UnityEngine.LogType.Error,
                message: new System.Text.RegularExpressions.Regex(
                    pattern: "Castle prefab publication failed: Missing required argument"));
#endif
            Assert.AreNotEqual(expected: 0,
                actual: GameCreationBenchmarkPrefabPublisher.RunFromArguments(args: Array.Empty<string>()));
        }

        [Test]
        public void FileFallback_MovesAssetAndMetaWithIdenticalGuidAndPreservesCollisions()
        {
            string directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiPublish_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: directory);
            try
            {
                string source = Path.Combine(path1: directory, path2: "source.prefab");
                string destination = Path.Combine(path1: directory, path2: "published.prefab");
                const string meta = "fileFormatVersion: 2\nguid: 3a3ecdbfc2db4cdcb17e7dc4a1c1342d\n";
                File.WriteAllText(path: source, contents: "material guid reference");
                File.WriteAllText(path: source + ".meta", contents: meta);
                File.WriteAllText(path: destination, contents: "existing");
                string actual = GameCreationBenchmarkPrefabPublisher.MovePreservingGuid(source: source,
                    destination: destination, useAssetDatabase: false);
                Assert.AreEqual(expected: meta, actual: File.ReadAllText(path: actual + ".meta"));
                Assert.AreEqual(expected: "material guid reference", actual: File.ReadAllText(path: actual));
                Assert.AreEqual(expected: "existing", actual: File.ReadAllText(path: destination));
                Assert.IsFalse(condition: File.Exists(path: source));
                Assert.IsFalse(condition: File.Exists(path: source + ".meta"));
            }
            finally
            {
                Directory.Delete(path: directory, recursive: true);
            }
        }

        [Test]
        public void FileFallback_MissingMetaRefusesWithoutMovingAsset()
        {
            string directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiPublish_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: directory);
            try
            {
                string source = Path.Combine(path1: directory, path2: "source.mat");
                File.WriteAllText(path: source, contents: "material");
                Assert.Throws<FileNotFoundException>(() => GameCreationBenchmarkPrefabPublisher.MovePreservingGuid(
                    source: source, destination: Path.Combine(path1: directory, path2: "destination.mat"),
                    useAssetDatabase: false));
                Assert.IsTrue(condition: File.Exists(path: source));
            }
            finally
            {
                Directory.Delete(path: directory, recursive: true);
            }
        }
    }
}
