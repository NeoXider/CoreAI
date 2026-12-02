using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for WorldTool MEAI function calling over world commands.
    /// </summary>
    [TestFixture]
    public sealed class WorldToolEditModeTests
    {
        #region WorldLlmTool Tests

        [Test]
        public void WorldLlmTool_CreateAIFunction_Basic()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            AIFunction function = tool.CreateAIFunction();

            Assert.IsNotNull(anObject: function);
            Assert.AreEqual(expected: "world_command", actual: function.Name);
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_Spawn_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "spawn", prefabKey: "Enemy", targetName: "Enemy_1",
                x: 1f, y: 2f, z: 3f, scaleX: 2f, scaleY: 3f, scaleZ: 4f, stringValue: "Root");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);
            CoreAiWorldCommandEnvelope envelope =
                JsonConvert.DeserializeObject<CoreAiWorldCommandEnvelope>(value: executor.LastCommandJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "spawn", actual: result.Action);
            Assert.AreEqual(expected: "spawn", actual: envelope.action);
            Assert.AreEqual(expected: "Enemy", actual: envelope.prefabKeyOrName);
            Assert.AreEqual(expected: "Enemy_1", actual: envelope.targetName);
            Assert.AreEqual(expected: 2f, actual: envelope.scaleX);
            Assert.AreEqual(expected: 3f, actual: envelope.scaleY);
            Assert.AreEqual(expected: 4f, actual: envelope.scaleZ);
            Assert.AreEqual(expected: "Root", actual: envelope.stringValue);
            Assert.IsFalse(condition: envelope.worldPositionStays,
                message: "Parented spawns should use local coordinates by default.");
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_Change_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "change", targetName: "obj1", x: 0f, fy: 45f,
                scaleY: 2.5f, stringValue: "Root");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);
            CoreAiWorldCommandEnvelope envelope =
                JsonConvert.DeserializeObject<CoreAiWorldCommandEnvelope>(value: executor.LastCommandJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "change", actual: result.Action);
            Assert.AreEqual(expected: "change", actual: envelope.action);
            Assert.AreEqual(expected: "obj1", actual: envelope.targetName);
            Assert.IsTrue(condition: envelope.hasX);
            Assert.IsFalse(condition: envelope.hasY);
            Assert.AreEqual(expected: 0f, actual: envelope.x);
            Assert.IsTrue(condition: envelope.hasFy);
            Assert.AreEqual(expected: 45f, actual: envelope.fy);
            Assert.AreEqual(expected: 2.5f, actual: envelope.scaleY);
            Assert.AreEqual(expected: "Root", actual: envelope.stringValue);
            Assert.IsFalse(condition: envelope.worldPositionStays);

            await tool.ExecuteAsync(action: "change", targetName: "obj1", stringValue: "OtherRoot",
                worldPositionStays: true);
            envelope = JsonConvert.DeserializeObject<CoreAiWorldCommandEnvelope>(value: executor.LastCommandJson);
            Assert.IsTrue(condition: envelope.worldPositionStays,
                message: "The model must be able to request world-space-preserving parenting explicitly.");
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_Destroy_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "destroy", targetName: "obj1");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "destroy", actual: result.Action);
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "destroy"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_SpawnWithoutPrefab_ReturnsError()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "spawn", targetName: "obj1", x: 0f, y: 0f, z: 0f);
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsFalse(condition: result.Success);
            Assert.IsTrue(condition: result.Message.Contains(value: "required") ||
                                     result.Message.Contains(value: "Missing"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_UnknownAction_ReturnsError()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: new Infrastructure.Logging.NullGameLogger());

            string resultJson = await tool.ExecuteAsync(action: "invalid_action");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsFalse(condition: result.Success);
            Assert.IsTrue(condition: result.Message.Contains(value: "Unknown action"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_PlayAnimation_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson =
                await tool.ExecuteAsync(action: "play_animation", targetName: "enemy1", stringValue: "attack");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "play_animation", actual: result.Action);
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "play_animation"));
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "attack"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_PlaySound_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "play_sound", targetName: "speaker1",
                stringValue: "bell", volume: 0.35f);
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);
            CoreAiWorldCommandEnvelope envelope =
                JsonConvert.DeserializeObject<CoreAiWorldCommandEnvelope>(value: executor.LastCommandJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "play_sound", actual: result.Action);
            Assert.AreEqual(expected: "play_sound", actual: envelope.action);
            Assert.AreEqual(expected: "speaker1", actual: envelope.targetName);
            Assert.AreEqual(expected: "bell", actual: envelope.stringValue);
            Assert.AreEqual(expected: 0.35f, actual: envelope.floatValue, delta: 0.0001f);
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_PlaySoundWithoutClip_ReturnsHelpfulError()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "play_sound", targetName: "speaker1");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsFalse(condition: result.Success);
            Assert.AreEqual(expected: "play_sound", actual: result.Action);
            StringAssert.Contains(expected: "targetName", actual: result.Message);
            StringAssert.Contains(expected: "stringValue", actual: result.Message);
            Assert.IsNull(anObject: executor.LastCommandJson,
                message: "Executor should not run when required audio-command args are missing.");
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_SetVolume_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "set_volume", targetName: "speaker1", volume: 0.25f);
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);
            CoreAiWorldCommandEnvelope envelope =
                JsonConvert.DeserializeObject<CoreAiWorldCommandEnvelope>(value: executor.LastCommandJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "set_volume", actual: result.Action);
            Assert.AreEqual(expected: "set_volume", actual: envelope.action);
            Assert.AreEqual(expected: "speaker1", actual: envelope.targetName);
            Assert.AreEqual(expected: 0.25f, actual: envelope.floatValue, delta: 0.0001f);
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_LoadScene_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "load_scene", stringValue: "Level2");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "load_scene", actual: result.Action);
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "load_scene"));
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "Level2"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_PublicActionSurface_ProducesCommands()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            (string action, Func<Task<string>> execute)[] cases =
            {
                ("spawn", () => tool.ExecuteAsync(action: "spawn", prefabKey: "cube", targetName: "Block",
                    x: 1f, y: 2f, z: 3f, fx: 0f, fy: 45f, fz: 0f, scaleX: 2f, scaleY: 1f,
                    scaleZ: 0.5f, stringValue: "Root")),
                ("change", () => tool.ExecuteAsync(action: "change", targetName: "Block", x: 0f, fy: 90f,
                    scaleY: 3f, stringValue: "Root2")),
                ("set_color",
                    () => tool.ExecuteAsync(action: "set_color", targetName: "Block", stringValue: "#3366ff")),
                ("destroy", () => tool.ExecuteAsync(action: "destroy", targetName: "Block")),
                ("load_scene", () => tool.ExecuteAsync(action: "load_scene", stringValue: "Level2")),
                ("reload_scene", () => tool.ExecuteAsync(action: "reload_scene")),
                ("set_active", () => tool.ExecuteAsync(action: "set_active", targetName: "Block")),
                ("play_animation", () => tool.ExecuteAsync(action: "play_animation", targetName: "Block",
                    animationName: "Idle")),
                ("stop_animation", () => tool.ExecuteAsync(action: "stop_animation", targetName: "Block")),
                ("list_animations", () => tool.ExecuteAsync(action: "list_animations", targetName: "Block")),
                ("play_sound", () => tool.ExecuteAsync(action: "play_sound", targetName: "Speaker", stringValue: "ping",
                    volume: 0.4f)),
                ("set_volume", () => tool.ExecuteAsync(action: "set_volume", targetName: "Speaker", volume: 0.25f)),
                ("show_text",
                    () => tool.ExecuteAsync(action: "show_text", targetName: "Panel", textToDisplay: "Ready")),
                ("hide_panel", () => tool.ExecuteAsync(action: "hide_panel", targetName: "Panel")),
                ("apply_force", () => tool.ExecuteAsync(action: "apply_force", targetName: "Block", fx: 1f, fy: 2f,
                    fz: 3f)),
                ("set_velocity", () => tool.ExecuteAsync(action: "set_velocity", targetName: "Block", fx: 4f, fy: 5f,
                    fz: 6f)),
                ("list_objects", () => tool.ExecuteAsync(action: "list_objects", stringValue: "Block"))
            };

            foreach ((string action, Func<Task<string>> execute) in cases)
            {
                string resultJson = await execute();
                WorldLlmTool.WorldResult result =
                    JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);
                CoreAiWorldCommandEnvelope envelope =
                    JsonConvert.DeserializeObject<CoreAiWorldCommandEnvelope>(value: executor.LastCommandJson);

                Assert.IsTrue(condition: result.Success, message: $"{action}: {result.Message}");
                Assert.AreEqual(expected: action, actual: result.Action);
                Assert.IsNotNull(anObject: envelope, message: action);
                Assert.AreEqual(expected: action, actual: envelope.action, message: action);
            }
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_ListObjects_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "list_objects");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "list_objects", actual: result.Action);
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "list_objects"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_ListAnimations_ReturnsSuccess()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "list_animations", targetName: "enemy1");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "list_animations", actual: result.Action);
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "list_animations"));
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "enemy1"));
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_ListAnimationsWithoutTarget_ReturnsHelpfulError()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "list_animations");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsFalse(condition: result.Success);
            Assert.AreEqual(expected: "list_animations", actual: result.Action);
            StringAssert.Contains(expected: "targetName", actual: result.Message);
            Assert.IsNull(anObject: executor.LastCommandJson,
                message: "Executor should not run when required world-command args are missing.");
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_DoesNotForceThreadPoolExecution()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            string resultJson = await tool.ExecuteAsync(action: "list_objects");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: callerThreadId, actual: executor.LastThreadId,
                message:
                "WorldLlmTool should not force ICoreAiWorldCommandExecutor.TryExecute onto ThreadPool; Unity world executors require the caller/main thread.");
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_LegacyMove_ReturnsUnknownAction()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: new Infrastructure.Logging.NullGameLogger());

            string resultJson = await tool.ExecuteAsync(action: "move", targetName: "Player", x: 10f, y: 20f, z: 30f);
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsFalse(condition: result.Success);
            StringAssert.Contains(expected: "Unknown action", actual: result.Message);
            Assert.IsNull(anObject: executor.LastCommandJson);
        }

        [Test]
        public async Task WorldLlmTool_ExecuteAsync_DestroyWithTargetName_IncludesTargetName()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            string resultJson = await tool.ExecuteAsync(action: "destroy", targetName: "Enemy");
            WorldLlmTool.WorldResult
                result = JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "destroy", actual: result.Action);
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "destroy"));
            Assert.IsTrue(condition: executor.LastCommandJson.Contains(value: "Enemy"));
        }

        #endregion

        #region WorldLlmTool Tests

        [Test]
        public void WorldLlmTool_CreateAIFunction_ReturnsNonNull()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            AIFunction function = tool.CreateAIFunction();

            Assert.IsNotNull(anObject: function);
            Assert.AreEqual(expected: "world_command", actual: function.Name);
            StringAssert.Contains(expected: "world", actual: function.Description.ToLowerInvariant());
        }

        [Test]
        public void WorldLlmTool_Properties_AreValid()
        {
            TestWorldExecutor executor = new();
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

            Assert.AreEqual(expected: "world_command", actual: tool.Name);
            StringAssert.Contains(expected: "spawn", actual: tool.Description);
            StringAssert.Contains(expected: "change", actual: tool.Description);
            StringAssert.Contains(expected: "set_color", actual: tool.Description);
            StringAssert.Contains(expected: "destroy", actual: tool.Description);
            StringAssert.Contains(expected: "worldPositionStays", actual: tool.Description);
            StringAssert.Contains(expected: "empty root", actual: tool.Description);
            StringAssert.Contains(expected: "meaningful hierarchy", actual: tool.Description);
            StringAssert.Contains(expected: "action", actual: tool.ParametersSchema);
            StringAssert.Contains(expected: "worldPositionStays", actual: tool.ParametersSchema);
            Assert.IsFalse(condition: tool.ParametersSchema.Contains(value: "move"));
            Assert.IsFalse(condition: tool.ParametersSchema.Contains(value: "update_score"));
            Assert.IsFalse(condition: tool.ParametersSchema.Contains(value: "spawn_particles"));
        }

        #endregion

        #region SpawnBatch And ListPrefabs Tests

        [Test]
        public async Task WorldLlmTool_SpawnBatch_SpawnsAllItemsWithParentAndColor_ReturnsCompactResult()
        {
            CoreAiWorldCommandExecutor executor =
                new(logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);
            string id = Guid.NewGuid().ToString(format: "N");
            GameObject parent = new(name: $"BatchParent_{id}");
            parent.transform.position = new Vector3(x: 10f, y: 0f, z: 0f);

            try
            {
                string itemsJson = JsonConvert.SerializeObject(value: new object[]
                {
                    new { name = $"Coin_{id}_1", x = 1f, y = 0f, z = 0f, color = "#ff0000" },
                    new
                    {
                        name = $"Coin_{id}_2", x = 2f, y = 0f, z = 0f, worldPositionStays = true,
                        color = "#00ff00"
                    },
                    new { name = $"Coin_{id}_3", x = 3f, y = 0f, z = 0f }
                });

                string resultJson = await tool.ExecuteAsync(action: "spawn_batch", prefabKey: "cube",
                    stringValue: parent.name, itemsJson: itemsJson);
                WorldLlmTool.WorldResult result =
                    JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

                Assert.IsTrue(condition: result.Success, message: result.Message);
                Assert.AreEqual(expected: "spawn_batch", actual: result.Action);

                SpawnBatchResultDto batch = JsonConvert.DeserializeObject<SpawnBatchResultDto>(value: result.Message);
                Assert.IsTrue(condition: batch.Ok);
                Assert.AreEqual(expected: 3, actual: batch.Spawned);
                Assert.AreEqual(expected: 0, actual: batch.Failed);
                Assert.AreEqual(expected: 3, actual: batch.Names.Count);
                StringAssert.DoesNotContain(expected: "\"x\":", actual: result.Message,
                    message: "spawn_batch result must be a compact summary, not an echo of every item.");

                GameObject first = GameObject.Find(name: $"Coin_{id}_1");
                Assert.IsNotNull(anObject: first);
                Assert.AreEqual(expected: parent.transform, actual: first.transform.parent);
                Assert.AreEqual(expected: 1f, actual: first.transform.localPosition.x, delta: 0.001f,
                    message: "Batch items should use parent-local coordinates by default.");
                Assert.IsTrue(condition: first.GetComponent<Renderer>().HasPropertyBlock(),
                    message: "Per-item color should apply a MaterialPropertyBlock.");

                GameObject second = GameObject.Find(name: $"Coin_{id}_2");
                Assert.IsNotNull(anObject: second);
                Assert.AreEqual(expected: 2f, actual: second.transform.position.x, delta: 0.001f,
                    message: "A per-item worldPositionStays=true override should preserve world coordinates.");

                GameObject third = GameObject.Find(name: $"Coin_{id}_3");
                Assert.IsNotNull(anObject: third);
                Assert.AreEqual(expected: parent.transform, actual: third.transform.parent);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: parent);
            }
        }

        [Test]
        public async Task WorldLlmTool_SpawnBatch_PartialUnknownPrefabKey_CountsFailuresWithoutAborting()
        {
            CoreAiWorldCommandExecutor executor =
                new(logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);
            WorldLlmTool tool = new(executor: executor,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);
            string id = Guid.NewGuid().ToString(format: "N");

            try
            {
                string itemsJson = JsonConvert.SerializeObject(value: new object[]
                {
                    new { name = $"Good_{id}_1", x = 0f, y = 0f, z = 0f, prefabKey = "cube" },
                    new { name = $"Bad_{id}", x = 1f, y = 0f, z = 0f, prefabKey = "no_such_prefab_key" },
                    new { name = $"Good_{id}_2", x = 2f, y = 0f, z = 0f, prefabKey = "sphere" }
                });

                string resultJson = await tool.ExecuteAsync(action: "spawn_batch", itemsJson: itemsJson);
                WorldLlmTool.WorldResult result =
                    JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);
                SpawnBatchResultDto batch = JsonConvert.DeserializeObject<SpawnBatchResultDto>(value: result.Message);

                Assert.IsTrue(condition: result.Success);
                Assert.AreEqual(expected: 2, actual: batch.Spawned);
                Assert.AreEqual(expected: 1, actual: batch.Failed);
                Assert.IsNotNull(anObject: GameObject.Find(name: $"Good_{id}_1"));
                Assert.IsNotNull(anObject: GameObject.Find(name: $"Good_{id}_2"));
                Assert.IsNull(anObject: GameObject.Find(name: $"Bad_{id}"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: GameObject.Find(name: $"Good_{id}_1"));
                UnityEngine.Object.DestroyImmediate(obj: GameObject.Find(name: $"Good_{id}_2"));
            }
        }

        [Test]
        public async Task WorldLlmTool_Spawn_UnknownPrefabKey_ListsAvailableKeysForSelfCorrection()
        {
            StubPrefabRegistry registry = new();
            GameObject heroSource = new(name: "HeroSource");
            GameObject treeSource = new(name: "TreeSource");

            try
            {
                registry.Add(key: "Hero", prefab: heroSource);
                registry.Add(key: "Tree", prefab: treeSource);

                CoreAiWorldCommandExecutor executor =
                    new(logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance, prefabRegistry: registry);
                WorldLlmTool tool = new(executor: executor,
                    settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                    logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

                string resultJson = await tool.ExecuteAsync(action: "spawn", prefabKey: "totally_unknown_key",
                    targetName: "X", x: 0f, y: 0f, z: 0f);
                WorldLlmTool.WorldResult result =
                    JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

                Assert.IsFalse(condition: result.Success);
                StringAssert.Contains(expected: "Unknown prefabKey", actual: result.Message);
                StringAssert.Contains(expected: "totally_unknown_key", actual: result.Message);
                StringAssert.Contains(expected: "Hero", actual: result.Message);
                StringAssert.Contains(expected: "Tree", actual: result.Message);
                StringAssert.Contains(expected: "cube", actual: result.Message);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: heroSource);
                UnityEngine.Object.DestroyImmediate(obj: treeSource);
            }
        }

        [Test]
        public async Task WorldLlmTool_Spawn_UnknownPrefabKey_TruncatesLongRegistryList()
        {
            StubPrefabRegistry registry = new();
            List<GameObject> sources = new();

            try
            {
                for (int i = 0; i < 25; i++)
                {
                    GameObject source = new(name: $"Prefab_{i}");
                    sources.Add(item: source);
                    registry.Add(key: $"Prefab_{i}", prefab: source);
                }

                CoreAiWorldCommandExecutor executor =
                    new(logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance, prefabRegistry: registry);
                WorldLlmTool tool = new(executor: executor,
                    settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                    logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

                string resultJson = await tool.ExecuteAsync(action: "spawn", prefabKey: "nope", targetName: "X",
                    x: 0f, y: 0f, z: 0f);
                WorldLlmTool.WorldResult result =
                    JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

                Assert.IsFalse(condition: result.Success);
                StringAssert.Contains(expected: "+5 more", actual: result.Message);
            }
            finally
            {
                foreach (GameObject source in sources) UnityEngine.Object.DestroyImmediate(obj: source);
            }
        }

        [Test]
        public async Task WorldLlmTool_ListPrefabs_ReturnsRegistryKeysAndPrimitives()
        {
            StubPrefabRegistry registry = new();
            GameObject heroSource = new(name: "HeroSource2");

            try
            {
                registry.Add(key: "Hero", prefab: heroSource);

                CoreAiWorldCommandExecutor executor =
                    new(logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance, prefabRegistry: registry);
                WorldLlmTool tool = new(executor: executor,
                    settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                    logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance);

                string resultJson = await tool.ExecuteAsync(action: "list_prefabs");
                WorldLlmTool.WorldResult result =
                    JsonConvert.DeserializeObject<WorldLlmTool.WorldResult>(value: resultJson);

                Assert.IsTrue(condition: result.Success);
                Assert.AreEqual(expected: "list_prefabs", actual: result.Action);

                ListPrefabsResultDto listed =
                    JsonConvert.DeserializeObject<ListPrefabsResultDto>(value: result.Message);
                CollectionAssert.Contains(collection: listed.Prefabs, actual: "Hero");
                CollectionAssert.Contains(collection: listed.Primitives, actual: "cube");
                CollectionAssert.Contains(collection: listed.Primitives, actual: "sphere");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: heroSource);
            }
        }

        #endregion

        #region Test Helpers

        private sealed class TestWorldExecutor : ICoreAiWorldCommandExecutor
        {
            public string LastCommandJson;
            public int LastThreadId;

            public string[] LastListedAnimations { get; private set; } = Array.Empty<string>();
            public List<Dictionary<string, object>> LastListedObjects { get; private set; } = new();

            public bool TryExecute(ApplyAiGameCommand cmd)
            {
                LastThreadId = Thread.CurrentThread.ManagedThreadId;
                LastCommandJson = cmd.JsonPayload;
                return true; // Keep execution synchronous for deterministic editor-only tests.
            }
        }

        /// <summary>Minimal in-memory prefab registry/catalog stand-in for spawn_batch/list_prefabs tests.</summary>
        private sealed class StubPrefabRegistry : ICoreAiPrefabRegistry, ICoreAiPrefabCatalog
        {
            private readonly Dictionary<string, GameObject> _prefabs = new();

            public void Add(string key, GameObject prefab)
            {
                _prefabs[key: key] = prefab;
            }

            public bool TryResolve(string keyOrName, out GameObject prefab)
            {
                return _prefabs.TryGetValue(key: keyOrName, value: out prefab);
            }

            public IReadOnlyList<string> ListPrefabKeys()
            {
                return new List<string>(collection: _prefabs.Keys);
            }
        }

        private sealed class SpawnBatchResultDto
        {
            public bool Ok { get; set; }
            public int Spawned { get; set; }
            public int Failed { get; set; }
            public List<string> Names { get; set; } = new();
        }

        private sealed class ListPrefabsResultDto
        {
            public List<string> Prefabs { get; set; } = new();
            public List<string> Primitives { get; set; } = new();
        }

        #endregion
    }
}
