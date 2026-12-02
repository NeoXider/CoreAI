using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers the v2.4.0 public busy contract on <see cref="CoreAiChatPanel"/>:
    /// <c>IsBusy</c>, <c>BusyStateChanged</c>, <c>CurrentTurnGeneration</c>, <c>ToolRoundStarted</c>
    /// and <c>ResetBusyStateWithoutCancellation</c>.
    /// External hosts (a consumer's submit-unlock gate) used to read the private flags via
    /// reflection - these tests pin the contract so we never silently regress it.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatPanelBusyApiEditModeTests
    {
        private sealed class HeldToolDisplayPanel : CoreAiChatPanel
        {
            public readonly UniTaskCompletionSource Dispatch = new();
            protected override UniTask SwitchToToolDisplayThreadAsync() => Dispatch.Task;
        }

        [Test]
        public async Task RoleSwitch_DropsDelayedToolLineAndRecoveryResult()
        {
            using PanelCtx ctx = NewPanel(holdToolDisplay: true);
            HeldToolDisplayPanel panel = (HeldToolDisplayPanel)ctx.Panel;
            panel.SetRuntimeOptions(options: new CoreAiChatOptions
                { RoleId = BuiltInAgentRoleIds.Agent, WelcomeMessage = "", ShowToolCallsInChat = true });
            ScrollView scroll = new();
            SetField(panel: panel, fieldName: "MessageScroll", value: scroll);
            panel.AddMessage(text: "Original transcript", isUser: true);
            typeof(CoreAiChatPanel).GetMethod(name: "OnToolExecutedChatDisplay",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: panel, parameters: new object[] { BuiltInAgentRoleIds.Agent, "late_tool", null, null });
            TaskCompletionSource<CoreAiRoutingUiResult> recovery = new();
            System.Func<Task<CoreAiRoutingUiResult>> select = () => recovery.Task;
            UniTask pending = (UniTask)typeof(CoreAiChatPanel).GetMethod(name: "CompleteEndpointRecoveryAsync",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: panel, parameters: new object[] { select, CancellationToken.None });

            SetField(panel: panel, fieldName: "_activeRoleId", value: BuiltInAgentRoleIds.PlainChat);
            typeof(CoreAiChatPanel).GetMethod(name: "HydrateStartupMessagesFromStore",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(obj: panel, parameters: null);
            panel.Dispatch.TrySetResult();
            recovery.TrySetResult(result: new CoreAiRoutingUiResult(ok: true, message: "Late recovery"));
            await pending;

            Assert.AreEqual(expected: 0, actual: scroll.contentContainer.childCount);
            Assert.IsNull(anObject: GetStringField(panel: panel, fieldName: "_lastToolNameInTurn"));
        }

        [Test]
        public void IsBusy_ReflectsAnySetFlag()
        {
            using PanelCtx ctx = NewPanel();

            Assert.IsFalse(condition: ctx.Panel.IsBusy, message: "fresh panel should be idle");

            foreach (string flag in new[] { "_isSending", "_isStreaming", "_isStopping", "_isClearing" })
            {
                SetFlag(panel: ctx.Panel, fieldName: flag, value: true);
                Assert.IsTrue(condition: ctx.Panel.IsBusy, message: $"IsBusy must be true when {flag} is set");
                SetFlag(panel: ctx.Panel, fieldName: flag, value: false);
                Assert.IsFalse(condition: ctx.Panel.IsBusy, message: $"IsBusy must be false after {flag} cleared");
            }
        }

        [Test]
        public void BusyStateChanged_FiresOnTransitionsOnly()
        {
            using PanelCtx ctx = NewPanel();
            List<bool> events = new();
            ctx.Panel.BusyStateChanged += b => events.Add(item: b);

            // Idle -> sending: one true.
            SetFlag(panel: ctx.Panel, fieldName: "_isSending", value: true);
            InvokeUpdateSendButton(panel: ctx.Panel);
            // Add a second flag while already busy: must NOT fire again.
            SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: true);
            InvokeUpdateSendButton(panel: ctx.Panel);
            // Clear one flag, the other still set: still busy, no new event.
            SetFlag(panel: ctx.Panel, fieldName: "_isSending", value: false);
            InvokeUpdateSendButton(panel: ctx.Panel);
            // Clear the last flag: one false.
            SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: false);
            InvokeUpdateSendButton(panel: ctx.Panel);

            CollectionAssert.AreEqual(expected: new[] { true, false }, actual: events);
        }

        [Test]
        public void ResetBusyStateWithoutCancellation_ClearsAllFlagsAndFiresChange()
        {
            using PanelCtx ctx = NewPanel();
            List<bool> events = new();
            ctx.Panel.BusyStateChanged += b => events.Add(item: b);

            SetFlag(panel: ctx.Panel, fieldName: "_isSending", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isStopping", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isClearing", value: true);
            InvokeUpdateSendButton(panel: ctx.Panel); // publishes initial true
            Assert.IsTrue(condition: ctx.Panel.IsBusy);

            ctx.Panel.ResetBusyStateWithoutCancellation();

            Assert.IsFalse(condition: ctx.Panel.IsBusy);
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isSending"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isStreaming"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isStopping"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isClearing"));
            CollectionAssert.Contains(collection: events, actual: false);
        }

        [Test]
        public void CurrentTurnGeneration_StartsAtZero()
        {
            using PanelCtx ctx = NewPanel();
            Assert.AreEqual(expected: 0, actual: ctx.Panel.CurrentTurnGeneration);
        }

        [Test]
        public async Task CurrentTurnGeneration_IncrementsOnEachTurn()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.ChatService = new CoreAiChatService(
                orchestrator: new FakeTurnOrchestrator("first", "second"),
                settings: new StubSettings { EnableStreaming = false });

            Assert.AreEqual(expected: 0, actual: ctx.Panel.CurrentTurnGeneration);

            string? first = await ctx.Panel.SubmitMessageFromExternalAsync(
                messageText: "hello",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            Assert.AreEqual(expected: 1, actual: ctx.Panel.CurrentTurnGeneration);
            Assert.AreEqual(expected: "first", actual: first);

            string? second = await ctx.Panel.SubmitMessageFromExternalAsync(
                messageText: "world",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });
            Assert.AreEqual(expected: 2, actual: ctx.Panel.CurrentTurnGeneration);
            Assert.AreEqual(expected: "second", actual: second);
        }

        [Test]
        public async Task ToolRoundStarted_FiresWhenStreamingToolHintAppearsAfterVisibleText()
        {
            using PanelCtx ctx = NewPanel();

            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                ShowToolCallsInChat = false
            });
            (int Iter, string Tool)? captured = null;
            ctx.Panel.ToolRoundStarted += (iter, toolName) => captured = (iter, toolName);

            typeof(CoreAiChatPanel)
                .GetMethod(name: "TryRegisterToolCallChatDisplay",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: ctx.Panel, parameters: null);

            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: new FakeStreamingOrchestrator(
                        chunks: new[]
                        {
                            new LlmStreamChunk { Text = "A" },
                            new LlmStreamChunk
                            {
                                BufferedStreamingNoToolBinding = true,
                                BufferedStreamingUseToolProgressHint = true
                            },
                            new LlmStreamChunk { IsDone = true }
                        }),
                    settings: new StubSettings { EnableStreaming = true });

                // Any in-turn tool execution (even if chat bubbles are hidden) must be remembered for ToolRoundStarted.
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "OnToolExecutedChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "SmartChat", "inventory_use", null, null });

                string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "hello",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                Assert.AreEqual(expected: 2, actual: captured?.Iter);
                Assert.AreEqual(expected: "inventory_use", actual: captured?.Tool);
                Assert.AreEqual(expected: "A", actual: response);
            }
            finally
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TryUnregisterToolCallChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: null);

                ctx.Panel.ClearRuntimeOptions();
            }
        }

        [Test]
        public async Task ToolRoundStarted_DoesNotFireForHintBeforeVisibleText()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                ShowToolCallsInChat = false
            });
            (int Iter, string Tool)? captured = null;
            ctx.Panel.ToolRoundStarted += (iter, toolName) => captured = (iter, toolName);

            typeof(CoreAiChatPanel)
                .GetMethod(name: "TryRegisterToolCallChatDisplay",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: ctx.Panel, parameters: null);

            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: new FakeTimedStreamingOrchestrator(
                        chunks: new[]
                        {
                            (new LlmStreamChunk
                            {
                                BufferedStreamingNoToolBinding = true,
                                BufferedStreamingUseToolProgressHint = true
                            }, 0),
                            (new LlmStreamChunk { Text = "A" }, 0),
                            (new LlmStreamChunk { IsDone = true }, 0)
                        }),
                    settings: new StubSettings { EnableStreaming = true });

                typeof(CoreAiChatPanel)
                    .GetMethod(name: "OnToolExecutedChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "SmartChat", "inventory_use", null, null });

                string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "hello",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                Assert.IsNull(anObject: captured);
                Assert.AreEqual(expected: "A", actual: response);
            }
            finally
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TryUnregisterToolCallChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: null);

                ctx.Panel.ClearRuntimeOptions();
            }
        }

        [Test]
        public async Task StreamGapWarn_LogsAfterLongPauseInStreaming()
        {
            using PanelCtx ctx = NewPanel();
            LogAssert.Expect(
                type: LogType.Warning,
                message: new System.Text.RegularExpressions.Regex(
                    pattern: @".*\[CoreAiChatPanel\] Stream gap .* before chunk: .*"));

            ctx.Panel.ChatService = new CoreAiChatService(
                orchestrator: new FakeTimedStreamingOrchestrator(
                    chunks: new[]
                    {
                        (new LlmStreamChunk { Text = "A" }, 0),
                        (new LlmStreamChunk { Text = "B" }, 5500),
                        (new LlmStreamChunk { IsDone = true }, 0)
                    }),
                settings: new StubSettings { EnableStreaming = true });

            string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                messageText: "hello",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

            Assert.AreEqual(expected: "AB", actual: response);
        }

        [Test]
        public void ToolRoundStarted_ManualInvocation_DeliversIterationAndToolName()
        {
            using PanelCtx ctx = NewPanel();
            (int Iter, string Tool)? captured = null;
            ctx.Panel.ToolRoundStarted += (iter, name) => captured = (iter, name);

            // Simulate the boundary path the streaming pump takes.
            typeof(CoreAiChatPanel)
                .GetMethod(name: "RaiseToolRoundStarted", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: ctx.Panel, parameters: new object[] { 2, "advance_lesson" });

            Assert.IsTrue(condition: captured.HasValue);
            Assert.AreEqual(expected: 2, actual: captured!.Value.Iter);
            Assert.AreEqual(expected: "advance_lesson", actual: captured.Value.Tool);
        }

        [Test]
        public void OnToolExecuted_TracksToolNameEvenWhenToolCallsHidden()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                ShowToolCallsInChat = false
            });
            // Subscribe exactly as production code does: always subscribes now, even when tool bubbles are disabled.
            typeof(CoreAiChatPanel)
                .GetMethod(name: "TryRegisterToolCallChatDisplay",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: ctx.Panel, parameters: null);

            try
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "OnToolExecutedChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "SmartChat", "inventory_use", null, null });

                Assert.AreEqual(expected: "inventory_use",
                    actual: GetStringField(panel: ctx.Panel, fieldName: "_lastToolNameInTurn"));
            }
            finally
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TryUnregisterToolCallChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: null);

                ctx.Panel.ClearRuntimeOptions();
            }
        }

        [Test]
        public void OnToolExecuted_TracksToolNameForNullConfigDefaultRole()
        {
            using PanelCtx ctx = NewPanel();

            typeof(CoreAiChatPanel)
                .GetField(name: "config", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: ctx.Panel, value: null);

            typeof(CoreAiChatPanel)
                .GetMethod(name: "TryRegisterToolCallChatDisplay",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: ctx.Panel, parameters: null);

            try
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "OnToolExecutedChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "SmartChat", "advance_lesson", null, null });

                Assert.AreEqual(expected: "advance_lesson",
                    actual: GetStringField(panel: ctx.Panel, fieldName: "_lastToolNameInTurn"));
            }
            finally
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TryUnregisterToolCallChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: null);
            }
        }

        [Test]
        public void OnToolExecuted_DoesNotTrackToolNameForRoleMismatch()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                ShowToolCallsInChat = false
            });
            typeof(CoreAiChatPanel)
                .GetMethod(name: "TryRegisterToolCallChatDisplay",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: ctx.Panel, parameters: null);

            try
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "OnToolExecutedChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "OtherRole", "inventory_use", null, null });

                Assert.IsNull(anObject: GetField<string>(panel: ctx.Panel, fieldName: "_lastToolNameInTurn"));
            }
            finally
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TryUnregisterToolCallChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: null);

                ctx.Panel.ClearRuntimeOptions();
            }
        }

        [Test]
        public void ResetBusyStateWithoutCancellation_DoesNotCancelActiveRequest()
        {
            using PanelCtx ctx = NewPanel();
            CancellationTokenSource cts = new();
            SetField(panel: ctx.Panel, fieldName: "_activeRequestCts", value: cts);
            SetFlag(panel: ctx.Panel, fieldName: "_isSending", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isStopping", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isClearing", value: true);

            ctx.Panel.ResetBusyStateWithoutCancellation();

            Assert.IsFalse(condition: cts.IsCancellationRequested);
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isSending"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isStreaming"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isStopping"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isClearing"));
        }

        /// <summary>
        /// Direct unit coverage for the mechanics <see cref="CoreAiChatPanel.AbandonCurrentTurn"/> must
        /// perform when a turn is genuinely in flight: the active request CTS gets cancelled (so the host
        /// never keeps burning provider tokens for a call it already gave up on), the turn generation
        /// moves forward, and busy state comes back to idle - all without touching a real chat service.
        /// </summary>
        [Test]
        public void AbandonCurrentTurn_WhenBusyFlagsSetManually_CancelsRequestResetsBusyAndReturnsTrue()
        {
            using PanelCtx ctx = NewPanel();
            CancellationTokenSource activeRequestCts = new();
            SetField(panel: ctx.Panel, fieldName: "_activeRequestCts", value: activeRequestCts);
            SetFlag(panel: ctx.Panel, fieldName: "_isSending", value: true);
            SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: true);

            int generationBefore = ctx.Panel.CurrentTurnGeneration;

            bool wasInProgress = ctx.Panel.AbandonCurrentTurn();

            Assert.IsTrue(condition: wasInProgress, message: "a turn was in flight (sending+streaming) when abandoned");
            Assert.Greater(arg1: ctx.Panel.CurrentTurnGeneration, arg2: generationBefore,
                message: "turn generation must move forward so any still-unwinding turn becomes stale");
            Assert.IsTrue(condition: activeRequestCts.IsCancellationRequested,
                message: "the in-flight request must be cancelled, not left running to burn provider tokens");
            Assert.IsFalse(condition: ctx.Panel.IsBusy, message: "busy state must be reset to idle");
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isSending"));
            Assert.IsFalse(condition: GetFlag(panel: ctx.Panel, fieldName: "_isStreaming"));
        }

        [Test]
        public void AbandonCurrentTurn_WhenNoTurnInFlight_ReturnsFalseAndDoesNotThrow()
        {
            using PanelCtx ctx = NewPanel();

            bool wasInProgress = true;
            Assert.DoesNotThrow(() => wasInProgress = ctx.Panel.AbandonCurrentTurn());

            Assert.IsFalse(condition: wasInProgress, message: "nothing was in flight, so there was nothing to abandon");
            Assert.IsFalse(condition: ctx.Panel.IsBusy, message: "must still leave the panel in a clean idle state");
        }

        /// <summary>
        /// Regression for the original defect: a host watchdog fires before the actual HTTP call fails,
        /// calls <see cref="CoreAiChatPanel.AbandonCurrentTurn"/> and shows its own "no answer" message,
        /// then the real request eventually fails on its own (simulated here by
        /// <see cref="FakeLateFailureOrchestrator"/>, which ignores the cancellation token to stand in
        /// for a provider call that had not yet observed it). Before this fix the panel's own turn was
        /// still "current" (nothing had moved <c>_currentTurnGeneration</c>), so its <c>catch (Exception)</c>
        /// path appended a second, redundant error bubble on top of the host's message. With
        /// <see cref="CoreAiChatPanel.AbandonCurrentTurn"/> bumping the generation up front, the late
        /// failure must be recognised as stale and must not touch the transcript at all.
        /// </summary>
        [Test]
        public async Task AbandonCurrentTurn_LateFailureAfterAbandon_DoesNotAppendDuplicateErrorMessage()
        {
            using PanelCtx ctx = NewPanel();
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ScrollView scroll =
                    CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);

                FakeLateFailureOrchestrator orchestrator = new();
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });

                Task<string> turnTask = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "hello",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                // Let the streaming request genuinely start (busy flags set, request in flight) before
                // abandoning it - otherwise this would not exercise the "turn was really running" path.
                await orchestrator.Started;
                Assert.IsTrue(condition: ctx.Panel.IsRequestInProgress,
                    message: "precondition: the turn must be running");

                bool wasInProgress = ctx.Panel.AbandonCurrentTurn();
                Assert.IsTrue(condition: wasInProgress);
                Assert.IsFalse(condition: ctx.Panel.IsBusy,
                    message: "AbandonCurrentTurn must unlock the UI immediately");
                const string watchdog = "Error: No answer arrived before the host deadline.";
                ctx.Panel.AddMessage(text: watchdog, isUser: false);
                List<VisualElement> visibleBeforeFailure = new(collection: scroll.contentContainer.Children());
                Assert.IsTrue(condition: scroll.Query<Label>().ToList().Exists(match: label => label.text == watchdog));

                // The abandoned turn still reports its failure to the console — swallowing it would hide
                // real provider errors. What must not happen is a second bubble in the transcript, which
                // is what this test pins; the console line is expected, so it must not fail the run.
                LogAssert.ignoreFailingMessages = true;

                // Now let the "real" request fail, well after the local watchdog already gave up on it.
                orchestrator.FailNow();
                string? result = await turnTask;

                Assert.IsNull(anObject: result, message: "an abandoned turn must not resolve to assistant text");
                CollectionAssert.AreEqual(expected: visibleBeforeFailure, actual: scroll.contentContainer.Children(),
                    message: "a stale provider error must leave the startup rows and the host's error untouched");
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;

                if (panelHost != null) Object.DestroyImmediate(obj: panelHost);

                if (panelSettings != null) Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public async Task ToolRoundStarted_DoesNotFireForVisibleHintWithoutToolProgressFlag()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                RoleId = "SmartChat",
                ShowToolCallsInChat = false
            });
            (int Iter, string Tool)? captured = null;
            ctx.Panel.ToolRoundStarted += (iter, toolName) => captured = (iter, toolName);

            typeof(CoreAiChatPanel)
                .GetMethod(name: "TryRegisterToolCallChatDisplay",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: ctx.Panel, parameters: null);

            try
            {
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: new FakeStreamingOrchestrator(
                        chunks: new[]
                        {
                            new LlmStreamChunk { Text = "A" },
                            new LlmStreamChunk
                            {
                                BufferedStreamingNoToolBinding = true,
                                BufferedStreamingUseToolProgressHint = false
                            },
                            new LlmStreamChunk { Text = "B" },
                            new LlmStreamChunk { IsDone = true }
                        }),
                    settings: new StubSettings { EnableStreaming = true });

                // Streaming hint without `UseToolProgressHint` must not start a tool-round UI event.
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "OnToolExecutedChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: new object[] { "SmartChat", "inventory_use", null, null });

                string? response = await ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "hello",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                Assert.IsNull(anObject: captured);
                Assert.AreEqual(expected: "AB", actual: response);
            }
            finally
            {
                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TryUnregisterToolCallChatDisplay",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(obj: ctx.Panel, parameters: null);

                ctx.Panel.ClearRuntimeOptions();
            }
        }

        /// <summary>
        /// Pins the latent stale-turn invariant: clean only bubbles owned by the abandoned turn and never
        /// remove <see cref="CoreAiChatPanel.StreamingActiveUssClassName"/> from its live successor.
        /// </summary>
        [Test]
        public async Task SupersededTurn_CleansOwnBubbleWithoutTouchingSuccessorBubble()
        {
            using PanelCtx ctx = NewPanel();
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ScrollView scroll =
                    CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);

                FakeGatedStreamOrchestrator orchestrator = new();
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = true });

                Task<string> turnTask = ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: "вопрос",
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                await orchestrator.BubbleRendered;
                Assert.AreEqual(expected: 1, actual: CountActiveStreamingBubbles(root: scroll),
                    message: "precondition: the turn must be streaming into an open bubble");
                Label staleBubble = scroll.Query<Label>(
                    className: CoreAiChatPanel.StreamingActiveUssClassName).First();

                // WHY: a newer turn takes over. Moving the turn generation is exactly what the start of
                // RunAgentTurnAsync does, and it is what makes the running turn stale.
                BumpTurnGeneration(panel: ctx.Panel);
                Label successorBubble = new(text: "ответ нового хода");
                successorBubble.AddToClassList(className: CoreAiChatPanel.StreamingActiveUssClassName);
                scroll.Add(child: successorBubble);
                SetField(panel: ctx.Panel, fieldName: "_streamingLabel", value: successorBubble);

                orchestrator.Release();
                await turnTask;

                Assert.IsFalse(
                    condition: staleBubble.ClassListContains(cls: CoreAiChatPanel.StreamingActiveUssClassName),
                    message: "an abandoned turn must remove the class from its own dead bubble");
                Assert.IsTrue(
                    condition: successorBubble.ClassListContains(cls: CoreAiChatPanel.StreamingActiveUssClassName),
                    message: "a stale teardown must not remove the class from the successor's live bubble");
                Assert.AreEqual(expected: 1, actual: CountActiveStreamingBubbles(root: scroll));
            }
            finally
            {
                if (panelHost != null) Object.DestroyImmediate(obj: panelHost);

                if (panelSettings != null) Object.DestroyImmediate(obj: panelSettings);
            }
        }

        /// <summary>
        /// Opening a bubble must never orphan the previous one: dropping the reference while the element
        /// still carries the streaming class leaves nothing able to take that class off again.
        /// </summary>
        [Test]
        public void StartStreaming_DoesNotOrphanTheBubbleItReplaces()
        {
            using PanelCtx ctx = NewPanel();
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ScrollView scroll =
                    CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);

                Label leftOpen = new(text: "ответ прошлого хода");
                leftOpen.AddToClassList(className: CoreAiChatPanel.StreamingActiveUssClassName);
                scroll.Add(child: leftOpen);
                SetField(panel: ctx.Panel, fieldName: "_streamingLabel", value: leftOpen);
                SetFlag(panel: ctx.Panel, fieldName: "_isStreaming", value: true);

                InvokeStartStreaming(panel: ctx.Panel);

                Assert.IsFalse(condition: leftOpen.ClassListContains(cls: CoreAiChatPanel.StreamingActiveUssClassName),
                    message: "the replaced bubble must lose the streaming class instead of keeping it forever");
                Assert.AreEqual(expected: 1, actual: CountActiveStreamingBubbles(root: scroll),
                    message: "only the freshly opened bubble may be marked as actively streaming");
            }
            finally
            {
                if (panelHost != null) Object.DestroyImmediate(obj: panelHost);

                if (panelSettings != null) Object.DestroyImmediate(obj: panelSettings);
            }
        }

        /// <summary>
        /// A transient or malformed UI root can be present before its message scroll is available. Startup
        /// hydration must remain a no-op instead of dereferencing the missing control.
        /// </summary>
        [Test]
        public void HydrateStartupMessagesWithoutMessageScroll_DoesNotThrow()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
            {
                WelcomeMessage = "must not render without a message scroll",
                LoadPersistedChatOnStartup = false
            });

            Assert.IsNull(anObject: CurrentMessageScroll(panel: ctx.Panel));
            Assert.DoesNotThrow(() => typeof(CoreAiChatPanel)
                .GetMethod(name: "HydrateStartupMessagesFromStore",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: ctx.Panel, parameters: null));
        }

        // ---------- helpers ----------

        private static int CountActiveStreamingBubbles(VisualElement root)
        {
            return root.Query<VisualElement>(className: CoreAiChatPanel.StreamingActiveUssClassName)
                .ToList()
                .Count;
        }

        private static void BumpTurnGeneration(CoreAiChatPanel panel)
        {
            FieldInfo field = typeof(CoreAiChatPanel)
                .GetField(name: "_currentTurnGeneration", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.SetValue(obj: panel, value: (int)field.GetValue(obj: panel) + 1);
        }

        private static void InvokeStartStreaming(CoreAiChatPanel panel)
        {
            typeof(CoreAiChatPanel)
                .GetMethod(name: "StartStreaming", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: panel, parameters: null);
        }

        private static ScrollView CurrentMessageScroll(CoreAiChatPanel panel)
        {
            return GetField<ScrollView>(panel: panel, fieldName: "MessageScroll");
        }

        [Test]
        public void ApplyUserInputLengthLimit_CutsToLimit_AndReportsTypedLength()
        {
            string cut = CoreAiChatPanel.ApplyUserInputLengthLimit(text: new string(c: 'a', count: 25), maxLength: 10,
                originalLength: out int typed);

            Assert.AreEqual(expected: new string(c: 'a', count: 10), actual: cut);
            Assert.AreEqual(expected: 25, actual: typed);
        }

        [Test]
        public void ApplyUserInputLengthLimit_WithinLimitOrLimitOff_ReportsNothing()
        {
            Assert.AreEqual(expected: "short",
                actual: CoreAiChatPanel.ApplyUserInputLengthLimit(text: "short", maxLength: 10,
                    originalLength: out int within));
            Assert.AreEqual(expected: 0, actual: within);

            string longText = new(c: 'b', count: 5000);
            Assert.AreEqual(expected: longText,
                actual: CoreAiChatPanel.ApplyUserInputLengthLimit(text: longText, maxLength: 0,
                    originalLength: out int off));
            Assert.AreEqual(expected: 0, actual: off, message: "MaxMessageLength = 0 disables the limit");
        }

        [Test]
        public void ApplyUserInputLengthLimit_NeverSplitsASurrogatePair()
        {
            string text = "abc" + char.ConvertFromUtf32(utf32: 0x1F600) + "def";

            string cut =
                CoreAiChatPanel.ApplyUserInputLengthLimit(text: text, maxLength: 4, originalLength: out int typed);

            Assert.AreEqual(expected: "abc", actual: cut,
                message: "the limit falls inside the emoji, so the whole pair is dropped");
            Assert.AreEqual(expected: text.Length, actual: typed);
        }

        /// <summary>
        /// Regression: a user message longer than MaxMessageLength was cut with no trace anywhere. The cut is
        /// now a warning with the numbers, and the host hears about it through OnMessageTruncated.
        /// </summary>
        [Test]
        public async Task TrySendInput_OverLimit_LogsWarningWithNumbers_AndRaisesOnMessageTruncated()
        {
            using PanelCtx ctx = NewPanel();
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
                { MaxMessageLength = 10, EnableStreaming = false });
            try
            {
                ScrollView scroll =
                    CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);
                TextField input = new();
                scroll.parent.Add(child: input);
                SetField(panel: ctx.Panel, fieldName: "InputField", value: input);
                input.value = new string(c: 'q', count: 25);

                HintCapturingOrchestrator orchestrator = new();
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = false });

                List<(int Original, int Limit)> truncations = new();
                ctx.Panel.OnMessageTruncated += (original, limit) => truncations.Add(item: (original, limit));
                string sent = null;
                ctx.Panel.OnUserMessageSent += text => sent = text;

                LogAssert.Expect(type: LogType.Warning, message: new System.Text.RegularExpressions.Regex(
                    pattern:
                    @"\[CoreAiChatPanel\] User message cut to MaxMessageLength: 25 chars typed -> 10 sent, 15 dropped"));

                typeof(CoreAiChatPanel)
                    .GetMethod(name: "TrySendInput", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(obj: ctx.Panel, parameters: new object[] { false });

                CollectionAssert.AreEqual(expected: new[] { (25, 10) }, actual: truncations);
                Assert.AreEqual(expected: new string(c: 'q', count: 10), actual: sent);

                await WaitUntilIdleAsync(panel: ctx.Panel);
                Assert.IsNotNull(anObject: orchestrator.LastHint, message: "the cut message must still be sent");
                StringAssert.Contains(expected: new string(c: 'q', count: 10), actual: orchestrator.LastHint);
                StringAssert.DoesNotContain(expected: new string(c: 'q', count: 11), actual: orchestrator.LastHint,
                    message: "the model receives the cut text, not the typed text");
            }
            finally
            {
                ctx.Panel.ClearRuntimeOptions();
                if (panelHost != null) Object.DestroyImmediate(obj: panelHost);

                if (panelSettings != null) Object.DestroyImmediate(obj: panelSettings);
            }
        }

        /// <summary>
        /// Regression: host-submitted text (briefings, task statements) was cut to the TYPING limit, so the end
        /// of a service instruction never reached the model and nothing said so. External submits are not cut.
        /// </summary>
        [Test]
        public async Task SubmitMessageFromExternalAsync_IgnoresMaxMessageLength_AndRaisesNoTruncation()
        {
            using PanelCtx ctx = NewPanel();
            ctx.Panel.SetRuntimeOptions(options: new CoreAiChatOptions
                { MaxMessageLength = 10, EnableStreaming = false });
            try
            {
                HintCapturingOrchestrator orchestrator = new();
                ctx.Panel.ChatService = new CoreAiChatService(
                    orchestrator: orchestrator,
                    settings: new StubSettings { EnableStreaming = false });
                int truncations = 0;
                ctx.Panel.OnMessageTruncated += (_, _) => truncations++;
                string briefing = "BRIEFING-START " + new string(c: 'x', count: 500) + " BRIEFING-END";

                await ctx.Panel.SubmitMessageFromExternalAsync(
                    messageText: briefing,
                    options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false });

                StringAssert.Contains(expected: briefing, actual: orchestrator.LastHint,
                    message: "the whole host text must reach the orchestrator, the typing limit does not apply");
                Assert.AreEqual(expected: 0, actual: truncations);
            }
            finally
            {
                ctx.Panel.ClearRuntimeOptions();
            }
        }

        [Test]
        public void AddMessage_AssistantOverRenderCap_LogsDrawnAndNotDrawnCounts()
        {
            using PanelCtx ctx = NewPanel();
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ScrollView scroll =
                    CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);
                int total = CoreAiChatPanel.MaxAssistantRenderChars + 1234;
                LogAssert.Expect(type: LogType.Warning, message: new System.Text.RegularExpressions.Regex(
                    pattern: $@"\[CoreAiChatPanel\] Assistant message drawn clipped: {total} chars total -> " +
                             $@"{CoreAiChatPanel.MaxAssistantRenderChars} drawn, 1234 not drawn"));

                ctx.Panel.AddMessage(text: new string(c: 'r', count: total), isUser: false);
            }
            finally
            {
                if (panelHost != null) Object.DestroyImmediate(obj: panelHost);

                if (panelSettings != null) Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void ApplyUserInputLengthLimit_LimitOneWithEmojiFirst_KeepsThePair_NeverEmpty()
        {
            string emoji = char.ConvertFromUtf32(utf32: 0x1F600);

            string cut =
                CoreAiChatPanel.ApplyUserInputLengthLimit(text: emoji + "abc", maxLength: 1,
                    originalLength: out int typed);

            Assert.AreEqual(expected: emoji, actual: cut,
                message: "the user's text must not vanish because the limit fell inside a pair");
            Assert.AreEqual(expected: 5, actual: typed);
            Assert.AreEqual(expected: emoji,
                actual: CoreAiChatPanel.ApplyUserInputLengthLimit(text: emoji, maxLength: 1,
                    originalLength: out int alone));
            Assert.AreEqual(expected: 0, actual: alone,
                message: "a lone emoji at limit 1 is sent whole and is not reported as cut");
        }

        /// <summary>
        /// Host text is no longer bounded by MaxMessageLength, so a long user bubble must be render-capped like a
        /// long reply (WebGL vertex-buffer backstop), with the numbers in the log.
        /// </summary>
        [Test]
        public void AddMessage_UserOverRenderCap_IsClippedForDrawing_AndLogged()
        {
            using PanelCtx ctx = NewPanel();
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ScrollView scroll =
                    CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetField(panel: ctx.Panel, fieldName: "MessageScroll", value: scroll);
                int total = CoreAiChatPanel.MaxAssistantRenderChars + 500;
                LogAssert.Expect(type: LogType.Warning, message: new System.Text.RegularExpressions.Regex(
                    pattern: $@"\[CoreAiChatPanel\] User message drawn clipped: {total} chars total -> " +
                             $@"{CoreAiChatPanel.MaxAssistantRenderChars} drawn, 500 not drawn"));

                ctx.Panel.AddMessage(text: new string(c: 'u', count: total), isUser: true);

                int longest = 0;
                scroll.Query<Label>().ForEach(l => longest = System.Math.Max(val1: longest, val2: l.text?.Length ?? 0));
                Assert.Less(arg1: longest, arg2: total, message: "the drawn user bubble must be capped");
            }
            finally
            {
                if (panelHost != null) Object.DestroyImmediate(obj: panelHost);

                if (panelSettings != null) Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void ClampAssistantForRender_NeverSplitsASurrogatePair()
        {
            string text = new string(c: 'a', count: CoreAiChatPanel.MaxAssistantRenderChars - 1) +
                          char.ConvertFromUtf32(utf32: 0x1F600) + new string(c: 'b', count: 10);

            string clamped = CoreAiChatPanel.ClampAssistantForRender(text: text, drawnChars: out int drawn);

            Assert.AreEqual(expected: CoreAiChatPanel.MaxAssistantRenderChars - 1, actual: drawn);
            Assert.IsFalse(condition: char.IsHighSurrogate(c: clamped[index: drawn - 1]));
        }

        private static async Task WaitUntilIdleAsync(CoreAiChatPanel panel)
        {
            for (int i = 0; i < 2000 && panel.IsBusy; i++) await Task.Yield();

            Assert.IsFalse(condition: panel.IsBusy, message: "the turn must finish before the panel is destroyed");
        }

        /// <summary>Records the text the panel handed to the orchestrator and answers at once.</summary>
        private sealed class HintCapturingOrchestrator : IAiOrchestrationService
        {
            public string LastHint { get; private set; }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                LastHint = request?.Hint;
                return Task.FromResult(result: "ok");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                LastHint = request?.Hint;
                await Task.Yield();
                yield return new LlmStreamChunk { Text = "ok" };
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        private readonly struct PanelCtx : System.IDisposable
        {
            public readonly GameObject Go;
            public readonly CoreAiChatPanel Panel;

            public PanelCtx(GameObject go, CoreAiChatPanel panel)
            {
                Go = go;
                Panel = panel;
            }

            public void Dispose()
            {
                Object.DestroyImmediate(obj: Go);
            }
        }

        private static PanelCtx NewPanel(bool holdToolDisplay = false)
        {
            GameObject go = new(name: "CoreAiChatPanel_BusyApi_Test");
            CoreAiChatPanel panel = holdToolDisplay ? go.AddComponent<HeldToolDisplayPanel>() : go.AddComponent<CoreAiChatPanel>();
            panel.SetActorIdentityProvider(
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "busy-panel-test"));
            // WHY: plain EditMode [Test] methods do not drive MonoBehaviour lifecycle callbacks. These
            // unit tests exercise turn mechanics directly; lifecycle ordering is covered separately by
            // CoreAiChatPanelLifecyclePlayModeTests in the FastNoLlm PlayMode assembly.
            SetField(panel: panel, fieldName: "_lifecycleActive", value: true);
            return new PanelCtx(go: go, panel: panel);
        }

        private static void SetFlag(CoreAiChatPanel panel, string fieldName, bool value)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(obj: panel, value: value);
        }

        private static bool GetFlag(CoreAiChatPanel panel, string fieldName)
        {
            return GetField<bool>(panel: panel, fieldName: fieldName);
        }

        private static T GetField<T>(CoreAiChatPanel panel, string fieldName)
        {
            return (T)typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: panel);
        }

        private static string GetStringField(CoreAiChatPanel panel, string fieldName)
        {
            return GetField<string>(panel: panel, fieldName: fieldName);
        }

        private static void InvokeUpdateSendButton(CoreAiChatPanel panel)
        {
            // UpdateSendButtonVisualState() is the funnel that fires BusyStateChanged on transitions.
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

        /// <summary>
        /// <see cref="UnityEngine.UIElements.ScrollView.schedule"/> (used by <c>ScrollToBottom</c>) needs a
        /// real panel, so message bubbles can't be rendered into a detached <c>ScrollView</c> in EditMode -
        /// attach one to a hidden <see cref="UIDocument"/>-backed host, same pattern as
        /// <c>CoreAiChatPanelEditModeTests.CreateAttachedMessageScroll</c>.
        /// </summary>
        private static ScrollView CreateAttachedMessageScroll(
            out GameObject panelHost,
            out PanelSettings panelSettings)
        {
            panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelHost = new GameObject(name: "CoreAiChatPanel_BusyApi_MessageScroll_PanelHost_Test");
            panelHost.SetActive(value: false);
            UIDocument document = panelHost.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            panelHost.SetActive(value: true);

            ScrollView scroll = new();
            document.rootVisualElement.Add(child: scroll);
            return scroll;
        }

        private static int GetMessageScrollChildCount(CoreAiChatPanel panel)
        {
            return (int)typeof(CoreAiChatPanel)
                .GetMethod(name: "GetMessageScrollChildCount",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(obj: panel, parameters: null);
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

        private sealed class FakeTurnOrchestrator : IAiOrchestrationService
        {
            private readonly Queue<string> _responses;

            public FakeTurnOrchestrator(params string[] responses)
            {
                _responses = new Queue<string>(collection: responses);
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: _responses.Count > 0 ? _responses.Dequeue() : string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                while (_responses.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new LlmStreamChunk { Text = _responses.Dequeue() };
                    await Task.Yield();
                }

                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        private sealed class FakeStreamingOrchestrator : IAiOrchestrationService
        {
            private readonly Queue<LlmStreamChunk> _chunks;

            public FakeStreamingOrchestrator(IEnumerable<LlmStreamChunk> chunks)
            {
                _chunks = new Queue<LlmStreamChunk>(collection: chunks);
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
                while (_chunks.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return _chunks.Dequeue();
                    await Task.Yield();
                }
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        /// <summary>
        /// Stands in for a provider call that keeps running after local cancellation (e.g. the request
        /// had already left the process and the cancellation has not been observed yet) and then fails on
        /// its own. <see cref="Started"/> lets a test wait until the streaming pump has genuinely begun
        /// (busy flags set, request considered in flight) before acting; <see cref="FailNow"/> releases the
        /// simulated in-flight call so it throws, exactly like a delayed timeout/network failure would.
        /// Deliberately ignores the cancellation token passed to <see cref="RunStreamingAsync"/> - that is
        /// the whole point of the regression this reproduces.
        /// </summary>
        private sealed class FakeLateFailureOrchestrator : IAiOrchestrationService
        {
            private readonly TaskCompletionSource<bool> _started =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _release =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Started => _started.Task;

            public void FailNow()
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
                _started.TrySetResult(result: true);
                await _release.Task;
                throw new System.InvalidOperationException(message: "Simulated late failure after AbandonCurrentTurn.");
#pragma warning disable CS0162 // unreachable code: needed only so the compiler treats this as an iterator.
                yield break;
#pragma warning restore CS0162
            }

            public void CancelTasks(string cancellationScope)
            {
            }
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

        private sealed class FakeTimedStreamingOrchestrator : IAiOrchestrationService
        {
            private readonly Queue<(LlmStreamChunk Chunk, int DelayMs)> _chunks;

            public FakeTimedStreamingOrchestrator(IEnumerable<(LlmStreamChunk Chunk, int DelayMs)> chunks)
            {
                _chunks = new Queue<(LlmStreamChunk, int)>(collection: chunks);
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
                while (_chunks.Count > 0)
                {
                    (LlmStreamChunk chunk, int delayMs) = _chunks.Dequeue();

                    if (delayMs > 0) await Task.Delay(millisecondsDelay: delayMs, cancellationToken: ct);

                    ct.ThrowIfCancellationRequested();
                    yield return chunk;
                }
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
