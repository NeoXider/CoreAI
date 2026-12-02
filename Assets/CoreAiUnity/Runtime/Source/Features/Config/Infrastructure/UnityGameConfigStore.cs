using System.Collections.Generic;
using System.Linq;
using CoreAI.Config;
using CoreAI.Infrastructure.Logging;
using CoreAI.Ai;
using UnityEngine;

namespace CoreAI.Infrastructure.Config
{
    /// <summary>
    /// Unity-backed game configuration store used by CoreAI tools.
    /// </summary>
    public sealed class UnityGameConfigStore : IGameConfigStore
    {
        private readonly Dictionary<string, ScriptableObject> _configsByKey = new();
        private readonly IGameLogger _logger;

        public UnityGameConfigStore(IGameLogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Registers a new value or callback with the target runtime registry.
        /// </summary>
        public void Register(string key, ScriptableObject config)
        {
            if (string.IsNullOrEmpty(value: key) || config == null) return;

            _configsByKey[key: key] = config;
            _logger.LogInfo(feature: GameLogFeature.Core,
                message: $"[GameConfig] Registered config key: {key} (type: {config.GetType().Name})");
        }

        /// <inheritdoc />
        public bool TryLoad(string key, out string json)
        {
            if (_configsByKey.TryGetValue(key: key, value: out ScriptableObject so) && so != null)
            {
                json = JsonUtility.ToJson(obj: so);
                return true;
            }

            json = null;
            return false;
        }

        /// <inheritdoc />
        public bool TrySave(string key, string json)
        {
            if (!_configsByKey.TryGetValue(key: key, value: out ScriptableObject so) || so == null)
            {
                _logger.LogWarning(feature: GameLogFeature.Core, message: $"[GameConfig] Config key not found: {key}");
                return false;
            }

            try
            {
                JsonUtility.FromJsonOverwrite(json: json, objectToOverwrite: so);
                _logger.LogInfo(feature: GameLogFeature.Core, message: $"[GameConfig] Updated config key: {key}");
#if UNITY_EDITOR
                UnityEditor.EditorUtility.SetDirty(target: so);
#endif
                return true;
            }
            catch (System.Exception ex)
            {
                _logger.LogError(feature: GameLogFeature.Core,
                    message: $"[GameConfig] Failed to update config '{key}': {ex.Message}");
                return false;
            }
        }

        /// <inheritdoc />
        public string[] GetKnownKeys()
        {
            return _configsByKey.Keys.ToArray();
        }
    }
}
