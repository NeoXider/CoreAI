using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="InGameLlmChatService"/> history stitching,
    /// clearing, and message limits.
    /// </summary>
    [TestFixture]
    public sealed class InGameLlmChatServiceEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            // InGameLlmChatService prepends UniversalSystemPromptPrefix (matches AiPromptComposer layer 1).
            CoreAISettings.ResetOverrides();
            CoreAISettings.UniversalSystemPromptPrefix = "";
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettings.ResetOverrides();
        }

        #region SendPlayerMessageAsync Tests

        [Test]
        public async Task SendPlayerMessageAsync_EmptyMessage_ReturnsError()
        {
            StubLlmClient llm = new(response: "response");
            StubPromptProvider prompts = new(prompt: "You are a test bot.");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts, maxMessages: 24);

            LlmCompletionResult result = await service.SendPlayerMessageAsync(message: "");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "empty message", actual: result.Error);
            Assert.AreEqual(expected: 0, actual: llm.CallCount, message: "LLM should not be called for empty message");
        }

        [Test]
        public async Task SendPlayerMessageAsync_WhitespaceMessage_ReturnsError()
        {
            StubLlmClient llm = new(response: "response");
            StubPromptProvider prompts = new(prompt: "You are a test bot.");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            LlmCompletionResult result = await service.SendPlayerMessageAsync(message: "   ");

            Assert.IsFalse(condition: result.Ok);
        }

        [Test]
        public async Task SendPlayerMessageAsync_ValidMessage_CallsLlm()
        {
            StubLlmClient llm = new(response: "Hello, player!");
            StubPromptProvider prompts = new(prompt: "You are a test bot.");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            LlmCompletionResult result = await service.SendPlayerMessageAsync(message: "Hi");

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "Hello, player!", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: llm.CallCount);
        }

        [Test]
        public async Task SendPlayerMessageAsync_TracksHistoryPairCount()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            Assert.AreEqual(expected: 0, actual: service.HistoryPairCount);

            await service.SendPlayerMessageAsync(message: "msg1");
            Assert.AreEqual(expected: 1, actual: service.HistoryPairCount);

            await service.SendPlayerMessageAsync(message: "msg2");
            Assert.AreEqual(expected: 2, actual: service.HistoryPairCount);
        }

        [Test]
        public async Task SendPlayerMessageAsync_IncludesHistoryInRequest()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            await service.SendPlayerMessageAsync(message: "first");
            await service.SendPlayerMessageAsync(message: "second");

            // The second request must carry the history (2 previous + 1 new = 3 messages)
            Assert.AreEqual(expected: 3, actual: llm.LastChatHistoryCount);
        }

        #endregion

        #region ClearHistory Tests

        [Test]
        public async Task ClearHistory_ResetsHistoryPairCount()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            await service.SendPlayerMessageAsync(message: "msg1");
            await service.SendPlayerMessageAsync(message: "msg2");
            Assert.AreEqual(expected: 2, actual: service.HistoryPairCount);

            service.ClearHistory();
            Assert.AreEqual(expected: 0, actual: service.HistoryPairCount);
        }

        [Test]
        public async Task ClearHistory_NextRequestHasNoHistory()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            await service.SendPlayerMessageAsync(message: "msg1");
            service.ClearHistory();
            await service.SendPlayerMessageAsync(message: "msg2");

            // After clear there is only 1 message (the new user message)
            Assert.AreEqual(expected: 1, actual: llm.LastChatHistoryCount);
        }

        #endregion

        #region MaxMessages Trimming Tests

        [Test]
        public async Task HistoryTrimming_TrimsOldestPairsWhenOverLimit()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            // maxMessages=4 -> at most 2 pairs (user+assistant)
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts, maxMessages: 4);

            await service.SendPlayerMessageAsync(message: "msg1");
            await service.SendPlayerMessageAsync(message: "msg2");
            await service.SendPlayerMessageAsync(message: "msg3"); // must push msg1 out

            Assert.AreEqual(expected: 2, actual: service.HistoryPairCount,
                message: "Should keep only 2 pairs after trimming");
        }

        #endregion

        #region Overlapping Requests Tests

        [Test]
        public async Task SendPlayerMessageAsync_OverlappingRequests_SecondSeesFirstTurn()
        {
            // FINDING-15: requests started while another was in flight took a snapshot of the history before
            // the first turn had been written back, so the second request never saw the first pair of messages.
            BlockingStubLlmClient llm = new();
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            Task<LlmCompletionResult> first = service.SendPlayerMessageAsync(message: "first");
            Task<LlmCompletionResult> second = service.SendPlayerMessageAsync(message: "second");

            llm.ReleaseOne();
            llm.ReleaseOne();
            LlmCompletionResult[] results = await Task.WhenAll(first, second);

            Assert.IsTrue(condition: results[0].Ok);
            Assert.IsTrue(condition: results[1].Ok);
            Assert.AreEqual(expected: 2, actual: llm.HistoryCounts.Count);
            Assert.AreEqual(expected: 1, actual: llm.HistoryCounts[index: 0],
                message: "First request sees only its own message.");
            Assert.AreEqual(expected: 3, actual: llm.HistoryCounts[index: 1],
                message: "Second request must see the completed first turn (user+assistant) plus its own message.");
            Assert.AreEqual(expected: 2, actual: service.HistoryPairCount);
        }

        #endregion

        #region Rate Limiter Tests

        [Test]
        public async Task RateLimit_ExceededInWindow_ReturnsRateLimitedError()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            // A limit of 2 requests in a 60 second window
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts, maxMessages: 24,
                maxRequestsPerWindow: 2,
                rateLimitWindowSeconds: 60);

            LlmCompletionResult r1 = await service.SendPlayerMessageAsync(message: "msg1");
            LlmCompletionResult r2 = await service.SendPlayerMessageAsync(message: "msg2");
            LlmCompletionResult r3 = await service.SendPlayerMessageAsync(message: "msg3");

            Assert.IsTrue(condition: r1.Ok);
            Assert.IsTrue(condition: r2.Ok);
            Assert.IsFalse(condition: r3.Ok, message: "The third request must be rejected by the rate limiter");
            StringAssert.StartsWith(expected: "rate_limited", actual: r3.Error,
                message: "The error must carry the 'rate_limited' prefix");
            Assert.AreEqual(expected: 2, actual: llm.CallCount,
                message: "The LLM must not be called once the rate limiter fires");
        }

        [Test]
        public async Task RateLimit_ZeroLimit_DisablesLimiter()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts, maxMessages: 24,
                maxRequestsPerWindow: 0,
                rateLimitWindowSeconds: 60);

            for (int i = 0; i < 20; i++)
            {
                LlmCompletionResult r = await service.SendPlayerMessageAsync(message: "msg" + i);
                Assert.IsTrue(condition: r.Ok, message: $"Request {i} must go through when the limit is 0");
            }

            Assert.AreEqual(expected: 20, actual: llm.CallCount);
        }

        [Test]
        public async Task RateLimit_RejectedRequest_DoesNotAddToHistory()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts, maxMessages: 24,
                maxRequestsPerWindow: 1,
                rateLimitWindowSeconds: 60);

            await service.SendPlayerMessageAsync(message: "first");
            Assert.AreEqual(expected: 1, actual: service.HistoryPairCount);

            LlmCompletionResult rejected = await service.SendPlayerMessageAsync(message: "second");
            Assert.IsFalse(condition: rejected.Ok);

            // The history must not grow, because the second request was rejected
            Assert.AreEqual(expected: 1, actual: service.HistoryPairCount,
                message: "A request rejected by the rate limiter must not land in the history");
        }

        [Test]
        public async Task RateLimit_ShortWindow_SlidesAndUnblocks()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "system");
            // 1 request in a 1 second window is far too strict, but it is enough to exercise the sliding window
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts, maxMessages: 24,
                maxRequestsPerWindow: 1,
                rateLimitWindowSeconds: 1);

            LlmCompletionResult first = await service.SendPlayerMessageAsync(message: "msg1");
            LlmCompletionResult blocked = await service.SendPlayerMessageAsync(message: "msg2");

            Assert.IsTrue(condition: first.Ok);
            Assert.IsFalse(condition: blocked.Ok);

            // Wait longer than the window so the timestamp falls out of the sliding window
            await Task.Delay(millisecondsDelay: 1200);

            LlmCompletionResult allowed = await service.SendPlayerMessageAsync(message: "msg3");
            Assert.IsTrue(condition: allowed.Ok, message: "Once the window has passed the request goes through again");
        }

        #endregion

        #region System Prompt Tests

        [Test]
        public async Task SystemPrompt_UsesProviderPrompt()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: "Custom system prompt");
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            await service.SendPlayerMessageAsync(message: "hello");

            Assert.AreEqual(expected: "Custom system prompt", actual: llm.LastSystemPrompt);
        }

        [Test]
        public async Task SystemPrompt_FallsBackToDefault_WhenProviderReturnsNull()
        {
            StubLlmClient llm = new(response: "reply");
            StubPromptProvider prompts = new(prompt: null);
            InGameLlmChatService service = new(llm: llm, systemPrompts: prompts);

            await service.SendPlayerMessageAsync(message: "hello");

            Assert.AreEqual(expected: "You are a helpful in-game assistant.", actual: llm.LastSystemPrompt);
        }

        #endregion

        #region Test Helpers

        private sealed class StubLlmClient : ILlmClient
        {
            private readonly string _response;
            public int CallCount;
            public string LastSystemPrompt;
            public int LastChatHistoryCount;

            public StubLlmClient(string response)
            {
                _response = response;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CallCount++;
                LastSystemPrompt = request.SystemPrompt;
                LastChatHistoryCount = request.ChatHistory?.Count ?? 0;

                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = _response
                });
            }
        }

        private sealed class BlockingStubLlmClient : ILlmClient
        {
            private readonly SemaphoreSlim _release = new(initialCount: 0);
            public readonly List<int> HistoryCounts = new();

            public void ReleaseOne()
            {
                _release.Release();
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                lock (HistoryCounts)
                {
                    HistoryCounts.Add(item: request.ChatHistory?.Count ?? 0);
                }

                await _release.WaitAsync(cancellationToken: cancellationToken);
                return new LlmCompletionResult { Ok = true, Content = "reply" };
            }
        }

        private sealed class StubPromptProvider : IAgentSystemPromptProvider
        {
            private readonly string _prompt;

            public StubPromptProvider(string prompt)
            {
                _prompt = prompt;
            }

            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = _prompt;
                return !string.IsNullOrWhiteSpace(value: _prompt);
            }
        }

        #endregion
    }
}
