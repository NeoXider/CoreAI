using System;
using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using UnityEngine;

namespace CoreAI.Infrastructure.World
{
    /// <summary>Applies curated CoreAI component commands to Unity scene objects.</summary>
    public sealed class CoreAiComponentCommandExecutor : ICoreAiComponentCommandExecutor
    {
        private readonly IGameLogger _logger;
        private readonly CoreAiComponentCommandOptions _options;

        public CoreAiComponentCommandExecutor(IGameLogger logger)
            : this(logger: logger, options: null)
        {
        }

        public CoreAiComponentCommandExecutor(IGameLogger logger, CoreAiComponentCommandOptions options)
        {
            _logger = logger;
            _options = options ?? new CoreAiComponentCommandOptions();
        }

        public bool TryExecute(ApplyAiGameCommand cmd)
        {
            return TryExecute(cmd: cmd, listedComponents: out _);
        }

        public bool TryExecute(ApplyAiGameCommand cmd, out List<string> listedComponents)
        {
            listedComponents = new List<string>();
            if (cmd == null || !string.Equals(a: cmd.CommandTypeId, b: AiGameCommandTypeIds.ComponentCommand,
                    comparisonType: StringComparison.Ordinal))
                return false;

            string json = cmd.JsonPayload ?? "";
            if (string.IsNullOrWhiteSpace(value: json)) return false;

            CoreAiComponentCommandEnvelope env;
            try
            {
                env = JsonUtility.FromJson<CoreAiComponentCommandEnvelope>(json: json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: $"[Component] bad json: {ex.Message}");
                return false;
            }

            if (env == null || string.IsNullOrWhiteSpace(value: env.action)) return false;

            switch (env.action.Trim())
            {
                case "add":
                    return TryAdd(env: env);
                case "remove":
                    return TryRemove(env: env);
                case "set":
                    return TrySet(env: env);
                case "list_components":
                    return TryListComponents(env: env, listedComponents: out listedComponents);
                default:
                    _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                        message: $"[Component] unknown action '{env.action}'");
                    return false;
            }
        }

        private bool TryAdd(CoreAiComponentCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] add: object not found (name='{env.targetName}')");
                return false;
            }

            if (!CoreAiComponentCatalog.TryGet(typeName: env.componentType,
                    entry: out CoreAiComponentCatalog.Entry entry))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] add: unsupported component type '{env.componentType}'");
                return false;
            }

            if (entry.Get(arg: go) == null) entry.Add(arg: go);

            return true;
        }

        private bool TryRemove(CoreAiComponentCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] remove: object not found (name='{env.targetName}')");
                return false;
            }

            if (!CoreAiComponentCatalog.TryGet(typeName: env.componentType,
                    entry: out CoreAiComponentCatalog.Entry entry))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] remove: unsupported component type '{env.componentType}'");
                return false;
            }

            Component component = entry.Get(arg: go);
            if (component != null)
            {
                // WHY: Destroy logs an error outside Play Mode (an EditMode host or test).
                if (Application.isPlaying)
                    UnityEngine.Object.Destroy(obj: component);
                else
                    UnityEngine.Object.DestroyImmediate(obj: component);
            }

            return true;
        }

        private bool TrySet(CoreAiComponentCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] set: object not found (name='{env.targetName}')");
                return false;
            }

            if (!CoreAiComponentCatalog.TryGet(typeName: env.componentType,
                    entry: out CoreAiComponentCatalog.Entry entry))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] set: unsupported component type '{env.componentType}'");
                return false;
            }

            string propertyName = (env.propertyName ?? "").Trim().ToLowerInvariant();
            if (!entry.Setters.TryGetValue(key: propertyName,
                    value: out Action<Component, CoreAiComponentCommandEnvelope> setter))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] set: unsupported property '{env.propertyName}' for '{env.componentType}'");
                return false;
            }

            string validationError = entry.Validate?.Invoke(arg1: env, arg2: _options);
            if (!string.IsNullOrEmpty(value: validationError))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: $"[Component] set: {validationError}");
                return false;
            }

            Component component = entry.Get(arg: go);
            if (component == null) component = entry.Add(arg: go);

            setter(arg1: component, arg2: env);
            return true;
        }

        private bool TryListComponents(CoreAiComponentCommandEnvelope env, out List<string> listedComponents)
        {
            listedComponents = new List<string>();
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[Component] list_components: object not found (name='{env.targetName}')");
                return false;
            }

            Component[] components = go.GetComponents<Component>();
            List<string> names = new(capacity: components.Length);
            foreach (Component component in components)
                if (component != null)
                    names.Add(item: component.GetType().Name);

            listedComponents = names;
            return true;
        }

        private bool ResolveObject(string targetName, out GameObject gameObject)
        {
            gameObject = null;
            string name = (targetName ?? "").Trim();
            if (!string.IsNullOrEmpty(value: name))
            {
                gameObject = GameObject.Find(name: name);
                return gameObject != null;
            }

            return false;
        }
    }
}
