using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Real Unity lifecycle coverage for CoreAiChatPanel ownership and stale-turn teardown.
    /// These tests live in a PlayMode assembly so lifecycle callbacks are native and never require
    /// EditMode TestRunner Enter/ExitPlayMode roundtrips.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatPanelLifecyclePlayModeTests
    {
        private sealed class UsageTracker : ICoreAiUsageTracker
        {
            public event System.Action Changed;
            public int Window = CoreAISettings.DefaultContextWindowTokens;

            public CoreAiUsageSnapshot GetSnapshot()
            {
                return new CoreAiUsageSnapshot(
                    lastTurn: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = 200000 },
                        estimatedCost: null),
                    session: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = 900000 },
                        estimatedCost: null), endpoints: null, lastRequestPromptTokens: 65536,
                    contextWindowTokens: Window);
            }

            public void Notify()
            {
                Changed?.Invoke();
            }
        }

        [UnityTest]
        public IEnumerator UsageLine_ContextUsesLastRequestAndRuntimeOptionsWithoutAProvider()
        {
            using LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: false);
            UsageTracker tracker = new();
            ctx.Panel.UsageTracker = tracker;
            InitializeLifecyclePanel(ctx: ctx);
            yield return null;
            Label usage = ctx.Document.rootVisualElement.Q<Label>(name: "coreai-chat-usage");
            Assert.IsNotNull(anObject: usage);
            StringAssert.Contains(expected: "Context: 65,536 / 131,072 (50%)", actual: usage.text);
            tracker.Window = CoreAISettings.UnlimitedContextWindowTokens;
            tracker.Notify();
            yield return null;
            StringAssert.Contains(expected: "Context: 65,536 tokens", actual: usage.text);
            StringAssert.DoesNotContain(expected: "%", actual: usage.text);
            ctx.Panel.UsageDisplayOptions.ShowContextUsage = false;
            yield return null;
            StringAssert.DoesNotContain(expected: "Context:", actual: usage.text);
            ctx.Panel.UsageDisplayOptions.ShowContextUsage = true;
            tracker.Window = 65536;
            tracker.Notify();
            yield return null;
            StringAssert.Contains(expected: "Context: 65,536 / 65,536 (100%)", actual: usage.text);
        }

        [UnityTest]
        public IEnumerator TypedStream_PartialFailureRetainsReceiptWithoutSuccessBubbleOrReplay()
        {
            using LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: true);
            InitializeLifecyclePanel(ctx: ctx);
            TypedLifecycleOrchestrator provider = new() { Fail = true };
            ctx.Panel.ChatService =
                new CoreAiChatService(orchestrator: provider, settings: new StubSettings { EnableStreaming = true });
            int completions = 0;
            ctx.Panel.OnAiResponseCompleted += _ => completions++;
            ScrollView scroll = ctx.Document.rootVisualElement.Q<ScrollView>(name: "coreai-chat-scroll");
            LogAssert.ignoreFailingMessages = true;
            try
            {
                Task<CoreAiChatExternalSubmitResult> task = ctx.Panel.SubmitMessageFromExternalResultAsync(
                    messageText: "help",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                yield return WaitForTask(task: task, operation: "typed partial failure");
                CoreAiChatExternalSubmitResult result = task.Result;
                Assert.IsTrue(condition: result.Admitted);
                Assert.IsFalse(condition: result.Completion.Ok);
                Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: result.Completion.ErrorCode);
                Assert.AreEqual(expected: "partial tail", actual: result.Completion.Content);
                Assert.AreEqual(expected: 429, actual: result.Completion.HttpStatus);
                Assert.AreEqual(expected: 7, actual: result.Completion.RetryAfterSeconds);
                Assert.AreEqual(expected: 29, actual: result.Completion.TotalTokens);
                Assert.AreEqual(expected: 1, actual: result.Completion.ExecutedToolCalls.Count);
                Assert.AreEqual(expected: 1, actual: provider.Calls);
                Assert.AreEqual(expected: 0, actual: completions);
                Assert.IsFalse(condition: ctx.Panel.IsBusy);
                Assert.IsFalse(
                    condition: scroll.Query<Label>().ToList()
                        .Exists(label => label.text.Contains(value: "rate limited")),
                    message: "A delivery failure is returned to the caller and must not become assistant dialogue.");
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [UnityTest]
        public IEnumerator TypedStream_BusyRejectionDoesNotStealGenerationAndCancelledTurnKeepsOwnReceipt()
        {
            using LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: true);
            InitializeLifecyclePanel(ctx: ctx);
            TypedLifecycleOrchestrator provider = new() { Gate = new TaskCompletionSource<bool>() };
            ctx.Panel.ChatService =
                new CoreAiChatService(orchestrator: provider, settings: new StubSettings { EnableStreaming = true });
            using CancellationTokenSource cancellation = new();
            Task<CoreAiChatExternalSubmitResult> first = ctx.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "first",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: cancellation.Token);
            try
            {
                yield return WaitForTask(task: provider.Entered.Task, operation: "first admitted stream");
                int firstGeneration = ctx.Panel.CurrentTurnGeneration;
                Task<CoreAiChatExternalSubmitResult>
                    rejected = ctx.Panel.SubmitMessageFromExternalResultAsync(messageText: "second");
                yield return WaitForTask(task: rejected, operation: "busy rejection");
                Assert.IsFalse(condition: rejected.Result.Admitted);
                Assert.AreEqual(expected: CoreAiChatExternalSubmitRejection.Busy, actual: rejected.Result.Rejection);
                Assert.AreEqual(expected: firstGeneration, actual: ctx.Panel.CurrentTurnGeneration);
                Assert.IsTrue(condition: ctx.Panel.IsBusy);
                cancellation.Cancel();
                ctx.Go.SetActive(value: false);
                ctx.Go.SetActive(value: true);
                ctx.ReplaceChatTree();
                int successorGeneration = ctx.Panel.CurrentTurnGeneration;
                provider.Gate.TrySetResult(result: true);
                yield return WaitForTask(task: first, operation: "cancelled admitted turn");
                Assert.IsTrue(condition: first.Result.Admitted);
                Assert.AreEqual(expected: firstGeneration, actual: first.Result.TurnGeneration);
                Assert.IsFalse(condition: first.Result.Completion.Ok);
                Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: first.Result.Completion.ErrorCode);
                Assert.AreEqual(expected: successorGeneration, actual: ctx.Panel.CurrentTurnGeneration);
                Assert.AreEqual(expected: 1, actual: provider.Calls);
            }
            finally
            {
                provider.Gate.TrySetResult(result: true);
            }
        }

        private sealed class TypedLifecycleOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            public bool Fail;
            public int Calls;
            public TaskCompletionSource<bool> Gate;
            public readonly TaskCompletionSource<bool> Entered = new();

            public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task, CancellationToken token = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "buffered" });
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken token = default)
            {
                throw new System.InvalidOperationException(message: "The typed path must not execute legacy send.");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken token = default)
            {
                Calls++;
                yield return new LlmStreamChunk
                {
                    Text = "partial", TotalTokens = 29,
                    ExecutedToolCalls = new[]
                        { new LlmToolCallTrace(name: "lesson_tool", success: true, durationMs: 1, source: "test") }
                };
                Entered.TrySetResult(result: true);
                if (Gate != null) await Gate.Task;
                token.ThrowIfCancellationRequested();
                yield return new LlmStreamChunk
                {
                    IsDone = true, Text = Fail ? " tail" : "", Error = Fail ? "rate limited" : null,
                    ErrorCode = Fail ? LlmErrorCode.RateLimited : LlmErrorCode.None,
                    HttpStatus = Fail ? 429 : 200, RetryAfterSeconds = Fail ? 7 : null
                };
            }

            public void CancelTasks(string scope)
            {
            }
        }

        [UnityTest]
        public IEnumerator DisabledPanel_ReleasesStreamingClassBeforeDroppingUiReferences()
        {
            using LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: true);
            InitializeLifecyclePanel(ctx: ctx);
            FakeGatedStreamOrchestrator orchestrator = new();
            try
            {
                ScrollView scroll = CurrentMessageScroll(panel: ctx.Panel);
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });

                Task<string> turnTask = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "вопрос",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                yield return WaitForTask(task: orchestrator.BubbleRendered,
                    operation: "streaming bubble before disable");
                Assert.AreEqual(expected: 1, actual: CountActiveStreamingBubbles(root: scroll),
                    message: "precondition: a parented bubble must be actively streaming before disable.");

                ctx.Go.SetActive(value: false);

                Assert.AreEqual(expected: 0, actual: CountActiveStreamingBubbles(root: scroll),
                    message: "OnDisable must remove the active class before ResetUiReferences loses the label.");

                orchestrator.Release();
                yield return WaitForTask(task: turnTask, operation: "disabled turn cleanup");
            }
            finally
            {
                orchestrator.Release();
            }
        }

        /// <summary>
        /// Real lifecycle regression for disable/re-enable ownership. The first stream deliberately ignores
        /// cancellation and fails only after a real successor stream has opened its bubble in a replacement
        /// tree. Its late unwind must own nothing in the new lifecycle.
        /// </summary>
        [UnityTest]
        public IEnumerator DisableThenImmediateEnable_LateStreamCannotTouchSuccessorLifecycle()
        {
            LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: true);
            InitializeLifecyclePanel(ctx: ctx);
            FakeLifecycleOverlapStreamOrchestrator orchestrator = new();
            Task<string> oldTurn = null;
            Task<string> successorTurn = null;
            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });

                oldTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "old",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                while (!orchestrator.FirstBubbleRendered.IsCompleted) yield return null;

                ScrollView oldScroll = CurrentMessageScroll(panel: ctx.Panel);
                Assert.AreEqual(expected: 1, actual: CountActiveStreamingBubbles(root: oldScroll),
                    message: "precondition: the old lifecycle must own one active streaming bubble");
                int oldTurnGeneration = ctx.Panel.CurrentTurnGeneration;

                ctx.Go.SetActive(value: false);

                Assert.AreEqual(expected: oldTurnGeneration + 1, actual: ctx.Panel.CurrentTurnGeneration,
                    message: "OnDisable must move generation before cancelling the old request");
                Assert.IsFalse(condition: ctx.Panel.IsBusy,
                    message: "lifecycle teardown must unlock locally because the stale turn may no longer reset busy");
                Assert.AreEqual(expected: 0, actual: CountActiveStreamingBubbles(root: oldScroll),
                    message: "the old tree must not keep advertising a live stream after disable");

                ctx.Go.SetActive(value: true);
                ctx.ReplaceChatTree();
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });
                ScrollView successorScroll = CurrentMessageScroll(panel: ctx.Panel);
                Assert.AreNotSame(expected: oldScroll, actual: successorScroll,
                    message: "the re-enabled panel must bind the replacement lifecycle tree");

                // WHY: seed state owned by the replacement lifecycle BEFORE another turn can increment
                // generation. This makes the disable bump itself, not a later send, the only stale barrier.
                Label successorBubble = new(text: "replacement lifecycle bubble");
                successorBubble.AddToClassList(className: CoreAiChatPanel.StreamingActiveUssClassName);
                successorScroll.Add(child: successorBubble);
                SetField(panel: ctx.Panel, fieldName: "_streamingLabel", value: successorBubble);
                SetFlag(panel: ctx.Panel, fieldName: "_isSending", value: true);
                SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: true);
                InvokeUpdateSendButton(panel: ctx.Panel);
                Assert.IsTrue(condition: ctx.Panel.IsBusy,
                    message: "precondition: the replacement lifecycle owns busy state");
                Assert.AreEqual(expected: 1, actual: CountActiveStreamingBubbles(root: successorScroll));

                yield return DrainAndResetAutoFocusAttempts(panel: ctx.Panel);
                int successorChildCount = successorScroll.childCount;

                // WHY: the late provider failure stays logged for diagnostics, but must not render that
                // error or run old cleanup against the successor lifecycle.
                LogAssert.ignoreFailingMessages = true;
                orchestrator.ReleaseFirstWithFailure();
                while (!oldTurn.IsCompleted) yield return null;

                if (oldTurn.IsFaulted) throw oldTurn.Exception.GetBaseException();

                yield return null;
                Assert.IsNull(anObject: oldTurn.Result,
                    message: "a disabled lifecycle's failed turn must resolve as stale");
                Assert.IsTrue(condition: ctx.Panel.IsBusy,
                    message: "the old finally must not reset the successor's busy ownership");
                Assert.AreEqual(expected: successorChildCount, actual: successorScroll.childCount,
                    message: "the late error/timeout path must not append a bubble to the replacement tree");
                Assert.AreSame(expected: successorBubble,
                    actual: GetField<Label>(panel: ctx.Panel, fieldName: "_streamingLabel"));
                Assert.IsTrue(
                    condition: successorBubble.ClassListContains(cls: CoreAiChatPanel.StreamingActiveUssClassName),
                    message: "the old stream teardown must not release the successor bubble");
                Assert.AreEqual(expected: "replacement lifecycle bubble", actual: successorBubble.text,
                    message: "the old stream must not append into the successor bubble");
                Assert.AreEqual(expected: 0, actual: ctx.Panel.AutoFocusAttemptCount,
                    message: "the old turn must not schedule focus into the replacement tree");

                LogAssert.ignoreFailingMessages = false;
                ctx.Panel.ResetBusyStateWithoutCancellation();
                successorScroll.Clear();
                int successorGenerationBefore = ctx.Panel.CurrentTurnGeneration;
                successorTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "successor",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                while (!orchestrator.SecondBubbleRendered.IsCompleted) yield return null;

                Assert.AreEqual(expected: successorGenerationBefore + 1, actual: ctx.Panel.CurrentTurnGeneration,
                    message: "the first real turn in the replacement lifecycle must get the next generation");
                Assert.IsTrue(condition: ctx.Panel.IsBusy);
                Assert.AreEqual(expected: "successor response", actual: successorScroll
                    .Query<Label>(className: CoreAiChatPanel.StreamingActiveUssClassName)
                    .First().text);
                orchestrator.ReleaseSecond();
                while (!successorTurn.IsCompleted) yield return null;

                if (successorTurn.IsFaulted) throw successorTurn.Exception.GetBaseException();

                Assert.AreEqual(expected: "successor response", actual: successorTurn.Result);
                Assert.IsFalse(condition: ctx.Panel.IsBusy);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
                orchestrator.ReleaseFirstWithFailure();
                orchestrator.ReleaseSecond();
                ctx.Dispose();
            }
        }

        /// <summary>
        /// Buffered replies have their own await path. A provider that ignores cancellation must still be
        /// generation-gated before it hides typing or appends its late answer into a re-enabled panel.
        /// </summary>
        [UnityTest]
        public IEnumerator DisableThenImmediateEnable_LateNonStreamingReplyCannotTouchSuccessorLifecycle()
        {
            LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: false);
            InitializeLifecyclePanel(ctx: ctx);
            FakeLifecycleOverlapNonStreamingOrchestrator orchestrator = new();
            Task<string> oldTurn = null;
            Task<string> successorTurn = null;
            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = false });

                oldTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "old buffered",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                while (!orchestrator.FirstStarted.IsCompleted) yield return null;

                int oldTurnGeneration = ctx.Panel.CurrentTurnGeneration;
                ctx.Go.SetActive(value: false);
                ctx.Go.SetActive(value: true);
                ctx.ReplaceChatTree();
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = false });

                int successorGenerationBefore = ctx.Panel.CurrentTurnGeneration;
                successorTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "successor buffered",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                while (!orchestrator.SecondStarted.IsCompleted) yield return null;

                ScrollView successorScroll = CurrentMessageScroll(panel: ctx.Panel);
                Label successorSentinel = new(text: "successor owns this tree");
                successorScroll.Add(child: successorSentinel);
                yield return DrainAndResetAutoFocusAttempts(panel: ctx.Panel);
                int successorChildCount = successorScroll.childCount;

                orchestrator.ReleaseFirst();
                while (!oldTurn.IsCompleted) yield return null;

                if (oldTurn.IsFaulted) throw oldTurn.Exception.GetBaseException();

                yield return null;
                Assert.IsNull(anObject: oldTurn.Result,
                    message: "the old buffered answer must be discarded after disable");
                Assert.AreEqual(expected: successorGenerationBefore + 1, actual: ctx.Panel.CurrentTurnGeneration);
                Assert.IsTrue(condition: ctx.Panel.IsBusy,
                    message: "the buffered old finally must not reset the successor turn");
                Assert.AreEqual(expected: successorChildCount, actual: successorScroll.childCount,
                    message: "the old buffered response must not append an assistant bubble to the new tree");
                Assert.AreSame(expected: successorSentinel, actual: successorScroll[key: 0]);
                Assert.AreEqual(expected: 0, actual: ctx.Panel.AutoFocusAttemptCount,
                    message: "the old buffered turn must not schedule focus after re-enable");

                orchestrator.ReleaseSecond();
                while (!successorTurn.IsCompleted) yield return null;

                if (successorTurn.IsFaulted) throw successorTurn.Exception.GetBaseException();

                Assert.AreEqual(expected: "new buffered response", actual: successorTurn.Result);
                Assert.IsFalse(condition: ctx.Panel.IsBusy);
            }
            finally
            {
                orchestrator.ReleaseFirst();
                orchestrator.ReleaseSecond();
                ctx.Dispose();
            }
        }

        /// <summary>
        /// OnDisable publishes busy=false while Unity still considers the component enabled. Lifecycle
        /// ownership must already be inactive so a reentrant subscriber cannot start a second provider call.
        /// </summary>
        [UnityTest]
        public IEnumerator BusyFalseCallback_DuringRealDisable_InactiveSubmitDoesNotReachProvider()
        {
            LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: true);
            InitializeLifecyclePanel(ctx: ctx);
            ReentrantOwnershipOrchestrator orchestrator = new();
            Task<string> oldTurn = null;
            Task<string> reentrantTurn = null;
            const string expectedInactiveWarning =
                "[CoreAiChatPanel] SubmitMessageFromExternalAsync: ignored (panel inactive).";
            string inactiveWarning = null;
            Application.LogCallback captureWarning = (condition, _, type) =>
            {
                if (type == LogType.Warning && condition.EndsWith(value: expectedInactiveWarning))
                    inactiveWarning = condition;
            };
            Application.logMessageReceived += captureWarning;
            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });
                oldTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "old lifecycle",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                yield return WaitForTask(task: orchestrator.FirstBubbleRendered, operation: "first lifecycle bubble");

                int falseCallbacks = 0;
                ctx.Panel.BusyStateChanged += busy =>
                {
                    if (busy || reentrantTurn != null) return;

                    falseCallbacks++;
                    reentrantTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                        messageText: "must stay inactive",
                        options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                };

                ctx.Go.SetActive(value: false);

                // WHY: RunAgentTurnAsync deliberately yields once before provider dispatch. Give a broken
                // reentrant turn that bounded opportunity to become observable before checking call count.
                for (int frame = 0; frame < 3 && orchestrator.ProviderCallCount == 1; frame++) yield return null;

                Assert.AreEqual(expected: 1, actual: falseCallbacks,
                    message: "real OnDisable must publish exactly one busy=false transition for the old turn");
                Assert.IsNotNull(anObject: reentrantTurn,
                    message: "the false callback must exercise a reentrant submit");
                Assert.AreEqual(expected: 1, actual: orchestrator.ProviderCallCount,
                    message: "the inactive callback submit must not become a second provider call");
                StringAssert.EndsWith(expected: expectedInactiveWarning, actual: inactiveWarning,
                    message: "inactive rejection must emit the exact diagnostic without global log suppression");
                orchestrator.ReleaseSecond();
                yield return WaitForTask(task: reentrantTurn, operation: "inactive reentrant submit");
                yield return WaitForTask(task: oldTurn, operation: "disabled old turn cleanup");

                Assert.IsNull(anObject: reentrantTurn.Result);
                Assert.IsNull(anObject: oldTurn.Result);
            }
            finally
            {
                Application.logMessageReceived -= captureWarning;
                orchestrator.ReleaseSecond();
                ctx.Dispose();
            }
        }

        /// <summary>
        /// Busy=true is a public reentrancy boundary. Generation and active CTS must already be installed;
        /// a synchronous StopAgent from the callback must prevent any provider invocation.
        /// </summary>
        [UnityTest]
        public IEnumerator BusyTrueCallback_StopAgent_PreventsProviderCallAndReleasesActiveCts()
        {
            LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: false);
            InitializeLifecyclePanel(ctx: ctx);
            ReentrantOwnershipOrchestrator orchestrator = new();
            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = false });

                int observedGeneration = 0;
                CancellationTokenSource observedCts = null;
                bool observedCtsCancelled = false;
                bool stopInvoked = false;
                ctx.Panel.BusyStateChanged += busy =>
                {
                    if (!busy || stopInvoked) return;

                    stopInvoked = true;
                    observedGeneration = ctx.Panel.CurrentTurnGeneration;
                    observedCts = GetField<CancellationTokenSource>(panel: ctx.Panel, fieldName: "_activeRequestCts");
                    ctx.Panel.StopAgent();
                    observedCtsCancelled = observedCts != null && observedCts.IsCancellationRequested;
                };

                Task<string> turn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "stop before provider",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                yield return WaitForTask(task: turn, operation: "busy=true synchronous stop");

                Assert.IsTrue(condition: stopInvoked);
                Assert.Greater(arg1: observedGeneration, arg2: 0,
                    message: "busy=true must observe the generation already assigned to the turn");
                Assert.IsNotNull(anObject: observedCts,
                    message: "busy=true must observe the request CTS before a handler can call StopAgent");
                Assert.IsTrue(condition: observedCtsCancelled);
                Assert.AreEqual(expected: 0, actual: orchestrator.ProviderCallCount,
                    message: "StopAgent inside busy=true must prevent entry into the provider");
                Assert.IsNull(anObject: turn.Result);
                Assert.IsNull(
                    anObject: GetField<CancellationTokenSource>(panel: ctx.Panel, fieldName: "_activeRequestCts"));
                Assert.IsFalse(condition: ctx.Panel.IsBusy);
            }
            finally
            {
                ctx.Dispose();
            }
        }

        /// <summary>
        /// StopAgent's busy=false callback may immediately start the next turn. No tail from the stopped
        /// turn may clear the successor's busy flags, CTS, or active streaming bubble.
        /// </summary>
        [UnityTest]
        public IEnumerator StopAgent_BusyFalseCallback_StartsSuccessorWithoutOldTailClobber()
        {
            LifecyclePanelCtx ctx = NewLifecyclePanel(enableStreaming: true);
            InitializeLifecyclePanel(ctx: ctx);
            ReentrantOwnershipOrchestrator orchestrator = new();
            Task<string> oldTurn = null;
            Task<string> successorTurn = null;
            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });
                oldTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "turn to stop",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                yield return WaitForTask(task: orchestrator.FirstBubbleRendered, operation: "old streaming bubble");

                int falseCallbacks = 0;
                ctx.Panel.BusyStateChanged += busy =>
                {
                    if (busy || successorTurn != null) return;

                    falseCallbacks++;
                    successorTurn = ctx.Panel.SubmitMessageFromExternalAsync(
                        messageText: "successor from callback",
                        options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
                };

                ctx.Panel.StopAgent();
                Assert.AreEqual(expected: 1, actual: falseCallbacks);
                Assert.IsNotNull(anObject: successorTurn,
                    message: "StopAgent busy=false must synchronously hand the panel to the successor");
                Assert.IsTrue(condition: ctx.Panel.IsBusy,
                    message: "StopAgent must return with the reentrant successor's busy ownership intact");
                Assert.IsNotNull(
                    anObject: GetField<CancellationTokenSource>(panel: ctx.Panel, fieldName: "_activeRequestCts"),
                    message: "StopAgent must return with the reentrant successor's CTS installed");
                yield return WaitForTask(task: orchestrator.SecondBubbleRendered,
                    operation: "successor streaming bubble");

                ScrollView successorScroll = CurrentMessageScroll(panel: ctx.Panel);
                Label activeBubble = successorScroll
                    .Query<Label>(className: CoreAiChatPanel.StreamingActiveUssClassName)
                    .First();
                Assert.IsTrue(condition: ctx.Panel.IsBusy,
                    message: "the old StopAgent tail must not reset the successor busy state");
                Assert.IsNotNull(
                    anObject: GetField<CancellationTokenSource>(panel: ctx.Panel, fieldName: "_activeRequestCts"));
                Assert.AreEqual(expected: "successor response", actual: activeBubble.text);
                Assert.IsTrue(
                    condition: activeBubble.ClassListContains(cls: CoreAiChatPanel.StreamingActiveUssClassName));
                Assert.AreEqual(expected: 2, actual: orchestrator.ProviderCallCount);

                orchestrator.ReleaseSecond();
                yield return WaitForTask(task: successorTurn, operation: "successor completion");
                yield return WaitForTask(task: oldTurn, operation: "stopped old turn cleanup");

                Assert.AreEqual(expected: "successor response", actual: successorTurn.Result);
                Assert.IsNull(anObject: oldTurn.Result);
                Assert.IsFalse(condition: ctx.Panel.IsBusy);
                Assert.IsNull(
                    anObject: GetField<CancellationTokenSource>(panel: ctx.Panel, fieldName: "_activeRequestCts"));
            }
            finally
            {
                orchestrator.ReleaseSecond();
                ctx.Dispose();
            }
        }

        private const string LifecycleFocusOwnerName = "coreai-lifecycle-focus-owner";
        private const float ReentrantTestTimeoutSeconds = 8f;

        private static IEnumerator WaitForTask(Task task, string operation)
        {
            Assert.IsNotNull(anObject: task, message: $"{operation}: task was not created");
            float deadline = Time.realtimeSinceStartup + ReentrantTestTimeoutSeconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;

            Assert.IsTrue(condition: task.IsCompleted,
                message: $"{operation}: timed out after {ReentrantTestTimeoutSeconds:F0}s");
            if (task.IsFaulted) throw task.Exception.GetBaseException();

            Assert.IsFalse(condition: task.IsCanceled, message: $"{operation}: task escaped as canceled");
        }

        private static IEnumerator DrainAndResetAutoFocusAttempts(LifecycleTestPanel panel)
        {
            // WHY: rebind and active-successor setup legitimately enqueue their own autofocus callbacks.
            // Drain those callbacks before measuring whether the stale lifecycle enqueues another one.
            yield return null;
            yield return null;
            panel.ResetAutoFocusAttemptCount();
        }

        private static int CountActiveStreamingBubbles(VisualElement root)
        {
            return root.Query<VisualElement>(className: CoreAiChatPanel.StreamingActiveUssClassName)
                .ToList()
                .Count;
        }

        private static ScrollView CurrentMessageScroll(CoreAiChatPanel panel)
        {
            return GetField<ScrollView>(panel: panel, fieldName: "MessageScroll");
        }

        private static LifecyclePanelCtx NewLifecyclePanel(bool enableStreaming)
        {
            PanelSettings panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject go = new(name: "CoreAiChatPanel_Lifecycle_Test");
            go.SetActive(value: false);
            UIDocument document = go.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            LifecycleTestPanel panel = go.AddComponent<LifecycleTestPanel>();
            panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                WelcomeMessage = string.Empty,
                LoadPersistedChatOnStartup = false,
                EnableStreaming = enableStreaming,
                EnableCameraTool = false
            });
            go.SetActive(value: true);

            return new LifecyclePanelCtx(go: go, panelSettings: panelSettings, document: document, panel: panel);
        }

        private static void InitializeLifecyclePanel(LifecyclePanelCtx ctx)
        {
            Assert.IsNotNull(anObject: ctx.Document.rootVisualElement,
                message: "UIDocument root must exist synchronously in the PlayMode fixture");
            ctx.Document.rootVisualElement.Add(child: BuildLifecycleChatTree());

            // WHY: drive real OnDisable/OnEnable callbacks after attaching the synthetic tree.
            ctx.Panel.enabled = false;
            ctx.Panel.enabled = true;
            Assert.IsNotNull(anObject: ctx.Document.rootVisualElement.Q<ScrollView>(name: "coreai-chat-scroll"),
                message: "The lifecycle test tree must expose its message scroll.");
        }

        private static VisualElement BuildLifecycleChatTree()
        {
            VisualElement root = new() { name = "coreai-lifecycle-root" };
            VisualElement container = new() { name = "coreai-chat-root" };
            container.Add(child: new ScrollView { name = "coreai-chat-scroll" });
            container.Add(child: new TextField { name = "coreai-chat-input" });
            container.Add(child: new Button { name = "coreai-chat-send" });
            container.Add(child: new Button { name = "coreai-chat-clear" });
            container.Add(child: new Button { name = "coreai-chat-collapse" });

            VisualElement typing = new() { name = "coreai-typing-indicator" };
            typing.Add(child: new VisualElement { name = "coreai-typing-avatar" });
            typing.Add(child: new Label { name = "coreai-typing-label" });
            container.Add(child: typing);
            root.Add(child: container);

            Button fab = new() { name = "coreai-chat-fab" };
            fab.style.display = DisplayStyle.None;
            root.Add(child: fab);
            root.Add(child: new Button { name = LifecycleFocusOwnerName, focusable = true });
            return root;
        }

        private sealed class LifecyclePanelCtx : System.IDisposable
        {
            private readonly PanelSettings _panelSettings;

            public LifecyclePanelCtx(
                GameObject go,
                PanelSettings panelSettings,
                UIDocument document,
                LifecycleTestPanel panel)
            {
                Go = go;
                _panelSettings = panelSettings;
                Document = document;
                Panel = panel;
            }

            public GameObject Go { get; }

            public UIDocument Document { get; }

            public LifecycleTestPanel Panel { get; }

            public void ReplaceChatTree()
            {
                Document.rootVisualElement.Clear();
                Document.rootVisualElement.Add(child: BuildLifecycleChatTree());

                // WHY: the UIDocument stays active while its tree is replaced, so rebind the production
                // component through real lifecycle callbacks to the replacement elements.
                Panel.enabled = false;
                Panel.enabled = true;
            }

            public void Dispose()
            {
                Object.DestroyImmediate(obj: Go);
                Object.DestroyImmediate(obj: _panelSettings);
            }
        }

        /// <summary>
        /// Lifecycle overlap tests own focus explicitly. Production autofocus is valid for an active
        /// successor turn, but its scheduled callback would race the fixture's sentinel focus and obscure
        /// whether the stale lifecycle itself touched the replacement tree.
        /// </summary>
        private sealed class LifecycleTestPanel : CoreAiChatPanel
        {
            public int AutoFocusAttemptCount { get; private set; }

            protected override bool AutoFocusInputFieldEnabled
            {
                get
                {
                    AutoFocusAttemptCount++;
                    return false;
                }
            }

            public void ResetAutoFocusAttemptCount()
            {
                AutoFocusAttemptCount = 0;
            }
        }

        private static void SetFlag(CoreAiChatPanel panel, string fieldName, bool value)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: panel, value: value);
        }

        private static T GetField<T>(CoreAiChatPanel panel, string fieldName)
        {
            return (T)typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: panel);
        }

        private static void InvokeUpdateSendButton(CoreAiChatPanel panel)
        {
            // WHY: UpdateSendButtonVisualState() is the funnel that fires BusyStateChanged on transitions.
            // It's called automatically by every flag mutation in production code; the test reaches
            // it through reflection because we mutated flags directly via SetFlag.
            typeof(CoreAiChatPanel)
                .GetMethod(name: "UpdateSendButtonVisualState",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: panel, parameters: null);
        }

        private static void SetField(CoreAiChatPanel panel, string fieldName, object? value)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: panel, value: value);
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix { get; set; } = string.Empty;
            public float Temperature { get; set; } = 0.3f;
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
        /// Streams one visible chunk, then parks until <see cref="Release"/> is called. Lets a test act on
        /// the panel at the exact moment a turn has an OPEN streaming bubble.
        /// </summary>
        private sealed class FakeGatedStreamOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool> _bubbleRendered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _release =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Completes once the panel has consumed the first text chunk (bubble is on screen).</summary>
            public Task BubbleRendered => _bubbleRendered.Task;

            /// <summary>Lets the parked turn run to completion.</summary>
            public void Release()
            {
                _release.TrySetResult(result: true);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                yield return new LlmStreamChunk { Text = "часть ответа" };

                // WHY: reached only when the panel asks for the NEXT chunk, after it rendered the bubble.
                _bubbleRendered.TrySetResult(result: true);
                await _release.Task;
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class FakeLifecycleOverlapStreamOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool> _firstBubbleRendered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _secondBubbleRendered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _releaseFirst =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _releaseSecond =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private int _streamCalls;

            public Task FirstBubbleRendered => _firstBubbleRendered.Task;

            public Task SecondBubbleRendered => _secondBubbleRendered.Task;

            public void ReleaseFirstWithFailure()
            {
                _releaseFirst.TrySetResult(result: true);
            }

            public void ReleaseSecond()
            {
                _releaseSecond.TrySetResult(result: true);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                int call = Interlocked.Increment(location: ref _streamCalls);
                if (call == 1)
                {
                    yield return new LlmStreamChunk { Text = "old response" };
                    _firstBubbleRendered.TrySetResult(result: true);
                    await _releaseFirst.Task;
                    throw new System.InvalidOperationException(message: "Simulated late lifecycle stream failure.");
                }

                yield return new LlmStreamChunk { Text = "successor response" };
                _secondBubbleRendered.TrySetResult(result: true);
                await _releaseSecond.Task;
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class FakeLifecycleOverlapNonStreamingOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool> _firstStarted =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _secondStarted =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _releaseFirst =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _releaseSecond =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private int _taskCalls;

            public Task FirstStarted => _firstStarted.Task;

            public Task SecondStarted => _secondStarted.Task;

            public void ReleaseFirst()
            {
                _releaseFirst.TrySetResult(result: true);
            }

            public void ReleaseSecond()
            {
                _releaseSecond.TrySetResult(result: true);
            }

            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                int call = Interlocked.Increment(location: ref _taskCalls);
                if (call == 1)
                {
                    _firstStarted.TrySetResult(result: true);
                    await _releaseFirst.Task;
                    return "old buffered response";
                }

                _secondStarted.TrySetResult(result: true);
                await _releaseSecond.Task;
                return "new buffered response";
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                await Task.Yield();
                yield break;
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class ReentrantOwnershipOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool> _firstBubbleRendered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _secondBubbleRendered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _releaseSecond =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private int _providerCalls;
            private int _streamCalls;

            public int ProviderCallCount => _providerCalls;

            public Task FirstBubbleRendered => _firstBubbleRendered.Task;

            public Task SecondBubbleRendered => _secondBubbleRendered.Task;

            public void ReleaseSecond()
            {
                _releaseSecond.TrySetResult(result: true);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                Interlocked.Increment(location: ref _providerCalls);
                return Task.FromResult(result: "buffered provider response");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                Interlocked.Increment(location: ref _providerCalls);
                int call = Interlocked.Increment(location: ref _streamCalls);
                if (call == 1)
                {
                    yield return new LlmStreamChunk { Text = "old response" };
                    _firstBubbleRendered.TrySetResult(result: true);
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "successor response" };
                _secondBubbleRendered.TrySetResult(result: true);
                await _releaseSecond.Task;
                ct.ThrowIfCancellationRequested();
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
