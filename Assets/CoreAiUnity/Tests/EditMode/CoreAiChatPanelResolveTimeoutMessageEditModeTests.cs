using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CoreAiChatPanel.ResolveTimeoutMessage"/> and
    /// <see cref="CoreAiChatPanel.ResolveCancelledMessage"/>: which of the two a finished turn reaches.
    /// A turn the caller cancelled used to reach the timeout hook, so a host showed "the teacher is not
    /// responding" and logged <c>reason=timeout</c> for turns that were simply stopped.
    /// </summary>
    public sealed class CoreAiChatPanelResolveTimeoutMessageEditModeTests
    {
        private class PanelProbe : CoreAiChatPanel
        {
            public int TimeoutCalls;
            public int CancelledCalls;
            public int StreamErrorCalls;

            public string Call(bool stopByUser)
            {
                return ResolveTimeoutMessage(stopRequestedByUser: stopByUser);
            }

            public string CallCancelled()
            {
                return ResolveCancelledMessage();
            }

            /// <summary>EditMode runs no lifecycle callbacks; this is the destroy a scene change performs.</summary>
            public void SimulateDestroy()
            {
                OnDestroy();
            }

            protected override string ResolveTimeoutMessage(bool stopRequestedByUser)
            {
                TimeoutCalls++;
                return base.ResolveTimeoutMessage(stopRequestedByUser: stopRequestedByUser);
            }

            protected override string ResolveCancelledMessage()
            {
                CancelledCalls++;
                return base.ResolveCancelledMessage();
            }

            protected override string ResolveStreamErrorMessage(string chunkError)
            {
                StreamErrorCalls++;
                return base.ResolveStreamErrorMessage(chunkError: chunkError);
            }
        }

        private sealed class PanelSuppressTimeout : PanelProbe
        {
            protected override string ResolveTimeoutMessage(bool stopRequestedByUser)
            {
                return stopRequestedByUser ? "custom stop" : null;
            }
        }

        private sealed class PanelWithHostTimeoutText : PanelProbe
        {
            public const string HostText = "The teacher is not answering right now. Try again in a minute.";
            public readonly List<string> AssistantBubbles = new();

            public void AttachFeed()
            {
                MessageScroll = new UnityEngine.UIElements.ScrollView();
            }

            protected override string ResolveTimeoutMessage(bool stopRequestedByUser)
            {
                base.ResolveTimeoutMessage(stopRequestedByUser: stopRequestedByUser);
                return HostText;
            }

            protected override UnityEngine.UIElements.VisualElement CreateMessageBubble(string text, bool isUser)
            {
                if (!isUser) AssistantBubbles.Add(item: text);
                return base.CreateMessageBubble(text: text, isUser: isUser);
            }
        }

        [Test]
        public void ResolveTimeoutMessage_Default_TimeoutBranch_UsesConfigOrFallback()
        {
            GameObject go = new();
            PanelProbe panel = go.AddComponent<PanelProbe>();
            Assert.AreEqual(expected: "Timeout.", actual: panel.Call(stopByUser: false));
            Object.DestroyImmediate(obj: go);
        }

        [Test]
        public void ResolveTimeoutMessage_Default_StopBranch_DoesNotAppendChatBubble()
        {
            GameObject go = new();
            PanelProbe panel = go.AddComponent<PanelProbe>();
            Assert.IsNull(anObject: panel.Call(stopByUser: true));
            Object.DestroyImmediate(obj: go);
        }

        [Test]
        public void ResolveTimeoutMessage_OverrideCanReturnNullForTimeoutBranch()
        {
            GameObject go = new();
            PanelSuppressTimeout panel = go.AddComponent<PanelSuppressTimeout>();
            Assert.IsNull(anObject: panel.Call(stopByUser: false));
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: panel.Call(stopByUser: true)));
            Object.DestroyImmediate(obj: go);
        }

        [Test]
        public void ResolveCancelledMessage_Default_IsSilent()
        {
            GameObject go = new();
            PanelProbe panel = go.AddComponent<PanelProbe>();
            Assert.IsNull(anObject: panel.CallCancelled());
            Object.DestroyImmediate(obj: go);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task CallerCancelsExternalTurn_ReachesCancelledHook_NeverTheTimeoutHook(bool streaming)
        {
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);
            using CancellationTokenSource caller = new();

            Task<string> turn = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: caller.Token);
            await orchestrator.Started;
            caller.Cancel();
            string response = await turn;

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls,
                message: "A turn the caller cancelled is not a timeout and must not produce the timeout bubble.");
            Assert.AreEqual(expected: 1, actual: scope.Panel.CancelledCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.StreamErrorCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy, message: "The cancelled turn must release the panel.");
            // WHY: the base class releases every busy flag itself; an override of ResolveCancelledMessage
            // must not have to.
            Assert.IsFalse(condition: GetPanelFlag(panel: scope.Panel, fieldName: "_isSending"));
            Assert.IsFalse(condition: GetPanelFlag(panel: scope.Panel, fieldName: "_isStreaming"));
            Assert.IsFalse(condition: GetPanelFlag(panel: scope.Panel, fieldName: "_stopRequestedByUser"));
            Assert.IsNull(anObject: typeof(CoreAiChatPanel)
                    .GetField(name: "_activeRequestCts", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(obj: scope.Panel),
                message: "The cancelled turn must release its request source.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task HostDeadlineOnItsOwnToken_ReachesTheTimeoutHook(bool streaming)
        {
            // WHY: a host deadline armed on the caller's token reads as a stop since 7.44.0 and the host lost its
            // "teacher unavailable" notice. Kept on DeadlineCancellationToken it is a timeout again.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();

            Task<string> turn = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions
                {
                    AppendUserMessageToChat = false,
                    DeadlineCancellationToken = deadline.Token
                },
                cancellationToken: caller.Token);
            await orchestrator.Started;
            deadline.Cancel();
            string response = await turn;

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 1, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [Test]
        public async Task ResultApi_HostDeadline_ReportsTimeout_AndCallerStopWins()
        {
            ParkedOrchestrator timedOut = new();
            using (PanelScope scope = NewPanel(orchestrator: timedOut, streaming: true))
            using (CancellationTokenSource deadline = new())
            {
                Task<CoreAiChatExternalSubmitResult> turn = scope.Panel.SubmitMessageFromExternalResultAsync(
                    messageText: "help payload",
                    options: new CoreAiChatExternalSubmitOptions
                    {
                        AppendUserMessageToChat = false,
                        DeadlineCancellationToken = deadline.Token
                    });
                await timedOut.Started;
                deadline.Cancel();
                CoreAiChatExternalSubmitResult result = await turn;

                Assert.IsTrue(condition: result.Admitted);
                Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.Completion.ErrorCode);
                // WHY: the orchestrator attributes a cancelled turn from these two request tokens, caller first.
                // With the host deadline linked into the token the panel handed the service as the caller's, every
                // host timeout was recorded as a user cancellation while the panel reported a timeout.
                Assert.IsFalse(condition: timedOut.LastRequest.CallerCancellationToken.IsCancellationRequested,
                    message: "Nobody asked to stop: the caller token the orchestrator sees must still be alive.");
                Assert.IsTrue(condition: timedOut.LastRequest.DeadlineCancellationToken.IsCancellationRequested,
                    message: "The host deadline must reach the orchestrator as the deadline token.");
            }

            ParkedOrchestrator bothFired = new();
            using (PanelScope scope = NewPanel(orchestrator: bothFired, streaming: true))
            using (CancellationTokenSource caller = new())
            using (CancellationTokenSource deadline = new())
            {
                Task<CoreAiChatExternalSubmitResult> turn = scope.Panel.SubmitMessageFromExternalResultAsync(
                    messageText: "help payload",
                    options: new CoreAiChatExternalSubmitOptions
                    {
                        AppendUserMessageToChat = false,
                        DeadlineCancellationToken = deadline.Token
                    },
                    cancellationToken: caller.Token);
                await bothFired.Started;
                caller.Cancel();
                deadline.Cancel();
                CoreAiChatExternalSubmitResult result = await turn;

                Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.Completion.ErrorCode,
                    message:
                    "When the caller has stopped the turn, the deadline firing too does not make it a timeout.");
                Assert.IsTrue(condition: bothFired.LastRequest.CallerCancellationToken.IsCancellationRequested,
                    message: "The caller's stop must reach the orchestrator through the caller token.");
            }
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task ResultApi_HostDeadline_IsRecordedAsADeadlineCancellation_NotAsACallerCancellation(
            bool streaming)
        {
            // WHY: AiOrchestrator records a cancelled turn through AiCancellationAttributionContext.Resolve, which
            // reads AiTaskRequest.CallerCancellationToken first. The panel used to link the host deadline into the
            // token it handed the service as the caller's, so the dashboard counted every host timeout as a user
            // cancellation while the transcript showed the timeout notice.
            InMemoryAiOrchestrationMetrics metrics = new();
            ParkedLlmClient llm = new();
            using PanelScope scope = NewPanelWithRealOrchestrator(llm: llm, metrics: metrics, streaming: streaming);
            using CancellationTokenSource deadline = new();

            Task<CoreAiChatExternalSubmitResult> turn = scope.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions
                {
                    AppendUserMessageToChat = false,
                    DeadlineCancellationToken = deadline.Token
                });
            await llm.Started;
            deadline.Cancel();
            CoreAiChatExternalSubmitResult result = await turn;

            Assert.IsTrue(condition: result.Admitted);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.Completion.ErrorCode);
            Assert.AreEqual(expected: 1, actual: metrics.DeadlineCancelledCompletions,
                message: "A host deadline at a live caller is a deadline cancellation in the orchestration metrics.");
            // WHY a difference and not zero: a deadline cancellation IS a cancellation in these counters
            // (InMemoryAiOrchestrationMetrics increments both), so what must stay empty is the part of
            // CancelledCompletions no deadline explains - the user cancellations.
            Assert.AreEqual(expected: 0, actual: metrics.CancelledCompletions - metrics.DeadlineCancelledCompletions,
                message: "The metrics must not count the host's timeout as a user cancellation.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task ResultApi_CallerStop_IsRecordedAsACancellation_EvenWhenTheDeadlineFiredToo(bool streaming)
        {
            InMemoryAiOrchestrationMetrics metrics = new();
            ParkedLlmClient llm = new();
            using PanelScope scope = NewPanelWithRealOrchestrator(llm: llm, metrics: metrics, streaming: streaming);
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();

            Task<CoreAiChatExternalSubmitResult> turn = scope.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions
                {
                    AppendUserMessageToChat = false,
                    DeadlineCancellationToken = deadline.Token
                },
                cancellationToken: caller.Token);
            await llm.Started;
            caller.Cancel();
            deadline.Cancel();
            CoreAiChatExternalSubmitResult result = await turn;

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.Completion.ErrorCode);
            Assert.AreEqual(expected: 1, actual: metrics.CancelledCompletions,
                message: "The caller's stop wins over the deadline that raced it.");
            Assert.AreEqual(expected: 0, actual: metrics.DeadlineCancelledCompletions);
        }

        [Test]
        public async Task StringApi_DeadlineAlreadyElapsed_ShowsTheTimeout_AndStartsNoTurn()
        {
            // WHY: the typed API rejected an elapsed deadline before admission, but the string API had no outcome
            // to reject into and went on - user bubble, OnUserMessageSent, a turn the orchestrator recorded as
            // unanswered - and only then showed the timeout bubble.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            using CancellationTokenSource deadline = new();
            deadline.Cancel();
            int userMessagesSent = 0;
            scope.Panel.OnUserMessageSent += _ => userMessagesSent++;

            string response = await scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { DeadlineCancellationToken = deadline.Token });

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 0, actual: userMessagesSent,
                message: "An elapsed deadline admits nothing: no user message is recorded.");
            Assert.AreEqual(expected: 0, actual: orchestrator.Calls,
                message: "The service must not be called for a turn that is already over.");
            Assert.AreEqual(expected: 1, actual: scope.Panel.TimeoutCalls,
                message: "The host's timeout is presented exactly once.");
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [Test]
        public async Task StringApi_CallerAlreadyCancelled_DoesNothing()
        {
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            using CancellationTokenSource caller = new();
            caller.Cancel();
            int userMessagesSent = 0;
            scope.Panel.OnUserMessageSent += _ => userMessagesSent++;

            string response = await scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions(),
                cancellationToken: caller.Token);

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 0, actual: userMessagesSent);
            Assert.AreEqual(expected: 0, actual: orchestrator.Calls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls,
                message: "A caller that already cancelled asked for silence.");
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [Test]
        public async Task DisposedDeadlineSource_NeverLeavesTheRequestSourcePublished()
        {
            // WHY: the request source was published to _activeRequestCts before the turn's try, and the host
            // deadline was linked to it right after. On a runtime where linking to a disposed source throws, the
            // turn escaped with that source neither disposed nor cleared and the panel never recovered. Whether the
            // runtime throws or lets the turn park, everything the turn owns must be released when it ends.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            using CancellationTokenSource caller = new();
            CancellationTokenSource deadline = new();
            CancellationToken disposedDeadline = deadline.Token;
            deadline.Dispose();

            try
            {
                // WHY: on the throwing runtime the turn ends as a logged provider failure; the log is not under test.
                LogAssert.ignoreFailingMessages = true;
                Task<string> turn = scope.Panel.SubmitMessageFromExternalAsync(
                    messageText: "help payload",
                    options: new CoreAiChatExternalSubmitOptions
                    {
                        AppendUserMessageToChat = false,
                        DeadlineCancellationToken = disposedDeadline
                    },
                    cancellationToken: caller.Token);
                if (await Task.WhenAny(turn, orchestrator.Started) == orchestrator.Started) caller.Cancel();

                Assert.IsNull(anObject: await turn);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.IsNull(anObject: GetActiveRequestSource(panel: scope.Panel),
                message: "The turn's finally must release the request source.");
            Assert.IsFalse(condition: scope.Panel.IsBusy);
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls,
                message: "A dead deadline source is not a timeout.");
        }

        [Test]
        public async Task StopOrAbandon_AfterDestroy_ArmsNoRootSource()
        {
            // WHY: StopAgent and AbandonCurrentTurn replaced the root source unconditionally. After OnDestroy had
            // released it they allocated a fresh one on a dead panel that nothing would ever cancel or dispose.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            Task<string> turn = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;
            scope.Panel.SimulateDestroy();
            Assert.IsNull(anObject: GetRootSource(panel: scope.Panel), message: "OnDestroy releases the root source.");

            scope.Panel.StopAgent();
            Assert.IsNull(anObject: GetRootSource(panel: scope.Panel),
                message: "A stop after destroy has nothing left to arm.");
            Assert.IsFalse(condition: scope.Panel.AbandonCurrentTurn(),
                message: "After destroy there is no turn left to abandon.");
            Assert.IsNull(anObject: GetRootSource(panel: scope.Panel));

            Assert.IsNull(anObject: await turn);
            Assert.IsFalse(condition: scope.Panel.AbandonCurrentTurn());
            Assert.IsNull(anObject: GetRootSource(panel: scope.Panel));
            Assert.IsNull(anObject: GetActiveRequestSource(panel: scope.Panel));
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task StopThenDestroy_LeavesNoSourceBehind_AndReachesNoHook(bool streaming)
        {
            // WHY: a stop followed by a scene change is the ordinary way a lesson ends. The stopped turn is stale,
            // so it reaches no hook; the stop released the request source and OnDestroy the root, so neither may
            // survive. Unity fails this test on any unexpected error log.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);
            Task<string> turn = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;

            scope.Panel.StopAgent();
            scope.Panel.SimulateDestroy();
            Assert.IsNull(anObject: await turn);

            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.StreamErrorCalls);
            Assert.IsNull(anObject: GetActiveRequestSource(panel: scope.Panel));
            Assert.IsNull(anObject: GetRootSource(panel: scope.Panel));
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [Test]
        public async Task StopThenResend_SecondTurnCompletesNormally_OnAFreshRootSource()
        {
            // WHY: stop + resend is the learner's usual retry. The stopped turn unwinds as stale while the new one
            // runs on the root source the stop replaced; the first must reach no hook and leave no busy state, the
            // second must answer.
            ParkedThenReplyOrchestrator orchestrator = new(reply: "second answer");
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            Task<string> first = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "first question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;
            CancellationTokenSource rootBefore = GetRootSource(panel: scope.Panel);
            Assert.IsNotNull(anObject: rootBefore);

            scope.Panel.StopAgent();
            Task<string> second = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "second question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            string response = await second;
            Assert.IsNull(anObject: await first);

            StringAssert.Contains(expected: "second answer", actual: response);
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.StreamErrorCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy);
            Assert.IsNull(anObject: GetActiveRequestSource(panel: scope.Panel));
            CancellationTokenSource rootAfter = GetRootSource(panel: scope.Panel);
            Assert.IsNotNull(anObject: rootAfter);
            Assert.AreNotSame(expected: rootBefore, actual: rootAfter,
                message: "The stop replaced the root source the first turn was linked to.");
            Assert.Throws<ObjectDisposedException>(() => { _ = rootBefore.Token; },
                message: "The replaced root was disposed.");
            Assert.IsFalse(condition: rootAfter.IsCancellationRequested);
        }

        [Test]
        public async Task StopWhileDisabled_ArmsNoRootSource_TheNextTurnCreatesItLazily()
        {
            // WHY: a stop on a disabled panel (a host that keeps the turn alive across OnDisable and then gives up
            // on it) replaced the root source too, on a lifecycle that was not there to own it. The root now stays
            // absent until the next turn asks GetOrCreateCancellationTokenSource for one.
            ParkedThenReplyOrchestrator orchestrator = new(reply: "answer after re-enable");
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            Task<string> first = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "first question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;

            SetLifecycleActive(panel: scope.Panel, active: false);
            scope.Panel.StopAgent();
            Assert.IsNull(anObject: await first);
            Assert.IsNull(anObject: GetRootSource(panel: scope.Panel),
                message: "A disabled panel has no lifecycle to own a new root source.");
            Assert.IsFalse(condition: scope.Panel.IsBusy);

            SetLifecycleActive(panel: scope.Panel, active: true);
            string response = await scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "second question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            StringAssert.Contains(expected: "answer after re-enable", actual: response);
            Assert.IsNotNull(anObject: GetRootSource(panel: scope.Panel),
                message: "The next turn created the root source it needed.");
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task UiStop_ReachesNeitherTheTimeoutNorTheCancelledHook(bool streaming)
        {
            // WHY: 7.44.0 documents a user stop as a superseded turn that reaches neither ResolveTimeoutMessage nor
            // ResolveCancelledMessage - a host counting hook calls never sees its own stops. StopAgent() is the
            // Stop button's path (StopActiveGeneration).
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);
            Task turn = (Task)typeof(CoreAiChatPanel)
                .GetMethod(name: "SendToAIFromUiAsync", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: scope.Panel, parameters: new object[] { "typed question" });
            await orchestrator.Started;

            scope.Panel.StopAgent();
            await turn;

            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls, message: "A user stop is not a timeout.");
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls,
                message: "A user stop is a superseded turn, not a cancelled one.");
            Assert.AreEqual(expected: 0, actual: scope.Panel.StreamErrorCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy);
            Assert.IsNull(anObject: GetActiveRequestSource(panel: scope.Panel));
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task DestroyMidTurn_TheTurnAloneDisposesItsRequestSource(bool streaming)
        {
            // WHY: 7.44.1 made the turn's finally the single owner of the request source. OnDestroy only cancels it;
            // disposing there turned the unwinding turn's cancellation into ObjectDisposedException.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);
            Task<string> turn = scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;
            CancellationTokenSource active = GetActiveRequestSource(panel: scope.Panel);
            Assert.IsNotNull(anObject: active);

            scope.Panel.SimulateDestroy();
            Assert.IsTrue(condition: active.IsCancellationRequested, message: "OnDestroy cancels the active request.");
            if (!turn.IsCompleted)
                Assert.DoesNotThrow(() => { _ = active.Token; },
                    message: "OnDestroy must not dispose the request source: the turn is still unwinding on it.");

            Assert.IsNull(anObject: await turn);
            Assert.Throws<ObjectDisposedException>(() => { _ = active.Token; },
                message: "The turn's finally disposes the request source it created.");
            Assert.IsNull(anObject: GetActiveRequestSource(panel: scope.Panel));
            Assert.AreEqual(expected: 1, actual: scope.Panel.CancelledCalls);
        }

        private static CancellationTokenSource GetActiveRequestSource(CoreAiChatPanel panel)
        {
            return (CancellationTokenSource)typeof(CoreAiChatPanel)
                .GetField(name: "_activeRequestCts", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(obj: panel);
        }

        private static CancellationTokenSource GetRootSource(CoreAiChatPanel panel)
        {
            return (CancellationTokenSource)typeof(CoreAiChatPanel)
                .GetField(name: "_cts", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(obj: panel);
        }

        /// <summary>EditMode runs no lifecycle callbacks; this is the flag OnEnable / OnDisable flip.</summary>
        private static void SetLifecycleActive(CoreAiChatPanel panel, bool active)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: "_lifecycleActive", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: panel, value: active);
        }

        [Test]
        public async Task ResultApi_DeadlineAlreadyElapsed_IsRejectedAsTimeout()
        {
            using PanelScope scope = NewPanel(orchestrator: new ParkedOrchestrator(), streaming: true);
            using CancellationTokenSource deadline = new();
            deadline.Cancel();

            CoreAiChatExternalSubmitResult result = await scope.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions
                {
                    AppendUserMessageToChat = false,
                    DeadlineCancellationToken = deadline.Token
                });

            Assert.IsFalse(condition: result.Admitted);
            Assert.AreEqual(expected: CoreAiChatExternalSubmitRejection.Cancelled, actual: result.Rejection);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.Completion.ErrorCode);
        }

        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: true)]
        [TestCase(arg1: false, arg2: true)]
        public async Task PanelDestroyedMidTurn_EndsAsACancellation_WithoutADisposedSourceError(
            bool streaming,
            bool external)
        {
            // WHY: 7.44.0 read the request source's Token in the turn's catch, and OnDestroy had already
            // disposed that source - a scene change mid-turn became ObjectDisposedException, logged as an error
            // (Unity fails this test on any unexpected error log) instead of an ordinary cancellation.
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);

            Task turn = external
                ? scope.Panel.SubmitMessageFromExternalAsync(
                    messageText: "help payload",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false })
                : (Task)typeof(CoreAiChatPanel)
                    .GetMethod(name: "SendToAIFromUiAsync",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(obj: scope.Panel, parameters: new object[] { "typed question" });
            await orchestrator.Started;
            scope.Panel.SimulateDestroy();
            await turn;

            Assert.AreEqual(expected: 1, actual: scope.Panel.CancelledCalls,
                message: "Destroying the panel stops the turn: a cancellation.");
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.StreamErrorCalls);
            Assert.IsFalse(condition: scope.Panel.IsBusy);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task ResultApi_PanelDestroyedMidTurn_ReportsCancelled(bool streaming)
        {
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: streaming);

            Task<CoreAiChatExternalSubmitResult> turn = scope.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            await orchestrator.Started;
            scope.Panel.SimulateDestroy();
            CoreAiChatExternalSubmitResult result = await turn;

            Assert.IsTrue(condition: result.Admitted);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.Completion.ErrorCode,
                message: "Not ProviderError: the turn was stopped, it did not fail.");
            StringAssert.DoesNotContain(expected: "disposed", actual: result.Completion.Error ?? "");
        }

        private static bool GetPanelFlag(CoreAiChatPanel panel, string fieldName)
        {
            return (bool)typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(obj: panel);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task LibraryTimeout_ReachesTimeoutHookOnce(bool streaming)
        {
            using PanelScope scope =
                NewPanel(orchestrator: new ThrowingOrchestrator(failure: new LlmOperationTimeoutException()),
                    streaming: streaming);

            string response = await scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 1, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
        }

        [Test]
        public async Task CancellationFromElsewhere_WithLiveCallerToken_IsNotATimeout()
        {
            // WHY: CoreAi.StopAgent or a cancellation scope stops the orchestrator without touching the
            // panel's token; the resulting bare OperationCanceledException is still a cancellation.
            using PanelScope scope =
                NewPanel(orchestrator: new ThrowingOrchestrator(failure: new OperationCanceledException()),
                    streaming: true);

            string response = await scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 1, actual: scope.Panel.CancelledCalls);
        }

        [Test]
        public async Task TerminalTimeoutChunk_ReachesTimeoutHook_NotTheStreamErrorHook()
        {
            using PanelScope scope = NewPanel(orchestrator: new ChunkOrchestrator(terminal: new LlmStreamChunk
            {
                IsDone = true,
                Error = "LLM request timed out.",
                ErrorCode = LlmErrorCode.Timeout
            }), streaming: true);

            string response = await scope.Panel.SubmitMessageFromExternalAsync(
                messageText: "question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.IsNull(anObject: response);
            Assert.AreEqual(expected: 1, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.StreamErrorCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
        }

        [Test]
        public async Task HostTimeoutText_IsShownAsReturned_WithoutTheEndpointPrefix()
        {
            // WHY: 7.62 prefixed every timeout bubble with the endpoint description, including the text a host
            // returned from ResolveTimeoutMessage; a game showed "host default (...) - <its own notice>" to players and
            // could no longer recognise its own notice.
            GameObject go = new(name: "CoreAiChatPanel_HostTimeoutText_Test");
            try
            {
                PanelWithHostTimeoutText panel = go.AddComponent<PanelWithHostTimeoutText>();
                panel.SetActorIdentityProvider(
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "interruption-panel-test"));
                SetLifecycleActive(panel: panel, active: true);
                panel.AttachFeed();
                panel.ChatService = new CoreAiChatService(
                    orchestrator: new ChunkOrchestrator(terminal: new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = "LLM request timed out.",
                        ErrorCode = LlmErrorCode.Timeout
                    }),
                    settings: new StubSettings { EnableStreaming = true });

                await panel.SubmitMessageFromExternalAsync(
                    messageText: "question",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                Assert.AreEqual(expected: 1, actual: panel.TimeoutCalls);
                CollectionAssert.Contains(collection: panel.AssistantBubbles,
                    actual: PanelWithHostTimeoutText.HostText,
                    message: "The host's own timeout text must reach the transcript unchanged.");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public async Task TerminalProviderErrorChunk_StillReachesTheStreamErrorHook()
        {
            using PanelScope scope = NewPanel(orchestrator: new ChunkOrchestrator(terminal: new LlmStreamChunk
            {
                IsDone = true,
                Error = "HTTP 500",
                ErrorCode = LlmErrorCode.ProviderError
            }), streaming: true);

            try
            {
                // WHY: a provider failure is logged as an error on purpose; the log line is not under test.
                LogAssert.ignoreFailingMessages = true;
                await scope.Panel.SubmitMessageFromExternalAsync(
                    messageText: "question",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.AreEqual(expected: 1, actual: scope.Panel.StreamErrorCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.TimeoutCalls);
            Assert.AreEqual(expected: 0, actual: scope.Panel.CancelledCalls);
        }

        [Test]
        public async Task ResultApi_CallerCancellation_ReportsCancelledNotTimeout()
        {
            ParkedOrchestrator orchestrator = new();
            using PanelScope scope = NewPanel(orchestrator: orchestrator, streaming: true);
            using CancellationTokenSource caller = new();

            Task<CoreAiChatExternalSubmitResult> turn = scope.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "help payload",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: caller.Token);
            await orchestrator.Started;
            caller.Cancel();
            CoreAiChatExternalSubmitResult result = await turn;

            Assert.IsTrue(condition: result.Admitted);
            Assert.IsFalse(condition: result.Completion.Ok);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.Completion.ErrorCode);
        }

        [Test]
        public async Task ResultApi_LibraryTimeout_ReportsTimeout()
        {
            using PanelScope scope =
                NewPanel(orchestrator: new ThrowingOrchestrator(failure: new LlmOperationTimeoutException()),
                    streaming: true);

            CoreAiChatExternalSubmitResult result = await scope.Panel.SubmitMessageFromExternalResultAsync(
                messageText: "question",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.IsTrue(condition: result.Admitted);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.Completion.ErrorCode);
        }

        private readonly struct PanelScope : IDisposable
        {
            public readonly GameObject Go;
            public readonly PanelProbe Panel;

            public PanelScope(GameObject go, PanelProbe panel)
            {
                Go = go;
                Panel = panel;
            }

            public void Dispose()
            {
                Object.DestroyImmediate(obj: Go);
            }
        }

        private static PanelScope NewPanel(IAiOrchestrationService orchestrator, bool streaming)
        {
            GameObject go = new(name: "CoreAiChatPanel_Interruption_Test");
            PanelProbe panel = go.AddComponent<PanelProbe>();
            panel.SetActorIdentityProvider(
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "interruption-panel-test"));
            // WHY: plain EditMode tests do not run the MonoBehaviour lifecycle; see CoreAiChatPanelBusyApiEditModeTests.
            SetLifecycleActive(panel: panel, active: true);
            panel.ChatService = new CoreAiChatService(
                orchestrator: orchestrator,
                settings: new StubSettings { EnableStreaming = streaming });
            return new PanelScope(go: go, panel: panel);
        }

        /// <summary>
        /// A panel over the real <see cref="AiOrchestrator"/>, so the outcome it records into
        /// <paramref name="metrics"/> is the production attribution, not a fake's.
        /// </summary>
        private static PanelScope NewPanelWithRealOrchestrator(
            ILlmClient llm,
            IAiOrchestrationMetrics metrics,
            bool streaming)
        {
            const string roleId = "interruption-metrics";
            StubSettings settings = new() { EnableStreaming = streaming };
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: roleId, enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 10);
            policy.DisableMemoryTool(roleId: roleId);
            policy.SetToolsForRole(roleId: roleId, tools: Array.Empty<ILlmTool>());
            LocalActorIdentityProvider identity = new(actorId: "interruption-panel-test");
            AiOrchestrator orchestrator = new(
                authority: new SoloAuthorityHost(), llm: llm, commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new NullAgentMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: metrics,
                settings: settings, actorIdentityProvider: identity);

            GameObject go = new(name: "CoreAiChatPanel_Interruption_Metrics_Test");
            PanelProbe panel = go.AddComponent<PanelProbe>();
            panel.SetRuntimeOptions(options: new CoreAiChatOptions { RoleId = roleId, EnableStreaming = true });
            panel.SetActorIdentityProvider(actorIdentityProvider: identity);
            SetLifecycleActive(panel: panel, active: true);
            panel.ChatService =
                new CoreAiChatService(orchestrator: orchestrator, memoryPolicy: policy, settings: settings);
            return new PanelScope(go: go, panel: panel);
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
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 0;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming { get; set; } = true;
        }

        /// <summary>Starts a turn and waits until it is cancelled; <see cref="Started"/> marks the wait.</summary>
        private sealed class ParkedOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            private readonly TaskCompletionSource<bool> _started =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Started => _started.Task;

            /// <summary>How many turns reached the orchestrator at all.</summary>
            public int Calls { get; private set; }

            /// <summary>The request of the last turn, with the tokens the service put on it.</summary>
            public AiTaskRequest LastRequest { get; private set; }

            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                Observe(request: request);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                return "unreachable";
            }

            public async Task<LlmCompletionResult> RunTaskResultAsync(
                AiTaskRequest request,
                CancellationToken ct = default)
            {
                Observe(request: request);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                return new LlmCompletionResult { Ok = true, Content = "unreachable" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                Calls++;
                LastRequest = request;
                yield return new LlmStreamChunk { Text = "partial" };
                _started.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            private void Observe(AiTaskRequest request)
            {
                Calls++;
                LastRequest = request;
                _started.TrySetResult(result: true);
            }
        }

        /// <summary>Parks the first turn until it is cancelled; every later turn answers with <c>reply</c>.</summary>
        private sealed class ParkedThenReplyOrchestrator : IAiOrchestrationService
        {
            private readonly string _reply;

            private readonly TaskCompletionSource<bool> _started =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private int _calls;

            public ParkedThenReplyOrchestrator(string reply)
            {
                _reply = reply;
            }

            public Task Started => _started.Task;

            public async Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                if (++_calls > 1) return _reply;

                _started.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                return "unreachable";
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                if (++_calls > 1)
                {
                    await Task.Yield();
                    yield return new LlmStreamChunk { Text = _reply };
                    yield return new LlmStreamChunk { IsDone = true };
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "partial" };
                _started.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: ct);
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        /// <summary>The model that never answers: parks until its token is cancelled; <see cref="Started"/> marks the wait.</summary>
        private sealed class ParkedLlmClient : ILlmClient
        {
            private readonly TaskCompletionSource<bool> _started =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Started => _started.Task;

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                _started.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                return new LlmCompletionResult { Ok = true, Content = "unreachable" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                _started.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                yield return new LlmStreamChunk { Text = "unreachable", IsDone = true };
            }
        }

        private sealed class TestSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class TestTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        private sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private sealed class ThrowingOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            private readonly Exception _failure;

            public ThrowingOrchestrator(Exception failure)
            {
                _failure = failure;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromException<string>(exception: _failure);
            }

            public Task<LlmCompletionResult> RunTaskResultAsync(
                AiTaskRequest request,
                CancellationToken ct = default)
            {
                return Task.FromException<LlmCompletionResult>(exception: _failure);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                await Task.Yield();
                throw _failure;
#pragma warning disable CS0162 // unreachable code: needed only so the compiler treats this as an iterator.
                yield break;
#pragma warning restore CS0162
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class ChunkOrchestrator : IAiOrchestrationService, IAiTaskResultService
        {
            private readonly LlmStreamChunk _terminal;

            public ChunkOrchestrator(LlmStreamChunk terminal)
            {
                _terminal = terminal;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public Task<LlmCompletionResult> RunTaskResultAsync(
                AiTaskRequest request,
                CancellationToken ct = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = _terminal.ErrorCode,
                    Error = _terminal.Error
                });
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                await Task.Yield();
                yield return _terminal;
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
