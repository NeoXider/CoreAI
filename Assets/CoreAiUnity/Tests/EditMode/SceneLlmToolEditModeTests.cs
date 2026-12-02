using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Cysharp.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class SceneLlmToolEditModeTests
    {
        private readonly List<GameObject> _createdObjects = new();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _createdObjects)
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(obj: go);

            _createdObjects.Clear();
        }

        [Test]
        public async Task FindObjectsAsync_NameSearch_RespectsIncludeInactive()
        {
            string prefix = Guid.NewGuid().ToString(format: "N");
            GameObject activeMatch = SpawnGameObject(name: $"{prefix}_target_active");
            SpawnGameObject(name: $"{prefix}_target_inactive", active: false);
            SpawnGameObject(name: $"{prefix}_other");

            SceneLlmTool tool = new();

            JObject activeOnly = await InvokeAsync(tool: tool, functionName: "find_objects",
                args: new Dictionary<string, object>
                {
                    { "searchTerm", $"{prefix}_target" },
                    { "searchMethod", "name" },
                    { "includeInactive", false }
                });
            JArray activeOnlyData = AssertSuccessObjectArray(response: activeOnly);
            Assert.AreEqual(expected: 1, actual: activeOnlyData.Count);
            // WHY: the scene tools deliberately finish on the thread pool (WebGL-safe finally), so this
            // test's continuation is off the Unity main thread. Read the GameObject only after hopping
            // back - a direct read there throws "GetName can only be called from the main thread".
            await UniTask.SwitchToMainThread(timing: PlayerLoopTiming.Update);
            Assert.IsTrue(condition: activeOnlyData.Cast<JObject>().Any(item =>
                item[propertyName: "name"]?.ToString() == activeMatch.name));

            JObject withInactive = await InvokeAsync(tool: tool, functionName: "find_objects",
                args: new Dictionary<string, object>
                {
                    { "searchTerm", $"{prefix}_target" },
                    { "searchMethod", "name" },
                    { "includeInactive", true }
                });
            JArray withInactiveData = AssertSuccessObjectArray(response: withInactive);
            Assert.AreEqual(expected: 2, actual: withInactiveData.Count);
        }

        [Test]
        public async Task GetHierarchyAsync_InvalidRoot_ReturnsError()
        {
            SceneLlmTool tool = new();

            JObject response = await InvokeAsync(tool: tool, functionName: "get_hierarchy",
                args: new Dictionary<string, object>
                {
                    { "rootInstanceId", -7 }
                });

            Assert.AreEqual(expected: false, actual: response.Value<bool>(key: "success"));
            StringAssert.Contains(expected: "not found", actual: response.Value<string>(key: "error"));
        }

        [Test]
        public async Task GetHierarchyAsync_WithValidRoot_ReturnsImmediateChildren()
        {
            string prefix = Guid.NewGuid().ToString(format: "N");
            GameObject root = SpawnGameObject(name: $"{prefix}_hier_root");
            SpawnGameObject(name: $"{prefix}_hier_child_1", parent: root.transform);
            SpawnGameObject(name: $"{prefix}_hier_child_2", parent: root.transform);

            SceneLlmTool tool = new();
            JObject response = await InvokeAsync(tool: tool, functionName: "get_hierarchy",
                args: new Dictionary<string, object>
                {
                    { "rootInstanceId", GetObjectId(obj: root) }
                });

            JArray children = AssertSuccessObjectArray(response: response);
            Assert.AreEqual(expected: 2, actual: children.Count);
            Assert.IsTrue(condition: children.Cast<JObject>()
                .Any(item => item[propertyName: "name"]?.ToString() == $"{prefix}_hier_child_1"));
            Assert.IsTrue(condition: children.Cast<JObject>()
                .Any(item => item[propertyName: "name"]?.ToString() == $"{prefix}_hier_child_2"));
        }

        [Test]
        public async Task SetTransformAsync_PartialValues_DoNotOverwriteOthers()
        {
            GameObject go = SpawnGameObject(name: $"{Guid.NewGuid():N}_transform_target");
            go.transform.position = new Vector3(x: 1f, y: 2f, z: 3f);
            go.transform.eulerAngles = new Vector3(x: 10f, y: 20f, z: 30f);
            go.transform.localScale = new Vector3(x: 1f, y: 2f, z: 3f);

            SceneLlmTool tool = new();
            JObject response = await InvokeAsync(tool: tool, functionName: "set_transform",
                args: new Dictionary<string, object>
                {
                    { "instanceId", GetObjectId(obj: go) },
                    { "px", 9f },
                    { "ry", 45f }
                });

            Assert.AreEqual(expected: true, actual: response.Value<bool>(key: "success"));
            // WHY: set_transform ends on the thread pool; the assertions below read Transform and must be
            // marshalled back to the Unity main thread first (UniTask's hop is a no-op when already there).
            await UniTask.SwitchToMainThread(timing: PlayerLoopTiming.Update);
            Assert.AreEqual(expected: 9f, actual: go.transform.position.x, delta: 0.0001f);
            Assert.AreEqual(expected: 2f, actual: go.transform.position.y, delta: 0.0001f);
            Assert.AreEqual(expected: 3f, actual: go.transform.position.z, delta: 0.0001f);
            Assert.AreEqual(expected: 10f, actual: go.transform.eulerAngles.x, delta: 0.0001f);
            Assert.AreEqual(expected: 45f, actual: go.transform.eulerAngles.y, delta: 0.0001f);
            Assert.AreEqual(expected: 30f, actual: go.transform.eulerAngles.z, delta: 0.0001f);
            Assert.AreEqual(expected: 1f, actual: go.transform.localScale.x, delta: 0.0001f);
            Assert.AreEqual(expected: 2f, actual: go.transform.localScale.y, delta: 0.0001f);
            Assert.AreEqual(expected: 3f, actual: go.transform.localScale.z, delta: 0.0001f);
        }

        private static JArray AssertSuccessObjectArray(JObject response)
        {
            Assert.AreEqual(expected: true, actual: response.Value<bool>(key: "success"),
                message: "Expected success payload");
            JToken data = response[propertyName: "data"];
            Assert.IsNotNull(anObject: data, message: "Expected data field");
            Assert.IsInstanceOf<JArray>(actual: data);
            return (JArray)data;
        }

        private static async Task<JObject> InvokeAsync(SceneLlmTool tool, string functionName,
            Dictionary<string, object> args)
        {
            AIFunction function = tool.CreateAIFunctions().Single(x => x.Name == functionName);

            object raw = await function.InvokeAsync(arguments: new AIFunctionArguments(arguments: args),
                cancellationToken: CancellationToken.None);
            return JObject.Parse(json: raw?.ToString() ?? "{}");
        }

        private static int GetObjectId(UnityEngine.Object obj)
        {
            if (obj == null) return 0;

            return obj.GetEntityId().GetHashCode();
        }

        private GameObject SpawnGameObject(string name, bool active = true, Transform parent = null)
        {
            GameObject go = new(name: name);
            go.SetActive(value: active);
            if (parent != null) go.transform.SetParent(parent: parent, worldPositionStays: false);

            _createdObjects.Add(item: go);
            return go;
        }
    }
}
