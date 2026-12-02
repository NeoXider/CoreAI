#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Editor window that assembles a "model castle comparison" scene from the castle prefabs the
    /// game-creation benchmark exports to <c>Assets/Benchmark/&lt;model&gt;/&lt;scenario&gt;.prefab</c>.
    ///
    /// Each top-level folder under <c>Assets/Benchmark</c> is one model; a folder may hold several
    /// castle prefabs (repeated runs produce numbered variants). This window groups them by model,
    /// lets the user include/exclude each model and pick which castle to use (defaulting to the newest
    /// by file write time), then lays the chosen castles out in a non-overlapping grid with a 3D text
    /// label above each one naming the model and its parsed <c>BuiltBy_..._&lt;score&gt;of100</c> score.
    /// </summary>
    public sealed class CastleComparisonWindow : EditorWindow
    {
        // Where the benchmark exports castles (see GameCreationBenchmarkHarness.SaveCastlePrefab).
        private const string BenchmarkRoot = "Assets/Benchmark";

        // Non-castle subfolder written beside each prefab; never a model on its own.
        private const string MaterialsFolder = "Materials";

        // Root object that owns everything this window spawns, so a rebuild can wipe it cleanly.
        private const string ComparisonRootName = "CastleComparison";

        // Parses the self-identifying child the harness adds: "BuiltBy_<model>__<score>of100".
        private static readonly Regex BuiltByPattern =
            new(pattern: @"^BuiltBy_(?<model>.+)__(?<score>\d+)of100$", options: RegexOptions.Compiled);

        private readonly List<ModelEntry> _models = new();
        private Vector2 _scroll;

        // Layout tuning, surfaced in the window.
        private float _gap = 10f;
        private int _maxPerRow = 6;
        private float _labelScale = 1f;
        private bool _createNewScene = true;

        [MenuItem(itemName: "CoreAI/Benchmarks/Castle Comparison Scene...", priority = 160)]
        public static void Open()
        {
            CastleComparisonWindow window = GetWindow<CastleComparisonWindow>(title: "Castle Comparison");
            window.minSize = new Vector2(x: 420f, y: 360f);
            window.Rescan();
            window.Show();
        }

        private void OnEnable()
        {
            if (_models.Count == 0) Rescan();
        }

        private void OnGUI()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(label: "Castle Comparison Scene Builder", style: EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                message: "Builds a scene from the benchmark's exported castle prefabs (Assets/Benchmark/<model>/). " +
                         "One castle per model, each labelled with the model name and its score.",
                type: MessageType.None);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(text: "Rescan", GUILayout.Width(width: 80f))) Rescan();

                if (GUILayout.Button(text: "Select All Models")) SetAll(include: true);

                if (GUILayout.Button(text: "Clear")) SetAll(include: false);
            }

            EditorGUILayout.Space();
            DrawLayoutOptions();
            EditorGUILayout.Space();

            if (_models.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    message: $"No castle prefabs found under {BenchmarkRoot}/<model>/. Run the game-creation " +
                             "benchmark (free-build scenario) first — it exports the castles this tool consumes.",
                    type: MessageType.Warning);
                return;
            }

            DrawModelList();

            EditorGUILayout.Space();
            int selectedCount = _models.Count(m => m.Include && m.Castles.Count > 0);
            using (new EditorGUI.DisabledScope(disabled: selectedCount == 0))
            {
                if (GUILayout.Button(text: $"Build Scene ({selectedCount} model(s))", GUILayout.Height(height: 30f)))
                    BuildScene(selection: _models.Where(m => m.Include && m.Castles.Count > 0));
            }

            if (GUILayout.Button(text: "Build scene from ALL models (latest each)", GUILayout.Height(height: 24f)))
            {
                foreach (ModelEntry m in _models)
                    if (m.Castles.Count > 0)
                    {
                        m.Include = true;
                        m.SelectedIndex = 0; // Castles are pre-sorted newest-first.
                    }

                BuildScene(selection: _models.Where(m => m.Include && m.Castles.Count > 0));
            }
        }

        private void DrawLayoutOptions()
        {
            EditorGUILayout.LabelField(label: "Layout", style: EditorStyles.miniBoldLabel);
            _gap = EditorGUILayout.Slider(
                label: new GUIContent(text: "Gap (units)", tooltip: "Extra empty space between adjacent castles."),
                value: _gap, leftValue: 0f, rightValue: 60f);
            _maxPerRow = EditorGUILayout.IntSlider(
                label: new GUIContent(text: "Max per row", tooltip: "Castles per row before wrapping into a grid."),
                value: _maxPerRow, leftValue: 1, rightValue: 20);
            _labelScale = EditorGUILayout.Slider(
                label: new GUIContent(text: "Label size", tooltip: "Multiplier for the 3D model-name labels."),
                value: _labelScale, leftValue: 0.25f, rightValue: 5f);
            _createNewScene = EditorGUILayout.ToggleLeft(
                label: new GUIContent(
                    text: "Build in a fresh empty scene",
                    tooltip: "On: opens a new empty scene (prompts to save the current one). " +
                             "Off: builds into the active scene, replacing any previous CastleComparison root."),
                value: _createNewScene);
        }

        private void DrawModelList()
        {
            EditorGUILayout.LabelField(label: $"Models ({_models.Count})", style: EditorStyles.miniBoldLabel);
            using EditorGUILayout.ScrollViewScope scope = new(scrollPosition: _scroll);
            _scroll = scope.scrollPosition;

            foreach (ModelEntry model in _models)
                using (new EditorGUILayout.VerticalScope(style: EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        model.Include = EditorGUILayout.ToggleLeft(
                            label: model.DisplayName, value: model.Include, labelStyle: EditorStyles.boldLabel);
                    }

                    if (model.Castles.Count == 0)
                    {
                        EditorGUILayout.LabelField(label: "(no castle prefabs)", style: EditorStyles.miniLabel);
                        continue;
                    }

                    using (new EditorGUI.DisabledScope(disabled: !model.Include))
                    {
                        model.SelectedIndex = EditorGUILayout.Popup(
                            label: "Castle", selectedIndex: model.SelectedIndex, displayedOptions: model.CastleLabels);

                        CastleFile chosen = model.Castles[index: model.SelectedIndex];
                        EditorGUILayout.LabelField(
                            label: "Modified", label2: chosen.WriteTimeUtc.ToLocalTime()
                                .ToString(format: "yyyy-MM-dd HH:mm", provider: CultureInfo.InvariantCulture),
                            style: EditorStyles.miniLabel);
                    }
                }
        }

        // ------------------------------------------------------------------ scanning

        private void Rescan()
        {
            _models.Clear();

            if (!AssetDatabase.IsValidFolder(path: BenchmarkRoot))
            {
                Repaint();
                return;
            }

            // Top-level subfolders of Assets/Benchmark are the models.
            foreach (string modelFolder in AssetDatabase.GetSubFolders(path: BenchmarkRoot).OrderBy(f => f))
            {
                string modelName = Path.GetFileName(path: modelFolder);
                if (string.Equals(a: modelName, b: MaterialsFolder,
                        comparisonType: StringComparison.OrdinalIgnoreCase)) continue;

                ModelEntry entry = new()
                {
                    ModelName = modelName,
                    FolderPath = modelFolder
                };

                // Only .prefab files that live directly in the model folder (skip the Materials subfolder
                // and any nested assets). FindAssets recurses, so filter by the immediate parent folder.
                foreach (string guid in AssetDatabase.FindAssets(filter: "t:Prefab",
                             searchInFolders: new[] { modelFolder }))
                {
                    string assetPath = AssetDatabase.GUIDToAssetPath(guid: guid);
                    if (!assetPath.EndsWith(value: ".prefab", comparisonType: StringComparison.OrdinalIgnoreCase))
                        continue;

                    string parent = assetPath[..assetPath.LastIndexOf(value: '/')];
                    if (!string.Equals(a: parent, b: modelFolder,
                            comparisonType: StringComparison.OrdinalIgnoreCase)) continue;

                    DateTime writeTime;
                    try
                    {
                        writeTime = File.GetLastWriteTimeUtc(path: Path.GetFullPath(path: assetPath));
                    }
                    catch
                    {
                        writeTime = DateTime.MinValue;
                    }

                    entry.Castles.Add(item: new CastleFile
                    {
                        AssetPath = assetPath,
                        FileName = Path.GetFileName(path: assetPath),
                        WriteTimeUtc = writeTime
                    });
                }

                // Newest first, so index 0 is the default "latest" selection.
                entry.Castles.Sort((a, b) => b.WriteTimeUtc.CompareTo(value: a.WriteTimeUtc));
                entry.RebuildLabels();

                if (entry.Castles.Count > 0) _models.Add(item: entry);
            }

            Repaint();
        }

        private void SetAll(bool include)
        {
            foreach (ModelEntry model in _models) model.Include = include && model.Castles.Count > 0;

            Repaint();
        }

        // ------------------------------------------------------------------ building

        private void BuildScene(IEnumerable<ModelEntry> selection)
        {
            List<ModelEntry> chosen = selection.ToList();
            if (chosen.Count == 0) return;

            if (_createNewScene)
            {
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

                Scene scene = EditorSceneManager.NewScene(setup: NewSceneSetup.EmptyScene, mode: NewSceneMode.Single);
                CreateSceneEssentials(scene: scene);
            }

            // A single dedicated root so a rebuild wipes only what we own.
            GameObject existingRoot = GameObject.Find(name: ComparisonRootName);
            if (existingRoot != null) DestroyImmediate(obj: existingRoot);

            GameObject root = new(name: ComparisonRootName);
            Undo.RegisterCreatedObjectUndo(objectToUndo: root, name: "Build Castle Comparison");

            // 1) Instantiate every chosen castle first, then measure so the grid cell can fit the widest.
            List<Placement> placements = new();
            foreach (ModelEntry model in chosen)
            {
                CastleFile file =
                    model.Castles[index: Mathf.Clamp(value: model.SelectedIndex, min: 0, max: model.Castles.Count - 1)];
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath: file.AssetPath);
                if (prefab == null)
                {
                    Debug.LogWarning(message: $"[CastleComparison] could not load prefab: {file.AssetPath}");
                    continue;
                }

                GameObject instance =
                    PrefabUtility.InstantiatePrefab(assetComponentOrGameObject: prefab, parent: root.transform) as
                        GameObject;
                if (instance == null) continue;

                instance.name = model.ModelName;
                instance.transform.localPosition = Vector3.zero;

                placements.Add(item: new Placement
                {
                    Model = model,
                    Instance = instance,
                    Bounds = ComputeBounds(instance: instance),
                    Score = ParseScore(instance: instance)
                });
            }

            if (placements.Count == 0)
            {
                Debug.LogWarning(message: "[CastleComparison] nothing to place.");
                return;
            }

            // 2) Uniform grid sized so neither the castles NOR their (often wider) 3D name labels overlap.
            float cellWidth = placements.Max(p => p.Bounds.size.x) + _gap;
            float maxLabelScale = placements.Max(p => Mathf.Max(a: 0.15f, b: p.Bounds.size.x * 0.035f) * _labelScale);
            int longestLabel = placements.Max(p => (p.Model.DisplayName + "  00/100").Length);
            // Rough TextMesh advance ~2.3 world units per character at scale 1.0: widen the cell just enough
            // to fit the longest label so adjacent names never collide, without pushing castles far apart.
            cellWidth = Mathf.Max(a: cellWidth, b: longestLabel * maxLabelScale * 2.3f + _gap);
            float cellDepth = placements.Max(p => p.Bounds.size.z) + _gap;
            float maxHeight = placements.Max(p => p.Bounds.size.y);
            int columns = Mathf.Clamp(value: Mathf.Min(a: _maxPerRow, b: placements.Count), min: 1,
                max: placements.Count);

            Bounds overall = new(center: Vector3.zero, size: Vector3.zero);
            bool overallInit = false;

            for (int i = 0; i < placements.Count; i++)
            {
                Placement p = placements[index: i];
                int col = i % columns;
                int row = i / columns;

                // Cell centre (rows extend toward +Z, away from the front camera at -Z).
                float targetX = col * cellWidth;
                float targetZ = row * cellDepth;

                // Shift so the castle's footprint centre sits on the cell centre and it rests on y = 0.
                Vector3 delta = new(
                    x: targetX - p.Bounds.center.x,
                    y: -p.Bounds.min.y,
                    z: targetZ - p.Bounds.center.z);
                p.Instance.transform.position += delta;

                Bounds placed = p.Bounds;
                placed.center += delta;
                CreateLabel(parent: root.transform, placement: p, placedBounds: placed, maxHeight: maxHeight);

                if (!overallInit)
                {
                    overall = placed;
                    overallInit = true;
                }
                else
                {
                    overall.Encapsulate(bounds: placed);
                }
            }

            // 3) Frame the whole comparison for the user.
            FrameCamera(bounds: overall);

            // Billboard every label to actually FACE the framing camera (readable, not mirrored). A fixed
            // 180° Y-flip reverses the glyphs; LookRotation toward the camera keeps a correct right-vector.
            Camera frameCam = Camera.main;
            if (frameCam != null)
                foreach (Transform child in root.transform)
                {
                    if (!child.name.StartsWith(value: "Label_")) continue;

                    // TextMesh glyphs read correctly when the mesh's +Z points AWAY from the viewer
                    // (camera looks along the text's +Z). Pointing +Z at the camera mirrors the glyphs.
                    Vector3 awayFromCam = child.position - frameCam.transform.position;
                    if (awayFromCam.sqrMagnitude > 0.0001f)
                        child.rotation = Quaternion.LookRotation(forward: awayFromCam, upwards: Vector3.up);
                }

            Selection.activeGameObject = root;
            if (SceneView.lastActiveSceneView != null)
                SceneView.lastActiveSceneView.Frame(bounds: overall, instant: false);

            EditorSceneManager.MarkSceneDirty(scene: SceneManager.GetActiveScene());
            Debug.Log(message: $"[CastleComparison] built scene with {placements.Count} castle(s).");
        }

        private static void CreateSceneEssentials(Scene scene)
        {
            // A directional light so URP/Lit castle materials aren't rendered black.
            GameObject lightGo = new(name: "Directional Light");
            Light light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.1f;
            lightGo.transform.rotation = Quaternion.Euler(x: 50f, y: -30f, z: 0f);
            SceneManager.MoveGameObjectToScene(go: lightGo, scene: scene);

            // A camera so the scene is immediately viewable in play/game view.
            GameObject cameraGo = new(name: "Main Camera");
            cameraGo.tag = "MainCamera";
            cameraGo.AddComponent<Camera>();
            SceneManager.MoveGameObjectToScene(go: cameraGo, scene: scene);
        }

        private void FrameCamera(Bounds bounds)
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            // Pull back along -Z and up so the whole row/grid is in frame, then look at its centre.
            float radius = Mathf.Max(a: bounds.extents.magnitude, b: 1f);
            Vector3 pos = bounds.center + new Vector3(x: 0f, y: radius * 0.6f, z: -radius * 2.4f);
            cam.transform.position = pos;
            cam.transform.LookAt(worldPosition: bounds.center);
            cam.farClipPlane = Mathf.Max(a: cam.farClipPlane, b: radius * 6f);
        }

        private void CreateLabel(Transform parent, Placement placement, Bounds placedBounds, float maxHeight)
        {
            GameObject labelGo = new(name: $"Label_{placement.Model.ModelName}");
            labelGo.transform.SetParent(parent: parent, worldPositionStays: false);

            TextMesh text = labelGo.AddComponent<TextMesh>();
            text.text = placement.Score >= 0
                ? $"{placement.Model.DisplayName}\n{placement.Score}/100"
                : placement.Model.DisplayName;
            text.anchor = TextAnchor.LowerCenter;
            text.alignment = TextAlignment.Center;
            text.fontSize = 90;
            text.characterSize = 1f;
            text.color = Color.white;
            text.richText = false;

            MeshRenderer renderer = labelGo.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }

            // Big, prominent label relative to castle size, floating clearly above its top.
            float scale = Mathf.Max(a: 0.15f, b: placedBounds.size.x * 0.035f) * _labelScale;
            labelGo.transform.localScale = Vector3.one * scale;
            labelGo.transform.position = new Vector3(
                x: placedBounds.center.x,
                y: placedBounds.max.y + Mathf.Max(a: 4f, b: maxHeight * 0.35f),
                z: placedBounds.center.z);

            // TextMesh reads from its +Z side; the framing camera sits on -Z, so face it (180° about Y).
            labelGo.transform.rotation = Quaternion.Euler(x: 0f, y: 180f, z: 0f);
        }

        private static Bounds ComputeBounds(GameObject instance)
        {
            Renderer[] renderers = instance.GetComponentsInChildren<Renderer>();
            bool init = false;
            Bounds bounds = new(center: instance.transform.position, size: Vector3.zero);

            foreach (Renderer r in renderers)
            {
                if (r == null) continue;

                if (!init)
                {
                    bounds = r.bounds;
                    init = true;
                }
                else
                {
                    bounds.Encapsulate(bounds: r.bounds);
                }
            }

            if (!init)
                // No renderers (unlikely for a castle) — give it a unit footprint so layout still works.
                bounds = new Bounds(center: instance.transform.position, size: Vector3.one);

            return bounds;
        }

        private static int ParseScore(GameObject instance)
        {
            foreach (Transform child in instance.GetComponentsInChildren<Transform>(includeInactive: true))
            {
                Match match = BuiltByPattern.Match(input: child.name);
                if (match.Success &&
                    int.TryParse(s: match.Groups[groupname: "score"].Value, result: out int score))
                    return score;
            }

            return -1;
        }

        // ------------------------------------------------------------------ data

        private sealed class ModelEntry
        {
            public string ModelName = string.Empty;
            public string FolderPath = string.Empty;
            public bool Include;
            public int SelectedIndex;
            public readonly List<CastleFile> Castles = new();
            public string[] CastleLabels = Array.Empty<string>();

            // Folder names use underscores as separators; present them as spaces for readability.
            public string DisplayName
            {
                get
                {
                    string s = ModelName.Replace(oldChar: '_', newChar: ' ');
                    // Drop the routing-provider prefix (e.g. "opencode ", "codex ") so the label shows the
                    // MODEL, not the gateway -- shorter labels also stop long names overlapping their neighbours.
                    foreach (string prefix in new[] { "opencode ", "codex ", "zai ", "lmstudio " })
                        if (s.StartsWith(value: prefix, comparisonType: StringComparison.OrdinalIgnoreCase))
                            return s.Substring(startIndex: prefix.Length);

                    return s;
                }
            }

            public void RebuildLabels()
            {
                CastleLabels = Castles
                    .Select(c => $"{c.FileName}  ({c.WriteTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm})")
                    .ToArray();
            }
        }

        private sealed class CastleFile
        {
            public string AssetPath = string.Empty;
            public string FileName = string.Empty;
            public DateTime WriteTimeUtc;
        }

        private sealed class Placement
        {
            public ModelEntry Model = null!;
            public GameObject Instance = null!;
            public Bounds Bounds;
            public int Score;
        }
    }
}
#endif
