using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The player-facing backend settings: Test connection on the Hub's AI Settings page (tests the typed server,
    /// switches to it, remembers it without the key), the remembered server at the next start (applied, or offline
    /// with the key asked for again), the file it is kept in, the offline Agent line that names this scene's
    /// key, and the Hub window holding the keyboard while it is open. Each with its twin; the HTTP is scripted.
    /// </summary>
    public sealed class PlayerBackendSettingsEditModeTests
    {
        private ICoreAiDeviceKeyStore _previousKeys;
        private const string Server = "http://127.0.0.1:1234/v1";

        private CoreAISettingsAsset _settings;
        private InMemoryLlmRememberedBackendStore _store;
        private ScriptedHttp _http;
        private IDisposable _storage;
        private string _storageRoot;
        private readonly List<HubSettingsPage> _pages = new();

        private sealed class ScriptedHttp : ILlmConnectionHttp
        {
            public int ModelsStatus = 200;
            public string ModelsBody = "{\"data\":[{\"id\":\"m\"}]}";
            public int ChatStatus = 200;

            public string ChatBody =
                "{\"model\":\"m\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}";

            public readonly List<LlmConnectionHttpRequest> Sent = new();

            public Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request,
                CancellationToken cancellationToken)
            {
                Sent.Add(item: request);
                bool models = request.Url.EndsWith(value: "/models", comparisonType: StringComparison.Ordinal);
                return Task.FromResult(result: new LlmConnectionHttpResponse
                {
                    StatusCode = models ? ModelsStatus : ChatStatus,
                    Body = models ? ModelsBody : ChatBody
                });
            }
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public void PlainHttp_DeviceKeyRestoresOnlyWhenRemembered(bool remember)
        {
            _store.Save(backend: new LlmRememberedBackend
            {
                Mode = LlmExecutionMode.ClientOwnedApi,
                BaseUrl = Server, Model = "model", NeedsKey = true, Thinking = LlmReasoningEffort.High
            });
            // WHY: legacy HTTP credentials are stored in the origin-scoped slot, not the bare endpoint id.
            CoreAiDeviceKeys.Set(id: CoreAiDeviceKeys.LegacySlot(baseUrl: Server), key: "synthetic-plain-key",
                remember: remember);
            CoreAISettingsAsset.BeginNewSession();
            CoreAiDeviceKeys.ResetSession();
            CoreAiRememberedBackendRestore result = CoreAiBackend.RestoreRememberedBackend();
            Assert.AreEqual(expected: CoreAiRememberedBackendRestore.Applied, actual: result);
            Assert.AreEqual(expected: remember ? "synthetic-plain-key" : "", actual: _settings.ApiKey);
            StringAssert.DoesNotContain(expected: "synthetic-plain-key", actual: _store.Json);
        }

        [Test]
        public void Thinking_PlainHttpRoundTripsWithoutKeyOrNetwork()
        {
            _settings.ConfigureClientOwnedApi(baseUrl: Server, key: "test-session-secret", model: "model");
            Assert.IsTrue(
                condition: CoreAiBackend.SetThinking(effort: LlmReasoningEffort.High, problem: out string problem),
                message: problem);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: _settings.ReasoningEffort);
            StringAssert.DoesNotContain(expected: "test-session-secret", actual: _store.Json);
            CoreAISettingsAsset.BeginNewSession();
            CoreAiBackend.RestoreRememberedBackend();
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: _settings.ReasoningEffort);
            Assert.AreEqual(expected: "model", actual: _settings.ModelName);
            Assert.IsNull(anObject: _settings.PendingKeyBackend);
            // WHY: a same-origin restore reuses the remembered key in the session; only the saved file must stay keyless.
            Assert.AreEqual(expected: "test-session-secret", actual: _settings.ApiKey);
            Assert.IsEmpty(collection: _http.Sent, message: "Thinking changes must not reconnect or probe the server.");
        }

        // WHY detached: these tests wait on tasks synchronously; a captured context would post their continuations
        // to the thread that is waiting (the F12 deadlock shape the sync-wait guard checks for).
        [SetUp]
        public void SetUp()
        {
            _savedContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _previousKeys = CoreAiDeviceKeys.Store;
            CoreAiDeviceKeys.Store = new MemoryDeviceKeyStore();
            CoreAiBackend.ResetStaticState();
            CoreAISettingsAsset.BeginNewSession();
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureOffline();
            CoreAISettingsAsset.SetInstance(settings: _settings);
            _store = new InMemoryLlmRememberedBackendStore();
            _http = new ScriptedHttp();
            CoreAiBackend.RememberedBackendStore = _store;
            CoreAiBackend.ConnectionHttp = _http;
            _storageRoot = Path.Combine(path1: Path.GetTempPath(), path2: "cai-hubbw",
                path3: Guid.NewGuid().ToString(format: "N").Substring(startIndex: 0, length: 8));
            Directory.CreateDirectory(path: _storageRoot);
            _storage = CoreAiStorageRoot.Override(rootDirectory: _storageRoot);
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiDeviceKeys.Store = _previousKeys;
            foreach (HubSettingsPage page in _pages) page.OnDestroyed();

            _pages.Clear();
            _storage?.Dispose();
            if (Directory.Exists(path: _storageRoot)) Directory.Delete(path: _storageRoot, recursive: true);

            CoreAiBackend.ResetStaticState();
            CoreAISettingsAsset.ResetInstance();
            CoreAISettingsAsset.BeginNewSession();
            UnityEngine.Object.DestroyImmediate(obj: _settings);
            SynchronizationContext.SetSynchronizationContext(syncContext: _savedContext);
        }

        private SynchronizationContext _savedContext;

        // ---- connect: test, use, remember -----------------------------------------------------------------------

        [Test]
        public void Connect_AServerThatAnswers_IsUsedAtOnce_AndRememberedWithoutTheKey()
        {
            CoreAiConnectResult result = CoreAiBackend
                .ConnectHttpApiAsync(baseUrl: Server + "/", apiKey: "sk-session", model: "m")
                .GetAwaiter().GetResult();

            Assert.IsTrue(condition: result.Ok, message: result.Check.Message);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: Server, actual: _settings.ApiBaseUrl);
            Assert.AreEqual(expected: "m", actual: _settings.ModelName);
            Assert.AreEqual(expected: "sk-session", actual: _settings.ApiKey,
                message: "the key lives in the session override");
            Assert.IsTrue(condition: result.Remembered);
            Assert.IsTrue(condition: _store.TryLoad(backend: out LlmRememberedBackend remembered));
            Assert.AreEqual(expected: Server, actual: remembered.BaseUrl);
            Assert.IsTrue(condition: remembered.NeedsKey);
            StringAssert.DoesNotContain(expected: "sk-session", actual: _store.Json,
                message: "the key never reaches the device");
        }

        [Test]
        public void Connect_AServerThatFails_ChangesNothing_AndRemembersNothing()
        {
            _http.ChatStatus = 404;
            _http.ChatBody = "{\"error\":{\"message\":\"model 'm' not found\"}}";

            CoreAiConnectResult result = CoreAiBackend.ConnectHttpApiAsync(baseUrl: Server, apiKey: "", model: "m")
                .GetAwaiter().GetResult();

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmConnectionProblem.ModelNotFound, actual: result.Check.Problem);
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: _settings.ExecutionMode);
            Assert.IsFalse(condition: _store.TryLoad(backend: out _));
        }

        [Test]
        public void Connect_WhenThePageCannotKeepSettings_SaysSo_AndStillUsesTheServer()
        {
            _store.Durable = false;

            CoreAiConnectResult result = CoreAiBackend.ConnectHttpApiAsync(baseUrl: Server, apiKey: "", model: "m")
                .GetAwaiter().GetResult();

            Assert.IsTrue(condition: result.Ok);
            Assert.IsFalse(condition: result.Remembered);
            StringAssert.Contains(expected: "storage is off", actual: result.RememberProblem);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
        }

        // ---- the next start -------------------------------------------------------------------------------------

        [Test]
        public void Restore_AServerWithoutAKey_IsUsed_WithoutAClick()
        {
            _store.Save(backend: new LlmRememberedBackend { BaseUrl = Server, Model = "m", NeedsKey = false });

            CoreAiRememberedBackendRestore outcome = CoreAiBackend.RestoreRememberedBackend();

            Assert.AreEqual(expected: CoreAiRememberedBackendRestore.Applied, actual: outcome);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: Server, actual: _settings.ApiBaseUrl);
            Assert.AreEqual(expected: "m", actual: _settings.ModelName);
            Assert.AreEqual(expected: "", actual: _settings.ApiKey);
            Assert.IsNull(anObject: _settings.PendingKeyBackend);
        }

        [Test]
        public void Restore_AServerPreviouslyUsingAKey_TriesKeylessUntilTheServerRejectsIt()
        {
            _store.Save(backend: new LlmRememberedBackend { BaseUrl = Server, Model = "m", NeedsKey = true });

            CoreAiRememberedBackendRestore outcome = CoreAiBackend.RestoreRememberedBackend();

            Assert.AreEqual(expected: CoreAiRememberedBackendRestore.Applied, actual: outcome);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode,
                message: "Only an actual server authentication failure may report a missing key.");
            Assert.IsNull(anObject: _settings.PendingKeyBackend);
            Assert.AreEqual(expected: Server, actual: _settings.ApiBaseUrl);
        }

        [Test]
        public void Restore_NothingRemembered_ChangesNothing()
        {
            CoreAiRememberedBackendRestore outcome = CoreAiBackend.RestoreRememberedBackend();

            Assert.AreEqual(expected: CoreAiRememberedBackendRestore.NothingRemembered, actual: outcome);
            Assert.IsFalse(condition: _settings.HasSessionOverrides);
        }

        [Test]
        public void Forget_ClearsTheRememberedServer_AndTheKeyRequest()
        {
            _store.Save(backend: new LlmRememberedBackend { BaseUrl = Server, Model = "m", NeedsKey = true });
            CoreAiBackend.RestoreRememberedBackend();

            CoreAiBackend.ForgetRememberedBackend();

            Assert.IsFalse(condition: _store.TryLoad(backend: out _));
            Assert.IsNull(anObject: _settings.PendingKeyBackend);
        }

        // ---- the file it is kept in -----------------------------------------------------------------------------

        [Test]
        public void TheFileStore_KeepsTheServerUnderTheStorageRoot_WithoutAKey()
        {
            FileLlmRememberedBackendStore store = new();

            Assert.IsFalse(condition: store.TryLoad(backend: out _));
            Assert.IsTrue(condition: store.Save(backend: new LlmRememberedBackend
                { BaseUrl = Server, Model = "m", NeedsKey = true }));

            StringAssert.StartsWith(expected: Path.GetFullPath(path: _storageRoot), actual: store.StoragePath);
            Assert.IsTrue(condition: store.TryLoad(backend: out LlmRememberedBackend loaded));
            Assert.AreEqual(expected: "m", actual: loaded.Model);
            StringAssert.DoesNotContain(expected: "apiKey", actual: File.ReadAllText(path: store.StoragePath));

            store.Clear();
            Assert.IsFalse(condition: File.Exists(path: store.StoragePath));
        }

        [Test]
        public void TheFileStore_IgnoresABrokenFile()
        {
            FileLlmRememberedBackendStore store = new();
            Directory.CreateDirectory(path: Path.GetDirectoryName(path: store.StoragePath));
            File.WriteAllText(path: store.StoragePath, contents: "{ broken");

            Assert.IsFalse(condition: store.TryLoad(backend: out LlmRememberedBackend backend));
            Assert.IsNull(anObject: backend);
        }

        // ---- the offline line -----------------------------------------------------------------------------------

        [Test]
        public void TheOfflineLine_NamesTheScenesKey_WhenTheSceneSetsAHint()
        {
            _settings.SetSessionModelSetupHint(hint: "Press F2 to open the AI settings, then ask again.");
            OfflineLlmClient client = new(settings: _settings);

            LlmCompletionResult result = client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = BuiltInAgentRoleIds.Agent, UserPayload = "build a tower"
            }).GetAwaiter().GetResult();

            Assert.AreEqual(
                expected: OfflineLlmClient.OfflineAgentReplyStart +
                          " Press F2 to open the AI settings, then ask again.",
                actual: result.Content);
        }

        [Test]
        public void TheOfflineLine_WithoutAHint_DoesNotSendThePlayerToAHubTheSceneMayNotHave()
        {
            OfflineLlmClient client = new(settings: _settings);

            LlmCompletionResult result = client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = BuiltInAgentRoleIds.Agent, UserPayload = "build a tower"
            }).GetAwaiter().GetResult();

            Assert.AreEqual(expected: OfflineLlmClient.OfflineAgentReply, actual: result.Content);
            StringAssert.DoesNotContain(expected: "Hub", actual: result.Content);
            StringAssert.Contains(expected: "model", actual: result.Content);
        }

        [Test]
        public void TheHint_EndsWithTheSession_AndAnNpcStillFailsInCharacter()
        {
            _settings.SetSessionModelSetupHint(hint: "Press F2.");
            OfflineLlmClient client = new(settings: _settings);

            LlmCompletionResult npc = client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = BuiltInAgentRoleIds.AiNpc, UserPayload = "hello"
            }).GetAwaiter().GetResult();
            CoreAISettingsAsset.BeginNewSession();

            Assert.IsFalse(condition: npc.Ok, message: "an NPC never speaks the system line");
            Assert.AreEqual(expected: "", actual: _settings.ModelSetupHint,
                message: "the next session starts without the hint");
        }

        // ---- the AI Settings page -------------------------------------------------------------------------------

        [Test]
        public void ThePage_HasOneApplyAction_AndExplainsDeviceLocalKeyStorage()
        {
            VisualElement root = (VisualElement)Own(page: new HubSettingsPage(settings: _settings)).CreatePageContent();

            Assert.IsNotNull(anObject: FindButton(root: root, text: HubSettingsPage.TestConnectionLabel));
            Assert.IsNotNull(anObject: root.Q<Button>(name: "coreai-settings-save"),
                message: "The HTTP settings have one explicit apply action.");
            Assert.IsNotNull(anObject: FindButton(root: root, text: "Test backend"));
            Assert.IsNotNull(anObject: root.Q<Label>(name: HubSettingsPage.ConnectionStatusName));
            Assert.IsTrue(condition: HasLabel(root: root, text: HubSettingsPage.KeyNote));
        }

        [Test]
        public void ThePagesTestConnection_UsesTheTypedServer_AndSaysItIsConnectedAndRemembered()
        {
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            root.Query<TextField>().AtIndex(index: 0).value = Server;
            root.Query<TextField>().AtIndex(index: 1).value = "";
            root.Query<TextField>().AtIndex(index: 2).value = "m";

            Invoke(target: page, method: "TestConnection");

            string line = root.Q<Label>(name: HubSettingsPage.ConnectionStatusName).text;
            StringAssert.StartsWith(expected: "Connected: 'm' answered", actual: line);
            StringAssert.Contains(expected: "uses it now", actual: line);
            StringAssert.Contains(expected: "next start uses them", actual: line);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: _settings.ExecutionMode);
            Assert.AreEqual(expected: Server, actual: _settings.ApiBaseUrl);
            Assert.AreEqual(expected: "", actual: _http.Sent[index: 0].ApiKey,
                message: "a local server is tested with the key field empty");
        }

        [Test]
        public void ThePagesTestConnection_ShowsTheReason_AndKeepsTheOldBackend()
        {
            _http.ModelsStatus = 401;
            HubSettingsPage page = Own(page: new HubSettingsPage(settings: _settings));
            VisualElement root = (VisualElement)page.CreatePageContent();
            root.Query<TextField>().AtIndex(index: 0).value = Server;
            root.Query<TextField>().AtIndex(index: 2).value = "m";

            Invoke(target: page, method: "TestConnection");

            // WHY: a local server's 401 is reported as a refusal, never as proof that a key is missing.
            StringAssert.Contains(expected: "refused the request",
                actual: root.Q<Label>(name: HubSettingsPage.ConnectionStatusName).text);
            StringAssert.DoesNotContain(expected: "wants an API key",
                actual: root.Q<Label>(name: HubSettingsPage.ConnectionStatusName).text);
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: _settings.ExecutionMode);
        }

        [Test]
        public void ThePage_FillsARememberedServerThatWaitsForItsKey()
        {
            _store.Save(backend: new LlmRememberedBackend { BaseUrl = Server, Model = "m", NeedsKey = true });
            CoreAiBackend.RestoreRememberedBackend();

            VisualElement root = (VisualElement)Own(page: new HubSettingsPage(settings: _settings)).CreatePageContent();

            Assert.AreEqual(expected: "HTTP API", actual: root.Q<DropdownField>(name: "coreai-backend-mode").value);
            Assert.AreEqual(expected: Server, actual: root.Query<TextField>().AtIndex(index: 0).value);
            Assert.AreEqual(expected: "m", actual: root.Query<TextField>().AtIndex(index: 2).value);
            StringAssert.DoesNotContain(expected: "needs an API key",
                actual: root.Q<Label>(name: HubSettingsPage.ConnectionStatusName).text);
        }

        [Test]
        public void TheConnectionKey_IsTheTypedOne_OrTheSessionsForTheSameServerOnly()
        {
            Assert.AreEqual(expected: "typed",
                actual: HubSettingsPage.ResolveConnectionKey(typedKey: " typed ", baseUrl: Server,
                    currentBaseUrl: Server, currentKey: "old"));
            Assert.AreEqual(expected: "old",
                actual: HubSettingsPage.ResolveConnectionKey(typedKey: "", baseUrl: Server + "/",
                    currentBaseUrl: Server, currentKey: "old"));
            Assert.AreEqual(expected: "",
                actual: HubSettingsPage.ResolveConnectionKey(typedKey: "", baseUrl: "http://other:8080/v1",
                    currentBaseUrl: Server, currentKey: "old"),
                message: "a key is never sent to a different server");
            Assert.AreEqual(expected: "",
                actual: HubSettingsPage.ResolveConnectionKey(typedKey: "", baseUrl: "", currentBaseUrl: "",
                    currentKey: "old"));
        }

        [Test]
        public void TheConnectionLine_SaysWhatHappened()
        {
            CoreAiConnectResult connected = new()
            {
                Check = new LlmConnectionCheckResult { Ok = true, Message = "Connected: 'm' answered in 5 ms." },
                Applied = true,
                Remembered = true
            };
            CoreAiConnectResult failed = new()
            {
                Check = new LlmConnectionCheckResult { Ok = false, Message = "Nothing answered." }
            };

            StringAssert.Contains(expected: "Remember key controls",
                actual: HubSettingsPage.DescribeConnectResult(result: connected, usedKey: true,
                    agentProfileId: ""));
            StringAssert.Contains(expected: "routed to the API profile 'p'",
                actual: HubSettingsPage.DescribeConnectResult(result: connected, usedKey: false,
                    agentProfileId: "p"));
            Assert.AreEqual(expected: "Nothing answered.",
                actual: HubSettingsPage.DescribeConnectResult(result: failed, usedKey: false, agentProfileId: ""));
        }

        // ---- the Hub holding the keyboard -----------------------------------------------------------------------

        [Test]
        public void TheHub_HoldsTheKeyboard_OnlyWhenAskedBuiltAndExpanded()
        {
            Assert.IsTrue(condition: CoreAiHubWindow.IsHoldingKeyboard(captureWhileExpanded: true, uiReady: true,
                collapsed: false));
            Assert.IsFalse(
                condition: CoreAiHubWindow.IsHoldingKeyboard(captureWhileExpanded: false, uiReady: true,
                    collapsed: false), message: "off by default: a side panel");
            Assert.IsFalse(
                condition: CoreAiHubWindow.IsHoldingKeyboard(captureWhileExpanded: true, uiReady: false,
                    collapsed: false), message: "no UI, no hold");
            Assert.IsFalse(
                condition: CoreAiHubWindow.IsHoldingKeyboard(captureWhileExpanded: true, uiReady: true,
                    collapsed: true), message: "collapsed gives the keyboard back");
        }

        [Test]
        public void AnEmbeddedChat_WhoseHostLeavesThePanel_NoLongerReportsTyping()
        {
            // WHY ignored messages: the embedded panel looks for a chat service the test scene does not have.
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
            PanelSettings panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject panelHost = new(name: "PlayerBackendSettings_EmbeddedChat_PanelHost");
            Chat.CoreAiChatPanel chat = null;
            try
            {
                panelHost.SetActive(value: false);
                UIDocument document = panelHost.AddComponent<UIDocument>();
                document.panelSettings = panelSettings;
                panelHost.SetActive(value: true);
                VisualElement host = new();
                VisualElement other = new();
                document.rootVisualElement.Add(child: host);
                document.rootVisualElement.Add(child: other);
                VisualTreeAsset template = UnityEditor.AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                    assetPath: "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uxml");
                chat = Chat.CoreAiChatPanel.CreateEmbedded(host: host, chatTemplate: template);
                // WHY by hand: OnEnable, which binds the embedded host in Play Mode, does not run in Edit Mode.
                typeof(Chat.CoreAiChatPanel).GetMethod(name: "InitializeEmbeddedHost",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic).Invoke(obj: chat, parameters: null);
                UiFocus.CoreAiUiFocus focus = new();
                chat.SetUiFocus(uiFocus: focus);
                MethodInfo setInputFocus = typeof(Chat.CoreAiChatPanel).GetMethod(name: "SetInputFocus",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);

                setInputFocus.Invoke(obj: chat, parameters: new object[] { true });
                other.RemoveFromHierarchy();
                Assert.IsTrue(condition: focus.HasTextFocus, message: "twin: another element leaving changes nothing");

                host.RemoveFromHierarchy();
                Assert.IsFalse(condition: focus.HasTextFocus, message: "the detached chat no longer reports typing");
                Assert.IsFalse(condition: focus.HoldsKeyboard);
            }
            finally
            {
                if (chat != null) UnityEngine.Object.DestroyImmediate(obj: chat.gameObject);

                UnityEngine.Object.DestroyImmediate(obj: panelHost);
                UnityEngine.Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void BlurringInsideAContainer_IsSafeWithoutAPanel()
        {
            Assert.DoesNotThrow(() => CoreAiHubWindow.BlurFocusInside(container: null));
            Assert.DoesNotThrow(() => CoreAiHubWindow.BlurFocusInside(container: new VisualElement()));
        }

        private HubSettingsPage Own(HubSettingsPage page)
        {
            _pages.Add(item: page);
            return page;
        }

        private static Button FindButton(VisualElement root, string text)
        {
            foreach (Button button in root.Query<Button>().ToList())
                if (button.text == text)
                    return button;

            return null;
        }

        private static bool HasLabel(VisualElement root, string text)
        {
            foreach (Label label in root.Query<Label>().ToList())
                if (label.text == text)
                    return true;

            return false;
        }

        private static void Invoke(object target, string method)
        {
            target.GetType().GetMethod(name: method, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(obj: target, parameters: null);
        }
    }
}
