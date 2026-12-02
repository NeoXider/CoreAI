using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using MEAI = Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
#if COREAI_LLM
    /// <summary>
    /// Verifies that <see cref="ICoreAISettings.MaxTokens"/> is uniformly forwarded into
    /// <c>ChatOptions.MaxOutputTokens</c> for both non-streaming and streaming code paths,
    /// while a per-request value still wins. Both backends (HTTP and LLMUnity) consume the
    /// resulting <c>ChatOptions</c> the same way, so testing through <see cref="MeaiLlmClient"/>
    /// covers them both.
    /// </summary>
    public sealed class MaxTokensFallbackEditModeTests
    {
        [Test]
        public async Task CompleteAsync_NoPerRequestValue_FallsBackToSettingsMaxTokens()
        {
            CapturingChatClient capturing = new();
            MeaiLlmClient client = new(innerClient: capturing,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubSettings { MaxTokensValue = 1234 },
                supportsNativeToolCalling: true);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Test",
                SystemPrompt = "sys",
                UserPayload = "hi"
            }, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1234, actual: capturing.LastOptions?.MaxOutputTokens,
                message: "Settings MaxTokens must back-fill ChatOptions.MaxOutputTokens.");
        }

        [Test]
        public async Task CompleteAsync_PerRequestValueWinsOverSettings()
        {
            CapturingChatClient capturing = new();
            MeaiLlmClient client = new(innerClient: capturing,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubSettings { MaxTokensValue = 1234 },
                supportsNativeToolCalling: true);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Test",
                SystemPrompt = "sys",
                UserPayload = "hi",
                MaxOutputTokens = 99
            }, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 99, actual: capturing.LastOptions?.MaxOutputTokens,
                message: "Per-request MaxOutputTokens must override settings default.");
        }

        [Test]
        public async Task CompleteAsync_PerRequestZero_MeansExplicitlyUnlimited()
        {
            CapturingChatClient capturing = new();
            MeaiLlmClient client = new(innerClient: capturing,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubSettings { MaxTokensValue = 1234 },
                supportsNativeToolCalling: true);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Test",
                SystemPrompt = "sys",
                UserPayload = "hi",
                MaxOutputTokens = 0
            }, cancellationToken: CancellationToken.None);

            Assert.IsNull(anObject: capturing.LastOptions?.MaxOutputTokens,
                message: "Explicit 0 means unlimited: no max_tokens is sent and the settings fallback is skipped " +
                         "(a reasoning model's thinking must never eat the answer budget).");
        }

        [Test]
        public async Task CompleteAsync_SettingsZero_LeavesProviderDefault()
        {
            CapturingChatClient capturing = new();
            MeaiLlmClient client = new(innerClient: capturing,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubSettings { MaxTokensValue = 0 },
                supportsNativeToolCalling: true);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Test",
                SystemPrompt = "sys",
                UserPayload = "hi"
            }, cancellationToken: CancellationToken.None);

            Assert.IsNull(anObject: capturing.LastOptions?.MaxOutputTokens,
                message:
                "When neither request nor settings specify a value, MaxOutputTokens stays null (provider default).");
        }

        [Test]
        public async Task CompleteStreamingAsync_FallsBackToSettingsMaxTokens()
        {
            CapturingChatClient capturing = new();
            MeaiLlmClient client = new(innerClient: capturing,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubSettings { MaxTokensValue = 777 },
                supportsNativeToolCalling: true);

            int chunks = 0;
            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Test",
                               SystemPrompt = "sys",
                               UserPayload = "hi"
                           }, cancellationToken: CancellationToken.None))
            {
                chunks++;
                if (chunks > 16) break;
            }

            Assert.AreEqual(expected: 777, actual: capturing.LastStreamingOptions?.MaxOutputTokens,
                message: "Streaming path must apply the same MaxTokens fallback.");
        }

        // ===================== Test doubles =====================

        private sealed class StubSettings : ICoreAISettings
        {
            public int MaxTokensValue { get; set; }

            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 4096;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;
            public int MaxTokens => MaxTokensValue;
        }

        private sealed class CapturingChatClient : MEAI.IChatClient
        {
            public MEAI.ChatOptions LastOptions { get; private set; }
            public MEAI.ChatOptions LastStreamingOptions { get; private set; }

            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                LastOptions = options;
                MEAI.ChatMessage reply = new(role: MEAI.ChatRole.Assistant, content: "ok");
                return Task.FromResult(result: new MEAI.ChatResponse(message: reply));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                LastStreamingOptions = options;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "ok");
                await Task.CompletedTask;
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
#endif
}
