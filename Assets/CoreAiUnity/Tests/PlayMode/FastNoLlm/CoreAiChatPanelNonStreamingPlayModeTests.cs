using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// PlayMode coverage for <see cref="CoreAiChatPanel"/> non-streaming path (WebGL-stable default):
    /// <see cref="CoreAiChatPanel.SubmitMessageFromExternalAsync"/> must complete, fire
    /// <see cref="CoreAiChatPanel.OnAiResponseCompleted"/> and clear <c>_isSending</c> without a bound UIDocument
    /// (typing/message UI is skipped when elements are null; response callbacks still run).
    /// </summary>
    public sealed class CoreAiChatPanelNonStreamingPlayModeTests
    {
        [UnityTest]
        public IEnumerator TypedBufferedFailure_IsAdmittedWithoutCompletionEventOrLegacyExecution()
        {
            GameObject go = new(name: "TypedBufferedFailure");
            go.SetActive(value: false);
            PanelHarness panel = go.AddComponent<PanelHarness>();
            panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "Teacher", EnableStreaming = false,
                WelcomeMessage = "", LoadPersistedChatOnStartup = false, EnableCameraTool = false
            });
            BufferedTypedOrchestrator provider = new();
            panel.ChatService = new CoreAiChatService(orchestrator: provider);
            // WHY the error is expected rather than avoided: this test needs a REAL activation, because
            // it later deactivates the object to prove the inactive-panel guard refuses a submission.
            // Activating runs OnEnable, and a panel with no UIDocument correctly reports that it cannot
            // bind its UI — the two sibling tests never hit it only because they skip activation and
            // simulate the lifecycle through a private field instead. An unhandled error log fails the
            // test, so the honest fix is to declare the one the harness deliberately causes.
            LogAssert.Expect(type: LogType.Error,
                message: new System.Text.RegularExpressions.Regex(pattern: "UIDocument component not found"));
            go.SetActive(value: true);
            int completed = 0;
            panel.OnAiResponseCompleted += _ => completed++;
            try
            {
                Task<CoreAiChatExternalSubmitResult> task = panel.SubmitMessageFromExternalResultAsync(
                    messageText: "help",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                float deadline = Time.realtimeSinceStartup + 8;
                while (!task.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;
                Assert.IsTrue(condition: task.IsCompleted, message: "Buffered typed submission must finish.");
                Assert.IsFalse(condition: task.IsFaulted);
                Assert.IsTrue(condition: task.Result.Admitted);
                Assert.IsFalse(condition: task.Result.Completion.Ok);
                Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: task.Result.Completion.ErrorCode);
                Assert.AreEqual(expected: "partial", actual: task.Result.Completion.Content);
                Assert.AreEqual(expected: 31, actual: task.Result.Completion.TotalTokens);
                Assert.AreEqual(expected: 1, actual: provider.Calls);
                Assert.AreEqual(expected: 0, actual: completed);
                Assert.IsFalse(condition: panel.IsBusy);
                go.SetActive(value: false);
                Task<CoreAiChatExternalSubmitResult> inactive =
                    panel.SubmitMessageFromExternalResultAsync(messageText: "later");
                Assert.IsTrue(condition: inactive.IsCompleted);
                Assert.IsFalse(condition: inactive.Result.Admitted);
                Assert.AreEqual(expected: CoreAiChatExternalSubmitRejection.Inactive,
                    actual: inactive.Result.Rejection);
                Assert.AreEqual(expected: 1, actual: provider.Calls);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        private sealed class BufferedTypedOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            public int Calls;

            public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task, CancellationToken token = default)
            {
                Calls++;
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false, Content = "partial", Error = "limited",
                    ErrorCode = LlmErrorCode.RateLimited, HttpStatus = 429, TotalTokens = 31
                });
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken token = default)
            {
                throw new System.InvalidOperationException(message: "Legacy execution must not run.");
            }

            public void CancelTasks(string scope)
            {
            }
        }

        private sealed class PanelHarness : CoreAiChatPanel
        {
            public void AssignTest(CoreAiChatConfig cfg, CoreAiChatService svc)
            {
                config = cfg;
                ChatService = svc;
            }
        }

        private sealed class StubOrchestrator : IAiOrchestrationService
        {
            private readonly string _text;

            public StubOrchestrator(string text)
            {
                _text = text;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: _text ?? "");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                yield return new LlmStreamChunk { Text = _text ?? "" };
                yield return new LlmStreamChunk { IsDone = true };
                await Task.CompletedTask;
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        private static void SetPrivateField<T>(CoreAiChatPanel panel, string fieldName, T value)
        {
            FieldInfo field =
                typeof(CoreAiChatPanel).GetField(name: fieldName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Field {fieldName}");
            field.SetValue(obj: panel, value: value);
        }

        private static T GetPrivateField<T>(CoreAiChatPanel panel, string fieldName)
        {
            FieldInfo field =
                typeof(CoreAiChatPanel).GetField(name: fieldName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Field {fieldName}");
            return (T)field.GetValue(obj: panel);
        }

        private static CoreAiChatConfig CreateChatConfig(bool streaming)
        {
            CoreAiChatConfig cfg = ScriptableObject.CreateInstance<CoreAiChatConfig>();
            FieldInfo f =
                typeof(CoreAiChatConfig).GetField(name: "_enableStreaming",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: f);
            f.SetValue(obj: cfg, value: streaming);
            return cfg;
        }

        [UnityTest]
        [Timeout(timeout: 120000)]
        public IEnumerator SubmitMessageFromExternal_NonStreaming_CompletesAndInvokesOnAiResponseCompleted()
        {
            GameObject go = new(name: "CoreAiChatPanel_NonStreaming_Test");
            go.SetActive(value: false);

            PanelHarness panel = go.AddComponent<PanelHarness>();
            CoreAiChatConfig cfg = CreateChatConfig(streaming: false);
            StubOrchestrator orchestrator = new(text: "Hello from stub LLM");
            CoreAiChatService svc = new(orchestrator: orchestrator);
            panel.AssignTest(cfg: cfg, svc: svc);
            SetPrivateField(panel: panel, fieldName: "_cts", value: new CancellationTokenSource());
            // WHY: This no-UIDocument harness tests the turn pipeline, not OnEnable binding. Explicitly
            // model an active lifecycle so the production inactive-panel guard does not short-circuit it.
            SetPrivateField(panel: panel, fieldName: "_lifecycleActive", value: true);

            string captured = null;
            panel.OnAiResponseCompleted += reply => captured = reply;

            Task<string?> work = panel.SubmitMessageFromExternalAsync(
                messageText: "ping",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: CancellationToken.None);

            while (!work.IsCompleted) yield return null;

            Assert.IsFalse(condition: work.IsFaulted, message: work.Exception?.ToString());
            Assert.AreEqual(expected: "Hello from stub LLM", actual: work.Result);
            Assert.AreEqual(expected: "Hello from stub LLM", actual: captured);
            Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isSending"),
                message: "_isSending must be false after turn.");

            Object.DestroyImmediate(obj: cfg);
            Object.DestroyImmediate(obj: go);
        }

        private sealed class PanelEmptyFormat : CoreAiChatPanel
        {
            public void AssignTest(CoreAiChatConfig cfg, CoreAiChatService svc)
            {
                config = cfg;
                ChatService = svc;
            }

            protected override string FormatResponseText(string rawText)
            {
                return string.Empty;
            }
        }

        [UnityTest]
        [Timeout(timeout: 120000)]
        public IEnumerator SubmitMessageFromExternal_NonStreaming_EmptyFormat_YieldsNullAndClearsSending()
        {
            GameObject go = new(name: "CoreAiChatPanel_NonStreaming_EmptyFmt_Test");
            go.SetActive(value: false);

            PanelEmptyFormat panel = go.AddComponent<PanelEmptyFormat>();
            CoreAiChatConfig cfg = CreateChatConfig(streaming: false);
            StubOrchestrator orchestrator = new(text: "ignored body");
            CoreAiChatService svc = new(orchestrator: orchestrator);
            panel.AssignTest(cfg: cfg, svc: svc);
            SetPrivateField(panel: panel, fieldName: "_cts", value: new CancellationTokenSource());
            // WHY: Exercise the formatter's empty-result branch rather than the inactive-panel early return.
            SetPrivateField(panel: panel, fieldName: "_lifecycleActive", value: true);

            int completionCalls = 0;
            panel.OnAiResponseCompleted += _ => completionCalls++;

            Task<string?> work = panel.SubmitMessageFromExternalAsync(
                messageText: "ping",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: CancellationToken.None);

            while (!work.IsCompleted) yield return null;

            Assert.IsFalse(condition: work.IsFaulted, message: work.Exception?.ToString());
            Assert.IsNull(anObject: work.Result, message: "Empty FormatResponseText → null return path.");
            Assert.AreEqual(expected: 0, actual: completionCalls,
                message: "OnAiResponseCompleted must not fire when formatted text is empty.");
            Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isSending"));

            Object.DestroyImmediate(obj: cfg);
            Object.DestroyImmediate(obj: go);
        }
    }
}
