using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Infrastructure.World
{
    /// <summary>Applies validated CoreAI world commands to Unity scene objects.</summary>
    public sealed class CoreAiWorldCommandExecutor : ICoreAiWorldCommandExecutor
    {
        /// <summary>Maximum entries accepted by a single <c>spawn_batch</c> command.</summary>
        public const int MaxSpawnBatchSize = 100;

        /// <summary>Maximum prefab/primitive keys listed in an unknown-prefabKey error message.</summary>
        private const int MaxKeysInErrorMessage = 20;

        private readonly IGameLogger _logger;
        private readonly ICoreAiPrefabRegistry _prefabRegistry;
        private readonly HashSet<string> _allowedScenes;
        private readonly bool _allowPrimitives;
        private readonly List<ICoreAiCustomWorldCommandHandler> _customHandlers = new();
        private MaterialPropertyBlock _sharedColorMpb;

        /// <summary>
        /// Opt-in collision-avoidance for <c>spawn</c>. OFF by default: the model's explicit coordinates are
        /// authoritative, so adjacent/stacked/on-ground placements are honored. Set to true only when a caller
        /// wants <see cref="ValidateSpawnPosition"/> to reject positions overlapping non-trigger colliders.
        /// </summary>
        public bool RejectOverlappingSpawns { get; set; }

        /// <param name="allowedScenes">
        /// Optional scene whitelist for <c>load_scene</c>. When null/empty any Build-Settings scene stays
        /// loadable (legacy). Enforced here (not only on the Lua binding) so every path — the native
        /// <c>world_command</c> tool and the Lua <c>coreai_world_load_scene</c> binding alike — honours the
        /// same restriction, closing the gap where the native tool bypassed the Lua-only whitelist.
        /// </param>
        /// <param name="allowPrimitives">
        /// When true (default), <c>spawn</c> falls back to creating a built-in Unity primitive
        /// (cube/sphere/cylinder/capsule/plane/empty via <see cref="CoreAiPrimitiveFactory"/>) when the
        /// requested <c>prefabKey</c> is not a registered prefab, so the tool works without a prefab registry.
        /// </param>
        public CoreAiWorldCommandExecutor(
            IGameLogger logger,
            ICoreAiPrefabRegistry prefabRegistry = null,
            IEnumerable<string> allowedScenes = null,
            bool allowPrimitives = true)
        {
            _logger = logger;
            _prefabRegistry = prefabRegistry;
            _allowPrimitives = allowPrimitives;
            if (allowedScenes != null)
            {
                HashSet<string> set = new(comparer: StringComparer.Ordinal);
                foreach (string scene in allowedScenes)
                    if (!string.IsNullOrWhiteSpace(value: scene))
                        set.Add(item: scene.Trim());

                _allowedScenes = set.Count > 0 ? set : null;
            }
        }

        /// <summary>Registers a game-specific world-command handler (see <see cref="ICoreAiCustomWorldCommandHandler"/>).</summary>
        public void RegisterCustomHandler(ICoreAiCustomWorldCommandHandler handler)
        {
            if (handler == null || _customHandlers.Contains(item: handler)) return;

            _customHandlers.Add(item: handler);
        }

        public bool TryExecute(ApplyAiGameCommand cmd)
        {
            if (cmd == null || !string.Equals(a: cmd.CommandTypeId, b: AiGameCommandTypeIds.WorldCommand,
                    comparisonType: StringComparison.Ordinal))
                return false;

            string json = cmd.JsonPayload ?? "";
            if (string.IsNullOrWhiteSpace(value: json)) return false;

            CoreAiWorldCommandEnvelope env;
            try
            {
                env = JsonUtility.FromJson<CoreAiWorldCommandEnvelope>(json: json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: $"[World] bad json: {ex.Message}");
                return false;
            }

            if (env == null || string.IsNullOrWhiteSpace(value: env.action)) return false;

            // WHY: Clear per-call diagnostics up front so a stale value from a previous command never leaks
            // into this command's result (LastErrorMessage/LastSpawnBatchResult are consumed immediately
            // by the caller after a failed/batch call, mirroring LastListedObjects/LastListedAnimations).
            LastErrorMessage = "";

            switch (env.action.Trim())
            {
                case "spawn":
                    return TrySpawn(env: env);
                case "spawn_batch":
                    return TrySpawnBatch(env: env);
                case "list_prefabs":
                    return TryListPrefabs();
                case "move":
                    return TryMove(env: env);
                case "rotate":
                    return TryRotate(env: env);
                case "change":
                case "set_transform":
                    return TryChange(env: env);
                case "destroy":
                    return TryDestroy(env: env);
                case "set_active":
                    return TrySetActive(env: env);
                case "parent":
                    return TryParent(env: env);
                case "set_scale":
                    return TrySetScale(env: env);
                case "set_color":
                    return TrySetColor(env: env);
                case "load_scene":
                    return TryLoadScene(env: env);
                case "reload_scene":
                    return TryReloadScene();
                case "list_objects":
                    return TryListObjects(env: env);
                case "play_animation":
                    return TryPlayAnimation(env: env);
                case "list_animations":
                    return TryListAnimations(env: env);
                case "play_sound":
                    return TryPlaySound(env: env);
                case "stop_animation":
                    return TryStopAnimation(env: env);
                case "set_volume":
                    return TrySetVolume(env: env);
                case "show_text":
                    return TryShowText(env: env);
                case "hide_panel":
                    return TryHidePanel(env: env);
                case "apply_force":
                    return TryApplyForce(env: env);
                case "set_velocity":
                    return TrySetVelocity(env: env);
                default:
                    for (int i = 0; i < _customHandlers.Count; i++)
                    {
                        ICoreAiCustomWorldCommandHandler handler = _customHandlers[index: i];
                        if (handler != null && handler.CanHandle(action: env.action) &&
                            handler.TryExecute(envelope: env)) return true;
                    }

                    _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                        message: $"[World] unknown action '{env.action}'");
                    return false;
            }
        }

        private bool TrySpawn(CoreAiWorldCommandEnvelope env)
        {
            GameObject spawned = TrySpawnCore(env: env, error: out string error);
            if (spawned != null) return true;

            if (!string.IsNullOrEmpty(value: error)) LastErrorMessage = error;

            return false;
        }

        /// <summary>
        /// Shared spawn implementation used by both <c>spawn</c> and each entry of <c>spawn_batch</c>.
        /// Returns the spawned instance, or null with <paramref name="error"/> describing why (e.g. an
        /// unknown prefabKey lists the available keys so the model can self-correct in one round).
        /// </summary>
        private GameObject TrySpawnCore(CoreAiWorldCommandEnvelope env, out string error)
        {
            error = "";
            string key = (env.prefabKeyOrName ?? "").Trim();

            string targetName = (env.targetName ?? "").Trim();
            if (string.IsNullOrEmpty(value: targetName))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: "[World] spawn missing targetName");
                return null;
            }

            bool hasParentCommand = !string.IsNullOrWhiteSpace(value: env.stringValue);
            Transform resolvedParent = null;
            if (hasParentCommand && !TryResolveParent(child: null, parentName: env.stringValue,
                    resolvedParent: out resolvedParent))
            {
                error = LastErrorMessage;
                return null;
            }

            Vector3 pos = new(x: env.x, y: env.y, z: env.z);

            // WHY: The model's explicit coordinates are authoritative by default: adjacent/stacked/on-the-ground
            // placements (castle blocks, coins on a floor) are legitimate, and the PhysX broadphase is stale in
            // edit-mode / mid-batch. So the overlap rejection is opt-in (off by default) — only honored when the
            // request explicitly asks to avoid collisions. The check remains available for callers that want it.
            if (RejectOverlappingSpawns && !ValidateSpawnPosition(position: pos, checkRadius: 0.5f))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] spawn blocked: position ({pos.x},{pos.y},{pos.z}) overlaps existing colliders");
                error = $"spawn blocked: position ({pos.x},{pos.y},{pos.z}) overlaps existing colliders.";
                return null;
            }

            Quaternion rotation = Quaternion.identity;
            if (env.fx != 0f || env.fy != 0f || env.fz != 0f)
                rotation = Quaternion.Euler(x: env.fx, y: env.fy, z: env.fz);

            Vector3 scale = ResolveScale(env: env);

            // WHY: Registered prefab takes precedence; otherwise fall back to a built-in primitive so the world
            // tool is usable without any prefab registry assigned.
            GameObject spawned = null;

            if (_prefabRegistry != null && _prefabRegistry.TryResolve(keyOrName: key, prefab: out GameObject prefab) &&
                prefab != null)
            {
                spawned = UnityEngine.Object.Instantiate(original: prefab, position: pos, rotation: rotation);
                spawned.name = targetName;
                if (scale != Vector3.one) spawned.transform.localScale = scale;
            }
            else if (_allowPrimitives && CoreAiPrimitiveFactory.IsPrimitiveKey(key: key))
            {
                spawned = CoreAiPrimitiveFactory.Create(key: key);
                spawned.name = targetName;
                spawned.transform.position = pos;
                spawned.transform.rotation = rotation;
                if (scale != Vector3.one) spawned.transform.localScale = scale;
            }

            if (spawned != null)
            {
                if (hasParentCommand)
                    spawned.transform.SetParent(parent: resolvedParent, worldPositionStays: env.worldPositionStays);

                if (spawned.GetComponent<WorldObjectComponent>() == null)
                {
                    WorldObjectComponent tag = spawned.AddComponent<WorldObjectComponent>();
                    tag.persistentId = Guid.NewGuid().ToString(format: "N");
                    tag.prefabKey = key;
                }

                return spawned;
            }

            if (_prefabRegistry == null && !_allowPrimitives)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: "[World] prefab registry not assigned");
                error = "spawn failed: no prefab registry is assigned and primitives are disabled.";
                return null;
            }

            error = BuildUnknownPrefabKeyMessage(key: key);
            _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: $"[World] {error}");
            return null;
        }

        /// <summary>
        /// Builds a self-correcting error listing available primitive and registered-prefab keys
        /// (truncated to <see cref="MaxKeysInErrorMessage"/>) for an unresolvable spawn prefabKey.
        /// </summary>
        private string BuildUnknownPrefabKeyMessage(string key)
        {
            if (!_allowPrimitives) return $"prefab not found: '{key}'.";

            string message =
                $"Unknown prefabKey '{key}'. Available primitives: {CoreAiPrimitiveFactory.SupportedKeys}.";

            if (_prefabRegistry is ICoreAiPrefabCatalog catalog)
            {
                IReadOnlyList<string> keys = catalog.ListPrefabKeys();
                if (keys.Count > 0)
                {
                    int shown = Math.Min(val1: keys.Count, val2: MaxKeysInErrorMessage);
                    string keyList = string.Join(separator: ", ", values: keys.Take(count: shown));
                    string more = keys.Count > shown ? $" (+{keys.Count - shown} more)" : "";
                    message += $" Registered prefabs: {keyList}{more}.";
                }
            }

            return message;
        }

        /// <summary>
        /// Spawns every entry in <c>env.items</c> (up to <see cref="MaxSpawnBatchSize"/>), reusing
        /// <see cref="TrySpawnCore"/> per item. Atomicity is intentionally simple: a per-item failure
        /// (unknown prefabKey, missing name) is counted and skipped, not rolled back, so one bad entry
        /// never discards the objects already spawned earlier in the same batch.
        /// </summary>
        private bool TrySpawnBatch(CoreAiWorldCommandEnvelope env)
        {
            CoreAiSpawnBatchItem[] items = env.items ?? Array.Empty<CoreAiSpawnBatchItem>();
            int count = Math.Min(val1: items.Length, val2: MaxSpawnBatchSize);
            string namePrefix = (env.targetName ?? "").Trim();
            string defaultPrefab = (env.prefabKeyOrName ?? "").Trim();
            Vector3 defaultEuler = new(x: env.fx, y: env.fy, z: env.fz);
            Vector3 defaultNonUniformScale = new(x: env.scaleX, y: env.scaleY, z: env.scaleZ);

            CoreAiSpawnBatchResult result = new();

            for (int i = 0; i < count; i++)
            {
                CoreAiSpawnBatchItem item = items[i] ?? new CoreAiSpawnBatchItem();

                string prefab = !string.IsNullOrWhiteSpace(value: item.prefabKey)
                    ? item.prefabKey.Trim()
                    : defaultPrefab;
                string name = !string.IsNullOrWhiteSpace(value: item.name)
                    ? item.name.Trim()
                    : !string.IsNullOrEmpty(value: namePrefix)
                        ? $"{namePrefix}_{i + 1}"
                        : $"{prefab}_{i + 1}";
                string parent = !string.IsNullOrWhiteSpace(value: item.parent) ? item.parent : env.stringValue;
                bool worldPositionStays = item.hasWorldPositionStays
                    ? item.worldPositionStays
                    : env.worldPositionStays;

                bool itemHasRotation = item.rx != 0f || item.ry != 0f || item.rz != 0f;
                Vector3 euler = itemHasRotation ? new Vector3(x: item.rx, y: item.ry, z: item.rz) : defaultEuler;

                bool itemHasNonUniformScale = item.scaleX > 0f || item.scaleY > 0f || item.scaleZ > 0f;
                Vector3 nonUniformScale = itemHasNonUniformScale
                    ? new Vector3(x: item.scaleX, y: item.scaleY, z: item.scaleZ)
                    : defaultNonUniformScale;
                float uniformScale = item.scale > 0f ? item.scale : env.floatValue;

                CoreAiWorldCommandEnvelope itemEnv = CoreAiWorldCommandEnvelope.Spawn(
                    prefabKeyOrName: prefab, targetName: name, pos: new Vector3(x: item.x, y: item.y, z: item.z),
                    eulerAngles: euler, uniformScale: uniformScale, nonUniformScale: nonUniformScale);
                itemEnv.stringValue = parent ?? "";
                itemEnv.worldPositionStays = worldPositionStays;

                GameObject spawned = TrySpawnCore(env: itemEnv, error: out _);
                if (spawned == null)
                {
                    result.Failed++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(value: item.color))
                    TrySetColorOnGameObject(go: spawned, htmlColor: item.color);

                result.Spawned++;
                if (result.Names.Count < 10) result.Names.Add(item: spawned.name);
            }

            LastSpawnBatchResult = result;
            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message:
                $"[World] spawn_batch: {result.Spawned} spawned, {result.Failed} failed (of {count} requested)");
            return true;
        }

        private bool TryListPrefabs()
        {
            List<string> keys = new();
            if (_prefabRegistry is ICoreAiPrefabCatalog catalog) keys.AddRange(collection: catalog.ListPrefabKeys());

            LastListedPrefabKeys = keys;
            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] list_prefabs: {keys.Count} registered prefab keys");
            return true;
        }

        /// <summary>
        /// Checks whether a spawn position is free of blocking colliders.
        /// </summary>
        private bool ValidateSpawnPosition(Vector3 position, float checkRadius)
        {
            Collider[] overlaps = Physics.OverlapSphere(position: position, radius: checkRadius);
            foreach (Collider col in overlaps)
                if (!col.isTrigger)
                    return false;

            return true;
        }

        private bool TryApplyForce(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] apply_force: object not found (name='{env.targetName}')");
                return false;
            }

            Rigidbody rb = go.GetComponent<Rigidbody>();
            if (rb == null)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] apply_force: no Rigidbody on '{go.name}'");
                return false;
            }

            Vector3 force = new(x: env.fx, y: env.fy, z: env.fz);
            rb.AddForce(force: force, mode: ForceMode.Impulse);
            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] apply_force: ({force.x},{force.y},{force.z}) on '{go.name}'");
            return true;
        }

        private bool TrySetVelocity(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_velocity: object not found (name='{env.targetName}')");
                return false;
            }

            Rigidbody rb = go.GetComponent<Rigidbody>();
            if (rb == null)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_velocity: no Rigidbody on '{go.name}'");
                return false;
            }

            Vector3 velocity = new(x: env.fx, y: env.fy, z: env.fz);
            rb.linearVelocity = velocity;
            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] set_velocity: ({velocity.x},{velocity.y},{velocity.z}) on '{go.name}'");
            return true;
        }

        private bool TryStopAnimation(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] stop_animation: object not found (name='{env.targetName}')");
                return false;
            }

            Animator animator = go.GetComponent<Animator>();
            if (animator != null && animator.enabled)
            {
                animator.StopPlayback();
                animator.speed = 0f;
                _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                    message: $"[World] stop_animation: stopped on '{go.name}' (Animator)");
                return true;
            }

            Animation animation = go.GetComponent<Animation>();
            if (animation != null && animation.enabled)
            {
                animation.Stop();
                _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                    message: $"[World] stop_animation: stopped on '{go.name}' (Animation)");
                return true;
            }

            _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                message: $"[World] stop_animation: no Animator/Animation on '{go.name}'");
            return false;
        }

        private bool TrySetVolume(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_volume: object not found (name='{env.targetName}')");
                return false;
            }

            AudioSource[] sources = go.GetComponents<AudioSource>();
            if (sources == null || sources.Length == 0)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_volume: no AudioSource on '{go.name}'");
                return false;
            }

            float volume = Mathf.Clamp01(value: env.floatValue);
            foreach (AudioSource src in sources) src.volume = volume;

            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] set_volume: {volume} on '{go.name}' ({sources.Length} sources)");
            return true;
        }

        private bool TryShowText(CoreAiWorldCommandEnvelope env)
        {
            if (string.IsNullOrEmpty(value: env.stringValue))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: "[World] show_text: text is empty");
                return false;
            }

            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] show_text: object not found (name='{env.targetName}')");
                return false;
            }

            UnityEngine.UI.Text uiText = go.GetComponent<UnityEngine.UI.Text>();
            if (uiText != null)
            {
                uiText.text = env.stringValue;
                go.SetActive(value: true);
                _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                    message: $"[World] show_text: UI.Text set on '{go.name}'");
                return true;
            }

            TextMesh textMesh = go.GetComponent<TextMesh>();
            if (textMesh != null)
            {
                textMesh.text = env.stringValue;
                go.SetActive(value: true);
                _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                    message: $"[World] show_text: TextMesh set on '{go.name}'");
                return true;
            }

            TextMesh newMesh = go.AddComponent<TextMesh>();
            newMesh.text = env.stringValue;
            newMesh.fontSize = 24;
            newMesh.characterSize = 0.1f;
            go.SetActive(value: true);
            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] show_text: TextMesh created on '{go.name}'");
            return true;
        }

        private bool TryHidePanel(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] hide_panel: object not found (name='{env.targetName}')");
                return false;
            }

            go.SetActive(value: false);
            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] hide_panel: '{go.name}' deactivated");
            return true;
        }

        private bool TryMove(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go)) return false;

            go.transform.position = new Vector3(x: env.x, y: env.y, z: env.z);
            return true;
        }

        private bool TryRotate(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go)) return false;

            go.transform.rotation = Quaternion.Euler(x: env.fx, y: env.fy, z: env.fz);
            return true;
        }

        private bool TryChange(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go)) return false;

            if (!IsFiniteScale(env: env))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_transform: non-finite scale rejected (name='{env.targetName}')");
                return false;
            }

            bool legacySetTransform =
                string.Equals(a: env.action, b: "set_transform", comparisonType: StringComparison.Ordinal);
            bool hasParentCommand = !string.IsNullOrWhiteSpace(value: env.stringValue);
            Transform resolvedParent = null;
            if (hasParentCommand &&
                !TryResolveParent(child: go, parentName: env.stringValue, resolvedParent: out resolvedParent))
                return false;

            if (hasParentCommand)
            {
                go.transform.SetParent(parent: resolvedParent, worldPositionStays: env.worldPositionStays);
                WorldStateManager.ForgetPendingParent(child: go);
            }

            bool useLocalSpace = hasParentCommand && !env.worldPositionStays && resolvedParent != null;
            if (legacySetTransform || (env.hasPosition && !HasAxisPositionFlags(env: env)))
            {
                if (useLocalSpace)
                    go.transform.localPosition = new Vector3(x: env.x, y: env.y, z: env.z);
                else
                    go.transform.position = new Vector3(x: env.x, y: env.y, z: env.z);
            }
            else if (env.hasPosition || HasAxisPositionFlags(env: env))
            {
                Vector3 pos = useLocalSpace ? go.transform.localPosition : go.transform.position;
                if (env.hasX) pos.x = env.x;

                if (env.hasY) pos.y = env.y;

                if (env.hasZ) pos.z = env.z;

                if (useLocalSpace)
                    go.transform.localPosition = pos;
                else
                    go.transform.position = pos;
            }

            if (legacySetTransform || (env.hasRotation && !HasAxisRotationFlags(env: env)))
            {
                if (useLocalSpace)
                    go.transform.localRotation = Quaternion.Euler(x: env.fx, y: env.fy, z: env.fz);
                else
                    go.transform.rotation = Quaternion.Euler(x: env.fx, y: env.fy, z: env.fz);
            }
            else if (env.hasRotation || HasAxisRotationFlags(env: env))
            {
                Vector3 rot = useLocalSpace ? go.transform.localEulerAngles : go.transform.eulerAngles;
                if (env.hasFx) rot.x = env.fx;

                if (env.hasFy) rot.y = env.fy;

                if (env.hasFz) rot.z = env.fz;

                if (useLocalSpace)
                    go.transform.localRotation = Quaternion.Euler(euler: rot);
                else
                    go.transform.rotation = Quaternion.Euler(euler: rot);
            }

            if (legacySetTransform)
                go.transform.localScale = ResolveScale(env: env);
            else if (env.hasScale)
                go.transform.localScale = ResolveChangeScale(current: go.transform.localScale, env: env);

            return true;
        }

        private bool TryResolveParent(GameObject child, string parentName, out Transform resolvedParent)
        {
            resolvedParent = null;
            string requestedName = (parentName ?? string.Empty).Trim();
            if (requestedName.Equals(value: "none", comparisonType: StringComparison.OrdinalIgnoreCase)) return true;

            if (!ResolveObject(targetName: requestedName, gameObject: out GameObject parent))
            {
                LastErrorMessage = $"parent not found: '{requestedName}'.";
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: $"[World] {LastErrorMessage}");
                return false;
            }

            if (child != null && (parent == child || parent.transform.IsChildOf(parent: child.transform)))
            {
                LastErrorMessage = "parent assignment would create a transform cycle.";
                _logger.LogWarning(feature: GameLogFeature.MessagePipe, message: $"[World] {LastErrorMessage}");
                return false;
            }

            resolvedParent = parent.transform;
            return true;
        }

        private bool TryDestroy(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                // WHY: Returning true here reported "ok" for a typo'd/missing target, so the model
                // could never self-correct — every other verb fails on an unresolved target.
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] destroy: object not found (name='{env.targetName}')");
                return false;
            }

            // WHY: Destroy logs an error outside Play Mode (an EditMode host or test); the object goes at once there.
            if (Application.isPlaying)
                UnityEngine.Object.Destroy(obj: go);
            else
                UnityEngine.Object.DestroyImmediate(obj: go);

            return true;
        }

        private bool TryLoadScene(CoreAiWorldCommandEnvelope env)
        {
            string name = (env.sceneName ?? "").Trim();
            if (string.IsNullOrEmpty(value: name)) return false;

            if (_allowedScenes != null && !_allowedScenes.Contains(item: name))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] load_scene '{name}' rejected: not in the configured scene whitelist.");
                return false;
            }

            // WHY: Validate the scene is actually loadable BEFORE calling SceneManager.LoadScene: a scene
            // missing from (or disabled in) Build Settings logs a Unity error and leaves the current
            // scene running, but SceneManager.LoadScene itself has no return value — so without this
            // check the command sink would still report success and the caller could never self-correct.
            if (!IsSceneInBuildSettings(sceneName: name))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] load_scene '{name}' rejected: scene is not present/enabled in Build Settings.");
                return false;
            }

            SceneManager.LoadScene(sceneName: name);
            return true;
        }

        /// <summary>Checks whether a scene name is present and enabled in Build Settings.</summary>
        private static bool IsSceneInBuildSettings(string sceneName)
        {
            int count = SceneManager.sceneCountInBuildSettings;
            for (int i = 0; i < count; i++)
            {
                string path = SceneUtility.GetScenePathByBuildIndex(buildIndex: i);
                string fileName = Path.GetFileNameWithoutExtension(path: path);
                if (string.Equals(a: fileName, b: sceneName, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private bool TryReloadScene()
        {
            Scene scene = SceneManager.GetActiveScene();
            if (!scene.IsValid()) return false;

            SceneManager.LoadScene(sceneName: scene.name);
            return true;
        }

        private bool TrySetActive(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go)) return false;

            go.SetActive(value: env.boolValue != 0);
            return true;
        }

        private bool TryParent(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject child))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] parent: child not found (name='{env.targetName}')");
                return false;
            }

            string parentName = (env.stringValue ?? "").Trim();
            if (string.IsNullOrEmpty(value: parentName) ||
                parentName.Equals(value: "none", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                child.transform.SetParent(parent: null, worldPositionStays: true);
                WorldStateManager.ForgetPendingParent(child: child);
                return true;
            }

            if (!ResolveObject(targetName: parentName, gameObject: out GameObject parent))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] parent: parent not found (name='{env.stringValue}')");
                return false;
            }

            child.transform.SetParent(parent: parent.transform, worldPositionStays: true);
            WorldStateManager.ForgetPendingParent(child: child);
            return true;
        }

        private bool TrySetScale(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_scale: object not found (name='{env.targetName}')");
                return false;
            }

            if (!IsFiniteScale(env: env))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_scale: non-finite scale rejected (name='{env.targetName}')");
                return false;
            }

            go.transform.localScale = ResolveScale(env: env);
            return true;
        }

        private static bool IsFiniteScale(CoreAiWorldCommandEnvelope env)
        {
            return float.IsFinite(f: env.floatValue) && float.IsFinite(f: env.scaleX) &&
                   float.IsFinite(f: env.scaleY) && float.IsFinite(f: env.scaleZ);
        }

        private static Vector3 ResolveScale(CoreAiWorldCommandEnvelope env)
        {
            float uniform = env.floatValue > 0f ? Mathf.Clamp(value: env.floatValue, min: 0.01f, max: 100f) : 1f;
            if (env.scaleX <= 0f && env.scaleY <= 0f && env.scaleZ <= 0f) return Vector3.one * uniform;

            return new Vector3(
                x: AxisScale(axisValue: env.scaleX, fallback: uniform),
                y: AxisScale(axisValue: env.scaleY, fallback: uniform),
                z: AxisScale(axisValue: env.scaleZ, fallback: uniform));
        }

        private static float AxisScale(float axisValue, float fallback)
        {
            return axisValue > 0f ? Mathf.Clamp(value: axisValue, min: 0.01f, max: 100f) : fallback;
        }

        private static Vector3 ResolveChangeScale(Vector3 current, CoreAiWorldCommandEnvelope env)
        {
            Vector3 result = current;
            if (env.floatValue > 0f)
            {
                float uniform = Mathf.Clamp(value: env.floatValue, min: 0.01f, max: 100f);
                result = Vector3.one * uniform;
            }

            if (env.scaleX > 0f) result.x = Mathf.Clamp(value: env.scaleX, min: 0.01f, max: 100f);

            if (env.scaleY > 0f) result.y = Mathf.Clamp(value: env.scaleY, min: 0.01f, max: 100f);

            if (env.scaleZ > 0f) result.z = Mathf.Clamp(value: env.scaleZ, min: 0.01f, max: 100f);

            return result;
        }

        private static bool HasAxisPositionFlags(CoreAiWorldCommandEnvelope env)
        {
            return env.hasX || env.hasY || env.hasZ;
        }

        private static bool HasAxisRotationFlags(CoreAiWorldCommandEnvelope env)
        {
            return env.hasFx || env.hasFy || env.hasFz;
        }

        private bool TrySetColor(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_color: object not found (name='{env.targetName}')");
                return false;
            }

            return TrySetColorOnGameObject(go: go, htmlColor: env.stringValue);
        }

        /// <summary>Shared coloring logic used by <c>set_color</c> and per-item colors in <c>spawn_batch</c>.</summary>
        private bool TrySetColorOnGameObject(GameObject go, string htmlColor)
        {
            string colorText = NormalizeHtmlColor(htmlColor: htmlColor);
            if (!ColorUtility.TryParseHtmlString(htmlString: colorText, color: out Color color))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_color: invalid html color '{htmlColor}'");
                return false;
            }

            int changed = 0;
            Renderer[] renderers = go.GetComponents<Renderer>();
            if (_sharedColorMpb == null) _sharedColorMpb = new MaterialPropertyBlock();

            foreach (Renderer renderer in renderers)
            {
                renderer.GetPropertyBlock(properties: _sharedColorMpb);
                _sharedColorMpb.SetColor(name: "_Color", value: color);
                _sharedColorMpb.SetColor(name: "_BaseColor", value: color);
                renderer.SetPropertyBlock(properties: _sharedColorMpb);
                changed++;
            }

            UnityEngine.UI.Graphic[] graphics = go.GetComponents<UnityEngine.UI.Graphic>();
            foreach (UnityEngine.UI.Graphic graphic in graphics)
            {
                graphic.color = color;
                changed++;
            }

            if (changed == 0)
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] set_color: no Renderer or Graphic on '{go.name}'");
                return false;
            }

            return true;
        }

        private static string NormalizeHtmlColor(string htmlColor)
        {
            string value = (htmlColor ?? "").Trim();
            if (value.Length > 0 && value[index: 0] != '#' && IsHexColorLength(length: value.Length) &&
                IsHexColor(value: value))
                return "#" + value;

            return value;
        }

        private static bool IsHexColorLength(int length)
        {
            return length == 3 || length == 6 || length == 8;
        }

        private static bool IsHexColor(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[index: i];
                bool hex = (c >= '0' && c <= '9') ||
                           (c >= 'a' && c <= 'f') ||
                           (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }

            return true;
        }

        private bool TryPlayAnimation(CoreAiWorldCommandEnvelope env)
        {
            if (ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
                return TryPlayAnimationOnGameObject(go: go, animationName: env.stringValue);

            _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                message: $"[World] play_animation: object not found (name='{env.targetName}')");
            return false;
        }

        private bool TryPlayAnimationOnGameObject(GameObject go, string animationName)
        {
            if (string.IsNullOrEmpty(value: animationName))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] play_animation: animation name is empty");
                return false;
            }

            Animator animator = go.GetComponent<Animator>();
            if (animator != null && animator.enabled)
            {
                if (TryGetAnimationState(animator: animator, animationName: animationName,
                        statePath: out string statePath))
                {
                    animator.Play(stateName: statePath);
                    _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                        message: $"[World] play_animation: '{animationName}' on '{go.name}' (Animator)");
                    return true;
                }

                animator.Play(stateName: animationName);
                _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                    message:
                    $"[World] play_animation: '{animationName}' on '{go.name}' (Animator, state not verified)");
                return true;
            }

            Animation animation = go.GetComponent<Animation>();
            if (animation != null && animation.enabled)
                if (animation.clip != null && animation.GetClip(name: animationName) != null)
                {
                    animation.Play(animation: animationName);
                    _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                        message: $"[World] play_animation: '{animationName}' on '{go.name}' (Animation)");
                    return true;
                }

            _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                message: $"[World] play_animation: no Animator/Animation on '{go.name}'");
            return false;
        }

        private bool TryGetAnimationState(Animator animator, string animationName, out string statePath)
        {
            statePath = "";
            if (animator.runtimeAnimatorController == null) return false;

            AnimationClip[] clips = animator.runtimeAnimatorController.animationClips;
            foreach (AnimationClip clip in clips)
                if (clip.name.Equals(value: animationName, comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    statePath = animationName;
                    return true;
                }

            return false;
        }

        private bool TryPlaySound(CoreAiWorldCommandEnvelope env)
        {
            if (ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                AudioSource[] audioSources = go.GetComponents<AudioSource>();
                if (audioSources == null || audioSources.Length == 0)
                {
                    _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                        message: $"[World] play_sound: no AudioSource on '{go.name}'");
                    return false;
                }

                string clipName = (env.stringValue ?? "").Trim();

                if (string.IsNullOrEmpty(value: clipName))
                {
                    foreach (AudioSource src in audioSources)
                        if (src.clip != null)
                        {
                            src.Play();
                            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                                message: $"[World] play_sound: playing existing clip '{src.clip.name}' on '{go.name}'");
                            return true;
                        }

                    _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                        message:
                        $"[World] play_sound: no predefined AudioClip found in any AudioSource on '{go.name}'");
                    return false;
                }

                foreach (AudioSource src in audioSources)
                    if (src.clip != null && src.clip.name.Equals(value: clipName,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        src.Play();
                        _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                            message: $"[World] play_sound: playing '{clipName}' on '{go.name}'");
                        return true;
                    }

                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] play_sound: AudioClip '{clipName}' not found on '{go.name}'");
                return false;
            }

            _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                message: $"[World] play_sound: object not found (name='{env.targetName}')");
            return false;
        }

        /// <summary>
        /// Returns animation clip names exposed by Animator and legacy Animation components on the object.
        /// </summary>
        public string[] GetAvailableAnimations(GameObject go)
        {
            if (go == null) return Array.Empty<string>();

            List<string> animationsList = new();

            Animator animator = go.GetComponent<Animator>();
            if (animator != null && animator.runtimeAnimatorController != null)
            {
                AnimationClip[] clips = animator.runtimeAnimatorController.animationClips;
                foreach (AnimationClip clip in clips)
                    if (!string.IsNullOrEmpty(value: clip.name))
                        animationsList.Add(item: clip.name);
            }

            Animation anim = go.GetComponent<Animation>();
            if (anim != null)
                foreach (AnimationState state in anim)
                    if (!string.IsNullOrEmpty(value: state.clip.name) &&
                        !animationsList.Contains(item: state.clip.name))
                        animationsList.Add(item: state.clip.name);

            return animationsList.ToArray();
        }

        private bool TryListObjects(CoreAiWorldCommandEnvelope env)
        {
            string searchPattern = (env.stringValue ?? "").Trim().ToLowerInvariant();

            GameObject[] rootObjects = SceneManager.GetActiveScene().GetRootGameObjects();
            List<Dictionary<string, object>> results = new();

            foreach (GameObject root in rootObjects)
                CollectObjectsRecursive(parent: root, searchPattern: searchPattern, results: results);

            LastListedObjects = results;

            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] list_objects: found {results.Count} objects");
            return true;
        }

        private void CollectObjectsRecursive(GameObject parent, string searchPattern,
            List<Dictionary<string, object>> results)
        {
            if (parent == null) return;

            if (string.IsNullOrEmpty(value: searchPattern) ||
                parent.name.ToLowerInvariant().Contains(value: searchPattern))
                results.Add(item: new Dictionary<string, object>
                {
                    { "name", parent.name },
                    { "active", parent.activeSelf },
                    {
                        "position",
                        new float[]
                        {
                            parent.transform.position.x, parent.transform.position.y, parent.transform.position.z
                        }
                    },
                    { "tag", parent.tag },
                    { "layer", parent.layer },
                    { "childCount", parent.transform.childCount }
                });

            for (int i = 0; i < parent.transform.childCount; i++)
                CollectObjectsRecursive(parent: parent.transform.GetChild(index: i).gameObject,
                    searchPattern: searchPattern, results: results);
        }

        private bool TryListAnimations(CoreAiWorldCommandEnvelope env)
        {
            if (!ResolveObject(targetName: env.targetName, gameObject: out GameObject go))
            {
                _logger.LogWarning(feature: GameLogFeature.MessagePipe,
                    message: $"[World] list_animations: object not found");
                return false;
            }

            string[] animations = GetAvailableAnimations(go: go);
            LastListedAnimations = animations;

            _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                message: $"[World] list_animations: found {animations.Length} animations on '{go.name}'");
            return true;
        }

        /// <summary>
        /// Resolves a scene object by its requested target name.
        /// </summary>
        private bool ResolveObject(string targetName, out GameObject gameObject)
        {
            gameObject = null;
            string name = (targetName ?? "").Trim();
            if (!string.IsNullOrEmpty(value: name))
            {
                gameObject = GameObject.Find(name: name);
                if (gameObject != null) return true;

                Scene scene = SceneManager.GetActiveScene();
                if (scene.IsValid())
                {
                    GameObject[] rootObjects = scene.GetRootGameObjects();
                    for (int i = 0; i < rootObjects.Length; i++)
                        if (TryFindByNameIncludingInactive(root: rootObjects[i].transform, name: name,
                                gameObject: out gameObject))
                            return true;
                }
            }

            return false;
        }

        private static bool TryFindByNameIncludingInactive(Transform root, string name, out GameObject gameObject)
        {
            gameObject = null;
            if (root == null) return false;

            if (string.Equals(a: root.name, b: name, comparisonType: StringComparison.Ordinal))
            {
                gameObject = root.gameObject;
                return true;
            }

            for (int i = 0; i < root.childCount; i++)
                if (TryFindByNameIncludingInactive(root: root.GetChild(index: i), name: name,
                        gameObject: out gameObject))
                    return true;

            return false;
        }

        /// <summary>Most recent object names returned by a list command.</summary>
        public List<Dictionary<string, object>> LastListedObjects { get; private set; } = new();

        /// <summary>Most recent animation names returned by a list command.</summary>
        public string[] LastListedAnimations { get; private set; } = Array.Empty<string>();

        /// <inheritdoc />
        public IReadOnlyList<string> LastListedPrefabKeys { get; private set; } = Array.Empty<string>();

        /// <inheritdoc />
        public string LastErrorMessage { get; private set; } = "";

        /// <inheritdoc />
        public CoreAiSpawnBatchResult LastSpawnBatchResult { get; private set; }
    }
}
