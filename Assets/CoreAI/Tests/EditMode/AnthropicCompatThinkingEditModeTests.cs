#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Claude through an OpenAI-compatible Chat Completions endpoint: a server that refuses adaptive thinking teaches the
    /// client a fixed budget for that endpoint and model, the turn still succeeds, and a refused budget ends in a request
    /// without thinking and one warning. The refusal body is the one Anthropic's compatibility endpoint returns.
    /// </summary>
    [TestFixture]
    public sealed class AnthropicCompatThinkingEditModeTests
    {
        private const string AdaptiveRefusal =
            "{\"error\":{\"code\":\"invalid_request_error\",\"message\":\"Adaptive thinking is not available via the OpenAI compatibility endpoint.\",\"type\":\"invalid_request_error\",\"param\":null}}";

        private const string BudgetRefusal =
            "{\"error\":{\"code\":\"invalid_request_error\",\"message\":\"thinking.budget_tokens is not supported on this endpoint.\",\"type\":\"invalid_request_error\",\"param\":null}}";

        [SetUp]
        [TearDown]
        public void ResetLearnedState()
        {
            MeaiOpenAiChatClient.ResetSessionCapabilities();
        }

        [Test]
        public async Task AdaptiveRefused_RetriesOnceWithAFixedBudget_AndLaterRequestsStartThere()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: false);
            WarningLog log = new();
            MeaiOpenAiChatClient client = Client(server: server, log: log, model: "claude-haiku-5-5");

            MEAI.ChatResponse first = await AskAsync(client: client, effort: LlmReasoningEffort.Low);
            MEAI.ChatResponse second = await AskAsync(client: client, effort: LlmReasoningEffort.Medium);

            Assert.AreEqual(expected: "ok", actual: first.Text);
            Assert.AreEqual(expected: "ok", actual: second.Text);
            Assert.AreEqual(expected: 3, actual: server.Bodies.Count, message: "One refusal, then the learned shape.");
            Assert.AreEqual(expected: "adaptive (low)", actual: Shape(body: server.Bodies[index: 0]));
            Assert.AreEqual(expected: "enabled (budget 1024)", actual: Shape(body: server.Bodies[index: 1]));
            Assert.AreEqual(expected: "enabled (budget 3072)", actual: Shape(body: server.Bodies[index: 2]),
                message: "Medium asks 4,096 tokens; 1,024 of max_tokens 4,096 stay for the answer.");
            Assert.IsNull(anObject: JObject.Parse(json: server.Bodies[index: 1])[propertyName: "output_config"]?["effort"],
                message: "The fallback does not send output_config.effort beside the budget.");
            Assert.AreEqual(expected: 0, actual: log.Warnings.Count,
                message: "Thinking still runs, so there is nothing to warn about: " +
                         string.Join(separator: "\n", values: log.Warnings));
            StringAssert.Contains(expected: "refused adaptive thinking", actual: log.Infos.Single());
        }

        [Test]
        public async Task FixedBudgetRefusedToo_SendsWithoutThinking_WithOneWarningAndNoFailure()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: true);
            WarningLog log = new();
            MeaiOpenAiChatClient client = Client(server: server, log: log, model: "claude-haiku-5-5");

            MEAI.ChatResponse first = await AskAsync(client: client, effort: LlmReasoningEffort.High);
            MEAI.ChatResponse second = await AskAsync(client: client, effort: LlmReasoningEffort.High);

            Assert.AreEqual(expected: "ok", actual: first.Text);
            Assert.AreEqual(expected: "ok", actual: second.Text);
            Assert.AreEqual(expected: 4, actual: server.Bodies.Count,
                message: "Adaptive refused, budget refused, sent without thinking; the next turn starts without it.");
            Assert.AreEqual(expected: "none", actual: Shape(body: server.Bodies[index: 2]));
            Assert.AreEqual(expected: "none", actual: Shape(body: server.Bodies[index: 3]));
            StringAssert.Contains(expected: "thinking was not applied", actual: log.Warnings.Single(),
                message: "One visible warning for the whole fallback chain.");
        }

        [Test]
        public async Task StreamedTurn_AdaptiveRefused_RetriesWithAFixedBudgetAndStreamsTheAnswer()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: false);
            MeaiOpenAiChatClient client = Client(server: server, log: new WarningLog(), model: "claude-haiku-5-5");
            MEAI.ChatOptions options = new()
            {
                MaxOutputTokens = 4096,
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    { [key: "coreai.reasoning"] = new LlmReasoningOptions(effort: LlmReasoningEffort.Low) }
            };

            string text = "";
            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: new[]
                           {
                               new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "How much is 2+2?")
                           }, options: options))
                text += update.Text;

            Assert.AreEqual(expected: "ok", actual: text);
            Assert.AreEqual(expected: 2, actual: server.Bodies.Count);
            Assert.AreEqual(expected: "enabled (budget 1024)", actual: Shape(body: server.Bodies[index: 1]));
        }

        [Test]
        public async Task EffortNone_KeepsSendingThinkingDisabled()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: true);
            MeaiOpenAiChatClient client = Client(server: server, log: new WarningLog(), model: "claude-haiku-5-5");

            await AskAsync(client: client, effort: LlmReasoningEffort.None);

            Assert.AreEqual(expected: 1, actual: server.Bodies.Count);
            Assert.AreEqual(expected: "disabled", actual: Shape(body: server.Bodies[index: 0]));
        }

        [Test]
        public async Task MaxEffort_MapsToTheLargestBudgetThatFits_AndSaysItIsApproximated()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: false);
            WarningLog log = new();
            MeaiOpenAiChatClient client = Client(server: server, log: log, model: "claude-haiku-5-5");

            await AskAsync(client: client, effort: LlmReasoningEffort.Max, maxOutputTokens: 20000);

            Assert.AreEqual(expected: "enabled (budget 18976)", actual: Shape(body: server.Bodies[index: 1]));
            StringAssert.Contains(expected: "max effort has no fixed-budget equivalent", actual: log.Warnings[index: 0]);
        }

        [Test]
        public async Task NoRoomForTheMinimumBudget_SendsWithoutThinkingAtOnce()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: false);
            WarningLog log = new();
            MeaiOpenAiChatClient client = Client(server: server, log: log, model: "claude-haiku-5-5");

            await AskAsync(client: client, effort: LlmReasoningEffort.Low, maxOutputTokens: 1500);

            Assert.AreEqual(expected: 2, actual: server.Bodies.Count);
            Assert.AreEqual(expected: "none", actual: Shape(body: server.Bodies[index: 1]));
            StringAssert.Contains(expected: "leaves no room", actual: log.Warnings.Single());
        }

        [Test]
        public async Task AnOpenAiCompatibleServerWithoutClaudeThinking_IsUnaffected()
        {
            ScriptedServer server = new(refuseAdaptive: true, refuseBudget: true);
            MeaiOpenAiChatClient client = Client(server: server, log: new WarningLog(), model: "qwen3-8b",
                endpoint: "http://127.0.0.1:1234/v1");

            await AskAsync(client: client, effort: LlmReasoningEffort.Low);

            Assert.AreEqual(expected: 1, actual: server.Bodies.Count);
            Assert.IsNull(anObject: JObject.Parse(json: server.Bodies[index: 0])[propertyName: "thinking"]);
        }

        [Test]
        public void FixedThinkingBudget_FollowsTheEffortAndTheTokenCap()
        {
            Assert.AreEqual(expected: 1024, actual: MeaiOpenAiChatClient.FixedThinkingBudget(effort: "low", maxTokens: null,
                approximated: out bool lowApproximated));
            Assert.IsFalse(condition: lowApproximated);
            Assert.AreEqual(expected: 8192, actual: MeaiOpenAiChatClient.FixedThinkingBudget(effort: "high",
                maxTokens: 64000, approximated: out _));
            Assert.AreEqual(expected: 32000, actual: MeaiOpenAiChatClient.FixedThinkingBudget(effort: "max",
                maxTokens: 64000, approximated: out bool maxApproximated));
            Assert.IsTrue(condition: maxApproximated);
            Assert.IsNull(anObject: MeaiOpenAiChatClient.FixedThinkingBudget(effort: "medium", maxTokens: 2000,
                approximated: out _));
        }

        private static string Shape(string body)
        {
            return MeaiOpenAiChatClient.DescribeThinkingShape(bodyJson: body);
        }

        private static MeaiOpenAiChatClient Client(ScriptedServer server, ILog log, string model,
            string endpoint = "https://api.anthropic.com/v1")
        {
            return new MeaiOpenAiChatClient(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = endpoint, ApiKey = "", Model = model, ApiSurface = LlmApiSurface.ChatCompletions,
                OverrideTemperature = false, LogLlmInput = false, LogLlmOutput = false, RequestTimeoutSeconds = 30
            }, transport: server, log: log);
        }

        private static Task<MEAI.ChatResponse> AskAsync(MeaiOpenAiChatClient client, LlmReasoningEffort effort,
            int maxOutputTokens = 4096)
        {
            MEAI.ChatOptions options = new()
            {
                MaxOutputTokens = maxOutputTokens,
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    { [key: "coreai.reasoning"] = new LlmReasoningOptions(effort: effort) }
            };
            return client.GetResponseAsync(chatMessages: new[]
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "How much is 2+2?")
            }, options: options);
        }

        /// <summary>Answers like Anthropic's compatibility endpoint: refuses adaptive thinking, optionally a fixed budget.</summary>
        private sealed class ScriptedServer : IOpenAiHttpTransport
        {
            private readonly bool _refuseAdaptive;
            private readonly bool _refuseBudget;

            public ScriptedServer(bool refuseAdaptive, bool refuseBudget)
            {
                _refuseAdaptive = refuseAdaptive;
                _refuseBudget = refuseBudget;
            }

            public List<string> Bodies { get; } = new();

            public string DebugLabel => "scripted Claude compatibility endpoint";

            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                string refusal = Record(request: request);
                return Task.FromResult(result: refusal != null
                    ? new OpenAiHttpPostResult { StatusCode = 400, BodyText = refusal }
                    : new OpenAiHttpPostResult
                    {
                        StatusCode = 200,
                        BodyText = "{\"id\":\"c\",\"object\":\"chat.completion\",\"model\":\"m\",\"choices\":[{\"index\":0," +
                                   "\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}"
                    });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                string refusal = Record(request: request);
                OpenAiHttpSseOpenResult result = new() { StatusCode = refusal != null ? 400 : 200 };
                if (refusal != null)
                {
                    result.ErrorBodyText = refusal;
                    return Task.FromResult(result: result);
                }

                const string Stream =
                    "data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":null}]}\n\n" +
                    "data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n";
                return Task.FromResult(result: result.WithRawStream(
                    stream: new System.IO.MemoryStream(buffer: System.Text.Encoding.UTF8.GetBytes(s: Stream))));
            }

            private string Record(OpenAiHttpPostRequest request)
            {
                Bodies.Add(item: request.JsonBody);
                string type = JObject.Parse(json: request.JsonBody)[propertyName: "thinking"]?["type"]?.ToString() ?? "";
                return type == "adaptive" && _refuseAdaptive ? AdaptiveRefusal
                    : type == "enabled" && _refuseBudget ? BudgetRefusal
                    : null;
            }
        }

        private sealed class WarningLog : ILog
        {
            public List<string> Warnings { get; } = new();

            public List<string> Infos { get; } = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
                if (message.Contains(value: "refused adaptive thinking")) Infos.Add(item: message);
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                Warnings.Add(item: "ERROR " + message);
            }
        }
    }
}
#endif
