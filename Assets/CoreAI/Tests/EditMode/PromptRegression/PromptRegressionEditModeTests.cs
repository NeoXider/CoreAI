using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
#if COREAI_LLM
using CoreAI.Infrastructure.Llm;
#endif
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Runs the prompt-regression fixture set (<see cref="PromptRegressionFixtures"/>). The scripted half pins, per
    /// built-in role and input, the request a shipped composition sends (universal prefix, role prompt, offered
    /// tools, chat history) and that the recorded tool choice is one the request actually offers. The explicit half
    /// sends the same requests to a real OpenAI-compatible model and checks its first tool choice.
    /// </summary>
    public sealed class PromptRegressionEditModeTests
    {
        private const string EndpointVariable = "COREAI_PROMPT_EVAL_BASE_URL";
        private const string ModelVariable = "COREAI_PROMPT_EVAL_MODEL";
        private const string ApiKeyVariable = "COREAI_PROMPT_EVAL_API_KEY";

        private static IEnumerable<PromptFixtureCase> Fixtures()
        {
            return PromptRegressionFixtures.All;
        }

        [Test]
        public void EveryBuiltInRole_HasAtLeastTwoFixtures_AndToolRolesHaveAToolCase()
        {
            foreach (string roleId in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                List<PromptFixtureCase> cases = PromptRegressionFixtures.All.Where(c => c.RoleId == roleId).ToList();
                Assert.GreaterOrEqual(arg1: cases.Count, arg2: 2, message: roleId);
                bool offersRoleTools = cases.Any(c => c.OfferedTools.Any(tool => tool != "memory"));
                if (offersRoleTools)
                    Assert.IsTrue(condition: cases.Any(c => c.AcceptableFirstTools.Any(tool => tool != "memory")),
                        message: roleId + " offers its own tools, so one fixture must expect one of them");
            }

            CollectionAssert.AllItemsAreUnique(collection: PromptRegressionFixtures.All.Select(c => c.Name));
        }

        [TestCaseSource(sourceName: nameof(Fixtures))]
        public async Task RequestShape_MatchesTheFixture(PromptFixtureCase fixture)
        {
            (LlmCompletionRequest first, LlmCompletionRequest second) =
                await PromptRegressionFixtures.ComposeRequestsAsync(fixture: fixture,
                    cancellationToken: CancellationToken.None);

            CollectionAssert.AreEquivalent(expected: fixture.OfferedTools,
                actual: AgentRoleTestHarness.ToolNames(request: first),
                message: "offered tools");
            StringAssert.StartsWith(expected: CoreAISettings.DefaultUniversalSystemPromptPrefix,
                actual: first.SystemPrompt,
                message: "the package universal prefix opens every built-in role's prompt");
            StringAssert.Contains(expected: fixture.SystemPromptMarker, actual: first.SystemPrompt,
                message: "role prompt");
            StringAssert.Contains(expected: fixture.Input, actual: first.UserPayload);
            Assert.AreEqual(expected: fixture.ExpectHistory,
                actual: AgentRoleTestHarness.HistoryTurnCount(request: second) > 0,
                message: "chat history on the second turn");
        }

        [TestCaseSource(sourceName: nameof(Fixtures))]
        public async Task RecordedToolChoice_IsOfferedAndReadBackByTheRunner(PromptFixtureCase fixture)
        {
            (LlmCompletionRequest first, _) =
                await PromptRegressionFixtures.ComposeRequestsAsync(fixture: fixture,
                    cancellationToken: CancellationToken.None);
            RecordedModel model = new(toolName: fixture.RecordedFirstTool);

            string chosen = await PromptRegressionFixtures.FirstToolCallAsync(model: model, request: first,
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: fixture.RecordedFirstTool, actual: chosen);
            CollectionAssert.AreEquivalent(expected: fixture.OfferedTools, actual: model.OfferedFunctionNames,
                message: "every offered tool reaches the provider as a function");
            if (chosen != null)
                CollectionAssert.Contains(collection: model.OfferedFunctionNames, actual: chosen,
                    message: "a fixture must never expect a tool the composition does not wire");
        }

        [Test]
        public async Task Runner_DetectsAWrongToolChoice()
        {
            PromptFixtureCase listsMods = PromptRegressionFixtures.All.First(c => c.Name == "Agent_ListsMods");
            (LlmCompletionRequest first, _) =
                await PromptRegressionFixtures.ComposeRequestsAsync(fixture: listsMods,
                    cancellationToken: CancellationToken.None);

            string chosen = await PromptRegressionFixtures.FirstToolCallAsync(
                model: new RecordedModel(toolName: "memory"), request: first,
                cancellationToken: CancellationToken.None);

            CollectionAssert.DoesNotContain(collection: listsMods.AcceptableFirstTools, actual: chosen,
                message: "negative twin: a model that skips manage_mods is reported, not accepted");
        }

#if COREAI_LLM
        /// <summary>
        /// Sends every fixture to a real model and fails with the list of wrong first tool choices. Configure an
        /// OpenAI-compatible endpoint with COREAI_PROMPT_EVAL_BASE_URL, COREAI_PROMPT_EVAL_MODEL and (optionally)
        /// COREAI_PROMPT_EVAL_API_KEY; the per-case results are written to the test output.
        /// </summary>
        [Test]
        [Explicit(reason: "Sends real requests to the model named by COREAI_PROMPT_EVAL_* environment variables.")]
        [Category(name: "PromptEval")]
        public async Task RealModel_PicksTheExpectedFirstTool()
        {
            string endpoint = Environment.GetEnvironmentVariable(variable: EndpointVariable);
            string modelId = Environment.GetEnvironmentVariable(variable: ModelVariable);
            if (string.IsNullOrWhiteSpace(value: endpoint) || string.IsNullOrWhiteSpace(value: modelId))
                Assert.Ignore(message: $"Set {EndpointVariable} and {ModelVariable} to run the prompt evaluation.");

            OpenAiHttpOptions http = new()
            {
                ApiBaseUrl = endpoint,
                ApiKey = Environment.GetEnvironmentVariable(variable: ApiKeyVariable) ?? "",
                Model = modelId,
                MaxTokens = 1024,
                RequestTimeoutSeconds = 120,
                LogLlmInput = false,
                LogLlmOutput = false
            };
            using MeaiOpenAiChatClient model = new(settings: http);
            StringBuilder report = new();
            List<string> wrong = new();
            foreach (PromptFixtureCase fixture in PromptRegressionFixtures.All)
            {
                (LlmCompletionRequest first, _) =
                    await PromptRegressionFixtures.ComposeRequestsAsync(fixture: fixture,
                        cancellationToken: CancellationToken.None);
                string chosen = await PromptRegressionFixtures.FirstToolCallAsync(model: model, request: first,
                    cancellationToken: CancellationToken.None);
                bool ok = fixture.AcceptableFirstTools.Length == 0
                    ? chosen == null || chosen == "memory"
                    : fixture.AcceptableFirstTools.Contains(value: chosen);
                report.AppendLine(
                    value:
                    $"| {fixture.Name} | {Describe(tools: fixture.AcceptableFirstTools)} | {chosen ?? "(prose)"} | {(ok ? "pass" : "FAIL")} |");
                if (!ok)
                    wrong.Add(
                        item:
                        $"{fixture.Name}: expected {Describe(tools: fixture.AcceptableFirstTools)}, got {chosen ?? "(prose)"}");
            }

            TestContext.WriteLine(value: $"Model {modelId} at {endpoint}");
            TestContext.WriteLine(value: "| Fixture | Expected first tool | Chosen | Result |");
            TestContext.WriteLine(value: "|---|---|---|---|");
            TestContext.Write(value: report.ToString());
            Assert.IsEmpty(collection: wrong, message: string.Join(separator: "\n", values: wrong));
        }
#endif

        private static string Describe(string[] tools)
        {
            return tools.Length == 0 ? "(prose)" : string.Join(separator: " or ", value: tools);
        }

        /// <summary>A recorded transcript: answers with one tool call, or with prose when no tool is recorded.</summary>
        private sealed class RecordedModel : MEAI.IChatClient
        {
            private readonly string _toolName;

            public RecordedModel(string toolName)
            {
                _toolName = toolName;
            }

            public List<string> OfferedFunctionNames { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                OfferedFunctionNames.Clear();
                foreach (MEAI.AITool tool in options?.Tools ?? new List<MEAI.AITool>())
                    OfferedFunctionNames.Add(item: tool.Name);

                MEAI.ChatMessage answer = _toolName == null
                    ? new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "A prose answer.")
                    : new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                    {
                        new MEAI.FunctionCallContent(callId: "call-1", name: _toolName,
                            arguments: new Dictionary<string, object>())
                    });
                return Task.FromResult(result: new MEAI.ChatResponse(message: answer));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                MEAI.ChatResponse response = await GetResponseAsync(messages: messages, options: options,
                    cancellationToken: cancellationToken);
                foreach (MEAI.ChatResponseUpdate update in response.ToChatResponseUpdates()) yield return update;
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
    }
}
