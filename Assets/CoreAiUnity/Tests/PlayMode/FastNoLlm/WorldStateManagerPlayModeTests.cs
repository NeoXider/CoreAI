using System.Collections;
using System.Collections.Generic;
using System.IO;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Exercises WorldStateManager save/load/reset, including the optional-colour semantics:
    /// only objects with an explicit MaterialPropertyBlock colour persist it; prefabs and primitives
    /// without one reload with their original material.
    /// </summary>
    public sealed class WorldStateManagerPlayModeTests
    {
        private string _saveFilePath;
        private string _ownedRoot;
        private string _ownedDirectoryName;
        private readonly List<WorldStateManager> _managers = new();

        private sealed class StubPrefabRegistry : ICoreAiPrefabRegistry
        {
            private readonly GameObject _prefab;
            private readonly string _key;

            public StubPrefabRegistry(GameObject prefab, string key)
            {
                _prefab = prefab;
                _key = key;
            }

            public bool TryResolve(string keyOrName, out GameObject prefab)
            {
                if (string.Equals(a: keyOrName, b: _key, comparisonType: System.StringComparison.Ordinal))
                {
                    prefab = _prefab;
                    return true;
                }

                prefab = null;
                return false;
            }
        }

        [System.Serializable]
        private sealed class SavedObjectData
        {
            public string name;
            public string parent;
        }

        [System.Serializable]
        private sealed class SavedWorldData
        {
            public SavedObjectData[] objects;
        }

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _ownedRoot = null;
            _ownedDirectoryName = "CoreAI-world-playmode-" + System.Guid.NewGuid().ToString(format: "N");
            string directory =
                Path.GetFullPath(path: Path.Combine(path1: Path.GetTempPath(), path2: _ownedDirectoryName));
            Assert.IsFalse(condition: Directory.Exists(path: directory),
                message: "The owned test directory must not already exist.");
            Directory.CreateDirectory(path: directory);
            _ownedRoot = directory;
            _saveFilePath = Path.Combine(path1: _ownedRoot, path2: "world_state.json");

            DestroyAllWorldObjects();
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            DestroyAllWorldObjects();
            foreach (WorldStateManager manager in _managers) manager.Dispose();
            _managers.Clear();

            if (!string.IsNullOrEmpty(value: _ownedRoot) && Directory.Exists(path: _ownedRoot))
            {
                Assert.AreEqual(
                    expected: Path.GetFullPath(
                        path: Path.Combine(path1: Path.GetTempPath(), path2: _ownedDirectoryName)), actual: _ownedRoot,
                    message: "Cleanup may remove only this test's GUID-owned temporary directory.");
                Assert.IsFalse(condition: (File.GetAttributes(path: _ownedRoot) & FileAttributes.ReparsePoint) != 0,
                    message: "Cleanup refuses a redirected temporary directory.");
                Directory.Delete(path: _ownedRoot, recursive: true);
            }

            _ownedRoot = null;

            yield return null;
        }

        private WorldStateManager CreateManager(ICoreAiPrefabRegistry prefabRegistry = null)
        {
            WorldStateManager manager = new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: prefabRegistry,
                allowPrimitives: true, saveFilePath: _saveFilePath);
            _managers.Add(item: manager);
            return manager;
        }

        private static void DestroyAllWorldObjects()
        {
            WorldObjectComponent[] tags =
                Object.FindObjectsByType<WorldObjectComponent>(
                    findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);
            foreach (WorldObjectComponent t in tags)
                if (t != null && t.gameObject != null)
                    Object.DestroyImmediate(obj: t.gameObject);
        }

        private static WorldObjectComponent Tag(GameObject go, string key)
        {
            WorldObjectComponent tag = go.AddComponent<WorldObjectComponent>();
            tag.persistentId = System.Guid.NewGuid().ToString();
            tag.prefabKey = key;
            return tag;
        }

        private static void SetColor(GameObject go, Color color)
        {
            MaterialPropertyBlock mpb = new();
            Renderer r = go.GetComponent<Renderer>();
            r.GetPropertyBlock(properties: mpb);
            mpb.SetColor(name: "_Color", value: color);
            r.SetPropertyBlock(properties: mpb);
        }

        private string SavedParentFor(string objectName)
        {
            SavedWorldData data = JsonUtility.FromJson<SavedWorldData>(json: File.ReadAllText(path: _saveFilePath));
            foreach (SavedObjectData obj in data.objects)
                if (obj.name == objectName)
                    return obj.parent;

            Assert.Fail(message: $"Saved object '{objectName}' was not found.");
            return null;
        }

        private static void ExecuteParent(CoreAiWorldCommandExecutor executor, string childName, string parentName)
        {
            string json =
                JsonUtility.ToJson(
                    obj: CoreAiWorldCommandEnvelope.Parent(childName: childName, parentName: parentName));
            Assert.IsTrue(condition: executor.TryExecute(cmd: new ApplyAiGameCommand
            {
                CommandTypeId = AiGameCommandTypeIds.WorldCommand,
                JsonPayload = json,
                SourceTaskHint = "pending_parent_test"
            }));
        }

        // GameObject.Find() skips inactive objects, so tests covering F-04A need to search
        // via the tracked component instead.
        private static GameObject FindInactiveByName(string name)
        {
            WorldObjectComponent[] tags = Object.FindObjectsByType<WorldObjectComponent>(
                findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);
            foreach (WorldObjectComponent t in tags)
                if (t != null && t.gameObject != null && t.gameObject.name == name)
                    return t.gameObject;

            return null;
        }

        [UnityTest]
        public IEnumerator SaveLoad_ScaledHierarchyWithReversedRows_PreservesPoseAcrossTwoRoundTrips()
        {
            string[] names = { "ScaleRoot", "ScaleChild", "ScaleGrandchild" };
            GameObject[] objects = new GameObject[3];
            Vector3[] localScales =
            {
                new(x: 2f, y: 3f, z: 4f), new(x: 1.25f, y: 0.75f, z: 2f), new(x: 0.5f, y: 1.5f, z: 0.8f)
            };
            Vector3[] positions = new Vector3[3];
            Quaternion[] rotations = new Quaternion[3];
            for (int i = 0; i < objects.Length; i++)
            {
                objects[i] = CoreAiPrimitiveFactory.Create(key: "cube");
                objects[i].name = names[i];
                Tag(go: objects[i], key: "cube");
                if (i > 0) objects[i].transform.SetParent(parent: objects[i - 1].transform, worldPositionStays: false);

                objects[i].transform.localPosition = new Vector3(x: i + 1f, y: 0.5f * i, z: -i);
                objects[i].transform.localRotation = Quaternion.Euler(x: 13f * i, y: 22f + i * 7f, z: 9f * i);
                objects[i].transform.localScale = localScales[i];
                positions[i] = objects[i].transform.position;
                rotations[i] = objects[i].transform.rotation;
            }

            WorldStateManager manager = CreateManager();
            try
            {
                for (int round = 0; round < 2; round++)
                {
                    Assert.IsTrue(condition: manager.SaveWithResult().LocalOperationSucceeded);
                    Newtonsoft.Json.Linq.JObject snapshot =
                        Newtonsoft.Json.Linq.JObject.Parse(json: File.ReadAllText(path: _saveFilePath));
                    Newtonsoft.Json.Linq.JArray rows = (Newtonsoft.Json.Linq.JArray)snapshot[propertyName: "objects"];
                    Newtonsoft.Json.Linq.JArray reversed = new();
                    for (int i = rows.Count - 1; i >= 0; i--) reversed.Add(item: rows[index: i].DeepClone());

                    snapshot[propertyName: "objects"] = reversed;
                    File.WriteAllText(path: _saveFilePath, contents: snapshot.ToString());
                    Assert.IsTrue(condition: manager.TryLoad());
                    yield return null;

                    for (int i = 0; i < names.Length; i++)
                    {
                        GameObject loaded = GameObject.Find(name: names[i]);
                        Assert.IsNotNull(anObject: loaded);
                        Assert.That(actual: Vector3.Distance(a: localScales[i], b: loaded.transform.localScale),
                            expression: Is.LessThan(expected: 0.0001f));
                        Assert.That(actual: Vector3.Distance(a: positions[i], b: loaded.transform.position),
                            expression: Is.LessThan(expected: 0.0001f));
                        Assert.That(actual: Quaternion.Angle(a: rotations[i], b: loaded.transform.rotation),
                            expression: Is.LessThan(expected: 0.01f));
                        Assert.AreEqual(expected: i == 0 ? null : names[i - 1], actual: loaded.transform.parent?.name);
                    }
                }
            }
            finally
            {
                manager.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator Save_ThenLoad_RestoresTransformsAndExplicitColors()
        {
            // Coloured primitive.
            GameObject cube = CoreAiPrimitiveFactory.Create(key: "cube");
            cube.name = "ColorCube";
            cube.transform.position = new Vector3(x: 1, y: 2, z: 3);
            cube.transform.localScale = new Vector3(x: 2, y: 2, z: 2);
            Tag(go: cube, key: "cube");
            SetColor(go: cube, color: Color.red);

            // Plain primitive — no explicit colour, must keep default material on reload.
            GameObject sphere = CoreAiPrimitiveFactory.Create(key: "sphere");
            sphere.name = "PlainSphere";
            sphere.transform.position = new Vector3(x: -1, y: 0.5f, z: 4);
            Tag(go: sphere, key: "sphere");

            WorldStateManager manager = CreateManager();
            manager.Save();
            Assert.IsTrue(condition: File.Exists(path: _saveFilePath),
                message: "Save should write the world_state.json file.");

            Object.DestroyImmediate(obj: cube);
            Object.DestroyImmediate(obj: sphere);
            yield return null;

            Assert.IsTrue(condition: manager.TryLoad(), message: "TryLoad should succeed.");
            yield return null;

            GameObject loadedCube = GameObject.Find(name: "ColorCube");
            GameObject loadedSphere = GameObject.Find(name: "PlainSphere");
            Assert.IsNotNull(anObject: loadedCube);
            Assert.IsNotNull(anObject: loadedSphere);

            Assert.AreEqual(expected: new Vector3(x: 1, y: 2, z: 3), actual: loadedCube.transform.position);
            Assert.AreEqual(expected: new Vector3(x: 2, y: 2, z: 2), actual: loadedCube.transform.localScale);

            MaterialPropertyBlock mpb = new();
            loadedCube.GetComponent<Renderer>().GetPropertyBlock(properties: mpb);
            Assert.IsTrue(condition: mpb.HasColor(name: "_Color"),
                message: "Explicit colour should be restored via MPB.");
            Assert.AreEqual(expected: Color.red, actual: mpb.GetColor(name: "_Color"));

            MaterialPropertyBlock sphereMpb = new();
            loadedSphere.GetComponent<Renderer>().GetPropertyBlock(properties: sphereMpb);
            Assert.IsFalse(condition: sphereMpb.HasColor(name: "_Color"),
                message: "Plain primitive should NOT get an MPB colour override on reload.");
        }

        [UnityTest]
        public IEnumerator Save_ThenLoad_PrefabKeepsOriginalMaterialWithoutColorOverride()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab, message: "Demo enemy.basic prefab should exist.");

            GameObject enemy = Object.Instantiate(original: prefab, position: new Vector3(x: 5, y: 0.5f, z: 0),
                rotation: Quaternion.identity);
            enemy.name = "TestEnemy";
            Tag(go: enemy, key: "enemy.basic");
            // Intentionally no SetColor — prefab material must be preserved.

            WorldStateManager manager =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: prefab, key: "enemy.basic"));
            manager.Save();
            Object.DestroyImmediate(obj: enemy);
            yield return null;

            Assert.IsTrue(condition: manager.TryLoad(), message: "Prefab should reload from the registry.");
            yield return null;

            GameObject loaded = GameObject.Find(name: "TestEnemy");
            Assert.IsNotNull(anObject: loaded, message: "Prefab instance should be re-created.");
            Assert.AreEqual(expected: "enemy.basic", actual: loaded.GetComponent<WorldObjectComponent>().prefabKey);

            MaterialPropertyBlock mpb = new();
            loaded.GetComponent<Renderer>().GetPropertyBlock(properties: mpb);
            Assert.IsFalse(condition: mpb.HasColor(name: "_Color"),
                message: "Prefab without explicit colour must not receive an MPB override.");
        }

        [UnityTest]
        public IEnumerator Save_ThenLoad_RestoresParentByIdWhenNamesAreAmbiguous()
        {
            // Untracked decoy sharing the real parent's name — GameObject.Find() could resolve to
            // either of the two, so parenting must never rely on name when the parent is tracked.
            GameObject decoy = new(name: "SharedParentName");

            try
            {
                GameObject parentGo = CoreAiPrimitiveFactory.Create(key: "cube");
                parentGo.name = "SharedParentName";
                Tag(go: parentGo, key: "cube");

                GameObject childGo = CoreAiPrimitiveFactory.Create(key: "sphere");
                childGo.name = "ChildSphere";
                Tag(go: childGo, key: "sphere");
                childGo.transform.SetParent(parent: parentGo.transform, worldPositionStays: true);

                WorldStateManager manager = CreateManager();
                manager.Save();

                Object.DestroyImmediate(obj: childGo);
                Object.DestroyImmediate(obj: parentGo);
                yield return null;

                Assert.IsTrue(condition: manager.TryLoad(), message: "TryLoad should succeed.");
                yield return null;

                GameObject loadedChild = GameObject.Find(name: "ChildSphere");
                Assert.IsNotNull(anObject: loadedChild, message: "Child should be re-created.");
                Assert.IsNotNull(anObject: loadedChild.transform.parent,
                    message: "Child should have a parent after load.");
                Assert.IsNotNull(anObject: loadedChild.transform.parent.GetComponent<WorldObjectComponent>(),
                    message: "Child must be re-parented to the tracked world object resolved by persistentId, " +
                             "not the untracked decoy sharing its name.");
                Assert.AreNotEqual(expected: decoy.transform, actual: loadedChild.transform.parent,
                    message: "Parent resolution must not fall back to the untracked decoy with the same name.");
            }
            finally
            {
                Object.DestroyImmediate(obj: decoy);
            }
        }

        [UnityTest]
        public IEnumerator Save_EmptyWorld_RoundTrip_LoadsZeroObjects()
        {
            GameObject cube = CoreAiPrimitiveFactory.Create(key: "cube");
            cube.name = "TempCube";
            Tag(go: cube, key: "cube");

            WorldStateManager manager = CreateManager();
            manager.Save();
            Assert.IsTrue(condition: File.Exists(path: _saveFilePath));

            Object.DestroyImmediate(obj: cube);
            yield return null;

            // Save again with zero tracked objects — the stale snapshot (still listing "TempCube")
            // must be overwritten with a valid empty snapshot, not left untouched.
            manager.Save();
            yield return null;

            Assert.IsTrue(condition: manager.TryLoad(),
                message: "TryLoad of an empty snapshot should still succeed (clean slate).");
            yield return null;

            Assert.IsNull(anObject: GameObject.Find(name: "TempCube"),
                message: "Deleted object must not reappear after loading the empty snapshot.");
            int count = Object.FindObjectsByType<WorldObjectComponent>(sortMode: FindObjectsSortMode.None).Length;
            Assert.AreEqual(expected: 0, actual: count,
                message: "World should contain zero tracked objects after loading an empty snapshot.");
        }

        [UnityTest]
        public IEnumerator Save_MissingPrefab_RetainsObjectUntilPrefabReturns()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab, message: "Demo enemy.basic prefab should exist.");

            GameObject enemy = Object.Instantiate(original: prefab, position: new Vector3(x: 2, y: 0, z: 0),
                rotation: Quaternion.identity);
            enemy.name = "RetainedEnemy";
            Tag(go: enemy, key: "enemy.basic");

            StubPrefabRegistry withPrefab = new(prefab: prefab, key: "enemy.basic");
            WorldStateManager manager = CreateManager(prefabRegistry: withPrefab);
            manager.Save();
            Object.DestroyImmediate(obj: enemy);
            yield return null;

            // Simulate the prefab becoming unavailable (registry never resolves it) — load must
            // fail to spawn it but retain it in memory instead of dropping it.
            WorldStateManager managerNoPrefab =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerNoPrefab.TryLoad(),
                message: "TryLoad should still succeed even if a prefab is unresolved.");
            yield return null;

            Assert.IsNull(anObject: GameObject.Find(name: "RetainedEnemy"),
                message: "Object should not spawn while its prefab is unresolved.");

            // Save while the prefab is still missing — the retained entry must survive in the file.
            managerNoPrefab.Save();
            yield return null;

            // Prefab becomes available again; loading should now restore the retained object.
            WorldStateManager managerPrefabRestored = CreateManager(prefabRegistry: withPrefab);
            Assert.IsTrue(condition: managerPrefabRestored.TryLoad(),
                message: "TryLoad should succeed once the prefab is available again.");
            yield return null;

            GameObject restored = GameObject.Find(name: "RetainedEnemy");
            Assert.IsNotNull(anObject: restored,
                message: "Object retained through the missing-prefab window must be restored once the prefab returns.");
        }

        [UnityTest]
        public IEnumerator Save_ChildOfUnresolvedParent_KeepsParentLinkUntilPrefabReturns()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab, message: "Demo enemy.basic prefab should exist.");

            GameObject parentGo = Object.Instantiate(original: prefab, position: new Vector3(x: 1, y: 0, z: 0),
                rotation: Quaternion.identity);
            parentGo.name = "LinkParent";
            WorldObjectComponent parentTag = Tag(go: parentGo, key: "enemy.basic");
            string parentId = parentTag.persistentId;

            GameObject childGo = CoreAiPrimitiveFactory.Create(key: "cube");
            childGo.name = "LinkChild";
            Tag(go: childGo, key: "cube");
            childGo.transform.SetParent(parent: parentGo.transform, worldPositionStays: true);

            StubPrefabRegistry withPrefab = new(prefab: prefab, key: "enemy.basic");
            WorldStateManager manager = CreateManager(prefabRegistry: withPrefab);
            manager.Save();
            Object.DestroyImmediate(obj: childGo);
            Object.DestroyImmediate(obj: parentGo);
            yield return null;

            // WHY: With the parent's prefab unresolvable the child (a primitive) still spawns, but at
            // the scene root — exactly the state a periodic auto-save would then snapshot.
            WorldStateManager managerNoPrefab =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerNoPrefab.TryLoad(),
                message: "TryLoad should succeed with the parent unresolved.");
            yield return null;

            GameObject orphan = GameObject.Find(name: "LinkChild");
            Assert.IsNotNull(anObject: orphan, message: "Child should spawn even while its parent is unresolved.");
            Assert.IsNull(anObject: orphan.transform.parent,
                message: "Child sits at the scene root while the parent is unresolved.");

            GameObject transientCarrier = new(name: "TransientCarrier");
            orphan.transform.SetParent(parent: transientCarrier.transform, worldPositionStays: true);
            managerNoPrefab.Save();
            yield return null;
            Assert.AreEqual(expected: "TransientCarrier", actual: SavedParentFor(objectName: "LinkChild"),
                message: "A transient live parent keeps the existing save representation for that save.");

            orphan.transform.SetParent(parent: null, worldPositionStays: true);
            Object.DestroyImmediate(obj: transientCarrier);

            // WHY: This Save() is the regression trigger — before the fix it wrote parent="" from the
            // live root transform and orphaned the child forever.
            managerNoPrefab.Save();
            yield return null;

            string json = File.ReadAllText(path: _saveFilePath);
            StringAssert.Contains(expected: $"\"parent\": \"{parentId}\"", actual: json,
                message: "A save taken while the parent is unresolved must keep the child's intended parent id.");

            WorldStateManager managerRestored = CreateManager(prefabRegistry: withPrefab);
            Assert.IsTrue(condition: managerRestored.TryLoad(),
                message: "TryLoad should succeed once the parent prefab returns.");
            yield return null;

            GameObject restoredChild = GameObject.Find(name: "LinkChild");
            Assert.IsNotNull(anObject: restoredChild,
                message: "Child must be restored after the parent prefab returns.");
            Assert.IsNotNull(anObject: restoredChild.transform.parent,
                message: "Child must be reattached once the parent's prefab resolves again.");
            WorldObjectComponent restoredParentTag =
                restoredChild.transform.parent.GetComponent<WorldObjectComponent>();
            Assert.IsNotNull(anObject: restoredParentTag, message: "Restored parent must be the tracked world object.");
            Assert.AreEqual(expected: parentId, actual: restoredParentTag.persistentId,
                message: "Child must be reattached to its original parent, not orphaned by the interim save.");
        }

        [UnityTest]
        public IEnumerator ExplicitDetach_ClearsPendingParentAndDoesNotReattachWhenPrefabReturns()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab);

            GameObject parentGo = Object.Instantiate(original: prefab);
            parentGo.name = "DetachParent";
            Tag(go: parentGo, key: "enemy.basic");
            GameObject childGo = CoreAiPrimitiveFactory.Create(key: "cube");
            childGo.name = "DetachChild";
            Tag(go: childGo, key: "cube");
            childGo.transform.SetParent(parent: parentGo.transform, worldPositionStays: true);

            StubPrefabRegistry withPrefab = new(prefab: prefab, key: "enemy.basic");
            WorldStateManager manager = CreateManager(prefabRegistry: withPrefab);
            manager.Save();
            Object.DestroyImmediate(obj: childGo);
            Object.DestroyImmediate(obj: parentGo);
            yield return null;

            WorldStateManager managerNoPrefab =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerNoPrefab.TryLoad());
            yield return null;

            CoreAiWorldCommandExecutor executor = new(logger: GameLoggerUnscopedFallback.Instance);
            ExecuteParent(executor: executor, childName: "DetachChild", parentName: "none");
            managerNoPrefab.Save();
            yield return null;
            Assert.AreEqual(expected: "", actual: SavedParentFor(objectName: "DetachChild"));

            WorldStateManager managerRestored = CreateManager(prefabRegistry: withPrefab);
            Assert.IsTrue(condition: managerRestored.TryLoad());
            yield return null;
            Assert.IsNull(anObject: GameObject.Find(name: "DetachChild").transform.parent,
                message: "An explicitly detached child must remain at the root after the prefab returns.");
        }

        [UnityTest]
        public IEnumerator TryLoad_ParseFailure_ClearsPendingParentBeforeEarlyReturn()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab);

            GameObject parentGo = Object.Instantiate(original: prefab);
            parentGo.name = "ParseParent";
            Tag(go: parentGo, key: "enemy.basic");
            GameObject childGo = CoreAiPrimitiveFactory.Create(key: "cube");
            childGo.name = "ParseChild";
            Tag(go: childGo, key: "cube");
            childGo.transform.SetParent(parent: parentGo.transform, worldPositionStays: true);

            WorldStateManager manager =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: prefab, key: "enemy.basic"));
            manager.Save();
            Object.DestroyImmediate(obj: childGo);
            Object.DestroyImmediate(obj: parentGo);
            yield return null;

            WorldStateManager managerB =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerB.TryLoad());
            yield return null;

            WorldStateManager managerA =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerA.TryLoad());
            yield return null;
            File.WriteAllText(path: _saveFilePath, contents: "not-json");
            Assert.IsFalse(condition: managerB.TryLoad());

            managerB.Save();
            yield return null;
            Assert.AreEqual(expected: "", actual: SavedParentFor(objectName: "ParseChild"),
                message: "A failed load must clear the failing manager's previous pending-parent link.");

            CoreAiWorldCommandExecutor executor = new(logger: GameLoggerUnscopedFallback.Instance);
            ExecuteParent(executor: executor, childName: "ParseChild", parentName: "none");
            managerA.Save();
            yield return null;
            Assert.AreEqual(expected: "", actual: SavedParentFor(objectName: "ParseChild"),
                message: "A failed load must leave pending-parent ownership with the last successful manager.");
        }

        [UnityTest]
        public IEnumerator TryLoad_DisposedManager_DoesNotRedirectForgetPendingParent()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab);

            GameObject parentGo = Object.Instantiate(original: prefab);
            parentGo.name = "DisposedOwnerParent";
            Tag(go: parentGo, key: "enemy.basic");
            GameObject childGo = CoreAiPrimitiveFactory.Create(key: "cube");
            childGo.name = "DisposedOwnerChild";
            Tag(go: childGo, key: "cube");
            childGo.transform.SetParent(parent: parentGo.transform, worldPositionStays: true);

            WorldStateManager snapshotManager =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: prefab, key: "enemy.basic"));
            snapshotManager.Save();
            Object.DestroyImmediate(obj: childGo);
            Object.DestroyImmediate(obj: parentGo);
            yield return null;

            WorldStateManager managerA =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerA.TryLoad());
            yield return null;

            WorldStateManager managerB = CreateManager();
            managerB.Dispose();
            Assert.IsFalse(condition: managerB.TryLoad());

            CoreAiWorldCommandExecutor executor = new(logger: GameLoggerUnscopedFallback.Instance);
            ExecuteParent(executor: executor, childName: "DisposedOwnerChild", parentName: "none");
            managerA.Save();
            yield return null;
            Assert.AreEqual(expected: "", actual: SavedParentFor(objectName: "DisposedOwnerChild"),
                message: "TryLoad on a disposed manager must not steal pending-parent ownership.");
        }

        [UnityTest]
        public IEnumerator Reset_DeletesSaveFileAndDestroysObjects()
        {
            GameObject cube = CoreAiPrimitiveFactory.Create(key: "cube");
            cube.name = "ResetCube";
            Tag(go: cube, key: "cube");

            WorldStateManager manager = CreateManager();
            manager.Save();
            Assert.IsTrue(condition: File.Exists(path: _saveFilePath));

            manager.Reset();
            yield return null;
            Assert.IsFalse(condition: File.Exists(path: _saveFilePath), message: "Reset must delete the save file.");
            Assert.IsNull(anObject: GameObject.Find(name: "ResetCube"), message: "Reset must destroy tracked objects.");
            Assert.IsFalse(condition: manager.HasSavedState);

            yield return null;
        }

        [UnityTest]
        public IEnumerator Save_ThenLoad_PreservesInactiveObjectAcrossMultipleRoundTrips()
        {
            GameObject cube = CoreAiPrimitiveFactory.Create(key: "cube");
            cube.name = "InactiveCube";
            Tag(go: cube, key: "cube");
            cube.SetActive(value: false);

            WorldStateManager manager = CreateManager();
            manager.Save();
            Object.DestroyImmediate(obj: cube);
            yield return null;

            Assert.IsTrue(condition: manager.TryLoad(), message: "TryLoad should succeed.");
            yield return null;

            GameObject loaded = FindInactiveByName(name: "InactiveCube");
            Assert.IsNotNull(anObject: loaded, message: "Inactive object must be restored by load.");
            Assert.IsFalse(condition: loaded.activeSelf,
                message: "Restored object must keep its saved inactive state.");

            // F-04A: an inactive object must not be dropped by a subsequent Save().
            manager.Save();
            yield return null;

            Assert.IsTrue(condition: manager.TryLoad(), message: "Second TryLoad should succeed.");
            yield return null;

            GameObject loadedAgain = FindInactiveByName(name: "InactiveCube");
            Assert.IsNotNull(anObject: loadedAgain,
                message: "Inactive object must still be present after a second save/load round-trip.");
            Assert.IsFalse(condition: loadedAgain.activeSelf,
                message: "Object must remain inactive after the second round-trip.");
        }

        [UnityTest]
        public IEnumerator Load_CleanSlate_DestroysPreExistingInactiveTrackedObject()
        {
            GameObject cube = CoreAiPrimitiveFactory.Create(key: "cube");
            cube.name = "SnapshotCube";
            WorldObjectComponent cubeTag = Tag(go: cube, key: "cube");
            string sharedId = cubeTag.persistentId;

            WorldStateManager manager = CreateManager();
            manager.Save();
            Object.DestroyImmediate(obj: cube);
            yield return null;

            // Simulate a stale INACTIVE tracked object left behind in the scene, sharing the
            // snapshot's persistentId (e.g. a survivor of a previously buggy load). Clean-slate
            // must destroy it too, not just active objects, or the reloaded scene ends up with a
            // duplicate persistentId.
            GameObject stale = CoreAiPrimitiveFactory.Create(key: "cube");
            stale.name = "StaleLeftover";
            WorldObjectComponent staleTag = stale.AddComponent<WorldObjectComponent>();
            staleTag.persistentId = sharedId;
            staleTag.prefabKey = "cube";
            stale.SetActive(value: false);
            yield return null;

            Assert.IsTrue(condition: manager.TryLoad(), message: "TryLoad should succeed.");
            yield return null;

            WorldObjectComponent[] afterLoad = Object.FindObjectsByType<WorldObjectComponent>(
                findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);
            int matching = 0;
            foreach (WorldObjectComponent t in afterLoad)
                if (t != null && t.persistentId == sharedId)
                    matching++;

            Assert.AreEqual(expected: 1, actual: matching,
                message: "Clean-slate load must destroy the stale inactive object, leaving exactly one " +
                         "object with the shared persistentId.");
        }

        [UnityTest]
        public IEnumerator ResetRemovesLiveNativeObjectsBeforeAnySnapshotExists()
        {
            WorldStateManager manager = CreateManager(prefabRegistry: null);
            GameObject native = new(name: "Native object without snapshot");
            GameObject unrelated = new(name: "Untracked");
            try
            {
                Tag(go: native, key: "cube");
                Assert.IsFalse(condition: manager.HasSavedState);
                Assert.IsTrue(condition: manager.HasLiveObjects);
                manager.Reset();
                Assert.IsFalse(condition: manager.HasLiveObjects);
                yield return null;
                Assert.IsTrue(condition: native == null);
                Assert.IsTrue(condition: unrelated != null);
                Assert.IsFalse(condition: File.Exists(path: _saveFilePath));
            }
            finally
            {
                if (native != null) Object.DestroyImmediate(obj: native);
                Object.DestroyImmediate(obj: unrelated);
            }
        }

        [UnityTest]
        public IEnumerator Reset_ClearsUnresolvedObjects_SoTheyDoNotReturnAfterReSave()
        {
            GameObject prefab = LoadEditorPrefab(
                assetPath: "Assets/CoreAI.Demos/Shared/EnemyBasic.prefab");
            Assert.IsNotNull(anObject: prefab, message: "Demo enemy.basic prefab should exist.");

            GameObject enemy = Object.Instantiate(original: prefab, position: new Vector3(x: 3, y: 0, z: 0),
                rotation: Quaternion.identity);
            enemy.name = "UnresolvedThenReset";
            Tag(go: enemy, key: "enemy.basic");

            StubPrefabRegistry withPrefab = new(prefab: prefab, key: "enemy.basic");
            WorldStateManager manager = CreateManager(prefabRegistry: withPrefab);
            manager.Save();
            Object.DestroyImmediate(obj: enemy);
            yield return null;

            // Load while the prefab is unavailable — the object is retained in memory as unresolved.
            WorldStateManager managerNoPrefab =
                CreateManager(prefabRegistry: new StubPrefabRegistry(prefab: null, key: "no-such-key"));
            Assert.IsTrue(condition: managerNoPrefab.TryLoad(),
                message: "TryLoad should succeed even with an unresolved prefab.");
            yield return null;
            Assert.IsNull(anObject: GameObject.Find(name: "UnresolvedThenReset"),
                message: "Object should not spawn while its prefab is unresolved.");

            // F-04B: Reset must be truly final — it must discard the retained-unresolved list, not
            // just delete the save file.
            managerNoPrefab.Reset();
            yield return null;

            managerNoPrefab.Save();
            yield return null;

            // Prefab becomes available again — the object must NOT resurrect since Reset discarded it.
            WorldStateManager managerPrefabRestored = CreateManager(prefabRegistry: withPrefab);
            Assert.IsTrue(condition: managerPrefabRestored.TryLoad(),
                message: "TryLoad should succeed after reset+re-save.");
            yield return null;

            Assert.IsNull(anObject: GameObject.Find(name: "UnresolvedThenReset"),
                message: "Object discarded by Reset must not come back after the prefab becomes available again.");
        }

        /// <summary>A demo prefab by asset path; the tests that need one are ignored outside the editor.</summary>
        private static GameObject LoadEditorPrefab(string assetPath)
        {
#if UNITY_EDITOR
            return UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(assetPath: assetPath);
#else
            // WHY: a player test build has no AssetDatabase; an unguarded call stopped this assembly from
            // compiling for any player (`-testPlatform WebGL`), not just these tests from running.
            Assert.Ignore(message: "needs UnityEditor.AssetDatabase to load " + assetPath);
            return null;
#endif
        }
    }
}
