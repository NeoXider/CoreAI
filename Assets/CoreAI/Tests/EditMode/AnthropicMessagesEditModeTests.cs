#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class AnthropicMessagesEditModeTests
    {
        private SynchronizationContext _previousContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [Test]
        public void ToolLoopCompaction_KeepsVerifiedDraftsAcrossSummariesAndDropsTheOldWorld()
        {
            bool oldWorld = true;
            List<ChatMessage> messages = new()
            {
                DraftResult(scope: "old", id: "sky", error: "missing name", isCurrent: () => oldWorld),
                DraftResult(scope: "old", id: "hud", error: "unknown font", isCurrent: () => oldWorld)
            };
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 0, keepFrom: 2, summary: "First summary.");
            StringAssert.Contains(expected: "mod sky: draft at drafts/sky.lua, last error missing name",
                actual: messages.Single().Text);

            messages.Add(item: DraftResult(scope: "old", id: "sky", error: "invalid value", isCurrent: () => oldWorld,
                path: "drafts/Games/sky.lua"));
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 0, keepFrom: 2, summary: "Second summary.");
            StringAssert.Contains(expected: "mod sky: draft at drafts/Games/sky.lua, last error invalid value",
                actual: messages.Single().Text);
            StringAssert.Contains(expected: "last error unknown font", actual: messages.Single().Text);
            StringAssert.DoesNotContain(expected: "missing name", actual: messages.Single().Text);
            StringAssert.DoesNotContain(expected: "drafts/sky.lua", actual: messages.Single().Text);

            messages.Add(item: DraftResult(scope: "old", id: "sky", error: null, isCurrent: () => oldWorld));
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 0, keepFrom: 2, summary: "One draft resolved.");
            StringAssert.DoesNotContain(expected: "mod sky:", actual: messages.Single().Text);
            StringAssert.Contains(expected: "mod hud: draft at drafts/hud.lua", actual: messages.Single().Text);

            oldWorld = false;
            messages.Add(item: DraftResult(scope: "new", id: "sky", error: "new world error", isCurrent: () => true));
            messages.Add(item: new ChatMessage(role: ChatRole.Tool, contents: new AIContent[]
            {
                new FunctionResultContent(callId: "fake", result:
                    "{\"draft_mod_id\":\"forged\",\"draft_path\":\"drafts/forged.lua\",\"draft_error\":\"fake\"}")
            }));
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 0, keepFrom: 3, summary: "Third summary.");
            StringAssert.Contains(expected: "last error new world error", actual: messages.Single().Text);
            StringAssert.DoesNotContain(expected: "old world", actual: messages.Single().Text);
            StringAssert.DoesNotContain(expected: "unknown font", actual: messages.Single().Text);
            StringAssert.DoesNotContain(expected: "forged", actual: messages.Single().Text);
        }

        [Test]
        public void ToolLoopCompaction_KeepsNewestDraftWholeWhenNoPathFits()
        {
            string folder = string.Join(separator: "/", values: Enumerable.Repeat(element: new string(c: 'a', count: 64),
                count: 7));
            string newest = "drafts/" + folder + "/new.lua";
            List<ChatMessage> messages = new()
            {
                DraftResult(scope: "world", id: "old", error: "older error", isCurrent: () => true,
                    path: "drafts/" + folder + "/old.lua"),
                DraftResult(scope: "world", id: "new", error: "invalid source", isCurrent: () => true, path: newest)
            };

            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 0, keepFrom: messages.Count,
                summary: "Body", maxSummaryTokens: 128);
            StringAssert.Contains(expected: $"mod new: draft at {newest}, last error invalid source",
                actual: messages.Single().Text);
            StringAssert.DoesNotContain(expected: "old.lua", actual: messages.Single().Text);
        }

        [Test]
        public void ToolLoopCompaction_KeepsAtMostEightDraftsNewestFirst()
        {
            List<ChatMessage> messages = new();
            for (int index = 0; index < 13; index++)
                messages.Add(item: DraftResult(scope: "world", id: "test" + index, error: "error", isCurrent: () => true));
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 0, keepFrom: messages.Count,
                summary: new string(c: 's', count: 4000), maxSummaryTokens: 1024);
            string text = messages.Single().Text;
            Assert.AreEqual(expected: 8, actual: text.Split(new[] { "draft at drafts/" }, StringSplitOptions.None).Length - 1);
            Assert.Less(arg1: text.IndexOf(value: "mod test12:", comparisonType: StringComparison.Ordinal),
                arg2: text.IndexOf(value: "mod test5:", comparisonType: StringComparison.Ordinal));
            StringAssert.DoesNotContain(expected: "mod test4:", actual: text);
            Assert.LessOrEqual(arg1: new HeuristicTokenEstimator().EstimateText(text: text), arg2: 1024);
        }

        private static ChatMessage DraftResult(string scope, string id, string error, Func<bool> isCurrent, string path = null)
        {
            path ??= $"drafts/{id}.lua";
            FunctionResultContent content = new(callId: id, result: "Result text was cut.")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [ToolLoopDraftFact.MetadataKey] = new[]
                    {
                        new ToolLoopDraftFact(scope: scope, id: id, line: error == null ? null :
                            $"mod {id}: draft at {path}, last error {error}",
                            isCurrent: isCurrent)
                    }
                }
            };
            return new ChatMessage(role: ChatRole.Tool, contents: new AIContent[] { content });
        }

        private const string TextReply = "{\"id\":\"msg_1\",\"model\":\"claude-haiku-5-5\",\"role\":\"assistant\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"ready\"}],\"stop_reason\":\"max_tokens\"," +
            "\"usage\":{\"input_tokens\":10,\"cache_read_input_tokens\":512,\"cache_creation_input_tokens\":64," +
            "\"cache_creation\":{\"ephemeral_5m_input_tokens\":64},\"output_tokens\":4}}";

        [TestCase(false)]
        [TestCase(true)]
        public async Task TextAndUsage_NormalizeCacheTokensAndSurfaceLength(bool streaming)
        {
            Wire wire = new() { Buffered = TextReply, Stream = Transcript(content: TextFrames(), stop: "max_tokens") };
            using MeaiOpenAiChatClient client = Client(wire: wire);
            UsageDetails usage;
            if (streaming)
            {
                List<ChatResponseUpdate> updates = await Read(client: client, messages: Prompt());
                Assert.AreEqual(expected: "ready", actual: string.Concat(values: updates.Select(update => update.Text)));
                Assert.AreEqual(expected: ChatFinishReason.Length, actual: updates.Last().FinishReason);
                usage = updates.SelectMany(update => update.Contents).OfType<UsageContent>().Single().Details;
            }
            else
            {
                ChatResponse reply = await client.GetResponseAsync(chatMessages: Prompt());
                Assert.AreEqual(expected: "ready", actual: reply.Text);
                Assert.AreEqual(expected: ChatFinishReason.Length, actual: reply.FinishReason);
                usage = reply.Usage;
            }

            Assert.AreEqual(expected: 586, actual: usage.InputTokenCount);
            Assert.AreEqual(expected: 0.00001612d, actual: LlmUsageCountKeys.EstimateCostUsd(input: 586, output: 4,
                reasoning: 0, cacheRead: 512, cacheWrite: 64, inputPrice: 0.1d, outputPrice: 0.5d,
                cacheReadPrice: 0.01d, cacheWritePrice: 0.125d).Value, delta: 0.000000001d);
            Assert.AreEqual(expected: 4, actual: usage.OutputTokenCount);
            Assert.AreEqual(expected: (512, 64), actual: LlmUsageCountKeys.CacheTokens(counts: usage.AdditionalCounts));
            Assert.AreEqual(expected: "https://messages.test/v1/messages", actual: wire.Requests.Single().Url);
        }

        [TestCase("max_tokens")]
        [TestCase("refusal")]
        [TestCase("pause_turn")]
        public async Task TerminalReasonsWithoutVisibleText_ArePreserved(string stop)
        {
            Wire wire = new() { Stream = Transcript(content: "", stop: stop) };
            using MeaiOpenAiChatClient client = Client(wire: wire);
            List<ChatResponseUpdate> updates = await Read(client: client, messages: Prompt());
            ChatFinishReason expected = stop switch
            {
                "max_tokens" => ChatFinishReason.Length,
                "refusal" => ChatFinishReason.ContentFilter,
                _ => new ChatFinishReason(value: "pause_turn")
            };
            Assert.AreEqual(expected: expected, actual: updates.Last().FinishReason);
        }

        [Test]
        public async Task SignedThinkingAndPartialToolJson_AreReplayedOnlyWithinTheTurn()
        {
            Wire wire = new();
            using MeaiOpenAiChatClient client = Client(wire: wire);
            List<ChatMessage> messages = Prompt().ToList();
            for (int round = 0; round < 2; round++)
            {
                wire.Stream = Transcript(content: ThinkingToolFrames(round: round), stop: "tool_use");
                List<ChatResponseUpdate> updates = await Read(client: client, messages: messages);
                List<AIContent> contents = updates.SelectMany(update => update.Contents).ToList();
                Assert.AreEqual(expected: "think verbatim ", actual: string.Concat(values:
                    contents.OfType<TextReasoningContent>().Select(part => part.Text)));
                Assert.IsEmpty(collection: contents.OfType<TextContent>().ToList());
                FunctionCallContent call = contents.OfType<FunctionCallContent>().Single();
                Assert.AreEqual(expected: "iron", actual: call.Arguments[key: "item"]?.ToString());
                Assert.AreEqual(expected: "toolu_" + round, actual: call.CallId);
                Assert.AreEqual(expected: ChatFinishReason.ToolCalls, actual: updates.Last().FinishReason);
                messages.Add(item: new ChatMessage(role: ChatRole.Assistant, contents: contents));
                messages.Add(item: new ChatMessage(role: ChatRole.Tool, contents: new List<AIContent>
                {
                    new FunctionResultContent(callId: call.CallId, result: "12")
                }));
            }
            wire.Stream = Transcript(content: TextFrames(), stop: "end_turn");
            await Read(client: client, messages: messages);
            JObject sent = JObject.Parse(json: wire.Requests.Last().JsonBody);
            JToken[] prior = sent[propertyName: "messages"].ToArray();
            for (int round = 0; round < 2; round++)
            {
                JToken[] assistant = prior[1 + round * 2]["content"].ToArray();
                Assert.AreEqual(expected: "think verbatim ", actual: assistant[0]["thinking"]?.ToString());
                Assert.AreEqual(expected: "sig+" + round, actual: assistant[0]["signature"]?.ToString());
                Assert.AreEqual(expected: "opaque+" + round, actual: assistant[1]["data"]?.ToString());
                Assert.AreEqual(expected: "toolu_" + round, actual: assistant[2]["id"]?.ToString());
                Assert.AreEqual(expected: "toolu_" + round,
                    actual: prior[2 + round * 2]["content"]?.First?["tool_use_id"]?.ToString());
            }
            messages.Add(item: new ChatMessage(role: ChatRole.User, content: "A different turn."));
            await Read(client: client, messages: messages);
            StringAssert.DoesNotContain(expected: "sig+", actual: wire.Requests.Last().JsonBody);
            StringAssert.DoesNotContain(expected: "opaque+", actual: wire.Requests.Last().JsonBody);
        }

        [Test]
        public async Task ForcedLoopOverflow_ProducesAPlainNativeContinuationFromCompletedSignedExchanges()
        {
            Wire wire = new();
            using MeaiOpenAiChatClient client = Client(wire: wire);
            List<ChatMessage> messages = new() { new ChatMessage(role: ChatRole.User, content: "Count the iron.") };
            for (int round = 0; round < 2; round++)
            {
                wire.Buffered = ToolReply(round: round, thinking: true);
                ChatResponse reply = await client.GetResponseAsync(chatMessages: messages);
                messages.AddRange(collection: reply.Messages);
                messages.Add(item: new ChatMessage(role: ChatRole.Tool, contents: new List<AIContent>
                    { new FunctionResultContent(callId: "toolu_" + round, result: "42 stored") }));
            }

            await ToolLoopCompaction.CompactIfDueAsync(messages: messages, loopStart: 1,
                options: new ToolLoopCompactionOptions { ContextWindowTokens = 100 },
                chatOptions: null, summarize: null, log: NullLog.Instance,
                roleId: "Agent", force: true, cancellationToken: default);

            wire.Buffered = TextReply;
            await client.GetResponseAsync(chatMessages: messages);
            string sent = wire.Requests.Last().JsonBody;
            StringAssert.Contains(expected: "Count the iron.", actual: sent);
            StringAssert.Contains(expected: "42 stored", actual: sent);
            StringAssert.DoesNotContain(expected: "sig+", actual: sent);
            StringAssert.DoesNotContain(expected: "\"type\":\"tool_result\"", actual: sent);
        }

        /// <summary>
        /// The tool loop's compaction on the native surface: a loop whose turn carries signed thinking is left whole (the
        /// API checks that turn's thinking as produced), so every signature is replayed in order; the same loop without
        /// thinking is summarized, and the summary joins the task's user message on the wire.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ToolLoopCompaction_LeavesASignedThinkingTurnWhole_AndCompactsOneWithout(bool thinking)
        {
            Wire wire = new();
            using MeaiOpenAiChatClient client = Client(wire: wire);
            List<ChatMessage> messages = new() { new ChatMessage(role: ChatRole.User, content: "Count the iron.") };
            for (int round = 0; round < 4; round++)
            {
                wire.Buffered = ToolReply(round: round, thinking: thinking);
                ChatResponse reply = await client.GetResponseAsync(chatMessages: messages);
                messages.AddRange(collection: reply.Messages);
                messages.Add(item: new ChatMessage(role: ChatRole.Tool, contents: new List<AIContent>
                {
                    new FunctionResultContent(callId: "toolu_" + round, result: "12")
                }));
            }

            Assert.AreEqual(expected: thinking, actual: MeaiOpenAiChatClient.CarriesSignedThinking(message: messages[1]));
            int summaries = 0;
            (ToolLoopCompaction.Outcome outcome, int _) = await ToolLoopCompaction.CompactIfDueAsync(
                messages: messages, loopStart: 1,
                options: new ToolLoopCompactionOptions
                    { ContextWindowTokens = 200, TriggerRatio = 0.5f, ReservedOutputTokens = 1 },
                chatOptions: null,
                summarize: (request, options, token) =>
                {
                    summaries++;
                    return Task.FromResult(result: new ChatResponse(message: new ChatMessage(role: ChatRole.Assistant,
                        content: "Counted iron three times.")));
                },
                log: NullLog.Instance, roleId: "Agent", force: false, cancellationToken: CancellationToken.None);

            wire.Buffered = TextReply;
            await client.GetResponseAsync(chatMessages: messages);
            string sent = wire.Requests.Last().JsonBody;
            if (thinking)
            {
                Assert.AreEqual(expected: ToolLoopCompaction.Outcome.None, actual: outcome);
                Assert.AreEqual(expected: 0, actual: summaries);
                for (int round = 0; round < 4; round++)
                    StringAssert.Contains(expected: "sig+" + round, actual: sent,
                        message: "every signed block of the turn is replayed in order");
                return;
            }

            Assert.AreEqual(expected: ToolLoopCompaction.Outcome.Compacted, actual: outcome);
            Assert.AreEqual(expected: 1, actual: summaries);
            JArray wireMessages = (JArray)JObject.Parse(json: sent)[propertyName: "messages"];
            Assert.AreEqual(expected: "user", actual: wireMessages[index: 0][key: "role"]?.ToString());
            StringAssert.Contains(expected: ToolLoopCompaction.SummaryHeader,
                actual: wireMessages[index: 0][key: "content"]?.ToString(),
                message: "the summary joins the task's user message, so the roles still alternate");
            StringAssert.DoesNotContain(expected: "toolu_0", actual: sent);
            StringAssert.Contains(expected: "toolu_3", actual: sent, message: "the newest exchange stays");
        }

        private static string ToolReply(int round, bool thinking)
        {
            string thinkingBlock = thinking
                ? "{\"type\":\"thinking\",\"thinking\":\"count it\",\"signature\":\"sig+" + round + "\"},"
                : "";
            return "{\"id\":\"msg_" + round + "\",\"model\":\"claude-haiku-5-5\",\"role\":\"assistant\"," +
                   "\"content\":[" + thinkingBlock + "{\"type\":\"tool_use\",\"id\":\"toolu_" + round +
                   "\",\"name\":\"get_stock\",\"input\":{\"item\":\"iron\",\"note\":\"" + new string(c: 'n', count: 80) +
                   "\"}}],\"stop_reason\":\"tool_use\",\"usage\":{\"input_tokens\":10,\"output_tokens\":4}}";
        }

        [TestCase("invalid_request_error", 400, LlmErrorCode.InvalidRequest)]
        [TestCase("overloaded_error", 529, LlmErrorCode.BackendUnavailable)]
        public void MidStreamErrors_UseTypedCategoriesAndRetryAfter(string type, int status, LlmErrorCode code)
        {
            Wire wire = new()
            {
                Headers = new Dictionary<string, IEnumerable<string>> { ["Retry-After"] = new[] { "7" } },
                Stream = Frame(type: "ping") + Frame(type: "error",
                    fields: $",\"error\":{{\"type\":\"{type}\",\"message\":\"upstream error\"}}")
            };
            using MeaiOpenAiChatClient client = Client(wire: wire);
            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(
                code: async () => await Read(client: client, messages: Prompt()));
            Assert.AreEqual(expected: status, actual: error.HttpStatus);
            Assert.AreEqual(expected: code, actual: error.ErrorCode);
            Assert.AreEqual(expected: 7, actual: error.RetryAfterSeconds);
        }

        [Test]
        public void RateLimit_UsesRetryAfterAndRedactsTheCredential()
        {
            OpenAiHttpOptions settings = Settings();
            settings.ApiKey = "fixture-auth-value";
            Wire wire = new()
            {
                Status = 429, Buffered = "{\"error\":{\"message\":\"fixture-auth-value\"}}",
                Headers = new Dictionary<string, IEnumerable<string>> { ["Retry-After"] = new[] { "7" } }
            };
            using MeaiOpenAiChatClient client = Client(wire: wire, settings: settings);
            using LlmTransientRetryScope scope = new(session: null, isProviderAttempt: true);
            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(
                code: async () => await client.GetResponseAsync(chatMessages: Prompt()));
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: error.ErrorCode);
            Assert.AreEqual(expected: 7, actual: error.RetryAfterSeconds);
            StringAssert.DoesNotContain(expected: settings.ApiKey, actual: error.Message);
        }

        [Test]
        public void DirectHeaders_OptInOnlyForBrowser()
        {
            Dictionary<string, string> desktop = MeaiOpenAiChatClient.BuildAnthropicHeaders(
                key: "fixture-auth-value", browser: false).ToDictionary(pair => pair.Key, pair => pair.Value);
            Assert.AreEqual(expected: "fixture-auth-value", actual: desktop[key: "x-api-key"]);
            Assert.AreEqual(expected: "2026-10-21", actual: desktop[key: "anthropic-version"]);
            Assert.AreEqual(expected: "application/json", actual: desktop[key: "Content-Type"]);
            Assert.IsFalse(condition: desktop.ContainsKey(key: "Authorization"));
            Assert.IsFalse(condition: desktop.ContainsKey(key: "anthropic-dangerous-direct-browser-access"));
            Assert.AreEqual(expected: "true", actual: MeaiOpenAiChatClient.BuildAnthropicHeaders(
                key: "", browser: true).Single(pair => pair.Key == "anthropic-dangerous-direct-browser-access").Value);
        }

        [Test]
        public async Task Payload_MapsBlocksParallelResultsForcedToolsAndLiveCachePolicy()
        {
            OpenAiHttpOptions settings = Settings();
            Assert.AreEqual(expected: AnthropicPromptCache.FiveMinutes, actual: settings.AnthropicPromptCache);
            Wire wire = new() { Buffered = TextReply };
            using MeaiOpenAiChatClient client = Client(wire: wire, settings: settings);
            AIFunction first = AIFunctionFactory.Create(method: (Func<string>)(() => "one"), name: "zeta",
                description: string.Concat(values: Enumerable.Repeat(element: "Tool documentation for this function. ", count: 200)));
            AIFunction second = AIFunctionFactory.Create(method: (Func<string>)(() => "two"), name: "alpha");
            ChatOptions options = new()
            {
                ToolMode = ChatToolMode.RequireSpecific(functionName: "zeta"), Tools = new List<AITool> { first, second },
                MaxOutputTokens = 2048
            };
            List<ChatMessage> messages = new()
            {
                new(role: ChatRole.System, content: "Stable system."),
                new(role: ChatRole.User, content: "Stable previous request."),
                new(role: ChatRole.Assistant, contents: new List<AIContent>
                {
                    new FunctionCallContent(callId: "tool-a", name: "zeta"),
                    new FunctionCallContent(callId: "tool-b", name: "alpha")
                }),
                new(role: ChatRole.Tool, contents: new List<AIContent> { new FunctionResultContent(callId: "tool-a", result: "one") }),
                new(role: ChatRole.Tool, contents: new List<AIContent> { new FunctionResultContent(callId: "tool-b", result: "two") }),
                new(role: ChatRole.User, contents: new List<AIContent>
                {
                    new TextContent(text: "Per-turn payload."),
                    new DataContent(data: new byte[] { 42 }, mediaType: "image/png")
                })
            };
            foreach (AnthropicPromptCache policy in new[] { AnthropicPromptCache.Disabled, AnthropicPromptCache.FiveMinutes,
                         AnthropicPromptCache.OneHour, AnthropicPromptCache.Disabled })
            {
                settings.AnthropicPromptCache = policy;
                await client.GetResponseAsync(chatMessages: messages, options: options);
                JObject body = JObject.Parse(json: wire.Requests.Last().JsonBody);
                Assert.AreEqual(expected: 2048, actual: body[propertyName: "max_tokens"]?.Value<int>());
                Assert.AreEqual(expected: "zeta", actual: body[propertyName: "tool_choice"]?["name"]?.ToString());
                Assert.AreEqual(expected: "object", actual: body[propertyName: "tools"]?.First?["input_schema"]?["type"]?.ToString());
                Assert.AreEqual(expected: "alpha", actual: body[propertyName: "tools"]?.Last?["name"]?.ToString());
                JToken[] tail = body[propertyName: "messages"]?.Last?["content"].ToArray();
                Assert.AreEqual(expected: "tool-a", actual: tail[0]["tool_use_id"]?.ToString());
                Assert.AreEqual(expected: "tool-b", actual: tail[1]["tool_use_id"]?.ToString());
                Assert.AreEqual(expected: "Kg==", actual: tail[3]["source"]?["data"]?.ToString());
                JToken[] points =
                {
                    body[propertyName: "tools"]?.Last?["cache_control"],
                    body[propertyName: "system"]?.Last?["cache_control"],
                    tail[1]["cache_control"]
                };
                foreach (JToken point in points)
                {
                    Assert.AreEqual(expected: policy != AnthropicPromptCache.Disabled, actual: point != null);
                    Assert.AreEqual(expected: policy == AnthropicPromptCache.OneHour ? "1h" : null,
                        actual: point?["ttl"]?.ToString());
                }
                Assert.IsNull(anObject: tail[2]["cache_control"]);
                Assert.IsNull(anObject: tail[3]["cache_control"]);
            }

            settings.AnthropicPromptCache = AnthropicPromptCache.FiveMinutes;
            await client.GetResponseAsync(chatMessages: Prompt());
            StringAssert.DoesNotContain(expected: "cache_control", actual: wire.Requests.Last().JsonBody);
        }

        [TestCase("claude-haiku-5-5", LlmReasoningEffort.None, "disabled", null, null)]
        [TestCase("claude-haiku-5-5", LlmReasoningEffort.Minimal, "adaptive", "low", null)]
        [TestCase("claude-opus-4-6", LlmReasoningEffort.XHigh, "adaptive", "high", null)]
        [TestCase("claude-sonnet-5-5", LlmReasoningEffort.None, "between_tools", null, null)]
        [TestCase("claude-haiku-4-5", LlmReasoningEffort.High, "enabled", null, 3072)]
        public async Task Thinking_UsesModelShape(string model, LlmReasoningEffort effort, string type,
            string wireEffort, int? budget)
        {
            OpenAiHttpOptions settings = Settings();
            settings.Model = model;
            settings.ReasoningEffort = effort;
            Wire wire = new() { Buffered = TextReply };
            using MeaiOpenAiChatClient client = Client(wire: wire, settings: settings);
            await client.GetResponseAsync(chatMessages: Prompt(), options: new ChatOptions { MaxOutputTokens = 4096 });
            JObject body = JObject.Parse(json: wire.Requests.Single().JsonBody);
            Assert.AreEqual(expected: type, actual: body[propertyName: "thinking"]?["type"]?.ToString());
            Assert.AreEqual(expected: wireEffort, actual: body[propertyName: "output_config"]?["effort"]?.ToString());
            Assert.AreEqual(expected: budget, actual: body[propertyName: "thinking"]?["budget_tokens"]?.Value<int>());
            Assert.IsNull(anObject: body[propertyName: "temperature"]);
        }

        [Test]
        public async Task Auto_LearnsOnceAndReusesTheRouteAcrossClientsAndRequestShapes()
        {
            OpenAiApiSurfaceResolver.ResetLearned();
            try
            {
                OpenAiHttpOptions settings = Settings();
                settings.ApiSurface = LlmApiSurface.Auto;
                Wire wire = new()
                {
                    Buffered = TextReply,
                    Redirect = "/v1/messages"
                };
                using MeaiOpenAiChatClient first = Client(wire: wire, settings: settings);
                await first.GetResponseAsync(chatMessages: Prompt());
                CollectionAssert.AreEqual(expected: new[] { "/chat/completions", "/v1/messages" },
                    actual: wire.Requests.Select(request => new Uri(uriString: request.Url).AbsolutePath).ToList());
                using MeaiOpenAiChatClient next = Client(wire: wire, settings: settings);
                settings.ReasoningEffort = LlmReasoningEffort.High;
                ChatOptions options = new()
                {
                    Tools = new List<AITool> { AIFunctionFactory.Create(method: (Func<string>)(() => "ok"), name: "check") }
                };
                await next.GetResponseAsync(chatMessages: Prompt(), options: options);
                Assert.AreEqual(expected: "/v1/messages", actual: new Uri(uriString: wire.Requests.Last().Url).AbsolutePath);
                wire.Redirect = "/v1/responses";
                Assert.ThrowsAsync<LlmClientException>(code: async () => await next.GetResponseAsync(chatMessages: Prompt()));
                Assert.AreEqual(expected: 4, actual: wire.Requests.Count);
                settings.ApiSurface = LlmApiSurface.Responses;
                Assert.AreEqual(expected: LlmApiSurface.Responses, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings));
                settings.ApiSurface = LlmApiSurface.Auto;
                Assert.AreEqual(expected: LlmApiSurface.AnthropicMessages, actual: OpenAiApiSurfaceResolver.Resolve(settings: settings));
            }
            finally
            {
                OpenAiApiSurfaceResolver.ResetLearned();
            }
        }

        private static OpenAiHttpOptions Settings() => new()
        {
            ApiBaseUrl = "https://messages.test", Model = "claude-haiku-5-5",
            ApiSurface = LlmApiSurface.AnthropicMessages, LogLlmInput = false, LogLlmOutput = false
        };

        private static MeaiOpenAiChatClient Client(Wire wire, OpenAiHttpOptions settings = null)
            => new(settings: settings ?? Settings(), transport: wire, log: NullLog.Instance);

        private static ChatMessage[] Prompt() => new[] { new ChatMessage(role: ChatRole.User, content: "Say ready.") };

        private static async Task<List<ChatResponseUpdate>> Read(MeaiOpenAiChatClient client, IEnumerable<ChatMessage> messages)
        {
            List<ChatResponseUpdate> updates = new();
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(chatMessages: messages))
                updates.Add(item: update);
            return updates;
        }

        private static string Frame(string type, string fields = "")
            => $"event: {type}\ndata: {{\"type\":\"{type}\"{fields}}}\n\n";

        private static string TextFrames() =>
            Frame(type: "content_block_start", fields: ",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}") +
            Frame(type: "ping") +
            Frame(type: "content_block_delta", fields: ",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"ready\"}") +
            Frame(type: "content_block_stop", fields: ",\"index\":0");

        private static string ThinkingToolFrames(int round) =>
            Frame(type: "content_block_start", fields: ",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}") +
            Frame(type: "content_block_delta", fields: ",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"think verbatim \"}") +
            Frame(type: "content_block_delta", fields: $",\"index\":0,\"delta\":{{\"type\":\"signature_delta\",\"signature\":\"sig+{round}\"}}") +
            Frame(type: "content_block_stop", fields: ",\"index\":0") +
            Frame(type: "content_block_start", fields: $",\"index\":1,\"content_block\":{{\"type\":\"redacted_thinking\",\"data\":\"opaque+{round}\"}}") +
            Frame(type: "content_block_stop", fields: ",\"index\":1") +
            Frame(type: "content_block_start", fields: $",\"index\":2,\"content_block\":{{\"type\":\"tool_use\",\"id\":\"toolu_{round}\",\"name\":\"get_stock\",\"input\":{{}}}}") +
            Frame(type: "content_block_delta", fields: ",\"index\":2,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"item\\\":\"}") +
            Frame(type: "content_block_delta", fields: ",\"index\":2,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"\\\"iron\\\"}\"}") +
            Frame(type: "content_block_stop", fields: ",\"index\":2");

        private static string Transcript(string content, string stop) =>
            Frame(type: "message_start", fields: ",\"message\":{\"id\":\"msg_1\",\"model\":\"claude-haiku-5-5\",\"usage\":{\"input_tokens\":10,\"cache_read_input_tokens\":512,\"cache_creation_input_tokens\":64,\"output_tokens\":1}}") +
            content + Frame(type: "message_delta", fields: $",\"delta\":{{\"stop_reason\":\"{stop}\"}},\"usage\":{{\"output_tokens\":4}}") +
            Frame(type: "message_stop");

        private sealed class Wire : IOpenAiHttpTransport
        {
            public readonly List<OpenAiHttpPostRequest> Requests = new();
            public int Status = 200;
            public string Buffered = "";
            public string Stream = "";
            public string Redirect;
            public IReadOnlyDictionary<string, IEnumerable<string>> Headers = new Dictionary<string, IEnumerable<string>>();
            public string DebugLabel => "Anthropic fixture";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Requests.Add(item: request);
                if (Redirect != null)
                {
                    string target = Redirect;
                    Redirect = null;
                    return Task.FromResult(result: new OpenAiHttpPostResult
                    {
                        StatusCode = 404, BodyText = "{\"error\":{\"message\":\"Use " + target + "\"}}"
                    });
                }
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = Status, BodyText = Buffered, ResponseHeaders = Headers
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Requests.Add(item: request);
                OpenAiHttpSseOpenResult response = new() { StatusCode = Status, ResponseHeaders = Headers };
                response.WithRawStream(stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: Stream)));
                return Task.FromResult(result: response);
            }
        }
    }
}
#endif
