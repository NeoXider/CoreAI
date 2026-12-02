using System;
using System.Reflection;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEngine.UIElements;
#if COREAI_HAS_LLMUNITY
using CoreAI.WebGl;
#endif

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Verifies truthful local-operation/automatic-persistence receipts without an IndexedDB
    /// completion claim, plus bounded unsupported-local-model scene scanning. Browser durability
    /// requires a separate real reload check; Unity supplies no browser-completion callback here.
    /// </summary>
    public sealed class CoreAiWebGlQaEditModeTests
    {
        /// <summary>
        /// Controls a synchronous operation receipt, including callbacks before the operation returns.
        /// Global durability confirmation deliberately returns true to detect false promotion of failures.
        /// </summary>
        private sealed class ControlledReceiptWorldStateManager : IWorldStateManager, IWorldStateWriteResults
        {
            public bool HasSavedState { get; set; }
            public WorldStateWriteResult Result = new(status: WorldStateWriteStatus.Succeeded, persistenceArmed: true);
            public Exception Failure;
            public Action BeforeReceipt;

            public bool WorldRestoreCompleted => true;

            public int SaveCount { get; private set; }

            public int ResetCount { get; private set; }

            public int ConfirmationCalls { get; private set; }

            public event Action StateReset;

            public event Action RestoreCompleted
            {
                add { }
                remove { }
            }

            public void Save()
            {
                SaveWithResult();
            }

            public void Reset()
            {
                ResetWithResult();
            }

            public WorldStateWriteResult SaveWithResult()
            {
                return Write(reset: false);
            }

            public WorldStateWriteResult ResetWithResult()
            {
                return Write(reset: true);
            }

            public bool TryLoad(string sceneName = null)
            {
                return false;
            }

            private WorldStateWriteResult Write(bool reset)
            {
                if (reset)
                    ResetCount++;
                else
                    SaveCount++;
                if (Failure != null) throw Failure;
                if (Result.LocalOperationSucceeded)
                {
                    HasSavedState = !reset;
                    if (reset) StateReset?.Invoke();
                }

                BeforeReceipt?.Invoke();
                return Result;
            }

            public void StartAutoSave(float intervalSeconds)
            {
            }

            public void ConfirmDurability(Action<bool> onConfirmed)
            {
                ConfirmationCalls++;
                onConfirmed(obj: true);
            }
        }

        [Test]
        public void StatusText_WhileLocalOperationIsPending_KeepsTheLastInventoryText()
        {
            Assert.AreEqual(
                expected: "Has saved state: No",
                actual: WorldStateHubPage.ComposeStatusText(flushPending: true,
                    lastConfirmedText: "Has saved state: No", hasSavedState: true),
                message: "An operation that has not returned must not publish its changed inventory.");
            Assert.AreEqual(
                expected: "Has saved state: Yes",
                actual: WorldStateHubPage.ComposeStatusText(flushPending: true,
                    lastConfirmedText: "Has saved state: Yes", hasSavedState: false),
                message: "Reset World must also retain the previous inventory until its operation returns.");
            Assert.AreEqual(
                expected: "Has saved state: Yes",
                actual: WorldStateHubPage.ComposeStatusText(flushPending: false,
                    lastConfirmedText: "Has saved state: No", hasSavedState: true),
                message: "Completed inventory reports local presence without asserting browser durability.");
            Assert.AreEqual(
                expected: "Has saved state: No",
                actual: WorldStateHubPage.ComposeStatusText(flushPending: false,
                    lastConfirmedText: "Has saved state: Yes", hasSavedState: false));
        }

        [Test]
        public void SaveNow_LocalWriteAndArmingReceiptDoesNotClaimBrowserCompletion()
        {
            ControlledReceiptWorldStateManager manager = new();
            WorldStateHubPage page = new(manager: manager);
            VisualElement panel = (VisualElement)page.CreatePageContent();
            Label status = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-status");
            Button save = FindByName<Button>(root: panel, name: "coreai-hub-worldstate-save");

            Click(button: save);

            Assert.AreEqual(expected: 1, actual: manager.SaveCount, message: "Save Now must still perform the write.");
            Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
            Assert.AreEqual(expected: "Has saved state: Yes", actual: status.text);
            Label durability = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-durability");
            Assert.AreEqual(expected: WorldStateHubPage.FlushConfirmedText, actual: durability.text);
            StringAssert.Contains(expected: "automatic persistence is armed", actual: durability.text);
            StringAssert.Contains(expected: "Browser completion is not confirmed", actual: durability.text);
            StringAssert.DoesNotContain(expected: "survives a reload", actual: durability.text);
            page.OnDestroyed();
        }

        [TestCase(arg1: WorldStateWriteStatus.Failed, arg2: true, arg3: "unconfirmed")]
        [TestCase(arg1: WorldStateWriteStatus.Succeeded, arg2: false, arg3: "NOT armed")]
        public void SaveNow_FailedLocalWriteOrRefusedArmingCannotUseGlobalConfirmation(
            WorldStateWriteStatus status, bool armed, string expected)
        {
            ControlledReceiptWorldStateManager manager = new()
            {
                Result = new WorldStateWriteResult(status: status, persistenceArmed: armed, error: "write refused")
            };
            WorldStateHubPage page = new(manager: manager);
            VisualElement panel = (VisualElement)page.CreatePageContent();
            Label durability = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-durability");
            Button save = FindByName<Button>(root: panel, name: "coreai-hub-worldstate-save");

            Click(button: save);
            StringAssert.Contains(expected: expected, actual: durability.text);
            Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls,
                message: "A global true arming result cannot acknowledge a failed local operation.");
            Assert.IsTrue(condition: save.enabledSelf);
            page.OnDestroyed();
        }

        [Test]
        public void ResetWorld_UpdatesLocalInventoryWithoutClaimingBrowserCommit()
        {
            ControlledReceiptWorldStateManager manager = new() { HasSavedState = true };
            WorldStateHubPage page = new(manager: manager);
            VisualElement panel = (VisualElement)page.CreatePageContent();
            Label status = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-status");
            Button reset = FindByName<Button>(root: panel, name: "coreai-hub-worldstate-reset");
            Assert.AreEqual(expected: "Has saved state: Yes", actual: status.text);

            Click(button: reset);
            Assert.AreEqual(expected: 0, actual: manager.ResetCount);
            Click(button: FindByName<Button>(root: panel, name: "coreai-hub-worldstate-confirm"));

            Assert.AreEqual(expected: 1, actual: manager.ResetCount);
            Assert.AreEqual(expected: "Has saved state: No", actual: status.text);
            StringAssert.Contains(expected: "Browser completion is not confirmed",
                actual: FindByName<Label>(root: panel, name: "coreai-hub-worldstate-durability").text);
            Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
            page.OnDestroyed();
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void OperationReceipt_DisablesControlsAndSuppressesReentrantWritesUntilItReturns(bool resetOperation)
        {
            ControlledReceiptWorldStateManager manager = new() { HasSavedState = resetOperation };
            WorldStateHubPage page = new(manager: manager);
            VisualElement panel = (VisualElement)page.CreatePageContent();
            Button save = FindByName<Button>(root: panel, name: "coreai-hub-worldstate-save");
            Button reset = FindByName<Button>(root: panel, name: "coreai-hub-worldstate-reset");

            bool controlsDisabled = false;
            bool callbackCompleted = false;
            string pendingText = null;
            string inventoryText = null;
            int writesBeforeReceipt = 0;
            manager.BeforeReceipt = () =>
            {
                controlsDisabled = !save.enabledSelf && !reset.enabledSelf;
                pendingText = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-durability").text;
                inventoryText = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-status").text;
                Click(button: save);
                Click(button: reset);
                writesBeforeReceipt = manager.SaveCount + manager.ResetCount;
                callbackCompleted = true;
            };

            Click(button: resetOperation ? reset : save);
            if (resetOperation) Click(button: FindByName<Button>(root: panel, name: "coreai-hub-worldstate-confirm"));

            Assert.IsTrue(condition: callbackCompleted,
                message: "The controlled operation must reach the receipt boundary.");
            Assert.IsTrue(condition: controlsDisabled);
            Assert.AreEqual(expected: WorldStateHubPage.FlushPendingText, actual: pendingText);
            Assert.AreEqual(expected: resetOperation ? "Has saved state: Yes" : "Has saved state: No",
                actual: inventoryText);
            Assert.AreEqual(expected: 1, actual: writesBeforeReceipt,
                message: "Reentrant actions cannot start a second write before the current receipt returns.");
            Assert.IsTrue(condition: save.enabledSelf, message: "Controls must re-enable after the operation returns.");
            Assert.IsTrue(condition: reset.enabledSelf);
            Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
            page.OnDestroyed();
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void OperationExceptionOrCancellationRestoresControlsAndAllowsAnHonestRetry(bool cancelled)
        {
            ControlledReceiptWorldStateManager manager = new()
            {
                Failure = cancelled
                    ? new OperationCanceledException()
                    : new InvalidOperationException(message: "write refused")
            };
            WorldStateHubPage page = new(manager: manager);
            VisualElement panel = (VisualElement)page.CreatePageContent();
            Button save = FindByName<Button>(root: panel, name: "coreai-hub-worldstate-save");
            Label durability = FindByName<Label>(root: panel, name: "coreai-hub-worldstate-durability");
            Click(button: save);
            StringAssert.Contains(expected: cancelled ? "cancelled" : "write refused", actual: durability.text);
            Assert.IsTrue(condition: save.enabledSelf);
            manager.Failure = null;
            Click(button: save);
            Assert.AreEqual(expected: 2, actual: manager.SaveCount);
            Assert.AreEqual(expected: WorldStateHubPage.FlushConfirmedText, actual: durability.text);
            Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
            page.OnDestroyed();
        }

#if COREAI_HAS_LLMUNITY
        [Test]
        public void LlmUnitySceneGuard_DoesNotRescanEveryFrame_AfterTheSettlingWindow()
        {
            Assert.IsTrue(
                condition: CoreAiWebGlLlmUnitySceneGuard.ShouldRescan(framesSinceSceneChange: 0,
                    secondsSinceLastScan: 0f),
                message: "The frames right after a scene load must still rescan: LLMUnity behaviours are " +
                         "disabled post-Awake.");
            Assert.IsTrue(
                condition: CoreAiWebGlLlmUnitySceneGuard.ShouldRescan(
                    framesSinceSceneChange: CoreAiWebGlLlmUnitySceneGuard.SettlingFrames - 1,
                    secondsSinceLastScan: 0f));

            Assert.IsFalse(
                condition: CoreAiWebGlLlmUnitySceneGuard.ShouldRescan(
                    framesSinceSceneChange: CoreAiWebGlLlmUnitySceneGuard.SettlingFrames, secondsSinceLastScan: 0f),
                message: "Past the settling window a FindObjectsByType<MonoBehaviour>(Include) sweep of the " +
                         "whole scene on every browser frame is unbounded per-frame cost and garbage.");
            Assert.IsFalse(
                condition: CoreAiWebGlLlmUnitySceneGuard.ShouldRescan(
                    framesSinceSceneChange: int.MaxValue,
                    secondsSinceLastScan: CoreAiWebGlLlmUnitySceneGuard.RescanIntervalSeconds - 0.01f));

            Assert.IsTrue(
                condition: CoreAiWebGlLlmUnitySceneGuard.ShouldRescan(
                    framesSinceSceneChange: int.MaxValue,
                    secondsSinceLastScan: CoreAiWebGlLlmUnitySceneGuard.RescanIntervalSeconds),
                message: "Containment must not stop: a later additive load still gets swept.");
        }
#endif

        private static void Click(Button button)
        {
            Assert.IsNotNull(anObject: button);
            // WHY: UIElements pointer events need a live panel, which an EditMode fixture has not
            // built; the page's own click handler is the unit under test, so invoke the delegate the
            // Button was constructed with, read straight off the Clickable.
            Clickable clickable = button.clickable;
            Assert.IsNotNull(anObject: clickable, message: "Button.clickable was not set.");
            Action clicked = null;
            for (Type type = clickable.GetType(); type != null && clicked == null; type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(
                             bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (field.FieldType == typeof(Action) && field.GetValue(obj: clickable) is Action handler)
                    {
                        clicked = handler;
                        break;
                    }

            Assert.IsNotNull(anObject: clicked, message: "No click handler is bound to the button.");
            clicked.Invoke();
        }

        private static T FindByName<T>(VisualElement root, string name) where T : VisualElement
        {
            T found = root.Q<T>(name: name);
            Assert.IsNotNull(anObject: found, message: $"Element '{name}' not found on the World page.");
            return found;
        }
    }
}
