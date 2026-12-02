using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using NUnit.Framework;
using CoreAI.Config;
using CoreAI.Ai;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="GameConfigTool"/> and <see cref="GameConfigPolicy"/>
    /// JSON configuration read/write behavior.
    /// </summary>
    [TestFixture]
    public class GameConfigEditModeTests
    {
        private InMemoryConfigStore _store;
        private GameConfigPolicy _policy;

        [SetUp]
        public void SetUp()
        {
            _store = new InMemoryConfigStore();
            _policy = new GameConfigPolicy();
        }

        #region GameConfigPolicy Tests

        [Test]
        public void Policy_ConfigureRole_CanReadWrite()
        {
            _policy.ConfigureRole(roleId: "Creator", readKeys: new[] { "session" }, writeKeys: new[] { "session" });
            _policy.SetKnownKeys(keys: new[] { "session", "crafting" });

            Assert.IsTrue(condition: _policy.CanRead(roleId: "Creator", key: "session"));
            Assert.IsTrue(condition: _policy.CanWrite(roleId: "Creator", key: "session"));
            Assert.IsFalse(condition: _policy.CanRead(roleId: "Creator", key: "crafting"));
        }

        [Test]
        public void Policy_GrantFullAccess_CanReadWriteAll()
        {
            _policy.GrantFullAccess(roleId: "Creator");
            _policy.SetKnownKeys(keys: new[] { "session", "crafting" });

            Assert.IsTrue(condition: _policy.CanRead(roleId: "Creator", key: "session"));
            Assert.IsTrue(condition: _policy.CanWrite(roleId: "Creator", key: "crafting"));
            CollectionAssert.AreEquivalent(expected: new[] { "session", "crafting" },
                actual: _policy.GetAllowedKeys(roleId: "Creator"));
        }

        [Test]
        public void Policy_RevokeAccess_CannotReadWrite()
        {
            _policy.GrantFullAccess(roleId: "Creator");
            _policy.RevokeAccess(roleId: "Creator");

            Assert.IsFalse(condition: _policy.CanRead(roleId: "Creator", key: "session"));
            Assert.IsFalse(condition: _policy.CanWrite(roleId: "Creator", key: "session"));
            Assert.IsEmpty(collection: _policy.GetAllowedKeys(roleId: "Creator"));
        }

        #endregion

        #region GameConfigTool Read Tests

        [Test]
        public void ConfigTool_ReadOnlyRole_ReadsGrantedKeysAndCannotUpdate()
        {
            _store.TrySave(key: "session", json: "{\"difficulty\":2}");
            _store.TrySave(key: "private", json: "{\"secret\":true}");
            _policy.ConfigureRole(roleId: "Reader", readKeys: new[] { "session" },
                writeKeys: System.Array.Empty<string>());
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Reader");

            GameConfigTool.GameConfigResult read = JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                value: tool.ExecuteAsync(action: "read").Result);
            GameConfigTool.GameConfigResult update = JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                value: tool.ExecuteAsync(action: "update", content: "{\"difficulty\":9}").Result);

            Assert.IsTrue(condition: read.Success);
            StringAssert.Contains(expected: "session", actual: read.ConfigJson);
            StringAssert.DoesNotContain(expected: "private", actual: read.ConfigJson);
            Assert.IsFalse(condition: update.Success);
            Assert.IsTrue(condition: _store.TryLoad(key: "session", json: out string unchanged));
            Assert.AreEqual(expected: "{\"difficulty\":2}", actual: unchanged);
        }

        [Test]
        public void ConfigTool_ReadAllRole_ReadsKnownKeysWithoutWriteAccess()
        {
            _store.TrySave(key: "session", json: "{}");
            _store.TrySave(key: "crafting", json: "{}");
            _policy.SetKnownKeys(keys: new[] { "session", "crafting" });
            _policy.ConfigureRole(roleId: "Reader", readKeys: null, writeKeys: System.Array.Empty<string>());
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Reader");

            GameConfigTool.GameConfigResult read = JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                value: tool.ExecuteAsync(action: "read").Result);

            Assert.IsTrue(condition: read.Success);
            StringAssert.Contains(expected: "session", actual: read.ConfigJson);
            StringAssert.Contains(expected: "crafting", actual: read.ConfigJson);
        }

        [Test]
        public void ConfigTool_SeparateReadWriteKeys_ReadsOnlyReadKeysAndUpdatesOnlyWriteKeys()
        {
            _store.TrySave(key: "public", json: "{\"visible\":true}");
            _store.TrySave(key: "private", json: "{\"secret\":true}");
            _policy.ConfigureRole(roleId: "Writer", readKeys: new[] { "public" }, writeKeys: new[] { "private" });
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Writer");

            GameConfigTool.GameConfigResult read = JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                value: tool.ExecuteAsync(action: "read").Result);
            GameConfigTool.GameConfigResult update = JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                value: tool.ExecuteAsync(action: "update", content: "{\"replacement\":true}").Result);

            Assert.IsTrue(condition: read.Success);
            StringAssert.Contains(expected: "public", actual: read.ConfigJson);
            StringAssert.DoesNotContain(expected: "private", actual: read.ConfigJson);
            Assert.IsTrue(condition: update.Success);
            Assert.IsTrue(condition: _store.TryLoad(key: "private", json: out string updated));
            Assert.AreEqual(expected: "{\"replacement\":true}", actual: updated);
            Assert.IsTrue(condition: _store.TryLoad(key: "public", json: out string unchanged));
            Assert.AreEqual(expected: "{\"visible\":true}", actual: unchanged);
        }

        [Test]
        public void ConfigTool_Read_ReturnsConfigJson()
        {
            _store.TrySave(key: "session", json: "{\"difficulty\":2,\"enemy_hp_mult\":1.5}");
            _policy.ConfigureRole(roleId: "Creator", readKeys: new[] { "session" }, writeKeys: new[] { "session" });

            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Creator");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool.ExecuteAsync(action: "read")
                    .Result);

            Assert.IsTrue(condition: result.Success);
            StringAssert.Contains(expected: "difficulty", actual: result.ConfigJson);
            StringAssert.Contains(expected: "2", actual: result.ConfigJson);
            StringAssert.Contains(expected: "enemy_hp_mult", actual: result.ConfigJson);
        }

        [Test]
        public void ConfigTool_ReadUnknownRole_ReturnsError()
        {
            _policy.SetKnownKeys(keys: new[] { "session" });
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "UnknownRole");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool.ExecuteAsync(action: "read")
                    .Result);

            Assert.IsFalse(condition: result.Success);
            StringAssert.Contains(expected: "no allowed config", actual: result.Error);
        }

        #endregion

        #region GameConfigTool Update Tests

        [Test]
        public void ConfigTool_Update_SavesNewJson()
        {
            _store.TrySave(key: "session", json: "{\"difficulty\":1,\"enemy_hp_mult\":1.0}");
            _policy.ConfigureRole(roleId: "Creator", readKeys: new[] { "session" }, writeKeys: new[] { "session" });

            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Creator");
            string newConfig = "{\"difficulty\":3,\"enemy_hp_mult\":2.5}";
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool
                    .ExecuteAsync(action: "update", content: newConfig)
                    .Result);

            Assert.IsTrue(condition: result.Success);
            _store.TryLoad(key: "session", json: out string savedJson);
            StringAssert.Contains(expected: "difficulty", actual: savedJson);
            StringAssert.Contains(expected: "3", actual: savedJson);
            StringAssert.Contains(expected: "2.5", actual: savedJson);
        }

        [Test]
        public void ConfigTool_UpdateWithoutContent_ReturnsError()
        {
            _policy.GrantFullAccess(roleId: "Creator");
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Creator");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                    value: tool.ExecuteAsync(action: "update").Result);

            Assert.IsFalse(condition: result.Success);
            StringAssert.Contains(expected: "Content", actual: result.Error);
        }

        [Test]
        public void ConfigTool_UpdateInvalidJson_ReturnsError()
        {
            _policy.GrantFullAccess(roleId: "Creator");
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Creator");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool
                    .ExecuteAsync(action: "update", content: "not json")
                    .Result);

            Assert.IsFalse(condition: result.Success);
            StringAssert.Contains(expected: "JSON", actual: result.Error);
        }

        [Test]
        public void ConfigTool_UnknownAction_ReturnsError()
        {
            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Creator");
            GameConfigTool.GameConfigResult result =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(
                    value: tool.ExecuteAsync(action: "delete").Result);

            Assert.IsFalse(condition: result.Success);
            StringAssert.Contains(expected: "Unknown action", actual: result.Error);
        }

        #endregion

        #region Integration: Read → Modify → Write

        [Test]
        public void ConfigTool_ReadModifyWrite_RoundTrip()
        {
            // Initial config
            _store.TrySave(key: "session", json: "{\"difficulty\":1,\"enemy_hp_mult\":1.0,\"max_enemies\":50}");
            _policy.GrantFullAccess(roleId: "Creator");
            _policy.SetKnownKeys(keys: new[] { "session" });

            GameConfigTool tool = new(store: _store, policy: _policy, roleId: "Creator");

            // Step 1: read
            GameConfigTool.GameConfigResult readResult =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool.ExecuteAsync(action: "read")
                    .Result);
            Assert.IsTrue(condition: readResult.Success);
            StringAssert.Contains(expected: "difficulty", actual: readResult.ConfigJson);

            // Step 2: modify (simulating the AI editing the JSON)
            string modifiedJson = "{\"difficulty\":2,\"enemy_hp_mult\":1.5,\"max_enemies\":80}";

            // Step 3: save
            GameConfigTool.GameConfigResult writeResult =
                JsonConvert.DeserializeObject<GameConfigTool.GameConfigResult>(value: tool
                    .ExecuteAsync(action: "update", content: modifiedJson)
                    .Result);
            Assert.IsTrue(condition: writeResult.Success);

            // Step 4: check what was persisted
            _store.TryLoad(key: "session", json: out string finalJson);
            StringAssert.Contains(expected: "difficulty", actual: finalJson);
            StringAssert.Contains(expected: "2", actual: finalJson);
            StringAssert.Contains(expected: "1.5", actual: finalJson);
            StringAssert.Contains(expected: "80", actual: finalJson);
        }

        #endregion

        #region InMemory Config Store (for tests)

        private sealed class InMemoryConfigStore : IGameConfigStore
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
                return _configs.Keys.ToArray();
            }
        }

        #endregion
    }
}
