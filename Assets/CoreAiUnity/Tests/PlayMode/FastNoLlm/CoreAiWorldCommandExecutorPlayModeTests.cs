using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    public sealed class CoreAiWorldCommandExecutorPlayModeTests
    {
        [UnityTest]
        public IEnumerator WorldLlmTool_ParentedSpawn_DefaultsLocal_AndCanPreserveWorldTransform()
        {
            yield return null;

            string id = Guid.NewGuid().ToString(format: "N");
            string parentName = $"ParentSpace_{id}";
            string localChildName = $"LocalChild_{id}";
            string worldChildName = $"WorldChild_{id}";
            string secondParentName = $"SecondParentSpace_{id}";
            GameObject parent = new(name: parentName);
            parent.transform.position = new Vector3(x: 10f, y: 0f, z: 0f);
            parent.transform.rotation = Quaternion.Euler(x: 0f, y: 90f, z: 0f);
            GameObject secondParent = new(name: secondParentName);
            secondParent.transform.position = new Vector3(x: -5f, y: 3f, z: 7f);
            secondParent.transform.rotation = Quaternion.Euler(x: 0f, y: 120f, z: 0f);

            CoreAiWorldCommandExecutor executor =
                new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null, allowPrimitives: true);
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            WorldLlmTool tool = new(executor: executor, settings: settings,
                logger: GameLoggerUnscopedFallback.Instance);
            GameObject localChild = null;
            GameObject worldChild = null;

            try
            {
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "spawn", prefabKey: "cube",
                    targetName: localChildName, x: 1f, y: 2f, z: 3f, stringValue: parentName));
                localChild = GameObject.Find(name: localChildName);
                Assert.IsNotNull(anObject: localChild);
                Assert.AreSame(expected: parent.transform, actual: localChild.transform.parent);
                AssertVector3(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: localChild.transform.localPosition,
                    label: "default parent-local spawn position");

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "spawn", prefabKey: "cube",
                    targetName: worldChildName, x: 1f, y: 2f, z: 3f, fy: 15f, stringValue: parentName,
                    worldPositionStays: true));
                worldChild = GameObject.Find(name: worldChildName);
                Assert.IsNotNull(anObject: worldChild);
                Assert.AreSame(expected: parent.transform, actual: worldChild.transform.parent);
                AssertVector3(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: worldChild.transform.position,
                    label: "world-preserving spawn position");
                Assert.AreEqual(expected: 15f, actual: worldChild.transform.eulerAngles.y, delta: 0.01f);

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "change", targetName: localChildName,
                    x: 2f, y: 0.5f, z: -1f, fy: 30f, stringValue: parentName));
                AssertVector3(expected: new Vector3(x: 2f, y: 0.5f, z: -1f), actual: localChild.transform.localPosition,
                    label: "default parent-local change position");
                Assert.AreEqual(expected: 30f, actual: localChild.transform.localEulerAngles.y, delta: 0.01f);

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "change", targetName: worldChildName,
                    x: -2f, y: 4f, z: 6f, fy: 25f, stringValue: secondParentName,
                    worldPositionStays: true));
                Assert.AreSame(expected: secondParent.transform, actual: worldChild.transform.parent);
                AssertVector3(expected: new Vector3(x: -2f, y: 4f, z: 6f), actual: worldChild.transform.position,
                    label: "world-preserving change position");
                Assert.AreEqual(expected: 25f, actual: worldChild.transform.eulerAngles.y, delta: 0.01f);
            }
            finally
            {
                if (localChild != null) UnityEngine.Object.Destroy(obj: localChild);

                if (worldChild != null) UnityEngine.Object.Destroy(obj: worldChild);

                UnityEngine.Object.Destroy(obj: parent);
                UnityEngine.Object.Destroy(obj: secondParent);
                UnityEngine.Object.Destroy(obj: settings);
            }
        }

        [UnityTest]
        public IEnumerator WorldCommandExecutor_PrimitiveSpawnScaleParentListAndDestroy_IsDeterministic()
        {
            yield return null;

            string id = Guid.NewGuid().ToString(format: "N");
            string childName = $"CoreAiWorldCommandChild_{id}";
            string parentName = $"CoreAiWorldCommandParent_{id}";
            string secondParentName = $"CoreAiWorldCommandSecondParent_{id}";
            string textName = $"CoreAiWorldCommandText_{id}";
            string soundName = $"CoreAiWorldCommandSound_{id}";
            string searchPattern = $"CoreAiWorldCommand";

            CoreAiWorldCommandExecutor executor =
                new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null, allowPrimitives: true);
            GameObject parent = new(name: parentName);
            GameObject secondParent = new(name: secondParentName);
            GameObject textObject = new(name: textName);
            TextMesh textMesh = textObject.AddComponent<TextMesh>();
            GameObject soundObject = new(name: soundName);
            AudioSource audioSource = soundObject.AddComponent<AudioSource>();
            audioSource.clip = AudioClip.Create(name: "ding", lengthSamples: 64, channels: 1, frequency: 8000,
                stream: false);
            GameObject child = null;

            try
            {
                CoreAiWorldCommandEnvelope spawn = CoreAiWorldCommandEnvelope.Spawn(
                    prefabKeyOrName: "cube",
                    targetName: childName,
                    pos: new Vector3(x: 2.5f, y: 1.25f, z: -3.75f),
                    eulerAngles: new Vector3(x: 10f, y: 45f, z: 15f),
                    uniformScale: 1f,
                    nonUniformScale: new Vector3(x: 1.25f, y: 2.5f, z: 0.75f));

                AssertExecute(executor: executor, envelope: spawn, label: "spawn");
                yield return null;

                child = GameObject.Find(name: childName);
                Assert.IsNotNull(anObject: child);
                Assert.IsNotNull(anObject: child.GetComponent<Renderer>());
                AssertVector3(expected: new Vector3(x: 2.5f, y: 1.25f, z: -3.75f), actual: child.transform.position,
                    label: "spawn position");
                Assert.LessOrEqual(
                    arg1: Quaternion.Angle(a: Quaternion.Euler(x: 10f, y: 45f, z: 15f), b: child.transform.rotation),
                    arg2: 0.01f,
                    message: "spawn rotation");
                AssertVector3(expected: new Vector3(x: 1.25f, y: 2.5f, z: 0.75f), actual: child.transform.localScale,
                    label: "spawn scale");

                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.SetColor(targetName: childName, htmlColor: "#3366ff"),
                    label: "set_color");

                Rigidbody rigidbody = child.AddComponent<Rigidbody>();
                rigidbody.useGravity = false;
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.ApplyForce(targetName: childName,
                        force: new Vector3(x: 0f, y: 2f, z: 0f)),
                    label: "apply_force");
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.SetVelocity(targetName: childName,
                        velocity: new Vector3(x: 1f, y: 2f, z: 3f)),
                    label: "set_velocity");
                AssertVector3(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: rigidbody.linearVelocity,
                    label: "set_velocity velocity");

                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.ShowText(targetName: textName, text: "Ready"),
                    label: "show_text");
                Assert.AreEqual(expected: "Ready", actual: textMesh.text);
                AssertExecute(executor: executor, envelope: CoreAiWorldCommandEnvelope.HidePanel(targetName: textName),
                    label: "hide_panel");
                Assert.IsFalse(condition: textObject.activeSelf);
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.SetActive(targetName: textName, active: true),
                    label: "set_active");
                Assert.IsTrue(condition: textObject.activeSelf);

                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.PlaySound(targetName: soundName, clipName: "ding",
                        volume: 0.4f), label: "play_sound");
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.SetVolume(targetName: soundName, volume: 0.25f),
                    label: "set_volume");
                Assert.AreEqual(expected: 0.25f, actual: audioSource.volume, delta: 0.001f);

                Animation legacyAnimation = child.AddComponent<Animation>();
                AnimationClip clip = new() { name = "Idle" };
                clip.legacy = true;
                legacyAnimation.AddClip(clip: clip, newName: "Idle");
                legacyAnimation.clip = clip;
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.ListAnimations(targetName: childName),
                    label: "list_animations");
                Assert.That(actual: executor.LastListedAnimations, expression: Does.Contain(expected: "Idle"));
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.PlayAnimation(targetName: childName, animationName: "Idle"),
                    label: "play_animation");
                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.StopAnimation(targetName: childName), label: "stop_animation");

                AssertExecute(
                    executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.SetScale(targetName: childName, uniformScale: 1f,
                        nonUniformScale: new Vector3(x: 0.5f, y: 3f, z: 1.5f)),
                    label: "set_scale");
                AssertVector3(expected: new Vector3(x: 0.5f, y: 3f, z: 1.5f), actual: child.transform.localScale,
                    label: "set_scale scale");

                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.Parent(childName: childName, parentName: parentName),
                    label: "parent");
                Assert.AreSame(expected: parent.transform, actual: child.transform.parent);

                AssertExecute(
                    executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.Change(
                        targetName: childName,
                        pos: new Vector3(x: 0f, y: 8f, z: 0f),
                        hasPosition: true,
                        hasX: true,
                        hasY: true,
                        hasZ: false,
                        eulerAngles: new Vector3(x: 0f, y: 90f, z: 0f),
                        hasRotation: true,
                        hasFx: false,
                        hasFy: true,
                        hasFz: false,
                        uniformScale: 0f,
                        nonUniformScale: new Vector3(x: 2f, y: 0f, z: 0f),
                        hasScale: true,
                        parentName: secondParentName),
                    label: "change");
                Assert.AreEqual(expected: 0f, actual: child.transform.position.x, delta: 0.001f);
                Assert.AreEqual(expected: 8f, actual: child.transform.position.y, delta: 0.001f);
                Assert.AreEqual(expected: -3.75f, actual: child.transform.position.z, delta: 0.001f);
                Assert.AreEqual(expected: 90f, actual: child.transform.eulerAngles.y, delta: 0.01f);
                Assert.AreEqual(expected: 2f, actual: child.transform.localScale.x, delta: 0.001f);
                Assert.AreEqual(expected: 3f, actual: child.transform.localScale.y, delta: 0.001f);
                Assert.AreSame(expected: secondParent.transform, actual: child.transform.parent);

                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.ListObjects(searchPattern: searchPattern),
                    label: "list_objects");
                List<Dictionary<string, object>> listed = executor.LastListedObjects;
                Assert.That(actual: listed.Select(o => o[key: "name"] as string),
                    expression: Does.Contain(expected: parentName));
                Assert.That(actual: listed.Select(o => o[key: "name"] as string),
                    expression: Does.Contain(expected: childName));

                Dictionary<string, object> listedParent = listed.Single(o => (string)o[key: "name"] == parentName);
                Dictionary<string, object> listedSecondParent =
                    listed.Single(o => (string)o[key: "name"] == secondParentName);
                Assert.AreEqual(expected: 0, actual: (int)listedParent[key: "childCount"]);
                Assert.AreEqual(expected: 1, actual: (int)listedSecondParent[key: "childCount"]);

                AssertExecute(executor: executor,
                    envelope: CoreAiWorldCommandEnvelope.Parent(childName: childName, parentName: "none"),
                    label: "unparent");
                Assert.IsNull(anObject: child.transform.parent);

                AssertExecute(executor: executor, envelope: CoreAiWorldCommandEnvelope.Destroy(targetName: childName),
                    label: "destroy");
                yield return null;

                Assert.IsNull(anObject: GameObject.Find(name: childName));
                child = null;
            }
            finally
            {
                if (child != null) UnityEngine.Object.Destroy(obj: child);

                UnityEngine.Object.Destroy(obj: parent);
                UnityEngine.Object.Destroy(obj: secondParent);
                UnityEngine.Object.Destroy(obj: textObject);
                UnityEngine.Object.Destroy(obj: soundObject);
            }
        }

        [UnityTest]
        public IEnumerator WorldLlmTool_PublicWorldTools_ExecuteComplexTaskInPlayMode()
        {
            yield return null;

            string id = Guid.NewGuid().ToString(format: "N");
            string parentName = $"WorldToolParent_{id}";
            string blockName = $"WorldToolBlock_{id}";
            string textName = $"WorldToolText_{id}";
            string soundName = $"WorldToolSound_{id}";

            CoreAiWorldCommandExecutor executor =
                new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null, allowPrimitives: true);
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            WorldLlmTool tool = new(executor: executor, settings: settings,
                logger: GameLoggerUnscopedFallback.Instance);
            GameObject parent = new(name: parentName);
            GameObject textObject = new(name: textName);
            textObject.AddComponent<TextMesh>();
            GameObject soundObject = new(name: soundName);
            AudioSource audioSource = soundObject.AddComponent<AudioSource>();
            audioSource.clip = AudioClip.Create(name: "ping", lengthSamples: 64, channels: 1, frequency: 8000,
                stream: false);
            GameObject block = null;

            try
            {
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(
                    action: "spawn",
                    targetName: blockName,
                    prefabKey: "cube",
                    x: 1f,
                    y: 2f,
                    z: 3f,
                    fy: 45f,
                    scaleX: 2f,
                    scaleY: 3f,
                    scaleZ: 0.5f,
                    stringValue: parentName));

                block = GameObject.Find(name: blockName);
                Assert.IsNotNull(anObject: block);
                Assert.AreSame(expected: parent.transform, actual: block.transform.parent);
                AssertVector3(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: block.transform.position,
                    label: "tool spawn position");
                AssertVector3(expected: new Vector3(x: 2f, y: 3f, z: 0.5f), actual: block.transform.localScale,
                    label: "tool spawn scale");
                Assert.LessOrEqual(
                    arg1: Quaternion.Angle(a: Quaternion.Euler(x: 0f, y: 45f, z: 0f), b: block.transform.rotation),
                    arg2: 0.01f);

                Rigidbody rigidbody = block.AddComponent<Rigidbody>();
                rigidbody.useGravity = false;
                Animation legacyAnimation = block.AddComponent<Animation>();
                AnimationClip clip = new() { name = "Idle" };
                clip.legacy = true;
                legacyAnimation.AddClip(clip: clip, newName: "Idle");
                legacyAnimation.clip = clip;

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(
                    action: "change",
                    targetName: blockName,
                    x: 0f,
                    scaleY: 4f));
                Assert.AreEqual(expected: 0f, actual: block.transform.position.x, delta: 0.001f);
                Assert.AreEqual(expected: 2f, actual: block.transform.position.y, delta: 0.001f);
                Assert.AreEqual(expected: 4f, actual: block.transform.localScale.y, delta: 0.001f);

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "set_color", targetName: blockName,
                    stringValue: "#44aa88"));
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "show_text", targetName: textName,
                    textToDisplay: "Complex world tool task"));
                Assert.AreEqual(expected: "Complex world tool task", actual: textObject.GetComponent<TextMesh>().text);
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "hide_panel", targetName: textName));
                Assert.IsFalse(condition: textObject.activeSelf);
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "set_active", targetName: textName));
                Assert.IsTrue(condition: textObject.activeSelf);

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "play_sound", targetName: soundName,
                    stringValue: "ping", volume: 0.4f));
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "set_volume", targetName: soundName,
                    volume: 0.25f));
                Assert.AreEqual(expected: 0.25f, actual: audioSource.volume, delta: 0.001f);

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "list_animations",
                    targetName: blockName));
                Assert.That(actual: executor.LastListedAnimations, expression: Does.Contain(expected: "Idle"));
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "play_animation", targetName: blockName,
                    animationName: "Idle"));
                yield return ExecuteToolSuccess(
                    task: tool.ExecuteAsync(action: "stop_animation", targetName: blockName));

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "apply_force", targetName: blockName,
                    fx: 0f, fy: 2f, fz: 0f));
                // Rigidbody.AddForce(Impulse) queues into the physics engine's force accumulator and only
                // lands in linearVelocity on the next FixedUpdate - unlike TrySetVelocity's direct
                // assignment. WorldLlmTool.ExecuteAsync's UniTask.SwitchToMainThread hop between these two
                // async tool calls (unlike the synchronous executor.TryExecute calls earlier in this test)
                // already lets a physics step slip in, so wait one out explicitly: otherwise the queued
                // impulse can land AFTER set_velocity's assignment and silently add on top of it.
                yield return new WaitForFixedUpdate();
                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "set_velocity", targetName: blockName,
                    fx: 1f, fy: 2f, fz: 3f));
                AssertVector3(expected: new Vector3(x: 1f, y: 2f, z: 3f), actual: rigidbody.linearVelocity,
                    label: "tool set_velocity velocity");

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "list_objects",
                    stringValue: "WorldTool"));
                Assert.That(actual: executor.LastListedObjects.Select(o => o[key: "name"] as string),
                    expression: Does.Contain(expected: blockName));

                yield return ExecuteToolSuccess(task: tool.ExecuteAsync(action: "destroy", targetName: blockName));
                yield return null;
                Assert.IsNull(anObject: GameObject.Find(name: blockName));
                block = null;
            }
            finally
            {
                if (block != null) UnityEngine.Object.Destroy(obj: block);

                UnityEngine.Object.Destroy(obj: parent);
                UnityEngine.Object.Destroy(obj: textObject);
                UnityEngine.Object.Destroy(obj: soundObject);
                UnityEngine.Object.Destroy(obj: settings);
            }
        }

        private static void AssertExecute(
            CoreAiWorldCommandExecutor executor,
            CoreAiWorldCommandEnvelope envelope,
            string label)
        {
            string json = JsonUtility.ToJson(obj: envelope, prettyPrint: false);
            bool executed = executor.TryExecute(cmd: new ApplyAiGameCommand
            {
                CommandTypeId = AiGameCommandTypeIds.WorldCommand,
                JsonPayload = json,
                SourceTaskHint = $"playmode_{label}"
            });

            Assert.IsTrue(condition: executed, message: $"Expected world command '{label}' to execute. Json: {json}");
        }

        private static IEnumerator ExecuteToolSuccess(Task<string> task)
        {
            while (!task.IsCompleted) yield return null;

            if (task.IsFaulted) Assert.Fail(message: task.Exception?.GetBaseException().Message);

            WorldLlmTool.WorldResult result =
                JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: task.Result);
            Assert.IsNotNull(anObject: result);
            Assert.IsTrue(condition: result.Success, message: result.Message);
        }

        private static void AssertVector3(Vector3 expected, Vector3 actual, string label)
        {
            Assert.AreEqual(expected: expected.x, actual: actual.x, delta: 0.001f, message: $"{label}.x");
            Assert.AreEqual(expected: expected.y, actual: actual.y, delta: 0.001f, message: $"{label}.y");
            Assert.AreEqual(expected: expected.z, actual: actual.z, delta: 0.001f, message: $"{label}.z");
        }
    }
}
