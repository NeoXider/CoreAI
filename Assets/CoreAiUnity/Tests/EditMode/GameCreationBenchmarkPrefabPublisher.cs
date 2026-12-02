using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using CoreAI.Benchmarking;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace CoreAI.Tests.EditMode
{
    /// <summary>Publishes a report's optional editor prefabs without changing their asset GUIDs.</summary>
    public static class GameCreationBenchmarkPrefabPublisher
    {
        public const string ArgRun = "-coreAiBenchmarkPublishRun";
        public const string ArgDate = "-coreAiBenchmarkPublishDate";

        /// <summary>CLI entry: -executeMethod CoreAI.Tests.EditMode.GameCreationBenchmarkPrefabPublisher.RunFromCli.</summary>
        public static void RunFromCli()
        {
            int exitCode = RunFromArguments(args: Environment.GetCommandLineArgs());
#if UNITY_EDITOR
            if (UnityEngine.Application.isBatchMode && exitCode != 0) EditorApplication.Exit(returnValue: exitCode);
#endif
            if (exitCode != 0)
                throw new InvalidOperationException(
                    message: "Castle prefab publication failed. See the preceding error.");
        }

        /// <summary>Returns a process-compatible failure code for invalid arguments or a failed publication.</summary>
        public static int RunFromArguments(string[] args)
        {
            try
            {
                PublishCastlePrefabs(runId: ReadArgument(args: args, name: ArgRun),
                    dateFolder: ReadArgument(args: args, name: ArgDate));
                return 0;
            }
            catch (Exception exception)
            {
                Log(message: "Castle prefab publication failed: " + exception.Message, error: true);
                return 1;
            }
        }

        /// <summary>Moves a run's optional editor assets and repairs its report links using a durable move journal.</summary>
        public static IReadOnlyDictionary<string, string> PublishCastlePrefabs(string runId, string dateFolder)
        {
            return PublishCastlePrefabs(runId: runId, dateFolder: dateFolder,
                reportDirectory: "TestResults/CoreAI/Benchmarks", scratchDirectory: "Assets/Benchmark",
                useAssetDatabase: true);
        }

        /// <summary>Explicit roots support isolated verification and file-only publication outside the editor.</summary>
        public static IReadOnlyDictionary<string, string> PublishCastlePrefabs(
            string runId, string dateFolder, string reportDirectory, string scratchDirectory, bool useAssetDatabase)
        {
            ValidateComponent(value: runId, name: nameof(runId));
            ValidateComponent(value: dateFolder, name: nameof(dateFolder));
            string scratch = scratchDirectory.Replace(oldChar: '\\', newChar: '/').TrimEnd(trimChar: '/');
            string published = scratch + "/Published/" + dateFolder;
            string[] reports = Directory
                .GetFiles(path: reportDirectory, searchPattern: "BENCHMARK_" + runId + "_*.json")
                .Where(path => !path.EndsWith(value: ".tools.json", comparisonType: StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (reports.Length == 0)
                throw new InvalidOperationException(message: "No benchmark reports were found for run " + runId + ".");
            string journalPath = Path.Combine(path1: reportDirectory, path2: ".runs", path3: runId,
                path4: "publish-" + dateFolder + ".json");
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: journalPath));
            JObject journal = File.Exists(path: journalPath)
                ? BenchmarkJson.ParseObject(json: File.ReadAllText(path: journalPath))
                : new JObject { [propertyName: "completed"] = false, [propertyName: "moves"] = new JArray() };
            JArray moves = (JArray)journal[propertyName: "moves"];
            Dictionary<string, string> moved = moves.Cast<JObject>().ToDictionary(
                move => (string)move[propertyName: "source"], move => (string)move[propertyName: "destination"],
                comparer: StringComparer.Ordinal);
            List<(string path, string text)> parsed = new();
            bool hasPrefab = false;
            foreach (string reportPath in reports)
            {
                string originalReport = File.ReadAllText(path: reportPath);
                JObject report = BenchmarkJson.ParseObject(json: originalReport);
                parsed.Add(item: (reportPath, originalReport));
                foreach (JToken result in report[propertyName: "results"] ?? new JArray())
                {
                    string source = ((string)result[key: "castlePrefabPath"])?.Replace(oldChar: '\\', newChar: '/');
                    if (string.IsNullOrEmpty(value: source)) continue;
                    hasPrefab = true;
                    if (source.StartsWith(value: scratch + "/Published/", comparisonType: StringComparison.Ordinal) ||
                        moved.ContainsKey(key: source)) continue;
                    if (!source.StartsWith(value: scratch + "/", comparisonType: StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            message: "Prefab is outside the benchmark scratch folder: " +
                                     source);
                    string relative = source.Substring(startIndex: scratch.Length + 1);
                    string[] parts = relative.Split(separator: '/');
                    if (parts.Length != 2 || !source.EndsWith(value: ".prefab",
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(message: "Prefab is outside a benchmark target folder: " +
                                                                     source);
                    ValidateComponent(value: parts[0], name: "target folder");
                    string targetDirectory = scratch + "/" + parts[0];
#if UNITY_EDITOR
                    string[] dependencies = useAssetDatabase
                        ? AssetDatabase.GetDependencies(pathName: source, recursive: true)
                        : FindLocalDependencies(prefab: source, targetDirectory: targetDirectory);
#else
                    string[] dependencies = FindLocalDependencies(source, targetDirectory);
#endif
                    foreach (string dependency in dependencies.Where(path => path != source &&
                                                                             path.StartsWith(
                                                                                 value: targetDirectory + "/",
                                                                                 comparisonType: StringComparison
                                                                                     .Ordinal)))
                        PlanMove(source: dependency, destination: published + "/" + parts[0] + "/" +
                                                                  dependency.Substring(
                                                                      startIndex: targetDirectory.Length + 1),
                            moved: moved, moves: moves);

                    PlanMove(source: source, destination: published + "/" + relative, moved: moved, moves: moves);
                }
            }

            if (!hasPrefab)
                throw new InvalidOperationException(message: "No castle prefab paths are recorded for this run. " +
                                                             "Legacy reports without prefab paths cannot identify their run's scratch prefabs safely.");
            WriteAtomic(path: journalPath, content: journal.ToString(formatting: Formatting.Indented));
            bool didWork = false;
            foreach (JObject move in moves.Cast<JObject>())
            {
                string source = (string)move[propertyName: "source"];
                string destination = (string)move[propertyName: "destination"];
                string guid = (string)move[propertyName: "guid"];
                EnsureDestinationFolder(directory: Path.GetDirectoryName(path: destination),
                    useAssetDatabase: useAssetDatabase);
                if (!File.Exists(path: source) && File.Exists(path: destination) &&
                    !File.Exists(path: destination + ".meta") &&
                    File.Exists(path: source + ".meta"))
                {
                    File.Move(sourceFileName: source + ".meta", destFileName: destination + ".meta");
                    didWork = true;
                }

                if (!File.Exists(path: source) && File.Exists(path: destination) &&
                    ReadGuid(path: destination) == guid) continue;
                if (!File.Exists(path: source) || ReadGuid(path: source) != guid || File.Exists(path: destination) ||
                    File.Exists(path: destination + ".meta"))
                    throw new IOException(message: "Publication cannot safely complete recorded move: " + source +
                                                   " -> " +
                                                   destination);
                string actual = MovePreservingGuid(source: source, destination: destination,
                    useAssetDatabase: useAssetDatabase, requireExactDestination: true);
                if (actual != destination)
                    throw new IOException(message: "Publication destination changed after planning: " + destination);
                didWork = true;
            }

            string stamp = DateTime.UtcNow.ToString(format: "yyyyMMdd_HHmmss_fffffff",
                provider: System.Globalization.CultureInfo.InvariantCulture);
            foreach ((string reportPath, string originalReport) in parsed)
            {
                string rewritten = RewriteRecordedPaths(json: originalReport, moved: moved);
                if (rewritten != originalReport)
                {
                    File.Copy(sourceFileName: reportPath, destFileName: reportPath + ".bak-" + stamp, overwrite: false);
                    WriteAtomic(path: reportPath, content: rewritten);
                    didWork = true;
                }

                string markdown = Path.ChangeExtension(path: reportPath, extension: ".md");
                if (File.Exists(path: markdown))
                {
                    string original = File.ReadAllText(path: markdown);
                    string text = original;
                    foreach (KeyValuePair<string, string> move in moved)
                        text = text.Replace(oldValue: move.Key, newValue: move.Value);
                    if (text != original)
                    {
                        File.Copy(sourceFileName: markdown, destFileName: markdown + ".bak-" + stamp, overwrite: false);
                        WriteAtomic(path: markdown, content: text);
                        didWork = true;
                    }
                }
            }

            string runState = Path.Combine(path1: reportDirectory, path2: ".runs", path3: runId);
            foreach (string statePath in Directory.GetFiles(path: runState, searchPattern: "*.state.json"))
            {
                string originalState = File.ReadAllText(path: statePath);
                string rewritten = RewriteRecordedPaths(json: originalState, moved: moved);
                if (rewritten != originalState) WriteAtomic(path: statePath, content: rewritten);
            }

            journal[propertyName: "completed"] = true;
            WriteAtomic(path: journalPath, content: journal.ToString(formatting: Formatting.Indented));
            Log(
                message: didWork
                    ? "Castle prefab publication completed for run " + runId + "."
                    : "Castle prefabs are already published for run " + runId + "; no changes were needed.",
                error: false);
            return moved;
        }

        private static void PlanMove(string source, string destination, Dictionary<string, string> moved, JArray moves)
        {
            if (moved.ContainsKey(key: source)) return;
            string guid = ReadGuid(path: source);
            if (!File.Exists(path: source) || string.IsNullOrEmpty(value: guid))
                throw new FileNotFoundException(message: "Publishing requires both the asset and its .meta sidecar.",
                    fileName: source);
            string candidate = destination;
            int suffix = 1;
            while (File.Exists(path: candidate) || File.Exists(path: candidate + ".meta") ||
                   moved.Values.Contains(value: candidate))
                candidate = Path.Combine(path1: Path.GetDirectoryName(path: destination),
                    path2: Path.GetFileNameWithoutExtension(path: destination) + "_" +
                           suffix++ + Path.GetExtension(path: destination)).Replace(oldChar: '\\', newChar: '/');
            moved.Add(key: source, value: candidate);
            moves.Add(item: new JObject
            {
                [propertyName: "source"] = source, [propertyName: "destination"] = candidate,
                [propertyName: "guid"] = guid
            });
        }

        private static string ReadGuid(string path)
        {
            if (!File.Exists(path: path + ".meta")) return null;
            Match match = Regex.Match(input: File.ReadAllText(path: path + ".meta"),
                pattern: @"guid: ([a-fA-F0-9]{32})");
            return match.Success ? match.Groups[groupnum: 1].Value : null;
        }

        private static void EnsureDestinationFolder(string directory, bool useAssetDatabase)
        {
#if UNITY_EDITOR
            string normalized = directory.Replace(oldChar: '\\', newChar: '/');
            if (useAssetDatabase && normalized.StartsWith(value: "Assets/", comparisonType: StringComparison.Ordinal))
            {
                string current = "Assets";
                foreach (string component in normalized.Substring(startIndex: 7).Split(separator: '/'))
                {
                    string next = current + "/" + component;
                    if (!AssetDatabase.IsValidFolder(path: next))
                    {
                        if (Directory.Exists(path: next))
                            AssetDatabase.ImportAsset(path: next, options: ImportAssetOptions.ForceSynchronousImport);
                        else AssetDatabase.CreateFolder(parentFolder: current, newFolderName: component);
                        if (!AssetDatabase.IsValidFolder(path: next))
                            throw new IOException(message: "Cannot create asset folder " + next + ".");
                    }

                    current = next;
                }

                return;
            }
#endif
            Directory.CreateDirectory(path: directory);
        }

        private static void Log(string message, bool error)
        {
#if UNITY_EDITOR
            if (error) UnityEngine.Debug.LogError(message: message);
            else UnityEngine.Debug.Log(message: message);
#else
            if (error) Console.Error.WriteLine(message);
            else Console.WriteLine(message);
#endif
        }

        /// <summary>Rewrites checkpoint paths, including the frozen report row embedded as ImportedJson.</summary>
        public static bool RewriteRecordedPaths(JObject state, IReadOnlyDictionary<string, string> moved)
        {
            bool changed = false;
            foreach (JValue value in state.Descendants().OfType<JValue>())
            {
                if (value.Type != JTokenType.String) continue;
                if (moved.TryGetValue(key: (string)value, value: out string destination))
                {
                    value.Value = destination;
                    changed = true;
                }
                else if (value.Parent is JProperty property &&
                         string.Equals(a: property.Name, b: "ImportedJson",
                             comparisonType: StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrEmpty(value: (string)value))
                {
                    string original = (string)value;
                    string rewritten = RewriteRecordedPaths(json: original, moved: moved);
                    if (rewritten != original)
                    {
                        value.Value = rewritten;
                        changed = true;
                    }
                }
                else if (value.Parent is JProperty markdownProperty &&
                         markdownProperty.Name.StartsWith(value: "Imported",
                             comparisonType: StringComparison.Ordinal) &&
                         markdownProperty.Name.EndsWith(value: "Markdown", comparisonType: StringComparison.Ordinal))
                {
                    string original = (string)value;
                    string rewritten = original;
                    foreach (KeyValuePair<string, string> move in moved)
                        rewritten = rewritten.Replace(oldValue: move.Key, newValue: move.Value);
                    if (rewritten != original)
                    {
                        value.Value = rewritten;
                        changed = true;
                    }
                }
            }

            return changed;
        }

        /// <summary>Patches only recorded path spans, retaining all other JSON bytes and embedded evidence formatting.</summary>
        public static string RewriteRecordedPaths(string json, IReadOnlyDictionary<string, string> moved)
        {
            BenchmarkJson.ParseToken(json: json);
            return ApplyPathEdits(json: json, edits: CollectPathEdits(json: json, moved: moved));
        }

        private static List<(int start, int length, string replacement)> CollectPathEdits(
            string json, IReadOnlyDictionary<string, string> moved)
        {
            List<(int start, int length, string replacement)> edits = new();
            string property = "";
            foreach (Match match in Regex.Matches(input: json, pattern: "\"(?:\\\\.|[^\"\\\\])*\""))
            {
                string decoded = JsonConvert.DeserializeObject<string>(value: match.Value);
                int next = match.Index + match.Length;
                while (next < json.Length && char.IsWhiteSpace(c: json[index: next])) next++;
                if (next < json.Length && json[index: next] == ':')
                {
                    property = decoded;
                    continue;
                }

                List<(int start, int length, string replacement)> nested = new();
                if (moved.TryGetValue(key: decoded, value: out string destination))
                {
                    nested.Add(item: (0, decoded.Length, destination));
                }
                else if (string.Equals(a: property, b: "ImportedJson",
                             comparisonType: StringComparison.OrdinalIgnoreCase) &&
                         decoded.Length > 0)
                {
                    BenchmarkJson.ParseToken(json: decoded);
                    nested = CollectPathEdits(json: decoded, moved: moved);
                }
                else if (property.StartsWith(value: "Imported", comparisonType: StringComparison.Ordinal) &&
                         property.EndsWith(value: "Markdown", comparisonType: StringComparison.Ordinal))
                {
                    foreach (KeyValuePair<string, string> move in moved)
                    {
                        int index = 0;
                        while ((index = decoded.IndexOf(value: move.Key, startIndex: index,
                                   comparisonType: StringComparison.Ordinal)) >= 0)
                        {
                            nested.Add(item: (index, move.Key.Length, move.Value));
                            index += move.Key.Length;
                        }
                    }
                }

                int[] offsets = JsonStringOffsets(token: match.Value, decodedLength: decoded.Length);
                foreach ((int start, int length, string replacement) in nested)
                {
                    string encoded = JsonConvert.ToString(value: replacement);
                    edits.Add(item: (match.Index + offsets[start], offsets[start + length] - offsets[start],
                        encoded.Substring(startIndex: 1, length: encoded.Length - 2)));
                }

                property = "";
            }

            return edits;
        }

        private static int[] JsonStringOffsets(string token, int decodedLength)
        {
            int[] offsets = new int[decodedLength + 1];
            int index = 1;
            for (int decoded = 0; decoded < decodedLength; decoded++)
            {
                offsets[decoded] = index;
                index += token[index: index] == '\\' ? token[index: index + 1] == 'u' ? 6 : 2 : 1;
            }

            offsets[decodedLength] = index;
            return offsets;
        }

        private static string ApplyPathEdits(string json, List<(int start, int length, string replacement)> edits)
        {
            StringBuilder text = new(value: json);
            foreach ((int start, int length, string replacement) in edits.OrderByDescending(edit => edit.start))
            {
                text.Remove(startIndex: start, length: length);
                text.Insert(index: start, value: replacement);
            }

            return text.ToString();
        }

        /// <summary>Moves the asset and sidecar together when an AssetDatabase is unavailable.</summary>
        public static string MovePreservingGuid(string source, string destination, bool useAssetDatabase = true,
            bool requireExactDestination = false)
        {
            if (!File.Exists(path: source) || !File.Exists(path: source + ".meta"))
                throw new FileNotFoundException(message: "Publishing requires both the asset and its .meta sidecar.",
                    fileName: source);

            Directory.CreateDirectory(path: Path.GetDirectoryName(path: destination));
            string candidate = destination;
            int suffix = 1;
            while (File.Exists(path: candidate) || File.Exists(path: candidate + ".meta"))
            {
                if (requireExactDestination)
                    throw new IOException(message: "Publication destination is occupied: " + candidate);
                candidate = Path.Combine(path1: Path.GetDirectoryName(path: destination),
                        path2: Path.GetFileNameWithoutExtension(path: destination) + "_" + suffix++ +
                               Path.GetExtension(path: destination))
                    .Replace(oldChar: '\\', newChar: '/');
            }

#if UNITY_EDITOR
            if (useAssetDatabase)
            {
                string error = AssetDatabase.MoveAsset(oldPath: source, newPath: candidate);
                if (!string.IsNullOrEmpty(value: error))
                    throw new IOException(message: "Cannot publish " + source + ": " + error);

                return candidate;
            }
#endif
            File.Move(sourceFileName: source, destFileName: candidate);
            try
            {
                File.Move(sourceFileName: source + ".meta", destFileName: candidate + ".meta");
            }
            catch
            {
                File.Move(sourceFileName: candidate, destFileName: source);
                throw;
            }

            return candidate;
        }

        private static string[] FindLocalDependencies(string prefab, string targetDirectory)
        {
            Dictionary<string, string> local = Directory
                .GetFiles(path: targetDirectory, searchPattern: "*.meta", searchOption: SearchOption.AllDirectories)
                .Select(path => path.Substring(startIndex: 0, length: path.Length - 5)).Where(predicate: File.Exists)
                .Where(path => !string.IsNullOrEmpty(value: ReadGuid(path: path))).ToDictionary(keySelector: ReadGuid,
                    path => path.Replace(oldChar: '\\', newChar: '/'), comparer: StringComparer.OrdinalIgnoreCase);
            HashSet<string> found = new(comparer: StringComparer.Ordinal);
            Queue<string> pending = new();
            pending.Enqueue(item: prefab);
            while (pending.Count > 0)
            {
                string asset = pending.Dequeue();
                foreach (Match match in Regex.Matches(input: File.ReadAllText(path: asset),
                             pattern: @"guid: ([a-fA-F0-9]{32})"))
                    if (local.TryGetValue(key: match.Groups[groupnum: 1].Value, value: out string dependency) &&
                        dependency != prefab &&
                        found.Add(item: dependency))
                        pending.Enqueue(item: dependency);
            }

            return found.ToArray();
        }

        private static void WriteAtomic(string path, string content)
        {
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString(format: "N");
            try
            {
                File.WriteAllText(path: temporary, contents: content,
                    encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (File.Exists(path: path))
                    File.Replace(sourceFileName: temporary, destinationFileName: path, destinationBackupFileName: null);
                else File.Move(sourceFileName: temporary, destFileName: path);
            }
            finally
            {
                if (File.Exists(path: temporary)) File.Delete(path: temporary);
            }
        }

        private static void ValidateComponent(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value: value) || value == "." || value == ".." ||
                value.Any(character => !char.IsLetterOrDigit(c: character) && character != '_' && character != '-' &&
                                       character != '.'))
                throw new ArgumentException(message: "Expected a single folder or run identifier.", paramName: name);
        }

        private static string ReadArgument(string[] args, string name)
        {
            int index = Array.IndexOf(array: args, value: name);
            if (index < 0 || index + 1 >= args.Length)
                throw new ArgumentException(message: "Missing required argument " + name + ".");

            return args[index + 1];
        }
    }
}
