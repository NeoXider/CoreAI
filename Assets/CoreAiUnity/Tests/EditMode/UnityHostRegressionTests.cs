using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Editor;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Tests.EditMode
{
    public sealed class UnityHostRegressionTests
    {
        private readonly List<GameObject> _objects = new();
        private readonly List<IDisposable> _leases = new();
        private readonly List<Scene> _scenes = new();
        private CoreAISettingsAsset _settings;
        private Scene _previousScene;
        private string _sceneAssetFolder;

        [SetUp]
        public void SetUp()
        {
            CoreAi.Invalidate();
            _previousScene = SceneManager.GetActiveScene();
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureOffline();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAi.Invalidate();
            for (int i = _objects.Count - 1; i >= 0; i--)
                if (_objects[index: i] != null)
                    UnityEngine.Object.DestroyImmediate(obj: _objects[index: i]);

            foreach (IDisposable lease in _leases) lease.Dispose();

            _objects.Clear();
            _leases.Clear();
            if (_previousScene.IsValid() && _previousScene.isLoaded) SceneManager.SetActiveScene(scene: _previousScene);

            foreach (Scene scene in _scenes)
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.CloseScene(scene: scene, removeScene: true);

            _scenes.Clear();
            if (_sceneAssetFolder != null)
            {
                Assert.IsTrue(condition: _sceneAssetFolder.StartsWith(value: "Assets/__CoreAIHostRegression_",
                    comparisonType: StringComparison.Ordinal));
                Assert.IsTrue(condition: Guid.TryParseExact(
                    input: _sceneAssetFolder.Substring(startIndex: "Assets/__CoreAIHostRegression_".Length),
                    format: "N", result: out _));
                Assert.IsTrue(condition: AssetDatabase.DeleteAsset(path: _sceneAssetFolder),
                    message: "The fixture must remove only its uniquely owned temporary scene assets.");
                _sceneAssetFolder = null;
            }

            UnityEngine.Object.DestroyImmediate(obj: _settings);
            typeof(CoreAi).GetMethod(name: "ResetForSubsystemRegistration",
                    bindingAttr: BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(obj: null, parameters: null);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void Spawn_MissingParent_RejectsBeforeInstantiation(bool preserveWorld)
        {
            CoreAiWorldCommandExecutor executor = new(logger: new NullGameLogger());
            string name = Unique(label: "spawn");
            CoreAiWorldCommandEnvelope envelope =
                CoreAiWorldCommandEnvelope.Spawn(prefabKeyOrName: "empty", targetName: name, pos: Vector3.one);
            envelope.stringValue = Unique(label: "missing");
            envelope.worldPositionStays = preserveWorld;

            Assert.IsFalse(condition: Execute(executor: executor, envelope: envelope));
            Assert.IsNull(anObject: GameObject.Find(name: name));
            StringAssert.Contains(expected: "parent not found", actual: executor.LastErrorMessage);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void Change_MissingParent_LeavesEveryTransformFieldUnchanged(bool preserveWorld)
        {
            GameObject parent = Create(label: "parent");
            parent.transform.localScale = new Vector3(x: 2f, y: 3f, z: 4f);
            GameObject child = Create(label: "child");
            child.transform.SetParent(parent: parent.transform, worldPositionStays: false);
            child.transform.localPosition = new Vector3(x: 1f, y: 2f, z: 3f);
            child.transform.localRotation = Quaternion.Euler(x: 10f, y: 20f, z: 30f);
            child.transform.localScale = new Vector3(x: 0.5f, y: 0.75f, z: 1.25f);
            Vector3 position = child.transform.localPosition;
            Quaternion rotation = child.transform.localRotation;
            Vector3 scale = child.transform.localScale;
            CoreAiWorldCommandEnvelope envelope = new()
            {
                action = "change", targetName = child.name, stringValue = Unique(label: "missing"),
                worldPositionStays = preserveWorld, hasPosition = true, hasRotation = true, hasScale = true,
                x = 100f, y = 200f, z = 300f, fx = 50f, fy = 60f, fz = 70f, floatValue = 9f
            };
            CoreAiWorldCommandExecutor executor = new(logger: new NullGameLogger());

            Assert.IsFalse(condition: Execute(executor: executor, envelope: envelope));
            Assert.AreSame(expected: parent.transform, actual: child.transform.parent);
            Assert.AreEqual(expected: position, actual: child.transform.localPosition);
            Assert.AreEqual(expected: rotation, actual: child.transform.localRotation);
            Assert.AreEqual(expected: scale, actual: child.transform.localScale);
            StringAssert.Contains(expected: "parent not found", actual: executor.LastErrorMessage);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void Change_DescendantParent_RejectsBeforeTransformChanges(bool preserveWorld)
        {
            GameObject parent = Create(label: "cycle-parent");
            GameObject child = Create(label: "cycle-child");
            child.transform.SetParent(parent: parent.transform, worldPositionStays: false);
            CoreAiWorldCommandEnvelope envelope = new()
            {
                action = "change", targetName = parent.name, stringValue = child.name,
                worldPositionStays = preserveWorld, hasPosition = true, x = 100f
            };
            CoreAiWorldCommandExecutor executor = new(logger: new NullGameLogger());

            Assert.IsFalse(condition: Execute(executor: executor, envelope: envelope));
            Assert.IsNull(anObject: parent.transform.parent);
            Assert.AreEqual(expected: Vector3.zero, actual: parent.transform.position);
            Assert.AreSame(expected: parent.transform, actual: child.transform.parent);
        }

        [Test]
        public void SpawnBatch_MissingParent_CountsFailureWithoutDiscardingValidItem()
        {
            string valid = Unique(label: "valid");
            string invalid = Unique(label: "invalid");
            CoreAiWorldCommandEnvelope envelope = new()
            {
                action = "spawn_batch", prefabKeyOrName = "empty",
                items = new[]
                {
                    new CoreAiSpawnBatchItem { name = valid },
                    new CoreAiSpawnBatchItem { name = invalid, parent = Unique(label: "missing") }
                }
            };
            CoreAiWorldCommandExecutor executor = new(logger: new NullGameLogger());

            Assert.IsTrue(condition: Execute(executor: executor, envelope: envelope));
            GameObject created = GameObject.Find(name: valid);
            if (created != null) _objects.Add(item: created);
            Assert.IsNotNull(anObject: created);
            Assert.IsNull(anObject: GameObject.Find(name: invalid));
            Assert.AreEqual(expected: 1, actual: executor.LastSpawnBatchResult.Spawned);
            Assert.AreEqual(expected: 1, actual: executor.LastSpawnBatchResult.Failed);
            CollectionAssert.AreEqual(expected: new[] { valid }, actual: executor.LastSpawnBatchResult.Names);
        }

        [Test]
        public void Facade_ExplicitResolverOverridesAnAlreadyResolvedSceneScope()
        {
            if (UnityEngine.Object.FindAnyObjectByType<CoreAILifetimeScope>(
                    findObjectsInactive: FindObjectsInactive.Include) != null)
                Assert.Ignore(message: "The resolver fixture requires no external CoreAI lifetime scope.");

            CreateFixtureScene(name: "A");
            RecordingOrchestrator sceneOrchestrator = new(response: "scene");
            CreateScope(inner: sceneOrchestrator);
            CoreAiChatService sceneService = CoreAi.GetChatService();
            RecordingOrchestrator explicitOrchestrator = new(response: "explicit");

            CoreAi.SetResolver(() => explicitOrchestrator);

            Assert.AreSame(expected: explicitOrchestrator, actual: CoreAi.GetOrchestrator());
            Assert.IsTrue(condition: CoreAi.IsReady);
            Assert.IsTrue(condition: CoreAi.TryGetOrchestrator(orchestrator: out IAiOrchestrationService resolved));
            Assert.AreSame(expected: explicitOrchestrator, actual: resolved);
            Assert.IsFalse(condition: CoreAi.TryGetChatService(chatService: out _),
                message:
                "Replacing the resolver must release the automatic chat service from the previous composition.");

            CoreAi.Invalidate();

            Assert.AreNotSame(expected: sceneService, actual: CoreAi.GetChatService());
            Assert.AreNotSame(expected: explicitOrchestrator, actual: CoreAi.GetOrchestrator());
        }

        [Test]
        public async Task Facade_AfterFirstAdditiveSceneIsUnloaded_UsesSecondScopeAndQueue()
        {
            if (UnityEngine.Object.FindAnyObjectByType<CoreAILifetimeScope>(
                    findObjectsInactive: FindObjectsInactive.Include) != null)
                Assert.Ignore(message: "The replacement fixture requires no external CoreAI lifetime scope.");

            RecordingOrchestrator firstInner = new(response: "first");
            Scene firstScene = CreateFixtureScene(name: "A");
            CoreAILifetimeScope firstScope = CreateScope(inner: firstInner);
            SceneManager.MoveGameObjectToScene(go: firstScope.gameObject, scene: firstScene);
            CoreAiChatService firstService = CoreAi.GetChatService();
            Assert.AreEqual(expected: "first", actual: await CoreAi.AskAsync(userMessage: "one"));
            Scene secondScene = CreateFixtureScene(name: "B");
            CoreAILifetimeScope secondScope = CreateScope(inner: new RecordingOrchestrator(response: "second"));
            SceneManager.MoveGameObjectToScene(go: secondScope.gameObject, scene: secondScene);
            Assert.IsTrue(condition: EditorSceneManager.CloseScene(scene: firstScene, removeScene: true));

            Assert.AreEqual(expected: "second", actual: await CoreAi.AskAsync(userMessage: "two"));
            Assert.AreNotSame(expected: firstService, actual: CoreAi.GetChatService());
            Assert.AreEqual(expected: 1, actual: firstInner.Calls, message: "No request may enter the retired queue.");
        }

        [Test]
        public void PanelStop_AfterIdentityProviderChanges_UsesTheAdmittedConnection()
        {
            ActorContext admitted = new LocalActorIdentityProvider(actorId: "old-player", sessionId: "old-connection",
                worldId: "",
                grants: ActorGrantSet.None, memoryScope: AgentMemoryScope.Empty).GetActorContext(roleId: "Teacher");
            IActorIdentityProvider replacement = new LocalActorIdentityProvider(actorId: "new-player",
                sessionId: "new-connection", worldId: "",
                grants: ActorGrantSet.None, memoryScope: AgentMemoryScope.Empty);
            ActorCancellationRecorder orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator, actorIdentityProvider: replacement);
            GameObject root = Create(label: "panel");
            root.SetActive(value: false);
            CoreAiChatPanel panel = root.AddComponent<CoreAiChatPanel>();
            panel.SetActorIdentityProvider(actorIdentityProvider: replacement);
            CancellationTokenSource request = new();
            _leases.Add(item: request);
            SetPanelField(panel: panel, name: "_chatService", value: service);
            SetPanelField(panel: panel, name: "_activeRoleId", value: "Teacher");
            SetPanelField(panel: panel, name: "_activeRequestActor", value: admitted);
            SetPanelField(panel: panel, name: "_activeRequestCts", value: request);
            SetPanelField(panel: panel, name: "_isSending", value: true);

            panel.StopAgent();

            Assert.AreEqual(expected: "old-player", actual: orchestrator.StoppedActor.ActorId);
            Assert.AreEqual(expected: "old-connection", actual: orchestrator.StoppedActor.SessionId);
            Assert.AreEqual(expected: "old-connection", actual: orchestrator.StoppedScope);
            Assert.AreEqual(expected: "Teacher", actual: orchestrator.StoppedRole);
            Assert.IsTrue(condition: request.IsCancellationRequested);
            Assert.AreEqual(expected: 0, actual: orchestrator.GlobalCancellationCalls);
        }

        [Test]
        public void NewPlayGeneration_ClearsToolSubscribersHistoryAndBackendSubscribers()
        {
            MethodInfo reset = typeof(CoreAi).GetMethod(name: "ResetForSubsystemRegistration",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            int records = 0;
            int starts = 0;
            int executed = 0;
            int backends = 0;
            CoreAi.ClearToolCallHistory();
            IDisposable subscription = CoreAi.SubscribeToolCalls(record => records++);
            _leases.Add(item: subscription);
            CoreAi.OnToolCallStarted += value => starts++;
            CoreAi.OnToolExecuted += (role, tool, args, result) => executed++;
            CoreAiBackend.OnBackendChanged += value => backends++;
            LlmToolCallStarted first = new(traceId: "first", roleId: "Role", toolName: "tool", argumentsJson: "{}");
            CoreAi.NotifyToolCallStarted(evt: first);
            CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool", arguments: null, result: null);
            InvokeBackendChanged();
            Assert.AreEqual(expected: 1, actual: CoreAi.GetToolCallHistorySnapshot().Count);

            CoreAi.Invalidate();
            Assert.AreEqual(expected: 1, actual: CoreAi.GetToolCallHistorySnapshot().Count,
                message: "Manual scene invalidation preserves process subscribers/history.");
            reset.Invoke(obj: null, parameters: null);
            Assert.AreEqual(expected: 0, actual: CoreAi.GetToolCallHistorySnapshot().Count);
            int fresh = 0;
            _leases.Add(item: CoreAi.SubscribeToolCalls(record => fresh++));
            CoreAi.NotifyToolCallStarted(evt: new LlmToolCallStarted(traceId: "second", roleId: "Role",
                toolName: "tool", argumentsJson: "{}"));
            CoreAi.NotifyToolExecuted(roleId: "Role", toolName: "tool", arguments: null, result: null);
            InvokeBackendChanged();
            Assert.AreEqual(expected: 1, actual: records);
            Assert.AreEqual(expected: 1, actual: starts);
            Assert.AreEqual(expected: 1, actual: executed);
            Assert.AreEqual(expected: 1, actual: backends);
            Assert.AreEqual(expected: 1, actual: fresh,
                message: "The next generation must receive each event exactly once.");
            reset.Invoke(obj: null, parameters: null);
        }

        [Test]
        public void EditorLayouts_AreResolvableByStableGuid()
        {
            Assert.IsNotNull(anObject: AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                assetPath: AssetDatabase.GUIDToAssetPath(guid: CoreAIChatDemoSceneCreator.ChatUxmlGuid)));
            Assert.IsNotNull(anObject: AssetDatabase.LoadAssetAtPath<StyleSheet>(
                assetPath: AssetDatabase.GUIDToAssetPath(guid: CoreAIChatDemoSceneCreator.ChatUssGuid)));
            Assert.IsNotNull(anObject: AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                assetPath: AssetDatabase.GUIDToAssetPath(
                    guid: Infrastructure.Llm.Editor.CoreAISettingsAssetEditor.LayoutGuid)));
        }

        [TestCase(arg1: "change", arg2: false)]
        [TestCase(arg1: "change", arg2: true)]
        [TestCase(arg1: "spawn_batch", arg2: false)]
        [TestCase(arg1: "spawn_batch", arg2: true)]
        public async Task WorldTool_CancellationRemainsCancellation(string action, bool cancelFromExecutor)
        {
            using CancellationTokenSource cancellation = new();
            CancellingExecutor executor = new(token: cancellation.Token);
            if (!cancelFromExecutor) cancellation.Cancel();
            WorldLlmTool tool = new(executor: executor, settings: _settings, logger: new NullGameLogger());
            bool cancelled = false;
            try
            {
                await tool.ExecuteAsync(action: action, targetName: "target", x: 1f,
                    itemsJson: "[{\"name\":\"item\",\"prefabKey\":\"empty\"}]",
                    cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(condition: cancelled);
            Assert.AreEqual(expected: cancelFromExecutor ? 1 : 0, actual: executor.Calls);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ComponentTool_CancellationRemainsCancellation(bool cancelFromExecutor)
        {
            using CancellationTokenSource cancellation = new();
            CancellingExecutor executor = new(token: cancellation.Token);
            if (!cancelFromExecutor) cancellation.Cancel();
            ComponentLlmTool tool = new(executor: executor, settings: _settings, logger: new NullGameLogger());
            bool cancelled = false;
            try
            {
                await tool.ExecuteAsync(action: "set", targetName: "target", componentType: "linerenderer",
                    propertyName: "positioncount",
                    floatValue: 1f, cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(condition: cancelled);
            Assert.AreEqual(expected: cancelFromExecutor ? 1 : 0, actual: executor.Calls);
        }

        private CoreAILifetimeScope CreateScope(RecordingOrchestrator inner)
        {
            GameObject root = Create(label: "scope");
            root.SetActive(value: false);
            CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
            DefaultAgentMemoryScopeProvider provider = new();
            QueuedAiOrchestrator queue = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 1 }, scopeProvider: provider);
            _leases.Add(item: queue);
            ContainerBuilder builder = new();
            builder.RegisterInstance<IAiOrchestrationService>(instance: queue);
            builder.RegisterInstance<IActorIdentityProvider>(instance: inner.Identity);
            builder.RegisterInstance<IAgentMemoryScopeProvider>(instance: provider);
            builder.RegisterInstance<ICoreAISettings>(instance: _settings);
            builder.RegisterInstance<IGameLogger>(instance: new NullGameLogger());
            builder.RegisterInstance<IAgentMemoryStore>(instance: new NullAgentMemoryStore());
            IObjectResolver container = builder.Build();
            typeof(LifetimeScope).GetProperty(name: nameof(LifetimeScope.Container))
                .SetValue(obj: scope, value: container);
            return scope;
        }

        private Scene CreateFixtureScene(string name)
        {
            if (name != "A" && name != "B") throw new ArgumentOutOfRangeException(paramName: nameof(name));

            if (_sceneAssetFolder == null)
            {
                string folderName = "__CoreAIHostRegression_" + Guid.NewGuid().ToString(format: "N");
                _sceneAssetFolder = "Assets/" + folderName;
                Assert.IsFalse(condition: AssetDatabase.IsValidFolder(path: _sceneAssetFolder));
                Assert.IsNotEmpty(
                    aString: AssetDatabase.CreateFolder(parentFolder: "Assets", newFolderName: folderName));
            }

            string path = _sceneAssetFolder + "/" + name + ".unity";
            string absolutePath =
                Path.Combine(path1: Application.dataPath, path2: Path.GetFileName(path: _sceneAssetFolder),
                    path3: name + ".unity");
            File.WriteAllText(path: absolutePath,
                contents: "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                          "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n" +
                          "  m_ObjectHideFlags: 0\n  m_Roots: []\n",
                encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            AssetDatabase.ImportAsset(path: path, options: ImportAssetOptions.ForceSynchronousImport);
            Scene scene = EditorSceneManager.OpenScene(scenePath: path, mode: OpenSceneMode.Additive);
            _scenes.Add(item: scene);
            Assert.IsTrue(condition: scene.IsValid() && scene.isLoaded);
            Assert.AreEqual(expected: 0, actual: scene.rootCount);
            Assert.IsTrue(condition: SceneManager.SetActiveScene(scene: scene));
            return scene;
        }

        private GameObject Create(string label)
        {
            GameObject created = new(name: Unique(label: label));
            _objects.Add(item: created);
            return created;
        }

        private static string Unique(string label)
        {
            return "CoreAiHost_" + label + "_" + Guid.NewGuid().ToString(format: "N");
        }

        private static bool Execute(CoreAiWorldCommandExecutor executor, CoreAiWorldCommandEnvelope envelope)
        {
            return executor.TryExecute(cmd: new ApplyAiGameCommand
            {
                CommandTypeId = AiGameCommandTypeIds.WorldCommand,
                JsonPayload = JsonUtility.ToJson(obj: envelope)
            });
        }

        private static void InvokeBackendChanged()
        {
            Action<CoreAiBackendStatus> handler = (Action<CoreAiBackendStatus>)typeof(CoreAiBackend)
                .GetField(name: "OnBackendChanged", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic)
                .GetValue(obj: null);
            handler?.Invoke(obj: default);
        }

        private static void SetPanelField(CoreAiChatPanel panel, string name, object value)
        {
            typeof(CoreAiChatPanel).GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(obj: panel, value: value);
        }

        // WHY: panel Stop goes through CoreAiChatService.StopAgent, which now cancels the admitted actor's
        // connection scope (IActorScopedAiTaskCancellation), not the role-wide actor seam. Record that seam so
        // the test still proves the panel uses the admitted connection after the identity provider changed.
        private sealed class ActorCancellationRecorder : IAiOrchestrationService, IActorScopedAiTaskCancellation
        {
            public ActorContext StoppedActor;
            public string StoppedRole;
            public string StoppedScope;
            public int GlobalCancellationCalls;

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: "done");
            }

            public void CancelTasks(string scope)
            {
                GlobalCancellationCalls++;
            }

            public void CancelActorScope(ActorContext actorContext, string roleId, string cancellationScope)
            {
                StoppedActor = actorContext;
                StoppedRole = roleId;
                StoppedScope = cancellationScope;
            }
        }

        private sealed class RecordingOrchestrator : IAiOrchestrationService, IAiActorContextResolver
        {
            private readonly string _response;
            public int Calls { get; private set; }
            public IActorIdentityProvider Identity { get; } = new LocalActorIdentityProvider(actorId: "scope-fixture");

            public RecordingOrchestrator(string response)
            {
                _response = response;
            }

            public ActorContext ResolveActorContext(AiTaskRequest request)
            {
                request.ActorContext ??= Identity.GetActorContext(roleId: request.RoleId);
                return request.ActorContext.Value;
            }

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(result: _response);
            }

            public void CancelTasks(string scope)
            {
            }
        }

        private sealed class CancellingExecutor : ICoreAiWorldCommandExecutor, ICoreAiComponentCommandExecutor
        {
            private readonly CancellationToken _token;
            public int Calls { get; private set; }
            public string[] LastListedAnimations => Array.Empty<string>();
            public List<Dictionary<string, object>> LastListedObjects => new();

            public CancellingExecutor(CancellationToken token)
            {
                _token = token;
            }

            public bool TryExecute(ApplyAiGameCommand command)
            {
                Calls++;
                throw new OperationCanceledException(token: _token);
            }

            public bool TryExecute(ApplyAiGameCommand command, out List<string> listedComponents)
            {
                listedComponents = new List<string>();
                return TryExecute(command: command);
            }
        }
    }
}
