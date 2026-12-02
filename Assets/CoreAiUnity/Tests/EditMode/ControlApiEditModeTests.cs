#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Reflection;
using CoreAI.Messaging;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the <see cref="CoreAi"/> control API:
    /// — OnToolExecuted event firing;
    /// - ClearContext with granular flags;
    /// — NotifyToolExecuted error safety.
    /// </summary>
    [TestFixture]
    public sealed class ControlApiEditModeTests
    {
        [TearDown]
        public void TearDown()
        {
            // Cleanup static event listeners after each test
            ClearOnToolExecutedSubscribers();
            ClearToolCallSubscribers();
            CoreAi.ClearToolCallHistory();
        }

        // ===================== OnToolExecuted =====================

        [Test]
        public void NotifyToolExecuted_FiresEventWithCorrectData()
        {
            string capturedRoleId = null;
            string capturedToolName = null;
            IDictionary<string, object> capturedArgs = null;
            object capturedResult = null;

            CoreAi.OnToolExecuted += (roleId, toolName, args, result) =>
            {
                capturedRoleId = roleId;
                capturedToolName = toolName;
                capturedArgs = args;
                capturedResult = result;
            };

            Dictionary<string, object> testArgs = new() { { "x", 42 }, { "mode", "fast" } };
            CoreAi.NotifyToolExecuted(roleId: "Teacher", toolName: "spawn_item", arguments: testArgs,
                result: "item_123");

            Assert.AreEqual(expected: "Teacher", actual: capturedRoleId);
            Assert.AreEqual(expected: "spawn_item", actual: capturedToolName);
            Assert.AreEqual(expected: 42, actual: capturedArgs[key: "x"]);
            Assert.AreEqual(expected: "fast", actual: capturedArgs[key: "mode"]);
            Assert.AreEqual(expected: "item_123", actual: capturedResult);
        }

        [Test]
        public void NotifyToolExecuted_NullArgs_DoesNotCrash()
        {
            bool wasCalled = false;
            CoreAi.OnToolExecuted += (_, _, _, _) => wasCalled = true;

            Assert.DoesNotThrow(() =>
                CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool_name", arguments: null, result: null));

            Assert.IsTrue(condition: wasCalled);
        }

        [Test]
        public void NotifyToolExecuted_SubscriberThrows_DoesNotPropagateException()
        {
            CoreAi.OnToolExecuted += (_, _, _, _) =>
                throw new InvalidOperationException(message: "Bad subscriber");
            CoreAi.OnToolExecuted += (_, _, _, _) => { };

            // NotifyToolExecuted wraps in try/catch, should not throw
            Assert.DoesNotThrow(() =>
                CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool_name", arguments: null, result: null));

            // Note: due to multicast delegate behavior, exception in first handler
            // may prevent second handler from executing. The key assertion is no exception propagates.
        }

        [Test]
        public void NotifyToolExecuted_NoSubscribers_DoesNotCrash()
        {
            // No subscribers registered — should be a no-op
            Assert.DoesNotThrow(() =>
                CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool_name", arguments: null, result: null));
        }

        [Test]
        public void NotifyToolExecuted_MultipleSubscribers_AllReceiveEvent()
        {
            int callCount = 0;
            CoreAi.OnToolExecuted += (_, _, _, _) => callCount++;
            CoreAi.OnToolExecuted += (_, _, _, _) => callCount++;
            CoreAi.OnToolExecuted += (_, _, _, _) => callCount++;

            CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool", arguments: null, result: null);

            Assert.AreEqual(expected: 3, actual: callCount, message: "All three subscribers should be called");
        }

        [Test]
        public void NotifyToolExecuted_SubscriberThrows_StillCallsLaterSubscribers()
        {
            int callCount = 0;
            CoreAi.OnToolExecuted += (_, _, _, _) =>
                throw new InvalidOperationException(message: "Bad subscriber");
            CoreAi.OnToolExecuted += (_, _, _, _) => callCount++;

            CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool_name", arguments: null, result: null);

            Assert.AreEqual(expected: 1, actual: callCount,
                message: "A throwing subscriber must not block later subscribers.");
        }

        // ===================== Tool-call lifecycle API =====================

        [Test]
        public void ToolCallLifecycle_RecordsHistoryAndNotifiesSubscribers()
        {
            List<LlmToolCallRecord> records = new();
            using IDisposable sub = CoreAi.SubscribeToolCalls(handler: records.Add);

            LlmToolCallInfo info = new(traceId: "trace-1", roleId: "Teacher", callId: "call-1", toolName: "spawn_item",
                argumentsJson: "{\"id\":1}");
            CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(info: info));
            CoreAi.NotifyToolCallCompleted(evt: new LlmToolCallCompleted(info: info, resultJson: "{\"ok\":true}",
                durationMs: 12.5));

            IReadOnlyList<LlmToolCallRecord> snapshot = CoreAi.GetToolCallHistorySnapshot();
            Assert.AreEqual(expected: 2, actual: records.Count);
            Assert.AreEqual(expected: 2, actual: snapshot.Count);
            Assert.AreEqual(expected: "started", actual: snapshot[index: 0].Status);
            Assert.AreEqual(expected: "completed", actual: snapshot[index: 1].Status);
            Assert.AreEqual(expected: "Teacher", actual: snapshot[index: 1].Info.RoleId);
            Assert.AreEqual(expected: "spawn_item", actual: snapshot[index: 1].Info.ToolName);
            Assert.AreEqual(expected: "{\"ok\":true}", actual: snapshot[index: 1].ResultJson);
        }

        [Test]
        public void SubscribeToolCalls_DisposeStopsNotifications()
        {
            int callCount = 0;
            IDisposable sub = CoreAi.SubscribeToolCalls(_ => callCount++);
            sub.Dispose();

            CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(traceId: "trace", roleId: "Role", toolName: "tool",
                argumentsJson: "{}"));

            Assert.AreEqual(expected: 0, actual: callCount);
        }

        [Test]
        public void SubscribeToolCalls_ReplayExisting_ReplaysSnapshot()
        {
            CoreAi.NotifyToolCallFailed(evt: new LlmToolCallFailed(traceId: "trace", roleId: "Role", toolName: "tool",
                argumentsJson: "{}", error: "boom", durationMs: 3));

            List<LlmToolCallRecord> replayed = new();
            using IDisposable sub = CoreAi.SubscribeToolCalls(handler: replayed.Add, replayExisting: true);

            Assert.AreEqual(expected: 1, actual: replayed.Count);
            Assert.AreEqual(expected: "failed", actual: replayed[index: 0].Status);
            Assert.AreEqual(expected: "boom", actual: replayed[index: 0].Error);
        }

        // ===================== ClearContext (no LifetimeScope - EditMode) =====================

        [Test]
        public void ClearContext_WithoutScope_DoesNotThrow()
        {
            // EditMode has no CoreAILifetimeScope, so ClearContext must do its work silently
            Assert.DoesNotThrow(() =>
                CoreAi.ClearContext(roleId: "SomeRole", clearChatHistory: true, clearLongTermMemory: false));
        }

        [Test]
        public void ClearContext_BothFlagsTrue_DoesNotThrow()
        {
            Assert.DoesNotThrow(() =>
                CoreAi.ClearContext(roleId: "SomeRole", clearChatHistory: true, clearLongTermMemory: true));
        }

        [Test]
        public void ClearContext_BothFlagsFalse_DoesNotThrow()
        {
            // Edge case: nothing to clear
            Assert.DoesNotThrow(() =>
                CoreAi.ClearContext(roleId: "SomeRole", clearChatHistory: false, clearLongTermMemory: false));
        }

        // ===================== StopAgent (no LifetimeScope - EditMode) =====================

        [Test]
        public void StopAgent_WithoutScope_DoesNotThrow()
        {
            // EditMode has no orchestrator; the call must still be safe to make
            Assert.DoesNotThrow(() => CoreAi.StopAgent(roleId: "SomeRole"));
        }

        // ===================== Helpers =====================

        /// <summary>
        /// Clear all subscribers from the static OnToolExecuted event.
        /// Uses reflection to reset the event field since we can't -= all handlers otherwise.
        /// </summary>
        private static void ClearOnToolExecutedSubscribers()
        {
            FieldInfo field = typeof(CoreAi).GetField(name: "OnToolExecuted",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic |
                             BindingFlags.Public);

            // For events, the backing field has the same name
            FieldInfo eventField = typeof(CoreAi).GetField(name: "OnToolExecuted",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);

            if (eventField != null)
                eventField.SetValue(obj: null, value: null);
            else if (field != null) field.SetValue(obj: null, value: null);
        }

        private static void ClearToolCallSubscribers()
        {
            ClearStaticEvent(eventName: "OnToolCallStarted");
            ClearStaticEvent(eventName: "OnToolCallCompleted");
            ClearStaticEvent(eventName: "OnToolCallFailed");
            ClearStaticEvent(eventName: "OnToolCallRecord");
        }

        private static void ClearStaticEvent(string eventName)
        {
            FieldInfo eventField = typeof(CoreAi).GetField(
                name: eventName,
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            eventField?.SetValue(obj: null, value: null);
        }
    }
}
#endif
