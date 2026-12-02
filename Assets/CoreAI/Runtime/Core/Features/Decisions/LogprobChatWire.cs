using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using CoreAI.Ai;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Decisions
{
    /// <summary>How the logprob fallback forces the model to answer with exactly one label token.</summary>
    public enum LogprobLabelForcing
    {
        /// <summary>
        /// <c>response_format: json_schema</c> with an <c>enum</c> of the labels, honoured by OpenAI, OpenRouter
        /// (per model), llama.cpp and LM Studio. The label is found inside <c>{"answer": "B"}</c>.
        /// </summary>
        JsonSchemaEnum = 0,

        /// <summary>A GBNF grammar (<c>grammar: root ::= "A" | "B"</c>), accepted by llama.cpp's chat route.</summary>
        Grammar = 1,

        /// <summary>Instructions only; the weakest option, for servers that accept neither.</summary>
        PromptOnly = 2
    }

    /// <summary>Options of the logprob fallback.</summary>
    public sealed class LogprobDecisionOptions
    {
        /// <summary>The default system prompt.</summary>
        public const string DefaultSystemPrompt =
            "You are a decision function inside a game. Read the state, answer the question with exactly one " +
            "of the listed labels and nothing else.";

        /// <summary>How the label is forced.</summary>
        public LogprobLabelForcing Forcing { get; set; } = LogprobLabelForcing.JsonSchemaEnum;

        /// <summary>
        /// <c>top_logprobs</c> requested. It caps the number of labels: a label outside the returned top list would
        /// silently get probability 0, so a question with more options than this is refused. OpenAI's maximum is 20.
        /// </summary>
        public int TopLogprobs { get; set; } = 20;

        /// <summary>System prompt sent before the question.</summary>
        public string SystemPrompt { get; set; } = DefaultSystemPrompt;
    }

    /// <summary>What <see cref="LogprobChatWire.ScanLabels"/> found in a chat completion.</summary>
    public sealed class LogprobLabelScan
    {
        /// <summary>True when a label position was found.</summary>
        public bool Ok { get; set; }

        /// <summary>Failure category when <see cref="Ok"/> is false.</summary>
        public LlmErrorCode ErrorCode { get; set; }

        /// <summary>Named reason when <see cref="Ok"/> is false.</summary>
        public string Reason { get; set; } = "";

        /// <summary>Failure description when <see cref="Ok"/> is false.</summary>
        public string Message { get; set; } = "";

        /// <summary>Merged natural-log probability per label; negative infinity for a label the server did not list.</summary>
        public double[] Logprobs { get; set; } = Array.Empty<double>();

        /// <summary>Usage of the completion.</summary>
        public LlmUsageRecord Usage { get; set; } = new();

        /// <summary>Model that answered.</summary>
        public string Model { get; set; } = "";
    }

    /// <summary>
    /// The chat-logprob fallback wire in one place: single-token labels per question, the OpenAI-compatible request
    /// (<c>logprobs: true</c>, <c>top_logprobs</c>, a forced label) and the scan of
    /// <c>choices[0].logprobs.content[].top_logprobs[]</c> for the label position.
    /// </summary>
    public static class LogprobChatWire
    {
        /// <summary>Route appended to the base URL.</summary>
        public const string Route = "chat/completions";

        /// <summary>Property of the JSON-schema answer object.</summary>
        public const string AnswerField = "answer";

        /// <summary>Letters used as choice labels; their count caps a choice question in this backend.</summary>
        public const string ChoiceLetters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";

        private static readonly char[] LabelTrim =
            { ' ', '\t', '\r', '\n', '"', '\'', '`', '{', '}', '[', ']', '(', ')', ':', ',', '.' };

        /// <summary>The chat URL for an OpenAI-style base URL.</summary>
        public static string BuildUrl(string baseUrl)
        {
            return DecisionUrls.Append(baseUrl: baseUrl, route: Route);
        }

        /// <summary>
        /// Single-token labels for a question: <c>yes</c>/<c>no</c>, letters for a choice, digits for a score.
        /// Returns null when a choice has more options than there are letters.
        /// </summary>
        public static IReadOnlyList<string> LabelsFor(DecisionQuestion question)
        {
            int count = question.Options.Count;
            if (question.Kind == DecisionQuestionKind.YesNo)
                return new[] { DecisionQuestion.YesOptionId, DecisionQuestion.NoOptionId };

            if (question.Kind == DecisionQuestionKind.Score)
            {
                string[] digits = new string[count];
                for (int i = 0; i < count; i++) digits[i] = i.ToString(provider: CultureInfo.InvariantCulture);

                return digits;
            }

            if (count > ChoiceLetters.Length) return null;

            string[] letters = new string[count];
            for (int i = 0; i < count; i++) letters[i] = ChoiceLetters[index: i].ToString();

            return letters;
        }

        /// <summary>The chat request for one question.</summary>
        public static JObject BuildRequestBody(DecisionRequest request, DecisionQuestion question,
            IReadOnlyList<string> labels, string model, LogprobDecisionOptions options)
        {
            LogprobDecisionOptions settings = options ?? new LogprobDecisionOptions();
            string prompt = BuildPrompt(state: request.State, question: question, labels: labels,
                forcing: settings.Forcing);
            JToken userContent = prompt;
            if (request.Images.Count > 0)
            {
                JArray parts = new()
                    { new JObject { [propertyName: "type"] = "text", [propertyName: "text"] = prompt } };
                foreach (AiAttachment image in request.Images)
                    parts.Add(item: new JObject
                    {
                        [propertyName: "type"] = "image_url",
                        [propertyName: "image_url"] = new JObject
                        {
                            [propertyName: "url"] = "data:" + image.ResolvedMediaType + ";base64," +
                                                    Convert.ToBase64String(inArray: image.Data)
                        }
                    });

                userContent = parts;
            }

            JObject body = new();
            if (!string.IsNullOrWhiteSpace(value: model)) body[propertyName: "model"] = model.Trim();

            body[propertyName: "messages"] = new JArray
            {
                new JObject
                {
                    [propertyName: "role"] = "system", [propertyName: "content"] = settings.SystemPrompt ?? ""
                },
                new JObject { [propertyName: "role"] = "user", [propertyName: "content"] = userContent }
            };
            body[propertyName: "temperature"] = 0;
            body[propertyName: "stream"] = false;
            body[propertyName: "logprobs"] = true;
            body[propertyName: "top_logprobs"] = settings.TopLogprobs;
            switch (settings.Forcing)
            {
                case LogprobLabelForcing.JsonSchemaEnum:
                    body[propertyName: "max_tokens"] = 16;
                    body[propertyName: "response_format"] = new JObject
                    {
                        [propertyName: "type"] = "json_schema",
                        [propertyName: "json_schema"] = new JObject
                        {
                            [propertyName: "name"] = "decision",
                            [propertyName: "strict"] = true,
                            [propertyName: "schema"] = new JObject
                            {
                                [propertyName: "type"] = "object",
                                [propertyName: "properties"] = new JObject
                                {
                                    [propertyName: AnswerField] = new JObject
                                    {
                                        [propertyName: "type"] = "string",
                                        [propertyName: "enum"] = new JArray(content: labels)
                                    }
                                },
                                [propertyName: "required"] = new JArray(content: AnswerField),
                                [propertyName: "additionalProperties"] = false
                            }
                        }
                    };
                    break;
                case LogprobLabelForcing.Grammar:
                    body[propertyName: "max_tokens"] = 4;
                    body[propertyName: "grammar"] = BuildGrammar(labels: labels);
                    break;
                default:
                    body[propertyName: "max_tokens"] = 3;
                    break;
            }

            return body;
        }

        /// <summary>GBNF that admits exactly one of <paramref name="labels"/>.</summary>
        public static string BuildGrammar(IReadOnlyList<string> labels)
        {
            StringBuilder grammar = new(value: "root ::= ");
            for (int i = 0; i < labels.Count; i++)
            {
                if (i > 0) grammar.Append(value: " | ");

                grammar.Append(value: '"').Append(value: labels[index: i]).Append(value: '"');
            }

            return grammar.ToString();
        }

        /// <summary>
        /// Finds the first generated token that is a label and merges the logprobs of every listed alternative
        /// that is a label too (case-insensitive, quotes and punctuation trimmed, so <c>"B</c>, <c> b</c> and
        /// <c>B</c> are one label).
        /// </summary>
        public static LogprobLabelScan ScanLabels(string json, IReadOnlyList<string> labels)
        {
            JObject root;
            try
            {
                root = JToken.Parse(json: json ?? "") as JObject;
            }
            catch (JsonException)
            {
                root = null;
            }

            if (root == null)
                return Fail(code: LlmErrorCode.EmptyResponse, reason: DecisionErrorReasons.MalformedResponse,
                    message: "The chat response is not a JSON object.");

            LlmUsageRecord usage = SystemOneWire.ParseUsage(usageToken: root[propertyName: "usage"]);
            string model = root[propertyName: "model"]?.ToString() ?? "";
            usage.Model = model;
            JToken choice = root[propertyName: "choices"] is JArray choices && choices.Count > 0
                ? choices[index: 0]
                : null;
            if (!(choice?["logprobs"]?["content"] is JArray content) || content.Count == 0)
            {
                LogprobLabelScan missing = Fail(code: LlmErrorCode.PermanentProviderError,
                    reason: DecisionErrorReasons.LogprobsMissing,
                    message:
                    "The chat endpoint returned no logprobs; this server or model cannot serve the logprob fallback.");
                missing.Usage = usage;
                return missing;
            }

            foreach (JToken entry in content)
            {
                string token = entry?["token"]?.ToString() ?? "";
                if (MatchLabel(token: token, labels: labels) < 0) continue;

                double[] merged = new double[labels.Count];
                for (int i = 0; i < merged.Length; i++) merged[i] = double.NegativeInfinity;

                Dictionary<string, double> alternatives = ReadAlternatives(topLogprobs: entry[key: "top_logprobs"]);
                double? chosenLogprob = SystemOneWire.ReadNumber(token: entry[key: "logprob"]);
                if (chosenLogprob.HasValue && !alternatives.ContainsKey(key: token))
                    alternatives[key: token] = chosenLogprob.Value;

                foreach (KeyValuePair<string, double> alternative in alternatives)
                {
                    int label = MatchLabel(token: alternative.Key, labels: labels);
                    if (label >= 0)
                        merged[label] = DecisionProbabilityMath.LogSumExp(a: merged[label], b: alternative.Value);
                }

                return new LogprobLabelScan { Ok = true, Logprobs = merged, Usage = usage, Model = model };
            }

            LogprobLabelScan none = Fail(code: LlmErrorCode.EmptyResponse, reason: DecisionErrorReasons.NoLabelToken,
                message: "The chat answer contains none of the label tokens.");
            none.Usage = usage;
            none.Model = model;
            return none;
        }

        /// <summary>Index of the label <paramref name="token"/> spells, or -1.</summary>
        public static int MatchLabel(string token, IReadOnlyList<string> labels)
        {
            string normalized = (token ?? "").Trim(trimChars: LabelTrim);
            if (normalized.Length == 0) return -1;

            for (int i = 0; i < labels.Count; i++)
                if (string.Equals(a: normalized, b: labels[index: i],
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                    return i;

            return -1;
        }

        private static string BuildPrompt(string state, DecisionQuestion question, IReadOnlyList<string> labels,
            LogprobLabelForcing forcing)
        {
            StringBuilder prompt = new();
            prompt.Append(value: "State:\n").Append(value: state.Length > 0 ? state : "(none)").Append(value: "\n\n");
            string instructions = question.Instructions.Length > 0 ? question.Instructions : "Pick the best option.";
            prompt.Append(value: "Question: ").Append(value: instructions).Append(value: '\n');
            switch (question.Kind)
            {
                case DecisionQuestionKind.YesNo:
                    if (question.Options[index: 0].Description.Length > 0)
                        prompt.Append(value: "Answer yes if: ").Append(value: question.Options[index: 0].Description)
                            .Append(value: '\n');

                    if (question.Options[index: 1].Description.Length > 0)
                        prompt.Append(value: "Answer no if: ").Append(value: question.Options[index: 1].Description)
                            .Append(value: '\n');

                    break;
                case DecisionQuestionKind.Score:
                    prompt.Append(value: "Levels, lowest first:\n");
                    for (int i = 0; i < labels.Count; i++)
                        prompt.Append(value: labels[index: i]).Append(value: " = ")
                            .Append(value: question.Options[index: i].Description).Append(value: '\n');

                    break;
                default:
                    prompt.Append(value: "Options:\n");
                    for (int i = 0; i < labels.Count; i++)
                    {
                        DecisionOption option = question.Options[index: i];
                        prompt.Append(value: labels[index: i]).Append(value: " = ").Append(value: option.Id);
                        if (option.Description.Length > 0) prompt.Append(value: ": ").Append(value: option.Description);

                        prompt.Append(value: '\n');
                    }

                    break;
            }

            prompt.Append(value: "Answer with exactly one label: ")
                .Append(value: string.Join(separator: ", ", values: labels)).Append(value: '.');
            if (forcing == LogprobLabelForcing.JsonSchemaEnum)
                prompt.Append(value: " Reply as JSON: {\"").Append(value: AnswerField)
                    .Append(value: "\": \"<label>\"}.");
            else
                prompt.Append(value: " Reply with the label only.");

            return prompt.ToString();
        }

        private static Dictionary<string, double> ReadAlternatives(JToken topLogprobs)
        {
            Dictionary<string, double> alternatives = new(comparer: StringComparer.Ordinal);
            if (topLogprobs is JArray list)
                foreach (JToken item in list)
                {
                    string token = item?["token"]?.ToString();
                    double? logprob = SystemOneWire.ReadNumber(token: item?["logprob"]);
                    if (token != null && logprob.HasValue && !alternatives.ContainsKey(key: token))
                        alternatives[key: token] = logprob.Value;
                }
            else if (topLogprobs is JObject map)
                foreach (JProperty property in map.Properties())
                {
                    double? logprob = SystemOneWire.ReadNumber(token: property.Value);
                    if (logprob.HasValue) alternatives[key: property.Name] = logprob.Value;
                }

            return alternatives;
        }

        private static LogprobLabelScan Fail(LlmErrorCode code, string reason, string message)
        {
            return new LogprobLabelScan { Ok = false, ErrorCode = code, Reason = reason, Message = message };
        }
    }
}
