using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the curated, reflection-free component path. Drives
    /// <see cref="CoreAiComponentCommandExecutor"/> directly (no live LLM) to add and configure
    /// Unity components, then asserts the components exist and the property writes took effect.
    /// This is the curated path used by both the native <c>component_command</c> tool and the
    /// <c>coreai_component_*</c> Lua bindings.
    /// </summary>
    [TestFixture]
    public sealed class ComponentCatalogEditModeTests
    {
        private readonly List<GameObject> _createdObjects = new();
        private CoreAiComponentCommandExecutor _executor;
        private GameObject _target;
        private string _targetName;

        [SetUp]
        public void SetUp()
        {
            _executor = new CoreAiComponentCommandExecutor(logger: new NullGameLogger());

            // GameObject.Find (used by the executor to resolve targets) matches active, scene-root
            // objects by name. Use a unique name so the lookup is deterministic regardless of other
            // objects that may exist in the editor scene.
            _targetName = "ComponentCatalogTarget_" + System.Guid.NewGuid().ToString(format: "N");
            _target = new GameObject(name: _targetName);
            _createdObjects.Add(item: _target);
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
        public void Executor_AddAndConfigure_RigidbodyAndBoxCollider_PropertiesTakeEffect()
        {
            // Add a Rigidbody.
            Assert.IsTrue(
                condition: Execute(
                    envelope: CoreAiComponentCommandEnvelope.Add(targetName: _targetName, type: "rigidbody")),
                message: "add rigidbody should succeed");

            // Set Rigidbody.mass (float) and useGravity (bool).
            Assert.IsTrue(
                condition: Execute(envelope: CoreAiComponentCommandEnvelope.SetFloat(targetName: _targetName,
                    type: "rigidbody", propertyName: "mass", value: 7.5f)),
                message: "set rigidbody.mass should succeed");
            Assert.IsTrue(
                condition: Execute(envelope: CoreAiComponentCommandEnvelope.SetBool(targetName: _targetName,
                    type: "rigidbody", propertyName: "useGravity", value: false)),
                message: "set rigidbody.useGravity should succeed");

            // Add a BoxCollider.
            Assert.IsTrue(
                condition: Execute(
                    envelope: CoreAiComponentCommandEnvelope.Add(targetName: _targetName, type: "boxcollider")),
                message: "add boxcollider should succeed");

            // Set BoxCollider.isTrigger (bool) and size (vector).
            Assert.IsTrue(
                condition: Execute(envelope: CoreAiComponentCommandEnvelope.SetBool(targetName: _targetName,
                    type: "boxcollider", propertyName: "isTrigger", value: true)),
                message: "set boxcollider.isTrigger should succeed");
            Assert.IsTrue(condition: Execute(envelope: CoreAiComponentCommandEnvelope.SetVector(
                    targetName: _targetName, type: "boxcollider", propertyName: "size",
                    value: new Vector3(x: 2f, y: 3f, z: 4f))),
                message: "set boxcollider.size should succeed");

            // Components must now exist on the GameObject.
            Rigidbody rigidbody = _target.GetComponent<Rigidbody>();
            BoxCollider boxCollider = _target.GetComponent<BoxCollider>();
            Assert.IsNotNull(anObject: rigidbody, message: "Rigidbody should have been added");
            Assert.IsNotNull(anObject: boxCollider, message: "BoxCollider should have been added");

            // Property writes must have landed on the live components.
            Assert.AreEqual(expected: 7.5f, actual: rigidbody.mass, delta: 0.0001f,
                message: "Rigidbody.mass should be set");
            Assert.IsFalse(condition: rigidbody.useGravity, message: "Rigidbody.useGravity should be false");
            Assert.IsTrue(condition: boxCollider.isTrigger, message: "BoxCollider.isTrigger should be true");
            Assert.AreEqual(expected: new Vector3(x: 2f, y: 3f, z: 4f), actual: boxCollider.size,
                message: "BoxCollider.size should be set");
        }

        [Test]
        public void Executor_Set_AutoAddsMissingComponent()
        {
            // 'set' on a not-yet-present component should add it implicitly, then apply the property.
            Assert.IsNull(anObject: _target.GetComponent<Rigidbody>(), message: "precondition: no Rigidbody yet");

            Assert.IsTrue(
                condition: Execute(envelope: CoreAiComponentCommandEnvelope.SetFloat(targetName: _targetName,
                    type: "rigidbody", propertyName: "mass", value: 12f)),
                message: "set on a missing component should auto-add and succeed");

            Rigidbody rigidbody = _target.GetComponent<Rigidbody>();
            Assert.IsNotNull(anObject: rigidbody, message: "Rigidbody should have been auto-added by 'set'");
            Assert.AreEqual(expected: 12f, actual: rigidbody.mass, delta: 0.0001f,
                message: "Rigidbody.mass should be set");
        }

        [Test]
        public void Executor_Set_UnsupportedProperty_FailsAndDoesNotThrow()
        {
            Assert.IsTrue(
                condition: Execute(
                    envelope: CoreAiComponentCommandEnvelope.Add(targetName: _targetName, type: "rigidbody")),
                message: "add rigidbody should succeed");

            // 'bananas' is not a curated setter for Rigidbody; the command should report failure
            // rather than throw or silently succeed.
            bool result = Execute(envelope: CoreAiComponentCommandEnvelope.SetFloat(targetName: _targetName,
                type: "rigidbody", propertyName: "bananas", value: 1f));
            Assert.IsFalse(condition: result, message: "setting an unsupported property should fail");
        }

        [TestCase(arg: -1f)]
        [TestCase(arg: 1.5f)]
        [TestCase(arg: 9f)]
        [TestCase(arg: float.NaN)]
        [TestCase(arg: float.PositiveInfinity)]
        [TestCase(arg: float.NegativeInfinity)]
        public void Executor_LinePositionCount_InvalidValue_DoesNotAddOrMutate(float count)
        {
            _executor = new CoreAiComponentCommandExecutor(logger: new NullGameLogger(),
                options: new CoreAiComponentCommandOptions(maxLineRendererPositions: 8));
            CoreAiComponentCommandEnvelope envelope =
                CoreAiComponentCommandEnvelope.SetFloat(targetName: _targetName, type: "linerenderer",
                    propertyName: "positionCount", value: count);

            Assert.IsFalse(condition: Execute(envelope: envelope));
            Assert.IsNull(anObject: _target.GetComponent<LineRenderer>(),
                message: "Validation must run before auto-add.");

            LineRenderer line = _target.AddComponent<LineRenderer>();
            line.positionCount = 3;
            Assert.IsFalse(condition: Execute(envelope: envelope));
            Assert.AreEqual(expected: 3, actual: line.positionCount,
                message: "Rejected counts must preserve the existing native buffer.");
        }

        [TestCase(arg: 0)]
        [TestCase(arg: 7)]
        [TestCase(arg: 8)]
        public void Executor_LinePositionCount_WithinHostBudget_Succeeds(int count)
        {
            _executor = new CoreAiComponentCommandExecutor(logger: new NullGameLogger(),
                options: new CoreAiComponentCommandOptions(maxLineRendererPositions: 8));

            Assert.IsTrue(condition: Execute(envelope: CoreAiComponentCommandEnvelope.SetFloat(
                targetName: _targetName, type: "line", propertyName: "positioncount", value: count)));
            Assert.AreEqual(expected: count, actual: _target.GetComponent<LineRenderer>().positionCount);
        }

        [TestCase(arg1: "type", arg2: "not-a-light")]
        [TestCase(arg1: "type", arg2: "9999")]
        [TestCase(arg1: "color", arg2: "not-a-color")]
        public void Executor_InvalidLightValue_DoesNotAddComponent(string property, string value)
        {
            CoreAiComponentCommandEnvelope envelope = new()
            {
                action = "set", targetName = _targetName, componentType = "light",
                propertyName = property, stringValue = value
            };
            Assert.IsFalse(condition: Execute(envelope: envelope));
            Assert.IsNull(anObject: _target.GetComponent<Light>());
        }

        private bool Execute(CoreAiComponentCommandEnvelope envelope)
        {
            // Mirror the marshaling the real tools/bindings perform: serialize the envelope into the
            // generic command payload the executor consumes. JsonUtility matches the executor's
            // FromJson deserialization (see CoreAiComponentCommandExecutor.TryExecute).
            string json = JsonUtility.ToJson(obj: envelope, prettyPrint: false);
            return _executor.TryExecute(cmd: new ApplyAiGameCommand
            {
                CommandTypeId = AiGameCommandTypeIds.ComponentCommand,
                JsonPayload = json
            });
        }
    }
}
