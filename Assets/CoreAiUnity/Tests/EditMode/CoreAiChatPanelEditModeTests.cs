using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Chat;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class CoreAiChatPanelEditModeTests
    {
        [TestCase("/compact", true, "")]
        [TestCase("/COMPACT  keep the build plan ", true, "keep the build plan")]
        [TestCase("  /compact\tkeep it", true, "keep it")]
        [TestCase("/compactor", false, "")]
        [TestCase("compact this", false, "")]
        [TestCase("", false, "")]
        public void TryParseCompactCommand_TakesTheCommandAndItsInstruction(string text, bool expected,
            string expectedInstruction)
        {
            bool parsed = CoreAiChatPanel.TryParseCompactCommand(text: text, instruction: out string instruction);

            Assert.AreEqual(expected: expected, actual: parsed);
            Assert.AreEqual(expected: expectedInstruction, actual: instruction);
        }

        [Test]
        public void IsEscapeKey_EscapeKeyCode_ReturnsTrue()
        {
            bool isEscape = CoreAiChatPanel.IsEscapeKey(keyCode: KeyCode.Escape, character: '\0');
            Assert.IsTrue(condition: isEscape);
        }

        [Test]
        public void IsEscapeKey_EscapeCharacter_ReturnsTrue()
        {
            bool isEscape = CoreAiChatPanel.IsEscapeKey(keyCode: KeyCode.None, character: (char)27);
            Assert.IsTrue(condition: isEscape);
        }

        [Test]
        public void IsEscapeKey_OtherKey_ReturnsFalse()
        {
            bool isEscape = CoreAiChatPanel.IsEscapeKey(keyCode: KeyCode.Return, character: '\n');
            Assert.IsFalse(condition: isEscape);
        }

        [Test]
        public void IsOpenChatHotkeyFromKeys_C_ReturnsTrue()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.C, keyCode: KeyCode.C,
                character: '\0', ctrlHeld: false, commandHeld: false, altHeld: false));
            Assert.IsTrue(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.C,
                keyCode: KeyCode.None, character: 'c', ctrlHeld: false, commandHeld: false, altHeld: false));
            Assert.IsTrue(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.C,
                keyCode: KeyCode.None, character: 'C', ctrlHeld: false, commandHeld: false, altHeld: false));
        }

        [Test]
        public void IsOpenChatHotkeyFromKeys_CustomLetter_MatchesKeyOrCharacter()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.T, keyCode: KeyCode.T,
                character: '\0', ctrlHeld: false, commandHeld: false, altHeld: false));
            Assert.IsTrue(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.T,
                keyCode: KeyCode.None, character: 't', ctrlHeld: false, commandHeld: false, altHeld: false));
        }

        [Test]
        public void IsOpenChatHotkeyFromKeys_None_ReturnsFalse()
        {
            Assert.IsFalse(
                condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.None, keyCode: KeyCode.C,
                    character: '\0', ctrlHeld: false, commandHeld: false, altHeld: false));
        }

        [Test]
        public void IsOpenChatHotkeyFromKeys_WithCtrl_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.C,
                keyCode: KeyCode.C, character: '\0', ctrlHeld: true, commandHeld: false, altHeld: false));
        }

        [Test]
        public void IsOpenChatHotkeyFromKeys_OtherKey_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAiChatPanel.IsOpenChatHotkeyFromKeys(openHotkey: KeyCode.C,
                keyCode: KeyCode.V, character: '\0', ctrlHeld: false, commandHeld: false, altHeld: false));
        }

        [Test]
        public void StopButtonPresentation_DefaultTexts()
        {
            Assert.AreEqual(expected: "X", actual: CoreAiChatPanel.GetStopButtonText());
            Assert.AreEqual(expected: "Остановить генерацию (Esc)", actual: CoreAiChatPanel.GetStopButtonTooltip());
        }

        [Test]
        public void StopButtonPresentation_CustomTexts_UsesOverrides()
        {
            Assert.AreEqual(expected: "Stop", actual: CoreAiChatPanel.GetStopButtonText(stopText: "Stop"));
            Assert.AreEqual(expected: "Stop tooltip",
                actual: CoreAiChatPanel.GetStopButtonTooltip(stopTooltip: "Stop tooltip"));
            Assert.AreEqual(expected: "X", actual: CoreAiChatPanel.GetStopButtonText(stopText: null),
                message: "no override keeps the default");
        }

        [Test]
        public void StopButton_IsShownOnlyWhileBusy_AndOnlyWithStopGeneration()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldShowStopButton(isBusy: true, stopGenerationEnabled: true));
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldShowStopButton(isBusy: false, stopGenerationEnabled: true),
                message: "idle: nothing to stop");
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldShowStopButton(isBusy: true, stopGenerationEnabled: false),
                message: "Stop Generation off");
        }

        [Test]
        public void IsChatInputLocked_WhenStoppingOrClearing_ReturnsTrue()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputLocked(
                isSending: false,
                isStreaming: false,
                isStopping: true,
                isClearing: false));

            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputLocked(
                isSending: false,
                isStreaming: false,
                isStopping: false,
                isClearing: true));
        }

        [Test]
        public void IsChatInputLocked_WhenNoBusyFlags_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAiChatPanel.IsChatInputLocked(
                isSending: false,
                isStreaming: false,
                isStopping: false,
                isClearing: false));
        }

        [Test]
        public void ShouldSubmitOnEnter_DefaultEnterSendsShiftEnterNewline()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldSubmitOnEnter(sendOnShiftEnter: false, shiftHeld: false));
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldSubmitOnEnter(sendOnShiftEnter: false, shiftHeld: true));
        }

        [Test]
        public void ShouldSubmitOnEnter_LegacyShiftEnterModeStillSupported()
        {
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldSubmitOnEnter(sendOnShiftEnter: true, shiftHeld: false));
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldSubmitOnEnter(sendOnShiftEnter: true, shiftHeld: true));
        }

        /// <summary>
        /// Regression (host fix request): stop must be reachable while a streaming turn is active
        /// even before the first visible token — UI treats streaming as a busy state alongside sending.
        /// </summary>
        [Test]
        public void IsChatInputLocked_WhenSendingOrStreaming_ReturnsTrue()
        {
            Assert.IsTrue(
                condition: CoreAiChatPanel.IsChatInputLocked(isSending: true, isStreaming: false, isStopping: false,
                    isClearing: false), message: "sending");
            Assert.IsTrue(
                condition: CoreAiChatPanel.IsChatInputLocked(isSending: false, isStreaming: true, isStopping: false,
                    isClearing: false), message: "streaming");
            Assert.IsTrue(
                condition: CoreAiChatPanel.IsChatInputLocked(isSending: true, isStreaming: true, isStopping: false,
                    isClearing: false), message: "sending+streaming");
        }

        /// <summary>
        /// A running turn no longer turns Send into Stop: the player can send while the model works (the line goes to
        /// the turn's inbox), and Stop is a control of its own.
        /// </summary>
        [Test]
        public void ShouldSendButtonBeEnabled_WhileATurnRuns_ReturnsTrue()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldSendButtonBeEnabled(isStopping: false, isClearing: false));
        }

        [Test]
        public void ShouldSendButtonBeEnabled_WhenStoppingOrClearing_ReturnsFalse()
        {
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldSendButtonBeEnabled(isStopping: true, isClearing: false));
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldSendButtonBeEnabled(isStopping: false, isClearing: true));
        }

        [Test]
        public void ShouldStopButtonBeEnabled_UnlessStoppingOrClearing()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldStopButtonBeEnabled(isStopping: false, isClearing: false));
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldStopButtonBeEnabled(isStopping: true, isClearing: false));
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldStopButtonBeEnabled(isStopping: false, isClearing: true));
        }

        [Test]
        public void FormatPersistedMessageForUi_UserComposerJson_ReturnsHint()
        {
            string content = "{\"telemetry\":{},\"hint\":\"привет\",\"ai_task_source\":\"Chat\"}";

            string formatted = CoreAiChatPanel.FormatPersistedMessageForUi(content: content, isUser: true);

            Assert.AreEqual(expected: "привет", actual: formatted);
        }

        [Test]
        public void FormatPersistedMessageForUi_AssistantJson_RemainsUnchanged()
        {
            string content = "{\"hint\":\"не показывать\"}";

            string formatted = CoreAiChatPanel.FormatPersistedMessageForUi(content: content, isUser: false);

            Assert.AreEqual(expected: content, actual: formatted);
        }

        [Test]
        public void FormatPersistedMessageForUi_UserMalformedJson_ReturnsOriginal()
        {
            string content = "{\"telemetry\":{},\"hint\":}";

            string formatted = CoreAiChatPanel.FormatPersistedMessageForUi(content: content, isUser: true);

            Assert.AreEqual(expected: content, actual: formatted);
        }

        [Test]
        public void ShouldRenderPersistedMessageForUi_UserAndAssistantProse_ReturnsTrue()
        {
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldRenderPersistedMessageForUi(
                message: new ChatMessage(role: "user", content: "Hello"), showToolCallsInChat: false));
            Assert.IsTrue(condition: CoreAiChatPanel.ShouldRenderPersistedMessageForUi(
                message: new ChatMessage(role: "assistant", content: "Natural teacher reply."),
                showToolCallsInChat: false));
        }

        [Test]
        public void ShouldRenderPersistedMessageForUi_InternalRoles_ReturnFalse()
        {
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldRenderPersistedMessageForUi(
                message: new ChatMessage(role: "tool", content: "## Tool Results\n- call_skill_tool: ok"),
                showToolCallsInChat: false));
            Assert.IsFalse(condition: CoreAiChatPanel.ShouldRenderPersistedMessageForUi(
                message: new ChatMessage(role: "system", content: "System context update"),
                showToolCallsInChat: false));
        }

        [Test]
        public void ShouldRenderPersistedMessageForUi_ToolLifecycleNotification_RespectsDiagnosticsFlag()
        {
            ChatMessage message = new(role: "assistant", content: "Tool call completed: call_skill_tool.");

            Assert.IsFalse(
                condition: CoreAiChatPanel.ShouldRenderPersistedMessageForUi(message: message,
                    showToolCallsInChat: false));
            Assert.IsTrue(
                condition: CoreAiChatPanel.ShouldRenderPersistedMessageForUi(message: message,
                    showToolCallsInChat: true));
        }

        [Test]
        public void NormalizeAssistantDisplayText_LeadingWhitespace_TrimsStartOnly()
        {
            string formatted = CoreAiChatPanel.NormalizeAssistantDisplayText(text: "\n\n  Привет\n  мир");

            Assert.AreEqual(expected: "Привет\n  мир", actual: formatted);
        }

        [Test]
        public void StopAgent_WhenStreamingRequestActive_CancelsCtsAndUnlocksUiState()
        {
            GameObject go = new(name: "CoreAiChatPanel_StopAgent_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                CancellationTokenSource activeRequestCts = new();

                SetPrivateField(panel: panel, fieldName: "_isSending", value: true);
                SetPrivateField(panel: panel, fieldName: "_isStreaming", value: true);
                SetPrivateField(panel: panel, fieldName: "_activeRequestCts", value: activeRequestCts);

                panel.StopAgent();

                Assert.IsTrue(condition: activeRequestCts.IsCancellationRequested);
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isSending"));
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isStreaming"));
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void StopAgent_WhenBusyFlagsAreStale_DoesNotThrowAndUnlocksUiState()
        {
            GameObject go = new(name: "CoreAiChatPanel_StopAgent_Stale_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                CancellationTokenSource activeRequestCts = new();
                activeRequestCts.Dispose();

                SetPrivateField(panel: panel, fieldName: "_isSending", value: true);
                SetPrivateField(panel: panel, fieldName: "_isStreaming", value: true);
                SetPrivateField(panel: panel, fieldName: "_activeRequestCts", value: activeRequestCts);

                Assert.DoesNotThrow(code: panel.StopAgent);
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isSending"));
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isStreaming"));
                Assert.IsNull(
                    anObject: GetPrivateField<CancellationTokenSource>(panel: panel, fieldName: "_activeRequestCts"));
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void StopButton_WhenRequestBusyBeforeActiveRequestCts_CancelsRootAndUnlocksUiState()
        {
            GameObject go = new(name: "CoreAiChatPanel_StopButton_PreRequestCts_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                CancellationTokenSource rootCts = new();

                // WHY the lifecycle flag: a stop re-arms the root source only on a LIVE panel - on a disabled or
                // destroyed one the replacement would have no owner left to dispose it (pinned by
                // StopWhileDisabled_ArmsNoRootSource_TheNextTurnCreatesItLazily). A panel built by AddComponent in
                // Edit Mode never reaches the OnEnable that sets the flag, so a scene panel's state is set here.
                SetPrivateField(panel: panel, fieldName: "_lifecycleActive", value: true);
                SetPrivateField(panel: panel, fieldName: "_cts", value: rootCts);
                SetPrivateField(panel: panel, fieldName: "_isSending", value: true);
                SetPrivateField<CancellationTokenSource>(panel: panel, fieldName: "_activeRequestCts", value: null);

                Assert.DoesNotThrow(() => InvokePrivate(panel: panel, methodName: "TrySendInput", true));
                Assert.IsFalse(condition: rootCts.IsCancellationRequested,
                    message: "Send no longer stops a running turn");

                using (ClickEvent click = ClickEvent.GetPooled())
                {
                    Assert.DoesNotThrow(() => InvokePrivate(panel: panel, methodName: "OnStopClicked", click));
                }

                Assert.IsTrue(condition: rootCts.IsCancellationRequested);
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isSending"));
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isStreaming"));
                Assert.IsNotNull(anObject: GetPrivateField<CancellationTokenSource>(panel: panel, fieldName: "_cts"));
                Assert.AreNotSame(expected: rootCts,
                    actual: GetPrivateField<CancellationTokenSource>(panel: panel, fieldName: "_cts"));
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void LongRequestHint_WhenSendingWithoutStreaming_ShowsAfterDelay()
        {
            GameObject go = new(name: "CoreAiChatPanel_LongRequestHint_NonStreaming_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                Label hint = CreateAttachedLongRequestHint(panelHost: out panelHost, panelSettings: out panelSettings);
                hint.style.display = DisplayStyle.None;

                SetPrivateField(panel: panel, fieldName: "_longRequestHint", value: hint);
                SetPrivateField(panel: panel, fieldName: "_longRequestHintArmedSince",
                    value: Time.realtimeSinceStartup - 5f);
                SetPrivateField(panel: panel, fieldName: "_isSending", value: true);
                SetPrivateField(panel: panel, fieldName: "_isStreaming", value: false);

                InvokePrivate(panel: panel, methodName: "TickLongRequestHint");

                Assert.AreEqual(expected: DisplayStyle.Flex, actual: hint.style.display.value);
                StringAssert.Contains(expected: "Response is still being generated", actual: hint.text);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void LongRequestHint_WhenStreamingActive_ClearsAndStaysHidden()
        {
            GameObject go = new(name: "CoreAiChatPanel_LongRequestHint_Streaming_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                Label hint = CreateAttachedLongRequestHint(panelHost: out panelHost, panelSettings: out panelSettings,
                    text: "old hint");
                hint.style.display = DisplayStyle.Flex;

                SetPrivateField(panel: panel, fieldName: "_longRequestHint", value: hint);
                SetPrivateField(panel: panel, fieldName: "_longRequestHintArmedSince",
                    value: Time.realtimeSinceStartup - 5f);
                SetPrivateField(panel: panel, fieldName: "_isSending", value: true);
                SetPrivateField(panel: panel, fieldName: "_isStreaming", value: true);

                InvokePrivate(panel: panel, methodName: "TickLongRequestHint");

                Assert.AreEqual(expected: DisplayStyle.None, actual: hint.style.display.value);
                Assert.AreEqual(expected: string.Empty, actual: hint.text);
                Assert.IsTrue(condition: float.IsNaN(f: GetPrivateField<float>(panel: panel,
                    fieldName: "_longRequestHintArmedSince")));
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void StartStreaming_ClearsLongRequestHintImmediately()
        {
            GameObject go = new(name: "CoreAiChatPanel_StartStreaming_LongRequestHint_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                Label hint = CreateAttachedLongRequestHint(panelHost: out panelHost, panelSettings: out panelSettings,
                    text: "old hint");
                hint.style.display = DisplayStyle.Flex;

                SetPrivateField(panel: panel, fieldName: "_longRequestHint", value: hint);
                SetPrivateField(panel: panel, fieldName: "_longRequestHintArmedSince",
                    value: Time.realtimeSinceStartup - 5f);
                SetPrivateField(panel: panel, fieldName: "_isSending", value: true);

                InvokePrivate(panel: panel, methodName: "StartStreaming");

                Assert.AreEqual(expected: DisplayStyle.None, actual: hint.style.display.value);
                Assert.AreEqual(expected: string.Empty, actual: hint.text);
                Assert.IsTrue(condition: float.IsNaN(f: GetPrivateField<float>(panel: panel,
                    fieldName: "_longRequestHintArmedSince")));
                Assert.IsTrue(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isStreaming"));
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void RuntimeHotkeyOverrides_ControlEffectiveProperties()
        {
            GameObject go = new(name: "CoreAiChatPanel_RuntimeHotkeyOverrides_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions
                {
                    RoleId = "Teacher",
                    EnableOpenChatKeyboardShortcut = false,
                    EnableEscapeChatShortcuts = true
                });

                Assert.IsFalse(condition: panel.EffectiveOpenChatKeyboardShortcutEnabled);
                Assert.AreEqual(expected: KeyCode.C, actual: panel.EffectiveOpenChatHotkey);
                Assert.IsTrue(condition: panel.EffectiveEscapeChatShortcutsEnabled);

                panel.SetRuntimeOpenChatKeyboardShortcutEnabled(enabled: true);
                panel.SetRuntimeOpenChatHotkey(hotkey: KeyCode.X);
                panel.SetRuntimeEscapeChatShortcutsEnabled(enabled: false);

                Assert.IsTrue(condition: panel.EffectiveOpenChatKeyboardShortcutEnabled);
                Assert.AreEqual(expected: KeyCode.X, actual: panel.EffectiveOpenChatHotkey);
                Assert.IsFalse(condition: panel.EffectiveEscapeChatShortcutsEnabled);

                panel.SetRuntimeOpenChatKeyboardShortcutEnabled(enabled: null);
                panel.SetRuntimeOpenChatHotkey(hotkey: null);
                panel.SetRuntimeEscapeChatShortcutsEnabled(enabled: null);

                Assert.IsFalse(condition: panel.EffectiveOpenChatKeyboardShortcutEnabled);
                Assert.AreEqual(expected: KeyCode.C, actual: panel.EffectiveOpenChatHotkey);
                Assert.IsTrue(condition: panel.EffectiveEscapeChatShortcutsEnabled);

                panel.SetRuntimeOpenChatKeyboardShortcutEnabled(enabled: false);
                panel.SetRuntimeOpenChatHotkey(hotkey: KeyCode.F);
                panel.SetRuntimeEscapeChatShortcutsEnabled(enabled: false);
                panel.ClearRuntimeHotkeyOverrides();

                Assert.IsFalse(condition: panel.EffectiveOpenChatKeyboardShortcutEnabled);
                Assert.AreEqual(expected: KeyCode.C, actual: panel.EffectiveOpenChatHotkey);
                Assert.IsTrue(condition: panel.EffectiveEscapeChatShortcutsEnabled);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        /// <summary>
        /// Truth table for the cursor-gating helper that gates chat hotkeys/Escape in first-person /
        /// locked-cursor games. Covers all combinations of "requires visible cursor", cursor visibility,
        /// and every <see cref="CursorLockMode"/> (None, Locked, Confined).
        /// </summary>
        [Test]
        public void IsChatInputAllowed_TruthTable()
        {
            // requiresVisibleCursor = false → always allowed, regardless of cursor state.
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: false,
                cursorVisible: true, lockMode: CursorLockMode.None));
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: false,
                cursorVisible: false, lockMode: CursorLockMode.None));
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: false,
                cursorVisible: true, lockMode: CursorLockMode.Locked));
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: false,
                cursorVisible: false, lockMode: CursorLockMode.Locked));
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: false,
                cursorVisible: true, lockMode: CursorLockMode.Confined));
            Assert.IsTrue(condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: false,
                cursorVisible: false, lockMode: CursorLockMode.Confined));

            // requiresVisibleCursor = true → allowed only when visible AND not locked.
            Assert.IsTrue(
                condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: true, cursorVisible: true,
                    lockMode: CursorLockMode.None), message: "visible + unlocked");
            Assert.IsTrue(
                condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: true, cursorVisible: true,
                    lockMode: CursorLockMode.Confined),
                message: "visible + confined is still allowed (cursor is visible, just clamped to the window)");
            Assert.IsFalse(
                condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: true, cursorVisible: true,
                    lockMode: CursorLockMode.Locked),
                message: "visible but locked is blocked — locked cursors are typically hidden by the game too");
            Assert.IsFalse(
                condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: true, cursorVisible: false,
                    lockMode: CursorLockMode.None), message: "hidden + unlocked");
            Assert.IsFalse(
                condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: true, cursorVisible: false,
                    lockMode: CursorLockMode.Locked), message: "hidden + locked");
            Assert.IsFalse(
                condition: CoreAiChatPanel.IsChatInputAllowed(requiresVisibleCursor: true, cursorVisible: false,
                    lockMode: CursorLockMode.Confined),
                message: "hidden + confined");
        }

        [Test]
        public void RuntimeChatRequiresVisibleCursorOverride_PrecedenceOverConfig()
        {
            GameObject go = new(name: "CoreAiChatPanel_RuntimeChatRequiresVisibleCursor_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();

                // Config true, no override → follows config (true).
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { ChatRequiresVisibleCursor = true });
                Assert.IsTrue(condition: panel.EffectiveChatRequiresVisibleCursor);

                // Config true, override false → override wins.
                panel.SetRuntimeChatRequiresVisibleCursor(requiresVisibleCursor: false);
                Assert.IsFalse(condition: panel.EffectiveChatRequiresVisibleCursor);

                // Config true, override true → override wins (still true).
                panel.SetRuntimeChatRequiresVisibleCursor(requiresVisibleCursor: true);
                Assert.IsTrue(condition: panel.EffectiveChatRequiresVisibleCursor);

                // Config true, override cleared (null) → falls back to config (true).
                panel.SetRuntimeChatRequiresVisibleCursor(requiresVisibleCursor: null);
                Assert.IsTrue(condition: panel.EffectiveChatRequiresVisibleCursor);

                // Config false, no override → follows config (false).
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { ChatRequiresVisibleCursor = false });
                Assert.IsFalse(condition: panel.EffectiveChatRequiresVisibleCursor);

                // Config false, override true → override wins.
                panel.SetRuntimeChatRequiresVisibleCursor(requiresVisibleCursor: true);
                Assert.IsTrue(condition: panel.EffectiveChatRequiresVisibleCursor);

                // Config false, override false → override wins (still false).
                panel.SetRuntimeChatRequiresVisibleCursor(requiresVisibleCursor: false);
                Assert.IsFalse(condition: panel.EffectiveChatRequiresVisibleCursor);

                // ClearRuntimeHotkeyOverrides() also clears the cursor-gating override.
                panel.ClearRuntimeHotkeyOverrides();
                Assert.IsFalse(condition: panel.EffectiveChatRequiresVisibleCursor,
                    message: "falls back to config (false)");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void SetCollapsed_UpdatesStateAndNotifiesOverrideHook()
        {
            GameObject go = new(name: "CoreAiChatPanel_SetCollapsed_Test");
            try
            {
                TestableCollapsedPanel panel = go.AddComponent<TestableCollapsedPanel>();

                panel.SetCollapsed(collapsed: true, persist: false);
                panel.SetCollapsed(collapsed: false, persist: false);

                Assert.IsFalse(condition: panel.IsCollapsed);
                CollectionAssert.AreEqual(expected: new[] { true, false }, actual: panel.CollapsedChanges);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        private sealed class TestableCollapsedPanel : CoreAiChatPanel
        {
            public readonly List<bool> CollapsedChanges = new();

            protected override void OnCollapsedStateChanged(bool collapsed)
            {
                CollapsedChanges.Add(item: collapsed);
                base.OnCollapsedStateChanged(collapsed: collapsed);
            }
        }

        /// <summary>
        /// Regression: switching the active agent/role cleared <see cref="CoreAiChatPanel.MessageScroll"/>
        /// and reloaded only from the persisted store (per-role opt-in), so a live, unpersisted
        /// conversation was lost the moment the user switched away and back. The panel now keeps an
        /// in-memory per-role transcript cache that <c>HydrateStartupMessagesFromStore</c> falls back to.
        /// </summary>
        [Test]
        public void HydrateStartupMessagesFromStore_RoleSwitch_RestoresPriorRoleTranscriptFromCache()
        {
            GameObject go = new(name: "CoreAiChatPanel_RoleTranscriptCache_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { WelcomeMessage = "" });
                SetPrivateField(panel: panel, fieldName: "MessageScroll",
                    value: CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings));
                SetPrivateField(panel: panel, fieldName: "_activeRoleId", value: "RoleA");

                panel.AddMessage(text: "hello from A", isUser: true);
                panel.AddMessage(text: "hi, I'm A", isUser: false);
                Assert.AreEqual(expected: 2, actual: GetMessageScrollChildCount(panel: panel),
                    message: "RoleA messages rendered");

                SetPrivateField(panel: panel, fieldName: "_activeRoleId", value: "RoleB");
                InvokePrivate(panel: panel, methodName: "HydrateStartupMessagesFromStore");
                Assert.AreEqual(expected: 0, actual: GetMessageScrollChildCount(panel: panel),
                    message: "RoleB has no persisted history, no cache yet, and no configured welcome message");

                SetPrivateField(panel: panel, fieldName: "_activeRoleId", value: "RoleA");
                InvokePrivate(panel: panel, methodName: "HydrateStartupMessagesFromStore");

                Assert.AreEqual(expected: 2, actual: GetMessageScrollChildCount(panel: panel),
                    message: "RoleA transcript must be restored from the in-memory cache");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void ClearChat_RemovesRoleFromTranscriptCache_SwitchBackDoesNotResurrectClearedMessages()
        {
            GameObject go = new(name: "CoreAiChatPanel_ClearChat_CacheReset_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { WelcomeMessage = "" });
                SetPrivateField(panel: panel, fieldName: "MessageScroll",
                    value: CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings));
                SetPrivateField(panel: panel, fieldName: "_activeRoleId", value: "RoleA");

                panel.AddMessage(text: "hello from A", isUser: true);
                Assert.AreEqual(expected: 1, actual: GetMessageScrollChildCount(panel: panel));

                panel.ClearChat(clearChatHistory: true, clearLongTermMemory: false);
                Assert.AreEqual(expected: 0, actual: GetMessageScrollChildCount(panel: panel), message: "cleared");

                SetPrivateField(panel: panel, fieldName: "_activeRoleId", value: "RoleB");
                InvokePrivate(panel: panel, methodName: "HydrateStartupMessagesFromStore");
                SetPrivateField(panel: panel, fieldName: "_activeRoleId", value: "RoleA");
                InvokePrivate(panel: panel, methodName: "HydrateStartupMessagesFromStore");

                Assert.AreEqual(expected: 0, actual: GetMessageScrollChildCount(panel: panel),
                    message: "a cleared role must not resurrect its old messages from the in-memory cache");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        /// <summary>
        /// The header clear button calls <c>ClearChat()</c> directly, so a host that only guarded its own clear
        /// entry point missed it and kept inline rows "live" without a row in the tree. Every clear path now
        /// notifies <c>OnChatClearing</c> first, while the rows are still in the scroll.
        /// </summary>
        [Test]
        public void ClearButton_NotifiesOnChatClearingOnceBeforeScrollIsEmptied()
        {
            GameObject go = new(name: "CoreAiChatPanel_OnChatClearing_Button_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ClearingHookPanel panel = go.AddComponent<ClearingHookPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { WelcomeMessage = "" });
                SetPrivateField(panel: panel, fieldName: "MessageScroll",
                    value: CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings));
                panel.AddMessage(text: "hello", isUser: true);

                InvokePrivate(panel: panel, methodName: "OnClearClicked", args: new object[] { null });

                Assert.AreEqual(expected: 1, actual: panel.Calls.Count,
                    message: "the clear button must reach the hook exactly once");
                Assert.AreEqual(expected: (true, false, 1), actual: panel.Calls[index: 0],
                    message: "flags of ClearChat() and rows still present");
                Assert.AreEqual(expected: 0, actual: GetMessageScrollChildCount(panel: panel), message: "cleared");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void ClearChatWithFlags_PassesFlagsToOnChatClearing_AndThrowingHookDoesNotStopClear()
        {
            GameObject go = new(name: "CoreAiChatPanel_OnChatClearing_Flags_Test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                ClearingHookPanel panel = go.AddComponent<ClearingHookPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { WelcomeMessage = "" });
                SetPrivateField(panel: panel, fieldName: "MessageScroll",
                    value: CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings));
                panel.AddMessage(text: "hello", isUser: true);
                panel.Throw = true;

                panel.ClearChat(clearChatHistory: false, clearLongTermMemory: true);

                CollectionAssert.AreEqual(expected: new[] { (false, true, 1) }, actual: panel.Calls);
                Assert.AreEqual(expected: 0, actual: GetMessageScrollChildCount(panel: panel),
                    message: "a failing hook must not abort the clear");
                Assert.IsFalse(condition: panel.IsBusy, message: "the clearing flag must be released");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        public void HubTranscript_HidesWakeProvenanceAndPreservesIdenticalPlayerText(bool legacy, bool wrapped)
        {
            GameObject go = new(name: "Hub chat history test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                const string role = CoreAiChatOptions.DefaultRoleId;
                const string playerText = "Sub-agent news (not from the player): I am quoting the heading.";
                string wake = legacy
                    ? "Sub-agent news (not from the player):\r\n- builder-1 finished: Walls up.\r\n" +
                      "Tell the player in a sentence or two what changed. If the job needs another step, take it."
                    : SubAgentTeam.FormatWakeText(notices: new[]
                    {
                        new SubAgentNotice(agent: "builder-1", ok: false, text: "builder-1 paused: Add the roof.")
                    });
                string stored = wrapped ? new JObject { [propertyName: "hint"] = wake }.ToString() : wake;
                InMemoryAgentMemoryStore store = new();
                store.AppendChatMessage(roleId: role, role: "user", content: playerText, persistToDisk: false);
                store.AppendChatMessage(roleId: role, role: LeadWake.HistoryRole, content: stored, persistToDisk: false);
                store.AppendChatMessage(roleId: role, role: "user", content: stored, persistToDisk: false);
                store.AppendChatMessage(roleId: role, role: "assistant", content: "I will add the roof.",
                    persistToDisk: false);

                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions
                    { WelcomeMessage = "", LoadPersistedChatOnStartup = true });
                panel.BubbleRenderer = null;
                panel.ChatService = new CoreAiChatService(orchestrator: new TranscriptRunner(), memoryStore: store);
                ScrollView scroll = CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetPrivateField(panel: panel, fieldName: "MessageScroll", value: scroll);

                InvokePrivate(panel: panel, methodName: "HydrateStartupMessagesFromStore");

                Assert.AreEqual(expected: 3, actual: scroll.contentContainer.childCount);
                Assert.AreEqual(expected: playerText,
                    actual: scroll.contentContainer[0].Q<Label>(className: "coreai-user-message")?.text);
                Assert.AreEqual(expected: wake,
                    actual: scroll.contentContainer[1].Q<Label>(className: "coreai-user-message")?.text);
                Assert.AreEqual(expected: "I will add the roof.",
                    actual: scroll.contentContainer[2].Q<Label>(className: "coreai-ai-message")?.text);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public async Task HubTranscript_UpdatesOneExpandableTaskRowForItsConversation()
        {
            GameObject go = new(name: "Hub chat sub-agent rows test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            TaskCompletionSource<LlmCompletionResult> followUp = new(creationOptions: TaskCreationOptions.None);
            try
            {
                const string role = CoreAiChatOptions.DefaultRoleId;
                const string remaining = "Add the roof";
                int runs = 0;
                TranscriptRunner runner = new()
                {
                    Reply = async task =>
                    {
                        if (task.Hint == "Other actor task")
                            return SubmitWorkerOutcome(task: task, done: true, report: "Private work");

                        if (++runs > 1) await followUp.Task;
                        return SubmitWorkerOutcome(task: task, done: false, report: "", remaining: remaining);
                    }
                };
                LocalActorIdentityProvider identity = new(actorId: "hub-player");
                SubAgentDefinition builder = new(id: "builder", roleId: role, description: "Builds towers.",
                    allowedToolNames: System.Array.Empty<string>());
                using OrchestratorSessionRegistry sessions = new(
                    options: new OrchestratorModeOptions { Enabled = true, MaxSubAgentAutoContinues = 1 },
                    subAgents: new SubAgentRegistry(definitions: new[] { builder }), subAgentRunner: runner);
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions
                    { WelcomeMessage = "", LoadPersistedChatOnStartup = false });
                panel.SetActorIdentityProvider(actorIdentityProvider: identity);
                panel.ChatService = new CoreAiChatService(orchestrator: runner, actorIdentityProvider: identity)
                {
                    OrchestratorMode = new OrchestratorChatDriver(sessions: sessions)
                };
                ScrollView scroll = CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetPrivateField(panel: panel, fieldName: "MessageScroll", value: scroll);

                string key = OrchestratorSessionRegistry.ResolveConversationKey(conversationId: null,
                    actor: identity.GetActorContext(roleId: role), leadRoleId: role);
                SubAgentTeam team = sessions.GetOrCreate(conversationKey: key).Team;
                sessions.GetOrCreate(conversationKey: "other actor").Team.Start(subAgentId: "builder",
                    task: "Other actor task");
                panel.RefreshOrchestrationRows();
                Assert.AreEqual(expected: 0, actual: scroll.contentContainer.childCount);

                Assert.IsTrue(condition: team.Start(subAgentId: "builder", task: "Build a tower").Ok);
                for (int i = 0; runs < 2 && i < 200; i++) await Task.Yield();
                Assert.AreEqual(expected: 2, actual: runs);
                panel.RefreshOrchestrationRows();
                Assert.AreEqual(expected: 1, actual: scroll.contentContainer.childCount);
                Foldout row = (Foldout)scroll.contentContainer[0];
                Assert.AreEqual(expected: "builder-1: not finished: Add the roof", actual: row.text);
                Assert.IsFalse(condition: row.value);
                row.value = true;

                followUp.SetResult(result: new LlmCompletionResult { Ok = true });
                for (int i = 0; !team.Snapshot()[index: 0].IsIdle && i < 200; i++) await Task.Yield();
                panel.RefreshOrchestrationRows();
                panel.RefreshOrchestrationRows();
                Assert.AreEqual(expected: 1, actual: scroll.contentContainer.childCount);
                Assert.AreSame(expected: row, actual: scroll.contentContainer[0]);
                Assert.IsTrue(condition: row.value);
                StringAssert.StartsWith(expected: "builder-1: paused: stopped without finishing: Add the roof",
                    actual: row.text);
                StringAssert.Contains(expected: "Add the roof",
                    actual: row.Q<Label>(className: "coreai-chat-task-status__details")?.text);
                Assert.IsNull(anObject: scroll.Q<Label>(className: "coreai-user-message"));
            }
            finally
            {
                followUp.TrySetCanceled();
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task HubOnlyDispatchesOneToolEnabledWakeAndKeepsOneUnfinishedTaskRow(bool toolsOff)
        {
            GameObject go = new(name: "Hub-only lead wake test");
            GameObject panelHost = null;
            PanelSettings panelSettings = null;
            try
            {
                const string role = CoreAiChatOptions.DefaultRoleId;
                AiTaskRequest receivedWake = null;
                AiTaskRequest receivedPlayerTurn = null;
                int leadCalls = 0;
                TranscriptRunner runner = new()
                {
                    Reply = task =>
                    {
                        if (task.SourceTag == OrchestratorChatDriver.ChatSourceTag)
                        {
                            leadCalls++;
                            if (task.IsSubAgentWake) receivedWake = task;
                            else receivedPlayerTurn = task;
                        }
                        return Task.FromResult(result: task.SourceTag == OrchestratorChatDriver.ChatSourceTag
                            ? new LlmCompletionResult { Ok = true, Content = "The tower is built." }
                            : SubmitWorkerOutcome(task: task, done: false, report: "", remaining: "Add the roof"));
                    }
                };
                LocalActorIdentityProvider identity = new(actorId: "hub-only-player");
                using OrchestratorSessionRegistry sessions = new(
                    options: new OrchestratorModeOptions { Enabled = true, MaxNotDoneContinuations = 0,
                        MaxWakeTurnsPerInstruction = 1 },
                    subAgents: new SubAgentRegistry(definitions: new[]
                    {
                        new SubAgentDefinition(id: "builder", roleId: role, description: "Builds towers.",
                            allowedToolNames: System.Array.Empty<string>())
                    }), subAgentRunner: runner);
                OrchestratorChatDriver driver = new(sessions: sessions);
                WakePolicyPanel panel = go.AddComponent<WakePolicyPanel>();
                panel.ToolsOff = toolsOff;
                panel.SetRuntimeOptions(options: new CoreAiChatOptions { WelcomeMessage = "", EnableStreaming = false,
                    LoadPersistedChatOnStartup = false });
                panel.BubbleRenderer = null;
                panel.SetActorIdentityProvider(actorIdentityProvider: identity);
                panel.ChatService = new CoreAiChatService(orchestrator: runner, actorIdentityProvider: identity)
                {
                    OrchestratorMode = driver
                };
                ScrollView scroll = CreateAttachedMessageScroll(panelHost: out panelHost, panelSettings: out panelSettings);
                SetPrivateField(panel: panel, fieldName: "MessageScroll", value: scroll);
                SetPrivateField(panel: panel, fieldName: "_lifecycleActive", value: true);

                LeadTurn lead = await driver.BeginTurnAsync(request: new AiTaskRequest { RoleId = role, SourceTag = "Chat",
                    ActorContext = identity.GetActorContext(roleId: role), Hint = "Finish the tower" },
                    cancellationToken: CancellationToken.None);
                lead.Session.Team.Start(subAgentId: "builder", task: "Finish the tower");
                driver.EndTurn(turn: lead, outcome: OrchestrationPlanState.Completed);
                for (int i = 0; !lead.Session.Team.IsWakeDue && i < 200; i++) await Task.Yield();

                panel.RefreshOrchestrationRows();
                string noticeText;
                if (toolsOff)
                {
                    panel.RefreshOrchestrationRows();
                    Assert.IsFalse(condition: panel.IsRequestInProgress);
                    Assert.AreEqual(expected: 0, actual: leadCalls);
                    Assert.AreEqual(expected: 1, actual: lead.Session.Team.PendingNotices);
                    Assert.IsNull(anObject: scroll.Q<Label>(className: "coreai-user-message"));
                    panel.ToolsOff = false;
                    await panel.SubmitMessageFromExternalAsync(messageText: "Keep going");
                    Assert.IsNotNull(anObject: receivedPlayerTurn);
                    Assert.AreEqual(expected: "Keep going", actual: receivedPlayerTurn.Hint);
                    noticeText = receivedPlayerTurn.RequestSystemInstructions;
                    StringAssert.Contains(expected: SubAgentTeam.NewsHeading, actual: noticeText);
                }
                else
                {
                    for (int i = 0; (receivedWake == null || panel.IsRequestInProgress) && i < 200; i++)
                        await Task.Yield();
                    Assert.IsNotNull(anObject: receivedWake);
                    noticeText = receivedWake.Hint;
                    StringAssert.StartsWith(expected: "Sub-agent news (not from the player):", actual: noticeText);
                    Assert.IsNull(anObject: scroll.Q<Label>(className: "coreai-user-message"));
                }
                StringAssert.Contains(expected: "task t1 (builder-1): not finished: stopped without finishing: Add the roof",
                    actual: noticeText);
                StringAssert.Contains(expected: "Continue with agent_send and task_id t1", actual: noticeText);

                panel.RefreshOrchestrationRows();
                Assert.AreEqual(expected: 1, actual: leadCalls);
                List<VisualElement> messages = scroll.Query<VisualElement>(className: "coreai-message-row").ToList();
                Assert.AreEqual(expected: toolsOff ? 2 : 1, actual: messages.Count);
                if (toolsOff)
                    Assert.AreEqual(expected: "Keep going",
                        actual: messages[index: 0].Q<Label>(className: "coreai-user-message")?.text);
                Assert.AreEqual(expected: "The tower is built.",
                    actual: messages[index: messages.Count - 1].Q<Label>(className: "coreai-ai-message")?.text);
                List<Foldout> rows = scroll.Query<Foldout>(className: "coreai-chat-task-status").ToList();
                Assert.AreEqual(expected: 1, actual: rows.Count);
                StringAssert.Contains(expected: "Add the roof", actual: rows[index: 0].text);
                Assert.IsNull(anObject: scroll.Q<Label>(className: "coreai-tool-call-message"));
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
                Object.DestroyImmediate(obj: panelHost);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void HubTranscript_ClearReleasesDiscardedTaskRow()
        {
            GameObject go = new(name: "Hub task row lifetime test");
            try
            {
                const string role = CoreAiChatOptions.DefaultRoleId;
                TranscriptRunner runner = new()
                {
                    Reply = task => Task.FromResult(result: SubmitWorkerOutcome(task: task, done: true,
                        report: "Tower built."))
                };
                LocalActorIdentityProvider identity = new(actorId: "hub-player");
                using OrchestratorSessionRegistry sessions = new(
                    options: new OrchestratorModeOptions { Enabled = true },
                    subAgents: new SubAgentRegistry(definitions: new[]
                    {
                        new SubAgentDefinition(id: "builder", roleId: role, description: "Builds towers.",
                            allowedToolNames: System.Array.Empty<string>())
                    }), subAgentRunner: runner);
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                panel.SetRuntimeOptions(options: new CoreAiChatOptions
                    { WelcomeMessage = "", LoadPersistedChatOnStartup = false });
                panel.SetActorIdentityProvider(actorIdentityProvider: identity);
                panel.ChatService = new CoreAiChatService(orchestrator: runner, actorIdentityProvider: identity)
                    { OrchestratorMode = new OrchestratorChatDriver(sessions: sessions) };
                ScrollView scroll = new();
                SetPrivateField(panel: panel, fieldName: "MessageScroll", value: scroll);
                string key = OrchestratorSessionRegistry.ResolveConversationKey(conversationId: null,
                    actor: identity.GetActorContext(roleId: role), leadRoleId: role);
                sessions.GetOrCreate(conversationKey: key).Team.Start(subAgentId: "builder", task: "Build a tower");
                panel.RefreshOrchestrationRows();

                System.WeakReference row = ClearTaskRow(panel: panel, scroll: scroll);
                System.GC.Collect();
                System.GC.WaitForPendingFinalizers();
                System.GC.Collect();

                Assert.IsFalse(condition: row.IsAlive);
                System.GC.KeepAlive(obj: panel);
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static System.WeakReference ClearTaskRow(CoreAiChatPanel panel, ScrollView scroll)
        {
            Assert.AreEqual(expected: 1, actual: scroll.contentContainer.childCount);
            Foldout row = (Foldout)scroll.contentContainer[0];
            System.WeakReference reference = new(target: row);
            panel.ClearChat(clearChatHistory: false, clearLongTermMemory: false);
            Assert.AreEqual(expected: 0, actual: scroll.contentContainer.childCount);
            return reference;
        }

        private sealed class WakePolicyPanel : CoreAiChatPanel
        {
            public bool ToolsOff { get; set; }

            protected override AiTaskRequest BuildAiTaskRequest(string userText, string roleId)
            {
                AiTaskRequest request = base.BuildAiTaskRequest(userText: userText, roleId: roleId);
                if (ToolsOff) request.ForcedToolMode = LlmToolChoiceMode.None;
                return request;
            }
        }

        private static LlmCompletionResult SubmitWorkerOutcome(AiTaskRequest task, bool done, string report,
            string remaining = "")
        {
            Assert.AreEqual(expected: "{\"success\":true}",
                actual: task.FinishTask.Submit(done: done, report: report, remaining: remaining));
            return new LlmCompletionResult { Ok = true };
        }

        private sealed class TranscriptRunner : IAiOrchestrationService, IAiTaskResultService
        {
            public System.Func<AiTaskRequest, Task<LlmCompletionResult>> Reply { get; set; }

            public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default) => Reply(arg: task);

            public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default) =>
                (await RunTaskResultAsync(task: task, cancellationToken: cancellationToken)).Content;

            public void CancelTasks(string cancellationScope) { }
        }

        private sealed class ClearingHookPanel : CoreAiChatPanel
        {
            public readonly List<(bool History, bool Memory, int RowsAtHook)> Calls = new();

            public bool Throw { get; set; }

            protected override void OnChatClearing(bool clearChatHistory, bool clearLongTermMemory)
            {
                Calls.Add(item: (clearChatHistory, clearLongTermMemory, GetMessageScrollChildCount()));
                if (Throw) throw new System.InvalidOperationException(message: "hook failure");
            }
        }

        private static void SetPrivateField<T>(CoreAiChatPanel panel, string fieldName, T value)
        {
            typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(obj: panel, value: value);
        }

        private static Label CreateAttachedLongRequestHint(
            out GameObject panelHost,
            out PanelSettings panelSettings,
            string text = "")
        {
            panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelHost = new GameObject(name: "CoreAiChatPanel_LongRequestHint_PanelHost_Test");
            panelHost.SetActive(value: false);
            UIDocument document = panelHost.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            panelHost.SetActive(value: true);

            Label hint = new(text: text);
            document.rootVisualElement.Add(child: hint);
            Assert.IsNotNull(anObject: hint.panel,
                message: "Long request hint test label must be attached to a UI Toolkit panel.");
            return hint;
        }

        private static T GetPrivateField<T>(CoreAiChatPanel panel, string fieldName)
        {
            return (T)typeof(CoreAiChatPanel)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: panel);
        }

        /// <summary>
        /// <see cref="ScrollView.schedule"/> (used by <c>ScrollToBottom</c>) needs a real panel, so message
        /// bubbles can't be rendered into a detached <see cref="ScrollView"/> in EditMode — attach one the
        /// same way <see cref="CreateAttachedLongRequestHint"/> does.
        /// </summary>
        private static ScrollView CreateAttachedMessageScroll(out GameObject panelHost, out PanelSettings panelSettings)
        {
            panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelHost = new GameObject(name: "CoreAiChatPanel_MessageScroll_PanelHost_Test");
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
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: panel, parameters: null);
        }

        private static void InvokePrivate(CoreAiChatPanel panel, string methodName)
        {
            typeof(CoreAiChatPanel)
                .GetMethod(name: methodName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(obj: panel, parameters: null);
        }

        private static void InvokePrivate(CoreAiChatPanel panel, string methodName, params object[] args)
        {
            typeof(CoreAiChatPanel)
                .GetMethod(name: methodName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(obj: panel, parameters: args);
        }
    }
}
