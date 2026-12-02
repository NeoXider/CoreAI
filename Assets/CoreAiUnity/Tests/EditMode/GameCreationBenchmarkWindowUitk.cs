using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CoreAI.Benchmarking;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using RunEntry = CoreAI.Tests.EditMode.GameCreationBenchmarkLauncher.RunEntry;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// UI Toolkit control panel for the game-creation benchmark.
    /// </summary>
    public sealed class GameCreationBenchmarkWindowUitk : EditorWindow
    {
        private const string NonePinned = "(none = ranked descending)";

        private static readonly string[] ConnModeOptions = { "Default (config)", "On", "Off" };

        private static readonly string[] DimOrder =
        {
            "ToolCorrectness", "IntentSequence", "TaskCompletion", "Determinism", "Reasoning",
            "InstructionAdherence"
        };

        private readonly HashSet<string> _expandedRuns = new();
        private readonly HashSet<string> _collapsedModels = new();
        private readonly HashSet<string> _selectedModels = new();
        private readonly Dictionary<string, Texture2D> _thumbs = new();

        private VisualElement _runPanel;
        private VisualElement _historyPanel;
        private VisualElement _comparePanel;
        private VisualElement _modelsPanel;
        private ToolbarToggle _runTab;
        private ToolbarToggle _historyTab;
        private ToolbarToggle _compareTab;
        private ToolbarToggle _modelsTab;
        private Label _statusLabel;
        private Button _stopButton;
        private VisualElement _progressFill;
        private Label _progressText;
        private VisualElement _progressLines;
        private Label _groupWarning;
        private ScrollView _historyList;
        private ScrollView _compareList;
        private VisualElement _modelsRows;
        private DropdownField _modelSortDropdown;
        private DropdownField _pinnedDropdown;
        private Label _comparisonStatus;
        private VisualElement _comparisonPreview;
        private string _modelSort = "Suite score";
        private bool _compareSelectionInitialized;

        private bool _overrideConnection;
        private string _model = "";
        private string _baseUrl = "";
        private string _apiKey = "";
        private int _streamingMode;
        private int _nativeToolsMode;
        private bool _runG1 = true;
        private bool _runG2 = true;
        private bool _runG3 = true;
        private bool _runG4 = true;
        private bool _runG5 = true;
        private bool _runG6 = false; // castle bonus is off by default
        private bool _runG7 = false; // comprehensive integration is off by default (heavy, one-off)
        private bool _runG8 = true; // on by default: full runs always included G8 before it had a toggle
        private int _reps = 1;
        private int _retries = 1;
        private int _timeoutSeconds;

        private readonly List<GameCreationBenchmarkLauncher.BenchmarkTargetRow> _targetRows = new();
        private readonly Dictionary<string, TargetProgressRow> _targetProgressRows = new();
        private int _parallel;
        private string _reasoningEffort = "";
        private VisualElement _targetRowsContainer;
        private Label _targetWarning;

        /// <summary>Choice shown for "no effort set": the suite default in a target row, the provider default for the suite.</summary>
        private const string DefaultEffortChoice = "default";

        private VisualElement _targetProgress;

        /// <summary>Live widgets of one target's progress row, updated in place so its Stop button stays clickable.</summary>
        private sealed class TargetProgressRow
        {
            public VisualElement Root;
            public VisualElement Fill;
            public Label Info;
            public Button Stop;
        }

        [MenuItem(itemName: "CoreAI/Benchmarks/Benchmark Window…", priority = 101)]
        public static void OpenWindow()
        {
            GameCreationBenchmarkWindowUitk window =
                GetWindow<GameCreationBenchmarkWindowUitk>(utility: false, title: "CoreAI Benchmark");
            window.minSize = new Vector2(x: 620, y: 640);
            window.Show();
        }

        private void OnEnable()
        {
            LoadPrefs();
        }

        public void CreateGUI()
        {
            LoadPrefs();
            rootVisualElement.Clear();
            rootVisualElement.style.flexDirection = FlexDirection.Column;
            rootVisualElement.style.backgroundColor = new Color(r: 0.14f, g: 0.14f, b: 0.16f);

            Toolbar tabs = new();
            _runTab = MakeTab(label: "RUN", index: 0);
            _historyTab = MakeTab(label: "HISTORY", index: 1);
            _compareTab = MakeTab(label: "COMPARE", index: 2);
            _modelsTab = MakeTab(label: "MODELS", index: 3);
            tabs.Add(child: _runTab);
            tabs.Add(child: _historyTab);
            tabs.Add(child: _compareTab);
            tabs.Add(child: _modelsTab);

            ToolbarButton refresh = new(() =>
            {
                RefreshHistory();
                RefreshCompare();
                RefreshModels();
            })
            {
                text = "Refresh"
            };
            ToolbarButton openFolder = new(() =>
                EditorUtility.RevealInFinder(path: GameCreationBenchmarkLauncher.ResultsRoot()))
            {
                text = "Open folder",
                tooltip = "Open the TestResults/CoreAI/Benchmarks folder"
            };
            ToolbarButton openReport = new(() =>
            {
                string latest = GameCreationBenchmarkLauncher.FindLatestResult();
                if (string.IsNullOrEmpty(value: latest))
                {
                    EditorUtility.DisplayDialog(title: "CoreAI Benchmark",
                        message: "No report yet. Run the benchmark first.", ok: "OK");
                    return;
                }

                GameCreationBenchmarkLauncher.OpenReport(path: latest);
            })
            {
                text = "Open report",
                tooltip = "Open the most recent benchmark report (.md)"
            };

            tabs.Add(child: new ToolbarSpacer { flex = true });
            tabs.Add(child: openFolder);
            tabs.Add(child: openReport);
            tabs.Add(child: refresh);
            rootVisualElement.Add(child: tabs);

            VisualElement content = new();
            content.style.flexGrow = 1;
            rootVisualElement.Add(child: content);

            _runPanel = BuildRunTab();
            _historyPanel = BuildHistoryTab();
            _comparePanel = BuildCompareTab();
            _modelsPanel = BuildModelsTab();
            content.Add(child: _runPanel);
            content.Add(child: _historyPanel);
            content.Add(child: _comparePanel);
            content.Add(child: _modelsPanel);

            SelectTab(index: 0);
            rootVisualElement.schedule.Execute(updateEvent: UpdateLiveStatus).Every(intervalMs: 250);
        }

        private ToolbarToggle MakeTab(string label, int index)
        {
            ToolbarToggle toggle = new() { text = label };
            toggle.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue)
                    SelectTab(index: index);
                else if (IsTabSelected(index: index)) toggle.SetValueWithoutNotify(newValue: true);
            });
            return toggle;
        }

        private bool IsTabSelected(int index)
        {
            return (index == 0 && _runPanel?.resolvedStyle.display != DisplayStyle.None)
                   || (index == 1 && _historyPanel?.resolvedStyle.display != DisplayStyle.None)
                   || (index == 2 && _comparePanel?.resolvedStyle.display != DisplayStyle.None)
                   || (index == 3 && _modelsPanel?.resolvedStyle.display != DisplayStyle.None);
        }

        private void SelectTab(int index)
        {
            _runTab?.SetValueWithoutNotify(newValue: index == 0);
            _historyTab?.SetValueWithoutNotify(newValue: index == 1);
            _compareTab?.SetValueWithoutNotify(newValue: index == 2);
            _modelsTab?.SetValueWithoutNotify(newValue: index == 3);

            SetVisible(element: _runPanel, visible: index == 0);
            SetVisible(element: _historyPanel, visible: index == 1);
            SetVisible(element: _comparePanel, visible: index == 2);
            SetVisible(element: _modelsPanel, visible: index == 3);

            if (index == 1)
                RefreshHistory();
            else if (index == 2)
                RefreshCompare();
            else if (index == 3) RefreshModels();
        }

        private VisualElement BuildRunTab()
        {
            ScrollView scroll = new();
            scroll.style.flexGrow = 1;
            scroll.Add(child: Header(title: $"Game-Creation Benchmark {BenchmarkInfo.Version}",
                subtitle: "The model builds a game with execute_lua + world_command; scored 0..100."));
            scroll.Add(child: BuildGroupsSection());
            scroll.Add(child: BuildRunOptionsSection());
            scroll.Add(child: BuildConnectionSection());
            scroll.Add(child: BuildTargetsSection());
            scroll.Add(child: BuildRunButtonSection());
            scroll.Add(child: BuildStatusSection());
            return scroll;
        }

        private VisualElement BuildGroupsSection()
        {
            VisualElement section = Section(title: "Scenarios (easy -> hard)");

            // Column header so the right-hand value is obviously the difficulty rating.
            VisualElement head = Row();
            Label hl = Muted(text: "Scenario");
            hl.style.flexGrow = 1;
            head.Add(child: hl);
            Label hd = Muted(text: "Difficulty 1–10");
            hd.style.width = 96;
            hd.style.unityTextAlign = TextAnchor.MiddleRight;
            head.Add(child: hd);
            section.Add(child: head);

            // Difficulty values come from the single source BenchmarkInfo.GroupDifficulty10, so the RUN-tab
            // rating can never disagree with the scenario/history rating.
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG2,
                label: "G2 - runtime mechanic authoring (pure Lua)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G2"), value: _runG2,
                v => _runG2 = v));
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG1,
                label: "G1 - build a game (world + Lua)", difficulty10: BenchmarkInfo.DifficultyFor(group: "G1"),
                value: _runG1, v => _runG1 = v));
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG5,
                label: "G5 - strict instruction-following (subtractive)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G5"), value: _runG5,
                v => _runG5 = v));
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG3,
                label: "G3 - reasoning & design (harder, intelligence)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G3"), value: _runG3,
                v => _runG3 = v));
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG4,
                label: "G4 - playable game (simulated playthrough)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G4"), value: _runG4,
                v => _runG4 = v));
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG6,
                label: "G6 - free-build visual (bonus; default: castle)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G6"), value: _runG6, v =>
                {
                    _runG6 = v;
                    UpdateFreeBuildBoxVisibility();
                }));
            section.Add(child: BuildFreeBuildBox());
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG7,
                label: "G7 - comprehensive integration (world + Lua consistency; one-off)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G7"), value: _runG7, v => _runG7 = v));
            section.Add(child: GroupToggle(prefKey: GameCreationBenchmarkLauncher.PrefG8,
                label: "G8 - observe described state, then act (director-AI)",
                difficulty10: BenchmarkInfo.DifficultyFor(group: "G8"), value: _runG8, v => _runG8 = v));
            _groupWarning = Muted(text: "Select at least one group.");
            _groupWarning.style.color = new Color(r: 0.95f, g: 0.68f, b: 0.32f);
            section.Add(child: _groupWarning);
            UpdateGroupWarning();
            return section;
        }

        private VisualElement GroupToggle(string prefKey, string label, int difficulty10, bool value,
            Action<bool> assign)
        {
            VisualElement row = Row();
            Toggle toggle = new(label: label) { value = value };
            toggle.style.flexGrow = 1;
            toggle.style.flexShrink = 1;
            toggle.RegisterValueChangedCallback(evt =>
            {
                assign(obj: evt.newValue);
                EditorPrefs.SetBool(key: prefKey, value: evt.newValue);
                UpdateGroupWarning();
            });
            row.Add(child: toggle);

            int d = Mathf.Clamp(value: difficulty10, min: 1, max: 10);
            int half = Mathf.RoundToInt(f: d / 2f); // 5 dots scaled from the 1..10 rating
            Label dots = new(text: $"{new string(c: '●', count: half)}{new string(c: '○', count: 5 - half)}  {d}/10")
            {
                tooltip = $"Difficulty {d}/10"
            };
            dots.style.unityTextAlign = TextAnchor.MiddleRight;
            dots.style.width = 96;
            // Inverted vs. score colour: low difficulty = green (easy), high difficulty = red (hard).
            dots.style.color = ScoreColor(score: 100 - (d - 1) * 11);
            row.Add(child: dots);
            return row;
        }

        private VisualElement _freeBuildBox;

        // G6-only contextual controls: hidden unless G6 is ticked; the subject field appears only when the
        // "custom subject" toggle is on. Default (toggle off) = the built-in castle. Convenient + uncluttered.
        private VisualElement BuildFreeBuildBox()
        {
            const string subjectKey = "CoreAI.Benchmark.FreeBuildSubject";
            const string overrideKey = "CoreAI.Benchmark.FreeBuildOverride";
            const string visionKey = "CoreAI.Benchmark.VisionMode";
            bool overrideOn = EditorPrefs.GetBool(key: overrideKey, defaultValue: false);
            string subject = EditorPrefs.GetString(key: subjectKey, defaultValue: "");
            string visionMode = EditorPrefs.GetString(key: visionKey, defaultValue: "off");

            // Keep the env vars the harness reads in sync with the persisted state on window open.
            Environment.SetEnvironmentVariable(
                variable: "COREAI_BENCHMARK_FREEBUILD_SUBJECT", value: overrideOn ? subject : "");
            Environment.SetEnvironmentVariable(variable: "COREAI_BENCHMARK_VISION_MODE", value: visionMode);

            _freeBuildBox = new VisualElement();
            _freeBuildBox.style.marginLeft = 16;
            _freeBuildBox.style.marginBottom = 4;

            // Vision mode: off (text-only build) / image (model sees & refines its build) / both (run both,
            // so the image-feedback result can be compared with the text-only one). Image needs a
            // vision-capable model.
            DropdownField visionField = new(
                label: "Vision feedback",
                choices: new List<string> { "off", "image", "both" },
                defaultIndex: Mathf.Max(a: 0, b: new List<string> { "off", "image", "both" }.IndexOf(item: visionMode)))
            {
                tooltip = "off = text-only build. image = the model gets a camera tool to see and refine its " +
                          "own scene (vision-capable models only). both = run text-only AND image-feedback for " +
                          "a side-by-side comparison."
            };
            visionField.RegisterValueChangedCallback(evt =>
            {
                string v = evt.newValue ?? "off";
                EditorPrefs.SetString(key: visionKey, value: v);
                Environment.SetEnvironmentVariable(variable: "COREAI_BENCHMARK_VISION_MODE", value: v);
            });

            TextField subjectField = new(label: "Build subject")
            {
                value = subject,
                multiline = true,
                tooltip = "What G6 builds — a short subject ('a futuristic city', 'a knight') or a full " +
                          "multi-line prompt. Multi-line: Shift+Enter for a new line.\n" +
                          "For a fully custom prompt you can also use the COREAI_BENCHMARK_FREEBUILD_PROMPT env var."
            };
            subjectField.style.display = overrideOn ? DisplayStyle.Flex : DisplayStyle.None;
            // Comfortable multi-line editing: wrap long prompts, grow vertically, keep the label on top.
            subjectField.style.minHeight = 72;
            subjectField.style.whiteSpace = WhiteSpace.Normal;
            subjectField.labelElement.style.minWidth = 0;
            subjectField.labelElement.style.alignSelf = Align.FlexStart;
            VisualElement subjectInput = subjectField.Q(className: "unity-base-text-field__input");
            if (subjectInput != null)
            {
                subjectInput.style.whiteSpace = WhiteSpace.Normal;
                subjectInput.style.minHeight = 72;
                subjectInput.style.unityTextAlign = TextAnchor.UpperLeft;
            }

            subjectField.RegisterValueChangedCallback(evt =>
            {
                string v = (evt.newValue ?? "").Trim();
                EditorPrefs.SetString(key: subjectKey, value: v);
                if (EditorPrefs.GetBool(key: overrideKey, defaultValue: false))
                    Environment.SetEnvironmentVariable(variable: "COREAI_BENCHMARK_FREEBUILD_SUBJECT", value: v);
            });

            Toggle overrideToggle = new(label: "Custom subject (override default castle)") { value = overrideOn };
            overrideToggle.RegisterValueChangedCallback(evt =>
            {
                EditorPrefs.SetBool(key: overrideKey, value: evt.newValue);
                subjectField.style.display = evt.newValue ? DisplayStyle.Flex : DisplayStyle.None;
                Environment.SetEnvironmentVariable(
                    variable: "COREAI_BENCHMARK_FREEBUILD_SUBJECT",
                    value: evt.newValue ? EditorPrefs.GetString(key: subjectKey, defaultValue: "") : "");
            });

            _freeBuildBox.Add(child: overrideToggle);
            _freeBuildBox.Add(child: subjectField);
            _freeBuildBox.Add(child: visionField);
            _freeBuildBox.style.display = _runG6 ? DisplayStyle.Flex : DisplayStyle.None;
            return _freeBuildBox;
        }

        private void UpdateFreeBuildBoxVisibility()
        {
            if (_freeBuildBox != null) _freeBuildBox.style.display = _runG6 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private VisualElement BuildRunOptionsSection()
        {
            VisualElement section = Section(title: "Run options");
            // One control: a slider with an inline number field (1..5 runs per scenario, mean kept).
            SliderInt repsSlider = new(start: 1, end: 5)
            {
                label = "Repetitions",
                value = _reps,
                showInputField = true,
                tooltip = "Runs per scenario; the report keeps the per-scenario mean."
            };
            repsSlider.RegisterValueChangedCallback(evt =>
            {
                _reps = Mathf.Clamp(value: evt.newValue, min: 1, max: 5);
                EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefReps, value: _reps);
            });
            section.Add(child: repsSlider);

            section.Add(child: IntField(label: "Transient retries", value: _retries, min: 0, max: 3, v =>
            {
                _retries = Mathf.Clamp(value: v, min: 0, max: 3);
                EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefRetries, value: _retries);
            }));
            section.Add(child: IntField(label: "Timeout override (s)", value: _timeoutSeconds, min: 0, max: 99999, v =>
            {
                _timeoutSeconds = Mathf.Max(a: 0, b: v);
                EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefTimeout, value: _timeoutSeconds);
            }));

            DropdownField effort = EffortDropdown(label: "Reasoning effort", value: _reasoningEffort, v =>
            {
                _reasoningEffort = v;
                EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefReasoningEffort, value: _reasoningEffort);
            });
            effort.tooltip = "Sent as reasoning_effort to the single model and to every target without its own " +
                             "effort. default = the provider's own default (nothing is sent).";
            section.Add(child: effort);
            return section;
        }

        /// <summary>A dropdown over <see cref="BenchmarkTargetList.ReasoningEfforts"/> plus "default" (empty).</summary>
        private static DropdownField EffortDropdown(string label, string value, Action<string> changed)
        {
            List<string> choices = new() { DefaultEffortChoice };
            choices.AddRange(collection: BenchmarkTargetList.ReasoningEfforts);
            BenchmarkTargetList.TryNormalizeReasoningEffort(raw: value, effort: out string normalized);
            DropdownField field = new(label: label, choices: choices,
                defaultIndex: normalized.Length == 0 ? 0 : Mathf.Max(a: 0, b: choices.IndexOf(item: normalized)));
            field.RegisterValueChangedCallback(evt =>
                changed(obj: evt.newValue == DefaultEffortChoice ? "" : evt.newValue ?? ""));
            return field;
        }

        private VisualElement BuildConnectionSection()
        {
            Foldout foldout = new()
            {
                text = "Connection override",
                value = _overrideConnection
            };
            StyleSection(element: foldout);

            Toggle over = new(label: "Override connection") { value = _overrideConnection };
            VisualElement fields = new();
            fields.style.marginTop = 6;
            over.RegisterValueChangedCallback(evt =>
            {
                _overrideConnection = evt.newValue;
                EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefOverride, value: _overrideConnection);
                fields.SetEnabled(value: _overrideConnection);
            });
            foldout.Add(child: over);
            foldout.Add(child: Muted(
                text: "Off uses CoreAI Settings. Empty override fields fall back to the configured value."));

            TextField model = new(label: "Model") { value = _model };
            model.RegisterValueChangedCallback(evt =>
            {
                _model = evt.newValue ?? "";
                EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefModel, value: _model);
            });
            fields.Add(child: model);

            TextField baseUrl = new(label: "Base URL") { value = _baseUrl };
            baseUrl.RegisterValueChangedCallback(evt =>
            {
                _baseUrl = evt.newValue ?? "";
                EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefBaseUrl, value: _baseUrl);
            });
            fields.Add(child: baseUrl);

            TextField key = new(label: "API key") { value = _apiKey, isPasswordField = true, maskChar = '*' };
            key.RegisterValueChangedCallback(evt => _apiKey = evt.newValue ?? "");
            fields.Add(child: key);

            fields.Add(child: ModeDropdown(label: "Streaming", value: _streamingMode, v =>
            {
                _streamingMode = v;
                EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefStreaming, value: v);
            }));
            fields.Add(child: ModeDropdown(label: "Native tool-calling", value: _nativeToolsMode, v =>
            {
                _nativeToolsMode = v;
                EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefNativeTools, value: v);
            }));
            fields.SetEnabled(value: _overrideConnection);
            foldout.Add(child: fields);

            Label configured = Muted(
                text:
                $"Configured: {Fallback(value: GameCreationBenchmarkLauncher.ConfiguredModel)}  {Fallback(value: GameCreationBenchmarkLauncher.ConfiguredBaseUrl)}");
            foldout.Add(child: configured);
            return foldout;
        }

        private VisualElement BuildTargetsSection()
        {
            Foldout foldout = new()
            {
                text = "Parallel targets (multi-model run)",
                value = _targetRows.Count > 0
            };
            StyleSection(element: foldout);
            Label help = Muted(
                text:
                "Each enabled row is one model behind an OpenAI-compatible endpoint. With at least one enabled row, " +
                "Run benchmarks every row at the same time, each with its own report; the connection override then " +
                "only supplies the streaming/native-tool defaults. Keys typed here stay in this editor session; " +
                "write env:VAR to read a key from an environment variable (that reference is saved).");
            help.style.whiteSpace = WhiteSpace.Normal;
            foldout.Add(child: help);

            _targetRowsContainer = new VisualElement();
            _targetRowsContainer.style.marginTop = 6;
            foldout.Add(child: _targetRowsContainer);

            VisualElement buttons = Row();
            Button add = new(() =>
            {
                _targetRows.Add(item: new GameCreationBenchmarkLauncher.BenchmarkTargetRow());
                PersistTargets();
                RebuildTargetRows();
            })
            {
                text = "Add target"
            };
            Button clear = new(() =>
            {
                if (_targetRows.Count == 0 || EditorUtility.DisplayDialog(title: "CoreAI Benchmark",
                        message: "Remove every target row?", ok: "Remove", cancel: "Cancel"))
                {
                    _targetRows.Clear();
                    PersistTargets();
                    RebuildTargetRows();
                }
            })
            {
                text = "Clear"
            };
            clear.style.marginLeft = 4;
            buttons.Add(child: add);
            buttons.Add(child: clear);
            foldout.Add(child: buttons);

            TextField import = new(label: "Import list")
            {
                multiline = true,
                tooltip = "Paste label|model|baseUrl|apiKey entries (one per line or separated by ';', label and " +
                          "key optional) or a JSON array, then press Import. Rows are appended."
            };
            import.style.minHeight = 40;
            import.style.whiteSpace = WhiteSpace.Normal;
            foldout.Add(child: import);
            Button importButton = new(() => ImportTargets(source: import)) { text = "Import" };
            importButton.style.alignSelf = Align.FlexStart;
            foldout.Add(child: importButton);

            foldout.Add(child: IntField(label: "Parallel (0 = all)", value: _parallel, min: 0, max: 64, v =>
            {
                _parallel = Mathf.Max(a: 0, b: v);
                EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefParallel, value: _parallel);
                UpdateTargetWarning();
            }));

            _targetWarning = Muted(text: "");
            _targetWarning.style.whiteSpace = WhiteSpace.Normal;
            foldout.Add(child: _targetWarning);
            RebuildTargetRows();
            return foldout;
        }

        private void RebuildTargetRows()
        {
            if (_targetRowsContainer == null) return;

            _targetRowsContainer.Clear();
            if (_targetRows.Count == 0)
            {
                _targetRowsContainer.Add(child: Muted(text: "No targets: Run benchmarks the single configured model."));
                UpdateTargetWarning();
                return;
            }

            VisualElement header = Row();
            header.Add(child: FixedLabel(text: "On", width: 26));
            header.Add(child: FixedLabel(text: "Label", width: 96));
            header.Add(child: FixedLabel(text: "Display name", width: 120));
            Label modelHead = Muted(text: "Model");
            modelHead.style.flexGrow = 1;
            modelHead.style.flexBasis = 0;
            header.Add(child: modelHead);
            Label urlHead = Muted(text: "Base URL");
            urlHead.style.flexGrow = 1.4f;
            urlHead.style.flexBasis = 0;
            header.Add(child: urlHead);
            header.Add(child: FixedLabel(text: "API key", width: 116));
            header.Add(child: FixedLabel(text: "Effort", width: 84));
            header.Add(child: FixedLabel(text: "Temperature", width: 90));
            header.Add(child: FixedLabel(text: "Extra body", width: 110));
            header.Add(child: FixedLabel(text: "", width: 26));
            _targetRowsContainer.Add(child: header);

            for (int i = 0; i < _targetRows.Count; i++)
                _targetRowsContainer.Add(child: TargetRowEditor(row: _targetRows[index: i]));

            UpdateTargetWarning();
        }

        private VisualElement TargetRowEditor(GameCreationBenchmarkLauncher.BenchmarkTargetRow row)
        {
            VisualElement line = Row();
            Toggle on = new() { value = row.enabled, tooltip = "Include this target in the next run" };
            on.style.width = 26;
            on.RegisterValueChangedCallback(evt =>
            {
                row.enabled = evt.newValue;
                PersistTargets();
                UpdateTargetWarning();
            });
            line.Add(child: on);

            line.Add(child: TargetText(value: row.label, width: 96, grow: 0f, password: false,
                tooltip:
                "Optional short handle for artifact file names and the OnlyTargets filter; without a display name " +
                "it also names the reports", v => row.label = v));
            line.Add(child: TargetText(value: row.displayName, width: 120, grow: 0f, password: false,
                tooltip:
                "Optional name reports, model cards and charts show (e.g. the provider's model name). Set it when " +
                "the label is a short handle, so the handle never becomes the report's model id.",
                v => row.displayName = v));
            line.Add(child: TargetText(value: row.model, width: 0f, grow: 1f, password: false,
                tooltip: "Model id the endpoint serves", v => row.model = v));
            line.Add(child: TargetText(value: row.baseUrl, width: 0f, grow: 1.4f, password: false,
                tooltip: "OpenAI-compatible base URL, e.g. http://127.0.0.1:8831/v1",
                v => row.baseUrl = v));
            line.Add(child: TargetText(value: row.apiKey, width: 116, grow: 0f, password: true,
                tooltip: "API key, or env:VAR to read it from the environment",
                v => row.apiKey = v));

            DropdownField effort = EffortDropdown(label: null, value: row.reasoningEffort, v =>
            {
                row.reasoningEffort = v;
                PersistTargets();
                UpdateTargetWarning();
            });
            effort.tooltip = "reasoning_effort for this target; default = the suite-wide Reasoning effort.";
            effort.style.width = 84;
            line.Add(child: effort);
            line.Add(child: TargetText(value: row.temperature, width: 90, grow: 0f, password: false,
                tooltip: "Optional temperature (0..2); empty = provider/model default.", v => row.temperature = v));
            line.Add(child: TargetText(value: row.extraBody, width: 110, grow: 0f, password: false,
                tooltip: "Optional provider body fields for this target as one JSON object, e.g. {\"top_k\":20}. " +
                         "CoreAI-owned fields (messages, model, tools, …) are rejected; the effort overrides reasoning_effort.",
                v => row.extraBody = v));

            Button remove = new(() =>
            {
                _targetRows.Remove(item: row);
                PersistTargets();
                RebuildTargetRows();
            })
            {
                text = "✕",
                tooltip = "Remove this target"
            };
            remove.style.width = 26;
            line.Add(child: remove);
            return line;
        }

        private TextField TargetText(string value, float width, float grow, bool password, string tooltip,
            Action<string> assign)
        {
            TextField field = new()
            {
                value = value ?? "",
                tooltip = tooltip,
                isPasswordField = password,
                maskChar = '*'
            };
            if (width > 0f)
            {
                field.style.width = width;
            }
            else
            {
                field.style.flexGrow = grow;
                field.style.flexBasis = 0;
                field.style.minWidth = 60;
            }

            field.RegisterValueChangedCallback(evt =>
            {
                assign(obj: (evt.newValue ?? "").Trim());
                PersistTargets();
                UpdateTargetWarning();
            });
            return field;
        }

        private void ImportTargets(TextField source)
        {
            if (!BenchmarkTargetList.TryParse(spec: source.value, targets: out List<BenchmarkTarget> parsed,
                    error: out string error))
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark", message: error, ok: "OK");
                return;
            }

            foreach (BenchmarkTarget target in parsed)
                _targetRows.Add(item: new GameCreationBenchmarkLauncher.BenchmarkTargetRow
                {
                    enabled = true,
                    label = target.Label,
                    displayName = target.ExplicitDisplayName,
                    model = target.Model,
                    baseUrl = target.BaseUrl,
                    apiKey = target.ApiKey,
                    reasoningEffort = target.ReasoningEffort,
                    temperature = target.Temperature?.ToString(format: "R", provider: CultureInfo.InvariantCulture) ??
                                  "",
                    extraBody = target.ExtraBodyJson
                });

            source.SetValueWithoutNotify(newValue: "");
            PersistTargets();
            RebuildTargetRows();
        }

        private void UpdateTargetWarning()
        {
            if (_targetWarning == null) return;

            if (!GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: _targetRows, spec: out string spec,
                    error: out string error))
            {
                _targetWarning.text = $"Fix the target list before running: {error}";
                _targetWarning.style.color = new Color(r: 0.95f, g: 0.68f, b: 0.32f);
                return;
            }

            _targetWarning.style.color = new Color(r: 0.62f, g: 0.66f, b: 0.72f);
            if (string.IsNullOrEmpty(value: spec))
            {
                _targetWarning.text = "";
                return;
            }

            int count = BenchmarkTargetList.Parse(spec: spec).Count;
            int parallel = BenchmarkTargetList.ResolveParallelism(
                raw: _parallel.ToString(provider: CultureInfo.InvariantCulture),
                targetCount: count);
            _targetWarning.text = $"{count} target(s) will run, up to {parallel} at a time. Scene-building " +
                                  "scenarios (G6) take turns; everything else runs in parallel.";
        }

        /// <summary>Saves rows without literal keys to EditorPrefs and with them to SessionState (survives domain reloads).</summary>
        private void PersistTargets()
        {
            GameCreationBenchmarkLauncher.SaveTargetRows(rows: _targetRows);
            GameCreationBenchmarkLauncher.SaveSessionTargetRows(rows: _targetRows);
        }

        private void LoadTargets()
        {
            _targetRows.Clear();
            _targetRows.AddRange(collection: GameCreationBenchmarkLauncher.LoadSessionTargetRows() ??
                                             GameCreationBenchmarkLauncher.LoadSavedTargetRows());
            _parallel = Mathf.Max(a: 0,
                b: EditorPrefs.GetInt(key: GameCreationBenchmarkLauncher.PrefParallel, defaultValue: 0));
            BenchmarkTargetList.TryNormalizeReasoningEffort(
                raw: EditorPrefs.GetString(key: GameCreationBenchmarkLauncher.PrefReasoningEffort, defaultValue: ""),
                effort: out _reasoningEffort);
        }

        private VisualElement BuildRunButtonSection()
        {
            VisualElement section = Section(title: null);
            VisualElement row = Row();
            Button run = new(clickEvent: RunBenchmark) { text = "Run benchmark" };
            run.style.height = 34;
            run.style.unityFontStyleAndWeight = FontStyle.Bold;
            run.style.flexGrow = 1;
            row.Add(child: run);
            _stopButton = new Button(clickEvent: GameCreationBenchmarkLauncher.StopRunningBenchmark)
            {
                text = "Stop (save partial)"
            };
            _stopButton.style.height = 34;
            _stopButton.style.marginLeft = 6;
            _stopButton.style.display = DisplayStyle.None;
            row.Add(child: _stopButton);
            section.Add(child: row);
            section.Add(child: new Button(clickEvent: ShowInterruptedRuns) { text = "Resume interrupted run" });
            return section;
        }

        private void ShowInterruptedRuns()
        {
            GenericMenu menu = new();
            IReadOnlyList<string> runs;
            try
            {
                runs = BenchmarkRunStore.ListIncompleteRuns(root: GameCreationBenchmarkLauncher.ResultsRoot(),
                    message => Debug.LogWarning(message: message));
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException ||
                                          error is FormatException || error is Newtonsoft.Json.JsonException ||
                                          error is UnauthorizedAccessException)
            {
                Debug.LogWarning(message: "[Benchmark] Cannot list interrupted runs: " + error.Message);
                menu.AddDisabledItem(content: new GUIContent(text: "Cannot read interrupted runs; see Console"));
                menu.ShowAsContext();
                return;
            }

            if (runs.Count == 0)
                menu.AddDisabledItem(content: new GUIContent(text: "No interrupted runs"));
            else
                foreach (string runId in runs.OrderByDescending(id => id, comparer: StringComparer.Ordinal))
                {
                    string selectedRun = runId;
                    menu.AddItem(content: new GUIContent(text: selectedRun), on: false,
                        () => GameCreationBenchmarkLauncher.ResumeInterruptedRun(runId: selectedRun));
                }

            menu.ShowAsContext();
        }

        private VisualElement BuildStatusSection()
        {
            VisualElement section = Section(title: "Live status");
            _statusLabel = Muted(text: GameCreationBenchmarkLauncher.LastStatus);
            section.Add(child: _statusLabel);
            VisualElement bar = new();
            bar.style.height = 18;
            bar.style.backgroundColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.25f);
            bar.style.marginTop = 6;
            _progressFill = new VisualElement();
            _progressFill.style.height = Length.Percent(value: 100);
            _progressFill.style.width = Length.Percent(value: 0);
            _progressFill.style.backgroundColor = new Color(r: 0.30f, g: 0.72f, b: 0.40f);
            bar.Add(child: _progressFill);
            _progressText = Muted(text: "");
            _progressText.style.marginTop = 3;
            _targetProgress = new VisualElement();
            _targetProgress.style.marginTop = 5;
            _progressLines = new VisualElement();
            _progressLines.style.marginTop = 5;
            section.Add(child: bar);
            section.Add(child: _progressText);
            section.Add(child: _targetProgress);
            section.Add(child: _progressLines);
            return section;
        }

        private VisualElement BuildHistoryTab()
        {
            _historyList = new ScrollView();
            _historyList.style.flexGrow = 1;
            RefreshHistory();
            return _historyList;
        }

        private VisualElement BuildCompareTab()
        {
            ScrollView root = new();
            root.style.flexGrow = 1;
            root.Add(
                child: Header(title: "Model comparison",
                    subtitle: "Select newest model reports and build COMPARISON.md + COMPARISON.svg."));
            Label help = Muted(text: "Tick models, optionally pick a Pinned first model, then Build.");
            help.style.marginLeft = 12;
            help.style.marginRight = 12;
            root.Add(child: help);
            VisualElement section = Section(title: "Models");
            VisualElement toolbar = Row();
            Button selectAll = new(() =>
            {
                foreach (RunEntry run in LatestRunsByModel()) _selectedModels.Add(item: run.Summary.ModelId);

                RefreshCompare();
            })
            {
                text = "Select all"
            };
            Button selectNone = new(() =>
            {
                _selectedModels.Clear();
                RefreshCompare();
            })
            {
                text = "Select none"
            };
            toolbar.Add(child: selectAll);
            toolbar.Add(child: selectNone);
            section.Add(child: toolbar);
            _compareList = new ScrollView();
            _compareList.style.maxHeight = 260;
            _compareList.style.marginTop = 6;
            section.Add(child: _compareList);
            _pinnedDropdown = new DropdownField(label: "Pinned first", choices: new List<string> { NonePinned },
                defaultIndex: 0);
            section.Add(child: _pinnedDropdown);
            Button build = new(clickEvent: BuildSelectedComparison) { text = "Build comparison report" };
            build.style.height = 32;
            build.style.marginTop = 8;
            section.Add(child: build);
            _comparisonStatus = Muted(text: "");
            section.Add(child: _comparisonStatus);
            root.Add(child: section);

            _comparisonPreview = Section(title: "COMPARISON.svg");
            _comparisonPreview.style.marginTop = 14;
            _comparisonPreview.style.backgroundColor = new Color(r: 0.15f, g: 0.16f, b: 0.19f);
            root.Add(child: _comparisonPreview);
            RefreshCompare();
            RefreshComparisonPreview();
            return root;
        }

        private VisualElement BuildModelsTab()
        {
            ScrollView root = new();
            root.style.flexGrow = 1;
            root.Add(child: Header(title: "Models leaderboard",
                subtitle: "Newest report per model, ranked by the selected metric."));

            VisualElement controls = Section(title: "Sort");
            _modelSortDropdown = new DropdownField(
                label: "Metric",
                choices: new List<string> { "Suite score", "Speed", "Pass-rate", "Game-fit" },
                defaultIndex: 0);
            _modelSortDropdown.RegisterValueChangedCallback(evt =>
            {
                _modelSort = evt.newValue;
                RefreshModels();
            });
            controls.Add(child: _modelSortDropdown);
            root.Add(child: controls);

            VisualElement chart = Section(title: "All models");
            VisualElement header = Row();
            header.style.marginTop = 6;
            header.Add(child: FixedLabel(text: "#", width: 30, bold: true));
            header.Add(child: FixedLabel(text: "Model", width: 230, bold: true));
            header.Add(child: FixedLabel(text: "Value", width: 90, bold: true));
            header.Add(child: FixedLabel(text: "Stats", width: 260, bold: true));
            chart.Add(child: header);

            _modelsRows = new VisualElement();
            _modelsRows.style.marginTop = 4;
            chart.Add(child: _modelsRows);
            root.Add(child: chart);

            RefreshModels();
            return root;
        }

        private void RunBenchmark()
        {
            if (!_runG1 && !_runG2 && !_runG3 && !_runG4 && !_runG5 && !_runG6 && !_runG7 && !_runG8)
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark", message: "Select at least one benchmark group.",
                    ok: "OK");
                return;
            }

            if (!GameCreationBenchmarkLauncher.TryBuildTargetSpec(rows: _targetRows, spec: out string targetSpec,
                    error: out string targetError))
            {
                EditorUtility.DisplayDialog(title: "CoreAI Benchmark",
                    message: $"Fix the target list first: {targetError}", ok: "OK");
                return;
            }

            Persist();
            GameCreationBenchmarkLauncher.ApplySavedConfig();
            GameCreationBenchmarkLauncher.ConfigureResume(runId: null);
            // WHY: after ApplySavedConfig, which only knows the saved rows; these rows carry this session's keys.
            GameCreationBenchmarkLauncher.ConfigureTargets(targetSpec: targetSpec, parallel: _parallel);
            GameCreationBenchmarkLauncher.ConfigureReasoningEffort(effort: _reasoningEffort);
            if (_overrideConnection)
                GameCreationBenchmarkLauncher.Configure(
                    model: GameCreationBenchmarkLauncher.OrConfigured(field: _model,
                        configured: GameCreationBenchmarkLauncher.ConfiguredModel),
                    baseUrl: GameCreationBenchmarkLauncher.OrConfigured(field: _baseUrl,
                        configured: GameCreationBenchmarkLauncher.ConfiguredBaseUrl),
                    apiKey: GameCreationBenchmarkLauncher.OrConfigured(field: _apiKey,
                        configured: GameCreationBenchmarkLauncher.ConfiguredApiKey),
                    streaming: GameCreationBenchmarkLauncher.ConnectionMode(mode: _streamingMode),
                    nativeTools: GameCreationBenchmarkLauncher.ConnectionMode(mode: _nativeToolsMode),
                    groupsCsv: BuildGroups(),
                    repetitions: _reps,
                    retries: _retries,
                    timeoutSeconds: _timeoutSeconds > 0 ? _timeoutSeconds : (int?)null);

            GameCreationBenchmarkLauncher.RunViaTestRunner(revealOnFinish: true, exitOnFinish: false);
        }

        private void UpdateLiveStatus()
        {
            if (_statusLabel == null) return;

            bool active = BenchmarkProgress.IsRunning;
            if (_stopButton != null)
            {
                _stopButton.style.display = active ? DisplayStyle.Flex : DisplayStyle.None;
                _stopButton.SetEnabled(value: active && !BenchmarkProgress.StopRequested);
                _stopButton.text = BenchmarkProgress.StopRequested ? "Stopping…" : "Stop (save partial)";
            }

            // A solo scenario (Total <= 1, e.g. running G6's free build alone) has a count-based Fraction
            // that sits at 0% for its whole multi-minute run and only jumps to 100% at the very end - not
            // useful to a human watching. Fall back to the scenario's own elapsed/remaining wall-clock
            // budget when it is the only thing running and a timeout was recorded for it.
            bool useScenarioClock = active && BenchmarkProgress.Total <= 1 && BenchmarkProgress.HasScenarioClock;

            _statusLabel.text = active
                ? useScenarioClock
                    ? $"{BenchmarkProgress.ModelId}  {FormatDuration(ms: BenchmarkProgress.ScenarioRemainingSeconds * 1000.0)} left"
                    : $"{BenchmarkProgress.ModelId}  {BenchmarkProgress.Completed}/{BenchmarkProgress.Total}"
                : GameCreationBenchmarkLauncher.LastStatus;

            float pct = active
                ? Mathf.Clamp01(value: useScenarioClock
                    ? BenchmarkProgress.ScenarioTimeFraction
                    : BenchmarkProgress.Fraction) * 100f
                : 0f;
            _progressFill.style.width = Length.Percent(value: pct);
            _progressText.text = active
                ? useScenarioClock
                    ? $"{BenchmarkProgress.CurrentLabel}  —  {FormatDuration(ms: BenchmarkProgress.ScenarioElapsedSeconds * 1000.0)} elapsed, " +
                      $"{FormatDuration(ms: BenchmarkProgress.ScenarioRemainingSeconds * 1000.0)} left"
                    : BenchmarkProgress.CurrentLabel
                : "";
            UpdateTargetProgress(active: active);
            _progressLines.Clear();
            if (!active) return;

            foreach (ProgressLine line in BenchmarkProgress.RecentLines(max: 10))
            {
                VisualElement row = Row();
                row.Add(child: Muted(text: line.Left));
                row.Add(child: new VisualElement { style = { flexGrow = 1 } });
                if (!string.IsNullOrEmpty(value: line.Right)) row.Add(child: Muted(text: line.Right));

                _progressLines.Add(child: row);
            }
        }

        /// <summary>One line per target of a multi-target run: bar, count, current scenario and a per-target Stop.</summary>
        private void UpdateTargetProgress(bool active)
        {
            if (_targetProgress == null) return;

            IReadOnlyList<BenchmarkRunSnapshot> runs =
                active ? BenchmarkProgress.Runs() : Array.Empty<BenchmarkRunSnapshot>();
            if (runs.Count < 2)
            {
                if (_targetProgressRows.Count > 0)
                {
                    _targetProgress.Clear();
                    _targetProgressRows.Clear();
                }

                return;
            }

            bool sameRows = runs.Count == _targetProgressRows.Count &&
                            runs.All(r => _targetProgressRows.ContainsKey(key: r.DisplayName));
            if (!sameRows)
            {
                _targetProgress.Clear();
                _targetProgressRows.Clear();
                foreach (BenchmarkRunSnapshot run in runs)
                {
                    string name = run.DisplayName;
                    TargetProgressRow widgets = new() { Root = Row() };
                    Label label = Ellipsis(l: FixedLabel(text: name, width: 150, bold: true));
                    label.tooltip = name;
                    widgets.Root.Add(child: label);

                    VisualElement bar = new();
                    bar.style.width = 90;
                    bar.style.height = 10;
                    bar.style.marginRight = 6;
                    bar.style.flexShrink = 0;
                    bar.style.backgroundColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.25f);
                    widgets.Fill = new VisualElement();
                    widgets.Fill.style.height = Length.Percent(value: 100);
                    widgets.Fill.style.backgroundColor = new Color(r: 0.30f, g: 0.72f, b: 0.40f);
                    bar.Add(child: widgets.Fill);
                    widgets.Root.Add(child: bar);

                    widgets.Info = Ellipsis(l: Muted(text: ""));
                    widgets.Info.style.flexGrow = 1;
                    widgets.Info.style.flexShrink = 1;
                    widgets.Root.Add(child: widgets.Info);

                    widgets.Stop = new Button(() => BenchmarkProgress.RequestStop(displayName: name))
                    {
                        text = "Stop",
                        tooltip = "Stop only this target (its partial report is still saved)"
                    };
                    widgets.Root.Add(child: widgets.Stop);
                    _targetProgressRows[key: name] = widgets;
                    _targetProgress.Add(child: widgets.Root);
                }
            }

            foreach (BenchmarkRunSnapshot run in runs)
            {
                TargetProgressRow widgets = _targetProgressRows[key: run.DisplayName];
                widgets.Fill.style.width = Length.Percent(value: run.Fraction * 100f);
                string state = !run.IsActive
                    ? "done"
                    : run.StopRequested
                        ? "stopping…"
                        : run.HasScenarioClock
                            ? $"{run.CurrentLabel} — {FormatDuration(ms: run.ScenarioRemainingSeconds * 1000.0)} left"
                            : run.CurrentLabel;
                widgets.Info.text = $"{run.Completed}/{run.Total}  {state}";
                widgets.Info.tooltip = string.IsNullOrEmpty(value: run.LastLine) ? state : $"last: {run.LastLine}";
                widgets.Stop.SetEnabled(value: run.IsActive && !run.StopRequested && !BenchmarkProgress.StopRequested);
            }
        }

        private void RefreshHistory()
        {
            if (_historyList == null) return;

            _historyList.Clear();
            _historyList.Add(child: Header(title: "History", subtitle: "Past benchmark runs grouped by model."));
            List<RunEntry> runs = GameCreationBenchmarkLauncher.ListRuns();
            if (runs.Count == 0)
            {
                _historyList.Add(child: Info(text: "No runs yet. Run a benchmark to see history here."));
                return;
            }

            List<string> modelIds = runs.Select(r => r.Summary.ModelId).Distinct().ToList();
            RunEntry best = runs.Where(r => r.Summary.HasGradedScenarios).OrderByDescending(r => r.Summary.SuiteBase)
                .FirstOrDefault();
            _historyList.Add(child: Info(text: best == null
                ? $"{runs.Count} run(s), {modelIds.Count} model(s). No run has a graded scenario."
                : $"{runs.Count} run(s), {modelIds.Count} model(s). Best: {best.Summary.ModelId} ({Inv(v: best.Summary.SuiteBase)})"));

            VisualElement toolbar = Row();
            toolbar.style.justifyContent = Justify.FlexEnd;
            toolbar.style.marginTop = 2;
            toolbar.style.marginBottom = 6;

            ToolbarButton collapseAll = new(() =>
            {
                foreach (string id in modelIds) _collapsedModels.Add(item: id);

                RefreshHistory();
            })
            {
                text = "Collapse all",
                tooltip = "Collapse every model's run list"
            };
            collapseAll.style.width = 90;
            collapseAll.style.fontSize = 11;
            toolbar.Add(child: collapseAll);

            ToolbarButton expandAll = new(() =>
            {
                _collapsedModels.Clear();
                RefreshHistory();
            })
            {
                text = "Expand all",
                tooltip = "Expand every model's run list"
            };
            expandAll.style.width = 90;
            expandAll.style.fontSize = 11;
            expandAll.style.marginLeft = 4;
            toolbar.Add(child: expandAll);

            ToolbarButton clearAll = new(() =>
            {
                if (EditorUtility.DisplayDialog(title: "Clear benchmark history",
                        message: "Delete ALL benchmark runs? This removes every saved report and cannot be undone.",
                        ok: "Delete all", cancel: "Cancel"))
                {
                    GameCreationBenchmarkLauncher.DeleteAllRuns();
                    RefreshHistory();
                    RefreshCompare();
                }
            })
            {
                text = "Clear all",
                tooltip = "Delete every saved benchmark report"
            };
            clearAll.style.width = 90;
            clearAll.style.fontSize = 11;
            clearAll.style.marginLeft = 4;
            toolbar.Add(child: clearAll);

            _historyList.Add(child: toolbar);

            foreach (IGrouping<string, RunEntry> group in runs.GroupBy(r => r.Summary.ModelId)
                         .OrderByDescending(g => g.Max(r => r.Summary.RunId)))
            {
                bool collapsed = _collapsedModels.Contains(item: group.Key);
                VisualElement modelSection = Section(title: null);

                VisualElement header = Row();
                header.style.marginTop = 0;
                header.RegisterCallback<MouseUpEvent>(evt =>
                {
                    if (evt.button == 0) ToggleModelSection(modelId: group.Key);
                });
                Button toggle = new(() => ToggleModelSection(modelId: group.Key)) { text = collapsed ? ">" : "v" };
                toggle.style.width = 22;
                toggle.RegisterCallback<MouseUpEvent>(evt => evt.StopPropagation());
                header.Add(child: toggle);
                header.Add(child: LabelBold(text: $"{group.Key} ({group.Count()})"));
                modelSection.Add(child: header);

                if (!collapsed)
                    foreach (RunEntry entry in group.OrderByDescending(r => r.Summary.RunId))
                        modelSection.Add(child: RunRow(entry: entry));

                _historyList.Add(child: modelSection);
            }
        }

        private void ToggleModelSection(string modelId)
        {
            if (!_collapsedModels.Remove(item: modelId)) _collapsedModels.Add(item: modelId);

            RefreshHistory();
        }

        private VisualElement RunRow(RunEntry entry)
        {
            ModelSummary s = entry.Summary;
            VisualElement wrap = new();
            wrap.style.marginBottom = 6;
            wrap.style.paddingBottom = 6;
            wrap.style.borderBottomWidth = 1;
            wrap.style.borderBottomColor = new Color(r: 1f, g: 1f, b: 1f, a: 0.08f);

            VisualElement row = Row();
            row.style.minHeight = 30;
            row.RegisterCallback<MouseUpEvent>(evt =>
            {
                if (evt.button == 0) ToggleRunDetails(jsonPath: entry.JsonPath);
            });

            Button expand = new(() => ToggleRunDetails(jsonPath: entry.JsonPath))
            {
                text = _expandedRuns.Contains(item: entry.JsonPath) ? "v" : ">"
            };
            expand.style.width = 28;
            expand.RegisterCallback<MouseUpEvent>(evt => evt.StopPropagation());
            row.Add(child: expand);
            // The model name is the group header above, so the row stays compact: date, score, then ONE
            // flexible stats label that grows to fill and truncates — never overlapping the columns.
            row.Add(child: FixedLabel(text: FormatRunDate(runId: s.RunId), width: 104));
            VisualElement bar = ScoreBar(score: s.SuiteBase, width: 60);
            bar.style.flexShrink = 0;
            row.Add(child: bar);
            string speed = s.TotalCompletionTokens > 0 ? $"{Inv(v: s.TokensPerSecond)} tok/s" : "tok/s n/a";
            Label stats = Ellipsis(l: Muted(
                text:
                $"reps {s.Repetitions}  ·  P{s.Pass}/PA{s.Partial}/F{s.Fail}  ·  {FormatTokens(tokens: s.TotalTokens)}  ·  {speed}" +
                (string.IsNullOrEmpty(value: s.ReasoningEffort) ? "" : $"  ·  effort {s.ReasoningEffort}")));
            stats.style.flexGrow = 1;
            stats.style.marginLeft = 6;
            row.Add(child: stats);

            Button open = new(() => GameCreationBenchmarkLauncher.OpenReport(path: entry.MdPath)) { text = "Open" };
            open.RegisterCallback<MouseUpEvent>(evt => evt.StopPropagation());
            row.Add(child: open);
            Button delete = new(() =>
            {
                if (EditorUtility.DisplayDialog(title: "Delete run",
                        message:
                        $"Delete this benchmark report?\n\n{s.ModelId} - {FormatRunDate(runId: s.RunId)} ({Inv(v: s.SuiteBase)}/100)",
                        ok: "Delete", cancel: "Cancel"))
                {
                    GameCreationBenchmarkLauncher.DeleteRun(entry: entry);
                    RefreshHistory();
                    RefreshCompare();
                }
            })
            {
                text = "Delete"
            };
            delete.RegisterCallback<MouseUpEvent>(evt => evt.StopPropagation());
            row.Add(child: delete);

            wrap.Add(child: row);
            if (_expandedRuns.Contains(item: entry.JsonPath)) wrap.Add(child: RunDetails(entry: entry));

            return wrap;
        }

        private void ToggleRunDetails(string jsonPath)
        {
            if (_expandedRuns.Contains(item: jsonPath))
                _expandedRuns.Remove(item: jsonPath);
            else
                _expandedRuns.Add(item: jsonPath);

            RefreshHistory();
        }

        private VisualElement RunDetails(RunEntry entry)
        {
            ModelSummary s = entry.Summary;
            VisualElement box = new();
            box.style.marginLeft = 32;
            box.style.marginTop = 4;

            if (s.GameFitOverall > 0 || s.Roles.Count > 0)
            {
                box.Add(child: Ellipsis(l: LabelBold(
                    text: $"Game-fitness {Inv(v: s.GameFitOverall)}/10 - best: {Fallback(value: s.BestRole)}")));
                foreach (KeyValuePair<string, double> role in s.Roles.OrderByDescending(r => r.Value))
                    box.Add(child: MetricBar(label: role.Key, value: role.Value, max: 10,
                        valueLabel: $"{Inv(v: role.Value)}/10  {RoleVerdictShort(rating: role.Value)}"));
            }

            box.Add(child: LabelBold(text: "Dimensions"));
            foreach (string dim in DimOrder)
                if (s.Dimensions.TryGetValue(key: dim, value: out double value))
                    box.Add(child: MetricBar(label: DimShort(dim: dim), value: value, max: 100,
                        valueLabel: Inv(v: value)));

            box.Add(child: Ellipsis(l: Muted(
                text:
                $"Bonus +{Inv(v: s.MeanEfficiencyBonus)} (tokens +{Inv(v: s.MeanTokenBonus)}, time +{Inv(v: s.MeanTimeBonus)})  " +
                $"tool-errors {Inv(v: s.ToolErrorRate * 100)}%  pass-rate {Inv(v: s.PassRate * 100)}%")));
            box.Add(child: Ellipsis(l: Muted(
                text:
                $"{s.TotalTokens} tokens ({(s.TotalCompletionTokens > 0 ? s.TotalCompletionTokens + " gen" : "gen n/a")})  " +
                $"{FormatDuration(ms: s.TotalLatencyMs)}  " +
                $"{(s.TotalCompletionTokens > 0 ? $"{Inv(v: s.TokensPerSecond)} tok/s client-turn" : "tok/s n/a (older report)")}")));
            box.Add(child: SceneThumbnails(entry: entry));
            return box;
        }

        private VisualElement SceneThumbnails(RunEntry entry)
        {
            VisualElement root = new();
            string dir = Path.GetDirectoryName(path: entry.MdPath);
            string stem = Path.GetFileNameWithoutExtension(path: entry.MdPath);
            if (string.IsNullOrEmpty(value: dir) || string.IsNullOrEmpty(value: stem) ||
                !Directory.Exists(path: dir)) return root;

            string[] pngs;
            try
            {
                // WHY: targets of one multi-target run share the run id, so a raw "<stem>_*.png" would also pick
                // up the images of a sibling whose stem extends this one.
                pngs = GameCreationBenchmarkLauncher.RunCompanionFiles(dir: dir, stem: stem)
                    .Where(f => f.EndsWith(value: ".png", comparisonType: StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            catch
            {
                return root;
            }

            if (pngs.Length == 0) return root;

            root.Add(child: LabelBold(text: $"Scene screenshots ({pngs.Length})"));
            VisualElement grid = new();
            grid.style.flexDirection = FlexDirection.Row;
            grid.style.flexWrap = Wrap.Wrap;
            grid.style.marginTop = 4;
            foreach (string png in pngs)
            {
                Texture2D tex = LoadThumb(path: png);
                VisualElement tile = new();
                tile.style.width = 150;
                tile.style.marginRight = 8;
                tile.style.marginBottom = 8;
                Image image = new() { image = tex, scaleMode = ScaleMode.ScaleToFit };
                image.style.width = 150;
                image.style.height =
                    tex != null
                        ? Mathf.Clamp(value: 150f * tex.height / Mathf.Max(a: 1, b: tex.width), min: 64f, max: 120f)
                        : 84f;
                image.style.backgroundColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.2f);
                image.RegisterCallback<MouseUpEvent>(_ => OpenImage(path: png));
                tile.Add(child: image);
                tile.Add(child: Ellipsis(l: Muted(text: ScenarioFromPng(png: png, stem: stem))));
                grid.Add(child: tile);
            }

            root.Add(child: grid);
            return root;
        }

        private void RefreshCompare()
        {
            if (_compareList == null) return;

            List<RunEntry> latest = LatestRunsByModel();
            if (!_compareSelectionInitialized)
            {
                foreach (RunEntry run in latest) _selectedModels.Add(item: run.Summary.ModelId);

                _compareSelectionInitialized = true;
            }

            _compareList.Clear();
            foreach (RunEntry run in latest)
            {
                string model = run.Summary.ModelId;
                VisualElement row = Row();
                row.style.paddingTop = 2;
                row.style.paddingBottom = 2;

                Toggle toggle = new()
                {
                    value = _selectedModels.Contains(item: model)
                };
                toggle.style.flexShrink = 0;
                toggle.RegisterValueChangedCallback(evt =>
                {
                    if (evt.newValue)
                        _selectedModels.Add(item: model);
                    else
                        _selectedModels.Remove(item: model);

                    RefreshPinnedDropdown(latest: latest);
                });

                Label name = Ellipsis(l: new Label(text: model));
                name.tooltip = model;
                name.style.flexGrow = 1;
                name.style.marginLeft = 4;
                name.style.color = new Color(r: 0.86f, g: 0.87f, b: 0.90f);

                Label meta =
                    Ellipsis(l: Muted(
                        text:
                        $"{Inv(v: run.Summary.SuiteBase)} · reps {run.Summary.Repetitions} · {FormatRunDate(runId: run.Summary.RunId)}"));
                meta.style.flexShrink = 0;
                meta.style.width = 150;
                meta.style.unityTextAlign = TextAnchor.MiddleRight;
                meta.style.color = new Color(r: 0.58f, g: 0.60f, b: 0.64f);

                row.Add(child: toggle);
                row.Add(child: name);
                row.Add(child: meta);
                _compareList.Add(child: row);
            }

            if (latest.Count == 0) _compareList.Add(child: Info(text: "No parseable benchmark JSON reports found."));

            RefreshPinnedDropdown(latest: latest);
        }

        private void RefreshPinnedDropdown(List<RunEntry> latest)
        {
            if (_pinnedDropdown == null) return;

            string previous = _pinnedDropdown.value;
            List<string> choices = new() { NonePinned };
            choices.AddRange(collection: latest.Select(r => r.Summary.ModelId)
                .Where(m => _selectedModels.Contains(item: m)));
            _pinnedDropdown.choices = choices;
            _pinnedDropdown.SetValueWithoutNotify(newValue: choices.Contains(item: previous) ? previous : NonePinned);
        }

        private void BuildSelectedComparison()
        {
            List<ModelSummary> selected = LatestRunsByModel()
                .Where(r => _selectedModels.Contains(item: r.Summary.ModelId))
                .Select(r => r.Summary)
                .ToList();
            if (selected.Count == 0)
            {
                _comparisonStatus.text = "Select at least one model.";
                return;
            }

            string pinned = _pinnedDropdown.value == NonePinned ? null : _pinnedDropdown.value;
            string md = GameCreationBenchmarkLauncher.WriteComparison(
                root: GameCreationBenchmarkLauncher.ResultsRoot(), models: selected, pinnedModelId: pinned);
            _comparisonStatus.text = $"Wrote {md}";
            RefreshComparisonPreview();
        }

        private void RefreshComparisonPreview()
        {
            if (_comparisonPreview == null) return;

            _comparisonPreview.Clear();
            _comparisonPreview.Add(child: LabelBold(text: "COMPARISON.svg"));
            string svg = Path.Combine(path1: GameCreationBenchmarkLauncher.ResultsRoot(), path2: "COMPARISON.svg");
            if (!File.Exists(path: svg))
            {
                _comparisonPreview.Add(child: Muted(text: "No COMPARISON.svg yet."));
                return;
            }

            _comparisonPreview.Add(child: Muted(text: svg));
            _comparisonPreview.Add(child: new Button(() => EditorUtility.RevealInFinder(path: svg))
                { text = "Reveal SVG" });
        }

        private void RefreshModels()
        {
            if (_modelsRows == null) return;

            List<RunEntry> latest = LatestRunsByModel();
            double maxSpeed = latest.Count == 0 ? 0 : latest.Max(r => r.Summary.TokensPerSecond);
            List<RunEntry> ranked = SortModelRuns(runs: latest).ToList();

            _modelsRows.Clear();
            if (ranked.Count == 0)
            {
                _modelsRows.Add(child: Info(text: "No parseable benchmark JSON reports found."));
                return;
            }

            int rank = 0;
            for (int i = 0; i < ranked.Count; i++)
                _modelsRows.Add(child: ModelLeaderboardRow(
                    rank: ranked[index: i].Summary.HasGradedScenarios ? ++rank : 0, entry: ranked[index: i],
                    maxSpeed: maxSpeed));
        }

        private IEnumerable<RunEntry> SortModelRuns(IEnumerable<RunEntry> runs)
        {
            // WHY: a run without a graded scenario (a dead provider route) has zero numbers that are not results;
            // it is listed after every ranked run, unranked.
            IOrderedEnumerable<RunEntry> graded = runs.OrderByDescending(r => r.Summary.HasGradedScenarios);
            IOrderedEnumerable<RunEntry> ordered = _modelSort switch
            {
                "Speed" => graded.ThenByDescending(r => r.Summary.TokensPerSecond),
                "Pass-rate" => graded.ThenByDescending(r => r.Summary.PassRate),
                "Game-fit" => graded.ThenByDescending(r => r.Summary.GameFitOverall),
                _ => graded.ThenByDescending(r => r.Summary.SuiteBase)
            };

            return ordered
                .ThenByDescending(r => r.Summary.SuiteBase)
                .ThenBy(r => r.Summary.ModelId);
        }

        private VisualElement ModelLeaderboardRow(int rank, RunEntry entry, double maxSpeed)
        {
            ModelSummary s = entry.Summary;
            (double percent, string valueLabel) = ModelMetricValue(s: s, maxSpeed: maxSpeed);

            VisualElement row = Row();
            row.style.minHeight = 38;
            row.style.paddingTop = 5;
            row.style.paddingBottom = 5;
            row.style.borderBottomWidth = 1;
            row.style.borderBottomColor = new Color(r: 1f, g: 1f, b: 1f, a: 0.06f);

            row.Add(child: FixedLabel(text: rank > 0 ? rank.ToString() : "–", width: 30, bold: true));
            Label model = FixedLabel(text: s.ModelId, width: 230, bold: rank == 1);
            model.style.flexShrink = 1;
            row.Add(child: model);

            VisualElement bar = new();
            bar.style.width = 210;
            bar.style.height = 20;
            bar.style.marginRight = 8;
            bar.style.backgroundColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.28f);
            VisualElement fill = new();
            fill.style.height = Length.Percent(value: 100);
            fill.style.width = Length.Percent(value: Mathf.Clamp(value: (float)percent, min: 0f, max: 100f));
            fill.style.backgroundColor = ScoreColor(score: percent);
            bar.Add(child: fill);
            row.Add(child: bar);

            Label value = FixedLabel(text: valueLabel, width: 90, bold: true);
            value.style.color = ScoreColor(score: percent);
            row.Add(child: value);

            string speed = s.TotalCompletionTokens > 0 ? $"{Inv(v: s.TokensPerSecond)} tok/s" : "tok/s n/a";
            Label stats = FixedLabel(text: s.HasGradedScenarios
                    ? $"score {Inv(v: s.SuiteBase)} | {speed} | pass {Inv(v: s.PassRate * 100)}% | fit {Inv(v: s.GameFitOverall)}/10 | reps {s.Repetitions}"
                    : $"{BenchmarkReportFormatter.NoGradedScenarios} (dead route or every result excluded) | reps {s.Repetitions}",
                width: 420);
            stats.style.flexGrow = 1;
            stats.style.flexShrink = 1;
            row.Add(child: stats);
            return row;
        }

        private (double Percent, string Label) ModelMetricValue(ModelSummary s, double maxSpeed)
        {
            if (!s.HasGradedScenarios && _modelSort != "Speed") return (0, "n/a");

            return _modelSort switch
            {
                "Speed" => (maxSpeed <= 0 ? 0 : s.TokensPerSecond / maxSpeed * 100.0,
                    $"{Inv(v: s.TokensPerSecond)} tok/s"),
                "Pass-rate" => (s.PassRate * 100.0, $"{Inv(v: s.PassRate * 100)}%"),
                "Game-fit" => (s.GameFitOverall * 10.0, $"{Inv(v: s.GameFitOverall)}/10"),
                _ => (s.SuiteBase, Inv(v: s.SuiteBase))
            };
        }

        private List<RunEntry> LatestRunsByModel()
        {
            return GameCreationBenchmarkLauncher.ListRuns()
                .GroupBy(r => r.Summary.ModelId)
                .Select(g => g.OrderByDescending(r => r.Summary.RunId).First())
                .OrderByDescending(r => r.Summary.SuiteBase)
                .ThenBy(r => r.Summary.ModelId)
                .ToList();
        }

        private string BuildGroups()
        {
            return GameCreationBenchmarkLauncher.GroupsCsv(
                g1: _runG1, g2: _runG2, g3: _runG3, g4: _runG4, g5: _runG5, g6: _runG6, g7: _runG7, g8: _runG8);
        }

        private void LoadPrefs()
        {
            _overrideConnection =
                EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefOverride, defaultValue: false);
            _model = EditorPrefs.GetString(key: GameCreationBenchmarkLauncher.PrefModel, defaultValue: "");
            _baseUrl = EditorPrefs.GetString(key: GameCreationBenchmarkLauncher.PrefBaseUrl, defaultValue: "");
            _streamingMode = EditorPrefs.GetInt(key: GameCreationBenchmarkLauncher.PrefStreaming, defaultValue: 0);
            _nativeToolsMode = EditorPrefs.GetInt(key: GameCreationBenchmarkLauncher.PrefNativeTools, defaultValue: 0);
            _runG2 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG2, defaultValue: true);
            _runG1 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG1, defaultValue: true);
            _runG3 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG3, defaultValue: true);
            _runG4 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG4, defaultValue: true);
            _runG5 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG5, defaultValue: true);
            _runG6 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG6, defaultValue: false);
            _runG7 = EditorPrefs.GetBool(key: GameCreationBenchmarkLauncher.PrefG7, defaultValue: false);
            _runG8 = GameCreationBenchmarkLauncher.LoadSavedG8Preference();
            _reps = Mathf.Clamp(value: EditorPrefs.GetInt(key: GameCreationBenchmarkLauncher.PrefReps, defaultValue: 1),
                min: 1, max: 5);
            _retries = Mathf.Clamp(
                value: EditorPrefs.GetInt(key: GameCreationBenchmarkLauncher.PrefRetries, defaultValue: 1), min: 0,
                max: 3);
            _timeoutSeconds = Mathf.Max(a: 0,
                b: EditorPrefs.GetInt(key: GameCreationBenchmarkLauncher.PrefTimeout, defaultValue: 0));
            LoadTargets();
        }

        private void Persist()
        {
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefOverride, value: _overrideConnection);
            EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefModel, value: _model);
            EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefBaseUrl, value: _baseUrl);
            EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefStreaming, value: _streamingMode);
            EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefNativeTools, value: _nativeToolsMode);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG2, value: _runG2);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG1, value: _runG1);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG3, value: _runG3);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG4, value: _runG4);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG5, value: _runG5);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG6, value: _runG6);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG7, value: _runG7);
            EditorPrefs.SetBool(key: GameCreationBenchmarkLauncher.PrefG8, value: _runG8);
            EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefReps, value: _reps);
            EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefRetries, value: _retries);
            EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefTimeout, value: _timeoutSeconds);
            EditorPrefs.SetInt(key: GameCreationBenchmarkLauncher.PrefParallel, value: _parallel);
            EditorPrefs.SetString(key: GameCreationBenchmarkLauncher.PrefReasoningEffort,
                value: _reasoningEffort ?? "");
            PersistTargets();
        }

        private void UpdateGroupWarning()
        {
            if (_groupWarning != null)
                _groupWarning.style.display =
                    _runG1 || _runG2 || _runG3 || _runG4 || _runG5 || _runG6 || _runG7 || _runG8
                        ? DisplayStyle.None
                        : DisplayStyle.Flex;
        }

        private static IntegerField IntField(string label, int value, int min, int max, Action<int> changed)
        {
            IntegerField field = new(label: label) { value = value };
            field.RegisterValueChangedCallback(evt =>
            {
                int next = Mathf.Clamp(value: evt.newValue, min: min, max: max);
                if (next != evt.newValue) field.SetValueWithoutNotify(newValue: next);

                changed(obj: next);
            });
            return field;
        }

        private static DropdownField ModeDropdown(string label, int value, Action<int> changed)
        {
            DropdownField field = new(label: label, choices: ConnModeOptions.ToList(),
                defaultIndex: Mathf.Clamp(value: value, min: 0, max: ConnModeOptions.Length - 1));
            field.RegisterValueChangedCallback(evt =>
            {
                int index = ConnModeOptions.ToList().IndexOf(item: evt.newValue);
                changed(obj: index < 0 ? 0 : index);
            });
            return field;
        }

        private static VisualElement Header(string title, string subtitle)
        {
            VisualElement header = new();
            header.style.paddingLeft = 12;
            header.style.paddingRight = 12;
            header.style.paddingTop = 10;
            header.style.paddingBottom = 6;
            Label h = LabelBold(text: title);
            h.style.fontSize = 16;
            header.Add(child: h);
            header.Add(child: Muted(text: subtitle));
            return header;
        }

        private static VisualElement Section(string title)
        {
            VisualElement section = new();
            StyleSection(element: section);
            if (!string.IsNullOrEmpty(value: title)) section.Add(child: LabelBold(text: title));

            return section;
        }

        private static void StyleSection(VisualElement element)
        {
            element.style.marginLeft = 10;
            element.style.marginRight = 10;
            element.style.marginTop = 8;
            element.style.paddingLeft = 10;
            element.style.paddingRight = 10;
            element.style.paddingTop = 8;
            element.style.paddingBottom = 8;
            element.style.backgroundColor = new Color(r: 0.19f, g: 0.19f, b: 0.22f);
            element.style.borderTopWidth = 1;
            element.style.borderBottomWidth = 1;
            element.style.borderLeftWidth = 1;
            element.style.borderRightWidth = 1;
            element.style.borderTopColor = new Color(r: 1f, g: 1f, b: 1f, a: 0.08f);
            element.style.borderBottomColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.35f);
            element.style.borderLeftColor = new Color(r: 1f, g: 1f, b: 1f, a: 0.08f);
            element.style.borderRightColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.35f);
        }

        private static VisualElement Row()
        {
            VisualElement row = new();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.marginTop = 3;
            row.style.marginBottom = 3;
            return row;
        }

        private static Label LabelBold(string text)
        {
            Label label = new(text: text);
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.color = new Color(r: 0.88f, g: 0.89f, b: 0.91f);
            return label;
        }

        private static Label Muted(string text)
        {
            Label label = new(text: text);
            label.style.color = new Color(r: 0.66f, g: 0.68f, b: 0.72f);
            label.style.whiteSpace = WhiteSpace.Normal;
            return label;
        }

        private static Label Ellipsis(Label l)
        {
            l.style.whiteSpace = WhiteSpace.NoWrap;
            l.style.overflow = Overflow.Hidden;
            l.style.textOverflow = TextOverflow.Ellipsis;
            l.style.flexShrink = 1;
            return l;
        }

        private static Label Info(string text)
        {
            Label label = Muted(text: text);
            label.style.marginLeft = 10;
            label.style.marginRight = 10;
            label.style.marginTop = 8;
            return label;
        }

        private static Label FixedLabel(string text, float width, bool bold = false)
        {
            Label label = Ellipsis(l: bold ? LabelBold(text: text) : Muted(text: text));
            label.style.width = width;
            label.style.flexShrink = 0;
            label.tooltip = text;
            return label;
        }

        private static VisualElement ScoreBar(double score, float width)
        {
            VisualElement box = new();
            box.style.width = width;
            box.style.height = 18;
            box.style.marginRight = 6;
            box.style.backgroundColor = new Color(r: 0f, g: 0f, b: 0f, a: 0.25f);
            VisualElement fill = new();
            fill.style.height = Length.Percent(value: 100);
            fill.style.width = Length.Percent(value: Mathf.Clamp(value: (float)score, min: 0f, max: 100f));
            fill.style.backgroundColor = ScoreColor(score: score);
            box.Add(child: fill);
            Label text = new(text: Inv(v: score));
            text.style.position = Position.Absolute;
            text.style.left = 5;
            text.style.top = 1;
            text.style.unityFontStyleAndWeight = FontStyle.Bold;
            text.style.color = Color.white;
            box.Add(child: text);
            return box;
        }

        private static VisualElement MetricBar(string label, double value, double max, string valueLabel)
        {
            VisualElement row = Row();
            row.Add(child: FixedLabel(text: label, width: 150));
            double pct = max <= 0 ? 0 : value / max * 100.0;
            row.Add(child: ScoreBar(score: pct, width: 150));
            Label valueText = Ellipsis(l: Muted(text: valueLabel));
            valueText.style.flexGrow = 1;
            row.Add(child: valueText);
            return row;
        }

        private Texture2D LoadThumb(string path)
        {
            if (_thumbs.TryGetValue(key: path, value: out Texture2D cached)) return cached;

            try
            {
                byte[] bytes = File.ReadAllBytes(path: path);
                Texture2D tex = new(width: 2, height: 2);
                if (tex.LoadImage(data: bytes))
                {
                    _thumbs[key: path] = tex;
                    return tex;
                }

                DestroyImmediate(obj: tex);
            }
            catch
            {
                // Ignore missing or invalid thumbnails.
            }

            _thumbs[key: path] = null;
            return null;
        }

        private void OnDisable()
        {
            foreach (Texture2D tex in _thumbs.Values)
                if (tex != null)
                    DestroyImmediate(obj: tex);

            _thumbs.Clear();
        }

        private static void SetVisible(VisualElement element, bool visible)
        {
            if (element != null) element.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private static void OpenImage(string path)
        {
            try
            {
                Application.OpenURL(url: "file:///" + path.Replace(oldValue: "\\", newValue: "/"));
            }
            catch
            {
                EditorUtility.RevealInFinder(path: path);
            }
        }

        private static string ScenarioFromPng(string png, string stem)
        {
            string fn = Path.GetFileNameWithoutExtension(path: png);
            return fn.Length > stem.Length + 1 &&
                   fn.StartsWith(value: stem + "_", comparisonType: StringComparison.Ordinal)
                ? fn.Substring(startIndex: stem.Length + 1)
                : fn;
        }

        private static string DimShort(string dim)
        {
            return dim switch
            {
                "ToolCorrectness" => "Tools",
                "IntentSequence" => "Intent",
                "TaskCompletion" => "Task",
                "Determinism" => "Determ",
                "Reasoning" => "Reason",
                "InstructionAdherence" => "Instr",
                _ => dim
            };
        }

        private static string FormatTokens(long tokens)
        {
            return tokens >= 1000 ? $"{Inv(v: tokens / 1000.0)}k tok" : $"{tokens} tok";
        }

        private static string Inv(double v, string fmt = "0.#")
        {
            return v.ToString(format: fmt, provider: CultureInfo.InvariantCulture);
        }

        private static string FormatDuration(double ms)
        {
            double sec = ms / 1000.0;
            if (sec < 60) return $"{Inv(v: sec, fmt: "0")}s";

            int m = (int)(sec / 60);
            int s = (int)(sec % 60);
            return $"{m}m{s:00}s";
        }

        private static readonly string[] MonthAbbr =
            { "", "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

        // Compact, no-year run timestamp (e.g. "30 Jun · 14:57"). RunIds carry yyyyMMdd_HHmm; the year is
        // dropped so the date fits the narrow columns without truncation, staying easy to read.
        private static string FormatRunDate(string runId)
        {
            if (!string.IsNullOrEmpty(value: runId) && runId.Length == 15 && runId[index: 8] == '_')
            {
                string day = runId.Substring(startIndex: 6, length: 2);
                int mi = int.TryParse(s: runId.Substring(startIndex: 4, length: 2), result: out int mm) && mm >= 1 &&
                         mm <= 12
                    ? mm
                    : 0;
                return
                    $"{day} {MonthAbbr[mi]} · {runId.Substring(startIndex: 9, length: 2)}:{runId.Substring(startIndex: 11, length: 2)}";
            }

            return runId ?? "";
        }

        private static string RoleVerdictShort(double rating)
        {
            if (rating >= 8.0) return "Strong fit";

            if (rating >= 6.5) return "Usable";

            return rating >= 4.0 ? "Limited" : "Not suitable";
        }

        private static string Fallback(string value)
        {
            return string.IsNullOrWhiteSpace(value: value) ? "(none)" : value;
        }

        private static Color ScoreColor(double score)
        {
            if (score >= 75) return new Color(r: 0.30f, g: 0.72f, b: 0.40f);

            return score >= 50 ? new Color(r: 0.92f, g: 0.74f, b: 0.25f) : new Color(r: 0.86f, g: 0.36f, b: 0.34f);
        }
    }
}
