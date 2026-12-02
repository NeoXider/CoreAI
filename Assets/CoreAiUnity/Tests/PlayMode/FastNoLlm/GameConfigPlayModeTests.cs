using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Config;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Tests.PlayModeTest
{
    /// <summary>
    /// PlayMode : AI (Creator)  ,  ,   .
    ///  StubLlmClient    JSON .
    /// </summary>
    [TestFixture]
    public class GameConfigPlayModeTests
    {
        private IObjectResolver _container;
        private TestConfigStore _testStore;
        private GameConfigPolicy _policy;

        [SetUp]
        public void SetUp()
        {
            _testStore = new TestConfigStore();
            _policy = new GameConfigPolicy();

            //   
            _testStore.TrySave(key: "session", json: "{\"difficulty\":1,\"enemy_hp_mult\":1.0,\"max_enemies\":50}");

            // Creator   
            _policy.GrantFullAccess(roleId: "Creator");
            _policy.SetKnownKeys(keys: new[] { "session" });
        }

        [TearDown]
        public void TearDown()
        {
            _container?.Dispose();
        }

        /// <summary>
        /// : AI      JSON.
        ///   : read  AI modifies  update.
        /// </summary>
        [UnityTest]
        public IEnumerator GameConfig_AI_ReadModifyWrite_FullCycle()
        {
            yield return null; //  Unity 

            // Arrange
            GameConfigTool tool = new(store: _testStore, policy: _policy, roleId: "Creator");

            // Act 1: AI   
            GameConfigTool.GameConfigResult readResult =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool.ExecuteAsync(action: "read")
                    .Result);
            Assert.IsTrue(condition: readResult.Success, message: $"Read failed: {readResult.Error}");
            Assert.IsTrue(condition: readResult.ConfigJson.Contains(value: "difficulty"));
            Assert.IsTrue(condition: readResult.ConfigJson.Contains(value: "1.0"),
                message: "Initial enemy_hp_mult should be 1.0");

            // Act 2: AI    (  LLM)
            string modifiedConfig = "{\"difficulty\":2,\"enemy_hp_mult\":1.5,\"max_enemies\":80}";
            GameConfigTool.GameConfigResult writeResult =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool
                    .ExecuteAsync(action: "update", content: modifiedConfig).Result);
            Assert.IsTrue(condition: writeResult.Success, message: $"Update failed: {writeResult.Error}");

            // Assert:    
            _testStore.TryLoad(key: "session", json: out string finalJson);
            Assert.IsNotNull(anObject: finalJson);
            Assert.IsTrue(condition: finalJson.Contains(value: "2"), message: "Difficulty should be 2");
            Assert.IsTrue(condition: finalJson.Contains(value: "1.5"), message: "enemy_hp_mult should be 1.5");
            Assert.IsTrue(condition: finalJson.Contains(value: "80"), message: "max_enemies should be 80");

            Debug.Log(message: $"[GameConfigTest] AI successfully updated config: {finalJson}");
        }

        /// <summary>
        /// : AI      .
        /// </summary>
        [UnityTest]
        public IEnumerator GameConfig_NoAccess_ReturnsError()
        {
            yield return null;

            GameConfigPolicy restrictedPolicy = new();
            restrictedPolicy.RevokeAccess(roleId: "AINpc");

            GameConfigTool tool = new(store: _testStore, policy: restrictedPolicy, roleId: "AINpc");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool.ExecuteAsync(action: "read")
                    .Result);

            Assert.IsFalse(condition: result.Success);
            StringAssert.Contains(expected: "no allowed config", actual: result.Error);

            Debug.Log(message: "[GameConfigTest] Restricted role correctly denied access");
        }

        /// <summary>
        /// : Multiple keys  AI   .
        /// </summary>
        [UnityTest]
        public IEnumerator GameConfig_MultipleKeys_ReadAll()
        {
            yield return null;

            _testStore.TrySave(key: "crafting", json: "{\"max_ingredients\":6,\"quality_min\":0,\"quality_max\":100}");
            _policy.GrantFullAccess(roleId: "Creator");
            _policy.SetKnownKeys(keys: new[] { "session", "crafting" });

            GameConfigTool tool = new(store: _testStore, policy: _policy, roleId: "Creator");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool.ExecuteAsync(action: "read")
                    .Result);

            Assert.IsTrue(condition: result.Success, message: $"Read failed: {result.Error}");
            Assert.IsTrue(condition: result.ConfigJson.Contains(value: "session"));
            Assert.IsTrue(condition: result.ConfigJson.Contains(value: "crafting"));
            Assert.IsTrue(condition: result.ConfigJson.Contains(value: "difficulty"));
            Assert.IsTrue(condition: result.ConfigJson.Contains(value: "max_ingredients"));

            Debug.Log(message: $"[GameConfigTest] Multi-key read: {result.ConfigJson}");
        }

        #region Test Config Store

        private sealed class TestConfigStore : IGameConfigStore
        {
            private readonly Dictionary<string, string> _configs = new();

            public bool TryLoad(string key, out string json)
            {
                return _configs.TryGetValue(key: key, value: out json);
            }

            public bool TrySave(string key, string json)
            {
                _configs[key: key] = json;
                return true;
            }

            public string[] GetKnownKeys()
            {
                return new List<string>(collection: _configs.Keys).ToArray();
            }
        }

        #endregion
    }
}
