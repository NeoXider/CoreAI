using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// <c>list_components</c> results must travel with the call. Tool calls run in parallel through
    /// <c>ToolExecutionPolicy</c>, so a listing published on shared executor state would hand the model
    /// one object's components labelled as another's.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiComponentCommandExecutorListEditModeTests
    {
        private readonly List<GameObject> _createdObjects = new();
        private CoreAiComponentCommandExecutor _executor;

        [SetUp]
        public void SetUp()
        {
            _executor = new CoreAiComponentCommandExecutor(logger: new NullGameLogger());
        }

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _createdObjects)
                if (go != null)
                    Object.DestroyImmediate(obj: go);

            _createdObjects.Clear();
        }

        [Test]
        public void ListComponents_TwoInterleavedCalls_EachCallKeepsItsOwnResult()
        {
            string withRigidbody = CreateObject(typeof(Rigidbody));
            string withLight = CreateObject(typeof(Light));

            Assert.IsTrue(condition: Execute(
                envelope: CoreAiComponentCommandEnvelope.ListComponents(targetName: withRigidbody),
                listedComponents: out List<string> firstResult));
            Assert.IsTrue(condition: Execute(
                envelope: CoreAiComponentCommandEnvelope.ListComponents(targetName: withLight),
                listedComponents: out List<string> secondResult));

            Assert.Contains(expected: nameof(Rigidbody), actual: firstResult,
                message: "The first call must still describe its own object after a second call ran.");
            CollectionAssert.DoesNotContain(collection: firstResult, actual: nameof(Light));

            Assert.Contains(expected: nameof(Light), actual: secondResult);
            CollectionAssert.DoesNotContain(collection: secondResult, actual: nameof(Rigidbody));
        }

        [Test]
        public void NonListAction_ReturnsAnEmptyComponentListing()
        {
            string target = CreateObject();

            Assert.IsTrue(condition: Execute(
                envelope: CoreAiComponentCommandEnvelope.Add(targetName: target, type: "rigidbody"),
                listedComponents: out List<string> listed));

            Assert.IsNotNull(anObject: listed);
            Assert.IsEmpty(collection: listed);
        }

        [Test]
        public void ListComponents_UnknownObject_FailsWithAnEmptyListing()
        {
            Assert.IsFalse(condition: Execute(
                envelope: CoreAiComponentCommandEnvelope.ListComponents(targetName: "CoreAiMissingTarget_" +
                    System.Guid.NewGuid()),
                listedComponents: out List<string> listed));

            Assert.IsNotNull(anObject: listed);
            Assert.IsEmpty(collection: listed);
        }

        private string CreateObject(params System.Type[] components)
        {
            string name = "ComponentListTarget_" + System.Guid.NewGuid().ToString(format: "N");
            GameObject go = new(name: name, components: components);
            _createdObjects.Add(item: go);
            return name;
        }

        private bool Execute(CoreAiComponentCommandEnvelope envelope, out List<string> listedComponents)
        {
            return _executor.TryExecute(
                cmd: new ApplyAiGameCommand
                {
                    CommandTypeId = AiGameCommandTypeIds.ComponentCommand,
                    JsonPayload = JsonUtility.ToJson(obj: envelope, prettyPrint: false)
                },
                listedComponents: out listedComponents);
        }
    }
}
