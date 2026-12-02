using System.IO;
using CoreAI.Infrastructure.Llm;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// One-stop "Getting Started" window: the single entry point a new user sees. It surfaces the fastest
    /// path to a running scene, a one-click launcher for every bundled demo (with a one-line description and
    /// whether it needs a live model), the current backend status, and links to the key docs — so the 10+
    /// demos are discoverable instead of buried under menus. Opens automatically on first import and via
    /// <c>CoreAI → Getting Started</c>.
    /// </summary>
    public sealed class CoreAIWelcomeWindow : EditorWindow
    {
        private const string AutoShownKey = "CoreAI.Welcome.AutoShown.v1";
        private const string DemosRoot = "Assets/CoreAI.Demos/";
        private const string DocsRoot = "Assets/CoreAiUnity/Docs/";

        private Vector2 _scroll;

        private readonly struct Demo
        {
            /// <summary>Scene asset name WITHOUT extension — resolved by AssetDatabase so it works whether the
            /// demos live under Assets/ (dev monorepo) or Packages/ (UPM install) or an imported Sample.</summary>
            public readonly string SceneName;

            public readonly string Title;
            public readonly string Blurb;
            public readonly bool NeedsLlm;
            public readonly bool Featured;

            public Demo(string title, string sceneName, string blurb, bool needsLlm, bool featured)
            {
                Title = title;
                SceneName = sceneName;
                Blurb = blurb;
                NeedsLlm = needsLlm;
                Featured = featured;
            }
        }

        // Descriptions mirror Assets/CoreAI.Demos/README.md. Featured = the strongest WOW demos, shown first.
        // Scenes are referenced by NAME (no path) so the launcher is package-path-safe.
        private static readonly Demo[] Demos =
        {
            new(title: "🔥 Live Mechanics — AI changes the game from chat",
                sceneName: "LiveMechanicsDemo",
                blurb:
                "A real LLM rewrites gameplay live: the Agent role writes Lua through execute_lua → logic slots / mods / world commands.",
                needsLlm: true, featured: true),
            new(title: "🔥 Moddable Units — a whole game built from mods",
                sceneName: "ModdableUnitsDemo",
                blurb:
                "Mods define new unit types and armies (forge_define / forge_spawn) and drive the fight via hooks; the host just runs the auto-battle.",
                needsLlm: true, featured: true),
            new(title: "🔥 Hub — drop-in AI control panel",
                sceneName: "CoreAiHubDemo",
                blurb:
                "A ready UI Toolkit Hub with Chat, Settings, Statistics, Mods, and World State pages — the fastest way to feel the whole stack.",
                needsLlm: true, featured: true),
            new(title: "Skills — agents load tools on demand",
                sceneName: "SkillsDemo",
                blurb:
                "SkillSet + AgentBuilder: a game-master agent with crafting/combat skills via read_skill / call_skill_tool.",
                needsLlm: true, featured: false),
            new(title: "Full Access — Agent inspects & moves the scene",
                sceneName: "FullAccessDemo",
                blurb:
                "Opt-in full-tier unity_* access: inspect objects/components/transforms, then move/rotate/parent from Lua.",
                needsLlm: true, featured: false),
            new(title: "Mini RPG — first-person world + Hub chat",
                sceneName: "MiniRpgModsDemo",
                blurb: "A small first-person environment wired to the Hub chat with mod-ready prompts.",
                needsLlm: true, featured: false),
            new(title: "Wave Auto-Battler — rules changed by mods",
                sceneName: "WaveAutoBattlerModsDemo",
                blurb:
                "A playable wave loop whose rules and rewards are edited by persistent Lua mods (F9 mods panel, F10 usage overlay).",
                needsLlm: true, featured: false),
            new(title: "Live Mechanics Mods Chat — persistent manage_mods",
                sceneName: "LiveMechanicsModsChatDemo",
                blurb: "Chat-driven load/reload/unload of Lua mods that persist and autoload on the next scene start.",
                needsLlm: true, featured: false),
            new(title: "Lua Mods — hooks, timers, events (offline)",
                sceneName: "LuaModsDemo",
                blurb:
                "Lua mod hooks/timers/events/store + capability tiers; override the damage formula from Lua. Runs with no model.",
                needsLlm: false, featured: false),
            new(title: "World Commands — the AI command pipeline (offline)",
                sceneName: "WorldCommandsDemo",
                blurb:
                "IAiGameCommandSink → AiGameCommandRouter → world executor: the same path LLM agents and Lua use. Runs with no model.",
                needsLlm: false, featured: false)
        };

        /// <summary>Resolves a scene asset path by name across Assets/ and Packages/, or null if not found.</summary>
        private static string ResolveScenePath(string sceneName)
        {
            string[] guids = AssetDatabase.FindAssets(filter: $"{sceneName} t:Scene");
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid: guids[i]);
                if (Path.GetFileNameWithoutExtension(path: path) == sceneName) return path;
            }

            return null;
        }

        [MenuItem(itemName: "CoreAI/Getting Started", priority = 0)]
        public static void Open()
        {
            CoreAIWelcomeWindow window =
                GetWindow<CoreAIWelcomeWindow>(utility: true, title: "CoreAI — Getting Started");
            window.minSize = new Vector2(x: 520, y: 560);
            window.Show();
        }

        /// <summary>Shows the window once per project on load, so a fresh import lands on a friendly start page.</summary>
        [InitializeOnLoadMethod]
        private static void MaybeAutoShow()
        {
            EditorApplication.delayCall += () =>
            {
                if (EditorPrefs.GetBool(key: AutoShownKey, defaultValue: false) || Application.isBatchMode) return;

                EditorPrefs.SetBool(key: AutoShownKey, value: true);
                Open();
            };
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(scrollPosition: _scroll);

            DrawHeader();
            DrawBackendStatus();
            DrawQuickStart();
            DrawDemos();
            DrawDocs();

            EditorGUILayout.Space(width: 8);
            EditorGUILayout.EndScrollView();
        }

        private static void DrawHeader()
        {
            EditorGUILayout.Space(width: 6);
            GUIStyle title = new(other: EditorStyles.boldLabel) { fontSize = 17 };
            EditorGUILayout.LabelField(label: "CoreAI — LLM agents that play your game", style: title);
            EditorGUILayout.LabelField(
                label:
                "Function calling, tools, memory and runtime Lua — on a local model or any OpenAI-compatible API.",
                style: EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(width: 6);
        }

        private void DrawBackendStatus()
        {
            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            using (new EditorGUILayout.VerticalScope(style: EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField(label: "Backend", style: EditorStyles.boldLabel);
                if (settings == null)
                {
                    EditorGUILayout.HelpBox(
                        message:
                        "No CoreAISettings found yet. Click \"Create Chat Demo Scene\" below — it creates the " +
                        "default settings for you. Set a local LM Studio / LLMUnity model or an OpenAI-compatible " +
                        "API in CoreAI → Settings to bring the AI demos to life.",
                        type: MessageType.Info);
                }
                else
                {
                    EditorGUILayout.LabelField(label: "Mode / backend", label2: settings.BackendType.ToString());
                    string model = string.IsNullOrWhiteSpace(value: settings.ModelName)
                        ? "(unset)"
                        : settings.ModelName;
                    EditorGUILayout.LabelField(label: "Model", label2: model);
                    EditorGUILayout.HelpBox(
                        message:
                        "Every demo OPENS without a model. Demos marked \"needs model\" only come alive with a " +
                        "configured backend (local GGUF or OpenAI-compatible API).",
                        type: MessageType.None);
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(text: "Open Settings"))
                        EditorApplication.ExecuteMenuItem(menuItemPath: "CoreAI/Settings");

                    if (GUILayout.Button(text: "Recommended models (docs)"))
                        OpenDoc(docName: "LLMUNITY_SETUP_AND_MODELS",
                            preferredPath: DocsRoot + "LLMUNITY_SETUP_AND_MODELS.md");
                }
            }

            EditorGUILayout.Space(width: 4);
        }

        private static void DrawQuickStart()
        {
            using (new EditorGUILayout.VerticalScope(style: EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField(label: "30-second start", style: EditorStyles.boldLabel);
                EditorGUILayout.LabelField(
                    label: "Create a working streaming chat scene, press Play, and type.",
                    style: EditorStyles.wordWrappedLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(text: "Create Chat Demo Scene", GUILayout.Height(height: 28)))
                        EditorApplication.ExecuteMenuItem(menuItemPath: "CoreAI/Setup/Create Chat Demo Scene");

                    if (GUILayout.Button(text: "Validate Scene", GUILayout.Height(height: 28)))
                        EditorApplication.ExecuteMenuItem(menuItemPath: "CoreAI/Setup/Validate Scene");
                }
            }

            EditorGUILayout.Space(width: 4);
        }

        private void DrawDemos()
        {
            EditorGUILayout.Space(width: 2);
            EditorGUILayout.LabelField(label: "Demos — open in one click", style: EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                label: "★ = best first impression. Each scene is self-contained.",
                style: EditorStyles.miniLabel);
            EditorGUILayout.Space(width: 2);

            for (int i = 0; i < Demos.Length; i++) DrawDemoRow(demo: Demos[i]);
        }

        private void DrawDemoRow(Demo demo)
        {
            string scenePath = ResolveScenePath(sceneName: demo.SceneName);
            bool exists = !string.IsNullOrEmpty(value: scenePath);
            using (new EditorGUILayout.VerticalScope(style: EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    string label = (demo.Featured ? "★ " : "") + demo.Title;
                    EditorGUILayout.LabelField(label: label, style: EditorStyles.boldLabel);
                    GUILayout.FlexibleSpace();
                    EditorGUILayout.LabelField(
                        label: demo.NeedsLlm ? "needs model" : "offline",
                        style: EditorStyles.miniLabel, GUILayout.Width(width: 80));
                }

                EditorGUILayout.LabelField(label: demo.Blurb, style: EditorStyles.wordWrappedMiniLabel);

                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(disabled: !exists))
                    {
                        if (GUILayout.Button(text: exists ? "Open scene" : "Scene not found",
                                GUILayout.Width(width: 140)))
                            OpenScene(scenePath: scenePath);
                    }

                    // Sibling README, resolved relative to wherever the scene actually resolved.
                    string readme = exists ? Path.GetDirectoryName(path: scenePath) + "/README.md" : null;
                    bool hasReadme = readme != null &&
                                     AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath: readme) != null;
                    using (new EditorGUI.DisabledScope(disabled: !hasReadme))
                    {
                        if (GUILayout.Button(text: "README", GUILayout.Width(width: 90)))
                            AssetDatabase.OpenAsset(
                                target: AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath: readme));
                    }
                }
            }
        }

        private static void DrawDocs()
        {
            EditorGUILayout.Space(width: 4);
            using (new EditorGUILayout.VerticalScope(style: EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField(label: "Learn more", style: EditorStyles.boldLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(text: "Quick Start"))
                        OpenDoc(docName: "QUICK_START", preferredPath: DocsRoot + "QUICK_START.md");

                    if (GUILayout.Button(text: "Full Walkthrough"))
                        OpenDoc(docName: "QUICK_START_FULL", preferredPath: DocsRoot + "QUICK_START_FULL.md");

                    if (GUILayout.Button(text: "All demos (README)"))
                        OpenDoc(docName: "README", preferredPath: DemosRoot + "README.md");
                }
            }
        }

        private static void OpenScene(string scenePath)
        {
            if (string.IsNullOrEmpty(value: scenePath) ||
                AssetDatabase.LoadAssetAtPath<SceneAsset>(assetPath: scenePath) == null)
            {
                CoreAIEditorLog.LogError(message: $"Demo scene not found: {scenePath}");
                return;
            }

            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                EditorSceneManager.OpenScene(scenePath: scenePath);
        }

        /// <summary>
        /// Opens a Markdown doc, resolving it by asset NAME across Assets/ and Packages/ so it works in a UPM
        /// install. <paramref name="preferredPath"/> is tried first (fast path in the dev monorepo).
        /// </summary>
        private static void OpenDoc(string docName, string preferredPath = null)
        {
            string path = preferredPath;
            if (string.IsNullOrEmpty(value: path) || AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath: path) == null)
            {
                path = null;
                string bare = Path.GetFileNameWithoutExtension(path: docName);
                string[] guids = AssetDatabase.FindAssets(filter: $"{bare} t:TextAsset");
                for (int i = 0; i < guids.Length; i++)
                {
                    string candidate = AssetDatabase.GUIDToAssetPath(guid: guids[i]);
                    if (Path.GetFileName(path: candidate).Equals(value: docName + ".md",
                            comparisonType: System.StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileNameWithoutExtension(path: candidate)
                            .Equals(value: bare, comparisonType: System.StringComparison.OrdinalIgnoreCase))
                    {
                        path = candidate;
                        break;
                    }
                }
            }

            TextAsset doc = string.IsNullOrEmpty(value: path)
                ? null
                : AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath: path);
            if (doc != null)
                AssetDatabase.OpenAsset(target: doc);
            else
                CoreAIEditorLog.LogError(message: $"Doc not found: {docName}");
        }
    }
}
