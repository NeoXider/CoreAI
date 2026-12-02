using System;
using System.ComponentModel;
using Newtonsoft.Json;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;
using Microsoft.Extensions.AI;

namespace CoreAI.Config
{
    /// <summary>
    /// Host-side implementation of game configuration tool operations.
    /// </summary>
    public sealed class GameConfigTool
    {
        private readonly IGameConfigStore _store;
        private readonly GameConfigPolicy _policy;
        private readonly string _roleId;
        private readonly ICoreAISettings _settings;

        public GameConfigTool(IGameConfigStore store, GameConfigPolicy policy, string roleId,
            ICoreAISettings settings = null)
        {
            _store = store ?? throw new ArgumentNullException(paramName: nameof(store));
            _policy = policy ?? throw new ArgumentNullException(paramName: nameof(policy));
            _roleId = roleId ?? throw new ArgumentNullException(paramName: nameof(roleId));
            _settings = settings;
        }

        /// <summary>
        /// Creates the MEAI function exposed to the model for reading or updating game config.
        /// </summary>
        public AIFunction CreateAIFunction()
        {
            Func<string, string?, CancellationToken, Task<string>> func = ExecuteAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = "game_config",
                Description =
                    "Read or modify game configuration. Use 'read' to get current config as JSON, or 'update' with modified JSON to apply changes. Readable keys: " +
                    string.Join(separator: ", ", value: _policy.GetReadableKeys(roleId: _roleId)) +
                    ". Writable keys: " +
                    string.Join(separator: ", ", value: _policy.GetAllowedKeys(roleId: _roleId))
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }

        /// <summary>
        /// Handles a game-config tool action and returns a serialized <see cref="GameConfigResult"/>.
        /// </summary>
        /// <param name="action">Tool action: <c>read</c> or <c>update</c>.</param>
        /// <param name="content">JSON object used by the <c>update</c> action.</param>
        /// <param name="cancellationToken">Cancellation token for future async stores.</param>
        public async Task<string> ExecuteAsync(
            [Description(description: "Action to perform: read or update.")]
            string action,
            [Description(description: "For 'update': modified JSON config. For 'read': ignored.")]
            string? content = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(value: action))
                return SerializeResult(result: new GameConfigResult
                    { Success = false, Error = "Action is required. Use 'read' or 'update'." });

            if (_settings?.LogToolCalls ?? CoreAISettings.LogToolCalls)
                Log.Instance.Info(message: $"[Tool Call] game_config: action={action}", tag: LogTag.Config);

            if ((_settings?.LogToolCallArguments ?? CoreAISettings.LogToolCallArguments) &&
                !string.IsNullOrEmpty(value: content))
                Log.Instance.Info(message: $"  content length={content.Length}", tag: LogTag.Config);

            action = action.Trim().ToLowerInvariant();

            try
            {
                switch (action)
                {
                    case "read":
                        return await ExecuteReadAsync(cancellationToken: cancellationToken);

                    case "update":
                        return await ExecuteUpdateAsync(content: content, cancellationToken: cancellationToken);

                    default:
                        return SerializeResult(result: new GameConfigResult
                        {
                            Success = false,
                            Error = $"Unknown action: '{action}'. Valid actions: read, update"
                        });
                }
            }
            catch (Exception ex)
            {
                if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                    Log.Instance.Error(message: $"[Tool Call] game_config: FAILED - {ex.Message}", tag: LogTag.Config);

                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = $"GameConfigTool failed: {ex.Message}"
                });
            }
        }

        private static string SerializeResult(GameConfigResult result)
        {
            return JsonConvert.SerializeObject(value: result);
        }

        private async Task<string> ExecuteReadAsync(CancellationToken cancellationToken)
        {
            string[] keys = _policy.GetReadableKeys(roleId: _roleId);
            if (keys.Length == 0)
                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = $"Role '{_roleId}' has no allowed config keys."
                });

            Dictionary<string, string> configs = new();
            foreach (string key in keys)
                if (_store.TryLoad(key: key, json: out string json) && !string.IsNullOrEmpty(value: json))
                    configs[key: key] = json;

            if (configs.Count == 0)
                return SerializeResult(result: new GameConfigResult
                {
                    Success = true,
                    Message = "No configs available for allowed keys.",
                    ConfigJson = "{}"
                });

            string combinedJson = CombineConfigsToJson(configs: configs);
            return SerializeResult(result: new GameConfigResult
            {
                Success = true,
                Message = $"Config read successfully for keys: {string.Join(separator: ", ", values: configs.Keys)}",
                ConfigJson = combinedJson
            });
        }

        private async Task<string> ExecuteUpdateAsync(string? content, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(value: content))
                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = "Content (JSON config) is required for update action."
                });

            content = content.Trim();
            if (!content.StartsWith(value: "{") || !content.EndsWith(value: "}"))
                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = "Content must be a valid JSON object."
                });

            string[] allowedKeys = _policy.GetAllowedKeys(roleId: _roleId);
            if (allowedKeys.Length == 0)
                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = $"Role '{_roleId}' is not allowed to modify any config keys."
                });

            string primarykey = allowedKeys[0];

            if (_policy.TryApplyChanges(roleId: _roleId, json: content, appliedKeys: out string[] appliedKeys,
                    error: out string error))
                return SerializeResult(result: new GameConfigResult
                {
                    Success = true,
                    Message = $"Config updated for keys: {string.Join(separator: ", ", value: appliedKeys)}",
                    ConfigJson = content
                });

            // WHY: TryApplyChanges returns false for TWO different outcomes. An empty error means "no
            // structured handler here, fall back to the raw save"; a non-empty error means the policy
            // REJECTED the payload. Ignoring the distinction pushed rejected JSON straight into the store,
            // bypassing validation, and still answered "Config updated".
            if (!string.IsNullOrEmpty(value: error))
            {
                if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                    Log.Instance.Warn(message: $"[Tool Call] game_config: REJECTED - {error}", tag: LogTag.Config);

                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = error
                });
            }

            if (!_store.TrySave(key: primarykey, json: content))
            {
                // WHY: The result of TrySave was discarded, so the standard NullGameConfigStore fallback
                // (TrySave always false) reported "Config updated" while nothing was persisted at all.
                string saveError = $"Config store rejected the write for key: {primarykey}";
                if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                    Log.Instance.Warn(message: $"[Tool Call] game_config: FAILED - {saveError}", tag: LogTag.Config);

                return SerializeResult(result: new GameConfigResult
                {
                    Success = false,
                    Error = saveError
                });
            }

            return SerializeResult(result: new GameConfigResult
            {
                Success = true,
                Message = $"Config updated for key: {primarykey}",
                ConfigJson = content
            });
        }

        /// <summary>
        /// Combines per-key JSON payloads into one object keyed by config name.
        /// </summary>
        private static string CombineConfigsToJson(Dictionary<string, string> configs)
        {
            StringBuilder sb = new();
            sb.Append(value: "{");
            bool first = true;
            foreach (KeyValuePair<string, string> kvp in configs)
            {
                if (!first) sb.Append(value: ",");

                first = false;
                // Stored values are already JSON payloads, so write them as raw object values.
                sb.Append(value: $"\"{kvp.Key}\":{kvp.Value}");
            }

            sb.Append(value: "}");
            return sb.ToString();
        }

        /// <summary>
        /// Structured response returned by the game configuration tool.
        /// </summary>
        public sealed class GameConfigResult
        {
            public bool Success { get; set; }
            public string Message { get; set; }
            public string Error { get; set; }

            /// <summary>Serialized configuration JSON returned by the tool.</summary>
            public string ConfigJson { get; set; }
        }
    }
}
