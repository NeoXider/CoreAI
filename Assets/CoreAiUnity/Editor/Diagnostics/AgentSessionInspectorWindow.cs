using System;
using System.Collections.Generic;
using System.IO;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Prompts;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Editor.Diagnostics
{
    /// <summary>
    /// Editor diagnostics window for inspecting the live context of a CoreAI agent role.
    /// </summary>
    public sealed class AgentSessionInspectorWindow : EditorWindow
    {
        private Vector2 _statsScroll;
        private Vector2 _sessionDetailScroll;
        private Vector2 _systemDetailScroll;
        private Vector2 _historyDetailScroll;
        private string[] _roleIds = Array.Empty<string>();
        private int _selectedRoleIndex;
        private int _detailViewIndex;
        private string _manualRoleId = "";
        private AgentSessionSnapshot _snapshot;
        private string _statsText = "";
        private string _sessionText = "No snapshot loaded.";
        private string _systemText = "No snapshot loaded.";
        private string _historyText = "No snapshot loaded.";

        private string _status =
            "Pick a role and inspect the live CoreAI container, or the active scene's serialized CoreAILifetimeScope in Edit Mode.";

        private double _nextKnownRolesRefreshTime;
        private int _modeIndex;
        private Vector2 _liveScroll;
        private string _liveTurnText = "";

        private static readonly string[] DetailViewLabels = { "Session", "System", "History" };
        private static readonly string[] ModeLabels = { "Saved", "Live turn" };

        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            Formatting = Formatting.Indented,
            Converters = new List<JsonConverter> { new StringEnumConverter() }
        };

        [MenuItem(itemName: "CoreAI/Agent Session Inspector")]
        public static void Open()
        {
            GetWindow<AgentSessionInspectorWindow>(title: "Agent Session Inspector");
        }

        private void OnEnable()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            RefreshRolesAndSnapshot();
        }

        private void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
        }

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            // Auto-refresh once the runtime container exists, so the user does not have to click Refresh manually.
            if (change == PlayModeStateChange.EnteredPlayMode || change == PlayModeStateChange.ExitingPlayMode)
                RefreshRolesAndSnapshot();
        }

        private void OnInspectorUpdate()
        {
            if (!Application.isPlaying || EditorApplication.timeSinceStartup < _nextKnownRolesRefreshTime) return;

            _nextKnownRolesRefreshTime = EditorApplication.timeSinceStartup + 1.0d;
            if (TryResolveInspector(inspector: out AgentSessionInspector inspector, error: out _) &&
                UpdateKnownRoles(knownRoles: inspector.GetKnownRoleIds()))
                Repaint();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField(label: "CoreAI Agent Session Inspector", style: EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(message: _status, type: MessageType.Info);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(disabled: _roleIds.Length == 0))
                {
                    int nextIndex = EditorGUILayout.Popup(label: "Known role", selectedIndex: _selectedRoleIndex,
                        displayedOptions: _roleIds);
                    if (nextIndex != _selectedRoleIndex)
                    {
                        _selectedRoleIndex = nextIndex;
                        if (_selectedRoleIndex >= 0 && _selectedRoleIndex < _roleIds.Length)
                            _manualRoleId = _roleIds[_selectedRoleIndex];

                        RefreshSnapshotOnly();
                        if (_modeIndex == 1) RefreshLiveTurnOnly();
                    }
                }

                if (GUILayout.Button(text: "Refresh", GUILayout.Width(width: 90)))
                {
                    RefreshRolesAndSnapshot();
                    if (_modeIndex == 1) RefreshLiveTurnOnly();
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                _manualRoleId = EditorGUILayout.TextField(label: "RoleId", text: _manualRoleId);
                bool changed = EditorGUI.EndChangeCheck();

                if (GUILayout.Button(text: "Inspect", GUILayout.Width(width: 90)) ||
                    (changed && Event.current.keyCode == KeyCode.Return))
                {
                    RefreshSnapshotOnly();
                    if (_modeIndex == 1) RefreshLiveTurnOnly();
                }
            }

            GUILayout.Space(pixels: 6);
            int nextMode =
                GUILayout.Toolbar(selected: Mathf.Clamp(value: _modeIndex, min: 0, max: ModeLabels.Length - 1),
                    texts: ModeLabels);
            if (nextMode != _modeIndex)
            {
                _modeIndex = nextMode;
                if (_modeIndex == 1) RefreshLiveTurnOnly();
            }

            GUILayout.Space(pixels: 4);
            if (_modeIndex == 1)
            {
                DrawLiveTurnGui();
                return;
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(text: "Copy stats", GUILayout.Width(width: 90)))
                    EditorGUIUtility.systemCopyBuffer = _statsText ?? "";

                if (GUILayout.Button(text: "Copy session", GUILayout.Width(width: 100)))
                    EditorGUIUtility.systemCopyBuffer = _sessionText ?? "";

                if (GUILayout.Button(text: "Copy system", GUILayout.Width(width: 100)))
                    EditorGUIUtility.systemCopyBuffer = _systemText ?? "";

                if (GUILayout.Button(text: "Copy history", GUILayout.Width(width: 100)))
                    EditorGUIUtility.systemCopyBuffer = _historyText ?? "";

                if (GUILayout.Button(text: "Copy stats+session", GUILayout.Width(width: 130)))
                    EditorGUIUtility.systemCopyBuffer = (_statsText ?? "") + "\n" + (_sessionText ?? "");

                using (new EditorGUI.DisabledScope(disabled: _snapshot == null))
                {
                    if (GUILayout.Button(text: "Copy JSON", GUILayout.Width(width: 90)))
                        EditorGUIUtility.systemCopyBuffer = _snapshot != null
                            ? SerializeSnapshotToJson(snapshot: _snapshot)
                            : "";
                }
            }

            float available = Mathf.Max(a: 120f, b: position.height - 220f);
            EditorGUILayout.LabelField(label: "Statistics", style: EditorStyles.boldLabel);
            _statsScroll = DrawTextPanel(text: _statsText, scroll: _statsScroll, height: available * 0.38f);
            GUILayout.Space(pixels: 4);
            _detailViewIndex = GUILayout.Toolbar(
                selected: Mathf.Clamp(value: _detailViewIndex, min: 0, max: DetailViewLabels.Length - 1),
                texts: DetailViewLabels);
            EditorGUILayout.LabelField(label: GetDetailTitle(), style: EditorStyles.boldLabel);
            Vector2 detailScroll = GetDetailScroll();
            detailScroll = DrawTextPanel(text: GetDetailText(), scroll: detailScroll, height: available * 0.62f);
            SetDetailScroll(scroll: detailScroll);
        }

        private string GetDetailTitle()
        {
            return _detailViewIndex switch
            {
                1 => "System prompt, memory tails, summary, and tools",
                2 => "History without system prompt messages",
                _ => "Session (what the model sees)"
            };
        }

        private string GetDetailText()
        {
            return _detailViewIndex switch
            {
                1 => _systemText,
                2 => _historyText,
                _ => _sessionText
            };
        }

        private Vector2 GetDetailScroll()
        {
            return _detailViewIndex switch
            {
                1 => _systemDetailScroll,
                2 => _historyDetailScroll,
                _ => _sessionDetailScroll
            };
        }

        private void SetDetailScroll(Vector2 scroll)
        {
            switch (_detailViewIndex)
            {
                case 1:
                    _systemDetailScroll = scroll;
                    break;
                case 2:
                    _historyDetailScroll = scroll;
                    break;
                default:
                    _sessionDetailScroll = scroll;
                    break;
            }
        }

        private Vector2 DrawTextPanel(string text, Vector2 scroll, float height)
        {
            GUIStyle textStyle = new(other: EditorStyles.textArea) { wordWrap = false, richText = false };
            string content = text ?? "";
            float width = Mathf.Max(a: 200f, b: position.width - 28f);
            float panelHeight = Mathf.Max(a: 1f, b: height);
            float contentHeight = Mathf.Max(a: panelHeight,
                b: textStyle.CalcHeight(content: new GUIContent(text: content), width: width));
            scroll.y = Mathf.Clamp(value: scroll.y, min: 0f, max: Mathf.Max(a: 0f, b: contentHeight - panelHeight));

            scroll = EditorGUILayout.BeginScrollView(scrollPosition: scroll, GUILayout.Height(height: panelHeight));
            EditorGUILayout.SelectableLabel(text: content, style: textStyle, GUILayout.ExpandWidth(expand: true),
                GUILayout.Height(height: contentHeight));
            EditorGUILayout.EndScrollView();
            return scroll;
        }

        public static string SerializeSnapshotToJson(AgentSessionSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(paramName: nameof(snapshot));

            return JsonConvert.SerializeObject(value: snapshot, settings: JsonSettings);
        }

        private void RefreshRolesAndSnapshot()
        {
            if (!TryResolveInspector(inspector: out AgentSessionInspector inspector, error: out string error))
            {
                if (!TryBuildEditModeContext(context: out EditModeInspectorContext editContext,
                        error: out string editError))
                {
                    _roleIds = Array.Empty<string>();
                    _selectedRoleIndex = 0;
                    _snapshot = null;
                    _statsText = "";
                    _sessionText = "";
                    _systemText = "";
                    _historyText = "";
                    _status = $"{error}\n{editError}";
                    Repaint();
                    return;
                }

                IReadOnlyList<string> editKnown = AgentSessionInspector.GetKnownRoleIds(
                    memoryPolicy: editContext.Policy,
                    promptsDefinition: editContext.PromptsDefinition);
                UpdateKnownRoles(knownRoles: editKnown);
                RefreshSnapshotOnly(context: editContext);
                return;
            }

            UpdateKnownRoles(knownRoles: inspector.GetKnownRoleIds());
            RefreshSnapshotOnly(inspector: inspector);
        }

        private void RefreshSnapshotOnly()
        {
            if (TryResolveInspector(inspector: out AgentSessionInspector inspector, error: out string error))
            {
                RefreshSnapshotOnly(inspector: inspector);
                return;
            }

            if (TryBuildEditModeContext(context: out EditModeInspectorContext editContext, error: out string editError))
            {
                RefreshSnapshotOnly(context: editContext);
                return;
            }

            _status = $"{error}\n{editError}";
            _snapshot = null;
            _statsText = "";
            _sessionText = "";
            _systemText = "";
            _historyText = "";
            Repaint();
        }

        private void RefreshSnapshotOnly(AgentSessionInspector inspector)
        {
            UpdateKnownRoles(knownRoles: inspector.GetKnownRoleIds());
            string roleId = string.IsNullOrWhiteSpace(value: _manualRoleId)
                ? _roleIds.Length > 0 ? _roleIds[_selectedRoleIndex] : ""
                : _manualRoleId.Trim();

            if (string.IsNullOrWhiteSpace(value: roleId))
            {
                _status = "No role id selected.";
                _snapshot = null;
                _statsText = "";
                _sessionText = "";
                _systemText = "";
                _historyText = "";
                Repaint();
                return;
            }

            try
            {
                _snapshot = inspector.Inspect(roleId: roleId);
                ApplySnapshotTexts();
                _status = $"Snapshot refreshed for role '{roleId}' via live container.";
            }
            catch (Exception ex)
            {
                _status = $"Inspect failed for role '{roleId}'.";
                _snapshot = null;
                _statsText = "";
                _sessionText = ex.ToString();
                _systemText = ex.ToString();
                _historyText = ex.ToString();
            }

            Repaint();
        }

        private void RefreshSnapshotOnly(EditModeInspectorContext context)
        {
            UpdateKnownRoles(knownRoles: AgentSessionInspector.GetKnownRoleIds(memoryPolicy: context.Policy,
                promptsDefinition: context.PromptsDefinition));
            string roleId = string.IsNullOrWhiteSpace(value: _manualRoleId)
                ? _roleIds.Length > 0 ? _roleIds[_selectedRoleIndex] : ""
                : _manualRoleId.Trim();

            if (string.IsNullOrWhiteSpace(value: roleId))
            {
                _status = "No role id selected.";
                _snapshot = null;
                _statsText = "";
                _sessionText = "";
                _systemText = "";
                _historyText = "";
                Repaint();
                return;
            }

            try
            {
                _snapshot = AgentSessionInspector.InspectSerializedInputs(
                    roleId: roleId,
                    settings: context.Settings,
                    promptsDefinition: context.PromptsDefinition,
                    memoryPolicy: context.Policy,
                    memoryStore: context.MemoryStore,
                    summaryStore: context.SummaryStore,
                    fallbackSystemPrompts: context.FallbackSystemPrompts);
                ApplySnapshotTexts();
                _status =
                    $"Snapshot refreshed for role '{roleId}' via edit-mode (serialized scene) from '{context.ScopeName}'.";
            }
            catch (Exception ex)
            {
                _status = $"Edit-mode inspect failed for role '{roleId}'.";
                _snapshot = null;
                _statsText = "";
                _sessionText = ex.ToString();
                _systemText = ex.ToString();
                _historyText = ex.ToString();
            }

            Repaint();
        }

        private void ApplySnapshotTexts()
        {
            _statsText = _snapshot?.ToStatsText() ?? "";
            _sessionText = _snapshot?.ToSessionText() ?? "";
            _systemText = _snapshot?.ToSystemPromptText() ?? "";
            _historyText = _snapshot?.ToHistoryText() ?? "";
        }

        private void DrawLiveTurnGui()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(text: "Refresh live turn", GUILayout.Width(width: 140))) RefreshLiveTurnOnly();

                if (GUILayout.Button(text: "Copy live turn", GUILayout.Width(width: 120)))
                    EditorGUIUtility.systemCopyBuffer = _liveTurnText ?? "";
            }

            EditorGUILayout.HelpBox(
                message: "Live turn shows the latest in-flight or completed turn from the agent turn-trace sink " +
                         "(composed prompt, tool calls, assistant text, status, and timing). Unlike Saved, it does " +
                         "not depend on persisted chat history, so mid-turn and failed turns are visible.",
                type: MessageType.None);

            float available = Mathf.Max(a: 160f, b: position.height - 240f);
            EditorGUILayout.LabelField(label: "Latest turn trace", style: EditorStyles.boldLabel);
            _liveScroll = DrawTextPanel(text: _liveTurnText, scroll: _liveScroll, height: available);
        }

        private void RefreshLiveTurnOnly()
        {
            string roleId = string.IsNullOrWhiteSpace(value: _manualRoleId)
                ? _roleIds.Length > 0 ? _roleIds[_selectedRoleIndex] : ""
                : _manualRoleId.Trim();

            if (string.IsNullOrWhiteSpace(value: roleId))
            {
                _liveTurnText = "No role id selected.";
                Repaint();
                return;
            }

            if (!TryResolveTraceReader(reader: out IAgentTurnTraceReader reader, error: out string error))
            {
                _liveTurnText = $"Live trace unavailable.\n{error}";
                Repaint();
                return;
            }

            if (!reader.TryGetLatestTrace(roleId: roleId, trace: out AgentTurnTrace trace) || trace == null)
            {
                _liveTurnText = $"No turn recorded yet for role '{roleId}'.\n" +
                                "Trigger an agent turn for this role, then click Refresh live turn.";
                Repaint();
                return;
            }

            _liveTurnText = FormatLiveTurn(trace: trace);
            Repaint();
        }

        private static bool TryResolveTraceReader(out IAgentTurnTraceReader reader, out string error)
        {
            reader = null;
            error = "";

            if (!Application.isPlaying)
            {
                error = "Not in Play Mode. Live turn traces are only available from the running container.";
                return false;
            }

            LifetimeScope[] scopes = FindObjectsByType<LifetimeScope>(
                findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);
            if (scopes == null || scopes.Length == 0)
            {
                error = "No VContainer LifetimeScope found in the loaded scenes.";
                return false;
            }

            foreach (LifetimeScope scope in scopes)
            {
                if (scope == null || scope.Container == null) continue;

                try
                {
                    if (scope.Container.TryResolve(type: typeof(IAgentTurnTraceReader),
                            resolved: out object resolved) &&
                        resolved is IAgentTurnTraceReader found)
                    {
                        reader = found;
                        return true;
                    }

                    if (scope.Container.TryResolve(type: typeof(IAgentTurnTraceSink), resolved: out object sink) &&
                        sink is IAgentTurnTraceReader readerSink)
                    {
                        reader = readerSink;
                        return true;
                    }
                }
                catch (Exception)
                {
                    // Scope without the reader registered — keep scanning.
                }
            }

            error = "The active container registers no readable turn-trace sink (a NullAgentTurnTraceSink " +
                    "is the default). Register an InMemoryAgentTurnTraceSink (or any IAgentTurnTraceReader) " +
                    "to capture live turns.";
            return false;
        }

        private static string FormatLiveTurn(AgentTurnTrace trace)
        {
            System.Text.StringBuilder sb = new();
            sb.AppendLine(value: "CoreAI Live Turn");
            sb.AppendLine(value: "================");
            sb.AppendLine(value: $"RoleId: {trace.RoleId}");
            sb.AppendLine(value: $"TraceId: {trace.TraceId}");
            sb.AppendLine(value: $"Status: {trace.Status}");
            sb.AppendLine(value: $"Model: {EmptyLabel(value: trace.Model)}");

            string recordedAt = trace.RecordedAtUtcTicks > 0
                ? new DateTime(ticks: trace.RecordedAtUtcTicks, kind: DateTimeKind.Utc).ToLocalTime()
                    .ToString(format: "yyyy-MM-dd HH:mm:ss")
                : "(unknown)";
            sb.AppendLine(value: $"Recorded at: {recordedAt}");
            sb.AppendLine(
                value:
                $"Tokens: prompt {trace.PromptTokens}, completion {trace.CompletionTokens}, total {trace.TotalTokens}");
            if (trace.CacheReadTokens > 0 || trace.CacheWriteTokens > 0)
                sb.AppendLine(value: $"Cache tokens: read {trace.CacheReadTokens}, write {trace.CacheWriteTokens}");

            sb.AppendLine(value: $"Chat history messages: {trace.ChatHistoryMessageCount}");
            sb.AppendLine();

            sb.AppendLine(value: "User Prompt");
            sb.AppendLine(value: "-----------");
            sb.AppendLine(value: EmptyLabel(value: trace.UserPayload));
            sb.AppendLine();

            sb.AppendLine(value: "Tool Calls");
            sb.AppendLine(value: "----------");
            if (trace.ToolCalls == null || trace.ToolCalls.Count == 0)
                sb.AppendLine(value: "(none)");
            else
                for (int i = 0; i < trace.ToolCalls.Count; i++)
                {
                    AgentTurnToolCallTrace call = trace.ToolCalls[index: i];
                    string outcome = call.Success ? "ok" : "FAILED";
                    sb.AppendLine(
                        value:
                        $"{i + 1}. {call.Name} [{outcome}] ({call.DurationMs:0.#} ms, source={EmptyLabel(value: call.Source)})");
                    sb.AppendLine(value: $"   {EmptyLabel(value: call.Detail)}");
                }

            sb.AppendLine();
            if (trace.ReasoningChars > 0)
            {
                sb.AppendLine(value: $"Reasoning ({trace.ReasoningChars} chars, never sent back to the model)");
                sb.AppendLine(value: "---------");
                sb.AppendLine(value: trace.ReasoningText.Length > 0
                    ? trace.ReasoningText
                    : "(text not kept: TraceReasoningMaxChars is 0)");
                sb.AppendLine();
            }

            sb.AppendLine(value: "Assistant Response");
            sb.AppendLine(value: "------------------");
            sb.AppendLine(value: EmptyLabel(value: trace.AssistantResponse));

            if (!string.IsNullOrWhiteSpace(value: trace.Error))
            {
                sb.AppendLine();
                sb.AppendLine(value: "Error");
                sb.AppendLine(value: "-----");
                sb.AppendLine(value: trace.Error);
            }

            sb.AppendLine();
            sb.AppendLine(value: "System Prompt Preview");
            sb.AppendLine(value: "---------------------");
            sb.AppendLine(value: EmptyLabel(value: trace.SystemPromptPreview));

            return sb.ToString();
        }

        private static string EmptyLabel(string value)
        {
            return string.IsNullOrWhiteSpace(value: value) ? "(empty)" : value;
        }

        private static bool TryResolveInspector(out AgentSessionInspector inspector, out string error)
        {
            inspector = null;
            error = "";

            if (!Application.isPlaying)
            {
                error = "No live container: not in Play Mode.";
                return false;
            }

            // Resolve from ANY live VContainer scope that registered the inspector — not just the concrete
            // CoreAILifetimeScope type. Demos and games may boot CoreAI through their own scope; this finds
            // whichever container exposes AgentSessionInspector.
            LifetimeScope[] scopes = FindObjectsByType<LifetimeScope>(
                findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None);
            if (scopes == null || scopes.Length == 0)
            {
                error =
                    "No VContainer LifetimeScope found in the loaded scenes. Boot a scene that wires CoreAI, then click Refresh.";
                return false;
            }

            AgentSessionInspector bestInspector = null;
            int bestScore = int.MinValue;
            foreach (LifetimeScope scope in scopes)
            {
                if (scope == null || scope.Container == null) continue;

                try
                {
                    if (scope.Container.TryResolve(type: typeof(AgentSessionInspector),
                            resolved: out object resolved) &&
                        resolved is AgentSessionInspector found)
                    {
                        int score = ComputeInspectorCandidateScore(inspector: found,
                            scopeDepth: GetScopeDepth(transform: scope.transform));
                        if (bestInspector == null || score >= bestScore)
                        {
                            bestInspector = found;
                            bestScore = score;
                        }
                    }
                }
                catch (Exception)
                {
                    // Scope without the inspector registered — keep scanning.
                }
            }

            if (bestInspector != null)
            {
                inspector = bestInspector;
                return true;
            }

            error =
                "Found LifetimeScope(s) but none register AgentSessionInspector. Ensure the scene boots CoreAI (RegisterCorePortable) and is in Play Mode.";
            return false;
        }

        private static int ComputeInspectorCandidateScore(AgentSessionInspector inspector, int scopeDepth)
        {
            int roleCount = 0;
            try
            {
                roleCount = inspector?.GetKnownRoleIds()?.Count ?? 0;
            }
            catch (Exception)
            {
                roleCount = 0;
            }

            // Project child scopes commonly add game-specific agents/tools over the parent CoreAI scope.
            // Prefer the inspector with the richest role set; use hierarchy depth as a stable tie-breaker.
            return roleCount * 1000 + Mathf.Max(a: 0, b: scopeDepth);
        }

        private static int GetScopeDepth(Transform transform)
        {
            int depth = 0;
            while (transform != null)
            {
                depth++;
                transform = transform.parent;
            }

            return depth;
        }

        private static bool TryBuildEditModeContext(
            out EditModeInspectorContext context,
            out string error)
        {
            context = null;
            error = "";

            CoreAILifetimeScope scope = FindActiveSceneCoreAiScope();
            if (scope == null)
            {
                Scene activeScene = SceneManager.GetActiveScene();
                error = $"No serialized CoreAILifetimeScope found in the active scene '{activeScene.name}'.";
                return false;
            }

            SerializedObject serializedScope = new(obj: scope);
            CoreAISettingsAsset settings = ReadObjectReference<CoreAISettingsAsset>(
                serializedObject: serializedScope,
                propertyName: "coreAiSettings");
            settings ??= Resources.Load<CoreAISettingsAsset>(path: "CoreAISettings");
            if (settings == null)
            {
                error = "CoreAILifetimeScope has no CoreAISettingsAsset, and Resources/CoreAISettings was not found.";
                return false;
            }

            AgentPromptsManifest manifest = ReadObjectReference<AgentPromptsManifest>(
                serializedObject: serializedScope,
                propertyName: "agentPromptsManifest");
            AgentPromptsDefinition promptsDefinition = manifest != null ? manifest.ToDefinition() : null;

            string persistentRoot = CoreAiStorageRoot.CoreAiDirectory;
            context = new EditModeInspectorContext
            {
                ScopeName = scope.name,
                Settings = settings,
                PromptsDefinition = promptsDefinition,
                Policy = new AgentMemoryPolicy(),
                MemoryStore = new FileAgentMemoryStore(
                    rootDirectory: Path.Combine(path1: persistentRoot, path2: CoreAiPersistentPaths.AgentMemory)),
                SummaryStore = new FileConversationSummaryStore(
                    rootDirectory: Path.Combine(path1: persistentRoot,
                        path2: CoreAiPersistentPaths.ConversationSummaries)),
                FallbackSystemPrompts =
                    new ResourcesAgentSystemPromptProvider(resourcePathPrefix: "AgentPrompts/System")
            };
            return true;
        }

        private static CoreAILifetimeScope FindActiveSceneCoreAiScope()
        {
            Scene activeScene = SceneManager.GetActiveScene();
            CoreAILifetimeScope[] scopes = FindObjectsByType<CoreAILifetimeScope>(
                findObjectsInactive: FindObjectsInactive.Include,
                sortMode: FindObjectsSortMode.None);
            for (int i = 0; i < scopes.Length; i++)
            {
                CoreAILifetimeScope scope = scopes[i];
                if (scope != null && scope.gameObject.scene == activeScene) return scope;
            }

            return null;
        }

        private static T ReadObjectReference<T>(SerializedObject serializedObject, string propertyName)
            where T : UnityEngine.Object
        {
            SerializedProperty property = serializedObject.FindProperty(propertyPath: propertyName);
            return property?.objectReferenceValue as T;
        }

        private void ApplyRoleSelection()
        {
            if (_roleIds.Length == 0)
            {
                _selectedRoleIndex = 0;
                return;
            }

            _selectedRoleIndex = Mathf.Clamp(value: _selectedRoleIndex, min: 0, max: _roleIds.Length - 1);
            if (string.IsNullOrWhiteSpace(value: _manualRoleId))
            {
                _manualRoleId = _roleIds[_selectedRoleIndex];
                return;
            }

            for (int i = 0; i < _roleIds.Length; i++)
                if (string.Equals(a: _roleIds[i], b: _manualRoleId.Trim(), comparisonType: StringComparison.Ordinal))
                {
                    _selectedRoleIndex = i;
                    return;
                }
        }

        private bool UpdateKnownRoles(IReadOnlyList<string> knownRoles)
        {
            string[] next = ToArray(values: knownRoles);
            if (ArraysEqual(a: _roleIds, b: next)) return false;

            _roleIds = next;
            ApplyRoleSelection();
            return true;
        }

        private static bool ArraysEqual(string[] a, string[] b)
        {
            if (ReferenceEquals(objA: a, objB: b)) return true;

            if (a == null || b == null || a.Length != b.Length) return false;

            for (int i = 0; i < a.Length; i++)
                if (!string.Equals(a: a[i], b: b[i], comparisonType: StringComparison.Ordinal))
                    return false;

            return true;
        }

        private static string[] ToArray(IReadOnlyList<string> values)
        {
            if (values == null || values.Count == 0) return Array.Empty<string>();

            List<string> list = new(capacity: values.Count);
            for (int i = 0; i < values.Count; i++)
                if (!string.IsNullOrWhiteSpace(value: values[index: i]))
                    list.Add(item: values[index: i]);

            return list.ToArray();
        }

        private sealed class EditModeInspectorContext
        {
            public string ScopeName;
            public CoreAISettingsAsset Settings;
            public AgentPromptsDefinition PromptsDefinition;
            public AgentMemoryPolicy Policy;
            public FileAgentMemoryStore MemoryStore;
            public FileConversationSummaryStore SummaryStore;
            public IAgentSystemPromptProvider FallbackSystemPrompts;
        }
    }
}
