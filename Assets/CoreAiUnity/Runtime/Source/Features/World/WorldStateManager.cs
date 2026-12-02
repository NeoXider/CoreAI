using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using VContainer;

namespace CoreAI.Infrastructure.World
{
    public sealed class WorldStateManager : IWorldStateManager, IWorldStateWriteResults, IDisposable
    {
        /// <summary>Finds the optional native snapshot service in the current host.</summary>
        public static IWorldStateManager FindForCurrentHost() =>
            UnityEngine.Object.FindFirstObjectByType<CoreAILifetimeScope>()?.Container?.ResolveOrDefault<IWorldStateManager>();

        private const string SaveFileName = "world_state.json";
        private const string FormatVersion = "1.1";

        /// <summary>
        /// Default periodic auto-save interval, shared by the manager's always-on loop and by
        /// <c>WorldStateAutoSaveHook</c>'s optional override.
        /// </summary>
        public const float DefaultAutoSaveIntervalSeconds = 60f;

        /// <summary>
        /// Automatic-persistence arming observation; false when the browser page has no persistence
        /// armed. This is not a local-write or IndexedDB-transaction receipt. Internal set accessor is the test seam
        /// (InternalsVisibleTo) used to observe the answer without a browser.
        /// </summary>
        internal Func<bool> WebGlFlushSync { get; set; } = CoreAiWebGlPersistence.Sync;

        /// <summary>
        /// Asynchronous shape of <see cref="WebGlFlushSync"/> for the confirmation path. It resolves
        /// immediately: since Unity 6.3 the engine persists <c>persistentDataPath</c> itself and offers
        /// no completion callback, so there is nothing left to await (see
        /// <see cref="CoreAiWebGlPersistence"/>). Internal set accessor is the test seam
        /// (InternalsVisibleTo) used to answer without a browser.
        /// </summary>
        internal Func<UniTask<bool>> WebGlFlushAsync { get; set; } =
            () => CoreAiWebGlPersistence.SyncAsync();

        /// <inheritdoc />
        public void ConfirmDurability(Action<bool> onConfirmed)
        {
            if (_disposed)
            {
                InvokeDurabilityCallback(onConfirmed: onConfirmed, durable: false);
                return;
            }

            // WHY: A host-supplied arming observer may still be asynchronous even though Unity's default resolves immediately.
            ConfirmDurabilityAsync(onConfirmed: onConfirmed).Forget();
        }

        private async UniTaskVoid ConfirmDurabilityAsync(Action<bool> onConfirmed)
        {
            bool durable;
            try
            {
                durable = await WebGlFlushAsync();
            }
            catch (OperationCanceledException)
            {
                durable = false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[WorldState] Automatic persistence arming check failed: {ex.Message}");
                durable = false;
            }

            InvokeDurabilityCallback(onConfirmed: onConfirmed, durable: !_disposed && durable);
        }

        private void InvokeDurabilityCallback(Action<bool> onConfirmed, bool durable)
        {
            try
            {
                onConfirmed?.Invoke(obj: durable);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[WorldState] Durability confirmation handler threw: {ex.Message}");
            }
        }

        /// <summary>
        /// Observes automatic persistence arming after a local operation without claiming browser completion.
        /// </summary>
        private bool PersistFsForWebGl()
        {
            try
            {
                return WebGlFlushSync();
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message:
                    $"[WorldState] Automatic persistence arming check failed after local operation: {ex.Message}");
                return false;
            }
        }

        private static readonly Color NoColor = new(r: -1f, g: -1f, b: -1f, a: -1f);

        [Serializable]
        private sealed class ObjectData
        {
            public string id;
            public string prefabKey;
            public string name;
            public float px, py, pz;
            public float rx, ry, rz;
            public float sx, sy, sz;
            public string parent;
            public bool active;
            public float cr, cg, cb, ca;
        }

        [Serializable]
        private sealed class SaveData
        {
            public string version;
            public string timestamp;
            public string scene;
            public ObjectData[] objects;
        }

        private readonly IGameLogger _logger;
        private readonly ICoreAiPrefabRegistry _prefabRegistry;
        private readonly bool _allowPrimitives;

        private string _saveFilePath;
        private bool _disposed;
        private CancellationTokenSource _autoSaveCts;

        // WHY: Objects whose prefabKey could not be resolved on the last load (e.g. a prefab not yet
        // registered). Retained in memory and re-written on every Save() so a temporarily missing
        // prefab never permanently deletes the object from the snapshot.
        private List<ObjectData> _unresolvedObjects = new();

        // WHY: Children whose intended parent was unresolved on the last load get spawned at the
        // scene root; a Save() reading only the live transform would then write parent="" and orphan
        // them permanently, even after the parent's prefab returns — contradicting the retention
        // guarantee above. Remember the intended parent id per child so saves keep the link until
        // the parent resolves on a later load.
        private Dictionary<string, string> _pendingParentByChildId = new();
        private static WorldStateManager _pendingParentOwner;

        public bool HasSavedState => File.Exists(path: _saveFilePath);

        public bool HasLiveObjects
        {
            get
            {
                foreach (WorldObjectComponent tag in UnityEngine.Object.FindObjectsByType<WorldObjectComponent>(
                             findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None))
                    if (tag != null && !tag.PendingDestroy) return true;
                return false;
            }
        }

        /// <summary>The snapshot path selected before startup restoration and auto-save.</summary>
        public string SaveFilePath => _saveFilePath;

        public event Action StateReset;

        public bool WorldRestoreCompleted { get; private set; }

        public event Action RestoreCompleted;

        /// <summary>
        /// Creates a manager whose snapshot is <c>CoreAI/WorldState/world_state.json</c> under
        /// <see cref="CoreAiStorageRoot.PersistentDataRoot"/>, resolved once here.
        /// </summary>
        public WorldStateManager(
            IGameLogger logger,
            ICoreAiPrefabRegistry prefabRegistry = null,
            bool allowPrimitives = true)
        {
            _logger = logger;
            _prefabRegistry = prefabRegistry;
            _allowPrimitives = allowPrimitives;
            _saveFilePath = DefaultSaveFilePath();
        }

        /// <summary>
        /// Creates a manager whose restoration, auto-save and reset operations use the supplied
        /// absolute snapshot path. Hosts can isolate worlds before <see cref="Initialize"/> runs.
        /// Relative paths and traversal segments are rejected to avoid writing outside a host's selected directory.
        /// </summary>
        public WorldStateManager(
            IGameLogger logger,
            ICoreAiPrefabRegistry prefabRegistry,
            bool allowPrimitives,
            string saveFilePath)
        {
            _logger = logger;
            _prefabRegistry = prefabRegistry;
            _allowPrimitives = allowPrimitives;
            _saveFilePath = NormalizeSaveFilePath(saveFilePath: saveFilePath);
        }

        /// <summary>The default snapshot file under the current <see cref="CoreAiStorageRoot"/>.</summary>
        public static string DefaultSaveFilePath()
        {
            return CoreAiStorageRoot.Combine(CoreAiPersistentPaths.WorldState, SaveFileName);
        }

        /// <summary>
        /// Validates an explicit snapshot path and returns its full form. Shared with
        /// <c>WorldCommandsInstaller</c> so a bad host option fails at registration, not at first resolve.
        /// </summary>
        /// <exception cref="ArgumentException">The path is empty, relative, contains traversal segments or names no file.</exception>
        internal static string NormalizeSaveFilePath(string saveFilePath)
        {
            if (string.IsNullOrWhiteSpace(value: saveFilePath) || !Path.IsPathFullyQualified(path: saveFilePath))
                throw new ArgumentException(message: "The world snapshot path must be an absolute file path.",
                    paramName: nameof(saveFilePath));

            string[] segments = saveFilePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (string segment in segments)
                if (segment == "." || segment == "..")
                    throw new ArgumentException(message: "The world snapshot path must not contain traversal segments.",
                        paramName: nameof(saveFilePath));

            if (string.IsNullOrEmpty(value: Path.GetFileName(path: saveFilePath)))
                throw new ArgumentException(message: "The world snapshot path must name a file.",
                    paramName: nameof(saveFilePath));

            return Path.GetFullPath(path: saveFilePath);
        }

        public void Initialize()
        {
            Application.quitting += OnApplicationQuitting;

            if (HasSavedState)
            {
                _logger.LogInfo(feature: GameLogFeature.Core,
                    message: $"[WorldState] Save file found, auto-loading...");
                TryLoad();
            }

            // WHY: The restore attempt above is fully synchronous (TryLoad spawns everything before
            // returning), so by this point startup restore is done either way. Anything that spawns
            // its own objects on startup (e.g. Lua mod rehydrate, see CoreAiModsInstaller) must wait
            // for this before running — see WORLD_COMMANDS.md §7.
            WorldRestoreCompleted = true;
            RestoreCompleted?.Invoke();

            // WHY: Always-on crash protection: previously this only ran in the Hub demo scene via the
            // optional WorldStateAutoSaveHook MonoBehaviour, so every other scene only persisted on a
            // clean Application.quitting. Starting it here covers every scene that wires WorldStateManager.
            if (Application.isPlaying) StartAutoSave(intervalSeconds: DefaultAutoSaveIntervalSeconds);
        }

        /// <summary>
        /// (Re)starts the periodic auto-save loop at the given interval. Safe to call again to change
        /// the interval (e.g. from <c>WorldStateAutoSaveHook</c>'s optional override) — the previous
        /// loop is cancelled first. Passing an interval &lt;= 0 stops periodic saving.
        /// </summary>
        public void StartAutoSave(float intervalSeconds)
        {
            // WHY: Cancel then dispose the previous source so a re-start (interval change) never
            // leaks it; null it out first so the in-flight loop reading _autoSaveCts.Token can't race
            // onto a disposed source.
            CancellationTokenSource old = _autoSaveCts;
            _autoSaveCts = null;
            old?.Cancel();
            old?.Dispose();

            if (intervalSeconds <= 0f || _disposed) return;

            _autoSaveCts = new CancellationTokenSource();
            AutoSaveLoop(intervalSeconds: intervalSeconds, ct: _autoSaveCts.Token).Forget();
        }

        private async UniTaskVoid AutoSaveLoop(float intervalSeconds, CancellationToken ct)
        {
            int delayMs = Mathf.Max(a: 1, b: Mathf.RoundToInt(f: intervalSeconds * 1000f));
            while (!ct.IsCancellationRequested)
                try
                {
                    await UniTask.Delay(millisecondsDelay: delayMs, cancellationToken: ct);
                    SaveWithResult(createEmptySnapshot: false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    // WHY: A re-start or Dispose can dispose the source this loop still holds a token
                    // from; tolerate it and exit instead of surfacing the leak-fix as an exception.
                    break;
                }
        }

        public void Save()
        {
            SaveWithResult();
        }

        public WorldStateWriteResult SaveWithResult() => SaveWithResult(createEmptySnapshot: true);

        private WorldStateWriteResult SaveWithResult(bool createEmptySnapshot)
        {
            if (_disposed)
                return new WorldStateWriteResult(status: WorldStateWriteStatus.Unsupported,
                    error: "The world state manager is disposed.");

            try
            {
                return SaveCore(createEmptySnapshot: createEmptySnapshot);
            }
            catch (OperationCanceledException)
            {
                return new WorldStateWriteResult(status: WorldStateWriteStatus.Cancelled,
                    error: "The local snapshot write was cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.Core, message: $"[WorldState] Save failed: {ex.Message}");
                return new WorldStateWriteResult(status: WorldStateWriteStatus.Failed,
                    error: "The local snapshot write failed.");
            }
        }

        private WorldStateWriteResult SaveCore(bool createEmptySnapshot)
        {
            string sceneName = SceneManager.GetActiveScene().name;
            WorldObjectComponent[] allTags = UnityEngine.Object.FindObjectsByType<WorldObjectComponent>(
                findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);

            List<ObjectData> objects = new(capacity: allTags.Length);
            for (int i = 0; i < allTags.Length; i++)
            {
                WorldObjectComponent tag = allTags[i];
                if (tag == null || tag.gameObject == null || tag.PendingDestroy) continue;

                Transform t = tag.transform;
                Color color = ReadColor(go: tag.gameObject, scratch: _colorScratch ??= new MaterialPropertyBlock());
                bool hasColor = color.r >= 0f;
                Vector3 position = t.position;
                Vector3 euler = t.eulerAngles;
                Vector3 scale = t.localScale;

                // WHY: Prefer the parent's persistentId (stable across renames and duplicate names);
                // fall back to the parent's name only when the parent isn't itself a tracked
                // world object (e.g. a static scene root).
                string parentValue = "";
                if (t.parent != null)
                {
                    WorldObjectComponent parentTag = t.parent.GetComponent<WorldObjectComponent>();
                    parentValue = parentTag != null ? parentTag.persistentId : t.parent.gameObject.name;

                    // WHY: Only a tracked persistent parent can replace the retained link. A transient
                    // carrier must not erase it because that parent cannot survive a later restore.
                    if (parentTag != null && !string.IsNullOrEmpty(value: parentTag.persistentId))
                        _pendingParentByChildId.Remove(key: tag.persistentId);
                }
                else if (_pendingParentByChildId.TryGetValue(key: tag.persistentId, value: out string pendingParent))
                {
                    // WHY: This child sits at the scene root only because its parent's prefab was
                    // unresolved on the last load. Persist the intended parent id, not the live root,
                    // so the link survives until the parent can be spawned again.
                    parentValue = pendingParent;
                }

                objects.Add(item: new ObjectData
                {
                    id = tag.persistentId,
                    prefabKey = tag.prefabKey,
                    name = tag.gameObject.name,
                    px = position.x,
                    py = position.y,
                    pz = position.z,
                    rx = euler.x,
                    ry = euler.y,
                    rz = euler.z,
                    sx = scale.x,
                    sy = scale.y,
                    sz = scale.z,
                    parent = parentValue,
                    active = tag.gameObject.activeSelf,
                    cr = hasColor ? color.r : -1f,
                    cg = hasColor ? color.g : -1f,
                    cb = hasColor ? color.b : -1f,
                    ca = hasColor ? color.a : -1f
                });
            }

            // WHY: Re-append objects whose prefab could not be resolved on the last load, so the
            // pending fix doesn't disappear from the snapshot just because it isn't in the scene.
            if (_unresolvedObjects.Count > 0)
            {
                HashSet<string> savedIds = new();
                foreach (ObjectData saved in objects) savedIds.Add(item: saved.id);

                foreach (ObjectData retained in _unresolvedObjects)
                    if (!savedIds.Contains(item: retained.id))
                        objects.Add(item: retained);
            }

            if (!createEmptySnapshot && objects.Count == 0 && !HasSavedState)
                return new WorldStateWriteResult(status: WorldStateWriteStatus.Succeeded, persistenceArmed: true);

            SaveData data = new()
            {
                version = FormatVersion,
                timestamp = DateTime.UtcNow.ToString(format: "O"),
                scene = sceneName,
                objects = objects.ToArray()
            };

            string dir = Path.GetDirectoryName(path: _saveFilePath);
            if (!string.IsNullOrEmpty(value: dir) && !Directory.Exists(path: dir)) Directory.CreateDirectory(path: dir);

            string json = JsonUtility.ToJson(obj: data, prettyPrint: true);
            string tmpPath = _saveFilePath + ".tmp";
            File.WriteAllText(path: tmpPath, contents: json);
            if (File.Exists(path: _saveFilePath))
                File.Replace(sourceFileName: tmpPath, destinationFileName: _saveFilePath,
                    destinationBackupFileName: null);
            else
                File.Move(sourceFileName: tmpPath, destFileName: _saveFilePath);

            bool persistenceArmed = PersistFsForWebGl();
            if (persistenceArmed)
                _logger.LogInfo(feature: GameLogFeature.Core,
                    message: $"[WorldState] Saved {objects.Count} objects.");
            else
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message:
                    $"[WorldState] Saved {objects.Count} objects locally, but automatic persistence is not armed.");

            return new WorldStateWriteResult(status: WorldStateWriteStatus.Succeeded,
                persistenceArmed: persistenceArmed,
                error: persistenceArmed ? null : "Automatic persistence is not armed.");
        }

        public bool TryLoad(string sceneName = null)
        {
            if (_disposed) return false;

            _pendingParentByChildId.Clear();

            if (!File.Exists(path: _saveFilePath)) return false;

            SaveData data;
            try
            {
                string json = File.ReadAllText(path: _saveFilePath);
                data = JsonUtility.FromJson<SaveData>(json: json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[WorldState] Load parse failed: {ex.Message}");
                return false;
            }

            if (data == null) return false;

            // WHY: A snapshot with an empty objects array is a valid state (the world was emptied and
            // saved as such) — it must still clean-slate the scene, not be treated as "no data".
            ObjectData[] snapshotObjects = data.objects ?? Array.Empty<ObjectData>();

            string currentScene = SceneManager.GetActiveScene().name;
            string targetScene = sceneName ?? data.scene;
            if (!string.IsNullOrEmpty(value: targetScene) &&
                !string.IsNullOrEmpty(value: currentScene) &&
                !string.Equals(a: currentScene, b: targetScene, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInfo(feature: GameLogFeature.Core,
                    message:
                    $"[WorldState] Scene mismatch (current='{currentScene}', saved='{targetScene}'), skipping load.");
                return false;
            }

            // WHY: Clean slate: destroy any existing world objects (e.g. from a previous load or
            // editor-placed objects) so we never accumulate duplicate persistentIds.
            DestroyAllWorldObjects();

            int spawned = 0;
            int failed = 0;
            bool hasColor = string.Compare(strA: data.version, strB: "1.1", comparisonType: StringComparison.Ordinal) >=
                            0;
            Dictionary<string, GameObject> idToGo = new(capacity: snapshotObjects.Length);
            List<ObjectData> unresolved = new();

            for (int i = 0; i < snapshotObjects.Length; i++)
            {
                ObjectData obj = snapshotObjects[i];
                if (string.IsNullOrEmpty(value: obj.prefabKey))
                {
                    failed++;
                    unresolved.Add(item: obj);
                    continue;
                }

                try
                {
                    GameObject go = SpawnFromSnapshot(obj: obj, hasColor: hasColor);
                    if (go != null)
                    {
                        idToGo[key: obj.id] = go;
                        spawned++;
                    }
                    else
                    {
                        failed++;
                        unresolved.Add(item: obj);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[WorldState] Failed to spawn '{obj.name}' ({obj.prefabKey}): {ex.Message}");
                    failed++;
                    unresolved.Add(item: obj);
                }
            }

            _unresolvedObjects = unresolved;
            if (unresolved.Count > 0)
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message: "[WorldState] Retained unresolved object(s), will retry on next load: " +
                             string.Join(separator: ", ", values: unresolved.ConvertAll(o => o.id)));

            // WHY: A spawned child whose snapshot parent is one of the unresolved objects cannot be
            // reattached below (the parent does not exist in the scene). Remember the intended link
            // so Save() re-writes it instead of the live scene-root, keeping the child reattachable
            // once the parent's prefab resolves on a later load.
            HashSet<string> unresolvedIds = new();
            foreach (ObjectData u in unresolved) unresolvedIds.Add(item: u.id);

            Dictionary<string, string> pendingParents = new();
            for (int i = 0; i < snapshotObjects.Length; i++)
            {
                ObjectData obj = snapshotObjects[i];
                if (!string.IsNullOrEmpty(value: obj.parent) &&
                    unresolvedIds.Contains(item: obj.parent) &&
                    idToGo.ContainsKey(key: obj.id))
                    pendingParents[key: obj.id] = obj.parent;
            }

            _pendingParentByChildId = pendingParents;
            _pendingParentOwner = this;

            for (int i = 0; i < snapshotObjects.Length; i++)
            {
                ObjectData obj = snapshotObjects[i];
                if (string.IsNullOrEmpty(value: obj.parent)) continue;

                if (idToGo.TryGetValue(key: obj.id, value: out GameObject child) &&
                    idToGo.TryGetValue(key: obj.parent, value: out GameObject parent))
                {
                    child.transform.SetParent(parent: parent.transform, worldPositionStays: true);
                }
                else
                {
                    GameObject found = GameObject.Find(name: obj.parent);
                    if (found != null && idToGo.TryGetValue(key: obj.id, value: out child))
                        child.transform.SetParent(parent: found.transform, worldPositionStays: true);
                }
            }

            RestoreTransforms(snapshotObjects: snapshotObjects, idToGo: idToGo);

            _logger.LogInfo(feature: GameLogFeature.Core,
                message: $"[WorldState] Loaded {spawned} objects ({failed} failed).");
            return true;
        }

        /// <summary>Forgets a retained unresolved-parent link after an explicit world command changes it.</summary>
        internal static void ForgetPendingParent(GameObject child)
        {
            WorldObjectComponent tag = child != null ? child.GetComponent<WorldObjectComponent>() : null;
            if (tag != null && !string.IsNullOrEmpty(value: tag.persistentId))
                _pendingParentOwner?._pendingParentByChildId.Remove(key: tag.persistentId);
        }

        public void Reset()
        {
            ResetWithResult();
        }

        public WorldStateWriteResult ResetWithResult()
        {
            if (_disposed)
                return new WorldStateWriteResult(status: WorldStateWriteStatus.Unsupported,
                    error: "The world state manager is disposed.");

            DestroyAllWorldObjects();

            // WHY: Otherwise a later Save() would re-append entries from a prefab that went missing
            // before this Reset, resurrecting them into the fresh snapshot.
            _unresolvedObjects.Clear();

            // WHY: Reset is final — remembered child→unresolved-parent links must not leak into the
            // fresh world's saves.
            _pendingParentByChildId.Clear();

            WorldStateWriteStatus status = WorldStateWriteStatus.Succeeded;
            string error = null;
            try
            {
                if (File.Exists(path: _saveFilePath)) File.Delete(path: _saveFilePath);

                string tmpPath = _saveFilePath + ".tmp";
                if (File.Exists(path: tmpPath)) File.Delete(path: tmpPath);
            }
            catch (OperationCanceledException)
            {
                status = WorldStateWriteStatus.Cancelled;
                error = "The local snapshot deletion was cancelled.";
            }
            catch (Exception ex)
            {
                status = WorldStateWriteStatus.Failed;
                error = "The local snapshot deletion failed.";
                _logger.LogWarning(feature: GameLogFeature.Core,
                    message: $"[WorldState] Reset: failed to delete save file: {ex.Message}");
            }

            bool persistenceArmed = PersistFsForWebGl();
            NotifyStateReset();
            if (status == WorldStateWriteStatus.Succeeded)
            {
                _logger.LogInfo(feature: GameLogFeature.Core,
                    message: "[WorldState] Reset: all world objects destroyed, local snapshot deleted.");
                if (!persistenceArmed) error = "Automatic persistence is not armed.";
            }

            return new WorldStateWriteResult(status: status, persistenceArmed: persistenceArmed, error: error);
        }

        private void NotifyStateReset()
        {
            Action handlers = StateReset;
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action)handler).Invoke();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(feature: GameLogFeature.Core,
                        message: $"[WorldState] Reset observer failed: {ex.Message}");
                }
        }

        private static void RestoreTransforms(ObjectData[] snapshotObjects, Dictionary<string, GameObject> idToGo)
        {
            List<ObjectData> ordered = new(capacity: snapshotObjects.Length);
            Dictionary<string, int> depths = new(capacity: snapshotObjects.Length);
            foreach (ObjectData obj in snapshotObjects)
            {
                if (!idToGo.TryGetValue(key: obj.id, value: out GameObject go)) continue;

                int depth = 0;
                for (Transform parent = go.transform.parent; parent != null; parent = parent.parent) depth++;

                depths[key: obj.id] = depth;
                ordered.Add(item: obj);
            }

            ordered.Sort((left, right) => depths[key: left.id].CompareTo(value: depths[key: right.id]));
            foreach (ObjectData obj in ordered)
            {
                Transform transform = idToGo[key: obj.id].transform;
                transform.localScale = new Vector3(x: obj.sx, y: obj.sy, z: obj.sz);
                transform.SetPositionAndRotation(position: new Vector3(x: obj.px, y: obj.py, z: obj.pz),
                    rotation: Quaternion.Euler(x: obj.rx, y: obj.ry, z: obj.rz));
            }
        }

        private static void DestroyAllWorldObjects()
        {
            WorldObjectComponent[] allTags = UnityEngine.Object.FindObjectsByType<WorldObjectComponent>(
                findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);
            for (int i = 0; i < allTags.Length; i++)
                if (allTags[i] != null && allTags[i].gameObject != null)
                {
                    GameObject go = allTags[i].gameObject;
                    allTags[i].PendingDestroy = true;

                    // WHY: Object.Destroy() only takes effect at the end of the frame, but the load path
                    // spawns replacement instances (same names, possibly same parents) within the
                    // same frame. Detach, deactivate, and rename immediately so GameObject.Find()
                    // and name-based parent resolution can never bind to an instance that is merely
                    // pending destruction. DestroyImmediate() is avoided here since this method also
                    // runs from Reset(), which may be called mid-callback where immediate destruction
                    // of components could be unsafe.
                    go.transform.SetParent(parent: null, worldPositionStays: true);
                    go.SetActive(value: false);
                    go.name += "__pending_destroy";
                    UnityEngine.Object.Destroy(obj: go);
                }
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            Application.quitting -= OnApplicationQuitting;
            CancellationTokenSource old = _autoSaveCts;
            _autoSaveCts = null;
            old?.Cancel();
            old?.Dispose();
            // WHY: a stale owner would pin this disposed manager and swallow ForgetPendingParent calls
            // meant for the next scene's manager.
            if (ReferenceEquals(objA: _pendingParentOwner, objB: this)) _pendingParentOwner = null;
        }

        /// <summary>
        /// One property block reused by every object of a <see cref="Save"/> pass.
        /// <para>
        /// WHY: <see cref="ReadColor"/> allocated a fresh <see cref="MaterialPropertyBlock"/> - a
        /// native-backed object - for EVERY tracked object on EVERY auto-save (once a minute, plus every
        /// quit and every explicit save). One scratch block, cleared before each read, costs nothing per
        /// object; the read itself is unchanged.
        /// </para>
        /// </summary>
        private MaterialPropertyBlock _colorScratch;

        /// <summary>
        /// Reads the per-renderer <c>_Color</c> / <c>_BaseColor</c> override of <paramref name="go"/>
        /// into <paramref name="scratch"/>, or <see cref="NoColor"/> when there is no renderer or no
        /// override. Allocation-free: the caller owns the scratch block.
        /// </summary>
        internal static Color ReadColor(GameObject go, MaterialPropertyBlock scratch)
        {
            Renderer renderer = go.GetComponent<Renderer>();
            if (renderer == null) return NoColor;

            // WHY Clear: GetPropertyBlock fills the block from the renderer; clearing first makes the
            // reused block indistinguishable from the fresh one the previous shape allocated per call.
            scratch.Clear();
            renderer.GetPropertyBlock(properties: scratch);
            if (scratch.HasColor(name: "_Color")) return scratch.GetColor(name: "_Color");

            if (scratch.HasColor(name: "_BaseColor")) return scratch.GetColor(name: "_BaseColor");

            return NoColor;
        }

        private static void ApplyColor(GameObject go, Color color)
        {
            if (go == null || color.r < 0f) return;

            Renderer[] renderers = go.GetComponents<Renderer>();
            if (renderers.Length == 0) return;

            MaterialPropertyBlock mpb = new();
            foreach (Renderer renderer in renderers)
            {
                renderer.GetPropertyBlock(properties: mpb);
                mpb.SetColor(name: "_Color", value: color);
                mpb.SetColor(name: "_BaseColor", value: color);
                renderer.SetPropertyBlock(properties: mpb);
            }
        }

        private void OnApplicationQuitting()
        {
            SaveWithResult(createEmptySnapshot: false);
        }

        private GameObject SpawnFromSnapshot(ObjectData obj, bool hasColor = false)
        {
            Vector3 pos = new(x: obj.px, y: obj.py, z: obj.pz);
            Quaternion rot = Quaternion.Euler(x: obj.rx, y: obj.ry, z: obj.rz);
            Vector3 scale = new(x: obj.sx, y: obj.sy, z: obj.sz);

            string key = obj.prefabKey;
            GameObject go = null;

            if (_prefabRegistry != null && _prefabRegistry.TryResolve(keyOrName: key, prefab: out GameObject prefab) &&
                prefab != null)
            {
                go = UnityEngine.Object.Instantiate(original: prefab, position: pos, rotation: rot);
            }
            else if (_allowPrimitives && CoreAiPrimitiveFactory.IsPrimitiveKey(key: key))
            {
                go = CoreAiPrimitiveFactory.Create(key: key);
                if (go != null)
                {
                    go.transform.position = pos;
                    go.transform.rotation = rot;
                }
            }

            if (go == null) return null;

            go.name = obj.name;
            go.transform.localScale = scale;
            go.SetActive(value: obj.active);

            WorldObjectComponent tag = go.AddComponent<WorldObjectComponent>();
            tag.persistentId = obj.id;
            tag.prefabKey = obj.prefabKey;

            if (hasColor && obj.cr >= 0f)
                ApplyColor(go: go, color: new Color(r: obj.cr, g: obj.cg, b: obj.cb, a: obj.ca));

            return go;
        }
    }
}
