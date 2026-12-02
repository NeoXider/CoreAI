using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Benchmarking
{
    /// <summary>A reproducible scenario/repetition identity, in canonical report order.</summary>
    public sealed class BenchmarkPlannedScenario
    {
        public string Id { get; set; } = "";
        public string Group { get; set; } = "";
        public int Repetition { get; set; }
        public bool Extreme { get; set; }
    }

    /// <summary>Non-secret target configuration. Literal keys must be supplied again by the caller.</summary>
    public sealed class BenchmarkStoredTarget
    {
        public string Slug { get; set; } = "";
        public string Model { get; set; } = "";
        public string BaseUrl { get; set; } = "";
        public string Label { get; set; } = "";

        /// <summary>
        /// The target's explicit display name, the model id its reports carry; empty for a target without one and
        /// for a manifest written before display names existed.
        /// </summary>
        public string DisplayName { get; set; } = "";

        public string KeyReference { get; set; } = "";
        public bool RequiresExternalKey { get; set; }
        public bool UsesDefaultSecretSource { get; set; }
        public bool ConfigurationDeferred { get; set; }
        public string ReasoningEffort { get; set; } = "";
        public float? Temperature { get; set; }
        public string ExtraBodyJson { get; set; } = "";

        public static BenchmarkStoredTarget From(BenchmarkTarget target, string slug)
        {
            Uri endpoint = new(uriString: target.BaseUrl);
            if (endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0)
                throw new ArgumentException(
                    message: "Benchmark state cannot persist endpoint credentials or query parameters.");
            if (!string.IsNullOrWhiteSpace(value: target.ExtraBodyJson))
                ValidateBody(token: BenchmarkJson.ParseToken(json: target.ExtraBodyJson));
            return new BenchmarkStoredTarget
            {
                Slug = slug, Model = target.Model, BaseUrl = target.BaseUrl, Label = target.Label,
                DisplayName = target.ExplicitDisplayName,
                KeyReference = target.HasKeyReference ? target.ApiKey : "",
                RequiresExternalKey = !target.HasKeyReference && target.ApiKey.Length > 0,
                ReasoningEffort = target.ReasoningEffort, Temperature = target.Temperature,
                ExtraBodyJson = target.ExtraBodyJson
            };
        }

        private static void ValidateBody(JToken token)
        {
            foreach (JProperty property in ((JContainer)token).Descendants().OfType<JProperty>())
            {
                string name = property.Name.Trim().Replace(oldValue: "_", newValue: "")
                    .Replace(oldValue: "-", newValue: "").ToLowerInvariant();
                if (name.Contains(value: "apikey") || name.Contains(value: "authorization") ||
                    name.Contains(value: "password") ||
                    name.Contains(value: "secret") || name == "token" || name == "accesstoken" ||
                    name == "refreshtoken" || name == "bearertoken" || name == "idtoken" ||
                    name == "authtoken" || name == "apitoken" || name == "sessiontoken" ||
                    name == "privatekey" || name == "credentials" || name == "cookie")
                    throw new ArgumentException(
                        message: "Secrets in benchmark extraBody are not allowed in durable run state.");
            }

            foreach (JValue item in ((JContainer)token).Descendants().OfType<JValue>())
            {
                if (item.Type != JTokenType.String) continue;
                string value = ((string)item)?.TrimStart() ?? "";
                if (HasScheme(value: value, scheme: "Bearer") || HasScheme(value: value, scheme: "Basic"))
                    throw new ArgumentException(
                        message: "Authentication header values are not allowed in durable benchmark provider bodies.");
            }
        }

        private static bool HasScheme(string value, string scheme)
        {
            return value.Length > scheme.Length &&
                   value.StartsWith(value: scheme, comparisonType: StringComparison.OrdinalIgnoreCase) &&
                   char.IsWhiteSpace(c: value[index: scheme.Length]);
        }

        public BenchmarkTarget Resolve(BenchmarkTarget supplied = null)
        {
            if (RequiresExternalKey && supplied == null)
                throw new InvalidOperationException(
                    message: $"Target '{LabelOrModel}' needs its original secret source; supply the targets again.");
            string key = KeyReference.Length > 0 ? KeyReference : supplied?.ApiKey ?? "";
            if (KeyReference.Length > 0 && string.IsNullOrWhiteSpace(
                    value: Environment.GetEnvironmentVariable(variable: KeyReference
                        .Substring(startIndex: BenchmarkTarget.ApiKeyEnvPrefix.Length)
                        .Trim())))
                throw new InvalidOperationException(
                    message: $"Target '{LabelOrModel}' needs {KeyReference} in this process.");
            return new BenchmarkTarget(model: Model, baseUrl: BaseUrl, apiKey: key, label: Label,
                reasoningEffort: ReasoningEffort, extraBodyJson: ExtraBodyJson, temperature: Temperature,
                displayName: DisplayName ?? "");
        }

        public string LabelOrModel => Label.Length > 0 ? Label : Model;

        /// <summary>The model id this target's reports carry: <see cref="BenchmarkTarget.DisplayName"/> of the stored target.</summary>
        public string ReportName => string.IsNullOrEmpty(value: DisplayName) ? LabelOrModel : DisplayName;

        /// <summary>Records only safe identity for an unselected legacy target; its config is resolved when selected later.</summary>
        public static BenchmarkStoredTarget Deferred(BenchmarkTarget target, string slug)
        {
            UriBuilder endpoint = new(uri: target.BaseUrl) { UserName = "", Password = "", Query = "", Fragment = "" };
            return new BenchmarkStoredTarget
            {
                Slug = slug, Model = target.Model, Label = target.Label,
                BaseUrl = endpoint.Uri.AbsoluteUri.TrimEnd(trimChar: '/'),
                DisplayName = target.ExplicitDisplayName,
                KeyReference = target.HasKeyReference ? target.ApiKey : "",
                RequiresExternalKey = !target.HasKeyReference && target.ApiKey.Length > 0,
                ConfigurationDeferred = true
            };
        }

        public void Validate(BenchmarkStoredTarget other)
        {
            if (Slug != other.Slug || Model != other.Model || BaseUrl != other.BaseUrl || Label != other.Label ||
                (DisplayName ?? "") != (other.DisplayName ?? "") ||
                ReasoningEffort != other.ReasoningEffort || Temperature != other.Temperature ||
                KeyReference != other.KeyReference || RequiresExternalKey != other.RequiresExternalKey ||
                !JToken.DeepEquals(t1: ParseBody(body: ExtraBodyJson), t2: ParseBody(body: other.ExtraBodyJson)))
                throw new InvalidOperationException(
                    message: $"Cannot resume: target configuration mismatch for '{LabelOrModel}'.");
        }

        public void ValidateLegacyMetadata(BenchmarkRunMetadata metadata, bool selected, bool streaming,
            bool nativeTools)
        {
            if (!selected) return;
            if (metadata.ModelId != ReportName || metadata.ReasoningEffort != ReasoningEffort ||
                metadata.Temperature != Temperature || metadata.Streaming != streaming ||
                metadata.NativeToolCalling != nativeTools)
                throw new InvalidOperationException(
                    message:
                    $"Cannot resume: legacy report target configuration mismatch for '{LabelOrModel}'. Keep the original effort, temperature, streaming and native-tool settings.");
        }

        private static JToken ParseBody(string body)
        {
            return string.IsNullOrWhiteSpace(value: body) ? new JObject() : BenchmarkJson.ParseToken(json: body);
        }
    }

    /// <summary>Run-wide immutable inputs. Only the coordinator writes this file.</summary>
    public sealed class BenchmarkRunManifest
    {
        public int FormatVersion { get; set; } = 1;
        public string SuiteVersion { get; set; } = "";
        public string RunId { get; set; } = "";
        public string StartedUtc { get; set; } = "";
        public string Groups { get; set; } = "";
        public int Repetitions { get; set; } = 1;
        public string VisionMode { get; set; } = "";
        public string ReasoningEffort { get; set; } = "";
        public Dictionary<string, string> Options { get; set; } = new();
        public string LocalBackend { get; set; } = "";
        public string TargetsFileReference { get; set; } = "";
        public bool UseDefaultSecretSource { get; set; }
        public bool ParallelExecution { get; set; } = true;
        public List<BenchmarkStoredTarget> Targets { get; set; } = new();
        public List<BenchmarkPlannedScenario> Scenarios { get; set; } = new();

        /// <summary>Compares the provider flags using the same aliases as live configuration resolution.</summary>
        public static bool OptionMatches(string key, string current, string saved)
        {
            if (key == "COREAI_BENCHMARK_RETRIES") return true;
            if (key == "COREAI_BENCHMARK_PROVIDER_STALL_SECONDS")
                return BenchmarkProviderFailurePolicy.NormalizeStallSeconds(value: current) ==
                       BenchmarkProviderFailurePolicy.NormalizeStallSeconds(value: saved);
            if (key == "COREAI_TEST_STREAMING" || key == "COREAI_TEST_NATIVE_TOOLS")
                return ProviderFlag(value: current) == ProviderFlag(value: saved);
            return string.Equals(a: current ?? "", b: saved ?? "", comparisonType: StringComparison.Ordinal);
        }

        private static bool ProviderFlag(string value)
        {
            string normalized = (value ?? "").Trim().ToLowerInvariant();
            return normalized != "0" && normalized != "false" && normalized != "no" &&
                   normalized != "off" && normalized != "disabled";
        }

        public void Validate(string suiteVersion, IReadOnlyList<BenchmarkPlannedScenario> plan)
        {
            if (FormatVersion != 1 || SuiteVersion != suiteVersion)
                throw new InvalidOperationException(
                    message: $"Cannot resume: suite version mismatch (saved {SuiteVersion}, current {suiteVersion}).");
            if (!JToken.DeepEquals(t1: JArray.FromObject(o: Scenarios), t2: JArray.FromObject(o: plan)))
                throw new InvalidOperationException(
                    message: "Cannot resume: scenario ids, groups, tiers or repetitions differ from the saved run.");
        }
    }

    /// <summary>One process segment, periodically checkpointed with scenario results.</summary>
    public sealed class BenchmarkRunSegment
    {
        public string StartedUtc { get; set; } = "";
        public double WallSeconds { get; set; }
        public bool Finished { get; set; }
    }

    /// <summary>Complete per-target checkpoint, including transcripts, tool traces, replay and PNG bytes.</summary>
    public sealed class BenchmarkTargetState
    {
        public BenchmarkRunMetadata Metadata { get; set; } = new();
        public List<ScenarioResult> Results { get; set; } = new();
        public bool ReportsWritten { get; set; }
        public bool PreserveResultOrder { get; set; }
        public List<BenchmarkRunSegment> Segments { get; set; } = new();
        public string PreservedToolTraceJsonl { get; set; } = "";
        public string OriginalSummaryJson { get; set; } = "";
        public string BaselineSummaryJson { get; set; } = "";
        public double LegacyWallSeconds { get; set; }

        /// <summary>Seeds the original segment from legacy wall time, or its measured scenario latency lower bound.</summary>
        public void SeedLegacySegment()
        {
            if (Segments.Count == 0)
                Segments.Add(item: new BenchmarkRunSegment
                {
                    StartedUtc = Metadata.TimestampUtc,
                    WallSeconds = LegacyWallSeconds > 0 ? LegacyWallSeconds : Results.Sum(r => r.LatencyMs) / 1000.0,
                    Finished = false
                });
        }

        public void ValidateIdentity(string runId, string suiteVersion, string modelId)
        {
            if (Metadata.RunId != runId || Metadata.SuiteVersion != suiteVersion || Metadata.ModelId != modelId)
                throw new InvalidOperationException(
                    message: "Cannot resume: checkpoint belongs to a different run, suite or target.");
        }

        public bool IsFinalized(string id, int repetition)
        {
            return Results.Any(r =>
                r.ScenarioId == id && r.Repetition == repetition && !r.Interrupted &&
                r.Attribution != FailureAttribution.Environment);
        }

        public void Merge(ScenarioResult result, IReadOnlyList<BenchmarkPlannedScenario> plan)
        {
            PlanIndex(plan: plan, result: result);
            int existing =
                Results.FindIndex(r => r.ScenarioId == result.ScenarioId && r.Repetition == result.Repetition);
            if (PreserveResultOrder)
            {
                if (existing >= 0) Results[index: existing] = result;
                else Results.Add(item: result);
                ReportsWritten = false;
                return;
            }

            Results.RemoveAll(r => r.ScenarioId == result.ScenarioId && r.Repetition == result.Repetition);
            Results.Add(item: result);
            Results = Results.OrderBy(r => PlanIndex(plan: plan, result: r)).ToList();
            ReportsWritten = false;
        }

        private static int PlanIndex(IReadOnlyList<BenchmarkPlannedScenario> plan, ScenarioResult result)
        {
            for (int i = 0; i < plan.Count; i++)
                if (plan[index: i].Id == result.ScenarioId && plan[index: i].Repetition == result.Repetition)
                    return i;
            throw new InvalidOperationException(
                message: $"Cannot resume: unknown scenario/repetition '{result.ScenarioId}/{result.Repetition}'.");
        }

        public void Validate(IReadOnlyList<BenchmarkPlannedScenario> plan)
        {
            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            foreach (ScenarioResult result in Results)
            {
                int index = PlanIndex(plan: plan, result: result);
                if (!seen.Add(item: result.ScenarioId + "/" + result.Repetition) ||
                    plan[index: index].Group != result.Group || plan[index: index].Extreme != result.Extreme)
                    throw new InvalidOperationException(
                        message: "Cannot resume: duplicate result or incompatible scenario group/tier.");
            }
        }

        public BenchmarkReport ToReport()
        {
            Metadata.Segments = Segments;
            BenchmarkReport report = new() { Metadata = Metadata };
            report.PreservedToolTraceJsonl = PreservedToolTraceJsonl;
            report.OriginalSummaryJson = OriginalSummaryJson;
            report.BaselineSummaryJson = BaselineSummaryJson;
            report.Results.AddRange(collection: Results);
            return report;
        }

        public void RefreshSummaryBaseline()
        {
            BenchmarkReport baseline = ToReport();
            baseline.OriginalSummaryJson = "";
            baseline.BaselineSummaryJson = "";
            BaselineSummaryJson =
                BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: baseline))[
                        propertyName: "summary"]
                    .ToString(formatting: Formatting.None);
        }
    }

    /// <summary>Engine-free atomic checkpoint storage. A failed replace leaves the previous checkpoint intact.</summary>
    public sealed class BenchmarkRunStore
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            TypeNameHandling = TypeNameHandling.None,
            DateParseHandling = DateParseHandling.None,
            Formatting = Formatting.None
        };

        public string DirectoryPath { get; }
        private readonly string _resultsRoot;

        public BenchmarkRunStore(string resultsRoot, string runId)
        {
            ValidateRunId(runId: runId);
            _resultsRoot = resultsRoot;
            DirectoryPath = Path.Combine(path1: resultsRoot, path2: ".runs", path3: runId);
        }

        public static void ValidateRunId(string runId)
        {
            if (string.IsNullOrWhiteSpace(value: runId) || runId == "." || runId == ".." ||
                runId.Any(c => !char.IsLetterOrDigit(c: c) && c != '_' && c != '-'))
                throw new ArgumentException(
                    message: "Invalid benchmark run id; use letters, digits, underscore and hyphen.");
        }

        private string StatePath(string slug)
        {
            if (string.IsNullOrEmpty(value: slug) || Path.GetFileName(path: slug) != slug ||
                slug.Contains(value: "..") ||
                slug.IndexOfAny(anyOf: Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException(message: "Invalid benchmark target slug.");
            return Path.Combine(path1: DirectoryPath, path2: slug + ".state.json");
        }

        public bool HasManifest => File.Exists(path: Path.Combine(path1: DirectoryPath, path2: "manifest.json"));

        public void SaveManifest(BenchmarkRunManifest manifest)
        {
            AtomicWrite(path: Path.Combine(path1: DirectoryPath, path2: "manifest.json"),
                content: JsonConvert.SerializeObject(value: manifest, settings: JsonSettings));
        }

        public BenchmarkRunManifest LoadManifest()
        {
            return JsonConvert.DeserializeObject<BenchmarkRunManifest>(
                       value: File.ReadAllText(path: Path.Combine(path1: DirectoryPath, path2: "manifest.json")),
                       settings: JsonSettings)
                   ?? throw new InvalidDataException(message: "Empty benchmark manifest.");
        }

        public void Save(string slug, BenchmarkTargetState state)
        {
            string marker = CompletionPath(slug: slug);
            if (!state.ReportsWritten && File.Exists(path: marker)) File.Delete(path: marker);
            AtomicWrite(path: StatePath(slug: slug),
                content: JsonConvert.SerializeObject(value: state, settings: JsonSettings));
            if (state.ReportsWritten) MarkCompleted(slug: slug);
        }

        public string CompletionPath(string slug)
        {
            return StatePath(slug: slug) + ".completed";
        }

        public void MarkCompleted(string slug)
        {
            AtomicWrite(path: CompletionPath(slug: slug), content: "completed\n");
        }

        public BenchmarkTargetState Load(string slug)
        {
            return File.Exists(path: StatePath(slug: slug))
                ? JsonConvert.DeserializeObject<BenchmarkTargetState>(
                      value: File.ReadAllText(path: StatePath(slug: slug)), settings: JsonSettings)
                  ?? throw new InvalidDataException(message: "Empty benchmark checkpoint.")
                : null;
        }

        public bool NeedsWork(BenchmarkRunManifest manifest, BenchmarkStoredTarget target)
        {
            BenchmarkTargetState state = Load(slug: target.Slug);
            state?.ValidateIdentity(runId: manifest.RunId, suiteVersion: manifest.SuiteVersion,
                modelId: target.LabelOrModel);
            state?.Validate(plan: manifest.Scenarios);
            bool needed = state?.ReportsWritten != true ||
                          manifest.Scenarios.Any(p => !state.IsFinalized(id: p.Id, repetition: p.Repetition)) ||
                          !File.Exists(path: Path.Combine(path1: _resultsRoot, path2: target.Slug + ".json"));
            if (!needed && !File.Exists(path: CompletionPath(slug: target.Slug))) MarkCompleted(slug: target.Slug);
            return needed;
        }

        public static void AtomicWrite(string path, string content,
            Action<string, string> commit = null, Action<int> backoff = null)
        {
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: Path.GetFullPath(path: path)));
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString(format: "N");
            try
            {
                using (FileStream stream = new(path: temporary, mode: FileMode.CreateNew, access: FileAccess.Write,
                           share: FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(s: content);
                    stream.Write(array: bytes, offset: 0, count: bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                for (int attempt = 0;; attempt++)
                    try
                    {
                        if (commit != null) commit(arg1: temporary, arg2: path);
                        else if (File.Exists(path: path))
                            File.Replace(sourceFileName: temporary, destinationFileName: path,
                                destinationBackupFileName: null);
                        else File.Move(sourceFileName: temporary, destFileName: path);
                        break;
                    }
                    catch (Exception error) when (attempt < 3 &&
                                                  (error is IOException || error is UnauthorizedAccessException))
                    {
                        int milliseconds = 15 << attempt;
                        if (backoff != null) backoff(obj: milliseconds);
#if !UNITY_WEBGL
                        else System.Threading.Thread.Sleep(milliseconds);
#endif
                    }
            }
            finally
            {
                if (File.Exists(path: temporary)) File.Delete(path: temporary);
            }
        }

        public static IReadOnlyList<string> ListIncompleteRuns(string root, Action<string> reportIssue = null)
        {
            string runs = Path.Combine(path1: root, path2: ".runs");
            if (!Directory.Exists(path: runs)) return Array.Empty<string>();
            List<string> incomplete = new();
            foreach (string folder in Directory.GetDirectories(path: runs)
                         .OrderByDescending(keySelector: Path.GetFileName, comparer: StringComparer.Ordinal))
                try
                {
                    BenchmarkRunStore store = new(resultsRoot: root, runId: Path.GetFileName(path: folder));
                    if (!store.HasManifest) continue;
                    BenchmarkRunManifest manifest = store.LoadManifest();
                    if (manifest.RunId != Path.GetFileName(path: folder) || manifest.Targets == null ||
                        manifest.Targets.Count == 0 || manifest.FormatVersion != 1)
                        throw new InvalidDataException(message: "Invalid manifest identity or format.");
                    if (manifest.Targets.Any(t => !File.Exists(path: store.CompletionPath(slug: t.Slug))))
                        incomplete.Add(item: manifest.RunId);
                }
                catch (Exception error) when (error is ArgumentException || error is IOException ||
                                              error is JsonException ||
                                              error is InvalidDataException || error is FormatException ||
                                              error is UnauthorizedAccessException || error is NullReferenceException)
                {
                    string message = $"Skipped benchmark run folder '{folder}': {error.Message}";
                    if (reportIssue != null) reportIssue(obj: message);
                    else System.Diagnostics.Trace.TraceWarning(message: message);
                }

            return incomplete;
        }

        /// <summary>Backs up all artifacts the selected report writer can replace, without taking another target's files.</summary>
        public static IReadOnlyList<string> BackupReportFiles(string root, string stem, string stamp)
        {
            if (Path.GetFileName(path: stem) != stem || Path.GetFileName(path: stamp) != stamp)
                throw new ArgumentException(
                    message: "Expected a report stem and timestamp without directory components.");
            List<string> longer = Directory.GetFiles(path: root, searchPattern: "BENCHMARK_*.json")
                .Select(selector: Path.GetFileNameWithoutExtension)
                .Where(other =>
                    other.Length > stem.Length &&
                    other.StartsWith(value: stem, comparisonType: StringComparison.Ordinal))
                .ToList();
            List<string> backups = new();
            foreach (string source in Directory.GetFiles(path: root))
            {
                string name = Path.GetFileName(path: source);
                string extension = Path.GetExtension(path: source);
                bool own = name.StartsWith(value: stem + ".", comparisonType: StringComparison.Ordinal) ||
                           name.StartsWith(value: stem + "_", comparisonType: StringComparison.Ordinal);
                if (longer.Any(other =>
                        name.StartsWith(value: other + ".", comparisonType: StringComparison.Ordinal) ||
                        name.StartsWith(value: other + "_", comparisonType: StringComparison.Ordinal))) own = false;
                if (name != "INDEX.md" &&
                    (!own || !new[] { ".json", ".jsonl", ".md", ".png", ".svg", ".lua" }.Contains(value: extension)))
                    continue;
                string destination = source + ".bak-" + stamp + (name == "INDEX.md" ? "-" + stem : "");
                int suffix = 1;
                string unique = destination;
                while (File.Exists(path: unique)) unique = destination + "-" + suffix++;
                destination = unique;
                File.Copy(sourceFileName: source, destFileName: destination, overwrite: false);
                backups.Add(item: destination);
            }

            return backups;
        }

        /// <summary>Imports the flattened public report without recomputing any saved score or changing its result JSON.</summary>
        public static BenchmarkTargetState ImportReport(string json, string markdown = null,
            string toolTraceJsonl = null)
        {
            JObject document = BenchmarkJson.ParseObject(json: json);
            BenchmarkTargetState state = new()
            {
                PreserveResultOrder = true,
                Metadata = document[propertyName: "metadata"]?.ToObject<BenchmarkRunMetadata>()
                           ?? throw new InvalidDataException(message: "Report metadata is missing.")
            };
            JArray rows = document[propertyName: "results"] as JArray ??
                          throw new InvalidDataException(message: "Report results are missing.");
            IReadOnlyList<string> rawRows = BenchmarkJson.RawArrayObjects(json: json, propertyName: "results");
            int rowIndex = 0;
            foreach (JObject row in rows.Cast<JObject>())
            {
                JObject data = (JObject)row.DeepClone();
                data.Remove(propertyName: "penalties");
                if (row[propertyName: "penaltyDetails"] != null)
                    data[propertyName: "penalties"] = row[propertyName: "penaltyDetails"];
                ScenarioResult result = data.ToObject<ScenarioResult>();
                result.Score = GoalScore.Restore(
                    checkpointScore: (double?)row[propertyName: "checkpointScore"] ?? 0,
                    penalties: (double?)row[propertyName: "penalties"] ?? 0,
                    hardCap: (int?)row[propertyName: "hardCap"],
                    judgeScore: (double?)row[propertyName: "judgeScore"] ?? double.NaN,
                    judgeWeight: (double?)row[propertyName: "judgeWeight"] ?? 0,
                    mergedBase: (double?)row[propertyName: "mergedBase"] ?? (double?)row[propertyName: "base"] ?? 0,
                    correctnessBonus: (double?)row[propertyName: "correctnessBonus"] ??
                                      (double?)row[propertyName: "bonus"] ?? 0,
                    tokenBonus: (double?)row[propertyName: "tokenBonus"] ?? 0,
                    timeBonus: (double?)row[propertyName: "timeBonus"] ?? 0,
                    efficiencyBonus: (double?)row[propertyName: "efficiencyBonus"] ?? 0,
                    bonus: (double?)row[propertyName: "bonus"] ?? 0,
                    @base: (double?)row[propertyName: "base"] ?? 0, total: (double?)row[propertyName: "total"] ?? 0,
                    classification: Enum.TryParse(value: (string)row[propertyName: "classification"],
                        result: out BenchmarkClassification classification)
                        ? classification
                        : BenchmarkClassification.Fail);
                result.ImportedJson = rawRows[index: rowIndex++];
                state.Results.Add(item: result);
            }

            state.ReportsWritten = true;
            state.Segments = state.Metadata.Segments;
            state.LegacyWallSeconds = (double?)document[propertyName: "metadata"]?["totalWallSeconds"]
                                      ?? (double?)document[propertyName: "summary"]?["totalWallSeconds"]
                                      ?? ((double?)document[propertyName: "summary"]?["totalLatencyMs"] ??
                                          state.Results.Sum(result => result.LatencyMs)) / 1000.0;
            state.SeedLegacySegment();
            if (markdown != null || toolTraceJsonl != null)
                BenchmarkLegacyReportEvidence.Restore(state: state, markdown: markdown, toolTraceJsonl: toolTraceJsonl);
            state.BaselineSummaryJson =
                BenchmarkJson.ParseObject(json: BenchmarkReportFormatter.ToJson(report: state.ToReport()))[
                        propertyName: "summary"]
                    .ToString(formatting: Formatting.None);
            state.OriginalSummaryJson = document[propertyName: "summary"]?.ToString(formatting: Formatting.None) ?? "";
            return state;
        }
    }
}
