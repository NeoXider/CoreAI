#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Tests for production resilience features: tool result truncation, per-tool timeout,
    /// max tool-call roundtrips. These validate <see cref="ToolExecutionPolicy"/> and
    /// <see cref="SmartToolCallingChatClient"/> safety mechanisms.
    /// </summary>
    [TestFixture]
    public sealed class ResilienceFeaturesEditModeTests
    {
        // ==================== Helpers ====================

        private sealed class ResilienceSettings : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 3;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 120;
            public int MaxLlmRequestRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 8192;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int MaxToolCallRetries => 3;
            public bool LogToolCalls => true;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => true;
            public bool LogMeaiToolCallingSteps => true;
            public bool AllowDuplicateToolCalls => true;
            public bool EnableStreaming => false;

            // Resilience settings with test-friendly overrides
            public int MaxToolResultCharsOverride { get; set; } = 8000;
            public int MaxToolResultChars => MaxToolResultCharsOverride;

            public int DefaultToolTimeoutMsOverride { get; set; } = 30000;
            public int DefaultToolTimeoutMs => DefaultToolTimeoutMsOverride;

            public int MaxResponseCharsOverride { get; set; }
            public int MaxResponseChars => MaxResponseCharsOverride;

            public int MaxToolCallRoundtripsOverride { get; set; } = 10;
            public int MaxToolCallRoundtrips => MaxToolCallRoundtripsOverride;
        }

        /// <summary>
        /// Minimal tool used to give the policy something to resolve a per-tool timeout override from:
        /// the invocation site only has the call's NAME, so the override is looked up in the role's tool
        /// list. <see cref="ToolTimeoutMsOverride"/> left <c>null</c> reproduces a tool that declares
        /// nothing and must keep behaving exactly as before overrides existed.
        /// </summary>
        private sealed class TimeoutStubTool : ILlmTool
        {
            public string Name { get; set; } = "test_tool";
            public string Description => "Test tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;
            public int? ToolTimeoutMsOverride { get; set; }
        }

        private static MEAI.FunctionCallContent MakeToolCall(string name)
        {
            return new MEAI.FunctionCallContent(callId: $"call_{name}_{Guid.NewGuid():N}", name: name);
        }

        private static MEAI.ChatOptions MakeChatOptions(params (string name, Delegate func)[] tools)
        {
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            foreach ((string name, Delegate func) in tools)
                opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: func,
                    options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = $"Tool {name}" }));

            return opts;
        }

        // ==================== Tool Result Truncation ====================

        [Test]
        public async Task ToolResultTruncation_LargeResult_IsSoftTruncated()
        {
            ResilienceSettings settings = new() { MaxToolResultCharsOverride = 100 };
            string bigResult = new(c: 'A', count: 500);
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<string> func = () => bigResult;
            MEAI.ChatOptions opts = MakeChatOptions(("big_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "big_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            string text = result.Result.Result?.ToString() ?? "";
            Assert.That(actual: text, expression: Does.Contain(expected: "truncated"),
                message: "Should have truncation notice");
            Assert.That(actual: text, expression: Does.Contain(expected: "500"),
                message: "Should mention original length");
            // WHY: the head note and end marker are fixed overhead; the kept payload is what the cap limits.
            Assert.That(actual: text, expression: Does.Contain(expected: new string(c: 'A', count: 100)),
                message: "Should keep the first 100 characters");
            Assert.That(actual: text, expression: Does.Not.Contain(expected: new string(c: 'A', count: 101)),
                message: "Should cut the payload at the cap");
            Assert.That(actual: text.Length, expression: Is.LessThan(expected: bigResult.Length),
                message: "Should be smaller than original");
        }

        [Test]
        public async Task ToolResultTruncation_SmallResult_Untouched()
        {
            ResilienceSettings settings = new() { MaxToolResultCharsOverride = 8000 };
            string smallResult = "OK, crafted Iron Sword.";
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<string> func = () => smallResult;
            MEAI.ChatOptions opts = MakeChatOptions(("small_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "small_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: smallResult, actual: result.Result.Result?.ToString(),
                message: "Small result should not be truncated");
        }

        [Test]
        public async Task ToolResultHardCap_DisabledWhenZero()
        {
            ResilienceSettings settings = new() { MaxToolResultCharsOverride = 0 };
            string bigResult = new(c: 'X', count: 50_000);
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<string> func = () => bigResult;
            MEAI.ChatOptions opts = MakeChatOptions(("huge_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "huge_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            string delivered = result.Result.Result.ToString();
            StringAssert.StartsWith(expected: bigResult + "\n[Result size: 50000 characters", actual: delivered);
            StringAssert.DoesNotContain(expected: "truncated", actual: delivered);
        }

        // ==================== Per-Tool Timeout ====================

        [Test]
        public async Task ToolTimeout_SlowTool_ReturnsTimeoutError()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 200 }; // 200ms
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<CancellationToken, Task<string>> func = async ct =>
            {
                await Task.Delay(millisecondsDelay: 10_000, cancellationToken: ct); // 10 seconds — should be cancelled
                return "done";
            };
            MEAI.ChatOptions opts = MakeChatOptions(("slow_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "slow_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded, message: "Slow tool should fail");
            string text = result.Result.Result?.ToString() ?? "";
            Assert.That(actual: text, expression: Does.Contain(expected: "timed out"),
                message: "Should mention timeout");
        }

        [Test]
        public async Task ToolTimeout_FastTool_Succeeds()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 5000 }; // 5s
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<string> func = () => "fast-result";
            MEAI.ChatOptions opts = MakeChatOptions(("fast_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "fast_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: "fast-result", actual: result.Result.Result?.ToString());
        }

        [Test]
        public async Task ToolTimeout_DisabledWhenZero_NoTimeout()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 0 };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<string> func = () => "no-timeout-ok";
            MEAI.ChatOptions opts = MakeChatOptions(("tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
        }

        // ==================== Per-Tool Timeout Override ====================
        // A tool that WAITS FOR A HUMAN (quiz card, drag-and-drop) is idle by design for as long as the
        // person thinks; the global default is sized for a hung HTTP call and cut such a tool off
        // mid-question. These pin the per-tool lever and, just as importantly, that a tool declaring
        // nothing is left exactly where it was.

        [Test]
        public async Task ToolTimeout_PerToolOverrideLongerThanGlobal_SurvivesGlobalDeadline()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 200 };
            TimeoutStubTool waitingTool = new() { Name = "spawn_quiz", ToolTimeoutMsOverride = 10_000 };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { waitingTool }, allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            // Outlives the 200 ms global budget on purpose: this is the student still reading the card.
            Func<CancellationToken, Task<string>> func = async ct =>
            {
                await Task.Delay(millisecondsDelay: 600, cancellationToken: ct);
                return "student-answered";
            };
            MEAI.ChatOptions opts = MakeChatOptions(("spawn_quiz", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "spawn_quiz"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded,
                message: "A tool with its own longer budget must not die on the global one");
            Assert.AreEqual(expected: "student-answered", actual: result.Result.Result?.ToString());
        }

        [Test]
        public async Task ToolTimeout_PerToolOverrideShorterThanGlobal_FiresAtTheOverride()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 30_000 };
            TimeoutStubTool impatientTool = new() { Name = "quick_tool", ToolTimeoutMsOverride = 200 };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { impatientTool }, allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<CancellationToken, Task<string>> func = async ct =>
            {
                await Task.Delay(millisecondsDelay: 10_000, cancellationToken: ct);
                return "done";
            };
            MEAI.ChatOptions opts = MakeChatOptions(("quick_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "quick_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded, message: "The override must cap the call, not only extend it");
            string text = result.Result.Result?.ToString() ?? "";
            Assert.That(actual: text, expression: Does.Contain(expected: "timed out"));
            Assert.That(actual: text, expression: Does.Contain(expected: "200ms"),
                message: "The error must report the budget that actually fired, or the log sends debugging astray");
        }

        [Test]
        public async Task ToolTimeout_PerToolOverrideZero_DisablesTheDeadlineForThatToolOnly()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 200 };
            TimeoutStubTool waitingTool = new() { Name = "spawn_drag_and_drop", ToolTimeoutMsOverride = 0 };
            TimeoutStubTool ordinaryTool = new() { Name = "http_tool" };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { waitingTool, ordinaryTool }, allowDuplicateToolCalls: true,
                roleId: "test", maxConsecutiveErrors: 3);

            Func<CancellationToken, Task<string>> waiting = async ct =>
            {
                await Task.Delay(millisecondsDelay: 600, cancellationToken: ct);
                return "student-answered";
            };
            Func<CancellationToken, Task<string>> ordinary = async ct =>
            {
                await Task.Delay(millisecondsDelay: 10_000, cancellationToken: ct);
                return "never";
            };
            MEAI.ChatOptions opts =
                MakeChatOptions(("spawn_drag_and_drop", waiting), ("http_tool", ordinary));

            ToolExecutionPolicy.ToolCallResult waited = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "spawn_drag_and_drop"), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult capped = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "http_tool"), chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: waited.Succeeded,
                message: "0 must mean 'no per-call deadline', same as it does globally");
            Assert.IsFalse(condition: capped.Succeeded,
                message: "Disabling one tool's deadline must not disarm the global one for every other tool");
        }

        [Test]
        public async Task ToolTimeout_ToolWithoutOverride_KeepsGlobalTimeout()
        {
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 200 };
            TimeoutStubTool plainTool = new() { Name = "slow_tool" };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { plainTool }, allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<CancellationToken, Task<string>> func = async ct =>
            {
                await Task.Delay(millisecondsDelay: 10_000, cancellationToken: ct);
                return "done";
            };
            MEAI.ChatOptions opts = MakeChatOptions(("slow_tool", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "slow_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded,
                message: "A tool declaring no override must behave exactly as before");
            Assert.That(actual: result.Result.Result?.ToString() ?? "", expression: Does.Contain(expected: "200ms"));
        }

        [Test]
        public async Task ToolTimeout_PerToolOverride_FoundThroughToolNameRepair()
        {
            // The model emits tool names with wrong casing often enough that the policy repairs them;
            // the override is resolved BY NAME, so it has to survive the same repair or a waiting tool
            // would silently fall back to the global budget on exactly those calls.
            ResilienceSettings settings = new() { DefaultToolTimeoutMsOverride = 200 };
            TimeoutStubTool waitingTool = new() { Name = "spawn_quiz", ToolTimeoutMsOverride = 10_000 };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { waitingTool }, allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            Func<CancellationToken, Task<string>> func = async ct =>
            {
                await Task.Delay(millisecondsDelay: 600, cancellationToken: ct);
                return "student-answered";
            };
            MEAI.ChatOptions opts = MakeChatOptions(("spawn_quiz", func));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "Spawn_Quiz"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: "student-answered", actual: result.Result.Result?.ToString());
        }

        // ==================== CoreAISettings Static Proxy ====================

        [Test]
        public void CoreAISettings_Defaults_MatchInterfaceDefaults()
        {
            // Store original and reset
            CoreAISettings.ResetOverrides();
            ICoreAISettings original = CoreAISettings.Instance;
            CoreAISettings.Instance = null;

            try
            {
                Assert.AreEqual(expected: 0, actual: CoreAISettings.MaxToolResultChars);
                Assert.AreEqual(expected: 32_000, actual: CoreAISettings.ToolResultWarnChars);
                Assert.AreEqual(expected: 30000, actual: CoreAISettings.DefaultToolTimeoutMs,
                    message: "Default DefaultToolTimeoutMs should be 30000");
                Assert.AreEqual(expected: 0, actual: CoreAISettings.MaxResponseChars,
                    message: "Default MaxResponseChars should be 0 (disabled)");
                Assert.AreEqual(expected: 0, actual: CoreAISettings.MaxToolCallRoundtrips,
                    message: "Default MaxToolCallRoundtrips should be unlimited");
            }
            finally
            {
                CoreAISettings.Instance = original;
            }
        }

        [Test]
        public void CoreAISettings_OverridesWork()
        {
            CoreAISettings.ResetOverrides();
            ICoreAISettings original = CoreAISettings.Instance;
            CoreAISettings.Instance = null;

            try
            {
                CoreAISettings.Instance = new CoreAISettingsOptions
                    { MaxToolResultChars = 500, ToolResultWarnChars = 1000, AssumedContextWindowTokens = 0 };
                Assert.AreEqual(expected: 500, actual: CoreAISettings.MaxToolResultChars);
                Assert.AreEqual(expected: 1000, actual: CoreAISettings.ToolResultWarnChars);
                Assert.AreEqual(expected: 0, actual: CoreAISettings.AssumedContextWindowTokens);

                CoreAISettings.DefaultToolTimeoutMs = 1000;
                Assert.AreEqual(expected: 1000, actual: CoreAISettings.DefaultToolTimeoutMs);

                CoreAISettings.MaxResponseChars = 2000;
                Assert.AreEqual(expected: 2000, actual: CoreAISettings.MaxResponseChars);

                CoreAISettings.MaxToolCallRoundtrips = 5;
                Assert.AreEqual(expected: 5, actual: CoreAISettings.MaxToolCallRoundtrips);

                CoreAISettings.ResetOverrides();
                CoreAISettings.Instance = null;
                Assert.AreEqual(expected: 0, actual: CoreAISettings.MaxToolResultChars);
                Assert.AreEqual(expected: 32_000, actual: CoreAISettings.ToolResultWarnChars);
                Assert.AreEqual(expected: 32_768, actual: CoreAISettings.AssumedContextWindowTokens);
            }
            finally
            {
                CoreAISettings.Instance = original;
                CoreAISettings.ResetOverrides();
            }
        }

        [Test]
        public void SettingsOptions_CopyKeepsTheWarningHardCapAndWindowAssumption()
        {
            CoreAISettingsOptions source = new()
                { MaxToolResultChars = 8000, ToolResultWarnChars = 18_000, AssumedContextWindowTokens = 8192 };
            CoreAISettingsOptions copy = CoreAISettingsOptions.From(source: source);

            Assert.AreEqual(expected: 8000, actual: copy.MaxToolResultChars);
            Assert.AreEqual(expected: 18_000, actual: copy.ToolResultWarnChars);
            Assert.AreEqual(expected: 8192, actual: copy.AssumedContextWindowTokens);
        }
        // ==================== Tool Call History Truncation (v2.2.0) ====================

        [Test]
        public void CoreAISettings_CompactionSettings_HaveTheirDefaults()
        {
            CoreAISettings.ResetOverrides();
            ICoreAISettings original = CoreAISettings.Instance;
            CoreAISettings.Instance = null;

            try
            {
                Assert.IsTrue(condition: CoreAISettings.EnableConversationHistorySummarization,
                    message: "Automatic compaction is on by default.");
                Assert.AreEqual(expected: ICoreAISettings.DefaultConversationRolledSummaryMaxTokens,
                    actual: CoreAISettings.ConversationRolledSummaryMaxTokens);
                Assert.AreEqual(expected: "", actual: CoreAISettings.ConversationCompactionRoutingProfileId,
                    message: "The summary goes through the session's own route by default.");
                Assert.AreEqual(expected: ConversationCompactionFallback.DropOldest,
                    actual: CoreAISettings.ConversationCompactionFallback);
            }
            finally
            {
                CoreAISettings.Instance = original;
            }
        }

        [Test]
        public void CoreAISettings_CompactionSettings_OffOnOff()
        {
            CoreAISettings.ResetOverrides();
            ICoreAISettings original = CoreAISettings.Instance;
            CoreAISettings.Instance = null;

            try
            {
                CoreAISettings.EnableConversationHistorySummarization = false;
                CoreAISettings.ConversationCompactionFallback = ConversationCompactionFallback.None;
                CoreAISettings.ConversationCompactionRoutingProfileId = "cheap";
                CoreAISettings.ConversationRolledSummaryMaxTokens = 512;
                Assert.IsFalse(condition: CoreAISettings.EnableConversationHistorySummarization);
                Assert.AreEqual(expected: ConversationCompactionFallback.None,
                    actual: CoreAISettings.ConversationCompactionFallback);
                Assert.AreEqual(expected: "cheap", actual: CoreAISettings.ConversationCompactionRoutingProfileId);
                Assert.AreEqual(expected: 512, actual: CoreAISettings.ConversationRolledSummaryMaxTokens);

                CoreAISettings.EnableConversationHistorySummarization = true;
                Assert.IsTrue(condition: CoreAISettings.EnableConversationHistorySummarization);

                CoreAISettings.ResetOverrides();
                Assert.IsTrue(condition: CoreAISettings.EnableConversationHistorySummarization);
                Assert.AreEqual(expected: ConversationCompactionFallback.DropOldest,
                    actual: CoreAISettings.ConversationCompactionFallback);
            }
            finally
            {
                CoreAISettings.Instance = original;
                CoreAISettings.ResetOverrides();
            }
        }

        // ==================== Rate Limiter Metrics (v2.2.0) ====================

        [Test]
        public void RateLimiterMetrics_Struct_HoldsValues()
        {
            RateLimiterMetrics m = new(maxRequestsPerWindow: 10, windowSeconds: 60, acceptedInWindow: 3,
                totalRejected: 7);
            Assert.AreEqual(expected: 10, actual: m.MaxRequestsPerWindow);
            Assert.AreEqual(expected: 60, actual: m.WindowSeconds);
            Assert.AreEqual(expected: 3, actual: m.AcceptedInWindow);
            Assert.AreEqual(expected: 7, actual: m.TotalRejected);
        }

        [Test]
        public async Task RateLimiterMetrics_InGameLlmChatService_TracksRejections()
        {
            // Create a service with max 2 requests per 60s window
            StubLlmClient stubLlm = new(response: "pong");
            StubSystemPromptProvider stubPrompts = new();
            InGameLlmChatService service = new(llm: stubLlm, systemPrompts: stubPrompts, maxMessages: 24,
                maxRequestsPerWindow: 2, rateLimitWindowSeconds: 60);

            // First two should succeed (rate limiter accepts)
            LlmCompletionResult r1 = await service.SendPlayerMessageAsync(message: "msg1");
            LlmCompletionResult r2 = await service.SendPlayerMessageAsync(message: "msg2");

            // Third should be rate-limited
            LlmCompletionResult r3 = await service.SendPlayerMessageAsync(message: "msg3");
            Assert.IsFalse(condition: r3.Ok, message: "Third request should be rate-limited");
            Assert.That(actual: r3.Error, expression: Does.Contain(expected: "rate_limited"));

            // Check metrics
            RateLimiterMetrics metrics = service.GetRateLimiterMetrics();
            Assert.AreEqual(expected: 2, actual: metrics.MaxRequestsPerWindow);
            Assert.AreEqual(expected: 60, actual: metrics.WindowSeconds);
            Assert.AreEqual(expected: 2, actual: metrics.AcceptedInWindow);
            Assert.AreEqual(expected: 1, actual: metrics.TotalRejected, message: "Should have 1 rejection");
        }

        // ==================== Helpers for rate limiter tests ====================

        private sealed class StubLlmClient : ILlmClient
        {
            private readonly string _response;

            public StubLlmClient(string response)
            {
                _response = response;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _response });
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                throw new NotImplementedException();
            }
        }

        private sealed class StubSystemPromptProvider : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "Test system prompt";
                return true;
            }
        }

        // ==================== FallbackLlmClientDecorator (v2.3.0) ====================

        [Test]
        public async Task Fallback_PrimarySucceeds_SecondaryNotCalled()
        {
            StubLlmClient primary = new(response: "primary-ok");
            CountingLlmClient secondary = new(response: "secondary-ok");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            LlmCompletionResult result =
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" });
            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "primary-ok", actual: result.Content);
            Assert.AreEqual(expected: 0, actual: secondary.CallCount,
                message: "Secondary should not be called when primary succeeds");
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_PrimaryFails_SecondaryIsCalled()
        {
            FailingLlmClient primary = new();
            StubLlmClient secondary = new(response: "secondary-ok");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            LlmCompletionResult result =
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" });
            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "secondary-ok", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_PrimaryReturnsRetryableError_SecondaryIsCalled()
        {
            ErrorResultLlmClient primary = new(code: LlmErrorCode.BackendUnavailable);
            StubLlmClient secondary = new(response: "fallback-success");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            LlmCompletionResult result =
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" });
            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "fallback-success", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_PrimaryReturnsRetryableErrorAfterToolExecution_SecondaryNotCalled()
        {
            ErrorResultLlmClient primary = new(code: LlmErrorCode.BackendUnavailable, withExecutedToolCall: true);
            CountingLlmClient secondary = new(response: "secondary");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            LlmCompletionResult result =
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
            Assert.AreEqual(expected: 0, actual: secondary.CallCount);
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_PrimaryReturnsNonRetryableError_SecondaryNotCalled()
        {
            ErrorResultLlmClient primary = new(code: LlmErrorCode.InvalidRequest);
            CountingLlmClient secondary = new(response: "secondary");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            LlmCompletionResult result =
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount,
                message: "Non-retryable errors should not trigger fallback.");
            Assert.AreEqual(expected: 0, actual: secondary.CallCount,
                message: "Secondary must not be called for non-retryable error.");
        }

        [Test]
        public async Task Fallback_PrimaryStreamingCompletesWithoutChunks_SecondaryStreamingIsCalled()
        {
            EmptyStreamingLlmClient primary = new();
            StreamingCountingLlmClient secondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in fallback.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "test" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: fallback.FallbackCount);
            Assert.AreEqual(expected: 1, actual: secondary.StreamingCallCount);
            Assert.AreEqual(expected: 2, actual: chunks.Count);
            Assert.AreEqual(expected: "secondary-stream", actual: chunks[index: 0].Text);
            Assert.IsTrue(condition: chunks[index: 1].IsDone);
        }

        [Test]
        public async Task Fallback_PrimaryStreamingThrows_SecondaryStreamingIsCalled()
        {
            ThrowingStreamingLlmClient primary = new();
            StreamingCountingLlmClient secondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in fallback.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "test" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: fallback.FallbackCount);
            Assert.AreEqual(expected: 1, actual: secondary.StreamingCallCount);
            Assert.AreEqual(expected: 2, actual: chunks.Count);
            Assert.AreEqual(expected: "secondary-stream", actual: chunks[index: 0].Text);
            Assert.IsTrue(condition: chunks[index: 1].IsDone);
        }

        [Test]
        public async Task Fallback_PrimaryStreamingNonRetryableErrorChunk_IsNotFallbacked()
        {
            ErrorStreamingLlmClient primary = new(code: LlmErrorCode.InvalidRequest);
            StreamingCountingLlmClient secondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in fallback.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "test" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
            Assert.AreEqual(expected: 0, actual: secondary.StreamingCallCount);
            Assert.AreEqual(expected: 1, actual: chunks.Count,
                message: "Primary non-retryable error chunk should be preserved.");
            Assert.AreEqual(expected: "primary-error", actual: chunks[index: 0].Error);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: chunks[index: 0].ErrorCode);
            Assert.IsFalse(condition: chunks[index: 0].IsDone);
        }

        [Test]
        public async Task Fallback_Cancellation_DoesNotFallback()
        {
            CancellationTokenSource cts = new();
            cts.Cancel();

            // FailingLlmClient checks ct.ThrowIfCancellationRequested() first
            FailingLlmClient primary = new();
            CountingLlmClient secondary = new(response: "secondary");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            try
            {
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" },
                    cancellationToken: cts.Token);
                Assert.Fail(message: "expected OperationCanceledException");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 0, actual: secondary.CallCount,
                message: "Secondary should not be called on cancellation");
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_MultipleFails_CounterIncrements()
        {
            FailingLlmClient primary = new();
            StubLlmClient secondary = new(response: "ok");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "a" });
            await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "b" });
            await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "c" });

            Assert.AreEqual(expected: 3, actual: fallback.FallbackCount);
        }

        // ==================== FallbackLlmClientDecorator: commit-aware streaming fallback (F-09) ====================

        [Test]
        public async Task Fallback_ControlChunkThenInternalTimeout_FallsBackToSecondary()
        {
            ControlThenTimeoutStreamingLlmClient primary = new();
            StreamingCountingLlmClient secondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in fallback.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "test" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: primary.StreamingCallCount);
            Assert.AreEqual(expected: 1, actual: fallback.FallbackCount,
                message: "An internal timeout before any visible content must still fall back");
            Assert.AreEqual(expected: 1, actual: secondary.StreamingCallCount);

            // First chunk is primary's benign control chunk (no visible text), then the full secondary stream.
            Assert.AreEqual(expected: 3, actual: chunks.Count);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunks[index: 0].Text),
                message: "Control chunk carries no visible text");
            Assert.AreEqual(expected: "secondary-stream", actual: chunks[index: 1].Text);
            Assert.IsTrue(condition: chunks[index: 2].IsDone);
        }

        [Test]
        public async Task Fallback_FirstTextChunkThenTimeout_DoesNotFallback_NoDoubleExecution()
        {
            TextThenTimeoutStreamingLlmClient primary = new();
            StreamingCountingLlmClient secondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            List<LlmStreamChunk> chunks = new();
            try
            {
                await foreach (LlmStreamChunk chunk in fallback.CompleteStreamingAsync(
                                   request: new LlmCompletionRequest { AgentRoleId = "test" }))
                    chunks.Add(item: chunk);

                Assert.Fail(message: "Expected the internal timeout to propagate once content was already committed");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 1, actual: chunks.Count,
                message: "Only the already-committed text chunk should have been yielded");
            Assert.AreEqual(expected: "primary-text", actual: chunks[index: 0].Text);
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount,
                message: "Must not fall back once content was already committed");
            Assert.AreEqual(expected: 0, actual: secondary.StreamingCallCount,
                message: "Secondary must not run - it would duplicate already-streamed content");
        }

        [Test]
        public async Task Fallback_StreamingCallerCancelled_DoesNotFallback()
        {
            CancellationTokenSource cts = new();
            cts.Cancel();

            StreamingCountingLlmClient primary = new(text: "primary-text");
            StreamingCountingLlmClient secondary = new(text: "secondary-text");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            try
            {
                await foreach (LlmStreamChunk chunk in fallback.CompleteStreamingAsync(
                                   request: new LlmCompletionRequest { AgentRoleId = "test" },
                                   cancellationToken: cts.Token))
                {
                }

                Assert.Fail(message: "expected OperationCanceledException");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 0, actual: secondary.StreamingCallCount,
                message: "Secondary must not run on caller cancellation");
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_RetryableResultAfterCallerCancelled_DoesNotStartSecondary()
        {
            using CancellationTokenSource cts = new();
            cts.Cancel();

            // The primary ignores the token and reports its failure as a result - the shape a transport that
            // swallows cancellation produces.
            ErrorResultLlmClient primary = new(code: LlmErrorCode.Timeout);
            CountingLlmClient secondary = new(response: "secondary");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            LlmCompletionResult result =
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" },
                    cancellationToken: cts.Token);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: 0, actual: secondary.CallCount,
                message: "Nobody is waiting for the secondary's answer.");
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_PrimaryStreamSwallowsCallerCancellation_DoesNotStartSecondary()
        {
            using CancellationTokenSource cts = new();
            cts.Cancel();

            EmptyStreamingLlmClient primary = new();
            StreamingCountingLlmClient secondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);

            try
            {
                await foreach (LlmStreamChunk _ in fallback.CompleteStreamingAsync(
                                   request: new LlmCompletionRequest { AgentRoleId = "test" },
                                   cancellationToken: cts.Token))
                {
                }

                Assert.Fail(message: "expected OperationCanceledException");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 0, actual: secondary.StreamingCallCount,
                message:
                "An empty primary stream after the caller cancelled is the cancellation, not a failed primary.");
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);
        }

        [Test]
        public async Task Fallback_PrimaryThrowsNonCancellationAfterCallerCancelled_SurfacesCancellation()
        {
            using CancellationTokenSource cts = new();
            cts.Cancel();

            // Both primaries throw a provider fault regardless of the token - the fallout a transport reports
            // while the caller is cancelling.
            CountingLlmClient secondary = new(response: "secondary");
            FallbackLlmClientDecorator fallback = new(primary: new FaultOnCompleteLlmClient(), secondary: secondary);

            OperationCanceledException caught = null;
            try
            {
                await fallback.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "test" },
                    cancellationToken: cts.Token);
            }
            catch (OperationCanceledException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "A failure after the caller cancelled must surface as the cancellation.");
            Assert.IsInstanceOf<LlmClientException>(actual: caught.InnerException,
                message: "The primary's fault stays attached.");
            Assert.AreEqual(expected: 0, actual: secondary.CallCount);
            Assert.AreEqual(expected: 0, actual: fallback.FallbackCount);

            StreamingCountingLlmClient streamingSecondary = new(text: "secondary-stream");
            FallbackLlmClientDecorator streamingFallback =
                new(primary: new ThrowingStreamingLlmClient(), secondary: streamingSecondary);
            caught = null;
            try
            {
                await foreach (LlmStreamChunk _ in streamingFallback.CompleteStreamingAsync(
                                   request: new LlmCompletionRequest { AgentRoleId = "test" },
                                   cancellationToken: cts.Token))
                {
                }
            }
            catch (OperationCanceledException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught, message: "The streaming path follows the same rule.");
            Assert.AreEqual(expected: 0, actual: streamingSecondary.StreamingCallCount);
            Assert.AreEqual(expected: 0, actual: streamingFallback.FallbackCount);
        }

        private sealed class FaultOnCompleteLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                return Task.FromException<LlmCompletionResult>(
                    exception: new LlmClientException(message: "socket disposed",
                        errorCode: LlmErrorCode.ProviderError));
            }
        }

        // Helpers for fallback tests

        private sealed class CountingLlmClient : ILlmClient
        {
            private readonly string _response;
            public int CallCount { get; private set; }

            public CountingLlmClient(string response)
            {
                _response = response;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                CallCount++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _response });
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                throw new NotImplementedException();
            }
        }

        private sealed class EmptyStreamingLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = "empty" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                await Task.Yield();
                yield break;
            }
        }

        private sealed class StreamingCountingLlmClient : ILlmClient
        {
            private readonly string _text;
            public int StreamingCallCount { get; private set; }

            public StreamingCountingLlmClient(string text)
            {
                _text = text;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _text });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamingCallCount++;
                ct.ThrowIfCancellationRequested();
                yield return new LlmStreamChunk { Text = _text };
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        private sealed class FailingLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                throw new LlmClientException(message: "primary down", errorCode: LlmErrorCode.ProviderError);
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                throw new LlmClientException(message: "primary down", errorCode: LlmErrorCode.ProviderError);
            }
        }

        private sealed class ErrorResultLlmClient : ILlmClient
        {
            private readonly LlmErrorCode _code;
            private readonly bool _withExecutedToolCall;

            public ErrorResultLlmClient(LlmErrorCode code, bool withExecutedToolCall = false)
            {
                _code = code;
                _withExecutedToolCall = withExecutedToolCall;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false,
                    Error = "backend error",
                    ErrorCode = _code,
                    ExecutedToolCalls = _withExecutedToolCall
                        ? new[]
                        {
                            new LlmToolCallTrace(name: "world_tool", success: true, durationMs: 1d, source: "native")
                        }
                        : Array.Empty<LlmToolCallTrace>()
                });
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                throw new NotImplementedException();
            }
        }

        private sealed class ThrowingStreamingLlmClient : ILlmClient
        {
            public int StreamingCallCount { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = "streaming exception" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamingCallCount++;
                await Task.Yield();
                throw new LlmClientException(message: "primary stream fault", errorCode: LlmErrorCode.ProviderError);
#pragma warning disable CS0162
                yield return default;
#pragma warning restore CS0162
            }
        }

        /// <summary>Yields one benign control chunk (no visible text) then simulates an internal
        /// provider/transport timeout, mirroring MeaiLlmClient's tool-buffering hint chunk followed by a
        /// transport-level timeout with the caller's token uncancelled.</summary>
        private sealed class ControlThenTimeoutStreamingLlmClient : ILlmClient
        {
            public int StreamingCallCount { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = "n/a" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamingCallCount++;
                yield return new LlmStreamChunk(); // control/hint chunk: no text, no tool call, not done
                await Task.Yield();
                throw new LlmOperationTimeoutException(); // internal timeout; caller ct is NOT cancelled
#pragma warning disable CS0162
                yield return default;
#pragma warning restore CS0162
            }
        }

        /// <summary>Yields a real visible text chunk (committing the stream) then simulates an internal
        /// timeout. The decorator must not fall back after this point.</summary>
        private sealed class TextThenTimeoutStreamingLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "primary-text" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                yield return new LlmStreamChunk { Text = "primary-text" };
                await Task.Yield();
                throw new LlmOperationTimeoutException(); // internal timeout after commitment; must propagate
#pragma warning disable CS0162
                yield return default;
#pragma warning restore CS0162
            }
        }

        private sealed class ErrorStreamingLlmClient : ILlmClient
        {
            private readonly LlmErrorCode _code;
            public int StreamingCallCount { get; private set; }

            public ErrorStreamingLlmClient(LlmErrorCode code)
            {
                _code = code;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                    { Ok = false, Error = "primary async error", ErrorCode = _code });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamingCallCount++;
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return new LlmStreamChunk
                {
                    Text = string.Empty,
                    Error = "primary-error",
                    ErrorCode = _code
                };
            }
        }

        // ==================== Retry Backoff Jitter (v3.x) ====================

        [Test]
        public void BackoffJitter_DelayWithinBaseBounds()
        {
            Random random = new(Seed: 12345);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                int baseDelay = LoggingLlmClientDecorator.ComputeBackoffBase(attempt: attempt);
                for (int i = 0; i < 200; i++)
                {
                    int delay = LoggingLlmClientDecorator.ComputeBackoffDelay(attempt: attempt, random: random);
                    Assert.That(actual: delay, expression: Is.GreaterThanOrEqualTo(expected: 0),
                        message: $"attempt={attempt}: jittered delay must be >= 0");
                    Assert.That(actual: delay, expression: Is.LessThanOrEqualTo(expected: baseDelay),
                        message: $"attempt={attempt}: jittered delay must be <= base ({baseDelay}s)");
                }
            }
        }

        [Test]
        public void BackoffJitter_BaseGrowsMonotonicallyAndIsCapped()
        {
            int previous = 0;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                int baseDelay = LoggingLlmClientDecorator.ComputeBackoffBase(attempt: attempt);
                Assert.That(actual: baseDelay, expression: Is.GreaterThanOrEqualTo(expected: previous),
                    message: $"Base delay must grow monotonically (attempt {attempt})");
                Assert.That(actual: baseDelay, expression: Is.LessThanOrEqualTo(expected: 30),
                    message: "Base delay must respect the 30s cap");
                previous = baseDelay;
            }

            Assert.AreEqual(expected: 2, actual: LoggingLlmClientDecorator.ComputeBackoffBase(attempt: 0));
            Assert.AreEqual(expected: 4, actual: LoggingLlmClientDecorator.ComputeBackoffBase(attempt: 1));
            Assert.AreEqual(expected: 30, actual: LoggingLlmClientDecorator.ComputeBackoffBase(attempt: 10),
                message: "Large attempts hit the cap");
        }

        [Test]
        public void BackoffJitter_NullRandom_ReturnsDeterministicBase()
        {
            for (int attempt = 0; attempt < 6; attempt++)
                Assert.AreEqual(
                    expected: LoggingLlmClientDecorator.ComputeBackoffBase(attempt: attempt),
                    actual: LoggingLlmClientDecorator.ComputeBackoffDelay(attempt: attempt, random: null));
        }

        // ==================== Tool Name Repair Counter (v3.x) ====================

        private sealed class StubLlmTool : ILlmTool
        {
            public StubLlmTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "stub tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;
        }

        [Test]
        public void ToolNameRepair_CasingRepair_IncrementsCounter()
        {
            ToolExecutionPolicy.ResetToolNameRepairCount();
            ResilienceSettings settings = new();
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { new StubLlmTool(name: "craft_item") },
                allowDuplicateToolCalls: true, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.FunctionCallContent repaired =
                policy.TryRepairToolName(fc: new MEAI.FunctionCallContent(callId: "c1", name: "Craft_Item"));

            Assert.IsNotNull(anObject: repaired);
            Assert.AreEqual(expected: "craft_item", actual: repaired.Name);
            Assert.AreEqual(expected: 1, actual: ToolExecutionPolicy.ToolNameRepairCount,
                message: "Repair should increment counter");

            policy.TryRepairToolName(fc: new MEAI.FunctionCallContent(callId: "c2", name: "CRAFT_ITEM"));
            Assert.AreEqual(expected: 2, actual: ToolExecutionPolicy.ToolNameRepairCount,
                message: "Each repair increments counter");

            ToolExecutionPolicy.ResetToolNameRepairCount();
            Assert.AreEqual(expected: 0, actual: ToolExecutionPolicy.ToolNameRepairCount,
                message: "Reset should zero the counter");
        }

        [Test]
        public void ToolNameRepair_ExactOrUnknownName_DoesNotIncrementCounter()
        {
            ToolExecutionPolicy.ResetToolNameRepairCount();
            ResilienceSettings settings = new();
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: new List<ILlmTool> { new StubLlmTool(name: "craft_item") },
                allowDuplicateToolCalls: true, roleId: "test", maxConsecutiveErrors: 3);

            // Exact match: no repair needed
            MEAI.FunctionCallContent exact =
                policy.TryRepairToolName(fc: new MEAI.FunctionCallContent(callId: "c1", name: "craft_item"));
            Assert.IsNotNull(anObject: exact);
            Assert.AreEqual(expected: 0, actual: ToolExecutionPolicy.ToolNameRepairCount);

            // Genuinely unknown: no repair possible
            MEAI.FunctionCallContent unknown =
                policy.TryRepairToolName(fc: new MEAI.FunctionCallContent(callId: "c2", name: "no_such_tool"));
            Assert.IsNull(anObject: unknown);
            Assert.AreEqual(expected: 0, actual: ToolExecutionPolicy.ToolNameRepairCount);
        }

        // ==================== Error-Feedback Lifecycle (v3.x) ====================

        private sealed class ScriptedChatClient : MEAI.IChatClient
        {
            private readonly Queue<Func<MEAI.ChatResponse>> _script;

            public ScriptedChatClient(params Func<MEAI.ChatResponse>[] script)
            {
                _script = new Queue<Func<MEAI.ChatResponse>>(collection: script);
            }

            /// <summary>Snapshot of the message list observed on each inner call.</summary>
            public List<List<MEAI.ChatMessage>> ObservedMessages { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                ObservedMessages.Add(item: new List<MEAI.ChatMessage>(collection: messages));
                return Task.FromResult(result: _script.Dequeue()());
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotImplementedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private static MEAI.ChatResponse AssistantToolCallResponse(string callId, string toolName)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionCallContent(callId: callId, name: toolName) }));
        }

        private static void AssertToolCallPairingValid(List<MEAI.ChatMessage> messages)
        {
            for (int i = 0; i < messages.Count; i++)
            {
                bool hasCall = false;
                foreach (object c in messages[index: i].Contents)
                    if (c is MEAI.FunctionCallContent)
                        hasCall = true;

                if (hasCall)
                {
                    Assert.That(actual: i + 1, expression: Is.LessThan(expected: messages.Count),
                        message: "Assistant tool-call message must be followed by a Tool result message");
                    Assert.AreEqual(expected: MEAI.ChatRole.Tool, actual: messages[index: i + 1].Role,
                        message: "Assistant tool-call message must be immediately followed by a Tool message");
                }

                if (messages[index: i].Role == MEAI.ChatRole.Tool)
                {
                    Assert.That(actual: i, expression: Is.GreaterThan(expected: 0));
                    bool prevHasCall = false;
                    foreach (object c in messages[index: i - 1].Contents)
                        if (c is MEAI.FunctionCallContent)
                            prevHasCall = true;

                    Assert.IsTrue(condition: prevHasCall,
                        message: "Tool result message must be preceded by an assistant tool-call message");
                }
            }
        }

        [Test]
        public async Task ErrorFeedback_RetainedAfterSuccessfulRetry_HistoryStaysPaired()
        {
            ResilienceSettings settings = new();
            // fail_tool returns a structured failure; ok_tool succeeds.
            Func<string> failFunc = () => "{\"success\":false,\"error\":\"boom\"}";
            Func<string> okFunc = () => "ok";
            MEAI.ChatOptions opts = MakeChatOptions(("fail_tool", failFunc), ("ok_tool", okFunc));

            ScriptedChatClient inner = new(
                () => AssistantToolCallResponse(callId: "call_fail_1", toolName: "fail_tool"),
                () => AssistantToolCallResponse(callId: "call_ok_1", toolName: "ok_tool"),
                () => new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    content: "done")));

            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance, settings: settings,
                allowDuplicateToolCalls: true, tools: new List<ILlmTool>(), roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: "hi") },
                options: opts);

            Assert.AreEqual(expected: "done", actual: response.Text);
            Assert.AreEqual(expected: 3, actual: inner.ObservedMessages.Count);

            List<MEAI.ChatMessage> duringRetry = inner.ObservedMessages[index: 1];
            List<MEAI.ChatMessage> afterRetry = inner.ObservedMessages[index: 2];
            // WHY: The failed exchange already reached the provider. Removing it would rewrite the cached prefix.
            Assert.AreEqual(
                expected: Newtonsoft.Json.JsonConvert.SerializeObject(value:
                    MeaiOpenAiChatClient.BuildMessagesPayloadForTests(msgs: duringRetry)),
                actual: Newtonsoft.Json.JsonConvert.SerializeObject(value:
                    MeaiOpenAiChatClient.BuildMessagesPayloadForTests(
                        msgs: afterRetry.GetRange(index: 0, count: duringRetry.Count))));

            string[] callIds = { "call_fail_1", "call_ok_1" };
            CollectionAssert.AreEqual(expected: callIds, actual: afterRetry
                .SelectMany(message => message.Contents.OfType<MEAI.FunctionCallContent>()).Select(call => call.CallId));
            CollectionAssert.AreEqual(expected: callIds, actual: afterRetry
                .SelectMany(message => message.Contents.OfType<MEAI.FunctionResultContent>()).Select(result => result.CallId));
            AssertToolCallPairingValid(messages: afterRetry);
        }

        [Test]
        public async Task LoopCompactionFallback_EveryRoundtrip_KeepsPairsCoupled()
        {
            // Each successful tool iteration appends 2 messages (Assistant tool-call + Tool result). Removing one
            // message individually would orphan a Tool result whose Assistant tool_calls turn was dropped, which
            // the provider rejects on the next request. The fallback trim drops whole units only.
            ResilienceSettings settings = new();
            Func<string> okA = () => "a-ok";
            Func<string> okB = () => "b-ok";
            Func<string> okC = () => "c-ok";
            MEAI.ChatOptions opts = MakeChatOptions(("tool_a", okA), ("tool_b", okB), ("tool_c", okC));

            ScriptedChatClient inner = new(
                () => AssistantToolCallResponse(callId: "call_a", toolName: "tool_a"),
                () => AssistantToolCallResponse(callId: "call_b", toolName: "tool_b"),
                () => AssistantToolCallResponse(callId: "call_c", toolName: "tool_c"),
                () => new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    content: "done")));

            // WHY a ten-token window with compaction off: every roundtrip is over the threshold, so the loop's
            // fallback trims before each request; the pairing must survive every one of them.
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance, settings: settings,
                allowDuplicateToolCalls: true, tools: new List<ILlmTool>(), roleId: "test", maxConsecutiveErrors: 3)
            {
                LoopCompaction = new ToolLoopCompactionOptions
                    { ContextWindowTokens = 10, AutoCompaction = false, ReservedOutputTokens = 1 }
            };

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: "hi") },
                options: opts);

            Assert.AreEqual(expected: "done", actual: response.Text);
            Assert.AreEqual(expected: 4, actual: inner.ObservedMessages.Count);

            // Every request the provider sees must keep tool results paired with their tool_calls turn.
            foreach (List<MEAI.ChatMessage> observed in inner.ObservedMessages)
                AssertToolCallPairingValid(messages: observed);

            // The final request (after the 3rd tool unit was appended and the oldest trimmed) must
            // hold whole units only, never a stray Tool message. tool_a (the oldest unit) is gone.
            List<MEAI.ChatMessage> finalRequest = inner.ObservedMessages[index: 3];
            int finalToolMsgCount = finalRequest.FindAll(m => m.Role == MEAI.ChatRole.Tool).Count;
            int finalAssistantCallCount = finalRequest.FindAll(m =>
                m.Role == MEAI.ChatRole.Assistant && HasFunctionCall(message: m)).Count;
            Assert.AreEqual(expected: finalAssistantCallCount, actual: finalToolMsgCount,
                message: "Each surviving tool result must have a matching assistant tool-call message");
            Assert.IsFalse(
                condition: finalRequest.Exists(m => HasFunctionCall(message: m) && CallName(message: m) == "tool_a"),
                message: "Oldest tool unit (tool_a) should have been trimmed as a whole");
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: finalRequest[index: 0].Role,
                message: "Original user message is preserved");
        }

        /// <summary>The loop's fallback trim: every exchange older than the newest one, from <paramref name="loopStart"/>.</summary>
        private static int TrimToNewest(List<MEAI.ChatMessage> messages, int loopStart)
        {
            int newest = messages.FindLastIndex(m => m.Role == MEAI.ChatRole.Assistant && HasFunctionCall(message: m));
            return ToolLoopCompaction.TrimOldest(messages: messages, loopStart: loopStart,
                keepFrom: Math.Max(val1: loopStart, val2: newest), targetTokens: 0, chatOptions: null,
                estimator: new HeuristicTokenEstimator());
        }

        private static bool HasFunctionCall(MEAI.ChatMessage message)
        {
            foreach (object c in message.Contents)
                if (c is MEAI.FunctionCallContent)
                    return true;

            return false;
        }

        private static string CallName(MEAI.ChatMessage message)
        {
            foreach (object c in message.Contents)
                if (c is MEAI.FunctionCallContent fcc)
                    return fcc.Name;

            return null;
        }

        [Test]
        public void RemoveResolvedErrorFeedback_AlreadyTrimmedEntries_AreSkipped()
        {
            MEAI.ChatMessage user = new(role: MEAI.ChatRole.User, content: "hi");
            MEAI.ChatMessage failedAssistant = new(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionCallContent(callId: "c1", name: "fail_tool") });
            MEAI.ChatMessage failedTool = new(role: MEAI.ChatRole.Tool,
                contents: new List<MEAI.AIContent>
                    { new MEAI.FunctionResultContent(callId: "c1", result: "Error: boom") });

            // failedAssistant was already removed by general history trim; only failedTool remains.
            List<MEAI.ChatMessage> messages = new() { user, failedTool };
            List<MEAI.ChatMessage> pending = new() { failedAssistant, failedTool };

            int removed =
                ToolCallHistoryTrimmer.RemoveResolvedErrorFeedback(messages: messages, feedbackMessages: pending);

            Assert.AreEqual(expected: 1, actual: removed,
                message: "Only the message still present should count as removed");
            Assert.AreEqual(expected: 0, actual: pending.Count, message: "Pending list must be cleared");
            CollectionAssert.AreEqual(expected: new List<MEAI.ChatMessage> { user }, actual: messages);
        }

        // ==================== ToolCallHistoryTrimmer (shared, F1) ====================

        private static MEAI.ChatMessage ToolCallUnitAssistant(string callId, string toolName)
        {
            return new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionCallContent(callId: callId, name: toolName) });
        }

        private static MEAI.ChatMessage ToolCallUnitResult(string callId, string result)
        {
            return new MEAI.ChatMessage(role: MEAI.ChatRole.Tool,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionResultContent(callId: callId, result: result) });
        }

        [Test]
        public void Trimmer_KeepsSystemAndUserMessages_TrimsOldestUnitsFirst()
        {
            MEAI.ChatMessage system = new(role: MEAI.ChatRole.System, content: "sys");
            MEAI.ChatMessage user = new(role: MEAI.ChatRole.User, content: "build a castle");
            List<MEAI.ChatMessage> messages = new()
            {
                system,
                user,
                ToolCallUnitAssistant(callId: "c1", toolName: "tool_a"),
                ToolCallUnitResult(callId: "c1", result: "a-ok"),
                ToolCallUnitAssistant(callId: "c2", toolName: "tool_b"),
                ToolCallUnitResult(callId: "c2", result: "b-ok"),
                ToolCallUnitAssistant(callId: "c3", toolName: "tool_c"),
                ToolCallUnitResult(callId: "c3", result: "c-ok")
            };

            // The fallback drops every exchange older than the newest one, oldest first, whole units only.
            int removed = TrimToNewest(messages: messages, loopStart: 2);

            Assert.AreEqual(expected: 4, actual: removed,
                message: "The two older units (assistant + tool result each) are removed");
            Assert.AreSame(expected: system, actual: messages[index: 0], message: "System message must always be kept");
            Assert.AreSame(expected: user, actual: messages[index: 1],
                message: "Original user message must always be kept");
            Assert.IsFalse(
                condition: messages.Exists(m => HasFunctionCall(message: m) && CallName(message: m) == "tool_a"),
                message: "The oldest tool exchange must be trimmed first");
            Assert.IsTrue(
                condition: messages.Exists(m => HasFunctionCall(message: m) && CallName(message: m) == "tool_c"),
                message: "The newest tool exchange must survive");
        }

        [Test]
        public void Trimmer_NeverOrphansToolResultFromItsAssistantMessage()
        {
            // A unit with MULTIPLE tool results must be removed whole - dropping only the assistant
            // message (or only some results) produces the orphaned-tool-message HTTP 400.
            MEAI.ChatMessage user = new(role: MEAI.ChatRole.User, content: "hi");
            MEAI.ChatMessage multiAssistant = new(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "m1", name: "tool_x"),
                    new MEAI.FunctionCallContent(callId: "m2", name: "tool_x")
                });
            List<MEAI.ChatMessage> messages = new()
            {
                user,
                multiAssistant,
                ToolCallUnitResult(callId: "m1", result: "x1-ok"),
                ToolCallUnitResult(callId: "m2", result: "x2-ok"),
                ToolCallUnitAssistant(callId: "c2", toolName: "tool_y"),
                ToolCallUnitResult(callId: "c2", result: "y-ok")
            };

            // The first unit (assistant + BOTH tool results) must go whole.
            TrimToNewest(messages: messages, loopStart: 1);

            for (int i = 0; i < messages.Count; i++)
                if (messages[index: i].Role == MEAI.ChatRole.Tool)
                {
                    Assert.Greater(arg1: i, arg2: 0);
                    Assert.IsTrue(
                        condition: ToolCallHistoryTrimmer.HasFunctionCallContent(message: messages[index: i - 1]),
                        message: "Every surviving Tool message must directly follow its assistant tool_calls message");
                }

            Assert.IsFalse(condition: messages.Contains(item: multiAssistant),
                message: "The whole oldest unit is removed together");
            Assert.IsTrue(condition: messages.Exists(m =>
                HasFunctionCall(message: m) && CallName(message: m) == "tool_y"));
        }

        [Test]
        public void Trimmer_RequestUnderTheTarget_NoTrimming()
        {
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi"),
                ToolCallUnitAssistant(callId: "c1", toolName: "tool_a"),
                ToolCallUnitResult(callId: "c1", result: "a-ok"),
                ToolCallUnitAssistant(callId: "c2", toolName: "tool_b"),
                ToolCallUnitResult(callId: "c2", result: "b-ok")
            };

            Assert.AreEqual(expected: 0, actual: ToolLoopCompaction.TrimOldest(messages: messages, loopStart: 1,
                    keepFrom: 3, targetTokens: int.MaxValue, chatOptions: null, estimator: new HeuristicTokenEstimator()),
                message: "A request that already fits loses nothing");
            Assert.AreEqual(expected: 5, actual: messages.Count);
        }

        [Test]
        public void Trimmer_UnderCap_NoTrimming()
        {
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi"),
                ToolCallUnitAssistant(callId: "c1", toolName: "tool_a"),
                ToolCallUnitResult(callId: "c1", result: "a-ok")
            };

            Assert.AreEqual(expected: 0, actual: TrimToNewest(messages: messages, loopStart: 1),
                message: "The only exchange is the newest one, and it always stays");
            Assert.AreEqual(expected: 3, actual: messages.Count);
        }

#if UNITY_5_3_OR_NEWER
        [Test]
        public void SettingsAsset_CompactionSetters_OffOnOff()
        {
            CoreAISettingsAsset asset = UnityEngine.ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                Assert.IsTrue(condition: asset.EnableConversationHistorySummarization);
                asset.SetEnableConversationHistorySummarization(value: false);
                asset.SetConversationCompactionFallback(fallback: ConversationCompactionFallback.None);
                asset.SetConversationCompactionRoutingProfileId(profileId: " cheap ");
                asset.SetConversationRolledSummaryMaxTokens(value: -3);
                asset.SetConversationCompactionTriggerRatio(value: 2f);
                asset.SetEnableContextPruning(value: false);
                Assert.IsFalse(condition: asset.EnableConversationHistorySummarization);
                Assert.AreEqual(expected: ConversationCompactionFallback.None, actual: asset.ConversationCompactionFallback);
                Assert.AreEqual(expected: "cheap", actual: asset.ConversationCompactionRoutingProfileId);
                Assert.AreEqual(expected: 0, actual: asset.ConversationRolledSummaryMaxTokens);
                Assert.AreEqual(expected: 1f, actual: asset.ConversationCompactionTriggerRatio);
                Assert.IsFalse(condition: asset.EnableContextPruning);

                asset.SetEnableConversationHistorySummarization(value: true);
                asset.SetConversationCompactionFallback(fallback: ConversationCompactionFallback.DropOldest);
                asset.SetEnableContextPruning(value: true);
                Assert.IsTrue(condition: asset.EnableConversationHistorySummarization);
                Assert.AreEqual(expected: ConversationCompactionFallback.DropOldest,
                    actual: asset.ConversationCompactionFallback);
                Assert.IsTrue(condition: asset.EnableContextPruning);

                asset.SetEnableConversationHistorySummarization(value: false);
                Assert.IsFalse(condition: asset.EnableConversationHistorySummarization);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: asset);
            }
        }

        [Test]
        public void SettingsAsset_TraceReasoningMaxChars_OffOnOff()
        {
            CoreAISettingsAsset asset = UnityEngine.ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                Assert.AreEqual(expected: ICoreAISettings.DefaultTraceReasoningMaxChars,
                    actual: asset.TraceReasoningMaxChars);
                asset.SetTraceReasoningMaxChars(value: 0);
                Assert.AreEqual(expected: 0, actual: asset.TraceReasoningMaxChars);
                asset.SetTraceReasoningMaxChars(value: 600);
                Assert.AreEqual(expected: 600, actual: asset.TraceReasoningMaxChars);
                asset.SetTraceReasoningMaxChars(value: -1);
                Assert.AreEqual(expected: 0, actual: asset.TraceReasoningMaxChars);
                Assert.AreEqual(expected: 0, actual: CoreAISettingsOptions.From(source: asset).TraceReasoningMaxChars);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: asset);
            }
        }
#endif

        // ==================== Cumulative usage in the non-streaming loop (F5) ====================

        private static MEAI.ChatResponse WithUsage(MEAI.ChatResponse response, int input, int output)
        {
            response.Usage = new MEAI.UsageDetails
            {
                InputTokenCount = input,
                OutputTokenCount = output,
                TotalTokenCount = input + output
            };
            return response;
        }

        [Test]
        public async Task GetResponseAsync_MultiRoundtrip_ReturnsSummedUsage()
        {
            ResilienceSettings settings = new();
            Func<string> okFunc = () => "ok";
            MEAI.ChatOptions opts = MakeChatOptions(("ok_tool", okFunc));

            // Two tool roundtrips + a final text turn, each reporting its own usage: the returned
            // response must carry the SUM (30/12/42), not just the last roundtrip's (10/2/12).
            ScriptedChatClient inner = new(
                () => WithUsage(response: AssistantToolCallResponse(callId: "call_1", toolName: "ok_tool"), input: 10,
                    output: 4),
                () => WithUsage(response: AssistantToolCallResponse(callId: "call_2", toolName: "ok_tool"), input: 10,
                    output: 6),
                () => WithUsage(
                    response: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "done")),
                    input: 10, output: 2));

            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance, settings: settings,
                allowDuplicateToolCalls: true, tools: new List<ILlmTool>(), roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: "hi") },
                options: opts);

            Assert.AreEqual(expected: "done", actual: response.Text);
            Assert.IsNotNull(anObject: response.Usage, message: "The terminal response must carry usage");
            Assert.AreEqual(expected: 30, actual: (int)(response.Usage.InputTokenCount ?? 0),
                message: "Input tokens must be summed");
            Assert.AreEqual(expected: 12, actual: (int)(response.Usage.OutputTokenCount ?? 0),
                message: "Output tokens must be summed");
            Assert.AreEqual(expected: 42, actual: (int)(response.Usage.TotalTokenCount ?? 0),
                message: "Total tokens must be summed");
        }

        [Test]
        public async Task GetResponseAsync_SomeRoundtripsWithoutUsage_SumsWhatWasReported()
        {
            ResilienceSettings settings = new();
            Func<string> okFunc = () => "ok";
            MEAI.ChatOptions opts = MakeChatOptions(("ok_tool", okFunc));

            ScriptedChatClient inner = new(
                () => AssistantToolCallResponse(callId: "call_1", toolName: "ok_tool"), // provider omitted usage
                () => WithUsage(
                    response: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "done")),
                    input: 7, output: 3));

            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance, settings: settings,
                allowDuplicateToolCalls: true, tools: new List<ILlmTool>(), roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: "hi") },
                options: opts);

            Assert.AreEqual(expected: "done", actual: response.Text);
            Assert.IsNotNull(anObject: response.Usage);
            Assert.AreEqual(expected: 7, actual: (int)(response.Usage.InputTokenCount ?? 0));
            Assert.AreEqual(expected: 3, actual: (int)(response.Usage.OutputTokenCount ?? 0));
        }
    }
}
#endif
