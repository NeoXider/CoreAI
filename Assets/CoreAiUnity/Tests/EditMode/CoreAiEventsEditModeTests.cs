using System;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class CoreAiEventsEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            CoreAiEvents.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiEvents.ClearAll();
        }

        [Test]
        public void CoreAiEvents_SubscribeAndPublish_NoPayload_TriggersCallback()
        {
            bool triggered = false;

            CoreAiEvents.Subscribe(eventName: "my_event", () => triggered = true);
            CoreAiEvents.Publish(eventName: "my_event");

            Assert.IsTrue(condition: triggered);
        }

        [Test]
        public void CoreAiEvents_SubscribeAndPublish_WithPayload_TriggersCallbackWithPayload()
        {
            string receivedPayload = null;

            CoreAiEvents.Subscribe(eventName: "my_payload_event", (payload) => receivedPayload = payload);
            CoreAiEvents.Publish(eventName: "my_payload_event", payload: "Hello World");

            Assert.AreEqual(expected: "Hello World", actual: receivedPayload);
        }

        [Test]
        public void CoreAiEvents_Unsubscribe_StopsTriggering()
        {
            int triggerCount = 0;
            Action handler = () => triggerCount++;

            CoreAiEvents.Subscribe(eventName: "once_event", handler: handler);
            CoreAiEvents.Publish(eventName: "once_event");

            CoreAiEvents.Unsubscribe(eventName: "once_event", handler: handler);
            CoreAiEvents.Publish(eventName: "once_event");

            Assert.AreEqual(expected: 1, actual: triggerCount);
        }

        [Test]
        public void Publish_NoPayload_ThrowingSubscriber_DoesNotBlockOthers()
        {
            bool secondTriggered = false;

            CoreAiEvents.Subscribe(eventName: "resilient_event",
                () => throw new InvalidOperationException(message: "stale"));
            CoreAiEvents.Subscribe(eventName: "resilient_event", () => secondTriggered = true);

            Assert.DoesNotThrow(() => CoreAiEvents.Publish(eventName: "resilient_event"));
            Assert.IsTrue(condition: secondTriggered,
                message: "A throwing subscriber must not stop dispatch to the rest.");
        }

        [Test]
        public void Publish_WithPayload_ThrowingSubscriber_DoesNotBlockOthers()
        {
            string received = null;

            CoreAiEvents.Subscribe(eventName: "resilient_payload",
                (_) => throw new InvalidOperationException(message: "stale"));
            CoreAiEvents.Subscribe(eventName: "resilient_payload", (payload) => received = payload);

            Assert.DoesNotThrow(() => CoreAiEvents.Publish(eventName: "resilient_payload", payload: "ok"));
            Assert.AreEqual(expected: "ok", actual: received,
                message: "A throwing payload subscriber must not stop dispatch to the rest.");
        }

        [Test]
        public void AgentBuilder_WithEventTool_StoresDelegateToolSuccessfully()
        {
            AgentConfig config = new AgentBuilder(roleId: "tester")
                .WithEventTool(name: "test_event", description: "Triggers a test event")
                .WithEventTool(name: "test_payload_event", description: "Triggers with payload", hasStringPayload: true)
                .Build();

            Assert.AreEqual(expected: 2, actual: config.Tools.Count);
            Assert.IsInstanceOf<DelegateLlmTool>(actual: config.Tools[index: 0]);
            Assert.IsInstanceOf<DelegateLlmTool>(actual: config.Tools[index: 1]);

            Assert.AreEqual(expected: "test_event", actual: config.Tools[index: 0].Name);
            Assert.AreEqual(expected: "test_payload_event", actual: config.Tools[index: 1].Name);
        }

        [Test]
        public void AgentBuilder_WithAction_StoresDelegateSuccessfully()
        {
            int value = 0;
            Action<int> addAction = (amount) => value += amount;

            AgentConfig config = new AgentBuilder(roleId: "action_tester")
                .WithAction(name: "add_value", description: "Adds value", action: addAction)
                .Build();

            Assert.AreEqual(expected: 1, actual: config.Tools.Count);
            DelegateLlmTool delTool = config.Tools[index: 0] as DelegateLlmTool;
            Assert.IsNotNull(anObject: delTool);
            Assert.AreEqual(expected: "add_value", actual: delTool.Name);

            // Invoke delegate directly
            delTool.ActionDelegate.DynamicInvoke(5);
            Assert.AreEqual(expected: 5, actual: value);
        }
    }
}
