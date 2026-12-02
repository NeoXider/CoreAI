using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CoreAiChatService"/> streaming selection,
    /// smart-send behavior, fake-orchestrator send paths, and persisted chat formatting.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatServiceEditModeTests
    {
        /// <summary>
        /// Upper bound on real time a virtual-clock test waits for an async hop to land; only a hang guard,
        /// never a timing assertion.
        /// </summary>
        private const float HangGuardSeconds = 15f;

        [SetUp]
        public void SetUp()
        {
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = null;
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = null;
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
        }

        // ===================== Persisted chat (session restore for UI) =====================

        [Test]
        public void TryGetPersistedChatHistory_NoStore_ReturnsFalse()
        {
            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"), memoryStore: null);

            bool ok = service.TryGetPersistedChatHistory(roleId: "SmartChat", messages: out ChatMessage[] msgs,
                maxMessages: 0);

            Assert.IsFalse(condition: ok);
            Assert.IsNotNull(anObject: msgs);
            Assert.AreEqual(expected: 0, actual: msgs.Length);
        }

        [Test]
        public void TryGetPersistedChatHistory_EmptyHistory_ReturnsFalse()
        {
            ListBackedChatHistoryStore store = new();
            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"), memoryStore: store);

            Assert.IsFalse(condition: service.TryGetPersistedChatHistory(roleId: "SmartChat",
                messages: out ChatMessage[] msgs, maxMessages: 0));
        }

        [Test]
        public void TryGetPersistedChatHistory_ReturnsTailWhenMaxMessagesSet()
        {
            ListBackedChatHistoryStore store = new();
            const string role = "SmartChat";
            for (int i = 0; i < 5; i++)
                store.AppendChatMessage(roleId: role, role: i % 2 == 0 ? "user" : "assistant", content: $"m{i}",
                    persistToDisk: false);

            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"), memoryStore: store);

            Assert.IsTrue(condition: service.TryGetPersistedChatHistory(roleId: role, messages: out ChatMessage[] msgs,
                maxMessages: 2));
            Assert.AreEqual(expected: 2, actual: msgs.Length);
            Assert.AreEqual(expected: "m3", actual: msgs[0].Content);
            Assert.AreEqual(expected: "m4", actual: msgs[1].Content);
        }

        [Test]
        public void PersistedChat_UiFormattingRoundTrip_MatchesCoreAiChatPanelRules()
        {
            ListBackedChatHistoryStore store = new();
            const string role = "SmartChat";
            string userComposer =
                "{\"telemetry\":{},\"hint\":\"stored user line\",\"ai_task_source\":\"Chat\"}";
            store.AppendChatMessage(roleId: role, role: "user", content: userComposer, persistToDisk: false);
            store.AppendChatMessage(roleId: role, role: "assistant", content: "visible reply", persistToDisk: false);

            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"), memoryStore: store);
            Assert.IsTrue(condition: service.TryGetPersistedChatHistory(roleId: role, messages: out ChatMessage[] msgs,
                maxMessages: 0));
            Assert.AreEqual(expected: 2, actual: msgs.Length);

            string userLine = CoreAiChatPanel.FormatPersistedMessageForUi(content: msgs[0].Content, isUser: true);
            string assistantLine = CoreAiChatPanel.FormatPersistedMessageForUi(content: msgs[1].Content, isUser: false);

            Assert.AreEqual(expected: "stored user line", actual: userLine);
            Assert.AreEqual(expected: "visible reply", actual: assistantLine);
        }

        // ===================== IsStreamingEnabled — fallbacks =====================

        [Test]
        public void IsStreamingEnabled_NoPolicyNoSettings_FallsBackToStaticDefault()
        {
            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"));

            // Default CoreAISettings.EnableStreaming = true
            Assert.IsTrue(condition: service.IsStreamingEnabled(roleId: "AnyRole", uiOverride: true));

            CoreAISettings.EnableStreaming = false;
            Assert.IsFalse(condition: service.IsStreamingEnabled(roleId: "AnyRole", uiOverride: true));
        }

        [Test]
        public void IsStreamingEnabled_WithSettingsOnly_UsesSettingsFlag()
        {
            StubSettings settings = new() { EnableStreaming = false };
            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"),
                memoryPolicy: null,
                settings: settings);

            Assert.IsFalse(condition: service.IsStreamingEnabled(roleId: "AnyRole", uiOverride: true));

            settings.EnableStreaming = true;
            Assert.IsTrue(condition: service.IsStreamingEnabled(roleId: "AnyRole", uiOverride: true));
        }

        [Test]
        public void IsStreamingEnabled_PerRoleOverride_WinsOverSettings()
        {
            StubSettings settings = new() { EnableStreaming = false };
            AgentMemoryPolicy policy = new();
            policy.SetStreamingEnabled(roleId: "FastRole", enabled: true);

            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"),
                memoryPolicy: policy,
                settings: settings);

            Assert.IsTrue(condition: service.IsStreamingEnabled(roleId: "FastRole", uiOverride: true),
                message: "per-role override wins");
            Assert.IsFalse(condition: service.IsStreamingEnabled(roleId: "OtherRole", uiOverride: true),
                message: "other roles → global");
        }

        // ===================== IsStreamingEnabled — UI layer =====================

        [Test]
        public void IsStreamingEnabled_UiFallbackFalse_ForcesOff()
        {
            StubSettings settings = new() { EnableStreaming = true };
            AgentMemoryPolicy policy = new();
            policy.SetStreamingEnabled(roleId: "Role", enabled: true);

            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"),
                memoryPolicy: policy,
                settings: settings);

            // The UI layer turned streaming off, so nothing else gets a say.
            Assert.IsFalse(condition: service.IsStreamingEnabled(roleId: "Role", uiOverride: false));
        }

        [Test]
        public void IsStreamingEnabled_UiOverrideFalse_ForcesOff()
        {
            StubSettings settings = new() { EnableStreaming = true };
            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"),
                memoryPolicy: null,
                settings: settings);

            // The bool? overload: false forces off; true and null both mean "decide as usual".
            Assert.IsFalse(condition: service.IsStreamingEnabled(roleId: "Role", uiOverride: (bool?)false));
            Assert.IsTrue(condition: service.IsStreamingEnabled(roleId: "Role", uiOverride: (bool?)true));
            Assert.IsTrue(condition: service.IsStreamingEnabled(roleId: "Role", uiOverride: (bool?)null));
        }

        // ===================== SendMessage — happy path =====================

        [Test]
        public async Task SendMessageAsync_NonStreaming_ReturnsContent()
        {
            FakeAiOrchestrator orchestrator = new(content: "Hello, world!");
            CoreAiChatService service = new(orchestrator: orchestrator);

            string response = await service.SendMessageAsync(userText: "hi", roleId: "TestRole");

            Assert.AreEqual(expected: "Hello, world!", actual: response);
            Assert.AreEqual(expected: 1, actual: orchestrator.CompleteCallCount);
            Assert.AreEqual(expected: 0, actual: orchestrator.StreamingCallCount);
        }

        [Test]
        public async Task SendMessageAsync_Error_PropagatesException()
        {
            // v1.5.1: CoreAiChatService no longer swallows exceptions.
            // Errors propagate to the caller (CoreAiChatPanel), which displays them.
            FakeAiOrchestrator orchestrator = new(content: null, errorMessage: "connection refused");
            CoreAiChatService service = new(orchestrator: orchestrator);

            Exception ex = null;
            try
            {
                await service.SendMessageAsync(userText: "hi", roleId: "TestRole");
            }
            catch (Exception e)
            {
                ex = e;
            }

            Assert.NotNull(anObject: ex, message: "expected Exception");
            Assert.AreEqual(expected: "connection refused", actual: ex.Message);
        }

        [Test]
        public async Task SendMessageStreamingAsync_YieldsChunks_InOrder()
        {
            FakeAiOrchestrator orchestrator = new(streamChunks: new[] { "Hel", "lo", " world" });
            CoreAiChatService service = new(orchestrator: orchestrator);

            List<string> visible = new();
            await foreach (LlmStreamChunk chunk in
                           service.SendMessageStreamingAsync(userText: "hi", roleId: "TestRole"))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    visible.Add(item: chunk.Text);

            CollectionAssert.AreEqual(expected: new[] { "Hel", "lo", " world" }, actual: visible);
            Assert.AreEqual(expected: 1, actual: orchestrator.StreamingCallCount);
        }

        // ===================== SendMessageSmartAsync — auto selection =====================

        [Test]
        public async Task SendSmart_StreamingEnabled_UsesStreamingPath()
        {
            FakeAiOrchestrator orchestrator = new(streamChunks: new[] { "A", "B", "C" });
            StubSettings settings = new() { EnableStreaming = true };
            CoreAiChatService service = new(orchestrator: orchestrator,
                memoryPolicy: null,
                settings: settings);

            List<string> chunks = new();
            string full = await service.SendMessageSmartAsync(
                userText: "hi", roleId: "Role",
                c =>
                {
                    if (!string.IsNullOrEmpty(value: c.Text)) chunks.Add(item: c.Text);
                });

            Assert.AreEqual(expected: "ABC", actual: full);
            CollectionAssert.AreEqual(expected: new[] { "A", "B", "C" }, actual: chunks);
            Assert.AreEqual(expected: 1, actual: orchestrator.StreamingCallCount);
            Assert.AreEqual(expected: 0, actual: orchestrator.CompleteCallCount);
        }

        [Test]
        public async Task SendSmart_StreamingDisabled_UsesNonStreamingPath()
        {
            FakeAiOrchestrator orchestrator = new(content: "Full response text");
            StubSettings settings = new() { EnableStreaming = false };
            CoreAiChatService service = new(orchestrator: orchestrator,
                memoryPolicy: null,
                settings: settings);

            List<string> chunks = new();
            string full = await service.SendMessageSmartAsync(
                userText: "hi", roleId: "Role",
                c =>
                {
                    if (!string.IsNullOrEmpty(value: c.Text)) chunks.Add(item: c.Text);
                });

            Assert.AreEqual(expected: "Full response text", actual: full);
            Assert.AreEqual(expected: 1, actual: orchestrator.CompleteCallCount);
            Assert.AreEqual(expected: 0, actual: orchestrator.StreamingCallCount);

            // onChunk fires on the non-streaming path too: one chunk carrying the whole text, then the final.
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(expected: "Full response text", actual: chunks[index: 0]);
        }

        [Test]
        public async Task SendSmart_UiOverrideFalse_ForcesNonStreaming()
        {
            FakeAiOrchestrator orchestrator = new(content: "Non-streaming answer");
            StubSettings settings = new() { EnableStreaming = true };
            CoreAiChatService service = new(orchestrator: orchestrator,
                memoryPolicy: null,
                settings: settings);

            string full = await service.SendMessageSmartAsync(
                userText: "hi", roleId: "Role",
                onChunk: null,
                uiStreamingOverride: false);

            Assert.AreEqual(expected: "Non-streaming answer", actual: full);
            Assert.AreEqual(expected: 1, actual: orchestrator.CompleteCallCount);
            Assert.AreEqual(expected: 0, actual: orchestrator.StreamingCallCount);
        }

        // ===================== Control API =====================

        [Test]
        public void ClearHistory_ClearsMemoryStore()
        {
            FakeMemoryStore store = new();
            CoreAiChatService service = new(orchestrator: new FakeAiOrchestrator(content: "ok"), memoryStore: store);

            service.ClearHistory(roleId: "Role123");

            Assert.AreEqual(expected: "Role123", actual: store.ClearedRole);
        }

        [Test]
        public void StopAgent_LegacyOrchestrator_DoesNotInvokeGlobalScopeCancellation()
        {
            FakeAiOrchestrator orchestrator = new(content: "ok");
            CoreAiChatService service = new(orchestrator: orchestrator);

            Assert.DoesNotThrow(() => service.StopAgent(roleId: "Role"));
            Assert.IsNull(anObject: orchestrator.CancelledScope,
                message: "A user stop must not turn an unsupported actor cancellation into global cancellation.");
        }

        [Test]
        public async Task AgentStopCancelsTheChatScopeWhileAnIndependentAskKeepsRunning()
        {
            RequestProbeOrchestrator runner = new();
            using QueuedAiOrchestrator queue = new(inner: runner, options: new AiOrchestrationQueueOptions());
            CoreAISettingsOptions settings = new();
            CoreAiChatService service = new(orchestrator: queue, settings: settings);
            CoreAiAgent agent = new(port: new CoreAiChatServiceAgentPort(chat: () => service, settings: () => settings));
            using CancellationTokenSource releaseOneShot = new();

            Task<LlmCompletionResult> session = agent.AskResultAsync(message: "in chat");
            await runner.Started;
            CancellationToken chatToken = runner.LastCancellationToken;
            Task<LlmCompletionResult> independent = agent.AskResultAsync(message: "independent",
                options: new AgentAskOptions { UseSession = false }, cancellationToken: releaseOneShot.Token);
            Assert.AreEqual(expected: "independent", actual: runner.LastRequest.Hint);
            CancellationToken independentToken = runner.LastCancellationToken;
            try
            {
                agent.Stop();
                Assert.IsTrue(condition: chatToken.IsCancellationRequested);
                Assert.IsFalse(condition: independentToken.IsCancellationRequested);
                Assert.IsFalse(condition: independent.IsCompleted);
            }
            finally
            {
                releaseOneShot.Cancel();
                await FinishCancelled(session);
                await FinishCancelled(independent);
            }

            static async Task FinishCancelled(Task task)
            {
                try { await task; }
                catch (OperationCanceledException) { }
            }
        }

        // ===================== v1.5.1 — Timeout + Error Propagation =====================

        [Test]
        public async Task SendMessageAsync_WithTimeoutSettings_PassesCancellationToken()
        {
            // v1.5.1: timeout is now enforced by CoreAiChatService via UniTask CancelAfterSlim.
            // Verify that when LlmRequestTimeoutSeconds > 0, the orchestrator receives
            // a different CancellationToken (linked with timeout) than the caller's original.
            TokenCapturingOrchestrator orchestrator = new();
            StubSettings settings = new() { LlmRequestTimeoutSecondsOverride = 30f };
            CoreAiChatService service = new(orchestrator: orchestrator, settings: settings);

            await service.SendMessageAsync(userText: "hi", roleId: "TestRole");

            // The service should have created a linked CTS with CancelAfterSlim
            Assert.IsTrue(condition: orchestrator.LastCancellationToken.CanBeCanceled,
                message: "When timeout > 0, orchestrator should receive a cancellable token");
        }

        [Test]
        public async Task SendMessageAsync_NoTimeoutSettings_PassesOriginalToken()
        {
            // When LlmRequestTimeoutSeconds = 0, no timeout CTS is created
            TokenCapturingOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator); // no settings = no timeout

            using CancellationTokenSource cts = new();
            await service.SendMessageAsync(
                request: new AiTaskRequest { RoleId = "Role", Hint = "hi" }, ct: cts.Token);

            // Should pass the caller's token directly (not a linked one)
            Assert.AreEqual(expected: cts.Token, actual: orchestrator.LastCancellationToken,
                message: "Without timeout settings, original token should pass through");
        }

        [Test]
        public async Task SendMessageAsync_NullResult_ReturnsEmptyString()
        {
            // AiOrchestrator may return null on soft failures;
            // CoreAiChatService should convert to "" (not crash)
            FakeAiOrchestrator orchestrator = new(content: null);
            CoreAiChatService service = new(orchestrator: orchestrator);

            string response = await service.SendMessageAsync(userText: "hi", roleId: "TestRole");
            Assert.AreEqual(expected: "", actual: response, message: "null result from orchestrator → empty string");
        }

        // ===================== Host deadline, kept apart from the caller token =====================

        [TestCase(arg1: true, arg2: true)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: false, arg2: false)]
        public async Task HostDeadlineFires_CallerAlive_IsATimeout_AndTheOrchestratorSeesTheCallerAlive(
            bool streaming,
            bool idleDeadlineConfigured)
        {
            // WHY: the panel used to merge the host deadline into the token it handed the service as the caller's,
            // so AiTaskRequest.CallerCancellationToken - the token the orchestrator's cancellation attribution reads
            // first - fired on every host timeout and the metrics counted it as a user cancellation. The service
            // now takes the deadline separately, joins it with its own idle deadline, and reports it as a timeout.
            RequestProbeOrchestrator orchestrator = new();
            CoreAiChatService service = idleDeadlineConfigured
                ? new CoreAiChatService(orchestrator: orchestrator,
                    settings: new StubSettings { LlmRequestTimeoutSecondsOverride = 30f })
                : new CoreAiChatService(orchestrator: orchestrator);
            AiTaskRequest request = new() { RoleId = "Role", Hint = "hi" };
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();

            Task turn = streaming
                ? DrainAsync(stream: service.SendMessageStreamingAsync(request: request, ct: caller.Token,
                    deadlineToken: deadline.Token))
                : service.SendMessageAsync(request: request, ct: caller.Token, deadlineToken: deadline.Token);
            await orchestrator.Started;
            deadline.Cancel();
            Exception failure = await CaptureFailureAsync(task: turn);

            Assert.IsInstanceOf<LlmOperationTimeoutException>(actual: failure,
                message: "A host deadline at a live caller ends the turn exactly like the idle deadline.");
            Assert.IsTrue(condition: orchestrator.LastCancellationToken.IsCancellationRequested,
                message: "The operation token the orchestrator runs on links the host deadline.");
            Assert.AreEqual(expected: caller.Token, actual: orchestrator.LastRequest.CallerCancellationToken,
                message: "CallerCancellationToken is the caller's own token and nothing else.");
            Assert.IsFalse(condition: orchestrator.LastRequest.CallerCancellationToken.IsCancellationRequested,
                message: "Nobody asked to stop: the caller token must stay alive for the orchestrator's attribution.");
            Assert.IsTrue(condition: orchestrator.LastRequest.DeadlineCancellationToken.IsCancellationRequested,
                message: "The host deadline reaches the orchestrator through DeadlineCancellationToken.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task CallerCancels_WithAHostDeadlineArmed_IsACancellation_NotATimeout(bool streaming)
        {
            RequestProbeOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator,
                settings: new StubSettings { LlmRequestTimeoutSecondsOverride = 30f });
            AiTaskRequest request = new() { RoleId = "Role", Hint = "hi" };
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();

            Task turn = streaming
                ? DrainAsync(stream: service.SendMessageStreamingAsync(request: request, ct: caller.Token,
                    deadlineToken: deadline.Token))
                : service.SendMessageAsync(request: request, ct: caller.Token, deadlineToken: deadline.Token);
            await orchestrator.Started;
            caller.Cancel();
            Exception failure = await CaptureFailureAsync(task: turn);

            Assert.IsInstanceOf<OperationCanceledException>(actual: failure);
            Assert.IsNotInstanceOf<LlmOperationTimeoutException>(actual: failure,
                message: "The caller stopped the turn.");
            Assert.IsTrue(condition: orchestrator.LastRequest.CallerCancellationToken.IsCancellationRequested);
            Assert.IsFalse(condition: orchestrator.LastRequest.DeadlineCancellationToken.IsCancellationRequested,
                message: "Neither deadline fired.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task CallerCancels_ThenTheHostDeadlineFires_StaysACancellation(bool streaming)
        {
            RequestProbeOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator,
                settings: new StubSettings { LlmRequestTimeoutSecondsOverride = 30f });
            AiTaskRequest request = new() { RoleId = "Role", Hint = "hi" };
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();

            Task turn = streaming
                ? DrainAsync(stream: service.SendMessageStreamingAsync(request: request, ct: caller.Token,
                    deadlineToken: deadline.Token))
                : service.SendMessageAsync(request: request, ct: caller.Token, deadlineToken: deadline.Token);
            await orchestrator.Started;
            caller.Cancel();
            deadline.Cancel();
            Exception failure = await CaptureFailureAsync(task: turn);

            Assert.IsInstanceOf<OperationCanceledException>(actual: failure);
            Assert.IsNotInstanceOf<LlmOperationTimeoutException>(actual: failure,
                message: "A deadline that fires after the caller's stop does not turn the stop into a timeout.");
        }

        [Test]
        public async Task LegacyOverload_KeepsTheCallerTokenAndTheIdleDeadlineApart()
        {
            RequestProbeOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator,
                settings: new StubSettings { LlmRequestTimeoutSecondsOverride = 30f });
            AiTaskRequest request = new() { RoleId = "Role", Hint = "hi" };
            using CancellationTokenSource caller = new();

            Task turn = service.SendMessageAsync(request: request, ct: caller.Token);
            await orchestrator.Started;

            Assert.AreEqual(expected: caller.Token, actual: orchestrator.LastRequest.CallerCancellationToken);
            Assert.IsTrue(condition: orchestrator.LastRequest.DeadlineCancellationToken.CanBeCanceled,
                message: "With no host deadline the idle deadline alone is the deadline token.");
            Assert.AreNotEqual(expected: caller.Token, actual: orchestrator.LastRequest.DeadlineCancellationToken);

            caller.Cancel();
            Assert.IsInstanceOf<OperationCanceledException>(actual: await CaptureFailureAsync(task: turn));
        }

        [TestCase(arg: LlmErrorCode.ProviderError)]
        [TestCase(arg: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg: LlmErrorCode.AuthExpired)]
        [TestCase(arg: LlmErrorCode.None)]
        public async Task Streaming_ErrorChunkAfterCallerCancel_EndsAsTheCancellation(LlmErrorCode code)
        {
            // WHY: only a Timeout chunk after the stop used to become the cancellation; any other error chunk
            // reached the panel as a provider error, while the same fault thrown was the stop.
            using CancellationTokenSource caller = new();
            CancelThenErrorChunkOrchestrator orchestrator = new(cancelCaller: caller.Cancel,
                terminal: new LlmStreamChunk
                {
                    IsDone = true, Error = "HTTP 503 from the provider", ErrorCode = code
                });
            CoreAiChatService service = new(orchestrator: orchestrator);
            List<LlmStreamChunk> seen = new();

            Exception failure = await CaptureFailureAsync(task: CollectAsync(
                stream: service.SendMessageStreamingAsync(request: new AiTaskRequest { RoleId = "Role", Hint = "hi" },
                    ct: caller.Token),
                into: seen));

            Assert.IsInstanceOf<OperationCanceledException>(actual: failure);
            Assert.IsNotInstanceOf<LlmOperationTimeoutException>(actual: failure,
                message: "The caller stopped the turn.");
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: failure.Message,
                message: "The text follows the code.");
            Assert.IsFalse(condition: seen.Any(chunk => !string.IsNullOrEmpty(value: chunk.Error)),
                message: "The error chunk must not reach the consumer as a provider error.");
        }

        [Test]
        public async Task Streaming_ErrorChunkWithLiveCaller_IsPassedThrough()
        {
            CancelThenErrorChunkOrchestrator orchestrator = new(() => { }, terminal: new LlmStreamChunk
            {
                IsDone = true, Error = "HTTP 503", ErrorCode = LlmErrorCode.BackendUnavailable
            });
            CoreAiChatService service = new(orchestrator: orchestrator);
            List<LlmStreamChunk> seen = new();

            await CollectAsync(
                stream: service.SendMessageStreamingAsync(request: new AiTaskRequest { RoleId = "Role", Hint = "hi" }),
                into: seen);

            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: seen.Last().ErrorCode);
            Assert.AreEqual(expected: "HTTP 503", actual: seen.Last().Error);
        }

        private static async Task CollectAsync(IAsyncEnumerable<LlmStreamChunk> stream, List<LlmStreamChunk> into)
        {
            await foreach (LlmStreamChunk chunk in stream) into.Add(item: chunk);
        }

        private static async Task DrainAsync(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            await foreach (LlmStreamChunk _ in stream)
            {
            }
        }

        private static async Task<Exception> CaptureFailureAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail(message: "Expected the turn to fail.");
            return null;
        }

        /// <summary>
        /// <see cref="CoreAiChatService"/> uses UniTask <c>CancelAfterSlim</c> (player loop). A plain
        /// <see cref="Test"/> that blocks the main thread on <c>Task.Delay(Infinite, ct)</c> can deadlock
        /// because the timer never runs — use <see cref="UnityTest"/> and yield frames.
        /// </summary>
        [UnityTest]
        [Timeout(timeout: 20000)]
        public IEnumerator SendMessageAsync_TimeoutWhenOrchestratorBlocks_ThrowsLlmOperationTimeoutException()
        {
            float previousTimeScale = Time.timeScale;
            Time.timeScale = 0f;
            try
            {
                BlockUntilCancelledOrchestrator orchestrator = new();
                StubSettings settings = new() { LlmRequestTimeoutSecondsOverride = 0.2f };
                CoreAiChatService service = new(orchestrator: orchestrator, settings: settings);

                Task task = service.SendMessageAsync(userText: "hi", roleId: "TestRole");

                float deadline = Time.realtimeSinceStartup + 15f;
                while (!task.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: task.IsCompleted,
                    message: "SendMessageAsync should complete in real time while the game is paused.");
                try
                {
                    task.GetAwaiter().GetResult();
                    Assert.Fail(message: "Expected LlmOperationTimeoutException after timeout.");
                }
                catch (LlmOperationTimeoutException ex)
                {
                    Assert.That(actual: ex.Message, expression: Does.Contain(expected: "timed out"));
                }
                catch (Exception ex)
                {
                    Assert.Fail(
                        message: $"Expected LlmOperationTimeoutException, got {ex.GetType().Name}: {ex.Message}");
                }
            }
            finally
            {
                Time.timeScale = previousTimeScale;
            }
        }

        // ===================== Idle/no-progress timeout (whole-turn budget fix) =====================

        /// <summary>
        /// Regression: the timeout used to cover the whole turn, so several quick chunks whose durations
        /// add up past <c>LlmRequestTimeoutSeconds</c> would cancel a perfectly healthy stream. Each yielded
        /// chunk must re-arm the deadline, so only a real stall (no chunk for the full window) should time out.
        /// </summary>
        [UnityTest]
        [Timeout(timeout: 20000)]
        public IEnumerator SendMessageStreamingAsync_SteadyChunksExceedingTotalWindow_DoesNotTimeOut()
        {
            // WHY a virtual clock: the idle window is measured on the clock the test advances, not on wall
            // time. The earlier wall-clock version (6 x 80 ms against 300 ms) looked like a 3.75x margin but
            // really ran at 200-275 ms per chunk in EditMode — every chunk crosses the Unity sync context
            // three times and each hop waits for an editor tick — and it timed out under load. Do not
            // replace the gates with Task.Delay again.
            string[] chunks = { "a", "b", "c", "d", "e", "f" };
            TimeSpan window = TimeSpan.FromMilliseconds(value: 300);
            TimeSpan gap = TimeSpan.FromMilliseconds(value: 80);
            Assert.Less(arg1: gap, arg2: window, message: "shape: no single gap may reach the idle window");
            Assert.Greater(arg1: TimeSpan.FromTicks(value: gap.Ticks * chunks.Length), arg2: window,
                message: "shape: the gaps must add up past the idle window, or the whole-turn regression is invisible");

            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            try
            {
                GatedChunkOrchestrator orchestrator = new(chunks: chunks);
                StubSettings settings = new() { LlmRequestTimeoutSecondsOverride = (float)window.TotalSeconds };
                CoreAiChatService service = new(orchestrator: orchestrator, settings: settings);

                List<string> received = new();
                Exception failure = null;

                async Task DriveAsync()
                {
                    try
                    {
                        await foreach (LlmStreamChunk chunk in service.SendMessageStreamingAsync(userText: "hi",
                                           roleId: "TestRole"))
                            if (!string.IsNullOrEmpty(value: chunk.Text))
                                received.Add(item: chunk.Text);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                }

                Task drive = DriveAsync();

                for (int i = 0; i < chunks.Length; i++)
                {
                    orchestrator.Release(gate: i);
                    float guard = Time.realtimeSinceStartup + HangGuardSeconds;
                    while (received.Count <= i && !drive.IsCompleted && Time.realtimeSinceStartup < guard)
                        yield return null;

                    Assert.AreEqual(expected: i + 1, actual: received.Count,
                        message: $"chunk {i} never arrived; failure: {failure}");
                    Assert.AreEqual(expected: clock.Now + window, actual: clock.PendingDeadline,
                        message: $"chunk {i} must re-arm the idle deadline to one full window from now");
                    clock.Advance(delta: gap);
                }

                orchestrator.Release(gate: chunks.Length);
                float finalGuard = Time.realtimeSinceStartup + HangGuardSeconds;
                while (!drive.IsCompleted && Time.realtimeSinceStartup < finalGuard) yield return null;

                Assert.IsTrue(condition: drive.IsCompleted,
                    message: "streaming never finished after the last chunk was released");
                Assert.IsNull(anObject: failure, message: $"expected no timeout, got: {failure}");
                CollectionAssert.AreEqual(expected: chunks, actual: received);
                Assert.Greater(arg1: clock.Now, arg2: window,
                    message: "the turn as a whole must have outlived the idle window");
                Assert.IsNull(anObject: clock.PendingDeadline, message: "a finished turn must leave no deadline armed");
            }
            finally
            {
                CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
            }
        }

        /// <summary>
        /// A real stall (no chunk for the full idle window) must still time out — the per-chunk rearm must
        /// not mask a genuinely stuck stream.
        /// </summary>
        [UnityTest]
        [Timeout(timeout: 20000)]
        public IEnumerator SendMessageStreamingAsync_StallsAfterFirstChunk_ThrowsLlmOperationTimeoutException()
        {
            float previousTimeScale = Time.timeScale;
            Time.timeScale = 0f;
            try
            {
                StallAfterFirstChunkOrchestrator orchestrator = new();
                StubSettings settings = new() { LlmRequestTimeoutSecondsOverride = 0.2f };
                CoreAiChatService service = new(orchestrator: orchestrator, settings: settings);

                Exception failure = null;

                async Task DriveAsync()
                {
                    try
                    {
                        await foreach (LlmStreamChunk _ in service.SendMessageStreamingAsync(userText: "hi",
                                           roleId: "TestRole"))
                        {
                        }
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                }

                Task drive = DriveAsync();

                float deadline = Time.realtimeSinceStartup + 15f;
                while (!drive.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: drive.IsCompleted,
                    message: "streaming should finish in real time while the game is paused.");
                Assert.IsInstanceOf<LlmOperationTimeoutException>(actual: failure);
            }
            finally
            {
                Time.timeScale = previousTimeScale;
            }
        }

        /// <summary>
        /// Regression (non-streaming path): a multi-tool-call turn whose steps add up past
        /// <c>LlmRequestTimeoutSeconds</c> must not be cancelled — <see cref="CoreAi.OnToolCallStarted"/> and
        /// <see cref="CoreAi.OnToolCallCompleted"/> for the request's RoleId must re-arm the deadline.
        /// </summary>
        [UnityTest]
        [Timeout(timeout: 20000)]
        public IEnumerator SendMessageAsync_ToolCallProgressExceedingTotalWindow_DoesNotTimeOut()
        {
            // WHY a virtual clock: same hazard as the streaming test above — the wall-clock version
            // (4 x 100 ms against 250 ms) left about one editor tick of slack per step.
            const int steps = 4;
            TimeSpan window = TimeSpan.FromMilliseconds(value: 250);
            TimeSpan stepDuration = TimeSpan.FromMilliseconds(value: 100);
            Assert.Less(arg1: stepDuration, arg2: window, message: "shape: no single step may reach the idle window");
            Assert.Greater(arg1: TimeSpan.FromTicks(value: stepDuration.Ticks * steps), arg2: window,
                message:
                "shape: the steps must add up past the idle window, or the whole-turn regression is invisible");

            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            try
            {
                GatedToolCallOrchestrator orchestrator = new(steps: steps);
                StubSettings settings = new() { LlmRequestTimeoutSecondsOverride = (float)window.TotalSeconds };
                CoreAiChatService service = new(orchestrator: orchestrator, settings: settings);

                string result = null;
                Exception failure = null;

                async Task DriveAsync()
                {
                    try
                    {
                        result = await service.SendMessageAsync(userText: "hi", roleId: "TestRole");
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                }

                Task drive = DriveAsync();

                for (int i = 0; i < steps; i++)
                {
                    float guard = Time.realtimeSinceStartup + HangGuardSeconds;
                    while (orchestrator.StartedSteps <= i && !drive.IsCompleted && Time.realtimeSinceStartup < guard)
                        yield return null;

                    Assert.AreEqual(expected: i + 1, actual: orchestrator.StartedSteps,
                        message: $"tool call {i} never started; failure: {failure}");
                    Assert.AreEqual(expected: clock.Now + window, actual: clock.PendingDeadline,
                        message: $"tool call {i} starting must re-arm the idle deadline to one full window from now");
                    clock.Advance(delta: stepDuration);
                    orchestrator.Release(step: i);
                }

                float finalGuard = Time.realtimeSinceStartup + HangGuardSeconds;
                while (!drive.IsCompleted && Time.realtimeSinceStartup < finalGuard) yield return null;

                Assert.IsTrue(condition: drive.IsCompleted,
                    message: "the turn never finished after the last tool call was released");
                Assert.IsNull(anObject: failure, message: $"expected no timeout, got: {failure}");
                Assert.AreEqual(expected: "done", actual: result);
                Assert.Greater(arg1: clock.Now, arg2: window,
                    message: "the turn as a whole must have outlived the idle window");
                Assert.IsNull(anObject: clock.PendingDeadline, message: "a finished turn must leave no deadline armed");
            }
            finally
            {
                CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
            }
        }

        [TestCase(arg: "actor")]
        [TestCase(arg: "trace")]
        [TestCase(arg: "role")]
        [TestCase(arg: "missing-actor")]
        [TestCase(arg: "missing-trace")]
        [TestCase(arg: "missing-role")]
        public async Task ToolProgress_FromAnotherTurnCannotExtendTheIdleDeadline(string mismatch)
        {
            TimeSpan window = TimeSpan.FromSeconds(value: 1);
            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            RequestProbeOrchestrator orchestrator = new();
            IActorIdentityProvider identity = new LocalActorIdentityProvider(actorId: "actor-a",
                sessionId: "connection-a", worldId: "",
                grants: ActorGrantSet.None, memoryScope: AgentMemoryScope.Empty);
            CoreAiChatService service = new(orchestrator: orchestrator,
                settings: new StubSettings { LlmRequestTimeoutSecondsOverride = 1f },
                actorIdentityProvider: identity);
            AiTaskRequest request = new() { RoleId = "SharedRole", Hint = "stalled", TraceId = "trace-a" };
            using CancellationTokenSource caller = new();
            Task<string> turn = service.SendMessageAsync(request: request, ct: caller.Token);
            try
            {
                await orchestrator.Started;
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                string actor = mismatch == "actor" ? "actor-b" : mismatch == "missing-actor" ? "" : "actor-a";
                string trace = mismatch == "trace" ? "trace-b" : mismatch == "missing-trace" ? "" : "trace-a";
                string role = mismatch == "role" ? "OtherRole" : mismatch == "missing-role" ? "" : "SharedRole";
                LlmToolCallInfo info = new(traceId: trace, roleId: role, callId: "tool-call", toolName: "mutate",
                    argumentsJson: "{}", actorId: actor);
                CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(info: info));
                CoreAi.NotifyToolCallCompleted(evt: new LlmToolCallCompleted(info: info, resultJson: "{}",
                    durationMs: 0d));
                CoreAi.NotifyToolCallFailed(evt: new LlmToolCallFailed(info: info, error: "refused", durationMs: 0d));
                Assert.AreEqual(expected: window, actual: clock.PendingDeadline,
                    message: "Only this admitted actor, trace and role may count as progress for its idle deadline.");
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                Assert.IsTrue(condition: orchestrator.LastCancellationToken.IsCancellationRequested);
                Assert.IsFalse(condition: caller.IsCancellationRequested);
                Assert.IsInstanceOf<LlmOperationTimeoutException>(actual: await CaptureFailureAsync(task: turn));
            }
            finally
            {
                caller.Cancel();
                await CaptureFailureAsync(task: turn);
                CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
            }
        }

        [TestCase(arg: "started")]
        [TestCase(arg: "completed")]
        [TestCase(arg: "failed")]
        public async Task ToolProgress_FromTheAdmittedTurnRearmsTheIdleDeadline(string eventKind)
        {
            TimeSpan window = TimeSpan.FromSeconds(value: 1);
            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            RequestProbeOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator,
                settings: new StubSettings { LlmRequestTimeoutSecondsOverride = 1f },
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "actor-a", sessionId: "connection-a",
                    worldId: "",
                    grants: ActorGrantSet.None, memoryScope: AgentMemoryScope.Empty));
            AiTaskRequest request = new() { RoleId = "SharedRole", Hint = "active", TraceId = " caller-trace " };
            using CancellationTokenSource caller = new();
            Task<string> turn = service.SendMessageAsync(request: request, ct: caller.Token);
            try
            {
                await orchestrator.Started;
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                LlmToolCallInfo info = new(traceId: "caller-trace", roleId: "SharedRole", callId: "tool-call",
                    toolName: "mutate", argumentsJson: "{}", actorId: "actor-a");
                if (eventKind == "started") CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(info: info));
                else if (eventKind == "completed")
                    CoreAi.NotifyToolCallCompleted(evt: new LlmToolCallCompleted(info: info, resultJson: "{}",
                        durationMs: 0d));
                else
                    CoreAi.NotifyToolCallFailed(
                        evt: new LlmToolCallFailed(info: info, error: "refused", durationMs: 0d));
                Assert.AreEqual(expected: clock.Now + window, actual: clock.PendingDeadline);
                Assert.AreEqual(expected: " caller-trace ", actual: request.TraceId,
                    message: "An explicit caller trace remains unchanged.");
                clock.Advance(delta: TimeSpan.FromMilliseconds(value: 500));
                Assert.IsFalse(condition: orchestrator.LastCancellationToken.IsCancellationRequested);
                caller.Cancel();
                Assert.IsInstanceOf<OperationCanceledException>(actual: await CaptureFailureAsync(task: turn));
                Assert.IsFalse(condition: orchestrator.LastRequest.DeadlineCancellationToken.IsCancellationRequested);
            }
            finally
            {
                caller.Cancel();
                await CaptureFailureAsync(task: turn);
                CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
            }
        }

        [Test]
        public async Task AskUserPlayerLoopDeadlineRejectsADueCallbackDuringAndAfterSuspension()
        {
            LlmRequestProgress progress = new();
            VirtualIdleClock clock = new();
            CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = clock.Schedule;
            using CancellationTokenSource source = new();
            using CoreAiChatService.IdleTimeoutDeadline deadline = new(cts: source, timeoutSec: 1f, progress: progress);
            using IDisposable subscription = progress.Subscribe(listener: deadline.Rearm);
            using CancellationTokenSource stop = new();
            AskUserSession session = new();
            AskUserTool tool = new(session: session, progress: progress);
            Action dueBeforeQuestion = clock.CaptureLatestCallback();
            Task<object> answer = tool.InvokeJsonAsync(argumentsJson:
                "{\"questions\":[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]}", cancellationToken: stop.Token);
            try
            {
                dueBeforeQuestion();
                Assert.IsFalse(condition: source.IsCancellationRequested);
                Assert.IsNull(anObject: clock.PendingDeadline);
                Assert.IsTrue(condition: session.TrySubmitText(batch: session.Current, text: "Solo"));
                await answer;
                dueBeforeQuestion();
                Assert.IsFalse(condition: source.IsCancellationRequested);
                Assert.AreEqual(expected: clock.Now + TimeSpan.FromSeconds(value: 1), actual: clock.PendingDeadline);
                clock.Advance(delta: TimeSpan.FromSeconds(value: 1));
                Assert.IsTrue(condition: source.IsCancellationRequested);
            }
            finally
            {
                stop.Cancel();
                CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride = null;
            }
        }

        // ===================== Helpers =====================

        private sealed class StubSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix { get; set; } = "";
            public float Temperature { get; set; } = 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float? LlmRequestTimeoutSecondsOverride { get; set; }
            public float LlmRequestTimeoutSeconds => LlmRequestTimeoutSecondsOverride ?? 15f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming { get; set; } = true;
        }

        /// <summary>
        /// Minimal in-memory <see cref="IAgentMemoryStore"/> for chat history only (mirrors tail semantics of <c>FileAgentMemoryStore.GetChatHistory</c>).
        /// </summary>
        private sealed class ListBackedChatHistoryStore : IAgentMemoryStore
        {
            private readonly Dictionary<string, List<ChatMessage>> _history = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
                _history.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
                _history.Remove(key: roleId);
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<ChatMessage> list))
                {
                    list = new List<ChatMessage>();
                    _history[key: roleId] = list;
                }

                list.Add(item: new ChatMessage(role: role, content: content));
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<ChatMessage> list) || list.Count == 0)
                    return Array.Empty<ChatMessage>();

                if (maxMessages > 0 && list.Count > maxMessages)
                    return list.Skip(count: list.Count - maxMessages).ToArray();

                return list.ToArray();
            }
        }

        private sealed class FakeMemoryStore : IAgentMemoryStore
        {
            public string ClearedRole { get; private set; }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
                ClearedRole = roleId;
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<ChatMessage>();
            }

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }
        }

        private sealed class FakeAiOrchestrator : IAiOrchestrationService
        {
            public string CancelledScope { get; private set; }
            private readonly string _content;
            private readonly string _error;
            private readonly string[] _streamChunks;

            public int CompleteCallCount { get; private set; }
            public int StreamingCallCount { get; private set; }

            public FakeAiOrchestrator(string content = "OK",
                string errorMessage = null,
                string[] streamChunks = null)
            {
                _content = content;
                _error = errorMessage;
                _streamChunks = streamChunks;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                CompleteCallCount++;

                if (_error != null) throw new Exception(message: _error);

                return Task.FromResult(result: _content ?? "");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamingCallCount++;

                if (_error != null)
                {
                    yield return new LlmStreamChunk { IsDone = true, Error = _error };
                    yield break;
                }

                if (_streamChunks != null)
                {
                    foreach (string c in _streamChunks)
                    {
                        ct.ThrowIfCancellationRequested();
                        yield return new LlmStreamChunk { Text = c };
                        await Task.Yield();
                    }

                    yield return new LlmStreamChunk { IsDone = true };
                    yield break;
                }

                yield return new LlmStreamChunk { Text = _content ?? "" };
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
                CancelledScope = scopeId;
            }
        }

        /// <summary>
        /// Captures the CancellationToken received by RunTaskAsync so tests can
        /// verify whether the service wraps it in a timeout-linked CTS.
        /// </summary>
        private sealed class TokenCapturingOrchestrator : IAiOrchestrationService
        {
            public CancellationToken LastCancellationToken { get; private set; }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                LastCancellationToken = ct;
                return Task.FromResult(result: "ok");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                LastCancellationToken = ct;
                yield return new LlmStreamChunk { Text = "ok", IsDone = true };
                await Task.CompletedTask;
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        /// <summary>
        /// Parks until its token is cancelled and keeps the request (with the tokens the service put on it) and the
        /// operation token it was handed.
        /// </summary>
        private sealed class RequestProbeOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            private readonly TaskCompletionSource<bool> _started =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Started => _started.Task;
            public AiTaskRequest LastRequest { get; private set; }
            public CancellationToken LastCancellationToken { get; private set; }

            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                Observe(request: request, ct: ct);
                await Task.Delay(delay: Timeout.InfiniteTimeSpan, cancellationToken: ct);
                return "unreachable";
            }

            public async Task<LlmCompletionResult> RunTaskResultAsync(
                AiTaskRequest request,
                CancellationToken ct = default)
            {
                Observe(request: request, ct: ct);
                await Task.Delay(delay: Timeout.InfiniteTimeSpan, cancellationToken: ct);
                return new LlmCompletionResult { Ok = true, Content = "unreachable" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                Observe(request: request, ct: ct);
                await Task.Delay(delay: Timeout.InfiniteTimeSpan, cancellationToken: ct);
                yield return new LlmStreamChunk { Text = "unreachable", IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }

            private void Observe(AiTaskRequest request, CancellationToken ct)
            {
                LastRequest = request;
                LastCancellationToken = ct;
                _started.TrySetResult(result: true);
            }
        }

        /// <summary>
        /// Streams one visible chunk, runs <c>cancelCaller</c>, then yields the configured error chunk without
        /// observing the token - a pipeline that reports a failure while it is being stopped.
        /// </summary>
        private sealed class CancelThenErrorChunkOrchestrator : IAiOrchestrationService
        {
            private readonly Action _cancelCaller;
            private readonly LlmStreamChunk _terminal;

            public CancelThenErrorChunkOrchestrator(Action cancelCaller, LlmStreamChunk terminal)
            {
                _cancelCaller = cancelCaller;
                _terminal = terminal;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                yield return new LlmStreamChunk { Text = "partial" };
                await Task.Yield();
                _cancelCaller();
                yield return _terminal;
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        /// <summary>Blocks <see cref="RunTaskAsync"/> until <paramref name="ct"/> is cancelled (timeout or user).</summary>
        private sealed class BlockUntilCancelledOrchestrator : IAiOrchestrationService
        {
            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                await Task.Delay(delay: Timeout.InfiniteTimeSpan, cancellationToken: ct);
                return "unreachable";
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                await Task.Delay(delay: Timeout.InfiniteTimeSpan, cancellationToken: ct);
                yield return new LlmStreamChunk { Text = "unreachable", IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        /// <summary>
        /// Fake idle-deadline scheduler for <see cref="CoreAiChatService.IdleTimeoutDeadline.SchedulerOverride"/>:
        /// a deadline falls due on a clock the test advances by hand, so the idle window is measured in virtual
        /// time and no wall-clock margin is involved. A deadline whose handle was not disposed keeps counting,
        /// so a re-arm that forgets the old timer is caught exactly like a missing re-arm.
        /// </summary>
        private sealed class VirtualIdleClock
        {
            private readonly object _gate = new();
            private readonly List<Deadline> _armed = new();

            public TimeSpan Now { get; private set; }

            public Action CaptureLatestCallback()
            {
                lock (_gate) return _armed[_armed.Count - 1].Fire;
            }

            /// <summary>Earliest due time among armed, undisposed deadlines; null when nothing is armed.</summary>
            public TimeSpan? PendingDeadline
            {
                get
                {
                    lock (_gate)
                    {
                        TimeSpan? earliest = null;
                        foreach (Deadline deadline in _armed)
                            if (deadline.Active && (earliest == null || deadline.Due < earliest.Value))
                                earliest = deadline.Due;

                        return earliest;
                    }
                }
            }

            public IDisposable Schedule(Action expire, TimeSpan window)
            {
                lock (_gate)
                {
                    Deadline deadline = new(expire: expire, due: Now + window);
                    _armed.Add(item: deadline);
                    return deadline;
                }
            }

            public void Advance(TimeSpan delta)
            {
                List<Deadline> due = new();
                lock (_gate)
                {
                    Now += delta;
                    foreach (Deadline deadline in _armed)
                        if (deadline.Active && deadline.Due <= Now)
                            due.Add(item: deadline);
                }

                foreach (Deadline deadline in due) deadline.Fire();
            }

            private sealed class Deadline : IDisposable
            {
                private readonly Action _expire;

                public TimeSpan Due { get; }
                public bool Active { get; private set; } = true;

                public Deadline(Action expire, TimeSpan due)
                {
                    _expire = expire;
                    Due = due;
                }

                public void Fire()
                {
                    Active = false;
                    _expire();
                }

                public void Dispose()
                {
                    Active = false;
                }
            }
        }

        /// <summary>
        /// Waits for a test-released gate while honouring <paramref name="ct"/>, so a fired idle deadline
        /// surfaces as <see cref="OperationCanceledException"/> exactly as a cancelled transport would.
        /// </summary>
        private static async Task WaitForGateAsync(Task gate, CancellationToken ct)
        {
            TaskCompletionSource<bool> cancelled =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => cancelled.TrySetCanceled(cancellationToken: ct)))
            {
                Task finished = await Task.WhenAny(gate, cancelled.Task);
                await finished;
            }
        }

        private static TaskCompletionSource<bool>[] CreateGates(int count)
        {
            TaskCompletionSource<bool>[] gates = new TaskCompletionSource<bool>[count];
            for (int i = 0; i < count; i++)
                gates[i] = new TaskCompletionSource<bool>(
                    creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            return gates;
        }

        /// <summary>
        /// Streams <paramref name="chunks"/> one per released gate; gate <c>chunks.Length</c> releases the
        /// terminal chunk, so the test decides when the turn ends.
        /// </summary>
        private sealed class GatedChunkOrchestrator : IAiOrchestrationService
        {
            private readonly string[] _chunks;
            private readonly TaskCompletionSource<bool>[] _gates;

            public GatedChunkOrchestrator(string[] chunks)
            {
                _chunks = chunks;
                _gates = CreateGates(count: chunks.Length + 1);
            }

            public void Release(int gate)
            {
                _gates[gate].TrySetResult(result: true);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                for (int i = 0; i < _chunks.Length; i++)
                {
                    await WaitForGateAsync(gate: _gates[i].Task, ct: ct);
                    yield return new LlmStreamChunk { Text = _chunks[i] };
                }

                await WaitForGateAsync(gate: _gates[_chunks.Length].Task, ct: ct);
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        /// <summary>Yields one immediate chunk, then stalls forever — the idle timeout must still fire.</summary>
        private sealed class StallAfterFirstChunkOrchestrator : IAiOrchestrationService
        {
            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                yield return new LlmStreamChunk { Text = "first" };
                await Task.Delay(delay: Timeout.InfiniteTimeSpan, cancellationToken: ct);
                yield return new LlmStreamChunk { Text = "unreachable", IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        /// <summary>
        /// Simulates a multi-tool-call turn on the non-streaming path: fires
        /// <see cref="CoreAi.OnToolCallStarted"/>/<see cref="CoreAi.OnToolCallCompleted"/> for
        /// <see cref="AiTaskRequest.RoleId"/> around each step, each step blocking on a test-released gate.
        /// </summary>
        private sealed class GatedToolCallOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool>[] _gates;

            public GatedToolCallOrchestrator(int steps)
            {
                _gates = CreateGates(count: steps);
            }

            /// <summary>Number of tool calls whose start event has already been raised.</summary>
            public int StartedSteps { get; private set; }

            public void Release(int step)
            {
                _gates[step].TrySetResult(result: true);
            }

            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                for (int i = 0; i < _gates.Length; i++)
                {
                    LlmToolCallInfo info = new(traceId: request.TraceId, roleId: request.RoleId, callId: $"call{i}",
                        toolName: $"tool{i}", argumentsJson: "{}",
                        actorId: request.ActorContext.Value.ActorId);
                    CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(info: info));
                    StartedSteps = i + 1;
                    await WaitForGateAsync(gate: _gates[i].Task, ct: ct);
                    CoreAi.NotifyToolCallCompleted(evt: new LlmToolCallCompleted(info: info, resultJson: "{}",
                        durationMs: 0d));
                }

                return "done";
            }

            public IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public void CancelTasks(string scopeId)
            {
            }
        }
    }
}
