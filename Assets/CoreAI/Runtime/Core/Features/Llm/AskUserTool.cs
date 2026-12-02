using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>Asks the player a blocking question in the chat that owns the current turn.</summary>
    public sealed class AskUserTool : LlmToolBase, IAIFunctionLlmTool, IJsonInvocableLlmTool
    {
        public const string ToolName = "ask_user";
        private const int MaxOptionLabelLength = 256;

        private const string SchemaText =
            "{\"type\":\"object\",\"required\":[\"questions\"],\"properties\":{\"questions\":" +
            "{\"type\":\"array\",\"minItems\":1,\"maxItems\":4,\"items\":{\"type\":\"object\"," +
            "\"required\":[\"header\",\"question\",\"options\"],\"properties\":{" +
            "\"header\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":24},\"question\":{\"type\":\"string\",\"minLength\":1}," +
            "\"options\":{\"type\":\"array\",\"minItems\":2,\"maxItems\":4,\"items\":{\"type\":\"object\"," +
            "\"required\":[\"label\"],\"properties\":{\"label\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":256}," +
            "\"description\":{\"type\":\"string\"}}}},\"multiSelect\":{\"type\":\"boolean\",\"default\":false}}}}}}";

        private static readonly JsonElement Schema = ParseSchema();
        private readonly IAskUserSession _session;
        private readonly LlmRequestProgress _progress;

        public AskUserTool(IAskUserSession session, LlmRequestProgress progress = null)
        {
            _session = session ?? throw new ArgumentNullException(paramName: nameof(session));
            _progress = progress;
        }

        public override string Name => ToolName;
        public override string Description =>
            "Ask only when a real decision blocks the work. Offer 2–4 concrete options. " +
            "Never ask what you can decide yourself. The player can also answer in their own words.";
        public override string ParametersSchema => SchemaText;
        public override int? ToolTimeoutMsOverride => 0;

        /// <summary>Adds a session-bound tool to a player turn when enabled.</summary>
        public static void Attach(AiTaskRequest request, IAskUserSession session)
        {
            if (session?.Enabled != true) return;
            if (request.RequestTools != null)
                foreach (ILlmTool tool in request.RequestTools)
                    if (tool?.Name == ToolName) return;

            request.Progress ??= new LlmRequestProgress();
            request.RequestTools = AiTaskRequestScopeRules.MergeRequestTools(roleTools: request.RequestTools,
                requestTools: new ILlmTool[] { new AskUserTool(session: session, progress: request.Progress) });
        }

        public AIFunction CreateAIFunction() => new Binding(tool: this);

        public async Task<object> InvokeJsonAsync(string argumentsJson, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using JsonDocument document = JsonDocument.Parse(json: argumentsJson ?? "{}");
                return await InvokeQuestionsAsync(questions: Property(element: document.RootElement, name: "questions"),
                    cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                return "Error: ask_user expects a JSON object with a questions array.";
            }
        }

        private Task<string> InvokeQuestionsAsync(JsonElement questions, CancellationToken cancellationToken)
        {
            if (questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() is < 1 or > 4)
                return Invalid(message: "questions must be an array of 1–4 items.");

            AskUserQuestion[] parsed = new AskUserQuestion[questions.GetArrayLength()];
            for (int i = 0; i < parsed.Length; i++)
            {
                JsonElement item = questions[i];
                string path = $"questions[{i}]";
                string header = ReadText(element: item, name: "header");
                if (string.IsNullOrWhiteSpace(value: header) || header.Length > 24)
                    return Invalid(message: path + ".header must be a nonblank string of at most 24 characters.");

                string question = ReadText(element: item, name: "question");
                if (string.IsNullOrWhiteSpace(value: question))
                    return Invalid(message: path + ".question must be a nonblank string.");

                JsonElement multi = Property(element: item, name: "multiSelect");
                if (multi.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                    return Invalid(message: path + ".multiSelect must be a boolean.");

                JsonElement options = Property(element: item, name: "options");
                if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() is < 2 or > 4)
                    return Invalid(message: path + ".options must be an array of 2–4 items.");

                AskUserOption[] choices = new AskUserOption[options.GetArrayLength()];
                HashSet<string> labels = new(comparer: StringComparer.Ordinal);
                for (int j = 0; j < choices.Length; j++)
                {
                    string label = ReadText(element: options[j], name: "label")?.Trim();
                    if (string.IsNullOrWhiteSpace(value: label) || label.Length > MaxOptionLabelLength ||
                        !labels.Add(item: label))
                        return Invalid(message: path + $".options[{j}].label must be a unique, nonblank string " +
                            $"of at most {MaxOptionLabelLength} characters.");

                    JsonElement description = Property(element: options[j], name: "description");
                    if (description.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String))
                        return Invalid(message: path + $".options[{j}].description must be a string.");

                    choices[j] = new AskUserOption(label: label,
                        description: description.ValueKind == JsonValueKind.String ? description.GetString() : null);
                }

                parsed[i] = new AskUserQuestion(header: header.Trim(), question: question.Trim(), options: choices,
                    multiSelect: multi.ValueKind == JsonValueKind.True);
            }

            AskUserBatch batch = new(questions: parsed, budget: LlmToolResultBudget.Current);
            return batch.FitsConversation
                ? _session.AskAsync(batch: batch, progress: _progress, cancellationToken: cancellationToken)
                : Invalid(message: "has too little conversation space to open questions.");
        }

        private static Task<string> Invalid(string message) => Task.FromResult(result: "Error: ask_user " + message);

        private static JsonElement Property(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName: name, value: out JsonElement property)
                ? property : default;

        private static string ReadText(JsonElement element, string name)
        {
            JsonElement value = Property(element: element, name: name);
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        private static JsonElement ParseSchema()
        {
            using JsonDocument document = JsonDocument.Parse(json: SchemaText);
            return document.RootElement.Clone();
        }

        /// <summary>A bounded player response with a separate diagnostic representation.</summary>
        internal sealed class PlayerResult
        {
            internal const string Preview = "Player response received.";

            internal PlayerResult(string json) => Json = json;
            internal string Json { get; }
            public override string ToString() => Preview;
        }

        private sealed class Binding : AIFunction, IStrictNativeToolArguments
        {
            private readonly AskUserTool _tool;
            public Binding(AskUserTool tool) => _tool = tool;
            public override string Name => _tool.Name;
            public override string Description => _tool.Description;
            public override JsonElement JsonSchema => Schema;

            protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments,
                CancellationToken cancellationToken) =>
                new(task: MeaiToolTaskBridge.Publish(body: InvokeBodyAsync(arguments: arguments,
                    cancellationToken: cancellationToken)));

            private async Task<object> InvokeBodyAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                arguments.TryGetValue(key: "questions", value: out object questions);
                if (questions is JsonElement element)
                    return await InvokePlayerResultAsync(questions: element, cancellationToken: cancellationToken);

                if (questions is JToken token)
                {
                    using JsonDocument document = JsonDocument.Parse(
                        json: token.ToString(formatting: Newtonsoft.Json.Formatting.None));
                    return await InvokePlayerResultAsync(questions: document.RootElement, cancellationToken: cancellationToken);
                }

                return await InvokePlayerResultAsync(questions: JsonSerializer.SerializeToElement(value: questions),
                    cancellationToken: cancellationToken);
            }

            private async Task<object> InvokePlayerResultAsync(JsonElement questions, CancellationToken cancellationToken)
            {
                string result = await _tool.InvokeQuestionsAsync(questions: questions, cancellationToken: cancellationToken);
                return result.StartsWith(value: "Error:", comparisonType: StringComparison.Ordinal)
                    ? (object)result
                    : new PlayerResult(json: result);
            }
        }
    }
}
