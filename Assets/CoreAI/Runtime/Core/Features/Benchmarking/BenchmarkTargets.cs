using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CoreAI.Benchmarking
{
    /// <summary>
    /// One model endpoint of a multi-target benchmark run: a model id served by an OpenAI-compatible base URL,
    /// an optional API key, an optional short label and an optional display name.
    /// <para>
    /// Three names, three jobs. <see cref="Model"/> is what the provider is asked for. <see cref="Label"/> is the
    /// operator's handle: artifact file names, checkpoint slugs and the OnlyTargets filter use it (else the model
    /// id). <see cref="ExplicitDisplayName"/> is the name a reader sees: reports record it as their model id, and
    /// cards and charts print it. Without a display name the handle names the report, as before display names
    /// existed, so existing target lists and resumed runs behave unchanged; give one so a short label never
    /// becomes a report's model id.
    /// </para>
    /// </summary>
    public sealed class BenchmarkTarget
    {
        /// <summary>
        /// Prefix that turns <see cref="ApiKey"/> into a reference to an environment variable
        /// (<c>env:OPENROUTER_API_KEY</c>), so a target list can be stored or logged without the secret.
        /// </summary>
        public const string ApiKeyEnvPrefix = "env:";

        /// <param name="model">Model id sent to the provider.</param>
        /// <param name="baseUrl">OpenAI-compatible base URL.</param>
        /// <param name="apiKey">Literal key, <c>env:VAR</c> reference, or empty.</param>
        /// <param name="label">Optional short handle for file names and the target filter.</param>
        /// <param name="reasoningEffort">
        /// Optional <c>reasoning_effort</c>, stored lower-case; validate it with
        /// <see cref="BenchmarkTargetList.TryNormalizeReasoningEffort"/> first.
        /// </param>
        /// <param name="extraBodyJson">Optional provider body fields for this target: the text of one JSON object.</param>
        /// <param name="temperature">Optional sampling temperature from 0 to 2.</param>
        /// <param name="displayName">Optional name reports, cards and charts show, e.g. the provider's own model name.</param>
        public BenchmarkTarget(string model, string baseUrl, string apiKey = "", string label = "",
            string reasoningEffort = "", string extraBodyJson = "", float? temperature = null,
            string displayName = "")
        {
            if (temperature.HasValue && (float.IsNaN(f: temperature.Value) ||
                                         float.IsInfinity(f: temperature.Value) || temperature.Value < 0f ||
                                         temperature.Value > 2f))
                throw new ArgumentOutOfRangeException(paramName: nameof(temperature),
                    message: "Temperature must be a finite number from 0 to 2.");

            Model = (model ?? "").Trim();
            BaseUrl = BenchmarkTargetList.NormalizeBaseUrl(baseUrl: baseUrl);
            ApiKey = (apiKey ?? "").Trim();
            Label = (label ?? "").Trim();
            ReasoningEffort = (reasoningEffort ?? "").Trim().ToLowerInvariant();
            ExtraBodyJson = (extraBodyJson ?? "").Trim();
            Temperature = temperature;
            ExplicitDisplayName = (displayName ?? "").Trim();
        }

        /// <summary>Model id sent to the provider.</summary>
        public string Model { get; }

        /// <summary>Absolute http(s) base URL without a trailing slash.</summary>
        public string BaseUrl { get; }

        /// <summary>Literal key, an <see cref="ApiKeyEnvPrefix"/> reference, or empty for keyless servers.</summary>
        public string ApiKey { get; }

        /// <summary>Optional short handle; empty when the model id is the handle.</summary>
        public string Label { get; }

        /// <summary>The display name the target was given; empty when it has none (see <see cref="DisplayName"/>).</summary>
        public string ExplicitDisplayName { get; }

        /// <summary>This target's own <c>reasoning_effort</c>; empty to use the suite default.</summary>
        public string ReasoningEffort { get; }

        /// <summary>
        /// Provider body fields for this target only (one JSON object, empty when none). The suite validates them
        /// with the provider-body rules, merges them over the shared body and sets the effort on top.
        /// </summary>
        public string ExtraBodyJson { get; }

        /// <summary>Optional sampling temperature (0..2); null leaves the provider/model default unchanged.</summary>
        public float? Temperature { get; }

        /// <summary>
        /// The operator's handle: the label, else the model id. Artifact file names, checkpoint slugs and the
        /// OnlyTargets filter go by it, so a display name never renames files or breaks a filter.
        /// </summary>
        public string Handle => Label.Length > 0 ? Label : Model;

        /// <summary>
        /// The name reports (their <c>modelId</c>), progress lines, model cards and charts use for this target:
        /// the display name, else the <see cref="Handle"/>.
        /// </summary>
        public string DisplayName => ExplicitDisplayName.Length > 0 ? ExplicitDisplayName : Handle;

        /// <summary>True when <see cref="ApiKey"/> names an environment variable instead of holding the key.</summary>
        public bool HasKeyReference =>
            ApiKey.StartsWith(value: ApiKeyEnvPrefix, comparisonType: StringComparison.OrdinalIgnoreCase);

        /// <summary>True when the label adds information the model id does not carry.</summary>
        public bool HasDistinctLabel => Label.Length > 0 &&
                                        !string.Equals(a: Label, b: Model, comparisonType: StringComparison.Ordinal);

        /// <summary>
        /// True when reports name the target by something other than the model id, so the report must record the
        /// model id separately (the harness writes it into the backend field).
        /// </summary>
        public bool HasDistinctDisplayName =>
            !string.Equals(a: DisplayName, b: Model, comparisonType: StringComparison.Ordinal);

        /// <summary>The key to send: a literal key as is, an <c>env:</c> reference read from the environment.</summary>
        public string ResolveApiKey()
        {
            if (!HasKeyReference) return ApiKey;

            string variable = ApiKey.Substring(startIndex: ApiKeyEnvPrefix.Length).Trim();
            return variable.Length == 0 ? "" : Environment.GetEnvironmentVariable(variable: variable)?.Trim() ?? "";
        }

        /// <summary>This target's effort, else <paramref name="defaultEffort"/> (the suite-wide default).</summary>
        public string EffectiveReasoningEffort(string defaultEffort)
        {
            return ReasoningEffort.Length > 0 ? ReasoningEffort : (defaultEffort ?? "").Trim().ToLowerInvariant();
        }

        internal BenchmarkTarget WithLabel(string label)
        {
            return new BenchmarkTarget(model: Model, baseUrl: BaseUrl, apiKey: ApiKey, label: label,
                reasoningEffort: ReasoningEffort, extraBodyJson: ExtraBodyJson, temperature: Temperature,
                displayName: ExplicitDisplayName);
        }

        internal BenchmarkTarget WithDisplayName(string displayName)
        {
            return new BenchmarkTarget(model: Model, baseUrl: BaseUrl, apiKey: ApiKey, label: Label,
                reasoningEffort: ReasoningEffort, extraBodyJson: ExtraBodyJson, temperature: Temperature,
                displayName: displayName);
        }
    }

    /// <summary>
    /// Parses and serializes the target list of a multi-target benchmark run
    /// (<see cref="EnvTargets"/>, the batchmode <c>-coreAiBenchmarkTargets</c> argument and the benchmark window).
    /// <para>Accepted forms:</para>
    /// <list type="bullet">
    ///   <item>JSON array: <c>[{"label":"q4","displayName":"Qwen 3.5 4B Q4","model":"qwen3.5-4b",
    ///   "baseUrl":"http://127.0.0.1:8831/v1","apiKey":"env:KEY","reasoningEffort":"high","extraBody":{"top_k":20}}]</c>.
    ///   Keys are case-insensitive; <c>model</c> and <c>baseUrl</c> are required, <c>"enabled": false</c> skips an
    ///   entry. <c>extraBody</c> is a JSON object (or a string holding one). Optional <c>temperature</c> (alias
    ///   <c>temp</c>) is a number from 0 to 2, and optional <c>displayName</c> (alias <c>display_name</c>) is the name
    ///   reports show; both are JSON only.</item>
    ///   <item>Compact: entries separated by <c>;</c> or new lines, each <c>label|model|baseUrl|apiKey|effort</c>. The base
    ///   URL is found by its <c>http://</c>/<c>https://</c> scheme; one field before it is the model, two are label and
    ///   model; after it come the key and then the effort (<c>baseUrl||high</c> sets an effort without a key). Blank
    ///   entries and lines starting with <c>#</c> are ignored.</item>
    ///   <item><c>@path</c>: either form read from a file.</item>
    /// </list>
    /// Targets that end up with the same handle get a <c>#2</c>, <c>#3</c>… label so every artifact stays distinct,
    /// and targets that end up with the same display name get a <c>#2</c>, <c>#3</c>… display name so every report
    /// stays distinct.
    /// </summary>
    public static class BenchmarkTargetList
    {
        /// <summary>Env var holding the target list. Empty or unset means the classic single-model run.</summary>
        public const string EnvTargets = "COREAI_BENCHMARK_TARGETS";

        /// <summary>Env var capping how many targets run at the same time. Empty, 0 or invalid means all of them.</summary>
        public const string EnvParallel = "COREAI_BENCHMARK_PARALLEL";

        /// <summary>
        /// Env var with the suite-wide <c>reasoning_effort</c> for every target without its own and for the
        /// single-model run. Empty means the provider default.
        /// </summary>
        public const string EnvReasoningEffort = "COREAI_BENCHMARK_REASONING_EFFORT";

        /// <summary>The provider body parameter an effort becomes.</summary>
        public const string ReasoningEffortBodyKey = "reasoning_effort";

        /// <summary>Accepted <c>reasoning_effort</c> values, lowest first.</summary>
        public static readonly IReadOnlyList<string> ReasoningEfforts = new[]
            { "none", "low", "medium", "high", "xhigh" };

        /// <summary>
        /// Validates an effort: empty means "not set" and is accepted as <c>""</c>; otherwise one of
        /// <see cref="ReasoningEfforts"/>, case-insensitive, returned lower-case.
        /// </summary>
        public static bool TryNormalizeReasoningEffort(string raw, out string effort)
        {
            string trimmed = (raw ?? "").Trim().ToLowerInvariant();
            foreach (string allowed in ReasoningEfforts)
                if (trimmed.Length == 0 || trimmed == allowed)
                {
                    effort = trimmed;
                    return true;
                }

            effort = "";
            return false;
        }

        /// <summary>The message for an effort that <see cref="TryNormalizeReasoningEffort"/> rejected.</summary>
        public static string ReasoningEffortError(string raw)
        {
            return
                $"reasoning effort '{(raw ?? "").Trim()}' must be one of {string.Join(separator: ", ", values: ReasoningEfforts)}";
        }

        /// <summary>Parses an optional temperature for a target row; empty means provider default.</summary>
        public static bool TryParseTemperature(string raw, out float? temperature)
        {
            temperature = null;
            if (string.IsNullOrWhiteSpace(value: raw)) return true;

            if (!double.TryParse(s: raw, style: NumberStyles.Float, provider: CultureInfo.InvariantCulture,
                    result: out double value) ||
                double.IsNaN(d: value) || double.IsInfinity(d: value) || value < 0 || value > 2)
                return false;

            temperature = (float)value;
            return true;
        }

        /// <summary>Parses <paramref name="spec"/>; an empty spec yields an empty list.</summary>
        /// <exception cref="FormatException">The spec is malformed; the message names every bad entry.</exception>
        public static List<BenchmarkTarget> Parse(string spec)
        {
            if (!TryParse(spec: spec, targets: out List<BenchmarkTarget> targets, error: out string error))
                throw new FormatException(message: error);

            return targets;
        }

        /// <summary>Parses <paramref name="spec"/> without throwing; <paramref name="error"/> lists every problem found.</summary>
        public static bool TryParse(string spec, out List<BenchmarkTarget> targets, out string error)
        {
            targets = new List<BenchmarkTarget>();
            error = null;
            string text = (spec ?? "").Trim();
            if (text.Length == 0) return true;

            if (text[index: 0] == '@')
            {
                string path = text.Substring(startIndex: 1).Trim().Trim(trimChar: '"');
                try
                {
                    text = File.ReadAllText(path: path).Trim();
                }
                catch (Exception ex)
                {
                    error = $"cannot read the target file '{path}': {ex.Message}";
                    return false;
                }

                if (text.Length == 0) return true;
            }

            List<string> problems = new();
            List<BenchmarkTarget> parsed = text[index: 0] == '['
                ? ParseJson(text: text, problems: problems)
                : ParseCompact(text: text, problems: problems);
            if (problems.Count > 0)
            {
                error = "Invalid benchmark target list: " + string.Join(separator: "; ", values: problems);
                return false;
            }

            targets = DisambiguateDisplayNames(parsed: parsed);
            return true;
        }

        /// <summary>
        /// Serializes <paramref name="targets"/> as the JSON form <see cref="Parse"/> reads back. A literal key is
        /// written only when <paramref name="includeLiteralKeys"/> is true; an <c>env:</c> reference always is.
        /// </summary>
        public static string ToJson(IReadOnlyList<BenchmarkTarget> targets, bool includeLiteralKeys)
        {
            StringBuilder sb = new();
            sb.Append(value: '[');
            for (int i = 0; i < (targets?.Count ?? 0); i++)
            {
                BenchmarkTarget t = targets[index: i];
                if (i > 0) sb.Append(value: ',');

                sb.Append(value: "{\"model\":").Append(value: Quote(value: t.Model)).Append(value: ",\"baseUrl\":")
                    .Append(value: Quote(value: t.BaseUrl));
                if (t.Label.Length > 0) sb.Append(value: ",\"label\":").Append(value: Quote(value: t.Label));

                if (t.ExplicitDisplayName.Length > 0)
                    sb.Append(value: ",\"displayName\":").Append(value: Quote(value: t.ExplicitDisplayName));

                if (t.ApiKey.Length > 0 && (includeLiteralKeys || t.HasKeyReference))
                    sb.Append(value: ",\"apiKey\":").Append(value: Quote(value: t.ApiKey));

                if (t.ReasoningEffort.Length > 0)
                    sb.Append(value: ",\"reasoningEffort\":").Append(value: Quote(value: t.ReasoningEffort));

                if (t.ExtraBodyJson.Length > 0) sb.Append(value: ",\"extraBody\":").Append(value: t.ExtraBodyJson);

                if (t.Temperature.HasValue)
                    sb.Append(value: ",\"temperature\":")
                        .Append(
                            value: t.Temperature.Value.ToString(format: "R", provider: CultureInfo.InvariantCulture));

                sb.Append(value: '}');
            }

            return sb.Append(value: ']').ToString();
        }

        /// <summary>
        /// How many targets run at the same time: <paramref name="raw"/> clamped to 1..<paramref name="targetCount"/>;
        /// empty, 0 or anything unparsable means all targets.
        /// </summary>
        public static int ResolveParallelism(string raw, int targetCount)
        {
            if (targetCount <= 0) return 0;

            if (int.TryParse(s: (raw ?? "").Trim(), style: NumberStyles.Integer, provider: CultureInfo.InvariantCulture,
                    result: out int value)
                && value >= 1)
                return Math.Min(val1: value, val2: targetCount);

            return targetCount;
        }

        /// <summary>Trims the URL and drops trailing slashes; returns "" for a blank value.</summary>
        public static string NormalizeBaseUrl(string baseUrl)
        {
            return string.IsNullOrWhiteSpace(value: baseUrl) ? "" : baseUrl.Trim().TrimEnd(trimChar: '/');
        }

        /// <summary>True for an absolute http or https URL.</summary>
        public static bool IsHttpUrl(string value)
        {
            return Uri.TryCreate(uriString: (value ?? "").Trim(), uriKind: UriKind.Absolute, result: out Uri uri)
                   && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static List<BenchmarkTarget> ParseCompact(string text, List<string> problems)
        {
            List<BenchmarkTarget> targets = new();
            string[] entries = text.Split(separator: new[] { ';', '\n', '\r' }, options: StringSplitOptions.None);
            int number = 0;
            foreach (string rawEntry in entries)
            {
                string entry = rawEntry.Trim();
                if (entry.Length == 0 || entry[index: 0] == '#') continue;

                number++;
                string[] fields = entry.Split(separator: '|');
                for (int i = 0; i < fields.Length; i++) fields[i] = fields[i].Trim();

                int urlIndex = -1;
                int urlCount = 0;
                for (int i = 0; i < fields.Length; i++)
                    if (IsHttpUrl(value: fields[i]))
                    {
                        urlIndex = urlIndex < 0 ? i : urlIndex;
                        urlCount++;
                    }

                if (urlCount == 0)
                {
                    problems.Add(item: $"entry {number} '{Redact(entry: entry)}' has no http(s) base URL");
                    continue;
                }

                if (urlCount > 1)
                {
                    problems.Add(item: $"entry {number} '{Redact(entry: entry)}' has more than one base URL");
                    continue;
                }

                int afterUrl = fields.Length - urlIndex - 1;
                if (urlIndex == 0 || urlIndex > 2 || afterUrl > 2)
                {
                    problems.Add(
                        item: $"entry {number} '{Redact(entry: entry)}' must be label|model|baseUrl|apiKey|effort " +
                              "(label, apiKey and effort optional)");
                    continue;
                }

                string label = urlIndex == 2 ? fields[0] : "";
                string model = fields[urlIndex - 1];
                string key = afterUrl >= 1 ? fields[urlIndex + 1] : "";
                string effort = afterUrl == 2 ? fields[urlIndex + 2] : "";
                // WHY: "baseUrl|high" would silently send "high" as the API key; the effort has its own field.
                if (afterUrl == 1 && key.Length > 0 && IsReasoningEffortWord(value: key))
                {
                    problems.Add(
                        item:
                        $"entry {number} '{Redact(entry: entry)}' is ambiguous: write baseUrl||{key.ToLowerInvariant()} " +
                        "for an effort without a key");
                    continue;
                }

                AddValidated(targets: targets, problems: problems, number: number, model: model,
                    baseUrl: fields[urlIndex], key: key, label: label, effort: effort, extraBody: null);
            }

            return targets;
        }

        private static List<BenchmarkTarget> ParseJson(string text, List<string> problems)
        {
            List<BenchmarkTarget> targets = new();
            object root;
            MiniJsonReader reader = new(text: text);
            try
            {
                root = reader.ReadDocument();
            }
            catch (FormatException ex)
            {
                problems.Add(item: "malformed JSON: " + ex.Message);
                return targets;
            }

            if (root is not List<object> array)
            {
                problems.Add(item: "the JSON form must be an array of target objects");
                return targets;
            }

            for (int i = 0; i < array.Count; i++)
            {
                int number = i + 1;
                if (array[index: i] is not Dictionary<string, object> obj)
                {
                    problems.Add(item: $"entry {number} is not a JSON object");
                    continue;
                }

                string model = null;
                string baseUrl = null;
                string key = null;
                string label = null;
                string displayName = null;
                string effort = null;
                string extraBody = null;
                float? temperature = null;
                bool enabled = true;
                bool valid = true;
                foreach (KeyValuePair<string, object> property in obj)
                    switch (property.Key.ToLowerInvariant())
                    {
                        case "model":
                        case "modelid":
                        case "model_id":
                            valid &= ReadString(property: property, number: number, problems: problems,
                                value: out model);
                            break;
                        case "baseurl":
                        case "base_url":
                        case "url":
                        case "endpoint":
                            valid &= ReadString(property: property, number: number, problems: problems,
                                value: out baseUrl);
                            break;
                        case "apikey":
                        case "api_key":
                        case "key":
                            valid &= ReadString(property: property, number: number, problems: problems, value: out key);
                            break;
                        case "label":
                        case "name":
                            valid &= ReadString(property: property, number: number, problems: problems,
                                value: out label);
                            break;
                        case "displayname":
                        case "display_name":
                            valid &= ReadString(property: property, number: number, problems: problems,
                                value: out displayName);
                            break;
                        case "reasoningeffort":
                        case "reasoning_effort":
                        case "effort":
                            valid &= ReadString(property: property, number: number, problems: problems,
                                value: out effort);
                            break;
                        case "extrabody":
                        case "extra_body":
                            valid &= ReadExtraBody(property: property, number: number, problems: problems,
                                reader: reader, extraBody: out extraBody);
                            break;
                        case "temperature":
                        case "temp":
                            if (property.Value == null)
                            {
                                temperature = null;
                            }
                            else if (property.Value is double value && !double.IsNaN(d: value) &&
                                     !double.IsInfinity(d: value) && value >= 0 && value <= 2)
                            {
                                temperature = (float)value;
                            }
                            else
                            {
                                problems.Add(item: $"entry {number}: '{property.Key}' must be a number from 0 to 2");
                                valid = false;
                            }

                            break;
                        case "enabled":
                            if (property.Value is bool flag)
                            {
                                enabled = flag;
                            }
                            else
                            {
                                problems.Add(item: $"entry {number}: 'enabled' must be true or false");
                                valid = false;
                            }

                            break;
                        default:
                            problems.Add(item: $"entry {number}: unknown property '{property.Key}'");
                            valid = false;
                            break;
                    }

                if (valid && enabled)
                    AddValidated(targets: targets, problems: problems, number: number, model: model, baseUrl: baseUrl,
                        key: key, label: label, effort: effort, extraBody: extraBody, temperature: temperature,
                        displayName: displayName);
            }

            return targets;
        }

        /// <summary>
        /// Reads <c>extraBody</c>: a JSON object, or a string holding one (the form a text field produces). The
        /// object's own text is kept so the suite can validate it with the provider-body rules.
        /// </summary>
        private static bool ReadExtraBody(KeyValuePair<string, object> property, int number, List<string> problems,
            MiniJsonReader reader, out string extraBody)
        {
            extraBody = null;
            switch (property.Value)
            {
                case null:
                    extraBody = "";
                    return true;
                case Dictionary<string, object> obj:
                    extraBody = reader.RawTextOf(obj: obj);
                    return true;
                case string text when text.Trim().Length == 0:
                    extraBody = "";
                    return true;
                case string text:
                    if (TryReadJsonObjectText(json: text, objectText: out string objectText))
                    {
                        extraBody = objectText;
                        return true;
                    }

                    break;
            }

            problems.Add(item: $"entry {number}: '{property.Key}' must be a JSON object");
            return false;
        }

        /// <summary>
        /// True when <paramref name="json"/> is one JSON object; <paramref name="objectText"/> is its trimmed text.
        /// Empty input is accepted as "no object".
        /// </summary>
        public static bool TryReadJsonObjectText(string json, out string objectText)
        {
            objectText = "";
            string trimmed = (json ?? "").Trim();
            if (trimmed.Length == 0) return true;

            try
            {
                if (new MiniJsonReader(text: trimmed).ReadDocument() is Dictionary<string, object>)
                {
                    objectText = trimmed;
                    return true;
                }
            }
            catch (FormatException)
            {
                return false;
            }

            return false;
        }

        private static bool IsReasoningEffortWord(string value)
        {
            string trimmed = (value ?? "").Trim();
            return trimmed.Length > 0 && TryNormalizeReasoningEffort(raw: trimmed, effort: out _);
        }

        private static bool ReadString(KeyValuePair<string, object> property, int number, List<string> problems,
            out string value)
        {
            value = property.Value switch
            {
                null => "",
                string s => s,
                _ => null
            };
            if (value != null) return true;

            problems.Add(item: $"entry {number}: '{property.Key}' must be a string");
            return false;
        }

        private static void AddValidated(List<BenchmarkTarget> targets, List<string> problems, int number,
            string model, string baseUrl, string key, string label, string effort, string extraBody,
            float? temperature = null, string displayName = "")
        {
            if (string.IsNullOrWhiteSpace(value: model))
            {
                problems.Add(item: $"entry {number} has no model id");
                return;
            }

            if (!IsHttpUrl(value: baseUrl))
            {
                problems.Add(item: $"entry {number} ({model.Trim()}) needs an absolute http(s) base URL, got " +
                                   $"'{(baseUrl ?? "").Trim()}'");
                return;
            }

            if (!TryNormalizeReasoningEffort(raw: effort, effort: out string normalizedEffort))
            {
                problems.Add(item: $"entry {number} ({model.Trim()}): {ReasoningEffortError(raw: effort)}");
                return;
            }

            targets.Add(item: new BenchmarkTarget(model: model, baseUrl: baseUrl, apiKey: key, label: label,
                reasoningEffort: normalizedEffort, extraBodyJson: extraBody, temperature: temperature,
                displayName: displayName));
        }

        /// <summary>
        /// Makes handles and display names unique, in list order. A repeated handle gets a numbered label (the
        /// artifact stem and filter follow it); a repeated display name then gets a numbered display name, so the
        /// label of a target that already has a unique handle never changes. Without display names both sets hold
        /// the same strings and this is the numbering lists always had.
        /// </summary>
        private static List<BenchmarkTarget> DisambiguateDisplayNames(List<BenchmarkTarget> parsed)
        {
            List<BenchmarkTarget> result = new(capacity: parsed.Count);
            HashSet<string> handles = new(comparer: StringComparer.OrdinalIgnoreCase);
            HashSet<string> names = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (BenchmarkTarget target in parsed)
            {
                BenchmarkTarget unique = target;
                for (int n = 2; !handles.Add(item: unique.Handle); n++)
                    unique = target.WithLabel(label: $"{target.Handle}#{n}");

                string baseName = unique.DisplayName;
                for (int n = 2; !names.Add(item: unique.DisplayName); n++)
                    unique = unique.WithDisplayName(displayName: $"{baseName}#{n}");

                result.Add(item: unique);
            }

            return result;
        }

        /// <summary>Keeps keys out of error messages: anything after the URL field is replaced.</summary>
        private static string Redact(string entry)
        {
            string[] fields = entry.Split(separator: '|');
            for (int i = 0; i < fields.Length; i++)
                if (IsHttpUrl(value: fields[i].Trim()) && i + 1 < fields.Length)
                    return string.Join(separator: "|", value: fields, startIndex: 0, count: i + 1) + "|***";

            return entry;
        }

        private static string Quote(string value)
        {
            StringBuilder sb = new(value: "\"");
            foreach (char c in value ?? "")
                switch (c)
                {
                    case '"':
                        sb.Append(value: "\\\"");
                        break;
                    case '\\':
                        sb.Append(value: "\\\\");
                        break;
                    case '\n':
                        sb.Append(value: "\\n");
                        break;
                    case '\r':
                        sb.Append(value: "\\r");
                        break;
                    case '\t':
                        sb.Append(value: "\\t");
                        break;
                    default:
                        if (c < ' ')
                            sb.Append(value: "\\u")
                                .Append(value: ((int)c).ToString(format: "x4", provider: CultureInfo.InvariantCulture));
                        else
                            sb.Append(value: c);

                        break;
                }

            return sb.Append(value: '"').ToString();
        }

        /// <summary>
        /// Minimal JSON reader for the target list. WHY: this assembly has no engine or package references,
        /// so it cannot use Newtonsoft or System.Text.Json; the list is small and only needs objects, arrays,
        /// strings, numbers, booleans and null.
        /// </summary>
        private sealed class MiniJsonReader
        {
            private readonly string _text;
            private readonly Dictionary<object, string> _objectText = new();
            private int _pos;

            public MiniJsonReader(string text)
            {
                _text = text;
            }

            /// <summary>The source text of an object this reader produced.</summary>
            public string RawTextOf(Dictionary<string, object> obj)
            {
                return obj != null && _objectText.TryGetValue(key: obj, value: out string text) ? text : "";
            }

            public object ReadDocument()
            {
                object value = ReadValue();
                SkipWhitespace();
                if (_pos < _text.Length) throw Error(message: "unexpected text after the document");

                return value;
            }

            private object ReadValue()
            {
                SkipWhitespace();
                if (_pos >= _text.Length) throw Error(message: "unexpected end of input");

                char c = _text[index: _pos];
                switch (c)
                {
                    case '{':
                        return ReadObject();
                    case '[':
                        return ReadArray();
                    case '"':
                        return ReadString();
                    case 't':
                        Expect(literal: "true");
                        return true;
                    case 'f':
                        Expect(literal: "false");
                        return false;
                    case 'n':
                        Expect(literal: "null");
                        return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();

                        throw Error(message: $"unexpected character '{c}'");
                }
            }

            private Dictionary<string, object> ReadObject()
            {
                int start = _pos;
                Dictionary<string, object> obj = ReadObjectBody();
                _objectText[key: obj] = _text.Substring(startIndex: start, length: _pos - start);
                return obj;
            }

            private Dictionary<string, object> ReadObjectBody()
            {
                Dictionary<string, object> obj = new(comparer: StringComparer.Ordinal);
                _pos++;
                SkipWhitespace();
                if (Peek() == '}')
                {
                    _pos++;
                    return obj;
                }

                while (true)
                {
                    SkipWhitespace();
                    if (Peek() != '"') throw Error(message: "expected a property name");

                    string name = ReadString();
                    SkipWhitespace();
                    if (Peek() != ':') throw Error(message: "expected ':'");

                    _pos++;
                    if (obj.ContainsKey(key: name)) throw Error(message: $"duplicate property '{name}'");

                    obj[key: name] = ReadValue();
                    SkipWhitespace();
                    char next = Peek();
                    _pos++;
                    if (next == '}') return obj;

                    if (next != ',') throw Error(message: "expected ',' or '}'");
                }
            }

            private List<object> ReadArray()
            {
                List<object> list = new();
                _pos++;
                SkipWhitespace();
                if (Peek() == ']')
                {
                    _pos++;
                    return list;
                }

                while (true)
                {
                    list.Add(item: ReadValue());
                    SkipWhitespace();
                    char next = Peek();
                    _pos++;
                    if (next == ']') return list;

                    if (next != ',') throw Error(message: "expected ',' or ']'");
                }
            }

            private string ReadString()
            {
                StringBuilder sb = new();
                _pos++;
                while (_pos < _text.Length)
                {
                    char c = _text[index: _pos++];
                    if (c == '"') return sb.ToString();

                    if (c != '\\')
                    {
                        sb.Append(value: c);
                        continue;
                    }

                    if (_pos >= _text.Length) break;

                    char escape = _text[index: _pos++];
                    switch (escape)
                    {
                        case '"':
                        case '\\':
                        case '/':
                            sb.Append(value: escape);
                            break;
                        case 'b':
                            sb.Append(value: '\b');
                            break;
                        case 'f':
                            sb.Append(value: '\f');
                            break;
                        case 'n':
                            sb.Append(value: '\n');
                            break;
                        case 'r':
                            sb.Append(value: '\r');
                            break;
                        case 't':
                            sb.Append(value: '\t');
                            break;
                        case 'u':
                            if (_pos + 4 > _text.Length || !int.TryParse(
                                    s: _text.Substring(startIndex: _pos, length: 4),
                                    style: NumberStyles.HexNumber, provider: CultureInfo.InvariantCulture,
                                    result: out int code))
                                throw Error(message: "bad \\u escape");

                            sb.Append(value: (char)code);
                            _pos += 4;
                            break;
                        default:
                            throw Error(message: $"bad escape '\\{escape}'");
                    }
                }

                throw Error(message: "unterminated string");
            }

            private double ReadNumber()
            {
                int start = _pos;
                while (_pos < _text.Length && "+-0123456789.eE".IndexOf(value: _text[index: _pos]) >= 0) _pos++;

                if (!double.TryParse(s: _text.Substring(startIndex: start, length: _pos - start),
                        style: NumberStyles.Float,
                        provider: CultureInfo.InvariantCulture, result: out double number))
                    throw Error(message: "bad number");

                return number;
            }

            private void Expect(string literal)
            {
                if (string.CompareOrdinal(strA: _text, indexA: _pos, strB: literal, indexB: 0,
                        length: literal.Length) != 0)
                    throw Error(message: $"expected '{literal}'");

                _pos += literal.Length;
            }

            private char Peek()
            {
                return _pos < _text.Length ? _text[index: _pos] : '\0';
            }

            private void SkipWhitespace()
            {
                while (_pos < _text.Length && char.IsWhiteSpace(c: _text[index: _pos])) _pos++;
            }

            private FormatException Error(string message)
            {
                return new FormatException(message: $"{message} at position {_pos}");
            }
        }
    }
}
